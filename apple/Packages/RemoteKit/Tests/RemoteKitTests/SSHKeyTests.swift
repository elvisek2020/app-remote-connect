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

    /// Co se s textem stane při kopírování, posílání a ukládání na Windows.
    @Test(arguments: [KeyFactory.samples[0], KeyFactory.samples[7]]) func survivesCopying(_ sample: KeyFactory.Sample) async throws {
        let (data, _, fingerprint) = try KeyFactory.make(sample)
        let text = String(decoding: data, as: UTF8.self)
        for damaged in [
            text.replacingOccurrences(of: "\n", with: "\r\n"), text.trimmingCharacters(in: .newlines), "\u{FEFF}" + text,
            // Klíč uložený na jednom řádku, třeba v proměnné prostředí.
            text.contains("OPENSSH") ? text.replacingOccurrences(of: "([^-])\n([^-])", with: "$1$2", options: .regularExpression) : text,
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
        let rubbish = try SSHKeyFile(Data("-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----".utf8))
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
