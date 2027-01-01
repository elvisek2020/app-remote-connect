import Foundation

/// Adresa webového odkazu podle docs/FORMAT.md. Otevírá ji prohlížeč, takže smí být jen `http` a `https`.
public struct WebLink: Sendable, Hashable {
    static let longest = 2048

    /// K předání prohlížeči přes systémové rozhraní.
    public let url: URL
    public let host: String
    public let port: UInt16

    /// Nil, když adresa odkazem být nesmí.
    public init?(_ text: String) {
        guard ConnectionImport.isPlain(text, upTo: Self.longest), let scheme = ["https://", "http://"].first(where: { text.lowercased().hasPrefix($0) }) else { return nil }
        let server = text.dropFirst(scheme.count).prefix { !"/?#\\".contains($0) }
        // Jméno a heslo před zavináčem se odmítnou i prázdné. Zakódovaný znak by v seznamu ukázal jiný server, než jaký se otevře.
        guard !server.isEmpty, !server.contains(where: { "@%".contains($0) || $0.isWhitespace }),
              let url = URL(string: text, encodingInvalidCharacters: true), url.user() == nil, url.password() == nil,
              let host = url.host(percentEncoded: false), !host.isEmpty, host.isHost else { return nil }
        guard let port = url.port.map({ UInt16(exactly: $0) }) ?? (scheme == "https://" ? 443 : 80), port != 0 else { return nil }
        (self.url, self.host, self.port) = (url, host, port)
    }

    /// Doplní `https://`, když ho uživatel nenapsal.
    public static func completed(_ text: String) -> String {
        let text = text.trimmed
        // Dvojtečka a lomítka až za cestou patří odkazu uvnitř odkazu, ne schématu.
        let hasScheme = text.range(of: "://").map { scheme in !text[..<scheme.lowerBound].contains { "/?#".contains($0) } } ?? false
        return text.isEmpty || hasScheme ? text : "https://\(text)"
    }
}
