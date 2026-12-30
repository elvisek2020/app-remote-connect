import CryptoKit
import Foundation
import Security
import SwiftSSH2
import Synchronization

/// Co se o importovaném klíči smí ukázat. Tajná část tu není.
public struct SSHKeyInfo: Codable, Sendable, Hashable, Identifiable {
    public var id: UUID
    public var name: String
    /// Například „ssh-ed25519“.
    public var algorithm: String
    /// Veřejný klíč ve tvaru, jaký používá SSH.
    public var publicKey: Data
    /// Klíč je chráněný heslem, které uživatel nechtěl uložit.
    public var asksForPassphrase: Bool

    /// Otisk ve stejném tvaru, jaký vypíše `ssh-keygen -lf`.
    public var fingerprint: String {
        "SHA256:" + Data(SHA256.hash(data: publicKey)).base64EncodedString().replacingOccurrences(of: "=", with: "")
    }

    public var authorizedKeysLine: String { Self.authorizedKeysLine(algorithm: algorithm, publicKey: publicKey, comment: name) }

    /// Řádek do souboru `~/.ssh/authorized_keys`.
    static func authorizedKeysLine(algorithm: String, publicKey: Data, comment: String) -> String {
        let comment = comment.filter { $0.isLetter || $0.isNumber || "-_.@".contains($0) }
        return "\(algorithm) \(publicKey.base64EncodedString()) \(comment.isEmpty ? "RemoteApps" : comment)"
    }
}

public struct ImportedSSHKey: Sendable {
    public var info: SSHKeyInfo
    /// Soubor s klíčem tak, jak ho uživatel vybral; chráněný heslem zůstává zašifrovaný.
    var file: Data
    var passphrase: String?
}

public enum SSHKeyImportError: Error, LocalizedError, Equatable {
    case tooLarge
    case notAKey
    case publicKey
    case putty
    case hardwareKey
    case unsupported
    case damaged
    case tooSlow
    case passphrase
    case duplicate(name: String)

    public var errorDescription: String? {
        switch self {
        case .tooLarge, .notAKey: "Tohle není soukromý SSH klíč. Hledej soubor, který začíná řádkem BEGIN a slovy PRIVATE KEY, třeba id_ed25519 nebo id_rsa."
        case .publicKey: "Tohle je veřejný klíč. Potřebuješ soukromý, bývá vedle něj ve stejně pojmenovaném souboru bez přípony .pub."
        case .putty: "Klíče PuTTY aplikace neumí. Otevři ho v PuTTYgen, zvol Conversions › Export OpenSSH key a importuj výsledný soubor."
        case .hardwareKey: "Tento klíč potřebuje bezpečnostní klíč, třeba YubiKey. Ty aplikace zatím neumí."
        case .unsupported: "Tento druh klíče aplikace neumí. Podporuje Ed25519, RSA a ECDSA."
        case .damaged: "Soubor s klíčem je poškozený. Zkus ho zkopírovat znovu."
        case .tooSlow: "Heslo ke klíči je chráněné tak náročně, že by přihlášení trvalo moc dlouho. Na počítači, kde klíč máš, spusť ssh-keygen -p -a 100 -f a cestu ke klíči, a pak ho importuj znovu."
        case .passphrase: "Heslo ke klíči nesouhlasí, nebo je klíč zašifrovaný způsobem, který aplikace neumí."
        case .duplicate(let name): "Tento klíč už v aplikaci je pod názvem \(name)."
        }
    }
}

/// Soubor se soukromým klíčem před importem.
public struct SSHKeyFile: Sendable, Equatable {
    public static let largest = 64 * 1024
    /// Kolik kol odvození klíče z hesla je ještě únosných i na starším iPhonu. ssh-keygen jich dává 24.
    static let mostRounds = 1000

    /// Jen část s klíčem, s jednotnými konci řádků.
    let contents: Data
    /// Bez hesla ho nejde otevřít.
    public let isEncrypted: Bool

    public init(_ data: Data) throws(SSHKeyImportError) {
        guard data.count <= Self.largest else { throw .tooLarge }
        let lines = String(decoding: data, as: UTF8.self).split(omittingEmptySubsequences: false, whereSeparator: \.isNewline)
            .map { $0.trimmingCharacters(in: .whitespaces.union(CharacterSet(charactersIn: "\u{FEFF}\0"))) }
        guard let start = lines.firstIndex(where: { $0.hasPrefix("-----BEGIN ") && $0.hasSuffix("PRIVATE KEY-----") }),
              let end = lines[start...].firstIndex(of: lines[start].replacingOccurrences(of: "BEGIN", with: "END"))
        else {
            if lines.contains(where: { $0.hasPrefix("PuTTY-User-Key-File-") }) { throw .putty }
            if lines.contains(where: Self.isPublicKey) { throw .publicKey }
            throw .notAKey
        }
        let body = lines[(start + 1)..<end]
        if lines[start].contains("OPENSSH") {
            let base64 = body.joined()
            guard let header = OpenSSHHeader(base64: base64) else { throw .damaged }
            if header.algorithm.hasPrefix("sk-") { throw .hardwareKey }
            if header.algorithm == "ssh-dss" { throw .unsupported }
            isEncrypted = header.cipher != "none"
            if isEncrypted {
                // Knihovna by se na takovém souboru zhroutila.
                guard header.kdf == "bcrypt", !header.salt.isEmpty, header.rounds > 0 else { throw .damaged }
                guard header.rounds <= Self.mostRounds else { throw .tooSlow }
            }
            // Z delších řádků, než jaké píše ssh-keygen, knihovna ztrácí znaky.
            let wrapped = stride(from: 0, to: base64.utf8.count, by: 70).map { String(decoding: base64.utf8.dropFirst($0).prefix(70), as: UTF8.self) }
            contents = Data(([lines[start]] + wrapped + [lines[end], ""]).joined(separator: "\n").utf8)
        } else {
            if lines[start].contains("BEGIN DSA") { throw .unsupported }
            contents = Data((lines[start...end].joined(separator: "\n") + "\n").utf8)
            isEncrypted = lines[start].contains("ENCRYPTED") || body.contains { $0.hasPrefix("Proc-Type:") && $0.contains("ENCRYPTED") }
        }
    }

    private static func isPublicKey(_ line: String) -> Bool {
        ["ssh-", "ecdsa-sha2-", "sk-"].contains { line.hasPrefix($0) } && line.contains(" AAAA")
            || line.hasPrefix("-----BEGIN ") && line.hasSuffix("PUBLIC KEY-----") || line == "---- BEGIN SSH2 PUBLIC KEY ----"
    }

    /// Otevře klíč a připraví ho k uložení. Heslo se ukládá, jen když si to uživatel přeje.
    ///
    /// Odvození klíče z hesla je schválně pomalé, proto běží mimo hlavní vlákno.
    @concurrent
    public func unlocked(name: String, passphrase: String?, savesPassphrase: Bool) async throws(SSHKeyImportError) -> ImportedSSHKey {
        let passphrase = isEncrypted ? passphrase ?? "" : nil
        if passphrase?.isEmpty == true { throw .passphrase }
        let key: (algorithm: String, publicKey: Data)
        do {
            key = try SSHPrivateKeyFile.publicKey(of: contents, passphrase: passphrase)
        } catch {
            throw isEncrypted ? .passphrase : .unsupported
        }
        guard key.algorithm == "ssh-ed25519" || key.algorithm == "ssh-rsa" || key.algorithm.hasPrefix("ecdsa-sha2-") else { throw .unsupported }
        let name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        return ImportedSSHKey(
            info: SSHKeyInfo(
                id: UUID(), name: name.isEmpty ? "SSH klíč" : name, algorithm: key.algorithm, publicKey: key.publicKey,
                asksForPassphrase: isEncrypted && !savesPassphrase
            ),
            file: contents, passphrase: savesPassphrase ? passphrase : nil
        )
    }
}

/// Nešifrovaný začátek souboru ve formátu OpenSSH.
private struct OpenSSHHeader {
    let cipher: String
    let kdf: String
    let salt: Data
    let rounds: Int
    let algorithm: String

    init?(base64: String) {
        guard let data = Data(base64Encoded: base64), data.starts(with: Data("openssh-key-v1\0".utf8)) else { return nil }
        var rest = data.dropFirst(15)
        func number() -> Int? {
            guard rest.count >= 4 else { return nil }
            defer { rest = rest.dropFirst(4) }
            return rest.prefix(4).reduce(0) { $0 << 8 | Int($1) }
        }
        func field() -> Data? {
            guard let length = number(), length <= rest.count else { return nil }
            defer { rest = rest.dropFirst(length) }
            return rest.prefix(length)
        }
        guard let cipher = field(), let kdf = field(), let options = field(), number() == 1, let key = field() else { return nil }
        rest = key
        guard let algorithm = field() else { return nil }
        rest = options
        salt = field() ?? Data()
        rounds = number() ?? 0
        self.kdf = String(decoding: kdf, as: UTF8.self)
        self.cipher = String(decoding: cipher, as: UTF8.self)
        self.algorithm = String(decoding: algorithm, as: UTF8.self)
    }
}

/// Importované klíče.
public protocol SSHKeyStore: Sendable {
    /// Seznam bez tajných částí, podle názvu.
    func keys() throws -> [SSHKeyInfo]
    func key(_ id: UUID) throws -> ImportedSSHKey?
    /// Uloží nový klíč. Stejný klíč podruhé odmítne s `SSHKeyImportError.duplicate`.
    func add(_ key: ImportedSSHKey) throws
    func delete(_ id: UUID) throws
}

extension SSHKeyStore {
    func checkDuplicate(_ key: ImportedSSHKey) throws {
        if let same = try keys().first(where: { $0.publicKey == key.info.publicKey }) { throw SSHKeyImportError.duplicate(name: same.name) }
    }
}

extension [SSHKeyInfo] {
    fileprivate func byName() -> [SSHKeyInfo] { sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending } }
}

/// Klíčenka zařízení. Veřejné údaje jsou v atributech položky, takže seznam nečte žádné tajemství.
public struct KeychainSSHKeyStore: SSHKeyStore {
    private struct Secret: Codable {
        var file: Data
        var passphrase: String?
    }

    private let service: String

    public init(service: String = "cz.elvisek.remoteapps.sshkey") { self.service = service }

    private func query(_ id: UUID) -> [CFString: Any] {
        [kSecClass: kSecClassGenericPassword, kSecAttrService: service, kSecAttrAccount: id.uuidString]
    }

    private static func info(_ attributes: [CFString: Any]) -> SSHKeyInfo? {
        (attributes[kSecAttrGeneric] as? Data).flatMap { try? JSONDecoder().decode(SSHKeyInfo.self, from: $0) }
    }

    public func keys() throws -> [SSHKeyInfo] {
        let query: [CFString: Any] = [
            kSecClass: kSecClassGenericPassword, kSecAttrService: service,
            kSecMatchLimit: kSecMatchLimitAll, kSecReturnAttributes: true,
        ]
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return [] }
        guard status == errSecSuccess, let items = result as? [[CFString: Any]] else { throw KeychainError(status: status) }
        return items.compactMap(Self.info).byName()
    }

    public func key(_ id: UUID) throws -> ImportedSSHKey? {
        var query = query(id)
        query[kSecReturnAttributes] = true
        query[kSecReturnData] = true
        query[kSecMatchLimit] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let item = result as? [CFString: Any], let data = item[kSecValueData] as? Data else {
            throw KeychainError(status: status)
        }
        guard let info = Self.info(item) else { throw KeychainError(status: errSecDecode) }
        let secret = try JSONDecoder().decode(Secret.self, from: data)
        return ImportedSSHKey(info: info, file: secret.file, passphrase: secret.passphrase)
    }

    public func add(_ key: ImportedSSHKey) throws {
        try checkDuplicate(key)
        var item = query(key.info.id)
        item[kSecAttrGeneric] = try JSONEncoder().encode(key.info)
        item[kSecValueData] = try JSONEncoder().encode(Secret(file: key.file, passphrase: key.passphrase))
        item[kSecAttrLabel] = "RemoteApps SSH: \(key.info.name)"
        #if !os(macOS)
        item[kSecAttrAccessible] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        #endif
        let status = SecItemAdd(item as CFDictionary, nil)
        guard status == errSecSuccess else { throw KeychainError(status: status) }
    }

    public func delete(_ id: UUID) throws {
        let status = SecItemDelete(query(id) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw KeychainError(status: status) }
    }
}

/// Jen v paměti; pro testy.
public final class InMemorySSHKeyStore: SSHKeyStore {
    private let items = Mutex<[UUID: ImportedSSHKey]>([:])

    public init() {}

    public func keys() -> [SSHKeyInfo] { items.withLock { $0.values.map(\.info) }.byName() }
    public func key(_ id: UUID) -> ImportedSSHKey? { items.withLock { $0[id] } }
    public func add(_ key: ImportedSSHKey) throws {
        try checkDuplicate(key)
        items.withLock { $0[key.info.id] = key }
    }
    public func delete(_ id: UUID) { items.withLock { $0[id] = nil } }
}
