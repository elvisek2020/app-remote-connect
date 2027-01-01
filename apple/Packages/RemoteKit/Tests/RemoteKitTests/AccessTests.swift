import Foundation
import RemoteDesktopCore
import RemoteDesktopSimulated
import RemoteDesktopTransport
import Synchronization
import Testing
@testable import RemoteKit

/// Otevře proud k cíli stejnou cestou jako skutečná relace a přečte, kdo se na něm ozval.
private final class BannerBackend: RemoteDesktopBackend {
    let banners = Mutex<[String]>([])
    let simulated = TestBackend()
    let port: UInt16
    init(port: UInt16) { self.port = port }
    var descriptor: BackendDescriptor { SimulatedBackend().descriptor }
    var isTunnelled: Bool { banners.withLock { !$0.isEmpty } }

    func connect(_ request: ConnectionRequest) async throws(ConnectionFailure) -> any RemoteSession {
        guard request.transport.isTunnelled else { throw .unreachable(host: "přímo", detail: "") }
        do {
            let stream = try await request.transport.openStream(port: port)
            let data = try await stream.read(upTo: 64) ?? Data()
            banners.withLock { $0.append(String(decoding: data, as: UTF8.self)) }
            await stream.close()
        } catch { throw .unreachable(host: "", detail: "\(error)") }
        return try await simulated.connect(request)
    }
}

/// Přihlášení přístupovými údaji a tunelem z úložišť.
@MainActor
struct AccessSessionTests {
    private let device = TestDevice()
    private let login = AccessLogin(name: "Společné", username: "demo")

    private func model(_ backend: any RemoteDesktopBackend, _ profile: ConnectionProfile) -> SessionModel {
        let library = device.library
        return SessionModel(profile: profile, services: SessionServices(
            secrets: device.passwords, hostKeys: InMemoryHostKeyStore(), access: { library.access(for: $0) }, makeBackend: { _ in backend },
            reconnectDelays: [.milliseconds(5), .milliseconds(5)]
        ))
    }

    private func wait(_ what: String, until condition: () -> Bool) async {
        for _ in 0..<1000 {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(5))
        }
        Issue.record("nedočkal jsem se: \(what)")
    }

    private func shared() throws -> Credentials? { try device.passwords.credentials(for: login.id, kind: .login) }

    @Test func theSharedPasswordLogsInWithoutAsking() async throws {
        try device.library.save(login, password: .set("demo"))
        let model = model(TestBackend(), ConnectionProfile(host: "mac.local", username: "jiný", login: login.id))
        #expect(model.access.account.username == "demo" && model.access.account.login == login.id)
        model.connect()
        await wait("připojení") { model.phase == .connected }
        #expect(model.pendingPrompt == nil)
        await model.close()
    }

    /// Heslo zadané při přihlášení patří do údajů, ne k připojení.
    @Test func aNewPasswordIsSavedToTheLogin() async throws {
        try device.library.save(login, password: .set("staré"))
        let profile = ConnectionProfile(host: "mac.local", username: "demo", login: login.id), model = model(TestBackend(), profile)
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        guard case .credentials(let request) = model.pendingPrompt?.prompt else { Issue.record("čekal jsem heslo"); return }
        #expect(request.attempt == 2 && model.access.account(for: request.context).login == login.id)
        model.answerPrompt(.credentials(username: "demo", password: "demo"), remember: true)
        await wait("připojení") { model.phase == .connected }
        #expect(try shared() == Credentials(username: "demo", password: "demo", server: ""))
        #expect(try device.passwords.credentials(for: profile.id, kind: .screenSharing) == nil && model.notice == nil)
        await model.close()
    }

    /// Jedno připojení heslo odmítlo a uživatel to nové uložit nechtěl. Ostatní připojení to staré potřebují dál.
    @Test func aRejectedSharedPasswordIsNotDeleted() async throws {
        try device.library.save(login, password: .set("jinde platí"))
        let model = model(TestBackend(), ConnectionProfile(host: "mac.local", login: login.id))
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"), remember: false)
        await wait("připojení") { model.phase == .connected }
        #expect(try shared()?.password == "jinde platí")
        await model.close()
    }

    @Test func aPasswordOfAnotherAccountOrADeletedLoginIsNotSaved() async throws {
        let other = AccessLogin(id: login.id, name: "Společné", username: "root")
        try device.library.save(other, password: .set("x"))
        let model = model(TestBackend(), ConnectionProfile(host: "mac.local", login: login.id))
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"), remember: true)
        await wait("připojení") { model.phase == .connected }
        #expect(try model.notice?.contains("jiným účtem") == true && shared()?.password == "x")
        await model.close()

        // Údaje někdo smazal, zatímco uživatel psal heslo.
        try device.library.save(login, password: .remove)
        let second = self.model(TestBackend(), ConnectionProfile(host: "mac.local", login: login.id))
        second.connect()
        await wait("otázka") { second.pendingPrompt != nil }
        try device.library.delete(login: login.id)
        second.answerPrompt(.credentials(username: "demo", password: "demo"), remember: true)
        await wait("připojení") { second.phase == .connected }
        #expect(try shared() == nil && second.notice?.contains("mezitím změnily") == true)
        await second.close()
    }

    /// Údaje změněné během výpadku platí hned pro další pokus. Heslo k původnímu účtu se k novému nepošle.
    @Test func reconnectingUsesTheCurrentLogin() async throws {
        try device.library.save(login, password: .set("demo"))
        let backend = TestBackend(), model = model(backend, ConnectionProfile(host: "mac.local", login: login.id))
        model.connect()
        await wait("připojení") { model.phase == .connected }
        var renamed = login
        renamed.username = "root"
        try device.logins.save(renamed)
        backend.last?.simulateDisconnect(.connectionLost(detail: ""))
        await wait("konec") { if case .failed(.authenticationFailed) = model.phase { true } else { false } }
        #expect(model.access.account.username == "root" && model.pendingPrompt == nil)
        try device.logins.save(login)
        model.connect()
        await wait("připojení") { model.phase == .connected }
        await model.close()
    }

    /// Bez tunelu se nejde přímo, ani při obnovení spojení, a nezkouší se to pořád dokola.
    @Test func aMissingTunnelNeverConnectsDirectly() async throws {
        let backend = TestBackend(), profile = ConnectionProfile(host: "mac.local", username: "demo", sshTunnel: UUID()), model = model(backend, profile)
        model.connect()
        await wait("konec") { if case .failed = model.phase { true } else { false } }
        guard case .failed(let failure) = model.phase else { return }
        #expect(backend.attemptCount == 0 && !SessionModel.isWorthRetrying(failure) && failure.detail == nil)
        #expect(failure.advice(for: .macScreenSharing).contains("v tomhle zařízení není"))

        // Terminál odkaz na tunel mít nemá. Kdyby ho přesto měl, někdo s ním počítal.
        let terminal = TerminalModel(profile: ConnectionProfile(kind: .ssh, host: "127.0.0.1", port: 9, username: "a", sshTunnel: UUID()), services: SessionServices(secrets: device.passwords, hostKeys: InMemoryHostKeyStore()))
        terminal.connect()
        await wait("konec") { if case .failed = terminal.phase { true } else { false } }
        guard case .failed(let blocked) = terminal.phase else { return }
        #expect(ConnectionAccess.Obstacle.isBehind(blocked) && !SessionModel.isWorthRetrying(blocked))
    }
}

/// Tunel přes skutečné OpenSSH z testing/ssh/test.sh. Cílem je sám SSH server, jak se vidí zevnitř.
@MainActor
@Suite(.serialized, .enabled(if: LiveSSH.port != nil))
struct TunnelSessionTests {
    private let device = TestDevice()
    private let hostKeys = InMemoryHostKeyStore()
    private let deviceKeys = InMemoryDeviceKeyStore()
    private let backend = BannerBackend(port: 22)
    /// Vlastní účet, aby se schválené klíče nepletly ostatním testům.
    private let user = "prisny"

    private func tunnel(_ change: (inout SavedTunnel) -> Void = { _ in }) throws -> SavedTunnel {
        var tunnel = SavedTunnel(name: "Brána", host: "127.0.0.1", port: LiveSSH.port!, username: user)
        change(&tunnel)
        try device.library.save(tunnel)
        return tunnel
    }

    private func model(_ tunnel: SavedTunnel, host: String = "127.0.0.1", login: UUID? = nil) throws -> SessionModel {
        let profile = ConnectionProfile(host: host, username: "demo", login: login, sshTunnel: tunnel.id), library = device.library, backend = backend
        try library.save(profile)
        return SessionModel(profile: profile, services: SessionServices(
            secrets: device.passwords, hostKeys: hostKeys, deviceKeys: deviceKeys, importedKeys: device.keys, access: { library.access(for: $0) },
            makeBackend: { _ in backend }, reconnectDelays: [.milliseconds(20), .milliseconds(200), .milliseconds(500)]
        ))
    }

    /// Odpovídá na otázky, dokud nenastane konec, a vrátí je i s ověřením klíče serveru.
    private func run(_ model: SessionModel, until isDone: (SessionModel) -> Bool = { $0.phase == .connected }, tunnelPassword: String? = nil, remember: Bool = true) async -> [SessionPrompt] {
        var asked: [SessionPrompt] = []
        for _ in 0..<2000 where !isDone(model) {
            if let prompt = model.pendingPrompt?.prompt {
                asked.append(prompt)
                switch prompt {
                case .hostKey: model.answerPrompt(.trustHostKey(remember: true))
                case .credentials(let request) where request.context.isSSH:
                    model.answerPrompt(tunnelPassword.map { .credentials(username: user, password: $0) } ?? .cancel, remember: remember)
                case .credentials: model.answerPrompt(.credentials(username: "demo", password: "demo"), remember: remember)
                case .keyPassphrase: model.answerPrompt(.passphrase("heslo"))
                default: model.answerPrompt(.cancel)
                }
            }
            try? await Task.sleep(for: .milliseconds(5))
        }
        #expect(isDone(model), "\(model.phase)")
        return asked
    }

    /// Přidá veřejný klíč účtu, kterým se testy tunelu přihlašují.
    private func authorize(_ line: String) async {
        let model = TerminalModel(
            profile: ConnectionProfile(kind: .ssh, host: "127.0.0.1", port: LiveSSH.port, username: user),
            services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore())
        )
        var text = ""
        model.attach { text += String(decoding: $0, as: UTF8.self) }
        model.connect()
        for _ in 0..<2000 where model.phase != .connected {
            switch model.pendingPrompt?.prompt {
            case .hostKey: model.answerPrompt(.trustHostKey(remember: true))
            case .credentials: model.answerPrompt(.credentials(username: user, password: LiveSSH.password))
            default: break
            }
            try? await Task.sleep(for: .milliseconds(5))
        }
        model.send(Data("mkdir -p ~/.ssh; echo '\(line)' >> ~/.ssh/authorized_keys; chmod -R go= ~/.ssh; echo ho''tovo\n".utf8))
        for _ in 0..<1000 where !text.contains("hotovo") { try? await Task.sleep(for: .milliseconds(5)) }
        #expect(text.contains("hotovo"))
        await model.close()
    }

    private func isServer(_ banner: String?) -> Bool { banner?.hasPrefix("SSH-2.0-OpenSSH") == true }

    @Test func aPasswordIsSavedToTheTunnelAndReused() async throws {
        let tunnel = try tunnel(), first = try model(tunnel)
        first.connect()
        let asked = await run(first, tunnelPassword: LiveSSH.password)
        // Nejdřív klíč serveru, pak teprve heslo.
        #expect(asked.count == 3)
        guard case .hostKey = asked.first else { Issue.record("\(asked)"); return }
        #expect(backend.banners.withLock { isServer($0.last) })
        #expect(try device.passwords.credentials(for: tunnel.id, kind: .ssh) == Credentials(username: user, password: LiveSSH.password, server: "127.0.0.1:\(LiveSSH.port!)"))
        #expect(try device.passwords.credentials(for: first.profile.id, kind: .ssh) == nil)
        await first.close()
        // Druhé připojení stejným tunelem se na jeho heslo už neptá.
        let second = try model(tunnel, host: "localhost")
        second.connect()
        let again = await run(second)
        #expect(again.count == 1 && again.allSatisfy { if case .credentials(let request) = $0 { !request.context.isSSH } else { false } })
        // A po výpadku se neptá na nic.
        backend.simulated.last?.simulateDisconnect(.connectionLost(detail: ""))
        for _ in 0..<1000 where second.phase == .connected { try? await Task.sleep(for: .milliseconds(1)) }
        #expect(await run(second).isEmpty && backend.banners.withLock { $0.count } == 3)
        await second.close()
    }

    @Test func sharedLoginsWorkForTheTunnel() async throws {
        let login = AccessLogin(name: "Brána", username: user)
        try device.library.save(login)
        let tunnel = try tunnel { ($0.username, $0.login) = ("", login.id) }, first = try model(tunnel)
        first.connect()
        _ = await run(first, tunnelPassword: LiveSSH.password)
        #expect(try device.passwords.credentials(for: login.id, kind: .login) == Credentials(username: user, password: LiveSSH.password, server: ""))
        #expect(try device.passwords.credentials(for: tunnel.id, kind: .ssh) == nil)
        await first.close()
        // Údaje jsou pryč a jejich jméno tunelu zůstalo, takže se zeptá na heslo.
        try device.library.delete(login: login.id)
        let second = try model(tunnel)
        second.connect()
        #expect(await run(second, tunnelPassword: LiveSSH.password).count == 2 && second.access.tunnel?.account.username == user)
        await second.close()
    }

    /// Heslo od starší verze je ještě u připojení. Tunel ho použije, ale jen ke svému serveru a účtu.
    @Test func anOldPasswordStillOpensTheTunnel() async throws {
        let tunnel = try tunnel(), model = try model(tunnel)
        try device.passwords.save(Credentials(username: user, password: LiveSSH.password, server: "127.0.0.1:\(LiveSSH.port!)"), for: model.profile.id, kind: .ssh)
        model.connect()
        #expect(await run(model).count == 2)
        await model.close()
        try device.passwords.save(Credentials(username: user, password: LiveSSH.password, server: "jiny:22"), for: model.profile.id, kind: .ssh)
        let other = try self.model(tunnel)
        try device.passwords.save(Credentials(username: user, password: LiveSSH.password, server: "jiny:22"), for: other.profile.id, kind: .ssh)
        other.connect()
        let asked = await run(other, tunnelPassword: LiveSSH.password)
        #expect(asked.contains { if case .credentials(let request) = $0 { request.context.isSSH } else { false } })
        await other.close()
    }

    @Test func theDeviceKeyOpensTheTunnel() async throws {
        await authorize(deviceKeys.key().authorizedKeysLine(comment: "zarizeni"))
        let model = try model(try tunnel { $0.sshLoginMethod = .deviceKey })
        model.connect()
        let asked = await run(model)
        #expect(asked.count == 2 && model.keyFailure == nil && model.notice == nil && backend.isTunnelled)
        // Obnovení spojení se klíčem přihlásí samo.
        backend.simulated.last?.simulateDisconnect(.connectionLost(detail: ""))
        for _ in 0..<1000 where model.phase == .connected { try? await Task.sleep(for: .milliseconds(1)) }
        #expect(await run(model).isEmpty)
        await model.close()
    }

    #if os(macOS)
    @Test func anImportedKeyOpensTheTunnel() async throws {
        // Klíč chráněný heslem, které uživatel uložit nechtěl.
        let sample = KeyFactory.samples[2]
        let key = try await SSHKeyFile(KeyFactory.make(sample).file).unlocked(name: "Klíč", passphrase: sample.passphrase, savesPassphrase: false)
        try device.keys.add(key)
        await authorize(key.info.authorizedKeysLine)
        let login = AccessLogin(name: "Klíčem", username: user, method: .importedKey(key.info.id))
        try device.library.save(login)
        let tunnel = try tunnel { $0.login = login.id }, model = try model(tunnel)
        model.connect()
        let asked = await run(model)
        #expect(asked.count == 3 && asked.contains { if case .keyPassphrase(let request) = $0 { request.keyName == "Klíč" } else { false } })
        backend.simulated.last?.simulateDisconnect(.connectionLost(detail: ""))
        for _ in 0..<1000 where model.phase == .connected { try? await Task.sleep(for: .milliseconds(1)) }
        #expect(await run(model).isEmpty)

        // Klíč zmizel: běžící relace se jím podruhé nepřihlásí a sama se na nic neptá.
        try device.keys.delete(key.info.id)
        model.forgetImportedKey()
        backend.simulated.last?.simulateDisconnect(.connectionLost(detail: ""))
        for _ in 0..<1000 where model.phase == .connected { try? await Task.sleep(for: .milliseconds(1)) }
        _ = await run(model, until: { if case .failed(.authenticationFailed) = $0.phase { true } else { false } })
        #expect(model.keyFailure?.contains("už v aplikaci není") == true)
        await model.close()
    }
    #endif

    /// Neschválený nebo změněný klíč serveru: heslo se z úložiště ani nepřečte.
    @Test func nothingSecretIsUsedBeforeTheServerIsVerified() async throws {
        final class Watching: SecretStore {
            let reads = Mutex<[SecretKind]>([])
            func credentials(for id: UUID, kind: SecretKind) -> Credentials? {
                reads.withLock { $0.append(kind) }
                return nil
            }
            func save(_ credentials: Credentials, for id: UUID, kind: SecretKind) {}
            func delete(for id: UUID, kind: SecretKind) {}
        }
        let tunnel = try tunnel(), secrets = Watching(), library = device.library, backend = backend
        await hostKeys.remember(KnownHostKey(algorithm: "ssh-ed25519", keyData: Data([1]), fingerprint: "SHA256:starý"), for: tunnel.endpoint)
        let model = SessionModel(profile: ConnectionProfile(host: "a", username: "demo", sshTunnel: tunnel.id), services: SessionServices(
            secrets: secrets, hostKeys: hostKeys, access: { library.access(for: $0) }, makeBackend: { _ in backend }
        ))
        model.connect()
        let asked = await run(model, until: { $0.phase == .failed(.hostKeyRejected(host: "127.0.0.1")) })
        #expect(asked.count == 1 && secrets.reads.withLock { $0.isEmpty } && !backend.isTunnelled)
    }
}
