import RemoteDesktopCore

/// České texty ke stavům, které vrací knihovna.
extension ConnectionPhase {
    public var text: String {
        switch self {
        case .openingTunnel: "Otevírám SSH tunel"
        case .reachingHost: "Hledám počítač"
        case .negotiating: "Domlouvám spojení"
        case .authenticating: "Přihlašuji"
        case .waitingForRemoteUser: "Čekám na souhlas uživatele u počítače"
        case .preparingDisplays: "Připravuji obraz"
        case .startingMedia: "Spouštím video"
        }
    }
}

extension ConnectionFailure {
    public var title: String {
        switch self {
        case .unreachable: "Počítač neodpovídá"
        case .timedOut: "Spojení trvalo příliš dlouho"
        case .authenticationFailed: "Přihlášení se nezdařilo"
        case .permissionDenied: "Účet nesmí sdílet obrazovku"
        case .hostKeyRejected: "SSH server nebyl ověřen"
        case .localNetworkDenied: "Chybí přístup k místní síti"
        case .tunnelFailed: "SSH tunel se nepodařilo otevřít"
        case .unsupportedServer: "Server nenabízí bezpečné přihlášení"
        case .otherProtocol: "Tohle není Mac se Sdílením obrazovky"
        case .modeUnavailable: "Zvolený režim obrazu není k dispozici"
        case .busy: "Obrazovku už používá jiné připojení"
        case .protocolViolation: "Server poslal nečekanou odpověď"
        case .serverNotAuthenticated, .identityUnverifiable: "Počítač neprokázal svou totožnost"
        case .notEncrypted: "Spojení by nebylo šifrované"
        case .cancelled: "Připojení zrušeno"
        }
    }

    public var advice: String {
        switch self {
        case .unreachable: "Zkontroluj adresu, jestli Mac nespí a jestli má v Nastavení › Obecné › Sdílení zapnuté Sdílení obrazovky."
        case .timedOut: "Mac může právě usínat nebo je síť přetížená. Zkus to znovu."
        case .authenticationFailed: "Zadej jméno a heslo účtu na vzdáleném Macu. Účet musí mít povolené sdílení obrazovky."
        case .permissionDenied: "Povol účet na vzdáleném Macu v Nastavení › Obecné › Sdílení › Sdílení obrazovky."
        case .hostKeyRejected: "Bez ověřeného klíče se aplikace nepřipojí. Pokud se klíč serveru změnil oprávněně, zapomeň ten starý v úpravě připojení."
        case .localNetworkDenied: "Povol ji v Nastavení › Soukromí a zabezpečení › Místní síť a zkus to znovu."
        case .tunnelFailed: "Zkontroluj adresu SSH serveru a jestli je na něm zapnuté Vzdálené přihlášení."
        case .unsupportedServer: "Aplikace se přihlašuje jen způsobem, při kterém Mac prokáže, že zná heslo k účtu. Zkontroluj na něm Sdílení obrazovky a nainstaluj aktualizace macOS."
        case .otherProtocol: "Aplikace zatím umí jen Sdílení obrazovky macOS, ne ostatní servery VNC."
        case .modeUnavailable: "Přepni v úpravě připojení režim obrazu na Standardní."
        case .busy: "Odpoj druhé připojení, nebo to zkus za chvíli."
        case .protocolViolation: "Zkus to znovu. Pokud se to opakuje, mohla to způsobit aktualizace macOS."
        case .serverNotAuthenticated: "Protistrana nezná heslo k účtu, takže to nejspíš není tvůj Mac. Nepřipojuj se, dokud nezjistíš proč."
        case .identityUnverifiable: "Server nenabízí přihlášení, při kterém by dokázal, že je to tvůj Mac. Heslo nebylo odesláno."
        case .notEncrypted: "Mac šifruje vždy, takže do spojení může někdo zasahovat. Aplikace se nepřipojila."
        case .cancelled: ""
        }
    }

    /// Text od knihovny nebo serveru, pokud nějaký je.
    public var detail: String? {
        let text: String? = switch self {
        case .unreachable(_, let detail), .tunnelFailed(let detail), .unsupportedServer(let detail), .otherProtocol(let detail),
             .busy(let detail), .protocolViolation(let detail), .serverNotAuthenticated(let detail),
             .identityUnverifiable(let detail), .notEncrypted(let detail): detail
        case .authenticationFailed(let detail), .permissionDenied(let detail): detail
        default: nil
        }
        return text?.isEmpty == false ? text : nil
    }
}

extension DisconnectReason {
    public var title: String {
        switch self {
        case .userInitiated: "Odpojeno"
        case .remoteClosed: "Vzdálený Mac relaci ukončil"
        case .connectionLost: "Spojení se přerušilo"
        case .mediaStalled: "Obraz přestal přicházet"
        case .protocolViolation: "Server poslal nečekanou odpověď"
        }
    }
}
