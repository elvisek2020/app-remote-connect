using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

public enum ProfileKind
{
    /// <summary>Sdílení obrazovky macOS, přihlášení účtem Macu.</summary>
    MacScreenSharing,
    /// <summary>Vzdálená plocha Windows (RDP) s přihlášením NLA.</summary>
    Windows,
    /// <summary>Terminál přes SSH.</summary>
    Ssh,
    /// <summary>Ukázka bez sítě.</summary>
    Demo,
}

public static class ProfileKinds
{
    public static ushort DefaultPort(this ProfileKind kind) => kind switch
    {
        ProfileKind.Windows => 3389,
        ProfileKind.Ssh => 22,
        _ => 5900,
    };
}

/// <summary>Čím se k SSH serveru přihlašovat jako první. Heslo zůstává jako záloha.</summary>
public abstract record SshLoginMethod
{
    private SshLoginMethod() { }

    public sealed record Password : SshLoginMethod;
    /// <summary>Klíč Ed25519 tohoto počítače.</summary>
    public sealed record DeviceKey : SshLoginMethod;
    public sealed record ImportedKey(Guid Id) : SshLoginMethod;
}

/// <summary>Aplikace pro Windows umí jen <see cref="Standard"/>; volbu z Applu zachová.</summary>
public enum PictureMode { Standard, HighPerformance }

/// <param name="Host">Prázdné znamená, že SSH běží přímo na cílovém počítači.</param>
public sealed record SshTunnel(string Host = "", ushort Port = 22, string Username = "");

/// <summary>
/// Uložené připojení ve stejném formátu jako v aplikaci pro Apple. Neobsahuje žádné tajemství:
/// heslo je v <see cref="ISecretStore"/> pod <see cref="Id"/>.
/// </summary>
public sealed record ConnectionProfile
{
    /// <summary>Verze formátu souboru. Novější formát aplikace neotevře ani nepřepíše.</summary>
    public const int CurrentSchema = 1;

    public Guid Id { get; init; } = Guid.NewGuid();
    public ProfileKind Kind { get; init; }
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public ushort Port { get; init; } = 5900;
    public string Username { get; init; } = "";
    public PictureMode PictureMode { get; init; }
    public SshTunnel? Tunnel { get; init; }
    public bool SharesClipboard { get; init; } = true;

    /// <summary>Volba jen pro klávesnici Windows; aplikace pro Apple ji nezná.</summary>
    public KeyMapping Keyboard { get; init; }

    /// <summary>Volba displeje Retina, kterou zná jen aplikace pro Apple; tady se jen zachovává.</summary>
    public bool? UsesFullResolution { get; init; }
    public bool? UsesDeviceKey { get; init; }
    public Guid? ImportedKey { get; init; }

    /// <summary>Čte a zapisuje <see cref="UsesDeviceKey"/> a <see cref="ImportedKey"/>, jak jsou v souboru.</summary>
    public SshLoginMethod SshLogin
    {
        get => ImportedKey is { } key ? new SshLoginMethod.ImportedKey(key)
            : UsesDeviceKey == true ? new SshLoginMethod.DeviceKey()
            : new SshLoginMethod.Password();
        init
        {
            UsesDeviceKey = value is SshLoginMethod.DeviceKey ? true : null;
            ImportedKey = (value as SshLoginMethod.ImportedKey)?.Id;
        }
    }

    /// <summary>Nový profil s obvyklým portem.</summary>
    public static ConnectionProfile Create(ProfileKind kind) => new() { Kind = kind, Port = kind.DefaultPort() };

    public string DisplayName => Name.Length == 0 ? Host : Name;
    public Endpoint Endpoint => new(Host, Port);

    /// <summary>Server, kterému patří uložené heslo.</summary>
    public string Server => Endpoint.ToString().ToLowerInvariant();

    /// <summary>Server, jehož klíč nebo certifikát si pro tento profil pamatuje <see cref="IKnownServers"/>.</summary>
    public Endpoint? IdentityServer => this switch
    {
        { Kind: ProfileKind.Windows or ProfileKind.Ssh } => Endpoint,
        { Kind: ProfileKind.MacScreenSharing, Tunnel: { } tunnel } => new(tunnel.Host.Length == 0 ? Host : tunnel.Host, tunnel.Port),
        _ => null,
    };

    public bool IsComplete => Kind switch
    {
        ProfileKind.Demo => true,
        _ when Host.Length == 0 || Port == 0 => false,
        ProfileKind.Ssh => Username.Length > 0,
        ProfileKind.MacScreenSharing when Tunnel is { } tunnel => tunnel.Username.Length > 0 && tunnel.Port != 0,
        _ => true,
    };

    /// <summary>Odstraní mezery, které se do polí dostanou při kopírování.</summary>
    public ConnectionProfile Trimmed() => this with
    {
        Name = Name.Trim(),
        Host = Host.Trim(),
        Username = Username.Trim(),
        Tunnel = Tunnel is { } tunnel ? tunnel with { Host = tunnel.Host.Trim(), Username = tunnel.Username.Trim() } : null,
    };

    /// <summary>Jestli po úpravě přestalo platit uložené heslo. Nesmí se samo poslat jinému počítači nebo
    /// účtu, než pro který ho uživatel zadal.</summary>
    public bool InvalidatesPassword(ConnectionProfile old) => Server != old.Server || Username != old.Username;
}
