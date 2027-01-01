import RdpBackend
import RemoteDesktopCore

extension UnavailableReason {
    static let sessionText = "Jde to, jen když je relace připojená."

    /// Proč něco v relaci k Macu teď nejde.
    var text: String {
        switch self {
        case .notSupportedByBackend, .notSupportedByServer: "Tenhle Mac to v téhle relaci nenabízí."
        case .tunnelled: "Přes SSH tunel to nejde."
        case .requiresMode(.standard): "Jde to jen v režimu obrazu Standardní. Změníš ho v úpravě připojení."
        case .requiresMode: "V tomhle režimu obrazu to nejde."
        case .notPermitted: "Účet na Macu na to nemá právo."
        case .notSupportedByDevice: "Tohle zařízení to neumí."
        // U Macu se týká jen zakrytí obrazovky.
        case .notConfigured: "Na Macu zapni Nastavení › Obecné › Sdílení › Vzdálená správa."
        case .unreliableNetwork, .mediaBlocked, .lowBandwidth: "Síť na to není dost dobrá."
        case .remoteScreenLocked: "Obrazovka Macu je zamčená. Nejdřív se přihlas."
        }
    }
}

extension ConnectionProfile.Kind {
    /// Pořadí v nabídkách.
    public static let listed: [ConnectionProfile.Kind] = [.windows, .macScreenSharing, .ssh, .web]

    /// Název druhu připojení, všude v aplikaci stejný.
    public var title: String {
        switch self {
        case .windows: "Remote Desktop"
        case .macScreenSharing: "VNC / Apple Sharing"
        case .ssh: "Terminal / SSH"
        case .web: "Web"
        }
    }
}

extension SyncModel {
    /// Upozornění do seznamu a okna synchronizace. Nil, když žádná položka z novější verze není.
    public var newerItemsText: String? {
        let count = newerItemCount
        return count == 0 ? nil : Self.newerItemsText(count)
    }

    static func newerItemsText(_ count: Int) -> String {
        let items = switch count {
        case 1: "1 položka je"
        case 2...4: "\(count) položky jsou"
        default: "\(count) položek je"
        }
        return "\(items) z novější verze. Aktualizuj aplikaci."
    }
}

/// Server Windows posílá klienta na jiný počítač. Aplikace za ním nejde a knihovna k tomu dává celé vysvětlení i s adresou.
private enum Redirection {
    static let title = "Server předává připojení jinému počítači"

    static func text(_ detail: String) -> String? { RdpBackend.isRedirection(detail) ? detail : nil }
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
        if redirection != nil { return Redirection.title }
        if kind == .ssh, case .permissionDenied = self { return "Server nespustil terminál" }
        if kind == .ssh, case .unsupportedServer = self { return "Server neumí přenášet soubory" }
        guard kind == .windows else { return title }
        return switch self {
        case .hostKeyRejected: "Certifikát počítače nebyl schválen"
        case .permissionDenied: "Účet se nesmí přihlásit"
        case .unsupportedServer: "Počítač nenabízí bezpečné přihlášení"
        default: title
        }
    }

    public func advice(for kind: ConnectionProfile.Kind) -> String {
        if let redirection { return redirection }
        if ConnectionAccess.Obstacle.isBehind(self), case .tunnelFailed(let text) = self { return text }
        if kind == .ssh {
            switch self {
            case .unreachable: return "Zkontroluj adresu, port a jestli na počítači běží SSH server. Na Macu je to Nastavení › Obecné › Sdílení › Vzdálené přihlášení."
            case .authenticationFailed: return "Zkontroluj jméno a heslo. Pro přihlášení klíčem přidej veřejný klíč z Přístupových údajů na server do souboru ~/.ssh/authorized_keys."
            case .permissionDenied: return "Přihlášení prošlo, ale účet na serveru nemá povolený terminál."
            case .unsupportedServer: return "Přihlášení prošlo, ale server nemá zapnutý SFTP. U OpenSSH je to řádek Subsystem sftp v souboru sshd_config."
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

    /// Vysvětlení, když server posílá jinam.
    var redirection: String? { if case .protocolViolation(let detail) = self { Redirection.text(detail) } else { nil } }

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
        if ConnectionAccess.Obstacle.isBehind(self) || redirection != nil { return nil }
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
    /// Vysvětlení, když server posílá jinam.
    public var redirection: String? { if case .protocolViolation(let detail) = self { Redirection.text(detail) } else { nil } }

    public func title(for kind: ConnectionProfile.Kind) -> String {
        if redirection != nil { return Redirection.title }
        if case .remoteClosed = self {
            if kind == .windows { return "Windows relaci ukončily" }
            if kind == .ssh { return "Terminál skončil" }
        }
        return title
    }

    /// Důvod od vzdáleného počítače, pokud ho uvedl.
    public var detail: String? {
        if redirection != nil { return nil }
        return switch self {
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
