import CommonCrypto
import CryptoKit
import Foundation
import Security

/// Proč soubor s připojeními nejde vytvořit nebo otevřít. Text nikdy neobsahuje nic z obsahu.
public enum ArchiveError: Error, LocalizedError, Equatable {
    case notAnArchive
    case newer
    case tooLarge
    /// Obálka je poškozená, nebo má nastavení šifry, které aplikace nepřijme.
    case unsupported
    case wrongPassword
    /// Heslo souhlasí, ale obsah nemá platnou strukturu.
    case unreadable
    /// Heslo pro export je moc krátké.
    case weakPassword
    /// Víc položek, než kolik jich import přijme.
    case tooMany(what: String, most: Int)
    case cancelled

    public var errorDescription: String? {
        switch self {
        case .notAnArchive: "Tohle není soubor s připojeními z RemoteApps."
        case .newer: "Soubor vytvořila novější verze aplikace. Nejdřív aktualizuj tuhle."
        case .tooLarge: "Soubor je moc velký, export má nejvýš 16 MB."
        case .unsupported: "Soubor je poškozený, nebo je zašifrovaný způsobem, který aplikace neumí."
        case .wrongPassword: "Heslo nesouhlasí, nebo je soubor poškozený."
        case .unreadable: "Heslo souhlasí, ale obsah souboru nejde přečíst. Nic se neuložilo."
        case .weakPassword: "Heslo musí mít aspoň \(ArchiveFile.shortestPassword) znaků."
        case .tooMany(let what, let most): "Do exportu se vejde nejvýš \(most) \(what) a v aplikaci jich je víc. Nic se neuložilo."
        case .cancelled: "Zrušeno."
        }
    }
}

/// Zašifrovaná obálka exportu podle docs/FORMAT.md.
public struct ArchiveFile: Sendable, Equatable {
    public static let fileExtension = "remoteapps"
    public static let largest = 16 * 1024 * 1024
    public static let shortestPassword = 8

    static let iterations = 600_000
    private static let format = "remoteapps-export", derivation = "pbkdf2-hmac-sha256", algorithm = "aes-256-gcm"

    private struct Envelope: Codable {
        struct KDF: Codable { var name: String, iterations: Int, salt: Data }
        struct Cipher: Codable { var name: String, nonce: Data }
        var format: String
        var version: Int
        var kdf: KDF
        var cipher: Cipher
        var data: Data
    }

    private struct Header: Decodable { var format: String, version: Int }

    let iterations: Int
    let salt: Data
    let nonce: Data
    /// Šifrovaný obsah a za ním 16 bajtů značky.
    let data: Data

    /// Jestli heslo stačí pro export.
    public static func isLongEnough(_ password: String) -> Bool { normalized(password).count >= shortestPassword }

    /// Zkontroluje všechno, co jde bez hesla, hlavně počet kol: určuje ho cizí soubor.
    public init(_ file: Data) throws(ArchiveError) {
        guard file.count <= Self.largest else { throw .tooLarge }
        guard let header = try? JSONDecoder().decode(Header.self, from: file), header.format == Self.format else { throw .notAnArchive }
        // Novější verze může mít všechno ostatní jinak.
        if header.version > 1 { throw .newer }
        guard header.version == 1, let envelope = try? JSONDecoder().decode(Envelope.self, from: file),
              envelope.kdf.name == Self.derivation, (100_000...5_000_000).contains(envelope.kdf.iterations), (16...64).contains(envelope.kdf.salt.count),
              envelope.cipher.name == Self.algorithm, envelope.cipher.nonce.count == 12, envelope.data.count >= 16
        else { throw .unsupported }
        (iterations, salt, nonce, data) = (envelope.kdf.iterations, envelope.kdf.salt, envelope.cipher.nonce, envelope.data)
    }

    /// Odvození klíče je schválně pomalé, proto běží mimo hlavní vlákno.
    @concurrent
    func decrypt(password: String) async throws(ArchiveError) -> Data {
        let key = try Self.key(password: password, salt: salt, iterations: iterations)
        do {
            let box = try AES.GCM.SealedBox(nonce: AES.GCM.Nonce(data: nonce), ciphertext: data.dropLast(16), tag: data.suffix(16))
            return try AES.GCM.open(box, using: key, authenticating: Self.authenticated(iterations))
        } catch {
            throw .wrongPassword
        }
    }

    /// Zašifruje obsah s novou solí a nonce.
    @concurrent
    static func encrypt(_ content: Data, password: String) async throws(ArchiveError) -> Data {
        guard isLongEnough(password) else { throw .weakPassword }
        var salt = Data(count: 16)
        guard salt.withUnsafeMutableBytes({ SecRandomCopyBytes(kSecRandomDefault, $0.count, $0.baseAddress!) }) == errSecSuccess else { throw .unsupported }
        let key = try key(password: password, salt: salt, iterations: iterations)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        guard let box = try? AES.GCM.seal(content, using: key, authenticating: authenticated(iterations)),
              let file = try? encoder.encode(Envelope(
                  format: format, version: 1, kdf: .init(name: derivation, iterations: iterations, salt: salt),
                  cipher: .init(name: algorithm, nonce: Data(box.nonce)), data: box.ciphertext + box.tag
              )) else { throw .unsupported }
        guard file.count <= largest else { throw .tooLarge }
        return file
    }

    /// Parametry, které jsou v souboru nešifrované, ale nikdo je nesmí změnit.
    private static func authenticated(_ iterations: Int) -> Data { Data("\(format)/1/\(derivation)/\(iterations)/\(algorithm)".utf8) }

    /// Mac a Windows skládají háčky a čárky různě; stejné heslo musí dát stejný klíč.
    private static func normalized(_ password: String) -> String { password.precomposedStringWithCanonicalMapping }

    private static func key(password: String, salt: Data, iterations: Int) throws(ArchiveError) -> SymmetricKey {
        var password = Array(normalized(password).utf8)
        var key = [UInt8](repeating: 0, count: 32)
        defer {
            password.withUnsafeMutableBytes { _ = memset_s($0.baseAddress, $0.count, 0, $0.count) }
            key.withUnsafeMutableBytes { _ = memset_s($0.baseAddress, $0.count, 0, $0.count) }
        }
        let status = password.withUnsafeBytes { password in
            salt.withUnsafeBytes { salt in
                CCKeyDerivationPBKDF(
                    CCPBKDFAlgorithm(kCCPBKDF2), password.baseAddress?.assumingMemoryBound(to: CChar.self), password.count,
                    salt.baseAddress?.assumingMemoryBound(to: UInt8.self), salt.count, CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), UInt32(iterations), &key, key.count
                )
            }
        }
        // Prázdné heslo některé verze systému odmítnou; soubor s ním nikdo nevyrobil.
        guard status == kCCSuccess else { throw .wrongPassword }
        return SymmetricKey(data: key)
    }
}
