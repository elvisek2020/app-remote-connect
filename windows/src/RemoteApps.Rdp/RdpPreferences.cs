namespace RemoteApps.Rdp;

/// <summary>Jak se přenáší obraz. Stejné hodnoty jsou v rdp/core/include/remote_rdp.h a v uloženém nastavení.</summary>
public enum RdpGraphics
{
    Classic,
    /// <summary>Grafický kanál bez H.264.</summary>
    Pipeline,
    /// <summary>Grafický kanál s H.264. Kde ho systém neumí, je to totéž co <see cref="Pipeline"/>.</summary>
    H264,
}

/// <summary>Volby, které platí jen v tomhle počítači a v připojení nejsou.</summary>
/// <param name="SharedFolder">Úplná cesta ke složce, kterou vzdálené Windows uvidí jako disk RemoteApps.</param>
public sealed record RdpPreferences(RdpGraphics Graphics = RdpGraphics.Classic, string? SharedFolder = null);
