import CryptoKit
import Foundation
import KeyPairCheck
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
    /// Šifra, kterou knihovna neumí, takže klíč by nešel otevřít ani se správným heslem.
    case cipher
    /// Klíč ECDSA se zkráceným veřejným bodem. Servery SSH berou jen celý.
    case compressedPoint
    case passphrase
    case duplicate(name: String)
    /// Soubor tu není, nebo ho nejde přečíst.
    case missing
    /// Chráněný klíč, o kterém soubor bez hesla nic neřekne.
    case sealed

    public var errorDescription: String? {
        switch self {
        case .tooLarge, .notAKey: "Tohle není soukromý SSH klíč. Hledej soubor, který začíná řádkem BEGIN a slovy PRIVATE KEY, třeba id_ed25519 nebo id_rsa."
        case .publicKey: "Tohle je veřejný klíč. Potřebuješ soukromý, bývá vedle něj ve stejně pojmenovaném souboru bez přípony .pub."
        case .putty: "Klíče PuTTY aplikace neumí. Otevři ho v PuTTYgen, zvol Conversions › Export OpenSSH key a importuj výsledný soubor."
        case .hardwareKey: "Tento klíč potřebuje bezpečnostní klíč, třeba YubiKey. Ty aplikace zatím neumí."
        case .unsupported: "Tento druh klíče aplikace neumí. Podporuje Ed25519, RSA a ECDSA."
        case .damaged: "Soubor s klíčem je poškozený. Zkus ho zkopírovat znovu."
        case .tooSlow: "Heslo ke klíči je chráněné tak náročně, že by přihlášení trvalo moc dlouho. Na počítači, kde klíč máš, spusť ssh-keygen -p -a 100 -f a cestu ke klíči, a pak ho importuj znovu."
        case .cipher: "Klíč je zašifrovaný způsobem, který aplikace neumí. Na počítači, kde ho máš, spusť ssh-keygen -p -f a cestu ke klíči, a pak ho importuj znovu."
        case .compressedPoint: "Klíč má zkráceně zapsanou veřejnou část a tu SSH servery nepřijímají. Na počítači, kde ho máš, spusť ssh-keygen -p -f a cestu ke klíči, a pak ho importuj znovu."
        case .passphrase: "Heslo ke klíči nesouhlasí, nebo je klíč zašifrovaný způsobem, který aplikace neumí."
        case .missing: "Soubor tu není, nebo ho nejde přečíst."
        case .sealed: "Klíč je chráněný heslem a bez něj nejde poznat, který to je. Importuj ho ručně."
        case .duplicate(let name): "Tento klíč už v aplikaci je pod názvem \(name)."
        }
    }
}

/// Soubor se soukromým klíčem před importem.
public struct SSHKeyFile: Sendable, Equatable {
    public static let largest = 64 * 1024
    /// Kolik kol odvození klíče z hesla je ještě únosných i na starším iPhonu. ssh-keygen jich dává 24.
    static let mostRounds = 1000
    /// Totéž pro PBKDF2, kde je jedno kolo mnohem rychlejší. OpenSSL jich dává 2048.
    static let mostPBKDF2Rounds = 2_000_000

    /// Podoby souboru, které aplikace otevírá, podle slov v prvním řádku.
    private enum Format: String {
        case openSSH = "OPENSSH PRIVATE KEY", pkcs8 = "PRIVATE KEY", encryptedPKCS8 = "ENCRYPTED PRIVATE KEY"
        case rsa = "RSA PRIVATE KEY", ec = "EC PRIVATE KEY"
    }

    /// Šifry formátu OpenSSH, které umí libssh2.
    private static let ciphers: Set = [
        "aes128-ctr", "aes192-ctr", "aes256-ctr", "aes128-cbc", "aes192-cbc", "aes256-cbc", "aes128-gcm@openssh.com", "aes256-gcm@openssh.com", "3des-cbc",
    ]
    /// Klíče ECDSA a délka jejich veřejného bodu, když je zapsaný celý.
    private static let curves = ["ecdsa-sha2-nistp256": 65, "ecdsa-sha2-nistp384": 97, "ecdsa-sha2-nistp521": 133]

    /// Jen část s klíčem, s jednotnými konci a délkou řádků.
    let contents: Data
    /// Bez hesla ho nejde otevřít.
    public let isEncrypted: Bool
    /// Veřejný klíč, který jde přečíst bez hesla. Má ho jen formát OpenSSH.
    let openPublicKey: Data?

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
        // Knihovna rozšifruje i obsah, který hlavička nepřiznává. Proto projdou jen známé hlavičky, jediný blok a rozhoduje,
        // co je uvnitř.
        guard let format = Format(rawValue: String(lines[start].dropFirst("-----BEGIN ".count).dropLast("-----".count))) else { throw .unsupported }
        let body = lines[(start + 1)..<end], headers = body.filter { $0.contains(":") }
        // Když klíč projde jednořádkovým polem, zůstanou z konců řádků mezery i uvnitř.
        let base64 = body.filter { !$0.contains(":") }.joined().filter { !$0.isWhitespace }
        guard headers.isEmpty || format == .rsa || format == .ec, let bytes = Data(base64Encoded: base64) else { throw .damaged }
        var openPublicKey: Data?
        switch format {
        case .openSSH:
            guard let header = OpenSSHHeader(bytes) else { throw .damaged }
            if header.algorithm.hasPrefix("sk-") { throw .hardwareKey }
            if header.algorithm == "ssh-dss" { throw .unsupported }
            isEncrypted = header.cipher != "none"
            openPublicKey = header.publicKey
            if isEncrypted {
                guard Self.ciphers.contains(header.cipher) else { throw .cipher }
                // Knihovna by se na takovém souboru zhroutila.
                guard header.kdf == "bcrypt", !header.salt.isEmpty, header.rounds > 0 else { throw .damaged }
                guard header.rounds <= Self.mostRounds else { throw .tooSlow }
            }
        case .encryptedPKCS8:
            // Počet kol je z cizího souboru, takže se musí znát dřív, než se začne počítat.
            guard let rounds = DER.passphraseRounds(bytes) else { throw .unsupported }
            guard rounds <= Self.mostPBKDF2Rounds else { throw .tooSlow }
            isEncrypted = true
        case .pkcs8, .rsa, .ec:
            isEncrypted = headers.contains { $0.hasPrefix("Proc-Type:") && $0.contains("ENCRYPTED") }
            guard isEncrypted || DER.isOpenKey(bytes) else { throw .damaged }
        }
        self.openPublicKey = openPublicKey
        // Z delších řádků knihovny ztrácejí znaky, nebo je odmítnou.
        let wrapped = stride(from: 0, to: base64.utf8.count, by: 64).map { String(decoding: base64.utf8.dropFirst($0).prefix(64), as: UTF8.self) }
        contents = Data(([lines[start]] + headers + (headers.isEmpty ? [] : [""]) + wrapped + [lines[end], ""]).joined(separator: "\n").utf8)
    }

    private static func isPublicKey(_ line: String) -> Bool {
        ["ssh-", "ecdsa-sha2-", "sk-"].contains { line.hasPrefix($0) } && line.contains(" AAAA")
            || line.hasPrefix("-----BEGIN ") && line.hasSuffix("PUBLIC KEY-----") || line == "---- BEGIN SSH2 PUBLIC KEY ----"
    }

    private static func isSupported(_ algorithm: String) -> Bool {
        algorithm == "ssh-ed25519" || algorithm == "ssh-rsa" || curves[algorithm] != nil
    }

    /// Bod na křivce je na konci veřejného klíče a začíná svou délkou a čtyřkou. U zkráceného je tam dvojka nebo trojka.
    private static func hasWholePoint(_ algorithm: String, _ publicKey: Data) -> Bool {
        guard let length = curves[algorithm] else { return true }
        return publicKey.suffix(length + 4).starts(with: [0, 0, 0, UInt8(length), 4])
    }

    /// Druh klíče, kterým začíná veřejný klíč. Nil, když ho aplikace neumí nebo by ho nepřijal server.
    static func algorithm(of publicKey: Data) -> String? {
        guard publicKey.count > 4 else { return nil }
        let length = publicKey.prefix(4).reduce(0) { $0 << 8 | Int($1) }
        guard (1...64).contains(length), publicKey.count > 4 + length else { return nil }
        let algorithm = String(decoding: publicKey.dropFirst(4).prefix(length), as: UTF8.self)
        return isSupported(algorithm) && hasWholePoint(algorithm, publicKey) ? algorithm : nil
    }

    private func isPair(_ key: (algorithm: String, publicKey: Data), passphrase: String) -> Bool {
        let kind = switch key.algorithm {
        case "ssh-ed25519": REMOTEAPPS_KEY_ED25519
        case "ssh-rsa": REMOTEAPPS_KEY_RSA
        default: REMOTEAPPS_KEY_ECDSA
        }
        return contents.withUnsafeBytes { file in
            key.publicKey.withUnsafeBytes { publicKey in
                remoteapps_key_pair_matches(
                    kind, file.bindMemory(to: CChar.self).baseAddress, file.count, passphrase,
                    publicKey.bindMemory(to: UInt8.self).baseAddress, publicKey.count
                ) == 1
            }
        }
    }

    /// Chráněný klíč k uložení bez hesla. Otevřít ho nejde, takže zbývá porovnat, co je v souboru čitelné.
    /// - Parameter publicKey: Nil, když ho kromě souboru nikdo neuvádí.
    func locked(id: UUID = UUID(), name: String, publicKey: Data?) -> ImportedSSHKey? {
        guard let key = openPublicKey ?? publicKey, publicKey ?? key == key, let algorithm = Self.algorithm(of: key) else { return nil }
        return ImportedSSHKey(
            info: SSHKeyInfo(id: id, name: name.isEmpty ? "SSH klíč" : name, algorithm: algorithm, publicKey: key, asksForPassphrase: true), file: contents, passphrase: nil
        )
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
        guard Self.isSupported(key.algorithm) else { throw .unsupported }
        guard Self.hasWholePoint(key.algorithm, key.publicKey) else { throw .compressedPoint }
        // Soubor s cizím veřejným klíčem by se k serveru nepřihlásil a pravému klíči by zabral místo.
        guard openPublicKey ?? key.publicKey == key.publicKey, isPair(key, passphrase: passphrase ?? "") else { throw .damaged }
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
    let publicKey: Data

    init?(_ data: Data) {
        guard data.starts(with: Data("openssh-key-v1\0".utf8)) else { return nil }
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
        publicKey = Data(key)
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

/// Tolik z DER, aby šlo poznat zašifrovaný klíč a přečíst nastavení jeho šifry.
private struct DER {
    var rest: Data

    mutating func next(_ tag: UInt8) -> Data? {
        guard rest.count >= 2, rest.removeFirst() == tag else { return nil }
        var length = Int(rest.removeFirst())
        if length >= 0x80 {
            let bytes = length - 0x80
            guard (1...4).contains(bytes), rest.count >= bytes else { return nil }
            length = rest.prefix(bytes).reduce(0) { $0 << 8 | Int($1) }
            rest = rest.dropFirst(bytes)
        }
        guard length <= rest.count else { return nil }
        defer { rest = rest.dropFirst(length) }
        return rest.prefix(length)
    }

    /// Nešifrovaný klíč začíná číslem verze. Zašifrovaný má na jeho místě popis šifry.
    static func isOpenKey(_ file: Data) -> Bool {
        var file = DER(rest: file)
        guard var body = file.next(0x30).map(DER.init) else { return false }
        return body.next(0x02) != nil
    }

    /// Kolik kol má odvození klíče z hesla. Nil i pro jiné odvození než PBKDF2, třeba scrypt si samo říká i o paměť.
    static func passphraseRounds(_ file: Data) -> Int? {
        var file = DER(rest: file)
        guard var body = file.next(0x30).map(DER.init), var scheme = body.next(0x30).map(DER.init),
              let method = scheme.next(0x06), var parameters = scheme.next(0x30).map(DER.init) else { return nil }
        // PBES2 má odvození klíče zanořené, starší způsoby mají sůl a počet kol rovnou.
        if method.elementsEqual([0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x05, 0x0D]) {
            guard var derivation = parameters.next(0x30).map(DER.init),
                  derivation.next(0x06)?.elementsEqual([0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x05, 0x0C]) == true,
                  let inner = derivation.next(0x30).map(DER.init) else { return nil }
            parameters = inner
        }
        guard parameters.next(0x04) != nil, let rounds = parameters.next(0x02), let first = rounds.first, first < 0x80 else { return nil }
        return rounds.count > 5 ? Int.max : rounds.reduce(0) { $0 << 8 | Int($1) }
    }
}

/// Importované klíče.
public protocol SSHKeyStore: Sendable {
    /// Seznam bez tajných částí, podle názvu.
    func keys() throws -> [SSHKeyInfo]
    func key(_ id: UUID) throws -> ImportedSSHKey?
    /// Uloží nový klíč. Stejný klíč podruhé odmítne s `SSHKeyImportError.duplicate`.
    func add(_ key: ImportedSSHKey) throws
    /// Totéž pro klíč ze souboru s připojeními. Při synchronizaci prohraje s tím, který pod stejným číslem už na iCloudu je.
    func restore(_ key: ImportedSSHKey) throws
    func delete(_ id: UUID) throws
}

extension SSHKeyStore {
    public func restore(_ key: ImportedSSHKey) throws { try add(key) }

    func checkDuplicate(_ key: ImportedSSHKey) throws {
        if let same = try keys().first(where: { $0.publicKey == key.info.publicKey }) { throw SSHKeyImportError.duplicate(name: same.name) }
    }
}

extension [SSHKeyInfo] {
    fileprivate func byName() -> [SSHKeyInfo] { sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending } }
}

extension ImportedSSHKey: Redacted {}

/// Klíče v Klíčence tohoto zařízení. Veřejné údaje jsou v atributech položky, takže seznam nečte žádné tajemství. Mezi
/// zařízeními je přenáší `SyncModel`; stejný klíč importovaný na dvou zařízeních má dvě položky a připojení najdou obě.
public struct KeychainSSHKeyStore: SSHKeyStore {
    private struct Secret: Codable {
        var file: Data
        var passphrase: String?
    }

    private let items: KeychainItems
    let changes = SecretChanges()

    public init(service: String = "cz.elvisek.remoteapps.sshkey", keychain: any KeychainBackend = SystemKeychain()) {
        items = KeychainItems(service: service, backend: keychain)
    }

    private static func info(_ item: KeychainItems.Item) -> SSHKeyInfo? {
        guard let info = item.generic.flatMap({ try? JSONDecoder().decode(SSHKeyInfo.self, from: $0) }) else { return nil }
        // Pod jiným jménem by klíč nešel načíst ani smazat.
        return info.id.uuidString == item.account ? info : nil
    }

    private static func encode(_ key: ImportedSSHKey) throws -> KeychainItems.Item {
        .init(
            account: key.info.id.uuidString, data: try JSONEncoder().encode(Secret(file: key.file, passphrase: key.passphrase)),
            generic: try JSONEncoder().encode(key.info), label: "RemoteApps SSH: \(key.info.name)"
        )
    }

    private static func decode(_ item: KeychainItems.Item) throws -> ImportedSSHKey {
        guard let info = info(item) else { throw KeychainError(status: errSecDecode) }
        let secret = try JSONDecoder().decode(Secret.self, from: item.data)
        return ImportedSSHKey(info: info, file: secret.file, passphrase: secret.passphrase)
    }

    public func keys() throws -> [SSHKeyInfo] { try items.list().compactMap(Self.info).byName() }

    public func key(_ id: UUID) throws -> ImportedSSHKey? { try items.item(id.uuidString).map(Self.decode) }

    public func add(_ key: ImportedSSHKey) throws { try add(key, stamp: nil) }
    public func restore(_ key: ImportedSSHKey) throws { try add(key, stamp: .imported) }

    private func add(_ key: ImportedSSHKey, stamp: SyncStamp?) throws {
        try checkDuplicate(key)
        var item = try Self.encode(key)
        item.stamp = stamp
        try items.add(item)
        changes.report(.changed)
    }

    /// Se zapnutou synchronizací smaže klíč na všech zařízeních, která ji mají zapnutou.
    public func delete(_ id: UUID) throws {
        changes.report(.deleting(table.key(id)))
        try items.delete(id.uuidString)
    }

    var table: SecretTable<SyncedKey> {
        SecretTable(prefix: "sshkey.", items: items) { try Self.encode($0.key) } decode: { SyncedKey(try Self.decode($1)) }
    }
}

/// Importovaný klíč tak, jak je v záznamu na iCloudu.
struct SyncedKey: StoredItem, Redacted {
    static let currentSchema = 1
    var schema = Self.currentSchema
    var id: UUID
    var name: String
    var algorithm: String
    var publicKey: Data
    var asksForPassphrase: Bool
    var file: Data
    var passphrase: String?

    init(_ key: ImportedSSHKey) {
        (id, name, algorithm, publicKey) = (key.info.id, key.info.name, key.info.algorithm, key.info.publicKey)
        (asksForPassphrase, file, passphrase) = (key.info.asksForPassphrase, key.file, key.passphrase)
    }

    var key: ImportedSSHKey {
        ImportedSSHKey(
            info: SSHKeyInfo(id: id, name: name, algorithm: algorithm, publicKey: publicKey, asksForPassphrase: asksForPassphrase),
            file: file, passphrase: passphrase
        )
    }

    var displayName: String { name }
    var isWellFormed: Bool { name.isPlain(upTo: 1024) && algorithm.isPlain(upTo: 64) && file.count <= SSHKeyFile.largest }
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
