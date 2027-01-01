namespace RemoteApps.Kit;

/// <summary>Složka z tohohle počítače, kterou vzdálené Windows vidí jako disk RemoteApps. Patří do místního nastavení pod
/// číslem připojení, takže ji export ani import neznají.</summary>
/// <param name="Server"><see cref="ConnectionProfile.Server"/>, kterému ji uživatel povolil. Import může stejnému připojení
/// změnit adresu a cizí počítač se k souborům dostat nesmí.</param>
public sealed record SharedFolder(string Path, string Server)
{
    /// <summary>Složka, kterou připojení opravdu sdílí, nebo null.</summary>
    public static SharedFolder? Of(ConnectionProfile profile, IReadOnlyDictionary<Guid, SharedFolder>? folders) =>
        profile.Kind == ProfileKind.Windows && folders?.GetValueOrDefault(profile.Id) is { } folder && folder.Server == profile.Server ? folder : null;

    /// <summary>Knihovna RDP otevře jen složku na disku s písmenem.</summary>
    public static bool IsSupported(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' && !path.Contains('\0');
}
