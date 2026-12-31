// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (Tests/ARDProtocolTests/HostileInputTests.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using System.IO.Compression;
using Rfb.Core.Pixels;

namespace Rfb.Core.Tests.Pixels;

public class InflateStreamTests
{
    /// <summary>Jeden proud o více kusech, jak ho posílá Mac: každý kus končí sync flushem, proud nikdy.</summary>
    internal static List<byte[]> Streamed(IEnumerable<byte[]> parts, CompressionLevel level = CompressionLevel.Optimal)
    {
        var output = new MemoryStream();
        using var zlib = new ZLibStream(output, level);
        List<byte[]> chunks = [];
        foreach (var part in parts)
        {
            zlib.Write(part);
            zlib.Flush();
            chunks.Add(output.ToArray());
            output.SetLength(0);
        }
        return chunks;
    }

    private static byte[] Noise(int seed, int count) => new PixelVectorTests.Generator(seed).Bytes(count);

    private static void Fails(CompressionFailure failure, Action action) => Assert.Equal(failure, Assert.Throws<CompressionException>(action).Failure);

    [Fact]
    public void AnInflaterDoesNotBelieveTheClaimedSize()
    {
        var hundred = Enumerable.Repeat((byte)7, 100).ToArray();
        var chunk = Deflate.CompressSyncFlushed(hundred);
        using var stream = new InflateStream();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Fails(CompressionFailure.TooShort, () => stream.Inflate(chunk, int.MaxValue));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20);
        Fails(CompressionFailure.TooShort, () => stream.Inflate(chunk, -1));
        using var fresh = new InflateStream();
        Assert.Equal(hundred, fresh.Inflate(chunk, 100));
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.SmallestSize)]
    public void ChunksShareTheirHistoryWhateverTheirSize(CompressionLevel level)
    {
        // Velikosti kolem mezí vnitřních polí (.NET čte po 8 KB, okno má 32 KB) a jednobajtové kusy.
        int[] sizes = [1, 1, 2, 300, 1, 4095, 4096, 4097, 8191, 8192, 8193, 32_768, 65_535, 65_536, 1, 200_000, 3];
        var noise = Noise(1, 9000);
        var parts = sizes.Select((size, index) => Enumerable.Range(0, size).Select(at => index % 2 == 0 ? noise[at % 9000] : (byte)(at / 100)).ToArray()).ToList();
        using InflateStream allocating = new(), direct = new();
        foreach (var (part, chunk) in parts.Zip(Streamed(parts, level)))
        {
            Assert.Equal(part, allocating.Inflate(chunk, part.Length));
            var output = new byte[part.Length + 2];
            direct.InflateInto(chunk, output.AsSpan(1, part.Length));
            Assert.Equal([0, .. part, 0], output);
        }
    }

    [Fact]
    public void AnEmptyChunkIsNothingAndLeavesTheStreamAlone()
    {
        byte[][] parts = [[1, 2, 3], [], [4, 5]];
        using var stream = new InflateStream();
        Assert.Empty(stream.Inflate([], 0));
        var chunks = Streamed(parts);
        Assert.Equal(parts[0], stream.Inflate(chunks[0], 3));
        Assert.Empty(stream.Inflate([], 0));
        Fails(CompressionFailure.TooShort, () => stream.Inflate([], 1));
        Assert.Equal(parts[2], stream.Inflate(chunks[2], 2));
    }

    [Fact]
    public void AFailedStreamStartsOver()
    {
        var chunks = Streamed([Noise(2, 100), Noise(2, 100)]);
        using var stream = new InflateStream();
        Fails(CompressionFailure.TooLarge, () => stream.Inflate(chunks[0], 99));
        // Druhý kus se odkazuje na historii, která už není, a nemá hlavičku.
        Fails(CompressionFailure.Corrupt, () => stream.Inflate(chunks[1], 100));
        Assert.Equal(Noise(2, 100), stream.Inflate(chunks[0], 100));
        Assert.Equal(Noise(2, 100), stream.Inflate(chunks[1], 100));
        Fails(CompressionFailure.TooLarge, () => stream.InflateInto(Deflate.Compress([1]), []));
        stream.Dispose();
        Assert.Throws<ObjectDisposedException>(() => stream.Inflate(chunks[0], 100));
    }

    [Fact]
    public void AnEndedStreamGivesNothingMore()
    {
        using var stream = new InflateStream();
        var whole = Deflate.Compress([1, 2, 3]);
        Assert.Equal([1, 2, 3], stream.Inflate([.. whole, 9, 9, 9], 3));
        Fails(CompressionFailure.TooShort, () => stream.Inflate(whole, 3));
    }

    [Fact]
    public void AWholeStreamInflatesUpToItsLimit()
    {
        var data = Noise(3, 70_000);
        Assert.Equal(data, InflateStream.InflateWhole(Deflate.Compress(data), 70_000));
        Assert.Equal(data, InflateStream.InflateWhole(Deflate.Compress(data), 1 << 20));
        Assert.Equal(data, InflateStream.InflateWhole(Deflate.CompressSyncFlushed(data), 70_000));
        Fails(CompressionFailure.TooLarge, () => InflateStream.InflateWhole(Deflate.Compress(data), 69_999));
        // Bomba: milion nul v kilobajtu se zastaví na limitu.
        Fails(CompressionFailure.TooLarge, () => InflateStream.InflateWhole(Deflate.Compress(new byte[1_000_000]), 100_000));
        Assert.Equal(new byte[1_000_000], InflateStream.InflateWhole(Deflate.Compress(new byte[1_000_000]), 1 << 20));
        Assert.Empty(InflateStream.InflateWhole([], 10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(8_192)]
    [InlineData(300_000)]
    public void ASyncFlushedStreamHasNoEnd(int length)
    {
        foreach (var data in new[] { new byte[length], Noise(length, length) })
        {
            var flushed = Deflate.CompressSyncFlushed(data);
            Assert.Equal([0x78, 0xda], flushed[..2]);
            // Končí prázdným uloženým blokem, který není poslední, a nic za ním není.
            Assert.Equal([0x00, 0x00, 0xff, 0xff], flushed[^4..]);
            Assert.False(HasFinalBlock(flushed, data.Length));
            Assert.Equal(data, InflateStream.InflateWhole(flushed, length + 1));

            var whole = Deflate.Compress(data);
            Assert.True(HasFinalBlock(whole, data.Length));
            Assert.Equal(Adler32(data), BinaryPrimitives.ReadUInt32BigEndian(whole.AsSpan(^4..)));
            Assert.Equal(data, InflateStream.InflateWhole(whole, length + 1));
        }
    }

    /// <summary>Za proudem, který skončil, se další platný blok už nerozbalí; za neukončeným ano.</summary>
    private static bool HasFinalBlock(byte[] stream, int length)
    {
        byte[] storedByte = [0x00, 0x01, 0x00, 0xfe, 0xff, 0x55];
        return InflateStream.InflateWhole([.. stream, .. storedByte], length + 10).Length == length;
    }

    private static uint Adler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (var value in data) (a, b) = ((a + value) % 65521, (b + (a + value) % 65521) % 65521);
        return b << 16 | a;
    }

    [Fact]
    public void InflatingDamagedStreamsFailsCleanly()
    {
        var original = Deflate.CompressSyncFlushed([.. Enumerable.Range(0, 20_000).Select(value => (byte)(value * 31))]);
        var generator = new PixelVectorTests.Generator(7);
        for (var round = 0; round < 1500; round++)
        {
            var damaged = PixelVectorTests.Mutate(ref generator, original);
            var expected = generator.Below(1 << 22);
            using var stream = new InflateStream();
            foreach (var attempt in new Action[]
            {
                () => Assert.True(InflateStream.InflateWhole(damaged, 1 << 20).Length <= 1 << 20),
                () => Assert.Equal(expected, stream.Inflate(damaged, expected).Length),
            })
            {
                try
                {
                    attempt();
                }
                catch (CompressionException)
                {
                }
            }
        }
    }
}
