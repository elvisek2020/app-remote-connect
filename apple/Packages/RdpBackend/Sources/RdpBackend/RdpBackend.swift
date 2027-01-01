import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import RemoteRDP

/// Vzdálená plocha Windows přes RDP. Přihlašuje se jen přes NLA a certifikát, kterému nevěří systém,
/// musí schválit uživatel. Heslo odejde až potom.
public struct RdpBackend: RemoteDesktopBackend {
    public static let backendID = "rdp"
    static let certificateAlgorithm = "rdp-certificate-sha256"

    private let certificates: any HostKeyStore
    /// Jak dlouho po přihlášení čekat na první obraz. Přihlášení k účtu může Windows chvíli trvat.
    var firstPictureTimeout: Duration = .seconds(60)
    public var graphics = RdpGraphics.classic
    public var sharedFolder: RdpSharedFolder?

    /// - Parameter certificates: Kde se pamatují schválené certifikáty.
    public init(certificates: any HostKeyStore) { self.certificates = certificates }

    public var descriptor: BackendDescriptor {
        BackendDescriptor(id: Self.backendID, displayName: "Windows", defaultPort: 3389, bonjourServiceType: nil, supportedModes: [.standard])
    }

    public func connect(_ request: ConnectionRequest) async throws(ConnectionFailure) -> any RemoteSession {
        let peer = request.transport.peer
        guard !request.transport.isTunnelled else { throw .unsupportedServer(detail: "RDP přes SSH tunel aplikace zatím neumí.") }

        request.progress(.reachingHost)
        try await reach(request.transport)
        let keyboard = await WindowsKeyboardLayout.current()
        var previousFailure: String?

        for attempt in 1...3 {
            let prompt = SessionPrompt.credentials(CredentialRequest(
                context: .remoteDesktop(host: peer.host), attempt: attempt, previousFailure: previousFailure
            ))
            guard case .credentials(let username, let password) = await request.prompts.resolve(prompt), !Task.isCancelled else { throw .cancelled }
            request.progress(.authenticating)
            do throws(ConnectionFailure) {
                return try await logIn(request, username: username, password: password, keyboard: keyboard)
            } catch {
                guard case .authenticationFailed(let detail) = error else { throw error }
                previousFailure = detail ?? ""
            }
        }
        throw .authenticationFailed(detail: previousFailure)
    }

    /// Zkusí port sama aplikace. Dozví se tak, že chybí povolení místní sítě, a na odpověď uživatele počká.
    private func reach(_ transport: any TransportProvider) async throws(ConnectionFailure) {
        do {
            await (try transport.openStream(port: transport.peer.port)).close()
        } catch {
            let host = transport.peer.host
            switch error as? TransportError {
            case .localNetworkDenied: throw .localNetworkDenied
            case .timedOut: throw .timedOut(phase: .reachingHost)
            case let error?: throw .unreachable(host: host, detail: error.explanation)
            case nil: throw Task.isCancelled || error is CancellationError ? .cancelled : .unreachable(host: host, detail: error.localizedDescription)
            }
        }
        if Task.isCancelled { throw .cancelled }
    }

    private func logIn(
        _ request: ConnectionRequest, username: String, password: String, keyboard: WindowsKeyboardLayout
    ) async throws(ConnectionFailure) -> any RemoteSession {
        let peer = request.transport.peer
        let known = await certificates.knownKey(for: peer)
        var trusted = known.flatMap { $0.algorithm == Self.certificateAlgorithm ? $0.keyData : nil }

        // Podruhé jen s certifikátem, který uživatel právě schválil. Na jiný se už neptáme.
        for pass in 0..<2 {
            let check = CertificateCheck(expected: trusted)
            let (core, result) = await run(request, username: username, password: password, keyboard: keyboard, check: check)
            switch result {
            case .ready:
                request.progress(.preparingDisplays)
                return RdpSession(core: core, host: peer.host)
            case .cancelled:
                core.finish(.userInitiated)
                throw .cancelled
            case .ended(let reason, _) where reason == Int32(RDP_CERTIFICATE_REFUSED):
                guard pass == 0, let presented = check.presented else { throw .hostKeyRejected(host: peer.host) }
                let fingerprint = Self.fingerprint(presented)
                let challenge = HostKeyChallenge(
                    host: peer.host, port: peer.port, algorithm: Self.certificateAlgorithm, fingerprint: fingerprint,
                    status: known.map { .changed(previousFingerprint: $0.fingerprint) } ?? .unknown
                )
                guard case .trustHostKey(let remember) = await request.prompts.resolve(.hostKey(challenge)) else {
                    throw .hostKeyRejected(host: peer.host)
                }
                if remember {
                    await certificates.remember(
                        KnownHostKey(algorithm: Self.certificateAlgorithm, keyData: presented, fingerprint: fingerprint), for: peer
                    )
                }
                trusted = presented
            case .ended(let reason, let detail):
                throw Self.failure(reason, detail, host: peer.host)
            }
        }
        // Server mezi dvěma pokusy vyměnil certifikát.
        throw .hostKeyRejected(host: peer.host)
    }

    private func run(
        _ request: ConnectionRequest, username: String, password: String, keyboard: WindowsKeyboardLayout, check: CertificateCheck
    ) async -> (RdpCore, RdpStart) {
        let peer = request.transport.peer
        var display = VirtualDisplayRequest(pointSize: PixelSize(width: 1440, height: 900), scale: 1)
        if case .virtual(let requests) = request.options.displays, let first = requests.first { display = first }
        let size = RdpDisplayConfiguration.pixelSize(for: display)
        let account = Self.account(username)
        let core = RdpCore(name: peer.host, layout: keyboard, scale: Double(display.scale), certificate: check, folder: sharedFolder)
        core.shared.withLock { shared in
            shared.capabilities.displayConfiguration = .available(RdpDisplayConfiguration(core: core))
            shared.capabilities.clipboard = request.options.wantsClipboard ? .available(RdpClipboard(core: core)) : .unavailable(.notConfigured(detail: ""))
        }

        let isRunning = peer.host.withCString { host in
            account.name.withCString { name in
                password.withCString { password in
                    (account.domain ?? "").withCString { domain in
                        // Prázdná cesta nesdílí nic.
                        (sharedFolder?.path ?? "").withCString { folder in
                            core.start(RdpOptions(
                                host: host, port: peer.port, username: name, domain: domain, password: password,
                                width: UInt16(size.width), height: UInt16(size.height), scale_percent: UInt32(display.scale * 100),
                                keyboard_layout: keyboard.identifier, clipboard: request.options.wantsClipboard,
                                graphics: graphics.code, shared_folder: folder
                            ))
                        }
                    }
                }
            }
        }
        guard isRunning else { return (core, .ended(reason: Int32(RDP_FAILED), detail: "")) }
        let timer = Task {
            try? await Task.sleep(for: firstPictureTimeout)
            if !Task.isCancelled { core.resolveStart(.ended(reason: Int32(RDP_TIMED_OUT), detail: "")) }
        }
        let result = await core.started()
        timer.cancel()
        if case .ended = result { core.finish(.userInitiated) }
        return (core, result)
    }

    /// `FIRMA\jana` na doménu a jméno. Tvar `jana@firma.cz` zvládnou Windows samy.
    static func account(_ username: String) -> (domain: String?, name: String) {
        guard let separator = username.firstIndex(of: "\\") else { return (nil, username) }
        return (String(username[..<separator]), String(username[username.index(after: separator)...]))
    }

    static func fingerprint(_ digest: Data) -> String {
        "SHA256:" + digest.map { String(format: "%02X", $0) }.joined(separator: ":")
    }

    /// Podrobnosti o konci říkají, že server předává připojení jinému počítači. Vlastní číslo pro to knihovna nemá, začátek věty je
    /// z `Outcome::redirected` v rdp/core/src/outcome.rs.
    public static func isRedirection(_ detail: String) -> Bool { detail.hasPrefix("Server připojení předává jinému počítači") }

    static func failure(_ reason: Int32, _ detail: String, host: String) -> ConnectionFailure {
        switch reason {
        case Int32(RDP_WRONG_CREDENTIALS): .authenticationFailed(detail: detail)
        case Int32(RDP_ACCOUNT_REFUSED): .permissionDenied(detail: detail)
        case Int32(RDP_NLA_UNAVAILABLE): .unsupportedServer(detail: detail)
        case Int32(RDP_TIMED_OUT): .timedOut(phase: .authenticating)
        case Int32(RDP_UNREACHABLE), Int32(RDP_CONNECTION_LOST): .unreachable(host: host, detail: detail)
        case Int32(RDP_CLOSED_LOCALLY): .cancelled
        default: .protocolViolation(detail: detail)
        }
    }
}
