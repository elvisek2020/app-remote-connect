#if os(macOS)
import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Testing
@testable import RemoteKit

/// Klíče vyrobené nástroji, které je vyrábějí i uživatelům.
enum KeyFactory {
    struct Sample: Sendable, CustomTestStringConvertible {
        var arguments: [String]
        var passphrase = ""
        var testDescription: String { arguments.joined(separator: " ") + (passphrase.isEmpty ? "" : " s heslem") }
    }

    static let samples: [Sample] = [
        Sample(arguments: ["-t", "ed25519"]),
        Sample(arguments: ["-t", "ed25519"], passphrase: "příliš žluťoučký kůň"),
        Sample(arguments: ["-t", "ed25519", "-Z", "aes128-ctr"], passphrase: "heslo"),
        Sample(arguments: ["-t", "ed25519", "-Z", "aes256-gcm@openssh.com"], passphrase: "heslo"),
        Sample(arguments: ["-t", "rsa", "-b", "2048"]),
        Sample(arguments: ["-t", "rsa", "-b", "4096"], passphrase: "heslo"),
        Sample(arguments: ["-t", "rsa", "-b", "2048", "-m", "PEM"]),
        Sample(arguments: ["-t", "rsa", "-b", "2048", "-m", "PEM"], passphrase: "heslo"),
        Sample(arguments: ["-t", "rsa", "-b", "2048", "-m", "PKCS8"]),
        Sample(arguments: ["-t", "rsa", "-b", "2048", "-m", "PKCS8"], passphrase: "heslo"),
        Sample(arguments: ["-t", "ecdsa", "-b", "256"]),
        Sample(arguments: ["-t", "ecdsa", "-b", "384"], passphrase: "heslo"),
        Sample(arguments: ["-t", "ecdsa", "-b", "521"]),
        Sample(arguments: ["-t", "ecdsa", "-b", "256", "-m", "PEM"], passphrase: "heslo"),
        Sample(arguments: ["-t", "ecdsa", "-b", "256", "-m", "PKCS8"]),
    ]

    @discardableResult
    static func run(_ tool: String, _ arguments: [String]) throws -> String {
        let process = Process()
        let output = Pipe()
        process.executableURL = URL(filePath: tool)
        process.arguments = arguments
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = output
        try process.run()
        let data = try output.fileHandleForReading.readToEnd() ?? Data()
        process.waitUntilExit()
        try #require(process.terminationStatus == 0, "\(tool) \(arguments)")
        return String(decoding: data, as: UTF8.self)
    }

    static func make(_ sample: Sample) throws -> (file: Data, publicLine: String, fingerprint: String) {
        let folder = FileManager.default.temporaryDirectory.appending(path: "ra-klice-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let path = folder.appending(path: "klic").path
        // `Process` rozkládá v argumentech písmena s diakritikou, terminál ne. Proto jde heslo přes soubor.
        try Data(sample.passphrase.utf8).write(to: folder.appending(path: "heslo"))
        try run("/bin/sh", ["-c", #"f=$1; shift; exec ssh-keygen -q -C test -N "$(cat "$f")" "$@""#, "sh", folder.appending(path: "heslo").path, "-f", path] + sample.arguments)
        let fingerprint = try run("/usr/bin/ssh-keygen", ["-lf", path + ".pub"]).split(separator: " ")[1]
        return (try Data(contentsOf: URL(filePath: path)), try String(contentsOfFile: path + ".pub", encoding: .utf8), String(fingerprint))
    }

    /// Soubor OpenSSH, ve kterém je všude veřejný klíč z `shown`, ale soukromá část z `real`.
    ///
    /// - Parameter keepsHeader: V nešifrovaném začátku zůstane veřejný klíč z `real`.
    static func forged(_ sample: Sample, passphrase: String = "", keepsHeader: Bool = false) throws -> (file: Data, shown: (file: Data, publicKey: Data), real: Data) {
        func field(_ data: Data) -> Data { withUnsafeBytes(of: UInt32(data.count).bigEndian) { Data($0) } + data }
        func fields(_ data: Data) -> [Data] {
            var rest = data, found: [Data] = []
            while rest.count >= 4 {
                let length = rest.prefix(4).reduce(0) { $0 << 8 | Int($1) }
                guard length <= rest.count - 4 else { break }
                found.append(Data(rest.dropFirst(4).prefix(length)))
                rest = rest.dropFirst(4 + length)
            }
            return found
        }
        func parts(_ file: Data) -> (header: Data, publicKey: Data, secret: [Data]) {
            let data = Data(base64Encoded: String(decoding: file, as: UTF8.self).split(separator: "\n").dropFirst().dropLast().joined())!
            // Začátek, tři prázdná nastavení šifry a počet klíčů.
            let header = data.prefix(15 + 8 + 8 + 4 + 4), rest = fields(data.dropFirst(header.count))
            return (header, rest[0], fields(rest[1].dropFirst(8)))
        }
        let shown = try make(sample).file, real = try make(sample).file
        let (header, publicKey, theirs) = parts(shown), (_, realPublicKey, mine) = parts(real)
        var secret = theirs
        switch sample.arguments[1] {
        // Tajný klíč Ed25519 je semínko a za ním znovu veřejný klíč.
        case "ed25519": secret[2] = mine[2].prefix(32) + theirs[1]
        case "ecdsa": secret[3] = mine[3]
        default: secret.replaceSubrange(3...6, with: mine[3...6])
        }
        var body = Data(count: 8) + secret.prefix(sample.arguments[1] == "ed25519" ? 4 : sample.arguments[1] == "ecdsa" ? 5 : 8).map(field).reduce(Data(), +)
        for number in UInt8(0)..<UInt8((8 - body.count % 8) % 8) { body.append(number + 1) }
        let bytes = header + field(keepsHeader ? realPublicKey : publicKey) + field(body)
        var file = Data("-----BEGIN OPENSSH PRIVATE KEY-----\n\(bytes.base64EncodedString(options: [.lineLength64Characters, .endLineWithLineFeed]))\n-----END OPENSSH PRIVATE KEY-----\n".utf8)
        if !passphrase.isEmpty {
            let path = FileManager.default.temporaryDirectory.appending(path: "ra-padelek-\(UUID().uuidString)")
            defer { try? FileManager.default.removeItem(at: path) }
            try file.write(to: path)
            try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: path.path)
            try run("/usr/bin/ssh-keygen", ["-q", "-p", "-P", "", "-N", passphrase, "-f", path.path])
            file = try Data(contentsOf: path)
        }
        return (file, (shown, publicKey), realPublicKey)
    }
}

struct SSHKeyFileTests {
    @Test(arguments: KeyFactory.samples) func readsEveryCommonFormat(_ sample: KeyFactory.Sample) async throws {
        let (data, publicLine, fingerprint) = try KeyFactory.make(sample)
        let file = try SSHKeyFile(data)
        #expect(file.isEncrypted == !sample.passphrase.isEmpty)
        let key = try await file.unlocked(name: " Můj klíč ", passphrase: sample.passphrase, savesPassphrase: true)
        #expect(key.info.authorizedKeysLine.split(separator: " ").prefix(2) == publicLine.split(separator: " ").prefix(2))
        #expect(key.info.fingerprint == fingerprint)
        #expect(key.info.name == "Můj klíč")
        #expect(key.info.asksForPassphrase == false)
        #expect(key.passphrase == (sample.passphrase.isEmpty ? nil : sample.passphrase))
        guard file.isEncrypted else { return }
        for wrong in [nil, "", "jiné"] {
            await #expect(throws: SSHKeyImportError.passphrase) { _ = try await file.unlocked(name: "", passphrase: wrong, savesPassphrase: true) }
        }
        let unsaved = try await file.unlocked(name: "", passphrase: sample.passphrase, savesPassphrase: false)
        #expect(unsaved.passphrase == nil && unsaved.info.asksForPassphrase)
    }

    /// K veřejnému klíči jiného člověka stačí přidat vlastní soukromý. Takový soubor by se nepřihlásil a zabral by místo
    /// pravému klíči.
    @Test(arguments: [0, 4, 10, 12]) func refusesAForeignPublicKey(_ index: Int) async throws {
        let sample = KeyFactory.samples[index], forged = try KeyFactory.forged(sample)
        let file = try SSHKeyFile(forged.file)
        #expect(file.openPublicKey == forged.shown.publicKey)
        await #expect(throws: SSHKeyImportError.damaged) { _ = try await file.unlocked(name: "", passphrase: nil, savesPassphrase: false) }
        let half = try SSHKeyFile(KeyFactory.forged(sample, keepsHeader: true).file)
        await #expect(throws: SSHKeyImportError.damaged) { _ = try await half.unlocked(name: "", passphrase: nil, savesPassphrase: false) }
    }

    @Test func refusesAForeignPublicKeyBehindAPassphrase() async throws {
        let file = try SSHKeyFile(KeyFactory.forged(KeyFactory.samples[0], passphrase: "heslo").file)
        #expect(file.isEncrypted)
        await #expect(throws: SSHKeyImportError.damaged) { _ = try await file.unlocked(name: "", passphrase: "heslo", savesPassphrase: true) }
    }

    /// Poškozený soubor se buď odmítne, nebo se poškození klíče netýká, třeba poznámky. Nikdy z něj nevznikne jiný klíč.
    @Test(arguments: [0, 4, 6, 8, 10, 12, 14]) func damageNeverMakesAnotherKey(_ index: Int) async throws {
        let (data, _, fingerprint) = try KeyFactory.make(KeyFactory.samples[index])
        let lines = String(decoding: data, as: UTF8.self).split(separator: "\n")
        let body = try #require(Data(base64Encoded: lines.dropFirst().dropLast().joined()))
        func file(_ body: Data) -> Data { Data("\(lines[0])\n\(body.base64EncodedString())\n\(lines[lines.count - 1])\n".utf8) }
        #expect(try await SSHKeyFile(file(body)).unlocked(name: "", passphrase: nil, savesPassphrase: false).info.fingerprint == fingerprint)
        var refused = 0
        for offset in stride(from: 0, to: body.count, by: max(1, body.count / 120)) {
            var damaged = body
            damaged[offset] ^= 0x04
            do {
                let key = try await SSHKeyFile(file(damaged)).unlocked(name: "", passphrase: nil, savesPassphrase: false)
                #expect(key.info.fingerprint == fingerprint, "bajt \(offset)")
            } catch { refused += 1 }
        }
        #expect(refused > 0)
        for length in [body.count / 4, body.count / 2, body.count - 20] {
            await #expect(throws: SSHKeyImportError.self) { _ = try await SSHKeyFile(file(body.prefix(length))).unlocked(name: "", passphrase: nil, savesPassphrase: false) }
        }
    }

    /// Co se s textem stane při kopírování, posílání a ukládání na Windows.
    @Test(arguments: [KeyFactory.samples[0], KeyFactory.samples[7]]) func survivesCopying(_ sample: KeyFactory.Sample) async throws {
        let (data, _, fingerprint) = try KeyFactory.make(sample)
        let text = String(decoding: data, as: UTF8.self)
        for damaged in [
            text.replacingOccurrences(of: "\n", with: "\r\n"), text.trimmingCharacters(in: .newlines), "\u{FEFF}" + text,
            // Klíč uložený na jednom řádku, třeba v proměnné prostředí.
            text.contains("OPENSSH") ? text.replacingOccurrences(of: "([^-])\n([^-])", with: "$1$2", options: .regularExpression) : text,
            // Z konců řádků jsou mezery, jak je nechá vložení do jednořádkového pole.
            text.replacingOccurrences(of: "([A-Za-z0-9+/]{64})\n(?=[A-Za-z0-9+/])", with: "$1 ", options: .regularExpression),
            "Tady je klíč:\n\n" + text + "\nMěj se", text.split(separator: "\n", omittingEmptySubsequences: false).map { "  \($0) " }.joined(separator: "\n"),
        ] {
            let key = try await SSHKeyFile(Data(damaged.utf8)).unlocked(name: "", passphrase: sample.passphrase, savesPassphrase: false)
            #expect(key.info.fingerprint == fingerprint)
        }
    }

    @Test func explainsWhatIsWrong() async throws {
        let (data, publicLine, _) = try KeyFactory.make(KeyFactory.samples[0])
        #expect(throws: SSHKeyImportError.publicKey) { try SSHKeyFile(Data(publicLine.utf8)) }
        #expect(throws: SSHKeyImportError.publicKey) { try SSHKeyFile(Data("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----".utf8)) }
        #expect(throws: SSHKeyImportError.putty) { try SSHKeyFile(Data("PuTTY-User-Key-File-3: ssh-ed25519\r\nEncryption: none".utf8)) }
        #expect(throws: SSHKeyImportError.tooLarge) { try SSHKeyFile(Data(count: 70000)) }
        #expect(throws: SSHKeyImportError.notAKey) { try SSHKeyFile(data.dropLast(60)) }
        for junk in [Data(), Data([0xFF, 0, 1]), Data("ahoj".utf8)] {
            #expect(throws: SSHKeyImportError.notAKey) { try SSHKeyFile(junk) }
        }
        #expect(throws: SSHKeyImportError.damaged) { try SSHKeyFile(Data("-----BEGIN OPENSSH PRIVATE KEY-----\nAAAA\n-----END OPENSSH PRIVATE KEY-----".utf8)) }
        #expect(throws: SSHKeyImportError.unsupported) { try SSHKeyFile(Data("-----BEGIN DSA PRIVATE KEY-----\nAAAA\n-----END DSA PRIVATE KEY-----".utf8)) }
        #expect(throws: SSHKeyImportError.damaged) { try SSHKeyFile(Data("-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----".utf8)) }
        // Začátek je v pořádku, ale klíč to není.
        let rubbish = try SSHKeyFile(Data("-----BEGIN PRIVATE KEY-----\nMAMCAQA=\n-----END PRIVATE KEY-----".utf8))
        await #expect(throws: SSHKeyImportError.unsupported) { _ = try await rubbish.unlocked(name: "", passphrase: nil, savesPassphrase: false) }
        // Klíč z YubiKey bez zařízení vyrobit nejde, stačí jeho hlavička.
        func field(_ text: String) -> Data { withUnsafeBytes(of: UInt32(text.utf8.count).bigEndian) { Data($0) } + Data(text.utf8) }
        func number(_ value: Int) -> Data { withUnsafeBytes(of: UInt32(value).bigEndian) { Data($0) } }
        func check(_ algorithm: String, cipher: String = "none", kdf: String = "none", options: Data = Data(), throws error: SSHKeyImportError) {
            let key = field(algorithm)
            let bytes = Data("openssh-key-v1\0".utf8) + field(cipher) + field(kdf) + number(options.count) + options + number(1) + number(key.count) + key
            #expect(throws: error) {
                try SSHKeyFile(Data("-----BEGIN OPENSSH PRIVATE KEY-----\n\(bytes.base64EncodedString())\n-----END OPENSSH PRIVATE KEY-----".utf8))
            }
        }
        check("sk-ssh-ed25519@openssh.com", throws: .hardwareKey)
        check("ssh-dss", cipher: "aes256-ctr", kdf: "bcrypt", options: field("sůl") + number(16), throws: .unsupported)
        // Na poškozeném nastavení šifry by knihovna uvolnila paměť dvakrát.
        for options in [Data(), field("") + number(16), field("sůl") + number(0), field("sůl")] {
            check("ssh-ed25519", cipher: "aes256-ctr", kdf: "bcrypt", options: options, throws: .damaged)
        }
        check("ssh-ed25519", cipher: "aes256-ctr", kdf: "bcrypt", options: field("sůl") + number(100_000), throws: .tooSlow)
        check("ssh-ed25519", cipher: "aes256-ctr", kdf: "bcrypt", options: field("sůl") + number(1001), throws: .tooSlow)
        // Takový klíč by se uložil a nikdy neotevřel.
        for cipher in ["chacha20-poly1305@openssh.com", "aes256-ctr-novější", "budoucí"] {
            check("ssh-ed25519", cipher: cipher, kdf: "bcrypt", options: field("sůl") + number(16), throws: .cipher)
        }
    }

    @Test(arguments: ["3des-cbc", "aes128-cbc", "aes192-cbc", "aes256-cbc", "aes192-ctr", "aes256-ctr", "aes128-gcm@openssh.com"])
    func opensEveryCipherItAccepts(_ cipher: String) async throws {
        let (data, _, fingerprint) = try KeyFactory.make(.init(arguments: ["-t", "ed25519", "-Z", cipher], passphrase: "heslo"))
        #expect(try await SSHKeyFile(data).unlocked(name: "", passphrase: "heslo", savesPassphrase: false).info.fingerprint == fingerprint)
    }

    @Test func refusesACipherItCannotOpen() throws {
        let file = try KeyFactory.make(.init(arguments: ["-t", "ed25519", "-Z", "chacha20-poly1305@openssh.com"], passphrase: "heslo")).file
        #expect(throws: SSHKeyImportError.cipher) { try SSHKeyFile(file) }
    }

    /// Aplikace pro Windows ukládala řádky dlouhé 70 znaků a takový starý PEM knihovna neotevře.
    @Test func rewrapsLongLines() async throws {
        let (data, _, fingerprint) = try KeyFactory.make(KeyFactory.samples[7])
        let lines = String(decoding: data, as: UTF8.self).split(separator: "\n", omittingEmptySubsequences: false).map(String.init)
        let blank = try #require(lines.firstIndex(of: "")), end = try #require(lines.firstIndex { $0.hasPrefix("-----END") })
        let base64 = lines[(blank + 1)..<end].joined()
        let long = stride(from: 0, to: base64.count, by: 70).map { String(base64.dropFirst($0).prefix(70)) }
        let file = try SSHKeyFile(Data((lines[...blank] + long + lines[end...]).joined(separator: "\n").utf8))
        #expect(file.contents == data)
        #expect(try await file.unlocked(name: "", passphrase: "heslo", savesPassphrase: false).info.fingerprint == fingerprint)
    }

    /// Klíč se zkráceným bodem by žádný server nepřijal.
    @Test(arguments: ["prime256v1", "secp384r1", "secp521r1"]) func refusesACompressedPoint(_ curve: String) async throws {
        let path = FileManager.default.temporaryDirectory.appending(path: "ra-krivka-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: path) }
        try Data(KeyFactory.run("/usr/bin/openssl", ["ecparam", "-name", curve, "-genkey", "-noout"]).utf8).write(to: path)
        #expect(throws: Never.self) { try KeyFactory.run("/usr/bin/openssl", ["ec", "-in", path.path, "-conv_form", "compressed", "-out", path.path + ".kratky"]) }
        let short = URL(filePath: path.path + ".kratky")
        defer { try? FileManager.default.removeItem(at: short) }
        let file = try SSHKeyFile(Data(contentsOf: short))
        await #expect(throws: SSHKeyImportError.compressedPoint) { _ = try await file.unlocked(name: "", passphrase: nil, savesPassphrase: false) }
        // Rada z hlášky pomůže.
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: short.path)
        try KeyFactory.run("/usr/bin/ssh-keygen", ["-q", "-p", "-P", "", "-N", "", "-f", short.path])
        let fixed = try await SSHKeyFile(Data(contentsOf: short)).unlocked(name: "", passphrase: nil, savesPassphrase: false)
        let line = try KeyFactory.run("/usr/bin/ssh-keygen", ["-y", "-f", short.path])
        #expect(line.split(whereSeparator: \.isWhitespace)[1] == fixed.info.publicKey.base64EncodedString())
    }

    /// Knihovna by klíč na cizí křivce vydávala za nistp256.
    @Test(arguments: ["secp256k1", "secp224r1"]) func refusesOtherCurves(_ curve: String) async throws {
        let pem = try KeyFactory.run("/usr/bin/openssl", ["ecparam", "-name", curve, "-genkey", "-noout"])
        let file = try SSHKeyFile(Data(pem.utf8))
        await #expect(throws: SSHKeyImportError.unsupported) { _ = try await file.unlocked(name: "", passphrase: nil, savesPassphrase: false) }
    }

    @Test func profileRemembersTheChoice() throws {
        var profile = ConnectionProfile(kind: .ssh, host: "pi", username: "pi")
        #expect(profile.sshLoginMethod == .password)
        let id = UUID()
        profile.sshLoginMethod = .importedKey(id)
        #expect(try JSONDecoder().decode(ConnectionProfile.self, from: JSONEncoder().encode(profile)).sshLoginMethod == .importedKey(id))
        profile.sshLoginMethod = .deviceKey
        #expect(profile.importedKey == nil && profile.usesDeviceKey == true)
        profile.sshLoginMethod = .password
        #expect(profile.importedKey == nil && profile.usesDeviceKey != true)
    }

    private func checkStore(_ store: any SSHKeyStore) async throws {
        let (data, _, _) = try KeyFactory.make(KeyFactory.samples[1])
        var key = try await SSHKeyFile(data).unlocked(name: "Žaneta", passphrase: KeyFactory.samples[1].passphrase, savesPassphrase: true)
        #expect(try store.keys().isEmpty)
        try store.add(key)
        let stored = try #require(try store.key(key.info.id))
        #expect(stored.info == key.info && stored.file == key.file && stored.passphrase == key.passphrase)
        let first = key.info
        key.info.id = UUID()
        #expect(throws: SSHKeyImportError.duplicate(name: "Žaneta")) { try store.add(key) }
        let other = try await SSHKeyFile(KeyFactory.make(KeyFactory.samples[4]).file).unlocked(name: "Adam", passphrase: nil, savesPassphrase: false)
        try store.add(other)
        #expect(try store.keys() == [other.info, first])
        try store.delete(first.id)
        try store.delete(first.id)
        #expect(try store.key(first.id) == nil)
        try store.delete(other.info.id)
        #expect(try store.keys().isEmpty)
    }

    @Test func memoryStore() async throws { try await checkStore(InMemorySSHKeyStore()) }

    /// Skutečná Klíčenka tohoto Macu, se zvláštním názvem služby. Spouští se jen na vyžádání.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["KEYCHAIN_TEST"] != nil)) func keychainStore() async throws {
        let store = KeychainSSHKeyStore(service: "cz.elvisek.remoteapps.test.\(UUID().uuidString)")
        defer { for key in (try? store.keys()) ?? [] { try? store.delete(key.id) } }
        try await checkStore(store)
    }
}

/// Přihlášení importovaným klíčem ke skutečnému OpenSSH z testing/ssh/test.sh.
@MainActor
@Suite(.serialized, .enabled(if: LiveSSH.port != nil))
struct ImportedKeyLoginTests {
    let keys = InMemorySSHKeyStore()
    let secrets = InMemorySecretStore()
    let hostKeys = InMemoryHostKeyStore()

    private func model(_ key: UUID?, user: String = "tester", port: UInt16? = LiveSSH.port) -> TerminalModel {
        var profile = ConnectionProfile(kind: .ssh, host: "127.0.0.1", port: port, username: user)
        if let key { profile.sshLoginMethod = .importedKey(key) }
        return TerminalModel(profile: profile, services: SessionServices(
            secrets: secrets, hostKeys: hostKeys, importedKeys: keys, reconnectDelays: [.milliseconds(20), .milliseconds(200)]
        ))
    }

    /// Odpovídá na otázky, dokud nenastane konec, a vrátí je. `answer` dostane všechno kromě klíče serveru.
    private func run(_ model: TerminalModel, until isDone: (TerminalModel) -> Bool = { $0.phase == .connected }, answer: (SessionPrompt) -> PromptResponse) async -> [SessionPrompt] {
        var asked: [SessionPrompt] = []
        for _ in 0..<1500 where !isDone(model) {
            if let prompt = model.pendingPrompt?.prompt {
                if case .hostKey = prompt { model.answerPrompt(.trustHostKey(remember: true)) } else {
                    asked.append(prompt)
                    model.answerPrompt(answer(prompt))
                }
            }
            try? await Task.sleep(for: .milliseconds(5))
        }
        #expect(isDone(model), "\(model.phase)")
        return asked
    }

    private var password: PromptResponse { .credentials(username: "tester", password: LiveSSH.password) }

    private func authorize(_ lines: [String]) async {
        let model = model(nil)
        var text = ""
        model.attach { text += String(decoding: $0, as: UTF8.self) }
        model.connect()
        _ = await run(model) { _ in password }
        model.send(Data("stty -echo; mkdir -p ~/.ssh; cat > ~/.ssh/authorized_keys <<'KONEC'\n".utf8))
        for line in lines { model.send(Data((line + "\n").utf8)) }
        model.send(Data("KONEC\nchmod -R go= ~/.ssh; echo ho''tovo\n".utf8))
        for _ in 0..<1000 where !text.contains("hotovo") { try? await Task.sleep(for: .milliseconds(5)) }
        #expect(text.contains("hotovo"))
        await model.close()
    }

    private func add(_ sample: KeyFactory.Sample, saves: Bool = true) async throws -> SSHKeyInfo {
        let key = try await SSHKeyFile(KeyFactory.make(sample).file).unlocked(name: "Klíč", passphrase: sample.passphrase, savesPassphrase: saves)
        try keys.add(key)
        return key.info
    }

    @Test func everyFormatLogsIn() async throws {
        var infos: [(KeyFactory.Sample, SSHKeyInfo)] = []
        for sample in KeyFactory.samples { infos.append((sample, try await add(sample))) }
        await authorize(infos.map(\.1.authorizedKeysLine))
        for (sample, info) in infos {
            let model = model(info.id)
            model.connect()
            let asked = await run(model) { _ in .cancel }
            #expect(asked.isEmpty && model.notice == nil, "\(sample)")
            await model.close()
        }
    }

    @Test func anUnsavedPassphraseIsAskedForOnceAndSurvivesADrop() async throws {
        let info = try await add(KeyFactory.samples[7], saves: false)
        await authorize([info.authorizedKeysLine])
        let model = model(info.id)
        var text = ""
        model.attach { text += String(decoding: $0, as: UTF8.self) }
        model.connect()
        let asked = await run(model) { prompt in
            guard case .keyPassphrase(let request) = prompt else { return .cancel }
            #expect(request.keyName == "Klíč")
            return .passphrase(request.attempt == 1 ? "špatně" : "heslo")
        }
        #expect(asked.count == 2)
        model.send(Data("kill -9 $PPID\n".utf8))
        for _ in 0..<1000 where !text.contains("přerušilo") { try? await Task.sleep(for: .milliseconds(5)) }
        #expect(await run(model) { _ in .cancel }.isEmpty)
        // Po zavření už heslo ke klíči v paměti není.
        await model.close()
        model.connect()
        #expect(await run(model) { _ in .passphrase("heslo") }.count == 1)
        await model.close()
    }

    /// Server chce klíč i heslo. Heslo ke klíči se nesmí ztratit jen proto, že za ním přišlo heslo účtu.
    @Test func aServerThatWantsBothSurvivesADrop() async throws {
        let info = try await add(KeyFactory.samples[1], saves: false)
        await authorize([info.authorizedKeysLine])
        let model = model(info.id, user: "oboje")
        var text = ""
        model.attach { text += String(decoding: $0, as: UTF8.self) }
        model.connect()
        let asked = await run(model) { prompt in
            if case .keyPassphrase = prompt { .passphrase(KeyFactory.samples[1].passphrase) } else { password }
        }
        #expect(asked.count == 2)
        model.send(Data("kill -9 $PPID\n".utf8))
        for _ in 0..<1000 where !text.contains("přerušilo") { try? await Task.sleep(for: .milliseconds(5)) }
        #expect(await run(model) { _ in .cancel }.isEmpty)
        await model.close()
    }

    /// Server po druhém neúspěchu končí. Odmítnutý klíč smí být jen jeden z nich.
    @Test func aRejectedKeyLeavesRoomForThePassword() async throws {
        let info = try await add(KeyFactory.samples[0])
        let model = model(info.id, user: "prisny")
        model.connect()
        #expect(await run(model) { _ in .credentials(username: "prisny", password: LiveSSH.password) }.count == 1)
        await model.close()
    }

    /// Server, který klíče RSA nebere, nesmí vést k otázce na heslo ke klíči, který žádné nemá.
    @Test func aKeyKindTheServerRefusesIsNotAPassphraseProblem() async throws {
        let info = try await add(KeyFactory.samples[4])
        let model = model(info.id, user: "kdokoli", port: LiveSSH.environment["SSH_TEST_RUDE_PORT"].flatMap(UInt16.init))
        model.connect()
        let asked = await run(model) { _ in .credentials(username: "kdokoli", password: "cokoli") }
        #expect(asked.count == 1)
        guard case .credentials = asked.first else { Issue.record("\(asked)"); return }
        await model.close()
    }

    @Test func aDeletedKeyIsNotUsedToReconnect() async throws {
        let info = try await add(KeyFactory.samples[0])
        await authorize([info.authorizedKeysLine])
        let model = model(info.id)
        model.connect()
        _ = await run(model) { _ in .cancel }
        keys.delete(info.id)
        model.forgetImportedKey()
        #expect(model.phase == .connected)
        model.send(Data("kill -9 $PPID\n".utf8))
        _ = await run(model, until: { if case .failed(.authenticationFailed) = $0.phase { true } else { false } }) { _ in .cancel }
        await model.close()
    }

    @Test func cancellingThePassphraseDoesNotAskForThePassword() async throws {
        let info = try await add(KeyFactory.samples[1], saves: false)
        let model = model(info.id)
        model.connect()
        let asked = await run(model, until: { $0.phase == .idle }) { _ in .cancel }
        #expect(asked.count == 1)
    }

    @Test func aRejectedOrMissingKeyFallsBackToThePassword() async throws {
        let info = try await add(KeyFactory.samples[0])
        await authorize([])
        let rejected = model(info.id)
        rejected.connect()
        #expect(await run(rejected) { _ in password }.count == 1)
        await rejected.close()

        let missing = model(UUID())
        missing.connect()
        #expect(await run(missing) { _ in password }.count == 1)
        #expect(missing.notice?.hasPrefix("Importovaný klíč už v aplikaci není") == true)
        await missing.close()
    }
}
#endif
