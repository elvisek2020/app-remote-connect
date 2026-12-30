import Foundation
import Observation
import RemoteDesktopCore
import RemoteDesktopInteraction
import RemoteDesktopRender
import RemoteDesktopSimulated
import RemoteDesktopTransport

/// Jedno připojení od otázky na heslo po odpojení: stav pro obrazovku, vstup a obnovování spojení.
@MainActor
@Observable
public final class SessionModel: Identifiable {
    public enum Phase: Equatable, Sendable {
        case idle
        case connecting(ConnectionPhase?)
        case connected
        case reconnecting(attempt: Int)
        case failed(ConnectionFailure)
        case ended(DisconnectReason)
    }

    public enum TouchMode: String, Sendable, CaseIterable {
        /// Prst posouvá kurzor jako na trackpadu.
        case trackpad
        /// Prst je kurzor.
        case direct
    }

    public struct PendingPrompt: Identifiable, Sendable {
        public let id: Int
        public let prompt: SessionPrompt
    }

    public nonisolated let id: UUID
    public let profile: ConnectionProfile

    public private(set) var phase: Phase = .idle
    public private(set) var info: SessionInfo?
    public private(set) var layout: DesktopLayout = .empty
    public private(set) var selectedDisplay: DisplayID?
    public private(set) var pendingPrompt: PendingPrompt?
    public private(set) var zoomMode: ViewportModel.ZoomMode = .fit
    public private(set) var latch = ModifierLatch()
    public private(set) var isRemoteScreenLocked = false
    /// Sdělení, které spojení nepřerušuje.
    public var notice: String?
    public var touchMode: TouchMode = .trackpad {
        didSet { if touchMode != oldValue { cancelTouches() } }
    }

    @ObservationIgnored public let renderer = DisplayRenderer()
    @ObservationIgnored public var onFeedback: ((InteractionEffect.Feedback) -> Void)?
    /// Jádro samo opakuje podrženou klávesu. macOS posílá opakování sám, iOS ne.
    @ObservationIgnored public var repeatsHeldKeys = true

    /// Systém sám dojíždí posouvání po zvednutí prstů (macOS), takže ho jádro nesmí přidávat podruhé.
    @ObservationIgnored public var systemProvidesMomentum = false {
        didSet { pointer.configuration.momentum = !systemProvidesMomentum }
    }

    @ObservationIgnored private let services: SessionServices
    @ObservationIgnored private weak var pasteboard: (any LocalPasteboard)?

    @ObservationIgnored private var session: (any RemoteSession)?
    @ObservationIgnored private var ssh: SSHConnection?
    @ObservationIgnored private var attempt: Task<Void, Never>?
    @ObservationIgnored private var sessionTasks: [Task<Void, Never>] = []
    @ObservationIgnored private var lifecycle: Task<Void, Never>?
    @ObservationIgnored private var clipboard: ClipboardBridge?
    /// Každé připojení i zavření ho zvýší; výsledky starších pokusů se zahodí.
    @ObservationIgnored private var generation = 0

    @ObservationIgnored private var promptCounter = 0
    @ObservationIgnored private var promptContinuation: CheckedContinuation<PromptResponse, Never>?
    /// Přihlášení, které uživatel zadal v tomto pokusu a zatím neví, jestli platí.
    @ObservationIgnored private var entered: [SecretKind: (credentials: Credentials, remember: Bool)] = [:]
    /// Přihlášení, které už jednou prošlo; jen v paměti, pro obnovení spojení.
    @ObservationIgnored private var verified: [SecretKind: Credentials] = [:]
    @ObservationIgnored private var automaticFailure: ConnectionFailure?

    @ObservationIgnored private var context = InteractionContext()
    @ObservationIgnored private var keyboard = KeyboardState()
    @ObservationIgnored private var pointer = PointerInterpreter()
    @ObservationIgnored private var trackpad = TrackpadInterpreter()
    @ObservationIgnored private var touch = TouchInterpreter()
    @ObservationIgnored private var keyRepeat: (key: KeyCode, task: Task<Void, Never>)?
    @ObservationIgnored private var autoPan: Task<Void, Never>?
    @ObservationIgnored private var hoverLocation: ViewPoint?
    @ObservationIgnored private var sentButtons: PointerButtons = []
    /// Plocha, o kterou jsme Windows naposledy požádali.
    @ObservationIgnored private var requestedDisplay: VirtualDisplayRequest?
    @ObservationIgnored private var resizing: Task<Void, Never>?
    @ObservationIgnored private var isActive = false
    @ObservationIgnored private var isInBackground = false

    public init(profile: ConnectionProfile, services: SessionServices, pasteboard: (any LocalPasteboard)? = nil) {
        id = profile.id
        self.profile = profile
        self.services = services
        self.pasteboard = pasteboard
        // Windows přepínají aplikace přímo přes Alt+Tab.
        keyboard.optionTabIsCommandTab = profile.kind != .windows
    }

    public var isBusy: Bool {
        switch phase {
        case .connecting, .connected, .reconnecting: true
        case .idle, .failed, .ended: false
        }
    }

    public var selectedDisplayInfo: RemoteDisplay? { selectedDisplay.flatMap { layout[$0] } }

    // MARK: - Připojení

    public func connect() {
        guard !isBusy else { return }
        generation += 1
        let generation = generation
        entered = [:]
        notice = nil
        phase = .connecting(nil)
        attempt = Task { [weak self] in
            guard let self else { return }
            do throws(ConnectionFailure) {
                let opened = try await self.open(automatic: false, generation: generation)
                self.adopt(opened)
            } catch {
                guard self.generation == generation else { return }
                self.entered = [:]
                self.phase = error == .cancelled ? .idle : .failed(error)
            }
        }
    }

    /// Ukončí relaci i rozdělané připojování. Bezpečné volat kdykoli.
    public func close() async {
        generation += 1
        attempt?.cancel()
        attempt = nil
        answerPrompt(.cancel)
        entered = [:]
        verified = [:]
        let (session, ssh) = detachSession()
        phase = .idle
        await session?.disconnect()
        await ssh?.close()
    }

    private struct Opened {
        var session: any RemoteSession
        var ssh: SSHConnection?
    }

    private func open(automatic: Bool, generation: Int) async throws(ConnectionFailure) -> Opened {
        let prompts = PromptRelay { [weak self] prompt in
            await self?.resolve(prompt, automatic: automatic, generation: generation) ?? .cancel
        }
        var tunnel: SSHConnection?
        let transport: any TransportProvider
        if profile.kind == .demo {
            transport = SimulatedTransport()
        } else if let route = profile.tunnelRoute, let login = profile.tunnel {
            report(.openingTunnel, generation: generation)
            do {
                let connection = try await SSHConnection.establish(
                    SSHLogin(server: route.server, username: login.username), prompts: prompts, hostKeys: services.hostKeys
                )
                tunnel = connection
                transport = SSHTunnelTransportProvider(connection: connection, peer: profile.endpoint, hostFromServer: route.hostFromServer)
            } catch {
                throw error.connectionFailure(server: route.server)
            }
        } else {
            transport = DirectTransportProvider(peer: profile.endpoint)
        }

        if profile.kind == .windows {
            // Okno se teprve otevírá; plocha má rovnou vzniknout ve správné velikosti.
            for _ in 0..<25 where context.viewport.viewSize.isEmpty { try? await Task.sleep(for: .milliseconds(20)) }
            requestedDisplay = desiredDisplay
        }
        let request = ConnectionRequest(options: profile.sessionOptions(display: requestedDisplay), transport: transport, prompts: prompts) { [weak self] phase in
            Task { @MainActor in self?.report(phase, generation: generation) }
        }
        let session: any RemoteSession
        do {
            session = try await services.makeBackend(profile).connect(request)
        } catch {
            await tunnel?.close()
            throw error
        }
        // Knihovna uvnitř SSH tunelu šifrování nevyžaduje, jenže tunel může končit až na jiném
        // počítači a zbytek cesty by byl čitelný. Do téhle chvíle odešlo jen přihlášení.
        if profile.kind != .demo, !session.info.isEncrypted {
            await session.disconnect()
            await tunnel?.close()
            throw .notEncrypted(detail: "")
        }
        guard self.generation == generation, !Task.isCancelled else {
            await session.disconnect()
            await tunnel?.close()
            throw .cancelled
        }
        return Opened(session: session, ssh: tunnel)
    }

    private func report(_ step: ConnectionPhase, generation: Int) {
        guard self.generation == generation, case .connecting = phase else { return }
        phase = .connecting(step)
    }

    private func adopt(_ opened: Opened) {
        let session = opened.session
        self.session = session
        ssh = opened.ssh
        attempt = nil
        info = session.info
        rememberCredentials()
        // Odběr začne dřív, než se čte současný stav, aby mezi tím nic neuteklo.
        let events = session.events()
        let cursors = session.cursor()
        isRemoteScreenLocked = false
        phase = .connected
        apply(session.layout, from: session)
        fitRemoteDisplay()
        if profile.sharesClipboard, let pasteboard, let sync = session.capabilities.clipboard.value {
            clipboard = ClipboardBridge(pasteboard: pasteboard, sync: sync)
            clipboard?.setActive(isActive)
        }
        sessionTasks = [
            Task { [weak self] in
                for await event in events { self?.handle(event, from: session) }
                if case .disconnected(let reason) = session.state { await self?.sessionEnded(session, reason) }
            },
            Task { [weak self] in
                var moves: UInt64?
                for await cursor in cursors {
                    defer { moves = cursor.remoteMoves }
                    guard let moves, moves != cursor.remoteMoves, let position = cursor.position else { continue }
                    self?.remotePointerMoved(to: position)
                }
            },
        ]
        if isInBackground { enterBackground() }
    }

    private func handle(_ event: SessionEvent, from source: any RemoteSession) {
        guard session === source else { return }
        switch event {
        case .layoutChanged(let layout): apply(layout, from: source)
        case .notice(.remoteScreenLocked(let locked)): isRemoteScreenLocked = locked
        case .notice(.message(let text)): notice = text
        case .notice, .capabilitiesChanged, .stateChanged: break
        }
    }

    private func sessionEnded(_ ended: any RemoteSession, _ reason: DisconnectReason) async {
        guard session === ended else { return }
        let (_, ssh) = detachSession()
        if reason.isRecoverable, !services.reconnectDelays.isEmpty {
            reconnect(after: reason)
        } else {
            phase = .ended(reason)
        }
        await ssh?.close()
    }

    /// Obnovuje jen spojení ztracené sítí. Po odmítnutém hesle, změněném klíči nebo odmítnutém
    /// šifrování skončí a nechá rozhodnutí na uživateli.
    private func reconnect(after reason: DisconnectReason) {
        generation += 1
        let generation = generation
        phase = .reconnecting(attempt: 1)
        attempt = Task { [weak self, delays = services.reconnectDelays] in
            var last = ConnectionFailure.unreachable(host: "", detail: "")
            for (index, delay) in delays.enumerated() {
                guard let self, self.generation == generation else { return }
                self.phase = .reconnecting(attempt: index + 1)
                do { try await Task.sleep(for: delay) } catch { return }
                guard self.generation == generation else { return }
                self.automaticFailure = nil
                do throws(ConnectionFailure) {
                    let opened = try await self.open(automatic: true, generation: generation)
                    self.adopt(opened)
                    return
                } catch {
                    guard self.generation == generation else { return }
                    last = self.automaticFailure ?? error
                    if !Self.isWorthRetrying(last) { break }
                }
            }
            guard let self, self.generation == generation else { return }
            self.attempt = nil
            self.phase = .failed(last)
        }
    }

    static func isWorthRetrying(_ failure: ConnectionFailure) -> Bool {
        switch failure {
        case .unreachable, .timedOut, .tunnelFailed, .busy: true
        default: false
        }
    }

    /// Odpojí model od relace a nechá poslední obraz na obrazovce.
    private func detachSession() -> ((any RemoteSession)?, SSHConnection?) {
        releaseInput()
        resizing?.cancel()
        resizing = nil
        clipboard?.stop()
        clipboard = nil
        for task in sessionTasks { task.cancel() }
        sessionTasks = []
        renderer.stop()
        renderer.setCursorHidden(true)
        context.target = nil
        defer {
            session = nil
            ssh = nil
            layout = .empty
            info = nil
        }
        return (session, ssh)
    }

    // MARK: - Otázky

    private func resolve(_ prompt: SessionPrompt, automatic: Bool, generation: Int) async -> PromptResponse {
        guard self.generation == generation else { return .cancel }
        if case .credentials(let request) = prompt {
            let kind: SecretKind = request.context.isSSH ? .ssh : .screenSharing
            if request.attempt == 1, let known = knownCredentials(kind) {
                return .credentials(username: known.username, password: known.password)
            }
            if request.attempt > 1 { entered[kind] = nil }
            if automatic { automaticFailure = .authenticationFailed(detail: request.previousFailure) }
        }
        if automatic {
            if case .hostKey(let challenge) = prompt { automaticFailure = .hostKeyRejected(host: challenge.host) }
            return .cancel
        }
        return await ask(prompt)
    }

    private func ask(_ prompt: SessionPrompt) async -> PromptResponse {
        answerPrompt(.cancel)
        promptCounter += 1
        let id = promptCounter
        return await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                promptContinuation = continuation
                pendingPrompt = PendingPrompt(id: id, prompt: prompt)
            }
        } onCancel: {
            Task { @MainActor [weak self] in
                if self?.pendingPrompt?.id == id { self?.answerPrompt(.cancel) }
            }
        }
    }

    /// Odpověď uživatele. `remember` uloží heslo, ale až když ho druhá strana přijme.
    public func answerPrompt(_ response: PromptResponse, remember: Bool = false) {
        guard let continuation = promptContinuation, let pending = pendingPrompt else { return }
        promptContinuation = nil
        pendingPrompt = nil
        var response = response
        switch (pending.prompt, response) {
        case (.credentials(let request), .credentials(let username, let password)):
            entered[request.context.isSSH ? .ssh : .screenSharing] = (Credentials(username: username, password: password), remember)
        case (.hostKey(let challenge), .trustHostKey):
            // Změněný klíč se nedá odkliknout; nejdřív je potřeba vědomě zapomenout ten starý.
            if case .changed = challenge.status { response = .cancel }
        default: break
        }
        continuation.resume(returning: response)
    }

    private func username(for kind: SecretKind) -> String {
        kind == .ssh ? profile.tunnel?.username ?? "" : profile.username
    }

    private func knownCredentials(_ kind: SecretKind) -> Credentials? {
        if let known = verified[kind] { return known }
        guard profile.kind != .demo, let saved = try? services.secrets.credentials(for: profile.id, kind: kind) else { return nil }
        // Heslo platí jen pro server a účet, u kterých prošlo.
        guard let server = saved.server, server == profile.server(for: kind) else { return nil }
        let expected = username(for: kind)
        return expected.isEmpty || expected == saved.username ? saved : nil
    }

    /// Zapomene hesla i v běžící relaci. Další připojení se na ně zeptá.
    public func forgetCredentials() {
        verified = [:]
        for kind in entered.keys { entered[kind]?.remember = false }
    }

    private func rememberCredentials() {
        for kind in SecretKind.allCases {
            if let entry = entered[kind] {
                var credentials = entry.credentials
                credentials.server = profile.server(for: kind)
                verified[kind] = credentials
                if entry.remember {
                    do {
                        try services.secrets.save(credentials, for: profile.id, kind: kind)
                    } catch {
                        notice = "Heslo se nepodařilo uložit. \(error.localizedDescription)"
                    }
                } else {
                    // Případné staré heslo právě neprošlo; příště by jen přidalo neúspěšný pokus.
                    try? services.secrets.delete(for: profile.id, kind: kind)
                }
            } else if verified[kind] == nil, let known = knownCredentials(kind) {
                verified[kind] = known
            }
        }
        entered = [:]
    }

    // MARK: - Displeje a zobrazení

    private func apply(_ layout: DesktopLayout, from source: any RemoteSession) {
        self.layout = layout
        let wanted = selectedDisplay.flatMap { layout[$0]?.id } ?? layout.primaryDisplay?.id
        show(wanted, from: source, restart: wanted != selectedDisplay || !renderer.hasFrame || context.target == nil)
    }

    public func select(_ display: DisplayID) {
        guard let session, layout[display] != nil, display != selectedDisplay else { return }
        releaseInput()
        show(display, from: session, restart: true)
    }

    private func show(_ display: DisplayID?, from source: any RemoteSession, restart: Bool) {
        selectedDisplay = display
        context.target = PointerTarget(display: display, layout: layout)
        guard let display, let info = layout[display] else {
            renderer.stop()
            return
        }
        context.viewport.contentSize = info.pixelSize
        if restart {
            context.pointer = PixelPoint(x: Double(info.pixelSize.width) / 2, y: Double(info.pixelSize.height) / 2)
            renderer.setLocalPointer(nil)
            renderer.setCursorHidden(false)
            renderer.start(frames: source.frames(for: display), cursor: source.cursor())
        } else {
            context.pointer = info.clamping(context.pointer)
        }
        pushGeometry()
    }

    /// Rozměry plochy pro obraz. `obstruction` je klávesnice a lišty nad ní: obraz se kvůli nim
    /// posune, ale nezmenší.
    public func setView(size: ViewSize, scale: Double, safeArea: ViewInsets = .zero, obstruction: ViewInsets = .zero) {
        let grew = obstruction.bottom > context.viewport.obstructionInsets.bottom
        context.viewport.viewSize = size
        context.viewport.deviceScale = scale
        context.viewport.safeAreaInsets = safeArea
        context.viewport.obstructionInsets = obstruction
        if grew { context.viewport.reveal(context.pointer, margin: 60) }
        pushGeometry()
        fitRemoteDisplay()
    }

    /// Plocha Windows, která odpovídá oknu. Na telefonu má aspoň 800 bodů na užší straně, menší
    /// plochu většina programů nezvládne; zobrazí se zmenšená.
    var desiredDisplay: VirtualDisplayRequest? {
        guard profile.kind == .windows else { return nil }
        let bounds = context.viewport.bounds.inset(by: context.viewport.safeAreaInsets)
        let narrower = min(bounds.width, bounds.height)
        guard narrower >= 50, context.viewport.deviceScale > 0 else { return nil }
        let factor = narrower < 500 ? 800 / narrower : 1
        let isSharp = profile.usesFullResolution == true && context.viewport.deviceScale > 1
        return VirtualDisplayRequest(
            pointSize: PixelSize(width: Int(bounds.width * factor), height: Int(bounds.height * factor)), scale: isSharp ? 2 : 1
        )
    }

    /// Požádá Windows o plochu podle okna, až se okno přestane měnit. Klávesnice rozlišení nemění.
    private func fitRemoteDisplay() {
        guard let session, let display = desiredDisplay, display != requestedDisplay,
              let configuration = session.capabilities.displayConfiguration.value
        else { return }
        resizing?.cancel()
        resizing = Task { [weak self] in
            do { try await Task.sleep(for: .milliseconds(400)) } catch { return }
            guard let self, self.session === session, self.desiredDisplay == display else { return }
            self.requestedDisplay = display
            try? await configuration.setVirtualDisplays([display])
        }
    }

    public func setZoom(_ mode: ViewportModel.ZoomMode) {
        context.viewport.setMode(mode)
        if mode == .actualSize { context.viewport.reveal(context.pointer) }
        pushGeometry()
    }

    private func pushGeometry() {
        let viewport = context.viewport
        if zoomMode != viewport.mode { zoomMode = viewport.mode }
        let frame = viewport.contentFrame
        renderer.setGeometry(RenderGeometry(
            viewSize: CGSize(width: viewport.viewSize.width, height: viewport.viewSize.height),
            deviceScale: viewport.deviceScale,
            contentFrame: CGRect(x: frame.x, y: frame.y, width: frame.width, height: frame.height),
            desktopOrigin: selectedDisplayInfo.map { PixelPoint(x: Double($0.frameInDesktop.x), y: Double($0.frameInDesktop.y)) } ?? .zero
        ))
    }

    private func remotePointerMoved(to desktop: PixelPoint) {
        guard let display = selectedDisplayInfo else { return }
        context.pointer = display.clamping(display.displayPoint(for: desktop))
        renderer.setLocalPointer(context.pointer)
    }

    // MARK: - Myš, trackpad a dotyk

    public func movePointer(to location: ViewPoint) {
        guard phase == .connected else { return }
        hoverLocation = location
        perform(pointer.move(to: location, context: &context))
        startAutoPan()
    }

    /// Ukazatel opustil plochu.
    public func pointerExited() { hoverLocation = nil }

    /// Když je obraz větší než okno, posouvá se u okraje za ukazatelem.
    private func startAutoPan() {
        guard autoPan == nil, autoPanVelocity != .zero else { return }
        autoPan = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .milliseconds(16))
                guard let self, let location = self.hoverLocation, self.phase == .connected, self.autoPanVelocity != .zero else { break }
                self.context.viewport.pan(by: self.autoPanVelocity * 0.016)
                self.pushGeometry()
                self.perform(self.pointer.move(to: location, context: &self.context))
            }
            self?.autoPan = nil
        }
    }

    private var autoPanVelocity: ViewVector {
        hoverLocation.map { context.viewport.edgeAutoPanVelocity(at: $0) } ?? .zero
    }

    public func setPointerButtons(_ buttons: PointerButtons, at location: ViewPoint) {
        guard phase == .connected else { return }
        perform(pointer.setButtons(buttons, at: location, context: &context))
    }

    public func scroll(
        by delta: ViewVector, at location: ViewPoint, phase scrollPhase: ScrollEvent.Phase, isPrecise: Bool,
        velocity: ViewVector = .zero, time: Double = 0
    ) {
        guard phase == .connected else { return }
        perform(pointer.scroll(by: delta, at: location, phase: scrollPhase, isPrecise: isPrecise, velocity: velocity, time: time, context: &context))
    }

    public func magnify(by factor: Double, at location: ViewPoint, isFinished: Bool) {
        perform(pointer.magnify(by: factor, at: location, context: &context))
        if isFinished {
            context.viewport.settle()
            pushGeometry()
        }
    }

    public func handleTouches(_ samples: [TouchSample]) {
        guard phase == .connected else { return }
        perform(pointer.stopScrolling(context: &context))
        perform(touchMode == .trackpad ? trackpad.handle(samples, context: &context) : touch.handle(samples, context: &context))
    }

    /// Kdy je potřeba zavolat `advanceGestures(to:)`; `nil`, když nic neběží.
    public var gestureDeadline: Double? {
        [pointer.nextDeadline, trackpad.nextDeadline, touch.nextDeadline].compactMap(\.self).min()
    }

    public func advanceGestures(to time: Double) {
        if let due = pointer.nextDeadline, due <= time { perform(pointer.advance(to: time, context: &context)) }
        if let due = trackpad.nextDeadline, due <= time { perform(trackpad.advance(to: time, context: &context)) }
        if let due = touch.nextDeadline, due <= time { perform(touch.advance(to: time, context: &context)) }
    }

    private func cancelTouches() {
        perform(trackpad.cancel(context: &context))
        perform(touch.cancel(context: &context))
    }

    private func perform(_ effects: [InteractionEffect]) {
        for effect in effects {
            switch effect {
            case .input(let event):
                send(event)
                if case .pointer(let state) = event {
                    // Jednorázový modifikátor platí pro celé kliknutí, pustí se až s tlačítkem.
                    if !sentButtons.isEmpty, state.buttons.isEmpty { consumeOneShots() }
                    sentButtons = state.buttons
                }
            case .viewportChanged: pushGeometry()
            case .pointerMoved: renderer.setLocalPointer(context.pointer)
            case .feedback(let feedback): onFeedback?(feedback)
            case .pointerPushedPastEdge: break
            }
        }
    }

    private func send(_ event: InputEvent) { session?.input.send(event) }

    // MARK: - Klávesnice

    public func keyDown(
        _ key: KeyCode, characters: String? = nil, charactersIgnoringModifiers: String? = nil,
        isRepeat: Bool = false, source: KeyboardState.Source = .hardware
    ) {
        guard phase == .connected else { return }
        if isRepeat {
            sendKeys(keyboard.repeatedKeyDown(key, source: source))
            return
        }
        sendKeys(keyboard.keyDown(key, characters: characters, charactersIgnoringModifiers: charactersIgnoringModifiers, source: source))
        stopKeyRepeat()
        if repeatsHeldKeys, KeyboardState.repeats(key) { startKeyRepeat(key, source: source) }
    }

    public func keyUp(_ key: KeyCode, source: KeyboardState.Source = .hardware) {
        if keyRepeat?.key == key { stopKeyRepeat() }
        sendKeys(keyboard.keyUp(key, source: source))
        if key.modifier == nil { consumeOneShots() }
    }

    /// Skutečný stav modifikátorů podle systému: pustí ty, jejichž uvolnění k aplikaci nedorazilo.
    public func synchronizeModifiers(_ flags: KeyModifiers, capsLock: Bool) {
        keyboard.setCapsLock(capsLock)
        sendKeys(keyboard.synchronize(flags: flags))
    }

    /// Doplní modifikátory, které uživatel drží, ale jejich stisk šel jinam: třeba do jiného okna,
    /// ze kterého se sem přepnul. Bez toho by z Cmd+C bylo na druhé straně písmeno c.
    public func pressMissingModifiers(_ flags: KeyModifiers) {
        guard phase == .connected else { return }
        let held = keyboard.hardwareModifiers
        let kinds: [(KeyModifiers, KeyCode)] = [(.control, .leftControl), (.option, .leftOption), (.shift, .leftShift), (.command, .leftCommand)]
        for (kind, key) in kinds where !flags.isDisjoint(with: kind) && held.isDisjoint(with: kind) {
            // Po Option+Tab stojí na druhé straně místo Option klávesa Command.
            if kind == .option, held.hasCommand, !flags.hasCommand { continue }
            sendKeys(keyboard.keyDown(key, source: .hardware))
        }
    }

    public func insertText(_ text: String) {
        guard phase == .connected else { return }
        var text = text
        let active = latch.activeModifiers
        // Druhá strana bere znak tak, jak přišel, takže Shift z lišty se musí projevit už tady.
        if active.hasShift, !active.hasControl, !active.hasOption, !active.hasCommand, !active.contains(.function) { text = text.uppercased() }
        for event in KeyTranslator().events(forInsertedText: text, modifiers: keyboard.modifiers) { send(event) }
        consumeOneShots()
    }

    public func deleteBackward() {
        guard phase == .connected else { return }
        for event in KeyTranslator().eventsForDeleteBackward(modifiers: keyboard.modifiers) { send(event) }
        consumeOneShots()
    }

    /// Klávesa z lišty: stisk a uvolnění s modifikátory, které jsou právě zapnuté.
    public func tapKey(_ key: KeyCode) {
        guard phase == .connected else { return }
        for event in KeyTranslator().stroke(key, modifiers: keyboard.modifiers) { send(event) }
        consumeOneShots()
    }

    public func tapModifier(_ modifier: ModifierLatch.Modifier) {
        guard phase == .connected else { return }
        updateLatch { $0.tap(modifier) }
    }

    /// Zkratka, kterou by si jinak nechal tento systém. Mezi stiskem a uvolněním je krátká prodleva,
    /// jinak ji některé aplikace přehlédnou.
    public func send(_ shortcut: Shortcut) {
        guard phase == .connected, let session else { return }
        if profile.kind == .windows { send(.releaseAll) }
        sendKeys(keyboard.releaseAll())
        updateLatch { $0.releaseAll() }
        for event in shortcut.pressEvents { session.input.send(event) }
        Task {
            try? await Task.sleep(for: Shortcut.holdDuration)
            for event in shortcut.releaseEvents { session.input.send(event) }
        }
    }

    private func sendKeys(_ events: [InputEvent]) {
        for event in events { send(event) }
        context.modifiers = keyboard.modifiers
    }

    private func consumeOneShots() {
        guard latch.hasOneShots else { return }
        updateLatch { $0.consumeOneShots() }
    }

    private func updateLatch(_ change: (inout ModifierLatch) -> [KeyEvent]) {
        var next = latch
        let events = change(&next)
        latch = next
        keyboard.latchedModifiers = next.activeModifiers
        sendKeys(events.map(InputEvent.key))
    }

    private func startKeyRepeat(_ key: KeyCode, source: KeyboardState.Source) {
        let task = Task { [weak self] in
            try? await Task.sleep(for: KeyboardState.repeatDelay)
            while !Task.isCancelled {
                guard let self else { return }
                self.sendKeys(self.keyboard.repeatedKeyDown(key, source: source))
                try? await Task.sleep(for: KeyboardState.repeatInterval)
            }
        }
        keyRepeat = (key, task)
    }

    private func stopKeyRepeat() {
        keyRepeat?.task.cancel()
        keyRepeat = nil
    }

    /// Pustí vše, co drží vzdálený počítač za stisknuté.
    public func releaseInput() {
        stopKeyRepeat()
        // Windows berou uvolnění samotného Alt nebo klávesy Windows jako příkaz otevřít nabídku. Převod
        // vstupu to pozná, když se o ztrátě fokusu dozví dřív než o uvolněných klávesách.
        if profile.kind == .windows { send(.releaseAll) }
        perform(pointer.cancel(context: &context))
        cancelTouches()
        sendKeys(keyboard.releaseAll())
        updateLatch { $0.releaseAll() }
        send(.releaseAll)
        sentButtons = []
    }

    // MARK: - Fokus a pozadí

    /// Okno relace získalo nebo ztratilo fokus.
    public func setActive(_ active: Bool) {
        guard isActive != active else { return }
        isActive = active
        if !active { releaseInput() }
        clipboard?.setActive(active)
    }

    /// Text, který uživatel výslovně vložil (iOS čte schránku jen na jeho pokyn).
    public func sendClipboard(_ text: String) {
        guard let sync = session?.capabilities.clipboard.value else { return }
        Task { try? await sync.sendToRemote([ClipboardItem(text: text)]) }
    }

    /// iOS ukončí aplikaci, která na pozadí kreslí, proto se kreslení zastaví ještě před návratem.
    @discardableResult
    public func enterBackground() -> Task<Void, Never> {
        isInBackground = true
        renderer.suspendDrawing()
        releaseInput()
        return enqueue { await $0.suspend() }
    }

    public func enterForeground() {
        guard isInBackground else { return }
        isInBackground = false
        renderer.resumeDrawing()
        enqueue { await $0.resume() }
        // Pokusy o obnovení mohly vypršet, zatímco aplikace na pozadí neměla síť.
        if case .failed(let failure) = phase, Self.isWorthRetrying(failure), !verified.isEmpty {
            reconnect(after: .connectionLost(detail: ""))
        }
    }

    @discardableResult
    private func enqueue(_ work: @escaping @Sendable (any RemoteSession) async -> Void) -> Task<Void, Never> {
        let previous = lifecycle
        let session = session
        let task = Task {
            await previous?.value
            if let session { await work(session) }
        }
        lifecycle = task
        return task
    }
}

private struct PromptRelay: PromptHandler {
    let answer: @MainActor @Sendable (SessionPrompt) async -> PromptResponse

    func resolve(_ prompt: SessionPrompt) async -> PromptResponse { await answer(prompt) }
}
