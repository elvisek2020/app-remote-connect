import CryptoKit
import Foundation
import RemoteDesktopCore
import RemoteRDP
import Synchronization

/// Jak skončil pokus o relaci, než ukázala první obraz.
enum RdpStart: Sendable {
    case ready
    case ended(reason: Int32, detail: String)
    case cancelled
}

/// Certifikát, kterému se smí věřit, a ten, který server opravdu předložil.
final class CertificateCheck: Sendable {
    private let state: Mutex<(expected: Data?, presented: Data?)>

    init(expected: Data?) { state = Mutex((expected, nil)) }

    var presented: Data? { state.withLock { $0.presented } }

    func accepts(_ digest: Data) -> Bool {
        state.withLock { state in
            state.presented = digest
            return state.expected == digest
        }
    }
}

/// Relace v knihovně. Volání knihovny jen vloží příkaz do fronty, proto jde použít odkudkoli; aby se
/// nepoužila po uvolnění, sahá se na ni jen pod zámkem.
struct RdpHandle: @unchecked Sendable {
    let pointer: OpaquePointer
}

/// Stav relace sdílený s vláknem knihovny.
final class RdpCore: Sendable {
    struct Shared {
        var state = SessionState.connected
        var layout = DesktopLayout.empty
        var capabilities = SessionCapabilities()
        var handle: RdpHandle?
        var translator: InputTranslator
        var scale: Double
        var cursor = CursorState()
        var clipboardChanges: UInt64 = 0
        var clipboardWaiters: [UInt64: CheckedContinuation<String?, Never>] = [:]
        var clipboardTicket: UInt64 = 0
        /// Žádosti v pořadí odeslání. I po vypršení zůstávají, aby opozdilou odpověď nedostala další.
        var clipboardRequests: [UInt64] = []
        var suspendedAt: ContinuousClock.Instant?
        var isKerberos = false
        var start: RdpStart?
        var startWaiter: CheckedContinuation<RdpStart, Never>?
        var measurement = RdpMeasurement()
        /// Přístup ke sdílené složce. Patří vláknu knihovny, takže končí až s ním, ne s odpojením.
        var folder: RdpSharedFolder?
    }

    static let display = DisplayID(1)
    /// Tvary kurzoru číslujeme napříč relacemi: obrazovka si je pamatuje podle čísla i po obnovení spojení.
    private static let cursorIDs = Atomic<UInt64>(0)

    let shared: Mutex<Shared>
    let name: String
    let events = Broadcaster<SessionEvent>()
    let cursors = Broadcaster<CursorState>(replaysLatest: true, bufferingPolicy: .bufferingNewest(1))
    let offers = Broadcaster<RemoteClipboardOffer>(replaysLatest: true, bufferingPolicy: .bufferingNewest(1))
    let frames = FrameHub()
    let certificate: CertificateCheck
    /// Jen pro vlákno knihovny; volání z něj nikdy nepřijdou dvě najednou.
    private nonisolated(unsafe) let canvas = Canvas()

    init(name: String, layout: WindowsKeyboardLayout, scale: Double, certificate: CertificateCheck, folder: RdpSharedFolder?) {
        self.name = name
        self.certificate = certificate
        var translator = InputTranslator(layout: layout)
        translator.scale = scale
        shared = Mutex(Shared(translator: translator, scale: scale, folder: folder))
        cursors.send(CursorState())
    }

    // MARK: Začátek a konec

    /// Spustí vlákno knihovny. To drží `self`, dokud neoznámí konec.
    func start(_ options: RdpOptions) -> Bool {
        var options = options
        let context = Unmanaged.passRetained(self)
        // Zámek drží i vlákno, které by jinak mohlo skončit dřív, než se ukazatel uloží.
        return shared.withLock { shared in
            guard let handle = rdp_start(&options, Self.callbacks(context.toOpaque())) else {
                context.release()
                return false
            }
            shared.handle = RdpHandle(pointer: handle)
            return true
        }
    }

    func started() async -> RdpStart {
        await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                let result: RdpStart? = shared.withLock { shared in
                    if shared.start == nil { shared.startWaiter = continuation }
                    return shared.start
                }
                if let result { continuation.resume(returning: result) }
            }
        } onCancel: {
            resolveStart(.cancelled)
        }
    }

    func resolveStart(_ result: RdpStart) {
        let waiter = shared.withLock { shared -> CheckedContinuation<RdpStart, Never>? in
            guard shared.start == nil else { return nil }
            shared.start = result
            defer { shared.startWaiter = nil }
            return shared.startWaiter
        }
        waiter?.resume(returning: result)
    }

    func finish(_ reason: DisconnectReason) {
        let ended = shared.withLock { shared -> (handle: RdpHandle?, waiters: [CheckedContinuation<String?, Never>])? in
            guard !shared.state.isDisconnected else { return nil }
            shared.state = .disconnected(reason)
            if let handle = shared.handle { shared.measurement = Self.measurement(of: handle) }
            defer {
                shared.handle = nil
                shared.clipboardWaiters = [:]
                shared.clipboardRequests = []
                // Schopnosti drží odkaz na jádro; bez nich se může uvolnit.
                shared.capabilities = SessionCapabilities()
            }
            return (shared.handle, Array(shared.clipboardWaiters.values))
        }
        guard let ended else { return }
        rdp_close(ended.handle?.pointer)
        for waiter in ended.waiters { waiter.resume(returning: nil) }
        events.send(.stateChanged(.disconnected(reason)))
        events.finish()
        cursors.finish()
        offers.finish()
        frames.finish()
    }

    var measurement: RdpMeasurement { shared.withLock { shared in shared.handle.map(Self.measurement) ?? shared.measurement } }

    private static func measurement(of handle: RdpHandle) -> RdpMeasurement {
        var statistics = RdpStatistics()
        rdp_statistics(handle.pointer, &statistics)
        return RdpMeasurement(statistics)
    }

    // MARK: Vstup

    func send(_ event: InputEvent) {
        shared.withLock { shared in
            guard shared.state == .connected, let handle = shared.handle?.pointer else { return }
            for step in shared.translator.translate(event) {
                switch step {
                case .key(let code, let isDown): rdp_key(handle, code.code, code.isExtended, isDown)
                case .unicode(let unit, let isDown): rdp_unicode(handle, unit, isDown)
                case .mouse(let flags, let wheel, let x, let y): rdp_mouse(handle, flags, wheel, x, y)
                case .extraButton(let flags, let x, let y): rdp_mouse_extra(handle, flags, x, y)
                }
            }
        }
    }

    func resize(to size: PixelSize, scale: Int) {
        shared.withLock { shared in
            guard let handle = shared.handle?.pointer else { return }
            shared.scale = Double(scale)
            shared.translator.scale = Double(scale)
            rdp_resize(handle, UInt16(size.width), UInt16(size.height), UInt32(scale * 100))
        }
    }

    // MARK: Schránka

    func offerClipboard(_ text: String) {
        let bytes = Array(text.utf8)
        shared.withLock { shared in
            guard let handle = shared.handle?.pointer else { return }
            bytes.withUnsafeBufferPointer { rdp_offer_clipboard(handle, $0.baseAddress, $0.count) }
        }
    }

    /// Text z nabídky číslo `change`. Mezitím se ve Windows mohlo zkopírovat něco jiného, třeba heslo.
    func fetchClipboard(offeredAt change: UInt64) async -> String? {
        guard shared.withLock({ $0.clipboardChanges == change }) else { return nil }
        let text = await fetchClipboard()
        return shared.withLock { $0.clipboardChanges == change } ? text : nil
    }

    private func fetchClipboard() async -> String? {
        let ticket = shared.withLock { shared in
            shared.clipboardTicket += 1
            return shared.clipboardTicket
        }
        let timer = Task {
            try? await Task.sleep(for: .seconds(5))
            answerClipboard(ticket, nil)
        }
        defer { timer.cancel() }
        return await withCheckedContinuation { continuation in
            let isWaiting = shared.withLock { shared in
                guard let handle = shared.handle?.pointer else { return false }
                shared.clipboardWaiters[ticket] = continuation
                shared.clipboardRequests.append(ticket)
                rdp_request_clipboard(handle)
                return true
            }
            if !isWaiting { continuation.resume(returning: nil) }
        }
    }

    private func answerClipboard(_ ticket: UInt64, _ text: String?) {
        shared.withLock { $0.clipboardWaiters.removeValue(forKey: ticket) }?.resume(returning: text)
    }

    /// Odpověď Windows patří nejstarší žádosti.
    private func receiveClipboard(_ text: String?) {
        let ticket = shared.withLock { $0.clipboardRequests.isEmpty ? nil : $0.clipboardRequests.removeFirst() }
        if let ticket { answerClipboard(ticket, text) }
    }

    // MARK: Volání z vlákna knihovny

    private func setSize(_ size: PixelSize) {
        let layout = shared.withLock { shared -> DesktopLayout? in
            guard !size.isEmpty, shared.layout.displays.first?.pixelSize != size || shared.layout.displays.first?.scale != shared.scale else { return nil }
            shared.layout = DesktopLayout(generation: shared.layout.generation + 1, displays: [
                RemoteDisplay(id: Self.display, name: name, kind: .virtual, frameInDesktop: PixelRect(size: size), scale: shared.scale),
            ])
            return shared.layout
        }
        if let layout { events.send(.layoutChanged(layout)) }
    }

    private func present() -> Bool {
        guard !canvas.size.isEmpty else { return true }
        // Vzhled plochy a snímek musí mít tutéž velikost, i když přijdou v jiném pořadí.
        setSize(canvas.size)
        guard let (surface, damage) = canvas.snapshot() else { return false }
        frames.publish(DisplayFrame(
            display: Self.display, surface: surface, pixelSize: canvas.size, damage: damage,
            layoutGeneration: shared.withLock { $0.layout.generation }
        ))
        resolveStart(.ready)
        return true
    }

    private func updateCursor(_ change: (inout CursorState, Double) -> Void) {
        let cursor = shared.withLock { shared in
            change(&shared.cursor, shared.scale)
            return shared.cursor
        }
        cursors.send(cursor)
    }

    private func setCursor(rgba: UnsafeBufferPointer<UInt8>, width: Int, height: Int, hotspot: PixelPoint) {
        guard width > 0, height > 0, rgba.count >= width * height * 4 else {
            updateCursor { cursor, _ in cursor.image = nil }
            return
        }
        var bgra = Data(count: width * height * 4)
        for index in stride(from: 0, to: bgra.count, by: 4) {
            let alpha = UInt16(rgba[index + 3])
            for (to, from) in [(0, 2), (1, 1), (2, 0)] { bgra[index + to] = UInt8(UInt16(rgba[index + from]) * alpha / 255) }
            bgra[index + 3] = UInt8(alpha)
        }
        let id = Self.cursorIDs.add(1, ordering: .relaxed).newValue
        updateCursor { cursor, scale in
            cursor.image = CursorImage(id: id, pixelSize: PixelSize(width: width, height: height), bgraPixels: bgra, hotspot: hotspot, scale: scale)
        }
    }

    private func closed(_ reason: Int32, _ detail: String) {
        resolveStart(.ended(reason: reason, detail: detail))
        finish(Self.disconnectReason(reason, detail))
        // Uvolní se až za zámkem.
        _ = shared.withLock { shared in
            defer { shared.folder = nil }
            return shared.folder
        }
    }

    static func disconnectReason(_ reason: Int32, _ detail: String) -> DisconnectReason {
        switch reason {
        case Int32(RDP_CLOSED_LOCALLY): .userInitiated
        case Int32(RDP_CLOSED_BY_SERVER): .remoteClosed(detail: detail.isEmpty ? nil : detail)
        case Int32(RDP_CONNECTION_LOST), Int32(RDP_UNREACHABLE), Int32(RDP_TIMED_OUT): .connectionLost(detail: detail)
        default: .protocolViolation(detail: detail)
        }
    }

    private static func text(_ bytes: UnsafePointer<UInt8>?, _ length: Int) -> String {
        bytes.map { String(decoding: UnsafeBufferPointer(start: $0, count: length), as: UTF8.self) } ?? ""
    }

    private static func core(_ context: UnsafeMutableRawPointer?) -> RdpCore {
        Unmanaged<RdpCore>.fromOpaque(context!).takeUnretainedValue()
    }

    private static func callbacks(_ context: UnsafeMutableRawPointer) -> RdpCallbacks {
        RdpCallbacks(
            context: context,
            certificate: { context, der, length in
                guard let der else { return false }
                return RdpCore.core(context).certificate.accepts(Data(SHA256.hash(data: UnsafeBufferPointer(start: der, count: length))))
            },
            connected: { context, isKerberos in
                RdpCore.core(context).shared.withLock { $0.isKerberos = isKerberos }
            },
            desktop_size: { context, width, height in
                RdpCore.core(context).setSize(PixelSize(width: Int(width), height: Int(height)))
            },
            update: { context, pixels, width, height, left, top, columns, rows in
                guard let pixels else { return }
                RdpCore.core(context).canvas.update(
                    pixels, size: PixelSize(width: Int(width), height: Int(height)),
                    region: PixelRect(x: Int(left), y: Int(top), width: Int(columns), height: Int(rows))
                )
            },
            present: { RdpCore.core($0).present() },
            pointer_image: { context, rgba, length, width, height, x, y in
                RdpCore.core(context).setCursor(
                    rgba: UnsafeBufferPointer(start: rgba, count: rgba == nil ? 0 : length), width: Int(width), height: Int(height),
                    hotspot: PixelPoint(x: Double(x), y: Double(y))
                )
            },
            pointer_visible: { context, isVisible in
                RdpCore.core(context).updateCursor { cursor, _ in cursor.isVisible = isVisible }
            },
            pointer_position: { context, x, y in
                RdpCore.core(context).updateCursor { cursor, _ in
                    cursor.position = PixelPoint(x: Double(x), y: Double(y))
                    cursor.remoteMoves += 1
                }
            },
            clipboard_offer: { context, hasText in
                let core = RdpCore.core(context)
                let change = core.shared.withLock { shared in
                    shared.clipboardChanges += 1
                    return shared.clipboardChanges
                }
                guard hasText else { return }
                core.offers.send(RemoteClipboardOffer(changeCount: change, typeIdentifiers: ["public.utf8-plain-text"]) { [weak core] in
                    await core?.fetchClipboard(offeredAt: change).map { [ClipboardItem(text: $0)] } ?? []
                })
            },
            clipboard_text: { context, bytes, length in
                RdpCore.core(context).receiveClipboard(bytes == nil ? nil : RdpCore.text(bytes, length))
            },
            closed: { context, reason, detail, length in
                // Poslední volání: vrací odkaz, který si vlákno drželo.
                let core = Unmanaged<RdpCore>.fromOpaque(context!).takeRetainedValue()
                core.closed(reason, RdpCore.text(detail, length))
            }
        )
    }
}

/// Relace s Windows za společným rozhraním aplikace.
final class RdpSession: RdpMeasuring {
    /// Po delší době na pozadí spojení nežije, jen o tom ještě neví. Obnovit ho je jistější než čekat.
    static let longestPause: Duration = .seconds(10)

    let core: RdpCore
    let info: SessionInfo

    init(core: RdpCore, host: String) {
        self.core = core
        info = SessionInfo(
            backendID: RdpBackend.backendID, mode: .standard, remoteName: host,
            securityDescription: core.shared.withLock { $0.isKerberos } ? "TLS, Kerberos" : "TLS, NTLM",
            isTunnelled: false, isEncrypted: true,
            // Certifikát ověřil systém, nebo uživatel, a NLA je na něj navázané.
            isServerAuthenticated: true, isMac: false
        )
    }

    deinit { core.finish(.userInitiated) }

    var state: SessionState { core.shared.withLock { $0.state } }
    var layout: DesktopLayout { core.shared.withLock { $0.layout } }
    var capabilities: SessionCapabilities { core.shared.withLock { $0.capabilities } }
    var input: any InputSink { RdpInputSink(core: core) }
    var measurement: RdpMeasurement { core.measurement }

    func events() -> AsyncStream<SessionEvent> { core.events.subscribe() }
    func cursor() -> AsyncStream<CursorState> { core.cursors.subscribe() }

    func frames(for display: DisplayID) -> FrameMailbox {
        guard display == RdpCore.display else {
            let empty = FrameMailbox()
            empty.finish()
            return empty
        }
        return core.frames.subscribe()
    }

    func suspend() async {
        core.send(.releaseAll)
        let changed = core.shared.withLock { shared in
            guard shared.state == .connected else { return false }
            shared.state = .suspended
            shared.suspendedAt = .now
            return true
        }
        if changed { core.events.send(.stateChanged(.suspended)) }
    }

    func resume() async {
        let pause = core.shared.withLock { shared -> Duration? in
            guard shared.state == .suspended, let since = shared.suspendedAt else { return nil }
            let pause = ContinuousClock.now - since
            if pause < Self.longestPause { shared.state = .connected }
            return pause
        }
        guard let pause else { return }
        if pause < Self.longestPause {
            core.events.send(.stateChanged(.connected))
        } else {
            core.finish(.connectionLost(detail: ""))
        }
    }

    func disconnect() async { core.finish(.userInitiated) }
}

private struct RdpInputSink: InputSink {
    let core: RdpCore
    func send(_ event: InputEvent) { core.send(event) }
}

struct RdpClipboard: ClipboardSync {
    let core: RdpCore

    func remoteOffers() -> AsyncStream<RemoteClipboardOffer> { core.offers.subscribe() }

    func sendToRemote(_ items: [ClipboardItem]) async throws {
        core.offerClipboard(items.compactMap(\.text).first ?? "")
    }
}

/// Plocha Windows se přizpůsobuje oknu.
struct RdpDisplayConfiguration: DisplayConfiguration {
    let core: RdpCore

    static let smallest = PixelSize(width: 640, height: 480)
    static let largest = PixelSize(width: 8192, height: 8192)

    var limits: DisplayConfigurationLimits {
        DisplayConfigurationLimits(
            maximumVirtualDisplays: 1, minimumPointSize: Self.smallest, maximumPixelSize: Self.largest, canSelectPhysicalDisplays: false
        )
    }

    /// Rozměr v pixelech, jaký Windows přijmou: v mezích a se sudou šířkou.
    static func pixelSize(for request: VirtualDisplayRequest) -> PixelSize {
        func clamp(_ points: Int, _ smallest: Int, _ largest: Int) -> Int { min(max(points, smallest) * request.scale, largest) }
        return PixelSize(
            width: clamp(request.pointSize.width, smallest.width, largest.width) & ~1,
            height: clamp(request.pointSize.height, smallest.height, largest.height)
        )
    }

    func setVirtualDisplays(_ requests: [VirtualDisplayRequest]) async throws {
        guard let request = requests.first else { return }
        core.resize(to: Self.pixelSize(for: request), scale: request.scale)
    }

    func selectPhysicalDisplays(_ selection: PhysicalDisplaySelection) async throws {}
}
