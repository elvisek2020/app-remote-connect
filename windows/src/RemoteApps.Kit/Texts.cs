using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>České texty ke stavům, které vrací jádro. Názvy a rady se liší podle toho, k čemu se aplikace připojovala.</summary>
public static class Texts
{
    /// <summary>Jak se druh připojení jmenuje v celé aplikaci.</summary>
    public static string Title(this ProfileKind kind) => kind switch
    {
        ProfileKind.Windows => "Remote Desktop",
        ProfileKind.Ssh => "Terminal / SSH",
        _ => "VNC / Apple Sharing",
    };

    public static string Title(this ConnectionPhase phase, ProfileKind kind) => phase switch
    {
        ConnectionPhase.OpeningTunnel => "Otevírám SSH tunel",
        ConnectionPhase.ReachingHost => "Hledám počítač",
        ConnectionPhase.Negotiating => "Domlouvám spojení",
        ConnectionPhase.Authenticating => "Přihlašuji",
        ConnectionPhase.PreparingDisplays when kind == ProfileKind.Ssh => "Spouštím terminál",
        ConnectionPhase.PreparingDisplays => "Připravuji obraz",
        _ => "Připojuji",
    };

    /// <summary>Co s tím, když krok trvá dlouho.</summary>
    public static string Advice(this ConnectionPhase phase, ProfileKind kind) => (phase, kind) switch
    {
        (ConnectionPhase.OpeningTunnel, _) => "Spojuji se se SSH serverem.",
        (ConnectionPhase.ReachingHost, ProfileKind.Ssh) => "Čekám, až se server ozve.",
        (ConnectionPhase.ReachingHost, ProfileKind.Windows) => "Počítač, který spí, se může chvíli probouzet.",
        (ConnectionPhase.ReachingHost, _) => "Mac, který spí, se může chvíli probouzet.",
        (ConnectionPhase.Negotiating, ProfileKind.Ssh) => "Server odpověděl, domlouvám s ním zabezpečení.",
        (ConnectionPhase.Negotiating, ProfileKind.Windows) => "Počítač odpověděl, domlouvám s ním zabezpečení.",
        (ConnectionPhase.Negotiating, _) => "Mac odpověděl, domlouvám s ním zabezpečení.",
        (ConnectionPhase.Authenticating, ProfileKind.Ssh) => "Server je ověřený, čekám, jestli přihlášení přijme.",
        (ConnectionPhase.Authenticating, ProfileKind.Windows) => "Ověřuji heslo i totožnost počítače.",
        (ConnectionPhase.Authenticating, _) => "Ověřuji heslo i totožnost Macu.",
        (ConnectionPhase.PreparingDisplays, ProfileKind.Ssh) => "Přihlášení prošlo, čekám na příkazový řádek.",
        (ConnectionPhase.PreparingDisplays, ProfileKind.Windows) => "Přihlášení prošlo, čekám na první obraz. Windows účet chvíli připravují.",
        (ConnectionPhase.PreparingDisplays, _) => "Přihlášení prošlo, čekám na první obraz.",
        _ => "",
    };

    public static string Title(this FailureKind failure, ProfileKind kind) => (failure, kind) switch
    {
        (FailureKind.Unreachable, _) => "Počítač neodpovídá",
        (FailureKind.TimedOut, _) => "Spojení trvalo příliš dlouho",
        (FailureKind.AuthenticationFailed, _) => "Přihlášení se nezdařilo",
        (FailureKind.PermissionDenied, ProfileKind.Ssh) => "Server nespustil terminál",
        (FailureKind.PermissionDenied, ProfileKind.Windows) => "Účet se nesmí přihlásit",
        (FailureKind.PermissionDenied, _) => "Účet nesmí sdílet obrazovku",
        (FailureKind.UnsupportedServer, ProfileKind.Windows) => "Počítač nenabízí bezpečné přihlášení",
        (FailureKind.UnsupportedServer, _) => "Server nenabízí bezpečné přihlášení",
        (FailureKind.OtherProtocol, ProfileKind.Ssh) => "Tohle není SSH server",
        (FailureKind.OtherProtocol, ProfileKind.Windows) => "Tohle není Vzdálená plocha Windows",
        (FailureKind.OtherProtocol, _) => "Tohle není Mac se Sdílením obrazovky",
        (FailureKind.Busy, ProfileKind.Ssh) => "Server teď nepřijímá další připojení",
        (FailureKind.Busy, _) => "Obrazovku už používá jiné připojení",
        (FailureKind.ProtocolViolation, _) => "Server poslal nečekanou odpověď",
        (FailureKind.ServerNotAuthenticated or FailureKind.IdentityUnverifiable, _) => "Počítač neprokázal svou totožnost",
        (FailureKind.NotEncrypted, _) => "Spojení by nebylo šifrované",
        (FailureKind.HostKeyRejected, ProfileKind.Windows) => "Certifikát počítače nebyl schválen",
        (FailureKind.HostKeyRejected, _) => "SSH server nebyl ověřen",
        (FailureKind.Cancelled, _) => "Připojení zrušeno",
        _ => "Připojení se nezdařilo",
    };

    public static string Advice(this FailureKind failure, ProfileKind kind) => kind switch
    {
        ProfileKind.Windows => WindowsAdvice(failure),
        ProfileKind.Ssh => SshAdvice(failure),
        _ => MacAdvice(failure),
    };

    private static string MacAdvice(FailureKind failure) => failure switch
    {
        FailureKind.Unreachable =>
            "Zkontroluj adresu, jestli je tenhle počítač ve stejné síti nebo VPN jako Mac, jestli Mac nespí a jestli má v Nastavení › Obecné › Sdílení zapnuté Sdílení obrazovky.",
        FailureKind.TimedOut => "Mac může právě usínat nebo je síť přetížená. Zkus to znovu.",
        FailureKind.AuthenticationFailed =>
            "Zadej jméno a heslo účtu na vzdáleném Macu, ne účtu ve Windows. Účet musí mít povolené sdílení obrazovky.",
        FailureKind.PermissionDenied => "Povol účet na vzdáleném Macu v Nastavení › Obecné › Sdílení › Sdílení obrazovky.",
        FailureKind.UnsupportedServer =>
            "Aplikace se přihlašuje jen způsobem, při kterém Mac prokáže, že zná heslo k účtu. Zkontroluj na něm Sdílení obrazovky a nainstaluj aktualizace macOS.",
        FailureKind.OtherProtocol => "Aplikace umí Sdílení obrazovky macOS, ne ostatní servery VNC.",
        FailureKind.Busy => "Odpoj druhé připojení, nebo to zkus za chvíli.",
        FailureKind.ProtocolViolation => "Zkus to znovu. Pokud se to opakuje, mohla to způsobit aktualizace macOS.",
        FailureKind.ServerNotAuthenticated =>
            "Protistrana nezná heslo k účtu, takže to nejspíš není tvůj Mac. Nepřipojuj se, dokud nezjistíš proč.",
        FailureKind.IdentityUnverifiable =>
            "Server nenabízí přihlášení, při kterém by dokázal, že je to tvůj Mac. Heslo nebylo odesláno.",
        FailureKind.NotEncrypted => "Mac šifruje vždy, takže do spojení může někdo zasahovat. Aplikace se nepřipojila.",
        FailureKind.HostKeyRejected => ChangedKeyAdvice,
        _ => "",
    };

    private const string ChangedKeyAdvice =
        "Bez ověřeného klíče se aplikace nepřipojí. Pokud se klíč serveru změnil oprávněně, zapomeň ten starý v úpravě připojení.";

    private static string WindowsAdvice(FailureKind failure) => failure switch
    {
        FailureKind.Unreachable =>
            "Zkontroluj adresu, jestli jsou oba počítače ve stejné síti nebo VPN, jestli ten vzdálený nespí a jestli má v Nastavení › Systém › Vzdálená plocha zapnutou Vzdálenou plochu. Windows Home ji nemá.",
        FailureKind.TimedOut => "Počítač se může právě probouzet nebo je síť přetížená. Zkus to znovu.",
        FailureKind.AuthenticationFailed =>
            "Zadej jméno a heslo účtu na vzdáleném počítači, ne na tomhle. U účtu Microsoft je jméno celý e-mail a heslo nejde nahradit kódem PIN.",
        FailureKind.PermissionDenied => "Účet je zakázaný, zamčený, má prošlé heslo nebo nemá povolené přihlášení přes Vzdálenou plochu.",
        FailureKind.UnsupportedServer => "Aplikace vyžaduje ověření na úrovni sítě (NLA). Zapni ho na vzdáleném počítači v nastavení Vzdálené plochy.",
        FailureKind.OtherProtocol => "Zkontroluj adresu a port. Vzdálená plocha obvykle používá port 3389.",
        FailureKind.Busy => "Odpoj druhé připojení, nebo to zkus za chvíli.",
        FailureKind.ProtocolViolation => "Zkus to znovu. Podrobnosti níže pomůžou, kdyby se to opakovalo.",
        FailureKind.ServerNotAuthenticated => "Protistrana se neprokázala, takže to nejspíš není tvůj počítač. Nepřipojuj se, dokud nezjistíš proč.",
        FailureKind.IdentityUnverifiable => "Nejde ověřit, že je to opravdu tvůj počítač. Aplikace se nepřipojila.",
        FailureKind.NotEncrypted => "Aplikace se připojuje jen šifrovaně. Do spojení může někdo zasahovat.",
        FailureKind.HostKeyRejected =>
            "Bez schváleného certifikátu se aplikace nepřipojí. Pokud se změnil oprávněně, zapomeň ten starý v úpravě připojení.",
        _ => "",
    };

    private static string SshAdvice(FailureKind failure) => failure switch
    {
        FailureKind.Unreachable =>
            "Zkontroluj adresu, port, síť nebo VPN a jestli na počítači běží SSH server. Na Macu je to Nastavení › Obecné › Sdílení › Vzdálené přihlášení.",
        FailureKind.TimedOut => "Zkus to znovu a zkontroluj, jestli port neblokuje firewall.",
        FailureKind.AuthenticationFailed =>
            "Zkontroluj jméno a heslo. Pro přihlášení klíčem přidej veřejný klíč na server do souboru ~/.ssh/authorized_keys. Zkopíruješ ho v úpravě připojení nebo v Přístupových údajích.",
        FailureKind.PermissionDenied => "Přihlášení prošlo, ale účet na serveru nemá povolený terminál.",
        FailureKind.UnsupportedServer => "Aplikace a server se neshodly na bezpečném šifrování nebo způsobu přihlášení. Nejspíš pomůže aktualizace serveru.",
        FailureKind.OtherProtocol => "Zkontroluj adresu a port. SSH obvykle používá port 22.",
        FailureKind.Busy => "Zkus to za chvíli.",
        FailureKind.ProtocolViolation => "Zkus to znovu. Podrobnosti níže pomůžou, kdyby se to opakovalo.",
        FailureKind.ServerNotAuthenticated => "Server neprokázal, že má svůj klíč, takže to nejspíš není ten pravý. Nepřipojuj se, dokud nezjistíš proč.",
        FailureKind.IdentityUnverifiable => "Nejde ověřit, že je to opravdu tvůj server. Aplikace se nepřipojila.",
        FailureKind.NotEncrypted => "Aplikace se připojuje jen šifrovaně. Do spojení může někdo zasahovat.",
        FailureKind.HostKeyRejected => ChangedKeyAdvice,
        _ => "",
    };

    public static string Title(this EndKind end, ProfileKind kind) => (end, kind) switch
    {
        (EndKind.UserInitiated, _) => "Odpojeno",
        (EndKind.RemoteClosed, ProfileKind.Windows) => "Windows relaci ukončily",
        (EndKind.RemoteClosed, ProfileKind.Ssh) => "Terminál skončil",
        (EndKind.RemoteClosed, _) => "Vzdálený Mac relaci ukončil",
        (EndKind.ConnectionLost, _) => "Spojení se přerušilo",
        (EndKind.ProtocolViolation, _) => "Server poslal nečekanou odpověď",
        _ => "Relace skončila",
    };

    public static string Advice(this EndKind end, ProfileKind kind) => (end, kind) switch
    {
        (EndKind.RemoteClosed, ProfileKind.Windows) => "Účet se mohl odhlásit, počítač restartovat, nebo se k němu připojil někdo jiný.",
        (EndKind.RemoteClosed, ProfileKind.Ssh) => "Server zavřel příkazový řádek, třeba po příkazu exit.",
        (EndKind.RemoteClosed, _) => "Mohl se uspat, restartovat, nebo na něm někdo Sdílení obrazovky vypnul.",
        (EndKind.ConnectionLost, _) => "Zkontroluj síť nebo VPN a připoj se znovu.",
        (EndKind.ProtocolViolation, ProfileKind.Windows or ProfileKind.Ssh) => "Zkus se připojit znovu. Podrobnosti níže pomůžou, kdyby se to opakovalo.",
        (EndKind.ProtocolViolation, _) => "Zkus se připojit znovu. Pokud se to opakuje, mohla to způsobit aktualizace macOS.",
        _ => "",
    };

    /// <summary>Sdělení z běžící relace, nebo null, když pro uživatele nemá text.</summary>
    public static string? Text(this SessionNotice notice) => notice.Kind switch
    {
        NoticeKind.RemoteScreenLocked => "Obrazovka Macu je zamčená",
        NoticeKind.RemoteScreenUnlocked => "Obrazovka Macu je odemčená",
        NoticeKind.ControlDenied => "Mac povolil jen sledování, ne ovládání",
        NoticeKind.ControlAllowed => "Mac povolil ovládání",
        NoticeKind.SecureInputOn => "Mac čeká na heslo a chrání vstup z klávesnice",
        NoticeKind.Message => notice.Text,
        _ => null,
    };

    /// <summary>Proč se aplikace pro Windows k profilu nepřipojí, nebo null. Tunel se nesmí tiše obejít přímým
    /// spojením, proto se profil s ním odmítne, ať je zapsaný po staru, nebo odkazem, i na tunel, který neexistuje.</summary>
    public static string? Limitation(ConnectionProfile profile) => profile.UsesTunnel
        ? "Tohle připojení vede přes SSH tunel a ten umí zatím jen aplikace pro Apple. Jestli se k počítači dostaneš jinak, třeba přes VPN, vypni tunel v úpravě připojení."
        : null;

    /// <summary>Co se z exportu neuloží a proč, s počtem.</summary>
    public static string Text(this ImportSkip skip, int count) => skip switch
    {
        ImportSkip.NewerVersion => $"Položky z novější verze aplikace: {count}",
        ImportSkip.UnknownKind => $"Položky, které tahle verze nezná: {count}",
        ImportSkip.Invalid => $"Položky s neplatnými údaji: {count}",
        ImportSkip.UnreadableHere => $"Položky, které tu jsou v poškozeném nebo novějším souboru: {count}",
        ImportSkip.Key => $"SSH klíče, které neprošly kontrolou: {count}",
        ImportSkip.LongPassword => $"Hesla, která jsou moc dlouhá: {count}",
        ImportSkip.TunnelPassword => $"Hesla k SSH tunelu, ten aplikace pro Windows neumí: {count}",
        _ => $"Hesla, která patří jinému serveru nebo účtu: {count}",
    };
}
