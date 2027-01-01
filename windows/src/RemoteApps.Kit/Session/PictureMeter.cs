using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>Měření obrazu jako jeden řádek textu. Součet přijatých dat drží i přes obnovení spojení, které samo začíná od nuly.</summary>
public sealed class PictureMeter(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private PictureStatistics _last;
    private long _readAt;
    /// <summary>Přijaté bajty předchozích spojení.</summary>
    private long _earlier;

    /// <summary>Začalo nové spojení.</summary>
    public void Restart()
    {
        _earlier += _last.ReceivedBytes;
        _last = default;
        _readAt = _time.GetTimestamp();
    }

    /// <summary>Údaje za sekundu jsou průměr od předchozího čtení, proto číst zhruba každou sekundu.</summary>
    public string Read(PictureStatistics now, PixelSize size)
    {
        var seconds = Math.Max(0.001, _time.GetElapsedTime(_readAt).TotalSeconds);
        var (frames, bytes) = ((now.Frames - _last.Frames) / seconds, (now.ReceivedBytes - _last.ReceivedBytes) / seconds);
        (_last, _readAt) = (now, _time.GetTimestamp());
        string?[] parts = [$"{frames:0} sn./s", $"{Bytes(bytes)}/s", $"celkem {Bytes(_earlier + now.ReceivedBytes)}", now.Encoding, $"{size.Width} × {size.Height}"];
        return string.Join(" · ", parts.Where(part => part is not null));
    }

    /// <summary>Po 1000 a se stejným zaokrouhlením jako v aplikaci pro Apple, aby se měření dala porovnat.</summary>
    internal static string Bytes(double size) => size switch
    {
        < 999.5 => $"{size:0} B",
        < 999_500 => $"{size / 1e3:0} kB",
        < 999_950_000 => $"{size / 1e6:0.#} MB",
        _ => $"{size / 1e9:0.##} GB",
    };
}
