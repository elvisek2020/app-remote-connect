#if os(macOS)
import AppKit
import Carbon
import RemoteDesktopCore
import RemoteDesktopSimulated
import RemoteDesktopTransport
import RemoteKit
import Synchronization
import Testing
@testable import RemoteSurface

private final class CapturingBackend: RemoteDesktopBackend {
    let session = Mutex<SimulatedSession?>(nil)
    var descriptor: BackendDescriptor { SimulatedBackend().descriptor }

    func connect(_ request: ConnectionRequest) async throws(ConnectionFailure) -> any RemoteSession {
        var scenario = SimulationScenario.standard
        scenario.account = nil
        scenario.phaseDelay = .milliseconds(1)
        scenario.provesServerIdentity = true
        let session = try await SimulatedBackend(scenario: scenario).connectSimulated(request)
        self.session.withLock { $0 = session }
        return session
    }
}

/// Test neaktivuje aplikaci, aby nebral fokus uživateli; okno se za klíčové jen vydává.
private final class KeyWindow: NSWindow {
    override var isKeyWindow: Bool { true }
}

/// Události AppKit od okna až po to, co dostane vzdálený Mac.
@MainActor
struct MacSurfaceTests {
    private func surface() async throws -> (KeyWindow, MacSurfaceView, SimulatedSession, SessionModel) {
        let backend = CapturingBackend()
        let model = SessionModel(
            profile: ConnectionProfile(host: "mac"),
            services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore(), makeBackend: { _ in backend })
        )
        let window = KeyWindow(contentRect: NSRect(x: 0, y: 0, width: 1280, height: 800), styleMask: [.titled], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        let view = MacSurfaceView(session: model)
        window.contentView = view
        view.layoutSubtreeIfNeeded()
        model.connect()
        for _ in 0..<400 where model.phase != .connected { try await Task.sleep(for: .milliseconds(5)) }
        view.isLive = true
        return (window, view, try #require(backend.session.withLock { $0 }), model)
    }

    private func mouse(_ type: NSEvent.EventType, _ x: Double, _ y: Double, _ window: NSWindow) throws -> NSEvent {
        try #require(NSEvent.mouseEvent(
            with: type, location: NSPoint(x: x, y: y), modifierFlags: [], timestamp: 0, windowNumber: window.windowNumber,
            context: nil, eventNumber: 0, clickCount: 1, pressure: 1
        ))
    }

    private func key(_ type: NSEvent.EventType, _ code: UInt16, _ text: String, _ flags: UInt, _ window: NSWindow) throws -> NSEvent {
        try #require(NSEvent.keyEvent(
            with: type, location: .zero, modifierFlags: NSEvent.ModifierFlags(rawValue: flags), timestamp: 0, windowNumber: window.windowNumber,
            context: nil, characters: text, charactersIgnoringModifiers: text, isARepeat: false, keyCode: code
        ))
    }

    @Test func clickLandsOnTheRightPixel() async throws {
        let (window, view, session, model) = try await surface()
        // Okno 1280 × 800 ukazuje plochu 2560 × 1600; AppKit počítá y odspodu.
        view.mouseDown(with: try mouse(.leftMouseDown, 320, 600, window))
        view.mouseUp(with: try mouse(.leftMouseUp, 320, 600, window))
        let events = session.receivedInput.compactMap { if case .pointer(let event) = $0 { event } else { nil } }
        #expect(events.contains { $0.buttons == .primary && $0.position == PixelPoint(x: 640, y: 400) })
        #expect(events.last?.buttons == [])
        await model.close()
    }

    @Test func commandWGoesToTheRemoteMacAndIsReleased() async throws {
        let (window, view, session, model) = try await surface()
        #expect(window.firstResponder === view)
        let command = NSEvent.ModifierFlags.command.rawValue | 0x8
        #expect(view.handleKey(try key(.flagsChanged, 0x37, "", command, window)))
        #expect(view.handleKey(try key(.keyDown, 0x0D, "w", command, window)))
        #expect(view.handleKey(try key(.keyUp, 0x0D, "w", command, window)))
        #expect(view.handleKey(try key(.flagsChanged, 0x37, "", 0, window)))
        let keys = session.receivedInput.compactMap { if case .key(let event) = $0 { event } else { nil } }
        #expect(keys.map(\.key) == [.leftCommand, .w, .w, .leftCommand])
        #expect(keys.map(\.phase) == [.down, .down, .up, .up])
        #expect(keys[1].modifiers.hasCommand)
        await model.close()
    }

    @Test func czechLettersKeepTheirCharacter() async throws {
        let (window, view, session, model) = try await surface()
        #expect(view.handleKey(try key(.keyDown, 0x17, "ř", 0, window)))
        let first = session.receivedInput.compactMap { if case .key(let event) = $0 { event } else { nil } }.first
        #expect(first?.characters == "ř")
        await model.close()
    }

    /// Skutečná česká klávesnice macOS: klávesa vpravo od ')' je mrtvá čárka, s Shiftem háček.
    @Test func deadKeysOfTheCzechLayout() throws {
        let filter = [kTISPropertyInputSourceID as String: "com.apple.keylayout.Czech"] as CFDictionary
        let sources = TISCreateInputSourceList(filter, true)?.takeRetainedValue() as? [TISInputSource]
        let czech = try #require(sources?.first)
        #expect(DeadKey.accent(keyCode: 0x18, shift: false, option: false, layout: czech) == "´")
        #expect(DeadKey.accent(keyCode: 0x18, shift: true, option: false, layout: czech) == "ˇ")
        #expect(DeadKey.accent(keyCode: 0x02, shift: false, option: false, layout: czech) == nil)
    }

    /// Dokud je relace odpojená, patří klávesy téhle aplikaci (Cmd+W zavře okno).
    @Test func keysStayLocalWhenNotConnected() async throws {
        let (window, view, session, model) = try await surface()
        view.isLive = false
        #expect(!view.handleKey(try key(.keyDown, 0x0D, "w", NSEvent.ModifierFlags.command.rawValue, window)))
        #expect(!session.receivedInput.contains { if case .key = $0 { true } else { false } })
        await model.close()
    }
}
#endif
