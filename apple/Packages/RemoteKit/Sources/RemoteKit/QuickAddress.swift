import Darwin
import Foundation

/// Adresa z rychlého připojení: `[účet@]server[:port]`, nebo `ssh://`, `rdp://` a `vnc://`.
public struct QuickAddress: Sendable, Hashable {
    public enum Reading: Sendable, Hashable {
        case address(QuickAddress)
        /// Ještě není dopsaná, takže není na co si stěžovat.
        case unfinished
        /// Co je na ní špatně, pro uživatele. Heslo z adresy v tom nikdy není.
        case invalid(String)
    }

    /// Odhad; nil, když ho z adresy nejde poznat.
    public var kind: ConnectionProfile.Kind?
    public var username: String
    public var host: String
    /// Nil je obvyklý port vybraného druhu.
    public var port: UInt16?

    /// Dočasné připojení. V seznamu není, dokud ho uživatel neuloží. SSH potřebuje účet předem, jinak `isComplete` není pravda.
    public func profile(_ kind: ConnectionProfile.Kind) -> ConnectionProfile {
        ConnectionProfile(kind: kind, host: host, port: port, username: username)
    }

    public static func read(_ text: String) -> Reading {
        var rest = text.trimmed[...], kind: ConnectionProfile.Kind?
        let scheme = rest.range(of: "://")
        if let scheme {
            switch rest[..<scheme.lowerBound].lowercased() {
            case "ssh": kind = .ssh
            case "rdp": kind = .windows
            case "vnc": kind = .macScreenSharing
            default: return .invalid("Takovou adresu aplikace neotevře. Použij ssh://, rdp:// nebo vnc://.")
            }
            rest = rest[scheme.upperBound...]
            if rest.hasSuffix("/") { rest.removeLast() }
        }

        // Účet může být e-mail, takže server začíná až za posledním zavináčem.
        let at = rest.lastIndex(of: "@"), server = at.map { rest[rest.index(after: $0)...] } ?? rest
        var username = at.map { String(rest[..<$0]).trimmed } ?? ""
        if username.contains(":") { return .invalid("Heslo do adresy nepatří. Aplikace se na něj zeptá při připojování.") }
        if scheme != nil { username = username.removingPercentEncoding ?? username }
        guard ConnectionImport.isAccount(username) else { return .invalid("Jméno účtu nejde použít.") }
        if server.isEmpty { return .unfinished }

        let notAnAddress = Reading.invalid("Tohle není adresa počítače.")
        let host: Substring, port: Substring
        if server.first == "[" {
            guard let end = server.firstIndex(of: "]") else { return .unfinished }
            (host, port) = (server[server.index(after: server.startIndex)..<end], server[server.index(after: end)...])
            guard isIPv6(host), port.isEmpty || port.first == ":" else { return notAnAddress }
        } else {
            let colon = server.firstIndex(of: ":")
            guard colon == server.lastIndex(of: ":") else { return .invalid("Adresu IPv6 napiš do hranatých závorek, třeba [2001:db8::1]:22.") }
            (host, port) = colon.map { (server[..<$0], server[$0...]) } ?? (server, "")
            guard !host.isEmpty, !host.contains(where: { "/\\?#[]%<>\"'".contains($0) }) else { return notAnAddress }
        }
        guard String(host).isHost else { return notAnAddress }

        var number: UInt16?
        if !port.isEmpty {
            let digits = port.dropFirst()
            if digits.isEmpty { return .unfinished }
            // Převod by přijal i znaménko.
            guard digits.utf8.allSatisfy({ (48...57).contains($0) }), let parsed = UInt16(digits), parsed != 0 else { return .invalid("Port musí být číslo od 1 do 65535.") }
            number = parsed
        }
        let guess: ConnectionProfile.Kind? = switch number {
        case 22: .ssh
        case 3389: .windows
        case 5900: .macScreenSharing
        default: username.isEmpty ? nil : .ssh
        }
        return .address(QuickAddress(kind: kind ?? guess, username: username, host: String(host), port: number))
    }

    /// Jestli text z hledání vypadá spíš jako adresa než jako název.
    public static func isLikely(_ text: String) -> Bool {
        guard case .address(let address) = read(text) else { return false }
        return address.kind != nil || !address.username.isEmpty || address.port != nil || address.host.contains { ".:".contains($0) } || address.host == "localhost"
    }

    /// Za procentem smí být rozhraní, třeba `fe80::1%en0`.
    private static func isIPv6(_ text: Substring) -> Bool {
        let parts = text.split(separator: "%", omittingEmptySubsequences: false)
        guard parts.count <= 2, parts.count == 1 || !parts[1].isEmpty && parts[1].utf8.allSatisfy({ Character(Unicode.Scalar($0)).isLetter || Character(Unicode.Scalar($0)).isNumber }) else { return false }
        var address = in6_addr()
        return inet_pton(AF_INET6, String(parts[0]), &address) == 1
    }
}
