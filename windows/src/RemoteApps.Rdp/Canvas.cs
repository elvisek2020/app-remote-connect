using System.Runtime.InteropServices;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp;

/// <summary>
/// Plocha poskládaná z výřezů, čtyři bajty na pixel v pořadí B, G, R, X. Výřezy chodí jen z vlákna knihovny a ven se
/// ukážou až najednou s <see cref="Present"/>, takže čtenář nikdy nevidí napůl překreslené okno.
/// </summary>
internal sealed class Canvas
{
    private readonly Lock _gate = new();
    private readonly DamageRegion _damage = new();
    private uint[] _drawn = [], _shown = [];
    private PixelSize _drawnSize, _shownSize;

    /// <param name="source">Pixely výřezu 0x00RRGGBB po řádcích bez mezer.</param>
    public void Update(ReadOnlySpan<uint> source, PixelSize size, PixelRect region)
    {
        if (size != _drawnSize)
        {
            if ((long)size.Width * size.Height > DesktopSize.MaximumPixels) throw new InvalidDataException("Plocha je příliš velká.");
            _drawn = new uint[size.Width * size.Height];
            _drawnSize = size;
            _damage.Clear();
            _damage.Add(new PixelRect(size));
        }
        if (region.IsEmpty || !new PixelRect(size).Contains(region) || source.Length < region.Area) return;
        for (var row = 0; row < region.Height; row++)
            source.Slice(row * region.Width, region.Width).CopyTo(_drawn.AsSpan((region.Y + row) * size.Width + region.X));
        _damage.Add(region);
    }

    /// <summary>Ukáže, co se od minula nakreslilo. Null, dokud není co.</summary>
    public (PixelSize Size, DamageRegion Damage)? Present()
    {
        if (_damage.IsEmpty) return null;
        var damage = new DamageRegion(_damage.Rectangles);
        _damage.Clear();
        lock (_gate)
        {
            if (_shownSize != _drawnSize) (_shown, _shownSize) = (new uint[_drawn.Length], _drawnSize);
            foreach (var area in damage.Rectangles)
            {
                for (var row = area.Y; row < area.MaxY; row++)
                {
                    var start = row * _drawnSize.Width + area.X;
                    _drawn.AsSpan(start, area.Width).CopyTo(_shown.AsSpan(start));
                }
            }
        }
        return (_drawnSize, damage);
    }

    public void Read(PictureReader reader)
    {
        lock (_gate) reader(MemoryMarshal.AsBytes(_shown.AsSpan()), _shownSize.Width * 4, _shownSize);
    }
}

internal static class DesktopSize
{
    public const int Largest = 8192;
    public const long MaximumPixels = (long)Largest * Largest;

    /// <summary>Rozměr v pixelech, jaký Windows přijmou: v mezích a se sudou šířkou.</summary>
    public static DisplayRequest Normalized(this DisplayRequest display) => new(
        new(Math.Clamp(display.Pixels.Width, 640, Largest) & ~1, Math.Clamp(display.Pixels.Height, 480, Largest)),
        Math.Clamp(display.ScalePercent, 100, 500));
}
