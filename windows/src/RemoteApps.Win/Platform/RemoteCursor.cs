using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Platform;

/// <summary>Kurzor WPF z tvaru, který poslal Mac.</summary>
internal static unsafe class RemoteCursor
{
    /// <summary>Větší kurzory Windows neumějí spolehlivě.</summary>
    private const int MaximumSize = 256;
    /// <summary>Ani v hodně zmenšeném obrazu nesmí být kurzor k nenalezení.</summary>
    private const double MinimumHeight = 16;

    /// <summary>V jakém měřítku se tvar ukáže, když má jeden vzdálený pixel <paramref name="magnification"/> pixelů monitoru.</summary>
    public static double Scale(CursorImage image, double magnification) => Math.Min(
        Math.Max(magnification, Math.Min(1, MinimumHeight / image.Height)),
        (double)MaximumSize / Math.Max(image.Width, image.Height));

    /// <summary>Null, když se kurzor nepodařilo vytvořit. Volající ho po výměně musí uvolnit.</summary>
    public static Cursor? Create(CursorImage image, double scale)
    {
        if (image.Width <= 0 || image.Height <= 0 || image.Pixels.Length < (long)image.Width * image.Height * 4) return null;
        BitmapSource source = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Pbgra32, null, image.Pixels, image.Width * 4);
        int width = Math.Max(1, (int)Math.Round(image.Width * scale)), height = Math.Max(1, (int)Math.Round(image.Height * scale));
        if (width != image.Width || height != image.Height)
            source = new TransformedBitmap(source, new ScaleTransform((double)width / image.Width, (double)height / image.Height));
        // Kurzor na rozdíl od WPF nechce barvy násobené průhledností.
        source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        (width, height) = (source.PixelWidth, source.PixelHeight);
        var pixels = new uint[width * height];
        source.CopyPixels(pixels, width * 4, 0);
        // Tvar celý z průhledných bodů by Windows braly jako starý kurzor bez průhlednosti a ukázaly černý obdélník.
        if (!Array.Exists(pixels, pixel => pixel >> 24 != 0)) return Cursors.None;
        var handle = CreateHandle(pixels, width, height, Hotspot(image.HotspotX, image.Width, width), Hotspot(image.HotspotY, image.Height, height));
        return handle == 0 ? null : CursorInteropHelper.Create(new CursorHandle(handle));
    }

    private static uint Hotspot(int position, int size, int scaledSize) => (uint)Math.Clamp((int)((long)position * scaledSize / size), 0, scaledSize - 1);

    private static nint CreateHandle(uint[] pixels, int width, int height, uint hotspotX, uint hotspotY)
    {
        var header = new Native.BitmapV5Header
        {
            Size = (uint)sizeof(Native.BitmapV5Header),
            Width = width,
            Height = -height,
            Planes = 1,
            BitCount = 32,
            Compression = Native.BitFields,
            RedMask = 0x00FF0000,
            GreenMask = 0x0000FF00,
            BlueMask = 0x000000FF,
            AlphaMask = 0xFF000000,
        };
        // Maska platí jen tam, kde se kreslí bez průhlednosti: 1 = nechat pozadí. Řádky jsou zarovnané na 2 bajty.
        var stride = (width + 15) / 16 * 2;
        var maskBits = new byte[stride * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (pixels[y * width + x] >> 24 == 0) maskBits[y * stride + x / 8] |= (byte)(0x80 >> (x % 8));

        void* bits;
        var color = Native.CreateDIBSection(0, &header, 0, &bits, 0, 0);
        if (color == 0) return 0;
        pixels.CopyTo(new Span<uint>(bits, pixels.Length));
        nint mask;
        fixed (byte* first = maskBits) mask = Native.CreateBitmap(width, height, 1, 1, first);
        var info = new Native.IconInfo { HotspotX = hotspotX, HotspotY = hotspotY, Mask = mask, Color = color };
        var cursor = mask == 0 ? 0 : Native.CreateIconIndirect(&info);
        // Kurzor si obě bitmapy zkopíroval.
        Native.DeleteObject(color);
        if (mask != 0) Native.DeleteObject(mask);
        return cursor;
    }

    private sealed class CursorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public CursorHandle(nint value) : base(ownsHandle: true) => SetHandle(value);
        protected override bool ReleaseHandle() => Native.DestroyIcon(handle);
    }
}
