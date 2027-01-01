using System.Security.Cryptography;
using System.Text;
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
    /// <summary>Odkaz na web. Nemá relaci ani přihlášení, otevře ho prohlížeč.</summary>
    Web,
}

public static class ProfileKinds
{
    public static ushort DefaultPort(this ProfileKind kind) => kind switch
    {
        ProfileKind.Windows => 3389,
        ProfileKind.Ssh => 22,
        ProfileKind.Web => 443,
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

    /// <summary>Z polí `importedKey` a `usesDeviceKey`, jak jsou v souborech.</summary>
    internal static SshLoginMethod Of(Guid? importedKey, bool? usesDeviceKey) =>
        importedKey is { } key ? new ImportedKey(key) : usesDeviceKey == true ? new DeviceKey() : new Password();

    internal (Guid? ImportedKey, bool? UsesDeviceKey) Fields => ((this as ImportedKey)?.Id, this is DeviceKey ? true : null);
}

/// <summary>Aplikace pro Windows umí jen <see cref="Standard"/>; volbu z Applu zachová.</summary>
public enum PictureMode { Standard, HighPerformance }

/// <summary>Starší zápis tunelu přímo v připojení. Nový je samostatná položka <see cref="SshTunnel"/>.</summary>
/// <param name="Host">Prázdné znamená, že SSH běží přímo na cílovém počítači.</param>
public sealed record EmbeddedTunnel(string Host = "", ushort Port = 22, string Username = "")
{
    /// <summary>Číslo položky, kterou z něj udělá aplikace pro Apple, podle docs/FORMAT.md.</summary>
    /// <param name="profileHost">Adresa připojení, ve kterém je.</param>
    internal Guid Id(string profileHost) => DerivedId("remoteapps-tunnel/1", HostOr(profileHost), Port, Username.Trimmed());

    /// <summary>Číslo spočítané z toho, kam tunel vede.</summary>
    internal static Guid DerivedId(string prefix, string host, ushort port, string username)
    {
        var text = $"{prefix}\n{host.ToLowerInvariant()}\n{port}\n{TextRules.Canonical(username)}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16);
        bytes[6] = (byte)(bytes[6] & 0x0F | 0x80);
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80);
        return new(bytes, bigEndian: true);
    }

    /// <inheritdoc cref="ConnectionProfile.Server"/>
    internal string Server(string profileHost) => new Endpoint(HostOr(profileHost), Port).ToString().ToLowerInvariant();

    private string HostOr(string profileHost) => Host.Trimmed() is { Length: > 0 } host ? host : profileHost.Trimmed();
}

/// <summary>
/// Uložené připojení ve stejném formátu jako v aplikaci pro Apple. Neobsahuje žádné tajemství:
/// heslo je v <see cref="ISecretStore"/> pod <see cref="Id"/>.
/// </summary>
public sealed record ConnectionProfile
{
    /// <summary>Verze formátu souboru. Novější formát aplikace neotevře ani nepřepíše.</summary>
    public const int CurrentSchema = 2;

    public Guid Id { get; init; } = Guid.NewGuid();
    public ProfileKind Kind { get; init; }
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public ushort Port { get; init; } = 5900;
    public string Username { get; init; } = "";
    public PictureMode PictureMode { get; init; }
    /// <inheritdoc cref="EmbeddedTunnel"/>
    public EmbeddedTunnel? Tunnel { get; init; }
    /// <summary>Tunel ze správy tunelů. I ten, který tu není, připojení zastaví.</summary>
    public Guid? SshTunnel { get; init; }
    public bool SharesClipboard { get; init; } = true;

    /// <summary>Volba jen pro klávesnici Windows; aplikace pro Apple ji nezná.</summary>
    public KeyMapping Keyboard { get; init; }

    /// <summary>Volba displeje Retina, kterou zná jen aplikace pro Apple; tady se jen zachovává.</summary>
    public bool? UsesFullResolution { get; init; }
    public bool? UsesDeviceKey { get; init; }
    public Guid? ImportedKey { get; init; }

    /// <summary>Složka v seznamu. Když neexistuje, je připojení bez složky, ale údaj zůstane.</summary>
    public Guid? Folder { get; init; }

    /// <summary>Ruční pořadí mezi připojeními ve stejné složce. Bez něj je připojení za nimi podle názvu.</summary>
    public long? Order { get; init; }
    public bool IsFavorite { get; init; }

    /// <summary>Vlastní ikona a barva, jména jako u <see cref="Kit.Folder"/>. Null je vzhled podle druhu; jméno z novější verze se
    /// taky ukáže podle druhu, ale zůstane.</summary>
    public string? Icon { get; init; }
    /// <inheritdoc cref="Icon"/>
    public string? Color { get; init; }

    public FolderIcon? KnownIcon => Kit.Folder.Icons.FirstOrDefault(icon => icon.Name == Icon);
    public FolderColor? KnownColor => Kit.Folder.Colors.FirstOrDefault(color => color.Name == Color);

    /// <summary>Jen u SSH a Windows: přijme se jakýkoli klíč serveru nebo certifikát. Schválený klíč se přitom nemění, po vypnutí platí zase on.</summary>
    public bool SkipsServerCheck { get; init; }

    /// <summary>Přístupové údaje. Když existují, platí místo vlastního účtu, klíče a hesla; viz <see cref="LoginStore.Resolve"/>.</summary>
    public Guid? Login { get; init; }

    /// <summary>Název relace `tmux`, jen u SSH. Null je obyčejný terminál; viz <see cref="TmuxSession"/>.</summary>
    public string? Tmux { get; init; }

    /// <summary>Celá adresa webového odkazu. <see cref="Host"/> a <see cref="Port"/> jsou u něj jen odvozené.</summary>
    public string? Url { get; init; }

    /// <summary>Starší aplikace by odkazům nerozuměla a připojila by se bez tunelu, proto takové připojení nesmí otevřít.</summary>
    internal int Schema => Login is null && SshTunnel is null ? 1 : 2;

    public bool UsesTunnel => Tunnel is not null || SshTunnel is not null;

    /// <summary>Číslo tunelu, i když je v připojení ve starší podobě.</summary>
    internal Guid? TunnelId => SshTunnel ?? Tunnel?.Id(Host);
    /// <summary>Server tunelu ve starší podobě; jinak ho zná <see cref="TunnelStore"/>.</summary>
    internal string? EmbeddedTunnelServer => SshTunnel is null ? Tunnel?.Server(Host) : null;

    /// <summary>Vede na stejný server přes stejný tunel.</summary>
    internal bool LeadsLike(ConnectionProfile other) => Kind == other.Kind && Server == other.Server && TunnelId == other.TunnelId;

    /// <summary>Liší se nanejvýš tím, kde a jak je vidět v seznamu. Otevřené připojení se kvůli tomu měnit nemusí.</summary>
    public bool ConnectsLike(ConnectionProfile other) => this == other with { Folder = Folder, Order = Order, IsFavorite = IsFavorite, Icon = Icon, Color = Color };

    /// <summary>Čte a zapisuje <see cref="UsesDeviceKey"/> a <see cref="ImportedKey"/>, jak jsou v souboru.</summary>
    public SshLoginMethod SshLogin
    {
        get => SshLoginMethod.Of(ImportedKey, UsesDeviceKey);
        init => (ImportedKey, UsesDeviceKey) = value.Fields;
    }

    /// <summary>Nový profil s obvyklým portem.</summary>
    public static ConnectionProfile Create(ProfileKind kind) => new() { Kind = kind, Port = kind.DefaultPort() };

    public string DisplayName => Name.Length == 0 ? Host : Name;
    public Endpoint Endpoint => new(Host, Port);

    /// <summary>Adresa, jak ji vidí uživatel: obvyklý port v ní není.</summary>
    public string Address => Kind == ProfileKind.Web ? Url ?? "" : Port == Kind.DefaultPort() ? Host : Endpoint.ToString();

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
        ProfileKind.Web => WebLink.Parse(Url) is not null,
        _ when Host.Length == 0 || Port == 0 => false,
        // S přístupovými údaji se účet doplní při uložení.
        ProfileKind.Ssh => Username.Length > 0 || Login is not null,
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
        Url = Url?.Trimmed(),
    };

    /// <summary>U odkazu odvodí server a port z adresy a zahodí přihlášení, klíč i tunel: nemá k čemu je použít, ani když je soubor
    /// nese. Ostatní druhy nechá, jak jsou.</summary>
    internal ConnectionProfile Normalized() => Kind == ProfileKind.Web && WebLink.Parse(Url) is { } link
        ? this with
        {
            Host = link.DnsSafeHost, Port = (ushort)link.Port, Username = "", PictureMode = PictureMode.Standard, SharesClipboard = false,
            Tunnel = null, SshTunnel = null, Login = null, ImportedKey = null, UsesDeviceKey = null,
        }
        : this;

    /// <summary>Jestli po úpravě přestalo platit uložené heslo. Nesmí se samo poslat jinému počítači nebo
    /// účtu, než pro který ho uživatel zadal. Terminál ho posílá čitelné, plocha ne, takže heslo k jednomu nepatří druhému,
    /// a odkaz heslo nemá; druh může změnit jen import.</summary>
    public bool InvalidatesPassword(ConnectionProfile old) =>
        Server != old.Server || !TextRules.IsSameAccount(Username, old.Username) || (Kind == ProfileKind.Ssh) != (old.Kind == ProfileKind.Ssh)
        || (Kind == ProfileKind.Web) != (old.Kind == ProfileKind.Web);

    /// <summary>Jestli heslo uložené pro <paramref name="server"/> a <paramref name="username"/> patří tomuto připojení. Bez účtu
    /// v připojení vyhoví každý, odkaz žádné heslo nemá.</summary>
    internal bool Accepts(string server, string username) => Kind != ProfileKind.Web && server == Server && (Username.Length == 0 || TextRules.IsSameAccount(Username, username));
}
