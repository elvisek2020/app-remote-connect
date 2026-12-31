using System.Runtime.InteropServices;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;
using Rfb.Core.Wire;

namespace Rfb.Core.Tests.Pixels;

public class FramebufferTests
{
    private static byte[] Pattern(int seed, PixelRect rect) => new PixelVectorTests.Generator(seed).Bytes((int)rect.Area * 4);

    /// <summary>Obraz skládaný bajt po bajtu, proti kterému se zápisy porovnávají.</summary>
    private static void Paint(byte[] picture, PixelSize size, byte[] pixels, PixelRect rect)
    {
        for (var index = 0; index < pixels.Length; index++)
            picture[((rect.Y + index / 4 / rect.Width) * size.Width + rect.X + index / 4 % rect.Width) * 4 + index % 4] = pixels[index];
    }

    [Fact]
    public void RawAndZlibRectanglesLandWhereTheyBelong()
    {
        var size = new PixelSize(300, 90);
        PixelRect[] rectangles = [new(size), new(0, 0, 1, 1), new(299, 89, 1, 1), new(7, 3, 5, 80), new(0, 10, 300, 20), new(10, 88, 290, 2), new(1, 0, 299, 90), new(299, 0, 1, 90)];
        var parts = rectangles.Select((rect, index) => Pattern(index, rect)).ToList();
        var expected = new byte[300 * 90 * 4];
        using Framebuffer raw = new(size), zlib = new(size);
        foreach (var (rect, (part, chunk)) in rectangles.Zip(parts.Zip(InflateStreamTests.Streamed(parts))))
        {
            Paint(expected, size, part, rect);
            raw.WriteRaw(part, rect);
            zlib.WriteZlib(chunk, rect);
            Assert.True(raw.Pixels.SequenceEqual(expected));
            Assert.True(zlib.Pixels.SequenceEqual(expected));
        }
        zlib.Read((pixels, stride, reported) =>
        {
            Assert.Equal((1200, size, expected.Length), (stride, reported, pixels.Length));
            Assert.True(pixels.SequenceEqual(expected));
        });
    }

    [Fact]
    public void WideRowsLargerThanTheStagingBufferWork()
    {
        var size = new PixelSize(20_000, 3);
        var rect = new PixelRect(1, 0, 19_998, 3);
        var pixels = Pattern(1, rect);
        var expected = new byte[20_000 * 3 * 4];
        Paint(expected, size, pixels, rect);
        using var framebuffer = new Framebuffer(size);
        framebuffer.WriteZlib(Deflate.CompressSyncFlushed(pixels), rect);
        Assert.True(framebuffer.Pixels.SequenceEqual(expected));
    }

    [Fact]
    public void WhatDoesNotFitIsRefusedAndPaintsNothing()
    {
        using var framebuffer = new Framebuffer(new(8, 8));
        PixelRect[] outside = [new(1, 0, 8, 1), new(0, 1, 1, 8), new(-1, 0, 1, 1), new(0, 0, -1, 1), new(int.MaxValue, 0, 1, 1), new(1, 1, int.MaxValue, int.MaxValue)];
        foreach (var rect in outside)
        {
            Assert.Throws<MalformedException>(() => framebuffer.WriteRaw(new byte[32], rect));
            Assert.Throws<MalformedException>(() => framebuffer.WriteZlib(Deflate.CompressSyncFlushed([1]), rect));
        }
        Assert.Throws<MalformedException>(() => framebuffer.WriteRaw(new byte[15], new(0, 0, 2, 2)));
        Assert.Throws<MalformedException>(() => framebuffer.WriteRaw(new byte[17], new(0, 0, 2, 2)));
        framebuffer.WriteRaw([], new(8, 8, 0, 0));
        framebuffer.WriteZlib([], new(8, 8, 0, 0));
        Assert.Equal(-1, framebuffer.Pixels.IndexOfAnyExcept((byte)0));
    }

    [Fact]
    public void AZlibRectangleOfTheWrongLengthIsRefused()
    {
        foreach (var rect in new PixelRect[] { new(0, 0, 8, 8), new(1, 1, 3, 3) })
        {
            var bytes = (int)rect.Area * 4;
            using Framebuffer less = new(new(8, 8)), more = new(new(8, 8));
            Assert.Equal(CompressionFailure.TooShort,
                Assert.Throws<CompressionException>(() => less.WriteZlib(Deflate.CompressSyncFlushed(new byte[bytes - 1]), rect)).Failure);
            Assert.Equal(CompressionFailure.TooLarge,
                Assert.Throws<CompressionException>(() => more.WriteZlib(Deflate.CompressSyncFlushed(new byte[bytes + 1]), rect)).Failure);
        }
    }

    [Fact]
    public void ResizingClearsThePictureButKeepsTheZlibHistory()
    {
        var pixels = Pattern(5, new(0, 0, 4, 4));
        var chunks = InflateStreamTests.Streamed([pixels, pixels]);
        using var framebuffer = new Framebuffer(new(4, 4));
        framebuffer.WriteZlib(chunks[0], new(0, 0, 4, 4));
        framebuffer.Resize(new(4, 4));
        Assert.True(framebuffer.Pixels.SequenceEqual(pixels));
        framebuffer.Resize(new(5, 4));
        Assert.Equal((new PixelSize(5, 4), 20, 80), (framebuffer.Size, framebuffer.Stride, framebuffer.Pixels.Length));
        Assert.Equal(-1, framebuffer.Pixels.IndexOfAnyExcept((byte)0));
        framebuffer.WriteZlib(chunks[1], new(0, 0, 4, 4));
        Assert.True(framebuffer.Pixels[..16].SequenceEqual(pixels.AsSpan(0, 16)));
    }

    [Fact]
    public void ASizeBeyondTheBudgetIsRefusedNotWrapped()
    {
        // 65 536 × 16 384 × 4 je přesně 2^32, v int tedy nula.
        PixelSize[] refused = [new(65535, 65535), new(65536, 16384), new(-1, 5), new(-3, -3), new(11586, 11586)];
        using var framebuffer = new Framebuffer(new(2, 2));
        foreach (var size in refused)
        {
            Assert.False(Framebuffer.Fits(size));
            Assert.Throws<MalformedException>(() => new Framebuffer(size));
            Assert.Throws<MalformedException>(() => framebuffer.Resize(size));
        }
        Assert.Equal((new PixelSize(2, 2), 16), (framebuffer.Size, framebuffer.Pixels.Length));
        // Tři displeje 6K vedle sebe se vejdou.
        Assert.True(Framebuffer.Fits(new(18048, 3384)));
    }

    [Fact]
    public void AdaptiveRectanglesDrawIntoTheSamePixels()
    {
        using var framebuffer = new Framebuffer(new(2048, 64));
        var reference = new Picture(2048, 64, withTables: false);
        Array.Clear(reference.Pixels);
        foreach (var (rect, body) in Captures.Load())
            Assert.Equal(reference.Decode(rect.X, rect.Y, rect.Width, rect.Height, body), framebuffer.WriteAdaptive(body, rect));
        Assert.True(framebuffer.Pixels.SequenceEqual(MemoryMarshal.AsBytes(reference.Pixels.AsSpan())));

        // Po změně velikosti se dlaždice počítají znovu, tabulky zůstávají.
        framebuffer.Resize(new(16, 8));
        Assert.True(framebuffer.WriteAdaptive([0, 3, 5, 0, 0, 8, 0x03, 0x68, 0x6d], new(8, 0, 8, 8)));
        Assert.Equal([0, 0, 0, 0, 0xff, 0xff, 0xff, 0xff], framebuffer.Pixels[28..36].ToArray());
    }
}
