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

    /// <summary>Složka v seznamu. Když neexistuje, je připojení bez složky, ale údaj zůstane.</summary>
    public Guid? Folder { get; init; }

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
        _ when Host.Length == 0 || Port == 0 => false,
        ProfileKind.Ssh => Username.Length > 0,
        ProfileKind.MacScreenSharing when Tunnel is { } tunnel => tunnel.Username.Length > 0 && tunnel.Port != 0,
        _ => true,
    };

    /// <summary>Odstraní mezery, které se do polí dostanou při kopírování.</summary>
    public ConnectionProfile Trimmed() => this with
    {
        Name = Name.Trimmed(),
        Host = Host.Trimmed(),
        Username = Username.Trimmed(),
        Tunnel = Tunnel is { } tunnel ? tunnel with { Host = tunnel.Host.Trimmed(), Username = tunnel.Username.Trimmed() } : null,
    };

    /// <summary>Jestli po úpravě přestalo platit uložené heslo. Nesmí se samo poslat jinému počítači nebo
    /// účtu, než pro který ho uživatel zadal. Terminál ho posílá čitelné, plocha ne, takže heslo k jednomu nepatří druhému;
    /// druh může změnit jen import.</summary>
    public bool InvalidatesPassword(ConnectionProfile old) =>
        Server != old.Server || !IsSameAccount(Username, old.Username) || (Kind == ProfileKind.Ssh) != (old.Kind == ProfileKind.Ssh);

    /// <summary>Jestli heslo uložené pro <paramref name="server"/> a <paramref name="username"/> patří tomuto připojení. Bez účtu
    /// v připojení vyhoví každý.</summary>
    internal bool Accepts(string server, string username) => server == Server && (Username.Length == 0 || IsSameAccount(Username, username));

    /// <summary>Písmeno s háčkem může být jeden znak, nebo dva. Pro aplikaci pro Apple je to tentýž účet, takže i tady.</summary>
    private static bool IsSameAccount(string left, string right)
    {
        // Text s půlkou znaku mimo základní rovinu převést nejde a porovná se, jak je.
        static string Canonical(string text) { try { return text.Normalize(); } catch (ArgumentException) { return text; } }
        return left == right || Canonical(left) == Canonical(right);
    }
}
