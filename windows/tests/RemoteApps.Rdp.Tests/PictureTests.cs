using System.Runtime.InteropServices;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp.Tests;

public class PictureTests
{
    private static uint[] Pixels(Canvas canvas)
    {
        uint[] pixels = [];
        canvas.Read((bytes, stride, size) =>
        {
            Assert.Equal(size.Width * 4, stride);
            pixels = MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
        });
        return pixels;
    }

    [Fact]
    public void CanvasShowsOnlyWholeBatches()
    {
        var canvas = new Canvas();
        var size = new PixelSize(4, 3);
        Assert.Null(canvas.Present());
        canvas.Update(Enumerable.Repeat(0x0011_2233u, 12).ToArray(), size, new(size));
        Assert.Empty(Pixels(canvas));
        Assert.Equal(new PixelRect(size), canvas.Present()!.Value.Damage.Bounds);
        Assert.Equal(Enumerable.Repeat(0x0011_2233u, 12), Pixels(canvas));

        canvas.Update([0x00AA_BBCC, 0x00AA_BBCC], size, new(1, 2, 2, 1));
        Assert.DoesNotContain(0x00AA_BBCCu, Pixels(canvas));
        // Výřez mimo plochu a výřez, ke kterému chybí data, se nesmí zapsat.
        canvas.Update([1, 1], size, new(3, 2, 2, 1));
        canvas.Update([1], size, new(0, 0, 2, 1));
        Assert.Equal([new PixelRect(1, 2, 2, 1)], canvas.Present()!.Value.Damage.Rectangles);
        Assert.Equal([0x0011_2233u, 0x00AA_BBCCu, 0x00AA_BBCCu, 0x0011_2233u], Pixels(canvas)[8..]);
        Assert.Null(canvas.Present());
    }

    [Fact]
    public void ANewSizeStartsBlack()
    {
        var canvas = new Canvas();
        canvas.Update([7], new(1, 1), new(0, 0, 1, 1));
        canvas.Present();
        canvas.Update([5], new(2, 2), new(1, 1, 1, 1));
        // Dokud není nový obraz celý, zůstává starý.
        Assert.Equal([7u], Pixels(canvas));
        Assert.Equal(new PixelRect(0, 0, 2, 2), canvas.Present()!.Value.Damage.Bounds);
        Assert.Equal([0u, 0u, 0u, 5u], Pixels(canvas));
        Assert.Throws<InvalidDataException>(() => canvas.Update([], new(65535, 65535), default));
    }

    [Fact]
    public void DesktopSizes()
    {
        static DisplayRequest Size(int width, int height, int scale) => new DisplayRequest(new(width, height), scale).Normalized();
        Assert.Equal(new(new(1280, 801), 100), Size(1281, 801, 100));
        Assert.Equal(new(new(640, 480), 100), Size(100, 100, 0));
        Assert.Equal(new(new(8192, 8192), 500), Size(9000, 9000, 900));
    }

    [Fact]
    public void CursorIsConvertedToPremultipliedBgra()
    {
        var cursor = RdpSession.CursorOf([200, 100, 50, 255, 200, 100, 50, 51], 2, 1, 9, 9)!;
        Assert.Equal([50, 100, 200, 255, 10, 20, 40, 51], cursor.Pixels);
        Assert.Equal((1, 0), (cursor.HotspotX, cursor.HotspotY));
        Assert.Null(RdpSession.CursorOf([1, 2, 3], 1, 1, 0, 0));
        Assert.Null(RdpSession.CursorOf([], 0, 0, 0, 0));
    }
}
