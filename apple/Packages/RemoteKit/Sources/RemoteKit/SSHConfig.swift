import Darwin
import Foundation

/// Proč soubor s nastavením `ssh` nejde načíst.
public enum SSHConfigError: Error, LocalizedError, Equatable {
    case missing
    case tooLarge

    public var errorDescription: String? {
        switch self {
        case .missing: "Soubor s nastavením ssh tu není, nebo ho nejde přečíst. Na Macu bývá v ~/.ssh/config."
        case .tooLarge: "Soubor je moc velký, nastavení ssh má nejvýš 1 MB."
        }
    }
}

/// Servery z nastavení `ssh`. Jen se čte: nic se nespouští a co aplikace neumí, to řekne.
///
/// Platí pravidla OpenSSH: u každé volby první hodnota ze všech bloků `Host`, které názvu serveru odpovídají, a `Include` uvnitř
/// bloku jen s ním.
public struct SSHConfig: Sendable, Equatable {
    /// Server, který jde přidat jako připojení.
    public struct Host: Sendable, Hashable, Identifiable {
        /// Ještě neuložené připojení s přihlášením heslem. Název je z řádku `Host`.
        public let profile: ConnectionProfile
        /// Soukromý klíč z `IdentityFile`. Nic neříká o tom, jestli soubor existuje.
        public let keyFile: URL?
        public var id: UUID { profile.id }
    }

    /// Server, který přidat nejde.
    public struct Skipped: Sendable, Hashable {
        public let name: String
        public let reason: String
    }

    public private(set) var hosts: [Host] = []
    public private(set) var skipped: [Skipped] = []
    /// Co se ze souboru nepoužilo, pro uživatele.
    public private(set) var notes: [String] = []

    static let largest = 1024 * 1024
    private static let deepest = 8, mostFiles = 200

    /// - Parameters:
    ///   - home: Domovská složka, za `~` a `%d`.
    ///   - account: Účet pro servery bez `User`. `ssh` bere jméno účtu na Macu.
    ///   - include: Obsah souborů, které odpovídají vzoru z `Include`.
    init(_ text: String, home: URL, account: String, include: @escaping (String) -> [String] = { _ in [] }) {
        var reader = Reader(include: include)
        reader.read(text, inside: [], depth: 0)
        notes = reader.notes
        if !reader.ignored.isEmpty { notes.append("Ostatní volby aplikace nepoužije: \(reader.ignored.joined(separator: ", ")).") }
        var found: Set<String> = []
        for (name, conditions) in reader.names {
            // Název z vloženého souboru platí, jen když mu odpovídá i blok kolem.
            guard conditions.allSatisfy({ $0.matches(name) }), found.insert(name).inserted else { continue }
            guard hosts.count + skipped.count < ConnectionImport.mostItems else {
                notes.append("Serverů je moc, načetlo se prvních \(ConnectionImport.mostItems).")
                break
            }
            do throws(Refusal) {
                hosts.append(try Self.host(name, reader.blocks, home: home, account: account, &notes))
            } catch {
                skipped.append(Skipped(name: ConnectionImport.plain(name), reason: error.reason))
            }
        }
    }

    // MARK: - Jeden server

    private struct Refusal: Error { let reason: String }

    private static func host(_ name: String, _ blocks: [Block], home: URL, account: String, _ notes: inout [String]) throws(Refusal) -> Host {
        var values: [String: String] = [:]
        for block in blocks where block.conditions.allSatisfy({ $0.matches(name) }) {
            for option in block.options {
                // Obě volby říkají, kudy se k serveru jde, a platí jen ta dřívější.
                let key = option.name == "proxycommand" ? "proxyjump" : option.name
                guard values[key] == nil else { continue }
                values[key] = option.value
                if key == "proxyjump", option.value.lowercased() != "none" {
                    throw Refusal(reason: option.name == "proxyjump"
                        ? "Jde přes jiný server (ProxyJump), to aplikace u SSH neumí."
                        : "Spojení otevírá jiný program (ProxyCommand), ten aplikace nespustí.")
                }
            }
        }
        guard let address = expanded(values["hostname"] ?? "%h", ["h": name]) else { throw Refusal(reason: "Adresa v HostName má zástupný znak, který aplikace nezná.") }
        var port: UInt16 = 22
        if let text = values["port"] {
            guard let number = UInt16(text), number != 0 else { throw Refusal(reason: "Port není číslo od 1 do 65535.") }
            port = number
        }
        let profile = ConnectionProfile(kind: .ssh, name: name, host: address, port: port, username: values["user"] ?? account)
        guard let checked = ConnectionImport.checked(profile) else { throw Refusal(reason: "Adresu nebo účet nejde použít.") }
        var keyFile: URL?
        if let path = values["identityfile"], path.lowercased() != "none" {
            keyFile = Self.file(path, ["h": checked.host, "n": name, "r": checked.username, "d": home.path], home: home)
            if keyFile == nil { notes.append("\(checked.name): Cestu ke klíči v IdentityFile aplikace nepřečte, klíč přidej ručně.") }
        }
        return Host(profile: checked, keyFile: keyFile)
    }

    /// Dosadí za `%` a písmeno. Nil, když je v textu zástupný znak, který sem nepatří.
    private static func expanded(_ text: String, _ values: [Character: String]) -> String? {
        var result = "", rest = text[...]
        while let sign = rest.firstIndex(of: "%") {
            result += rest[..<sign]
            guard let letter = rest[rest.index(after: sign)...].first, let value = letter == "%" ? "%" : values[letter] else { return nil }
            result += value
            rest = rest[rest.index(sign, offsetBy: 2)...]
        }
        return result + rest
    }

    /// Cesta ke klíči. Jen celá nebo od domovské složky: jinou by `ssh` bralo podle toho, odkud se spustí.
    private static func file(_ path: String, _ values: [Character: String], home: URL) -> URL? {
        guard !path.contains("${"), let path = expanded(path, values), !path.contains("\0") else { return nil }
        if path.hasPrefix("~/") { return home.appending(path: path.dropFirst(2)).standardizedFileURL }
        return path.hasPrefix("/") ? URL(filePath: path).standardizedFileURL : nil
    }

    // MARK: - Čtení

    private enum Condition {
        case patterns([String])
        /// Blok `Match`, kterému aplikace nerozumí.
        case never

        /// Stačí jeden vzor, ale vykřičník ho vyloučí, ať je kdekoli.
        func matches(_ name: String) -> Bool {
            guard case .patterns(let patterns) = self else { return false }
            if patterns.contains(where: { $0.hasPrefix("!") && SSHConfig.matches(name, $0.dropFirst()) }) { return false }
            return patterns.contains { !$0.hasPrefix("!") && SSHConfig.matches(name, $0[...]) }
        }

        var isNever: Bool { if case .never = self { true } else { false } }
    }

    private struct Block {
        var conditions: [Condition]
        /// Jména voleb malými písmeny.
        var options: [(name: String, value: String)] = []
    }

    private struct Reader {
        let include: (String) -> [String]
        var blocks: [Block] = []
        /// Názvy serverů bez zástupných znaků v pořadí, v jakém jsou v souboru, a bloky, ve kterých jsou.
        var names: [(name: String, conditions: [Condition])] = []
        var notes: [String] = []
        /// Volby, kterým aplikace nerozumí, jak jsou napsané.
        var ignored: [String] = []
        private var files = 0

        init(include: @escaping (String) -> [String]) { self.include = include }

        mutating func note(_ text: String) { if !notes.contains(text) { notes.append(text) } }

        mutating func read(_ text: String, inside outer: [Condition], depth: Int) {
            blocks.append(Block(conditions: outer))
            for line in text.split(whereSeparator: \.isNewline) {
                guard let (name, arguments) = SSHConfig.parsed(line), let first = arguments.first else { continue }
                let option = name.lowercased(), conditions = blocks[blocks.count - 1].conditions
                switch option {
                case "host":
                    let inner = outer + [.patterns(arguments)]
                    blocks.append(Block(conditions: inner))
                    for name in arguments where !name.contains(where: { "*?!".contains($0) }) { names.append((name, inner)) }
                case "match":
                    note("Bloky Match aplikace neumí, jejich nastavení se nepoužilo.")
                    blocks.append(Block(conditions: outer + [.never]))
                case "include":
                    guard !conditions.contains(where: \.isNever) else { continue }
                    for pattern in arguments {
                        guard depth < SSHConfig.deepest else {
                            note("Include je zanořený víc než \(SSHConfig.deepest)krát, hlubší soubory se nenačetly.")
                            break
                        }
                        for file in include(pattern) {
                            files += 1
                            guard files <= SSHConfig.mostFiles else {
                                note("Vložených souborů je moc, načetlo se prvních \(SSHConfig.mostFiles).")
                                break
                            }
                            read(file, inside: conditions, depth: depth + 1)
                        }
                    }
                    // Vložený soubor si otevřel svoje bloky, dál pokračuje ten původní.
                    blocks.append(Block(conditions: conditions))
                case "hostname", "user", "port", "identityfile", "proxyjump", "proxycommand":
                    // Příkaz má mezery, ostatní volby jen jednu hodnotu.
                    blocks[blocks.count - 1].options.append((option, first))
                default:
                    let isName = (1...40).contains(name.utf8.count) && name.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber) }
                    if isName, ignored.count < 30, !ignored.contains(where: { $0.lowercased() == option }) { ignored.append(name) }
                }
            }
        }
    }

    /// Volba a její hodnoty. Nil u prázdného řádku, poznámky a řádku, kterému chybí uvozovka.
    private static func parsed(_ line: Substring) -> (name: String, arguments: [String])? {
        let line = line.drop(while: \.isWhitespace)
        guard let first = line.first, first != "#" else { return nil }
        let name = line.prefix { !$0.isWhitespace && $0 != "=" }
        // Mezi volbou a hodnotou smí být i rovnítko.
        var rest = line.dropFirst(name.count).drop(while: \.isWhitespace)
        if rest.first == "=" { rest = rest.dropFirst() }

        var arguments: [String] = [], current: String?, quote: Character?
        while let character = rest.popFirst() {
            if character == "\\", let next = rest.first, "\"'\\".contains(next) || quote == nil && next == " " {
                current = (current ?? "") + String(rest.removeFirst())
            } else if let open = quote {
                if character == open { quote = nil } else { current = (current ?? "") + String(character) }
            } else if "\"'".contains(character) {
                quote = character
                current = current ?? ""
            } else if character.isWhitespace {
                if let word = current { arguments.append(word) }
                current = nil
            } else if character == "#", current == nil {
                break
            } else {
                current = (current ?? "") + String(character)
            }
        }
        guard quote == nil else { return nil }
        if let word = current { arguments.append(word) }
        return (String(name), arguments)
    }

    /// Hvězdička je cokoli, otazník jeden znak. Bez rekurze, aby vzor plný hvězdiček nepočítal donekonečna.
    static func matches(_ name: String, _ pattern: Substring) -> Bool {
        let name = Array(name), pattern = Array(pattern)
        var at = 0, position = 0, star: (pattern: Int, name: Int)?
        while at < name.count {
            if position < pattern.count, pattern[position] == "*" {
                star = (position, at)
                position += 1
            } else if position < pattern.count, pattern[position] == "?" || pattern[position] == name[at] {
                (at, position) = (at + 1, position + 1)
            } else if let last = star {
                star = (last.pattern, last.name + 1)
                (at, position) = (last.name + 1, last.pattern + 1)
            } else {
                return false
            }
        }
        return pattern[position...].allSatisfy { $0 == "*" }
    }

    // MARK: - Soubory

    /// Načte soubor i s tím, co vkládá. Vkládat jde jen ze složky `.ssh`.
    public static func read(_ file: URL, home: URL, account: String) throws -> SSHConfig {
        let text = try contents(file), folder = home.appending(path: ".ssh")
        var ignored: [String] = []
        var config = SSHConfig(text, home: home, account: account) { pattern in
            let full = pattern.hasPrefix("~/") ? home.appending(path: pattern.dropFirst(2)) : pattern.hasPrefix("/") ? URL(filePath: pattern) : folder.appending(path: pattern)
            guard let path = path(full.standardizedFileURL, inside: folder.standardizedFileURL) else {
                ignored.append(pattern)
                return []
            }
            var texts: [String] = []
            for name in glob(path) {
                // Odkaz by mohl vést ven i z dovolené složky.
                let file = URL(filePath: name).resolvingSymlinksInPath()
                if Self.path(file, inside: folder.resolvingSymlinksInPath()) != nil, let text = try? contents(file) { texts.append(text) } else { ignored.append(name) }
            }
            return texts
        }
        config.notes += ignored.map { "Include \(ConnectionImport.plain($0)) se nenačetl. Aplikace čte jen textové soubory ve složce ~/.ssh." }
        return config
    }

    private static func contents(_ file: URL) throws(SSHConfigError) -> String {
        guard let data = smallFile(file, upTo: largest) else { throw .missing }
        guard data.count <= largest else { throw .tooLarge }
        return String(decoding: data, as: UTF8.self)
    }

    /// Obsah obyčejného souboru, nejvýš o bajt delší než mez. Ze zařízení nebo roury by se čtení nemuselo vrátit.
    static func smallFile(_ file: URL, upTo length: Int) -> Data? {
        let file = file.resolvingSymlinksInPath()
        guard (try? file.resourceValues(forKeys: [.isRegularFileKey]))?.isRegularFile == true, let handle = try? FileHandle(forReadingFrom: file) else { return nil }
        defer { try? handle.close() }
        return try? handle.read(upToCount: length + 1) ?? Data()
    }

    private static func path(_ file: URL, inside folder: URL) -> String? { file.path.hasPrefix(folder.path + "/") ? file.path : nil }

    private static func glob(_ pattern: String) -> [String] {
        var found = glob_t()
        defer { globfree(&found) }
        guard Darwin.glob(pattern, 0, nil, &found) == 0 else { return [] }
        return (0..<Int(found.gl_pathc)).compactMap { found.gl_pathv[$0].map { String(cString: $0) } }
    }
}

// MARK: - Uložení

/// Jak přidání serverů dopadlo.
public struct SSHConfigResult: Sendable, Equatable {
    public var added = 0
    /// Kolik klíčů přibylo. Ty, které v aplikaci už byly, se použijí znovu.
    public var keys = 0
    /// Co se uložit nepodařilo a proč, pro uživatele.
    public var failures: [String] = []
}

extension ConnectionLibrary {
    private struct Target: Hashable {
        var server: String
        var username: String
    }

    private func target(_ profile: ConnectionProfile) -> Target {
        Target(server: profile.endpoint.description.lowercased(), username: access(for: profile).account.username.precomposedStringWithCanonicalMapping)
    }

    /// Servery, které už v seznamu jsou se stejnou adresou, portem a účtem, nebo je má soubor pod dvěma názvy. U každého název
    /// toho prvního.
    public func duplicates(of hosts: [SSHConfig.Host]) -> [SSHConfig.Host.ID: String] {
        var known = Dictionary(profiles.profiles.filter { $0.kind == .ssh }.map { (target($0), $0.displayName) }) { first, _ in first }
        var duplicates: [SSHConfig.Host.ID: String] = [:]
        for host in hosts {
            let target = target(host.profile)
            if let name = known[target] { duplicates[host.id] = name } else { known[target] = host.profile.displayName }
        }
        return duplicates
    }

    /// Uloží vybrané servery jako připojení.
    ///
    /// - Parameter includesKeys: Načte i soukromé klíče ze souborů, se stejnou kontrolou jako ruční import. Chráněný klíč se
    ///   uloží bez hesla a aplikace se na něj zeptá. Server, jehož klíč uložit nejde, se bude přihlašovat heslem.
    public func add(_ hosts: [SSHConfig.Host], includesKeys: Bool, to folder: UUID? = nil) async -> SSHConfigResult {
        var result = SSHConfigResult(), loaded: [URL: UUID] = [:], failed: Set<URL> = []
        for host in hosts {
            var profile = host.profile
            profile.folder = folder.flatMap { folders[$0]?.id }
            if includesKeys, let file = host.keyFile, !failed.contains(file) {
                do {
                    if loaded[file] == nil {
                        let (id, isNew) = try await addKey(file)
                        loaded[file] = id
                        if isNew { result.keys += 1 }
                    }
                    profile.sshLoginMethod = loaded[file].map { .importedKey($0) } ?? .password
                } catch {
                    failed.insert(file)
                    result.failures.append("Klíč \(file.lastPathComponent): \(ConnectionExport.reason(error))")
                }
            }
            do {
                try save(profile)
                result.added += 1
            } catch {
                result.failures.append("\(profile.displayName): \(ConnectionExport.reason(error))")
            }
        }
        return result
    }

    private func addKey(_ url: URL) async throws -> (id: UUID, isNew: Bool) {
        guard let data = SSHConfig.smallFile(url, upTo: SSHKeyFile.largest) else { throw SSHKeyImportError.missing }
        let file = try SSHKeyFile(data), name = url.lastPathComponent, key: ImportedSSHKey
        if file.isEncrypted {
            guard let locked = file.locked(name: name, publicKey: nil) else { throw SSHKeyImportError.sealed }
            key = locked
        } else {
            key = try await file.unlocked(name: name, passphrase: nil, savesPassphrase: false)
        }
        if let same = try keys.keys().first(where: { $0.publicKey == key.info.publicKey }) { return (same.id, false) }
        try keys.add(key)
        return (key.info.id, true)
    }
}
