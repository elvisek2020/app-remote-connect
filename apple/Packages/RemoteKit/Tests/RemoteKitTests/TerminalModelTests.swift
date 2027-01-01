import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Synchronization
import Testing
@testable import RemoteKit

/// Místní server z testing/ssh/test.sh. Bez něj se tyto testy přeskočí.
enum LiveSSH {
    static let environment = ProcessInfo.processInfo.environment
    static let port = environment["SSH_TEST_PORT"].flatMap(UInt16.init)
    static let password = environment["SSH_TEST_PASSWORD"] ?? ""
}

@MainActor
@Suite(.serialized, .enabled(if: LiveSSH.port != nil))
struct TerminalModelTests {
    let secrets = InMemorySecretStore()
    let hostKeys = InMemoryHostKeyStore()
    let deviceKeys = InMemoryDeviceKeyStore()
    let profile = ConnectionProfile(kind: .ssh, host: "127.0.0.1", port: LiveSSH.port, username: "tester")

    final class Screen {
        var text = ""
        /// Kolik výstupu už test spotřeboval.
        func take(through end: String) -> String? {
            guard let range = text.range(of: end, options: .literal) else { return nil }
            defer { text = String(text[range.upperBound...]) }
            return String(text[..<range.upperBound])
        }
    }

    private func wait(_ what: String, until condition: () -> Bool) async {
        for _ in 0..<1200 {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(10))
        }
        Issue.record("nedočkal jsem se: \(what)")
    }

    private func model(_ change: (inout ConnectionProfile) -> Void = { _ in }) -> (TerminalModel, Screen) {
        var profile = profile
        change(&profile)
        let model = TerminalModel(profile: profile, services: SessionServices(
            secrets: secrets, hostKeys: hostKeys, deviceKeys: deviceKeys, reconnectDelays: [.milliseconds(20), .milliseconds(200)]
        ))
        let screen = Screen()
        model.attach { screen.text += String(decoding: $0, as: UTF8.self) }
        return (model, screen)
    }

    /// Schválí klíč serveru, zadá heslo a připraví čistý shell bez výzvy.
    private func connected(_ change: (inout ConnectionProfile) -> Void = { _ in }, password: String = LiveSSH.password) async -> (TerminalModel, Screen) {
        let (model, screen) = model(change)
        model.connect()
        await wait("připojení") {
            switch model.pendingPrompt?.prompt {
            case .hostKey: model.answerPrompt(.trustHostKey(remember: true))
            case .credentials: model.answerPrompt(.credentials(username: "tester", password: password), remember: true)
            default: break
            }
            return model.phase == .connected
        }
        await prepare(model, screen)
        return (model, screen)
    }

    private func prepare(_ model: TerminalModel, _ screen: Screen) async {
        type(model, "PS1= PS2=; bind 'set enable-bracketed-paste off'; stty -echo; echo re''ady\n")
        await wait("shell") { screen.take(through: "ready\r\n") != nil }
    }

    private func type(_ model: TerminalModel, _ text: String) { model.send(Data(text.utf8)) }

    private func run(_ command: String, _ model: TerminalModel, _ screen: Screen) async -> String {
        type(model, command + "; echo e''nd\n")
        var output: String?
        await wait(command) {
            output = screen.take(through: "end\r\n")
            return output != nil
        }
        return output.map { String($0.dropLast("end\r\n".count)) } ?? ""
    }

    @Test func passwordLoginSizeAndCzechText() async {
        let (model, screen) = await connected()
        #expect(await run("stty size; echo $TERM", model, screen) == "24 80\r\nxterm-256color\r\n")
        model.resize(columns: 120, rows: 40)
        #expect(await run("stty size", model, screen) == "40 120\r\n")
        #expect(await run("echo 'Příliš žluťoučký kůň'", model, screen) == "Příliš žluťoučký kůň\r\n")
        #expect(secrets.credentials(for: profile.id, kind: .ssh)?.server == "127.0.0.1:\(LiveSSH.port!)")

        type(model, "exit\n")
        await wait("konec") { model.phase == .ended(.remoteClosed(detail: nil)) }
        // Podruhé už bez otázek.
        model.connect()
        await wait("druhé připojení") { model.phase == .connected }
        #expect(model.pendingPrompt == nil)
        await model.close()
        #expect(model.phase == .idle)
    }

    /// Opakuje příkaz, dokud nevypíše, co má.
    private func until(_ expected: String, _ command: String, _ model: TerminalModel, _ screen: Screen) async {
        var output = ""
        for _ in 0..<100 {
            output = await run("\(command) 2>/dev/null", model, screen)
            if output == expected + "\r\n" { return }
            try? await Task.sleep(for: .milliseconds(50))
        }
        Issue.record("\(command): čekal jsem \(expected), naposledy \(output)")
    }

    /// Po výpadku se terminál vrátí do téže relace `tmux`, i s tím, co v ní běželo. Na server se dívá druhý, obyčejný terminál.
    @Test func tmuxContinuesWhereItStopped() async {
        let (side, sideScreen) = await connected(), name = "zkouska-\(UUID().uuidString.prefix(8))"
        let clients = "tmux list-clients -t \(name) -F '#{client_session}'"
        let (model, screen) = model { $0.tmux = name }
        model.connect()
        await wait("připojení") { model.phase == .connected || model.pendingPrompt != nil }
        #expect(model.phase == .connected && model.isInTmux && model.notice == nil)
        await until(name, clients, side, sideScreen)
        type(model, "ZNAK=stejny; echo $ZNAK > /tmp/\(name).1\n")
        await until("stejny", "cat /tmp/\(name).1", side, sideScreen)

        // Zabije proces, který spojení na serveru obsluhuje. Uvnitř tmux by $PPID byl sám tmux.
        _ = await run("kill -9 $(ps -o ppid= -p $(tmux list-clients -t \(name) -F '#{client_pid}'))", side, sideScreen)
        await wait("výpadek") { screen.text.contains("přerušilo") }
        await wait("obnovení") { model.phase == .connected }
        #expect(model.isInTmux && !screen.text.contains("mimo tmux"))
        await until(name, clients, side, sideScreen)
        type(model, "echo $ZNAK > /tmp/\(name).2\n")
        await until("stejny", "cat /tmp/\(name).2", side, sideScreen)

        _ = await run("tmux kill-session -t \(name); rm -f /tmp/\(name).*", side, sideScreen)
        await wait("konec") { model.phase == .ended(.remoteClosed(detail: nil)) }
        await side.close()
    }

    @Test func deviceKeyLogin() async {
        let line = deviceKeys.key().authorizedKeysLine(comment: "test na iPadu; rm -rf /")
        #expect(line.hasSuffix(" testnaiPadurm-rf"))
        let (first, screen) = await connected()
        _ = await run("mkdir -p ~/.ssh && echo '\(line)' > ~/.ssh/authorized_keys && chmod -R go= ~/.ssh", first, screen)
        await first.close()

        try? secrets.deleteAll(for: profile.id)
        let (model, _) = model { $0.usesDeviceKey = true }
        model.connect()
        await wait("připojení klíčem") { model.phase == .connected || model.pendingPrompt != nil }
        #expect(model.phase == .connected)
        #expect(model.pendingPrompt == nil)
        await model.close()
    }

    @Test func wrongPasswordAsksAgainAndIsNotSaved() async {
        let (model, _) = model()
        model.connect()
        await wait("klíč serveru") { model.pendingPrompt != nil }
        model.answerPrompt(.trustHostKey(remember: true))
        await wait("heslo") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "tester", password: "špatné"), remember: true)
        await wait("druhý dotaz") {
            if case .credentials(let request) = model.pendingPrompt?.prompt { request.attempt == 2 } else { false }
        }
        #expect(secrets.credentials(for: profile.id, kind: .ssh) == nil)
        await model.close()
        #expect(model.phase == .idle)
    }

    @Test func aChangedServerKeyBlocksTheConnection() async {
        await hostKeys.remember(KnownHostKey(algorithm: "ssh-ed25519", keyData: Data([1]), fingerprint: "SHA256:starý"), for: profile.endpoint)
        let (model, _) = model()
        model.connect()
        await wait("varování") { model.pendingPrompt != nil }
        guard case .hostKey(let challenge) = model.pendingPrompt?.prompt else { Issue.record("čekal jsem klíč"); return }
        #expect(challenge.status == .changed(previousFingerprint: "SHA256:starý"))
        model.answerPrompt(.trustHostKey(remember: true))
        await wait("odmítnutí") { model.phase == .failed(.hostKeyRejected(host: "127.0.0.1")) }
    }

    /// Uložený klíč se nezmění, takže po vypnutí volby změněný server zase neprojde.
    @Test func anUncheckedServerConnectsWithoutAsking() async {
        let old = KnownHostKey(algorithm: "ssh-ed25519", keyData: Data([1]), fingerprint: "SHA256:starý")
        await hostKeys.remember(old, for: profile.endpoint)
        let (model, _) = model { $0.skipsServerCheck = true }
        model.connect()
        await wait("připojení") {
            switch model.pendingPrompt?.prompt {
            case .hostKey:
                Issue.record("aplikace se ptá na klíč serveru")
                model.answerPrompt(.cancel)
            case .credentials: model.answerPrompt(.credentials(username: "tester", password: LiveSSH.password))
            default: break
            }
            return model.phase == .connected
        }
        #expect(await hostKeys.knownKey(for: profile.endpoint) == old)
        await model.close()
    }

    /// Uživatel volbu vypnul, zatímco relace běžela. Obnovit se sama nesmí: uložený klíč je jiný.
    @Test func aReconnectChecksTheServerAgain() async {
        await hostKeys.remember(KnownHostKey(algorithm: "ssh-ed25519", keyData: Data([1]), fingerprint: "SHA256:starý"), for: profile.endpoint)
        var profile = profile
        let isSkipped = Mutex(true)
        profile.skipsServerCheck = true
        secrets.save(Credentials(username: "tester", password: LiveSSH.password, server: profile.endpoint.description), for: profile.id, kind: .ssh)
        let model = TerminalModel(profile: profile, services: SessionServices(
            secrets: secrets, hostKeys: hostKeys, skipsServerCheck: { _ in isSkipped.withLock { $0 } }, reconnectDelays: [.milliseconds(20)]
        ))
        model.connect()
        await wait("připojení") { model.phase == .connected || model.pendingPrompt != nil }
        #expect(model.phase == .connected && model.skipsServerCheck)
        isSkipped.withLock { $0 = false }
        type(model, "kill -9 $PPID\n")
        await wait("odmítnutí") { model.phase == .failed(.hostKeyRejected(host: "127.0.0.1")) }
        #expect(!model.skipsServerCheck)
    }

    @Test func aLostConnectionIsRestored() async {
        let (model, screen) = await connected()
        // Zabije proces, který spojení na serveru obsluhuje: terminál se nerozloučí.
        type(model, "kill -9 $PPID\n")
        await wait("výpadek") { screen.text.contains("přerušilo") }
        await wait("obnovení") { model.phase == .connected }
        #expect(model.pendingPrompt == nil)
        await prepare(model, screen)
        #expect(await run("echo zpět", model, screen) == "zpět\r\n")
        await model.close()
    }

    @Test func longOutputAndFastTypingStayInOrder() async {
        let (model, screen) = await connected()
        let lines = await run("seq 1 40000", model, screen).split(separator: "\r\n")
        #expect(lines.count == 40000 && lines.last == "40000")
        type(model, "cat > /tmp/psano\n")
        let text = String((0..<3000).map { "abcdefghij"["abcdefghij".index("abcdefghij".startIndex, offsetBy: $0 % 10)] })
        for chunk in stride(from: 0, to: 3000, by: 60) { type(model, String(text.dropFirst(chunk).prefix(60)) + "\n") }
        type(model, "\u{4}")
        #expect(await run("tr -d '\\n' < /tmp/psano | md5sum; printf %s '\(text)' | md5sum", model, screen).split(separator: "\r\n").map { $0.prefix(32) }.reduce(into: Set()) { $0.insert($1) }.count == 1)
        await model.close()
    }

    @Test func fullScreenProgramsFollowTheWindow() async {
        let (model, screen) = await connected()
        model.resize(columns: 100, rows: 30)
        type(model, "vim -u NONE -c 'set laststatus=2 statusline=%{&columns}x%{&lines}'\n")
        await wait("vim") { screen.text.contains("100x30") }
        model.resize(columns: 60, rows: 20)
        await wait("vim po změně") { screen.text.contains("60x20") }
        type(model, ":q!\r")
        await wait("konec vimu") { screen.text.contains("\u{1B}[?1049l") }
        await model.close()
    }
}

/// Servery, které se nechovají jako OpenSSH (testing/ssh/rude.py).
@MainActor
@Suite(.serialized, .enabled(if: LiveSSH.port != nil))
struct RudeServerTests {
    private struct LockedKeychain: DeviceKeyStore {
        func key() throws -> DeviceKey { throw KeychainError(status: errSecInteractionNotAllowed) }
    }

    /// Připojí se a počká, až relace skončí nebo selže.
    private func outcome(
        of user: String, port: UInt16? = LiveSSH.environment["SSH_TEST_RUDE_PORT"].flatMap(UInt16.init),
        password: String = "cokoli", deviceKeys: any DeviceKeyStore = InMemoryDeviceKeyStore(), usesKey: Bool = false, tmux: String? = nil,
        until isDone: (TerminalModel) -> Bool = { if case .ended = $0.phase { true } else if case .failed = $0.phase { true } else { false } }
    ) async -> (model: TerminalModel, text: String) {
        var profile = ConnectionProfile(kind: .ssh, host: "127.0.0.1", port: port, username: user)
        (profile.usesDeviceKey, profile.tmux) = (usesKey, tmux)
        let model = TerminalModel(profile: profile, services: SessionServices(
            secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore(), deviceKeys: deviceKeys,
            reconnectDelays: [.milliseconds(20), .milliseconds(50), .milliseconds(100)]
        ))
        var text = ""
        model.attach { text += String(decoding: $0, as: UTF8.self) }
        model.connect()
        for _ in 0..<1500 where !isDone(model) {
            switch model.pendingPrompt?.prompt {
            case .hostKey: model.answerPrompt(.trustHostKey(remember: true))
            case .credentials: model.answerPrompt(.credentials(username: user, password: password))
            default: break
            }
            try? await Task.sleep(for: .milliseconds(10))
        }
        return (model, text)
    }

    @Test func errorOutputIsShownAndTheSessionEnds() async {
        let (model, text) = await outcome(of: "stderr")
        #expect(model.phase == .ended(.remoteClosed(detail: nil)))
        #expect(text.contains("ucet je zablokovany"))
        #expect(model.notice == nil)
    }

    /// Server příkazy odmítá, takže se otevře obyčejný terminál a uživatel ví proč.
    @Test func aRefusedTmuxOpensAnOrdinaryTerminal() async {
        let (model, text) = await outcome(of: "stderr", tmux: "zkouska")
        #expect(model.phase == .ended(.remoteClosed(detail: nil)) && !model.isInTmux)
        #expect(text.contains("ucet je zablokovany"))
        #expect(model.notice == "Server nedovolil spustit tmux, otevřel se běžný terminál.")
    }

    @Test(arguments: 0..<5) func aConnectionClosedRightAfterTheShellIsNotALoss(_: Int) async {
        let (model, text) = await outcome(of: "abrupt")
        #expect(model.phase == .ended(.remoteClosed(detail: nil)))
        #expect(text.contains("posledni radek"))
        #expect(!text.contains("přerušilo"))
    }

    /// Výpadek při přihlášení klíčem není odmítnutý klíč: nemá se ptát na heslo a má se zkoušet dál.
    @Test func aDropDuringKeyLoginIsNotARejection() async {
        var asked = 0
        let (model, _) = await outcome(of: "keydrop", usesKey: true, until: {
            if case .credentials = $0.pendingPrompt?.prompt { asked += 1 }
            if case .failed = $0.phase { return true } else { return false }
        })
        guard case .failed(let failure) = model.phase else { Issue.record("\(model.phase)"); return }
        #expect(SessionModel.isWorthRetrying(failure) && asked == 0)
    }

    @Test func aRefusedTerminalIsNotRetriedButADropIs() async {
        guard case .failed(.permissionDenied) = await outcome(of: "refuse").model.phase else { Issue.record("odmítnutí"); return }
        guard case .failed(.unreachable) = await outcome(of: "drop").model.phase else { Issue.record("přerušení"); return }
    }

    @Test func aServerThatAlwaysDropsIsGivenUp() async {
        let (model, text) = await outcome(of: "flaky")
        guard case .ended(.connectionLost) = model.phase else { Issue.record("\(model.phase)"); return }
        #expect(text.components(separatedBy: "přerušilo").count - 1 == 3)
    }

    @Test func aServerThatClosesBeforeTheHandshakeCanBeRetried() async throws {
        let listener = socket(AF_INET, SOCK_STREAM, 0)
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                _ = bind(listener, $0, length)
                _ = getsockname(listener, $0, &length)
            }
        }
        listen(listener, 5)
        Thread.detachNewThread {
            while case let client = accept(listener, nil, nil), client >= 0 { close(client) }
        }
        defer { close(listener) }
        let (model, _) = await outcome(of: "tester", port: UInt16(bigEndian: address.sin_port))
        guard case .failed(let failure) = model.phase else { Issue.record("\(model.phase)"); return }
        #expect(SessionModel.isWorthRetrying(failure))
    }

    @Test func anUnreadableDeviceKeyFallsBackToThePassword() async {
        let (model, _) = await outcome(
            of: "tester", port: LiveSSH.port, password: LiveSSH.password, deviceKeys: LockedKeychain(), usesKey: true,
            until: { $0.phase == .connected }
        )
        #expect(model.phase == .connected)
        #expect(model.notice?.hasPrefix("Klíč tohoto zařízení nejde načíst") == true)
        await model.close()
    }
}

@MainActor
struct SharedConnectionTests {
    /// Připojení mohl uživatel upravit, zatímco terminál běžel. Soubory pak nesmí jít na starý server ani přes neověřený.
    @Test func filesUseTheTerminalOnlyForTheSameServer() {
        let profile = ConnectionProfile(kind: .ssh, host: "a.example", username: "jana")
        let model = TerminalModel(profile: profile, services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore()))
        func leads(_ change: (inout ConnectionProfile) -> Void) -> Bool {
            var changed = profile
            change(&changed)
            return model.leads(to: changed, ConnectionAccess(changed))
        }
        #expect(leads { $0.name = "Jiný název" })
        #expect(!leads { $0.host = "b.example" } && !leads { $0.port = 2222 } && !leads { $0.username = "root" } && !leads { $0.skipsServerCheck = true })
        #expect(!leads { $0.sshLoginMethod = .deviceKey })
        // Jméno je ze společných údajů a ty se změnily.
        let login = AccessLogin(name: "Správa", username: "jana")
        #expect(!model.leads(to: profile, ConnectionAccess(ConnectionProfile(id: profile.id, kind: .ssh, host: "a.example", login: login.id), logins: { _ in login })))
    }

    /// Terminál se spojil bez ověření a volba se potom vypnula.
    @Test func filesDoNotUseAnUncheckedTerminal() {
        var profile = ConnectionProfile(kind: .ssh, host: "a.example", username: "jana")
        profile.skipsServerCheck = true
        let model = TerminalModel(profile: profile, services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore()))
        #expect(model.leads(to: profile, ConnectionAccess(profile)))
        profile.skipsServerCheck = false
        #expect(!model.leads(to: profile, ConnectionAccess(profile)))
    }
}

struct DeviceKeyTests {
    @Test func survivesStorage() throws {
        let key = DeviceKey()
        let restored = try DeviceKey(rawRepresentation: key.rawRepresentation)
        #expect(restored.authorizedKeysLine(comment: "iPad") == key.authorizedKeysLine(comment: "iPad"))
        #expect(key.authorizedKeysLine(comment: "").hasPrefix("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI"))
    }

    @Test func sshProfiles() {
        let profile = ConnectionProfile(kind: .ssh, host: "pi", username: "pi")
        #expect(profile.port == 22 && profile.isComplete && ConnectionAccess(profile).identityServer == Endpoint(host: "pi", port: 22))
    }
}
