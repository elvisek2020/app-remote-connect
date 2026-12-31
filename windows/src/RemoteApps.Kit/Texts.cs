using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

/// <summary>České texty ke stavům, které vrací jádro.</summary>
public static class Texts
{
    public static string Title(this ConnectionPhase phase) => phase switch
    {
        ConnectionPhase.OpeningTunnel => "Otevírám SSH tunel",
        ConnectionPhase.ReachingHost => "Hledám počítač",
        ConnectionPhase.Negotiating => "Domlouvám spojení",
        ConnectionPhase.Authenticating => "Přihlašuji",
        ConnectionPhase.PreparingDisplays => "Připravuji obraz",
        _ => "Připojuji",
    };

    /// <summary>Co s tím, když krok trvá dlouho.</summary>
    public static string Advice(this ConnectionPhase phase) => phase switch
    {
        ConnectionPhase.OpeningTunnel => "Spojuji se se SSH serverem.",
        ConnectionPhase.ReachingHost => "Mac, který spí, se může chvíli probouzet.",
        ConnectionPhase.Negotiating => "Mac odpověděl, domlouvám s ním zabezpečení.",
        ConnectionPhase.Authenticating => "Ověřuji heslo i totožnost Macu.",
        ConnectionPhase.PreparingDisplays => "Přihlášení prošlo, čekám na první obraz.",
        _ => "",
    };

    public static string Title(this FailureKind failure) => failure switch
    {
        FailureKind.Unreachable => "Počítač neodpovídá",
        FailureKind.TimedOut => "Spojení trvalo příliš dlouho",
        FailureKind.AuthenticationFailed => "Přihlášení se nezdařilo",
        FailureKind.PermissionDenied => "Účet nesmí sdílet obrazovku",
        FailureKind.UnsupportedServer => "Server nenabízí bezpečné přihlášení",
        FailureKind.OtherProtocol => "Tohle není Mac se Sdílením obrazovky",
        FailureKind.Busy => "Obrazovku už používá jiné připojení",
        FailureKind.ProtocolViolation => "Server poslal nečekanou odpověď",
        FailureKind.ServerNotAuthenticated or FailureKind.IdentityUnverifiable => "Počítač neprokázal svou totožnost",
        FailureKind.NotEncrypted => "Spojení by nebylo šifrované",
        FailureKind.Cancelled => "Připojení zrušeno",
        _ => "Připojení se nezdařilo",
    };

    public static string Advice(this FailureKind failure) => failure switch
    {
        FailureKind.Unreachable =>
            "Zkontroluj adresu, jestli je tenhle počítač ve stejné síti nebo VPN jako Mac, jestli Mac nespí a jestli má v Nastavení › Obecné › Sdílení zapnuté Sdílení obrazovky.",
        FailureKind.TimedOut => "Mac může právě usínat nebo je síť přetížená. Zkus to znovu.",
        FailureKind.AuthenticationFailed =>
            "Zadej jméno a heslo účtu na vzdáleném Macu, ne účtu ve Windows. Účet musí mít povolené sdílení obrazovky.",
        FailureKind.PermissionDenied => "Povol účet na vzdáleném Macu v Nastavení › Obecné › Sdílení › Sdílení obrazovky.",
        FailureKind.UnsupportedServer =>
            "Aplikace se přihlašuje jen způsobem, při kterém Mac prokáže, že zná heslo k účtu. Zkontroluj na něm Sdílení obrazovky a nainstaluj aktualizace macOS.",
        FailureKind.OtherProtocol => "Aplikace pro Windows zatím umí jen Sdílení obrazovky macOS, ne ostatní servery VNC.",
        FailureKind.Busy => "Odpoj druhé připojení, nebo to zkus za chvíli.",
        FailureKind.ProtocolViolation => "Zkus to znovu. Pokud se to opakuje, mohla to způsobit aktualizace macOS.",
        FailureKind.ServerNotAuthenticated =>
            "Protistrana nezná heslo k účtu, takže to nejspíš není tvůj Mac. Nepřipojuj se, dokud nezjistíš proč.",
        FailureKind.IdentityUnverifiable =>
            "Server nenabízí přihlášení, při kterém by dokázal, že je to tvůj Mac. Heslo nebylo odesláno.",
        FailureKind.NotEncrypted => "Mac šifruje vždy, takže do spojení může někdo zasahovat. Aplikace se nepřipojila.",
        _ => "",
    };

    public static string Title(this EndKind end) => end switch
    {
        EndKind.UserInitiated => "Odpojeno",
        EndKind.RemoteClosed => "Vzdálený Mac relaci ukončil",
        EndKind.ConnectionLost => "Spojení se přerušilo",
        EndKind.ProtocolViolation => "Server poslal nečekanou odpověď",
        _ => "Relace skončila",
    };

    public static string Advice(this EndKind end) => end switch
    {
        EndKind.RemoteClosed => "Mohl se uspat, restartovat, nebo na něm někdo Sdílení obrazovky vypnul.",
        EndKind.ConnectionLost => "Zkontroluj síť nebo VPN a připoj se znovu.",
        EndKind.ProtocolViolation => "Zkus se připojit znovu. Pokud se to opakuje, mohla to způsobit aktualizace macOS.",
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
    /// spojením, proto se profil s ním odmítne.</summary>
    public static string? Limitation(ConnectionProfile profile) => profile switch
    {
        { Kind: ProfileKind.Windows } => "Vzdálenou plochu Windows umí zatím jen aplikace pro Apple.",
        { Kind: ProfileKind.Ssh } => "Terminál SSH umí zatím jen aplikace pro Apple.",
        { Kind: ProfileKind.MacScreenSharing, Tunnel: not null } => "SSH tunel umí zatím jen aplikace pro Apple. Vypni ho v úpravě připojení, nebo použij VPN.",
        _ => null,
    };
}
