import AppleScreenSharing
import Foundation
import Observation
import RdpBackend
import RemoteDesktopCore
import RemoteDesktopInteraction
import RemoteDesktopRender
import RemoteDesktopTransport

/// Jedno připojení od otázky na heslo po odpojení: stav pro obrazovku, vstup a obnovování spojení.
@MainActor
@Observable
public final class SessionModel: RemoteConnection, Identifiable {
    public enum Phase: Equatable, Sendable {
        case idle
        case connecting(ConnectionPhase?)
        case connected
        case reconnecting(attempt: Int)
        case failed(ConnectionFailure)
        case ended(DisconnectReason)
    }

    public enum Curtain: Hashable, Sendable {
        /// Důvod pro uživatele.
        case unavailable(String)
        case lowered, raised
    }

    public enum TouchMode: String, Sendable, CaseIterable {
        /// Prst posouvá kurzor jako na trackpadu.
        case trackpad
        /// Prst je kurzor.
        case direct
    }

    public nonisolated let id: UUID
    public let profile: ConnectionProfile
    public let login: LoginBroker
    public private(set) var access: ConnectionAccess
    public private(set) var keyFailure: String?

    public private(set) var phase: Phase = .idle
    public private(set) var info: SessionInfo?
    public private(set) var layout: DesktopLayout = .empty
    public private(set) var selectedDisplay: DisplayID?
    public private(set) var zoomMode: ViewportModel.ZoomMode = .fit
    public private(set) var latch = ModifierLatch()
    public private(set) var isRemoteScreenLocked = false
    /// Zakrytí obrazovky Macu, jak ho naposledy ohlásil on sám.
    public private(set) var curtain = Curtain.unavailable(UnavailableReason.sessionText)
    /// Uživatel chce z Macu menší obraz. Jestli ho Mac posílá, je vidět jen na rozměrech plochy.
    public private(set) var usesSmallerPicture: Bool
    public let macFiles = MacFiles()
    /// Sdělení, které spojení nepřerušuje.
    public var notice: String?
    public var touchMode: TouchMode = .trackpad {
        didSet { if touchMode != oldValue { cancelTouches() } }
    }

    @ObservationIgnored public let renderer = DisplayRenderer()
    /// Zobrazení na Macu. Patří relaci, takže přežije přesun mezi záložkou a oknem; samo relaci drží jen slabě.
    @ObservationIgnored public var surface: AnyObject?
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
    @ObservationIgnored private let key = SessionKey()
    @ObservationIgnored private var attempt: Task<Void, Never>?
    @ObservationIgnored private var sessionTasks: [Task<Void, Never>] = []
    @ObservationIgnored private var lifecycle: Task<Void, Never>?
    @ObservationIgnored private var clipboard: ClipboardBridge?
    /// Každé připojení i zavření ho zvýší; výsledky starších pokusů se zahodí.
    @ObservationIgnored private var generation = 0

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
    /// Obrazovku Macu zakryla tahle relace a neví se, že by už zakrytá nebyla.
    @ObservationIgnored private var hasRaisedCurtain = false
    @ObservationIgnored private var curtainRelease: Task<Void, Never>?
    @ObservationIgnored private var resizing: Task<Void, Never>?
    /// Přijatá data od připojení uživatelem. U Windows je knihovna počítá sama a sem se přičtou až po konci spojení.
    @ObservationIgnored private var received = ByteCounter()
    @ObservationIgnored private var usedPicture = WindowsPicture.classic
    /// Jak dopadla sdílená složka. Uživatel se o nezdaru dozví jednou, ne po každém obnovení spojení.
    @ObservationIgnored private var folder = FolderState.none
    private enum FolderState { case none, offered, missing, reported }
    @ObservationIgnored private var isActive = false
    @ObservationIgnored private var isInBackground = false
    public private(set) var isInputBlocked = false
    /// Obraz relace je v některém okně. Skrytá běží dál, jen nedostane vstup ani schránku a nekreslí.
    @ObservationIgnored public private(set) var isShown = true
    private var acceptsInput: Bool { phase == .connected && !isInputBlocked && isShown }

    public init(profile: ConnectionProfile, services: SessionServices, pasteboard: (any LocalPasteboard)? = nil) {
        id = profile.id
        self.profile = profile
        self.services = services
        let access = services.access(profile)
        self.access = access
        login = LoginBroker(profile: profile, secrets: services.secrets, access: access)
        self.pasteboard = pasteboard
        usesSmallerPicture = profile.kind == .macScreenSharing && services.wantsSmallerPicture(profile.id)
        // Windows přepínají aplikace přímo přes Alt+Tab.
        keyboard.optionTabIsCommandTab = profile.kind != .windows
    }

    public var isTemporary: Bool { services.isTemporary }

    public var selectedDisplayInfo: RemoteDisplay? { selectedDisplay.flatMap { layout[$0] } }

    // MARK: - Připojení

    public func connect() {
        guard !isBusy else { return }
        generation += 1
        let generation = generation
        notice = nil
        received = ByteCounter()
        folder = .none
        phase = .connecting(nil)
        attempt = Task { [weak self] in
            guard let self else { return }
            do throws(ConnectionFailure) {
                let opened = try await self.open(automatic: false, generation: generation)
                self.adopt(opened)
            } catch {
                guard self.generation == generation else { return }
                self.phase = error == .cancelled ? .idle : .failed(error)
                if case .protocolViolation = error, error.redirection == nil { self.adviseAboutPicture() }
                self.forgetIfTemporary()
            }
        }
    }

    /// Ukončí relaci i rozdělané připojování. Bezpečné volat kdykoli.
    public func close() async {
        generation += 1
        attempt?.cancel()
        attempt = nil
        login.reset()
        key.reset()
        // Napřed: na rozdělaný přenos se čeká až sekundu a konec aplikace by tak dlouho čekat nemusel.
        let curtain = releaseCurtain()
        hasRaisedCurtain = false
        let (session, ssh) = detachSession()
        phase = .idle
        await macFiles.close()
        await curtain?.value
        await session?.disconnect()
        await ssh?.close()
    }

    /// Heslo rychlého připojení nepřežije relaci, ani když její okno zůstane otevřené.
    private func forgetIfTemporary() {
        guard isTemporary else { return }
        login.reset()
        key.reset()
    }

    public func forgetImportedKey() {
        key.forgetImported()
        login.forgetPassphrase()
    }

    private struct Opened {
        var session: any RemoteSession
        var ssh: SSHConnection?
    }

    private func open(automatic: Bool, generation: Int) async throws(ConnectionFailure) -> Opened {
        access = services.access(profile)
        keyFailure = nil
        let checked = services.checked(profile)
        let prompts = login.handler(automatic: automatic, profile: checked, access: access) { [weak self] in self?.generation == generation }
        var tunnel: SSHConnection?
        let transport: any TransportProvider
        switch access.route {
        case .direct: transport = DirectTransportProvider(peer: profile.endpoint)
        // Bez tunelu se nikdy nejde přímo.
        case .blocked(let obstacle): throw obstacle.failure
        case .tunnel(let route):
            report(.openingTunnel, generation: generation)
            var request = SSHLogin(server: route.server, username: route.account.username)
            keyFailure = key.add(route.account.method, to: &request, services: services, login: login)
            do {
                // Klíč serveru se ověří ještě před přihlášením, takže heslo ani podpis klíčem neschválený server nedostane.
                let connection = try await SSHConnection.establish(request, prompts: prompts, hostKeys: services.hostKeys)
                tunnel = connection
                transport = SSHTunnelTransportProvider(connection: connection, peer: profile.endpoint, hostFromServer: route.hostFromServer)
            } catch {
                if login.isCancelled { throw .cancelled }
                if error == .authenticationFailed {
                    throw .authenticationFailed(detail: ["SSH server tunelu přihlášení nepřijal.", keyFailure].compactMap(\.self).joined(separator: " "))
                }
                throw error.connectionFailure(server: route.server)
            }
        }

        if profile.kind == .windows {
            // Okno se teprve otevírá; plocha má rovnou vzniknout ve správné velikosti.
            for _ in 0..<25 where context.viewport.viewSize.isEmpty { try? await Task.sleep(for: .milliseconds(20)) }
            requestedDisplay = desiredDisplay
        }
        let metered = MeteredTransport(base: transport, received: received)
        let request = ConnectionRequest(options: profile.sessionOptions(display: requestedDisplay), transport: metered, prompts: prompts) { [weak self] phase in
            Task { @MainActor in self?.report(phase, generation: generation) }
        }
        let session: any RemoteSession
        do {
            var backend = services.makeBackend(checked)
            if usesSmallerPicture, var mac = backend as? AppleScreenSharingBackend {
                mac.pictureScale = Self.smallerPicture
                backend = mac
            }
            if let windows = backend as? RdpBackend { backend = await configured(windows) }
            session = try await backend.connect(request)
        } catch {
            await tunnel?.close()
            throw error
        }
        // Knihovna uvnitř SSH tunelu šifrování nevyžaduje, jenže tunel může končit až na jiném
        // počítači a zbytek cesty by byl čitelný. Do téhle chvíle odešlo jen přihlášení.
        if !session.info.isEncrypted {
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

    /// Volby, které platí jen v zařízení.
    func configured(_ backend: RdpBackend) async -> RdpBackend {
        var backend = backend
        usedPicture = services.windowsPicture()
        backend.graphics = usedPicture.graphics
        guard let shared = services.sharedFolder(profile) else { return backend }
        let opened = await shared.open()
        // Než pomalý disk odpověděl, mohl uživatel sdílení vypnout nebo vybrat jinou složku.
        guard services.sharedFolder(profile) == shared else { return await configured(backend) }
        if let opened {
            backend.sharedFolder = opened.folder
            if let renewed = opened.renewed { services.renewSharedFolder(profile, renewed) }
            if folder != .reported { folder = .offered }
        } else if folder != .reported {
            folder = .missing
        }
        return backend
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
        let keyNotice = keyFailure.map { "\($0) Pro tunel se použilo heslo." }
        if let failure = login.commit(passphrase: opened.ssh?.unlockedPassphrase, current: services.access(profile)) ?? keyNotice { notice = failure }
        // Odběr začne dřív, než se čte současný stav, aby mezi tím nic neuteklo.
        let events = session.events()
        let cursors = session.cursor()
        isRemoteScreenLocked = false
        phase = .connected
        apply(session.layout, from: session)
        apply(session.capabilities)
        curtainRelease = nil
        // Zakrytí z doby před výpadkem platí, jen když ho Mac ohlásí znovu.
        hasRaisedCurtain = curtain == .raised
        fitRemoteDisplay()
        if profile.sharesClipboard, let pasteboard, let sync = session.capabilities.clipboard.value {
            clipboard = ClipboardBridge(pasteboard: pasteboard, sync: sync)
            updateClipboard()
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
        if folder == .missing { reportFolder() }
        if folder == .offered, let session = session as? any RdpMeasuring {
            sessionTasks.append(Task { [weak self] in
                // Windows o složce rozhodnou až po přihlášení.
                while !Task.isCancelled, session.measurement.folder == .undecided { try? await Task.sleep(for: .seconds(1)) }
                if !Task.isCancelled, session.measurement.folder == .failed { self?.reportFolder() }
            })
        }
        if isInBackground { enterBackground() }
    }

    private func reportFolder() {
        folder = .reported
        let text = "Sdílená složka se nepřipojila: buď v tomhle zařízení není, nebo ji vzdálený počítač odmítl. Relace běží bez ní."
        notice = [notice, text].compactMap(\.self).joined(separator: "\n\n")
    }

    /// Novější přenos obrazu nemusí s každými Windows fungovat.
    private func adviseAboutPicture() {
        guard profile.kind == .windows, usedPicture != .classic else { return }
        notice = "Zkus v Nastavení vrátit Obraz vzdálené plochy na Běžný."
    }

    private func handle(_ event: SessionEvent, from source: any RemoteSession) {
        guard session === source else { return }
        switch event {
        case .layoutChanged(let layout): apply(layout, from: source)
        case .notice(.remoteScreenLocked(let locked)): isRemoteScreenLocked = locked
        case .notice(.message(let text)): notice = text
        case .capabilitiesChanged(let capabilities): apply(capabilities)
        case .notice, .stateChanged: break
        }
    }

    private func sessionEnded(_ ended: any RemoteSession, _ reason: DisconnectReason) async {
        guard session === ended else { return }
        let (_, ssh) = detachSession()
        if reason.isRecoverable, !services.reconnectDelays.isEmpty {
            reconnect(after: reason)
        } else {
            phase = .ended(reason)
            if case .protocolViolation = reason, reason.redirection == nil { adviseAboutPicture() }
            forgetIfTemporary()
            warnAboutCurtain()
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
                do throws(ConnectionFailure) {
                    let opened = try await self.open(automatic: true, generation: generation)
                    self.adopt(opened)
                    return
                } catch {
                    guard self.generation == generation else { return }
                    last = self.login.automaticFailure ?? error
                    if !Self.isWorthRetrying(last) { break }
                }
            }
            guard let self, self.generation == generation else { return }
            self.attempt = nil
            self.phase = .failed(last)
            self.warnAboutCurtain()
            // Když jde jen o síť, zkusí se to znovu po návratu do aplikace.
            if !Self.isWorthRetrying(last) { self.forgetIfTemporary() }
        }
    }

    static func isWorthRetrying(_ failure: ConnectionFailure) -> Bool {
        if ConnectionAccess.Obstacle.isBehind(failure) { return false }
        return switch failure {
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
        if let measurement = (session as? any RdpMeasuring)?.measurement { received.add(measurement.receivedBytes) }
        defer {
            session = nil
            ssh = nil
            layout = .empty
            info = nil
            curtain = .unavailable(UnavailableReason.sessionText)
            macFiles.update(nil)
        }
        return (session, ssh)
    }

    // MARK: - Zakrytí a soubory Macu

    /// Soubory se přenášejí, nebo po obnovení spojení samy budou.
    public var isTransferring: Bool {
        switch phase {
        case .connected, .reconnecting: macFiles.transfers.isActive
        case .idle, .connecting, .failed, .ended: false
        }
    }

    private func apply(_ capabilities: SessionCapabilities) {
        guard profile.kind == .macScreenSharing else { return }
        let wasRaised = curtain == .raised
        switch capabilities.curtain {
        case .available(let control): curtain = control.isCurtained ? .raised : .lowered
        case .unavailable(let reason): curtain = .unavailable(reason.text)
        }
        // Mac po zrušení zůstane zamčený a další zakrytí zatím nenabízí.
        if case .unavailable = curtain { hasRaisedCurtain = false }
        if wasRaised, curtain != .raised { hasRaisedCurtain = false }
        macFiles.update(capabilities.fileTransfer)
    }

    /// Zakryje obrazovku Macu, nebo zakrytí zruší. Mac neodpovídá, jestli to udělal, ukáže to až `curtain`.
    public func setCurtained(_ isCurtained: Bool) {
        guard let session, let control = session.capabilities.curtain.value else { return }
        if isCurtained { hasRaisedCurtain = true }
        Task {
            try? await control.setCurtained(isCurtained, note: "Tenhle Mac se právě používá na dálku.")
            try? await Task.sleep(for: Self.answerTime)
            guard self.session === session, (curtain == .raised) != isCurtained else { return }
            if isCurtained { hasRaisedCurtain = false }
            notice = isCurtained ? "Mac obrazovku nezakryl." : "Mac zakrytí nezrušil. Zkus to znovu, nebo se na něm přihlas heslem."
        }
    }

    /// Začne rušit zakrytí před koncem relace, podruhé už jen vrátí rozdělané. Nil, když Mac zakrytý není. Hlavní vlákno
    /// nepotřebuje, takže na to konec aplikace může počkat.
    @discardableResult
    public func releaseCurtain() -> Task<Void, Never>? {
        if let curtainRelease { return curtainRelease }
        guard hasRaisedCurtain || curtain == .raised, let session, let control = session.capabilities.curtain.value else { return nil }
        hasRaisedCurtain = false
        let release = Task.detached {
            try? await control.setCurtained(false, note: "")
            // Spojení se zavře, až když zpráva odejde.
            await session.disconnect()
        }
        curtainRelease = release
        return release
    }

    /// Spojení skončilo dřív, než se zakrytí dalo zrušit.
    private func warnAboutCurtain() {
        guard let text = curtainWarning else { return }
        hasRaisedCurtain = false
        notice = text
    }

    /// Co říct, když uživatel relaci zavře při výpadku, kdy už zakrytí zrušit nejde. Nil, když Mac zakrytý zůstat nemohl.
    public var curtainWarning: String? {
        guard hasRaisedCurtain, session == nil else { return nil }
        return "Obrazovka Macu \(profile.displayName) mohla zůstat zakrytá. Připoj se znovu a zakrytí zruš, nebo se na Macu přihlas heslem."
    }

    /// Jak dlouho se čeká, než Mac ukáže, že žádost provedl.
    static let answerTime = Duration.seconds(5)

    // MARK: - Menší obraz

    /// Polovina bodů na šířku i výšku, tedy čtvrtina dat. Na displeji Retina je to pořád jeden bod na jeden bod rozvržení.
    static let smallerPicture = 0.5

    /// Mac umí poslat menší obraz. V režimu s vlastní plochou to nejde.
    public var canUseSmallerPicture: Bool { phase == .connected && (session as? any PictureScaling)?.canScalePicture == true }

    public func setSmallerPicture(_ isSmaller: Bool) {
        guard isSmaller != usesSmallerPicture, let scaling = session as? any PictureScaling else { return }
        usesSmallerPicture = isSmaller
        services.keepSmallerPicture(profile.id, isSmaller)
        Task { await scaling.setPictureScale(isSmaller ? Self.smallerPicture : 1) }
    }

    // MARK: - Měření obrazu

    /// Nil, dokud není co měřit. Čte se, jen když se na měření někdo dívá.
    public func pictureCounters() async -> PictureCounters? {
        guard phase == .connected, let session, let display = selectedDisplay else { return nil }
        // Nový odběratel dostane hned poslední snímek a ten nese svoje pořadí.
        guard let frame = await session.frames(for: display).next(), self.session === session else { return nil }
        let windows = (session as? any RdpMeasuring)?.measurement
        return PictureCounters(
            source: .init(connection: generation, display: display), frames: frame.sequence, receivedBytes: received.value + (windows?.receivedBytes ?? 0),
            encoding: windows?.encoding?.text ?? (session.info.mode == .highPerformance ? "video" : nil), size: frame.pixelSize
        )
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
        guard acceptsInput else { return }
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
        guard acceptsInput else { return }
        perform(pointer.setButtons(buttons, at: location, context: &context))
    }

    public func scroll(
        by delta: ViewVector, at location: ViewPoint, phase scrollPhase: ScrollEvent.Phase, isPrecise: Bool,
        velocity: ViewVector = .zero, time: Double = 0
    ) {
        guard acceptsInput else { return }
        perform(pointer.scroll(by: delta, at: location, phase: scrollPhase, isPrecise: isPrecise, velocity: velocity, time: time, context: &context))
    }

    public func magnify(by factor: Double, at location: ViewPoint, isFinished: Bool) {
        guard !isInputBlocked, isShown else { return }
        perform(pointer.magnify(by: factor, at: location, context: &context))
        if isFinished {
            context.viewport.settle()
            pushGeometry()
        }
    }

    public func handleTouches(_ samples: [TouchSample]) {
        guard acceptsInput else { return }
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

    private func send(_ event: InputEvent) {
        if !isInputBlocked { session?.input.send(event) }
    }

    // MARK: - Klávesnice

    public func keyDown(
        _ key: KeyCode, characters: String? = nil, charactersIgnoringModifiers: String? = nil,
        isRepeat: Bool = false, source: KeyboardState.Source = .hardware
    ) {
        guard acceptsInput else { return }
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
        guard acceptsInput else { return }
        let held = keyboard.hardwareModifiers
        let kinds: [(KeyModifiers, KeyCode)] = [(.control, .leftControl), (.option, .leftOption), (.shift, .leftShift), (.command, .leftCommand)]
        for (kind, key) in kinds where !flags.isDisjoint(with: kind) && held.isDisjoint(with: kind) {
            // Po Option+Tab stojí na druhé straně místo Option klávesa Command.
            if kind == .option, held.hasCommand, !flags.hasCommand { continue }
            sendKeys(keyboard.keyDown(key, source: .hardware))
        }
    }

    public func insertText(_ text: String) {
        guard acceptsInput else { return }
        var text = text
        let active = latch.activeModifiers
        // Druhá strana bere znak tak, jak přišel, takže Shift z lišty se musí projevit už tady.
        if active.hasShift, !active.hasControl, !active.hasOption, !active.hasCommand, !active.contains(.function) { text = text.uppercased() }
        for event in KeyTranslator().events(forInsertedText: text, modifiers: keyboard.modifiers) { send(event) }
        consumeOneShots()
    }

    public func deleteBackward() {
        guard acceptsInput else { return }
        for event in KeyTranslator().eventsForDeleteBackward(modifiers: keyboard.modifiers) { send(event) }
        consumeOneShots()
    }

    /// Klávesa z lišty: stisk a uvolnění s modifikátory, které jsou právě zapnuté.
    ///
    /// - Parameter isRepeat: Klávesa je pořád držená, takže modifikátor pro další klávesu platí dál, dokud ji uživatel
    ///   nepustí (`releaseHeldKey`).
    public func tapKey(_ key: KeyCode, isRepeat: Bool = false) {
        guard acceptsInput else { return }
        for event in KeyTranslator().stroke(key, modifiers: keyboard.modifiers) { send(event) }
        if !isRepeat { consumeOneShots() }
    }

    public func releaseHeldKey() {
        if acceptsInput { consumeOneShots() }
    }

    public func tapModifier(_ modifier: ModifierLatch.Modifier) {
        guard acceptsInput else { return }
        updateLatch { $0.tap(modifier) }
    }

    /// Zkratka, kterou by si jinak nechal tento systém. Mezi stiskem a uvolněním je krátká prodleva,
    /// jinak ji některé aplikace přehlédnou.
    public func send(_ shortcut: Shortcut) {
        guard acceptsInput, let session else { return }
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
        updateClipboard()
    }

    /// Obraz se ukázal, nebo zmizel za jinou záložkou. Spojení na to nečeká a běží dál.
    public func setShown(_ isShown: Bool) {
        guard self.isShown != isShown else { return }
        if !isShown {
            // Uvolnění kláves ještě musí odejít, i když okno v popředí není.
            releaseInput()
            hoverLocation = nil
            isActive = false
            renderer.suspendDrawing()
        } else if !isInBackground {
            renderer.resumeDrawing()
        }
        self.isShown = isShown
        updateClipboard()
    }

    public func setInputBlocked(_ isBlocked: Bool) {
        guard isInputBlocked != isBlocked else { return }
        // Uvolnění kláves ještě musí odejít.
        if isBlocked {
            releaseInput()
            hoverLocation = nil
        }
        isInputBlocked = isBlocked
        updateClipboard()
    }

    private func updateClipboard() { clipboard?.setActive(isActive && isShown && !isInputBlocked, isBlocked: isInputBlocked) }

    /// Text, který uživatel výslovně vložil (iOS čte schránku jen na jeho pokyn).
    public func sendClipboard(_ text: String) {
        guard !isInputBlocked, let sync = session?.capabilities.clipboard.value else { return }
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
        if isShown { renderer.resumeDrawing() }
        enqueue { await $0.resume() }
        // Pokusy o obnovení mohly vypršet, zatímco aplikace na pozadí neměla síť.
        if case .failed(let failure) = phase, Self.isWorthRetrying(failure), login.hasVerified {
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
