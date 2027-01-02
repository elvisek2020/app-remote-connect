import AppleScreenSharing
import Foundation
import Network
import RemoteDesktopCore
import RemoteDesktopInteraction
import RemoteDesktopSimulated
import RemoteDesktopTransport
import Synchronization
import Testing
@testable import RemoteKit

/// Simulovaný Mac, který si pamatuje vytvořené relace.
final class TestBackend: RemoteDesktopBackend {
    let scenario: Mutex<SimulationScenario>
    let sessions = Mutex<[SimulatedSession]>([])
    let attempts = Mutex(0)

    init(_ change: (inout SimulationScenario) -> Void = { _ in }) {
        var scenario = SimulationScenario.standard
        scenario.phaseDelay = .milliseconds(1)
        scenario.provesServerIdentity = true
        change(&scenario)
        self.scenario = Mutex(scenario)
    }

    var descriptor: BackendDescriptor { SimulatedBackend().descriptor }
    var last: SimulatedSession? { sessions.withLock { $0.last } }
    var attemptCount: Int { attempts.withLock { $0 } }

    func connect(_ request: ConnectionRequest) async throws(ConnectionFailure) -> any RemoteSession {
        attempts.withLock { $0 += 1 }
        let backend = SimulatedBackend(scenario: scenario.withLock { $0 })
        let session = try await backend.connectSimulated(request)
        sessions.withLock { $0.append(session) }
        return session
    }
}

@MainActor
final class TestPasteboard: LocalPasteboard {
    var changeCount = 0
    var text: String?
    func plainText() -> String? { text }
    func setPlainText(_ text: String) { copy(text) }
    func copy(_ text: String) { self.text = text; changeCount += 1 }
}

@MainActor
struct SessionModelTests {
    let secrets = InMemorySecretStore()
    let pasteboard = TestPasteboard()
    let profile = ConnectionProfile(host: "mac.local", username: "demo")

    func model(_ backend: any RemoteDesktopBackend, profile: ConnectionProfile? = nil) -> SessionModel {
        SessionModel(
            profile: profile ?? self.profile,
            services: SessionServices(
                secrets: secrets, hostKeys: InMemoryHostKeyStore(), makeBackend: { _ in backend },
                reconnectDelays: [.milliseconds(5), .milliseconds(5), .milliseconds(5)]
            ),
            pasteboard: pasteboard
        )
    }

    func wait(_ what: String, until condition: () -> Bool) async {
        for _ in 0..<1000 {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(5))
        }
        Issue.record("nedočkal jsem se: \(what)")
    }

    func connected(_ backend: TestBackend, remember: Bool = false) async -> SessionModel {
        let model = model(backend)
        model.connect()
        await wait("otázka na heslo") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"), remember: remember)
        await wait("připojení") { model.phase == .connected }
        return model
    }

    /// Okno, které systém na pozadí uvolnil, o návratu do popředí neví a probudí relaci až nová plocha.
    @Test func aSuspendedSessionWakesUpOnce() async {
        let backend = TestBackend(), model = await connected(backend)
        model.enterForeground()
        #expect(backend.last?.state == .connected)
        await model.enterBackground().value
        #expect(backend.last?.state == .suspended)
        model.enterForeground()
        model.enterForeground()
        await wait("probuzení") { backend.last?.state == .connected }
        #expect(model.phase == .connected)
        await model.close()
    }

    /// Relace za jinou záložkou: spojení běží dál, ale bez vstupu, schránky a kreslení.
    @Test func aHiddenSessionRunsWithoutInput() async throws {
        let backend = TestBackend(), model = await connected(backend), remote = try #require(backend.last)
        func keys() -> [KeyEvent] { remote.receivedInput.compactMap { if case .key(let event) = $0 { event } else { nil } } }
        model.setView(size: ViewSize(width: 800, height: 600), scale: 2)
        model.setActive(true)
        model.keyDown(.leftShift)
        model.keyDown(.a)
        model.setShown(false)
        #expect(!model.isShown && model.renderer.isDrawingSuspended)
        // Co bylo stisknuté, se pustilo.
        #expect(Set(keys().filter { $0.phase == .up }.map(\.key)) == [.leftShift, .a])

        let count = remote.receivedInput.count
        model.keyDown(.b)
        model.insertText("x")
        model.movePointer(to: ViewPoint(x: 100, y: 100))
        model.setPointerButtons(.primary, at: ViewPoint(x: 100, y: 100))
        #expect(remote.receivedInput.count == count)
        pasteboard.copy("jen tady")
        try await Task.sleep(for: .milliseconds(900))
        #expect(!remote.remoteClipboard.contains { $0.text == "jen tady" })
        #expect(model.phase == .connected && remote.state == .connected)

        // Po návratu dostane obojí zase až v okně v popředí.
        model.setShown(true)
        #expect(!model.renderer.isDrawingSuspended)
        model.setActive(true)
        model.keyDown(.b)
        #expect(keys().last?.key == .b)
        await wait("schránka") { remote.remoteClipboard.contains { $0.text == "jen tady" } }
        await model.close()
    }

    /// Spojení obnovené ve skrytu nesmí začít kreslit.
    @Test func aHiddenSessionReconnectsQuietly() async throws {
        let backend = TestBackend(), model = await connected(backend)
        model.setShown(false)
        backend.last?.simulateDisconnect(.connectionLost(detail: ""))
        await wait("obnovení") { backend.sessions.withLock { $0.count } == 2 && model.phase == .connected }
        #expect(model.renderer.isDrawingSuspended)
        model.setShown(true)
        #expect(!model.renderer.isDrawingSuspended)
        await model.close()
    }

    @Test func savesThePasswordOnlyAfterItWorked() async {
        let backend = TestBackend()
        let model = model(backend)
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "špatné"), remember: true)
        await wait("druhá otázka") {
            if case .credentials(let request) = model.pendingPrompt?.prompt { request.attempt == 2 } else { false }
        }
        #expect(secrets.credentials(for: profile.id, kind: .screenSharing) == nil)
        model.answerPrompt(.credentials(username: "demo", password: "demo"), remember: true)
        await wait("připojení") { model.phase == .connected }
        #expect(secrets.credentials(for: profile.id, kind: .screenSharing) == Credentials(username: "demo", password: "demo", server: "mac.local:5900"))
        await model.close()
    }

    @Test func doesNotSaveWithoutBeingAsked() async {
        let model = await connected(TestBackend())
        #expect(secrets.credentials(for: profile.id, kind: .screenSharing) == nil)
        await model.close()
    }

    @Test func usesTheSavedPassword() async {
        secrets.save(Credentials(username: "demo", password: "demo", server: "mac.local:5900"), for: profile.id, kind: .screenSharing)
        let model = model(TestBackend())
        model.connect()
        await wait("připojení") { model.phase == .connected }
        #expect(model.pendingPrompt == nil)
        await model.close()
    }

    @Test func neverSendsASavedPasswordToAnotherServer() async {
        // Relace otevřená před úpravou profilu uloží heslo až po ní.
        let old = await connected(TestBackend(), remember: true)
        await old.close()
        var edited = profile
        edited.host = "jiny.local"
        let model = model(TestBackend(), profile: edited)
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        await model.close()
    }

    @Test func aReplacedPasswordThatIsNotSavedRemovesTheOldOne() async {
        secrets.save(Credentials(username: "demo", password: "staré", server: "mac.local:5900"), for: profile.id, kind: .screenSharing)
        let model = await connected(TestBackend())
        #expect(secrets.credentials(for: profile.id, kind: .screenSharing) == nil)
        await model.close()
    }

    @Test func forgettingPasswordsReachesTheRunningSession() async {
        let backend = TestBackend()
        let model = await connected(backend)
        model.forgetCredentials()
        backend.last?.simulateDisconnect(.remoteClosed(detail: nil))
        await wait("konec") { if case .ended = model.phase { true } else { false } }
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        await model.close()
    }

    /// Knihovna v tunelu šifrování nevyžaduje, musí ho proto hlídat relace sama.
    @Test func refusesAnUnencryptedSessionTheLibraryAccepted() async {
        let backend = LenientBackend()
        let model = model(backend)
        model.connect()
        await wait("odmítnutí") { if case .failed(.notEncrypted) = model.phase { true } else { false } }
        #expect(backend.session.withLock { $0 }?.state.isDisconnected == true)
    }

    @Test func aShortcutIsNotMixedWithLatchedModifiers() async {
        let backend = TestBackend()
        let model = await connected(backend)
        model.tapModifier(.option)
        model.send(ShortcutCatalog.shortcut(withID: "windows.close")!)
        #expect(model.latch.isEmpty)
        let w = backend.last?.receivedInput.compactMap { if case .key(let event) = $0, event.key == .w { event } else { nil } }.first
        #expect(w?.modifiers == .leftCommand)
        await model.close()
    }

    @Test func aModifierPressedElsewhereStillCounts() async {
        let backend = TestBackend()
        let model = await connected(backend)
        model.pressMissingModifiers(.command)
        model.keyDown(.c, characters: "c", charactersIgnoringModifiers: "c")
        model.pressMissingModifiers(.command)
        let input = backend.last?.receivedInput ?? []
        let keys: [KeyEvent] = input.compactMap { if case .key(let event) = $0 { event } else { nil } }
        #expect(keys.map(\.key) == [.leftCommand, .c])
        #expect(keys.last?.modifiers.hasCommand == true)
        // Option+Tab na druhé straně drží Command; Option se nesmí stisknout znovu.
        model.releaseInput()
        model.keyDown(.leftOption)
        model.keyDown(.tab)
        let count = backend.last?.receivedInput.count
        model.pressMissingModifiers(.option)
        #expect(backend.last?.receivedInput.count == count)
        await model.close()
    }

    @Test func shiftFromTheBarCapitalisesTheNextLetter() async {
        let backend = TestBackend()
        let model = await connected(backend)
        model.tapModifier(.shift)
        model.insertText("a")
        model.insertText("a")
        #expect(backend.last?.receivedInput.compactMap { if case .text(let text) = $0 { text } else { nil } } == ["A", "a"])
        await model.close()
    }

    @Test func refusesAServerThatCannotProveItself() async {
        let model = model(TestBackend { $0.provesServerIdentity = false })
        model.connect()
        await wait("odmítnutí") { if case .failed = model.phase { true } else { false } }
        #expect(model.pendingPrompt == nil)
    }

    @Test func refusesAnUnencryptedServer() async {
        let model = model(TestBackend { $0.encryptsSession = false })
        model.connect()
        await wait("odmítnutí") { if case .failed(.notEncrypted) = model.phase { true } else { false } }
    }

    @Test func closingWhileAskingEndsCleanly() async {
        let backend = TestBackend()
        let model = model(backend)
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        await model.close()
        #expect(model.phase == .idle)
        #expect(model.pendingPrompt == nil)
        try? await Task.sleep(for: .milliseconds(50))
        #expect(model.phase == .idle)
        #expect(backend.last == nil)
    }

    @Test func reconnectsAfterLosingTheNetwork() async {
        let backend = TestBackend()
        let model = await connected(backend)
        let first = backend.last
        first?.simulateDisconnect(.connectionLost(detail: ""))
        await wait("obnovení") { model.phase == .connected && backend.last !== first }
        #expect(model.pendingPrompt == nil)
        // Nové spojení musí znovu přijímat vstup.
        model.setView(size: ViewSize(width: 1280, height: 800), scale: 1)
        model.movePointer(to: ViewPoint(x: 640, y: 400))
        #expect(backend.last?.receivedInput.contains { if case .pointer = $0 { true } else { false } } == true)
        await model.close()
    }

    @Test func neverRetriesARejectedPassword() async {
        let backend = TestBackend()
        let model = await connected(backend)
        backend.scenario.withLock { $0.account = .init(username: "demo", password: "nové") }
        backend.last?.simulateDisconnect(.connectionLost(detail: ""))
        await wait("konec") { if case .failed(.authenticationFailed) = model.phase { true } else { false } }
        #expect(backend.attemptCount == 2)
        #expect(model.pendingPrompt == nil)
    }

    @Test func doesNotReconnectWhenTheMacEndsTheSession() async {
        let backend = TestBackend()
        let model = await connected(backend)
        backend.last?.simulateDisconnect(.remoteClosed(detail: nil))
        await wait("konec") { model.phase == .ended(.remoteClosed(detail: nil)) }
        #expect(backend.attemptCount == 1)
    }

    @Test func aChangedHostKeyCannotBeAccepted() async {
        let challenge = HostKeyChallenge(host: "mac.local", port: 22, algorithm: "ssh-ed25519", fingerprint: "SHA256:nový", status: .changed(previousFingerprint: "SHA256:starý"))
        let backend = PromptingBackend(prompt: .hostKey(challenge))
        let model = model(backend)
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.trustHostKey(remember: true))
        await wait("odpověď") { backend.response.withLock { $0 } != nil }
        #expect(backend.response.withLock { $0 } == .cancel)
    }

    @Test func losingFocusReleasesHeldKeys() async {
        let backend = TestBackend()
        let model = await connected(backend)
        model.setActive(true)
        model.keyDown(.leftCommand)
        model.keyDown(.c, characters: "c", charactersIgnoringModifiers: "c")
        model.setActive(false)
        let input = backend.last?.receivedInput ?? []
        var down: Set<KeyCode> = []
        for case .key(let event) in input {
            guard let key = event.key else { continue }
            if event.phase == .down { down.insert(key) } else { down.remove(key) }
        }
        #expect(down.isEmpty)
        #expect(input.last == .releaseAll)
        await model.close()
    }

    /// Zamčená aplikace: relace běží dál, ale nedostane klávesy, myš ani schránku a svou sem nedá.
    @Test func aLockedApplicationSendsNothing() async {
        let backend = TestBackend()
        let model = await connected(backend)
        model.setView(size: ViewSize(width: 1280, height: 800), scale: 1)
        model.setActive(true)
        model.keyDown(.leftCommand)
        model.setInputBlocked(true)
        // Stisknutá klávesa se ještě musí uvolnit.
        let sent = backend.last?.receivedInput ?? []
        #expect(sent.last == .releaseAll)

        model.keyUp(.leftCommand)
        model.pressMissingModifiers(.command)
        model.keyDown(.c, characters: "c", charactersIgnoringModifiers: "c")
        model.synchronizeModifiers(.shift, capsLock: true)
        model.insertText("a")
        model.deleteBackward()
        model.tapKey(.escape)
        model.tapModifier(.shift)
        model.movePointer(to: ViewPoint(x: 640, y: 400))
        model.setPointerButtons(.primary, at: ViewPoint(x: 640, y: 400))
        model.scroll(by: ViewVector(dx: 0, dy: 10), at: ViewPoint(x: 640, y: 400), phase: .none, isPrecise: false)
        model.handleTouches([TouchSample(id: 0, phase: .began, location: ViewPoint(x: 640, y: 400), timestamp: 0)])
        // Okno může o fokus přijít a zase ho dostat i pod zámkem.
        model.setActive(false)
        model.setActive(true)
        model.sendClipboard("tajné")
        pasteboard.copy("odsud")
        backend.last?.simulateRemoteCopy("odtamtud")
        try? await Task.sleep(for: .milliseconds(600))
        #expect(backend.last?.receivedInput == sent)
        #expect(backend.last?.remoteClipboard.first?.text == "odtamtud" && pasteboard.text == "odsud")
        #expect(model.phase == .connected && model.latch.isEmpty)

        model.setInputBlocked(false)
        model.insertText("b")
        #expect(backend.last?.receivedInput.last == .text("b"))
        await wait("schránka po odemčení") { backend.last?.remoteClipboard.first?.text == "odsud" }
        await model.close()
    }

    @Test func optionTabBecomesCommandTab() async {
        let backend = TestBackend()
        let model = await connected(backend)
        model.keyDown(.leftOption)
        model.keyDown(.tab)
        let tab = backend.last?.receivedInput.compactMap { if case .key(let event) = $0, event.key == .tab { event } else { nil } }.first
        #expect(tab?.modifiers.hasCommand == true)
        #expect(tab?.modifiers.hasOption == false)
        await model.close()
    }

    @Test func oneShotModifierAppliesToOneKey() async {
        let backend = TestBackend()
        let model = await connected(backend)
        model.tapModifier(.command)
        model.insertText("w")
        model.insertText("w")
        let input = backend.last?.receivedInput ?? []
        #expect(input.contains { if case .key(let event) = $0 { event.key == .w && event.modifiers.hasCommand } else { false } })
        #expect(input.last == .text("w"))
        #expect(model.latch.isEmpty)
        await model.close()
    }

    @Test func fitsA5KDesktopIntoTheWindow() async {
        let backend = TestBackend { $0.displays = [.init(name: "5K", pixelSize: PixelSize(width: 5120, height: 2880))] }
        let model = await connected(backend)
        model.setView(size: ViewSize(width: 1920, height: 1080), scale: 2)
        model.movePointer(to: ViewPoint(x: 1920, y: 1080))
        let last = backend.last?.receivedInput.last
        guard case .pointer(let event) = last else { Issue.record("chybí ukazatel"); return }
        #expect(event.position == PixelPoint(x: 5119, y: 2879))
        #expect(model.zoomMode == .fit)
        await model.close()
    }

    @Test func clipboardGoesBothWaysOnlyWhileFocused() async {
        pasteboard.copy("z doby před připojením")
        let backend = TestBackend()
        let model = await connected(backend)
        model.setActive(true)
        try? await Task.sleep(for: .milliseconds(500))
        #expect(backend.last?.remoteClipboard.first?.text != "z doby před připojením")

        pasteboard.copy("odsud")
        await wait("odeslání") { backend.last?.remoteClipboard.first?.text == "odsud" }
        backend.last?.simulateRemoteCopy("odtamtud")
        await wait("příjem") { pasteboard.text == "odtamtud" }

        model.setActive(false)
        backend.last?.simulateRemoteCopy("bez fokusu")
        try? await Task.sleep(for: .milliseconds(500))
        #expect(pasteboard.text == "odtamtud")
        model.setActive(true)
        await wait("dodatečný příjem") { pasteboard.text == "bez fokusu" }
        await model.close()
    }

    @Test func windowsDesktopFollowsTheWindow() async {
        let backend = TestBackend { $0.account = nil; $0.offeredModes = [.standard, .highPerformance]; $0.maximumVirtualDisplays = 1 }
        let model = model(backend, profile: ConnectionProfile(kind: .windows, host: "pc"))
        model.setView(size: ViewSize(width: 1200, height: 700), scale: 2)
        #expect(model.desiredDisplay == VirtualDisplayRequest(pointSize: PixelSize(width: 1200, height: 700), scale: 1))
        // Klávesnice přes obraz rozlišení nemění.
        model.setView(size: ViewSize(width: 1200, height: 700), scale: 2, obstruction: ViewInsets(bottom: 300))
        #expect(model.desiredDisplay?.pointSize == PixelSize(width: 1200, height: 700))
        // Telefon dostane plochu, na které se dá pracovat.
        model.setView(size: ViewSize(width: 400, height: 800), scale: 3)
        #expect(model.desiredDisplay?.pointSize == PixelSize(width: 800, height: 1600))
        await model.close()
    }

    /// Skutečná knihovna proti podvrženému serveru, který nabízí jen slabé přihlášení (typ 30): i když
    /// uživatel heslo zadá, serveru po výměně verzí nesmí přijít ani bajt.
    @Test func realBackendGivesNothingToAWeakLogin() async throws {
        let server = try await FakeServer.start(securityTypes: [30])
        let model = model(AppleScreenSharingBackend(), profile: ConnectionProfile(host: "127.0.0.1", port: server.port, username: "demo"))
        model.connect()
        await wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "tajné"), remember: true)
        await wait("odmítnutí") { if case .failed(.unsupportedServer) = model.phase { true } else { false } }
        try? await Task.sleep(for: .milliseconds(100))
        #expect(server.received.withLock { $0 } == Data("RFB 003.889\n".utf8))
        #expect(secrets.credentials(for: profile.id, kind: .screenSharing) == nil)
        server.stop()
    }
}

/// Chová se jako knihovna v SSH tunelu: vrátí i nešifrovanou relaci.
final class LenientBackend: RemoteDesktopBackend {
    let session = Mutex<SimulatedSession?>(nil)
    var descriptor: BackendDescriptor { SimulatedBackend().descriptor }
    func connect(_ request: ConnectionRequest) async throws(ConnectionFailure) -> any RemoteSession {
        var scenario = SimulationScenario.standard
        scenario.phaseDelay = .milliseconds(1)
        scenario.account = nil
        scenario.provesServerIdentity = true
        scenario.encryptsSession = false
        var request = request
        request.options.requiresEncryption = false
        let session = try await SimulatedBackend(scenario: scenario).connectSimulated(request)
        self.session.withLock { $0 = session }
        return session
    }
}

final class PromptingBackend: RemoteDesktopBackend {
    let prompt: SessionPrompt
    let response = Mutex<PromptResponse?>(nil)
    init(prompt: SessionPrompt) { self.prompt = prompt }
    var descriptor: BackendDescriptor { SimulatedBackend().descriptor }
    func connect(_ request: ConnectionRequest) async throws(ConnectionFailure) -> any RemoteSession {
        let answer = await request.prompts.resolve(prompt)
        response.withLock { $0 = answer }
        throw .cancelled
    }
}

/// Server, který umí jen začátek RFB.
final class FakeServer: Sendable {
    let listener: NWListener
    let received = Mutex(Data())
    var port: UInt16 { listener.port?.rawValue ?? 0 }

    private init(_ listener: NWListener) { self.listener = listener }

    static func start(securityTypes: [UInt8]) async throws -> FakeServer {
        let parameters = NWParameters.tcp
        parameters.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        let server = FakeServer(try NWListener(using: parameters))
        let queue = DispatchQueue(label: "fake-server")
        server.listener.newConnectionHandler = { connection in
            connection.start(queue: queue)
            connection.send(content: Data("RFB 003.889\n".utf8), completion: .idempotent)
            let offered = Mutex(false)
            @Sendable func receive() {
                connection.receive(minimumIncompleteLength: 1, maximumLength: 4096) { data, _, isComplete, error in
                    if let data { server.received.withLock { $0.append(data) } }
                    let isReady = server.received.withLock { $0.count >= 12 }
                    if isReady, !offered.withLock({ let old = $0; $0 = true; return old }) {
                        connection.send(content: Data([UInt8(securityTypes.count)] + securityTypes), completion: .idempotent)
                    }
                    if !isComplete, error == nil { receive() }
                }
            }
            receive()
        }
        await withCheckedContinuation { continuation in
            let done = Mutex(false)
            server.listener.stateUpdateHandler = { state in
                switch state {
                case .ready, .failed: if !done.withLock({ let old = $0; $0 = true; return old }) { continuation.resume() }
                default: break
                }
            }
            server.listener.start(queue: queue)
        }
        return server
    }

    func stop() { listener.cancel() }
}
