import RemoteDesktopCore

extension ConnectionProfile.Kind {
    /// Pořadí v nabídkách.
    public static let listed: [ConnectionProfile.Kind] = [.windows, .macScreenSharing, .ssh]

    /// Název druhu připojení, všude v aplikaci stejný.
    public var title: String {
        switch self {
        case .windows: "Remote Desktop"
        case .macScreenSharing: "VNC / Apple Sharing"
        case .ssh: "Terminal / SSH"
        }
    }
}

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
    /// Názvy a rady se liší podle toho, k čemu se aplikace připojovala.
    public func title(for kind: ConnectionProfile.Kind) -> String {
        if kind == .ssh, case .permissionDenied = self { return "Server nespustil terminál" }
        guard kind == .windows else { return title }
        return switch self {
        case .hostKeyRejected: "Certifikát počítače nebyl schválen"
        case .permissionDenied: "Účet se nesmí přihlásit"
        case .unsupportedServer: "Počítač nenabízí bezpečné přihlášení"
        default: title
        }
    }

    public func advice(for kind: ConnectionProfile.Kind) -> String {
        if ConnectionAccess.Obstacle.isBehind(self), case .tunnelFailed(let text) = self { return text }
        if kind == .ssh {
            switch self {
            case .unreachable: return "Zkontroluj adresu, port a jestli na počítači běží SSH server. Na Macu je to Nastavení › Obecné › Sdílení › Vzdálené přihlášení."
            case .authenticationFailed: return "Zkontroluj jméno a heslo. Pro přihlášení klíčem přidej veřejný klíč z Přístupových údajů na server do souboru ~/.ssh/authorized_keys."
            case .permissionDenied: return "Přihlášení prošlo, ale účet na serveru nemá povolený terminál."
            case .timedOut: return "Zkus to znovu a zkontroluj, jestli port neblokuje firewall."
            default: break
            }
        }
        guard kind == .windows else { return advice }
        return switch self {
        case .unreachable: "Zkontroluj adresu, jestli počítač nespí a jestli má v Nastavení › Systém › Vzdálená plocha zapnutou Vzdálenou plochu. Windows Home ji nemá."
        case .timedOut: "Počítač se může právě probouzet nebo je síť přetížená. Zkus to znovu."
        case .authenticationFailed: "Zadej jméno a heslo účtu ve Windows. U účtu Microsoft je jméno celý e-mail a heslo nejde nahradit kódem PIN."
        case .permissionDenied: "Účet je zakázaný, zamčený, má prošlé heslo nebo nemá povolené přihlášení přes Vzdálenou plochu."
        case .hostKeyRejected: "Bez schváleného certifikátu se aplikace nepřipojí. Pokud se změnil oprávněně, zapomeň ten starý v úpravě připojení."
        case .unsupportedServer: "Aplikace vyžaduje ověření na úrovni sítě (NLA). Zapni ho ve Windows v nastavení Vzdálené plochy."
        case .protocolViolation: "Zkus to znovu. Podrobnosti níže pomůžou, kdyby se to opakovalo."
        default: advice
        }
    }

    var title: String {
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

    var advice: String {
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
        // Celé vysvětlení je už v radě.
        if ConnectionAccess.Obstacle.isBehind(self) { return nil }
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
    public func title(for kind: ConnectionProfile.Kind) -> String {
        if case .remoteClosed = self {
            if kind == .windows { return "Windows relaci ukončily" }
            if kind == .ssh { return "Terminál skončil" }
        }
        return title
    }

    /// Důvod od vzdáleného počítače, pokud ho uvedl.
    public var detail: String? {
        switch self {
        case .remoteClosed(let detail): detail
        case .connectionLost(let detail), .protocolViolation(let detail): detail.isEmpty ? nil : detail
        case .userInitiated, .mediaStalled: nil
        }
    }

    var title: String {
        switch self {
        case .userInitiated: "Odpojeno"
        case .remoteClosed: "Vzdálený Mac relaci ukončil"
        case .connectionLost: "Spojení se přerušilo"
        case .mediaStalled: "Obraz přestal přicházet"
        case .protocolViolation: "Server poslal nečekanou odpověď"
        }
    }
}
