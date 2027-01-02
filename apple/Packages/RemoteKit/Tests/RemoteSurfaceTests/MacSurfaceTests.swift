#if os(macOS)
import AppKit
import Carbon
import RemoteDesktopCore
import RemoteDesktopSimulated
import RemoteDesktopTransport
import RemoteKit
import SwiftUI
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
final class KeyWindow: NSWindow {
    var isInFront = true
    override var isKeyWindow: Bool { isInFront }
}

/// Okno s obsahem ze SwiftUI, jako ho má aplikace.
@MainActor
func hostWindow(_ content: some View, width: CGFloat = 800, height: CGFloat = 480) -> KeyWindow {
    let window = KeyWindow(contentRect: NSRect(x: 0, y: 0, width: width, height: height), styleMask: [.titled], backing: .buffered, defer: false)
    window.isReleasedWhenClosed = false
    window.contentView = NSHostingView(rootView: content)
    window.contentView?.layoutSubtreeIfNeeded()
    return window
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

    /// Kdo píše do vzdáleného Macu, výpadku si hned nevšimne. Klávesy se zahodí, aby Cmd+W nezavřelo relaci, která se obnovuje.
    @Test func keysAreDroppedWhileReconnecting() async throws {
        let (window, view, session, model) = try await surface()
        session.simulateDisconnect(.connectionLost(detail: ""))
        for _ in 0..<400 { if case .reconnecting = model.phase { break }; try await Task.sleep(for: .milliseconds(5)) }
        guard case .reconnecting = model.phase else { Issue.record("relace se neobnovuje"); return }
        view.isLive = false
        let command = NSEvent.ModifierFlags.command.rawValue
        #expect(view.handleKey(try key(.keyDown, 0x0D, "w", command, window)))
        #expect(!session.receivedInput.contains { if case .key = $0 { true } else { false } })
        window.makeFirstResponder(nil)
        #expect(!view.handleKey(try key(.keyDown, 0x0D, "w", command, window)), "klávesy pro zbytek okna")
        window.makeFirstResponder(view)
        await model.close()
        #expect(!view.handleKey(try key(.keyDown, 0x0D, "w", command, window)), "po konci relace zase patří aplikaci")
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

    /// Přesun ze záložky do okna a zpátky: pořád stejná plocha i spojení a na druhé straně nezůstane nic stisknuté.
    @Test func movingBetweenWindowsKeepsTheSession() async throws {
        let (first, view, session, model) = try await surface()
        model.surface = view
        first.contentView = NSView()
        #expect(!model.isShown && model.renderer.isDrawingSuspended)

        let second = hostWindow(MacSurface(session: model), width: 1000, height: 600)
        #expect(view.window === second && view.bounds.size == CGSize(width: 1000, height: 600))
        #expect(model.isShown && !model.renderer.isDrawingSuspended)
        try await Task.sleep(for: .milliseconds(50))
        #expect(second.firstResponder === view)
        #expect(view.handleKey(try key(.keyDown, 0x00, "a", 0, second)))
        view.mouseDown(with: try mouse(.leftMouseDown, 320, 300, second))

        // Nové místo si plochu vezme dřív, než staré zmizí.
        let third = hostWindow(MacSurface(session: model), width: 900, height: 500)
        #expect(view.window === third && model.isShown && !model.renderer.isDrawingSuspended)
        let keys = session.receivedInput.compactMap { if case .key(let event) = $0 { event } else { nil } }
        #expect(keys.map(\.key) == [.a, .a] && keys.map(\.phase) == [.down, .up])
        let pointer = session.receivedInput.compactMap { if case .pointer(let event) = $0 { event } else { nil } }
        #expect(pointer.contains { $0.buttons == .primary } && pointer.last?.buttons == [])
        second.contentView = NSView()
        try await Task.sleep(for: .milliseconds(50))
        #expect(view.window === third && view.bounds.size == CGSize(width: 900, height: 500) && model.isShown)
        #expect(model.phase == .connected && session.state == .connected)
        await model.close()
    }

    /// Relace, která se připojila později, nesmí sebrat klávesy hledání ve stejném okně.
    @Test func connectingDoesNotStealTyping() async throws {
        let (window, view, _, model) = try await surface()
        let content = NSView(), field = NSTextField(frame: NSRect(x: 0, y: 0, width: 100, height: 22))
        window.contentView = content
        content.addSubview(view)
        content.addSubview(field)
        view.isLive = false
        window.makeFirstResponder(field)
        view.isLive = true
        #expect(window.firstResponder !== view)
        window.makeFirstResponder(nil)
        view.isLive = false
        view.isLive = true
        #expect(window.firstResponder === view)
        await model.close()
    }

    private func keys(_ session: SimulatedSession) -> [KeyEvent] { session.receivedInput.compactMap { if case .key(let event) = $0 { event } else { nil } } }

    /// Klik do hledání ve stejném okně: okno zůstane v popředí, ale uvolnění držených kláves už plocha nedostane.
    @Test func typingElsewhereInTheWindowReleasesEverything() async throws {
        let (window, view, session, model) = try await surface()
        let content = NSView(), field = NSTextField(frame: NSRect(x: 0, y: 0, width: 100, height: 22))
        window.contentView = content
        content.addSubview(view)
        content.addSubview(field)
        window.makeFirstResponder(view)
        let shift = NSEvent.ModifierFlags.shift.rawValue | 0x2
        #expect(view.handleKey(try key(.flagsChanged, 0x38, "", shift, window)))
        #expect(view.handleKey(try key(.keyDown, 0x00, "A", shift, window)))
        view.mouseDown(with: try mouse(.leftMouseDown, 320, 300, window))
        window.makeFirstResponder(field)
        #expect(!view.handleKey(try key(.keyUp, 0x00, "A", shift, window)))
        let sent = keys(session)
        for held in [KeyCode.leftShift, .a] { #expect(sent.last { $0.key == held }?.phase == .up, "\(held)") }
        let pointer = session.receivedInput.compactMap { if case .pointer(let event) = $0 { event } else { nil } }
        #expect(pointer.contains { $0.buttons == .primary } && pointer.last?.buttons == [])
        await model.close()
    }

    /// Uvolnění modifikátoru, které se sem nedostalo, srovná hned první klik.
    @Test func aClickReleasesStaleModifiers() async throws {
        let (window, view, session, model) = try await surface()
        #expect(view.handleKey(try key(.flagsChanged, 0x38, "", NSEvent.ModifierFlags.shift.rawValue | 0x2, window)))
        view.mouseDown(with: try mouse(.leftMouseDown, 320, 600, window))
        let order = session.receivedInput.compactMap { event -> String? in
            switch event {
            case .key(let key) where key.key == .leftShift && key.phase == .up: "shift"
            case .pointer(let pointer) where pointer.buttons == .primary: "klik"
            default: nil
            }
        }
        #expect(order.first == "shift" && order.contains("klik"))
        await model.close()
    }

    /// Relaci vyměnila synchronizace, uživatel o ni nežádal. Kdo mezitím píše jinde, píše dál.
    @Test func aQuietSurfaceLeavesTheKeysAlone() async throws {
        let (_, _, _, model) = try await surface()
        for (isQuiet, isTyping) in [(true, true), (true, false), (false, true)] {
            let window = hostWindow(EmptyView()), content = NSView(), field = NSTextField(frame: NSRect(x: 0, y: 0, width: 100, height: 22))
            window.contentView = content
            content.addSubview(field)
            if isTyping { window.makeFirstResponder(field) } else { window.makeFirstResponder(nil) }
            let container = SurfaceContainer(MacSurfaceView(session: model), isQuiet: isQuiet)
            container.frame = content.bounds
            content.addSubview(container)
            try await Task.sleep(for: .milliseconds(50))
            #expect((window.firstResponder === container.surface) == (!isQuiet || !isTyping), "\(isQuiet) \(isTyping)")
        }
        await model.close()
    }

    @Test func theSurfaceEndsWithItsSession() async throws {
        weak var model: SessionModel?
        weak var view: MacSurfaceView?
        do {
            let (window, _, _, session) = try await surface()
            model = session
            view = MacSurface.view(of: session)
            #expect(MacSurface.view(of: session) === view)
            await session.close()
            window.contentView = nil
        }
        for _ in 0..<200 where model != nil || view != nil { try await Task.sleep(for: .milliseconds(10)) }
        #expect(model == nil && view == nil)
    }
}
#endif
