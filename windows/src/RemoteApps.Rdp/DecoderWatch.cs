using Rfb.Core.Desktop;

namespace RemoteApps.Rdp;

/// <summary>Jedno okno s plochou Windows a H.264. Když dekodér v tomhle počítači přestane dávat obraz, další spojení z téhož okna
/// zůstane u grafického kanálu bez něj; jinak by se relace rozbila pokaždé znovu.</summary>
public sealed class DecoderWatch
{
    /// <summary>Tak konec relace popisuje rdp/core/src/session.rs; že to sedí, hlídá test.</summary>
    internal const string Broken = "dekodér H.264 přestal dávat obraz";

    private volatile bool _isBroken;

    public RdpPreferences Adjust(RdpPreferences preferences) => _isBroken && preferences.Graphics == RdpGraphics.H264 ? preferences with { Graphics = RdpGraphics.Pipeline } : preferences;

    public void Watch(IDesktopSession session) => _ = WatchAsync(session.Completion);

    internal async Task WatchAsync(Task<SessionEnd> completion)
    {
        await ((Task)completion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (completion.IsCompletedSuccessfully && completion.Result.Detail == Broken) _isBroken = true;
    }
}
