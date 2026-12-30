import CoreVideo
import Foundation
import RemoteDesktopConformance
import RemoteDesktopCore
import RemoteDesktopTransport
import RemoteRDP
import Synchronization
import Testing
@testable import RdpBackend

struct MappingTests {
    @Test func accounts() {
        #expect(RdpBackend.account("FIRMA\\jana") == (domain: "FIRMA", name: "jana"))
        #expect(RdpBackend.account("jana@firma.cz") == (domain: nil, name: "jana@firma.cz"))
    }

    @Test func onlyALostNetworkIsWorthReconnecting() {
        #expect(RdpCore.disconnectReason(Int32(RDP_CONNECTION_LOST), "").isRecoverable)
        for reason in [RDP_CLOSED_LOCALLY, RDP_CLOSED_BY_SERVER, RDP_FAILED] {
            #expect(!RdpCore.disconnectReason(Int32(reason), "").isRecoverable)
        }
    }

    @Test func desktopSizes() {
        func size(_ width: Int, _ height: Int, _ scale: Int) -> PixelSize {
            RdpDisplayConfiguration.pixelSize(for: VirtualDisplayRequest(pointSize: PixelSize(width: width, height: height), scale: scale))
        }
        #expect(size(1281, 801, 1) == PixelSize(width: 1280, height: 801))
        #expect(size(100, 100, 1) == PixelSize(width: 640, height: 480))
        #expect(size(9000, 9000, 2) == PixelSize(width: 8192, height: 8192))
    }

    @Test func canvasAssemblesRegions() throws {
        let canvas = Canvas()
        let size = PixelSize(width: 4, height: 3)
        canvas.update([UInt32](repeating: 0x0011_2233, count: 12), size: size, region: PixelRect(size: size))
        let first = try #require(canvas.snapshot())
        canvas.update([0x00AA_BBCC, 0x00AA_BBCC], size: size, region: PixelRect(x: 1, y: 2, width: 2, height: 1))
        // Výřez mimo plochu se nesmí zapsat.
        canvas.update([1, 1], size: size, region: PixelRect(x: 3, y: 2, width: 2, height: 1))
        let second = try #require(canvas.snapshot())
        #expect(first.damage.bounds == PixelRect(size: size))
        #expect(second.damage.bounds == PixelRect(x: 1, y: 2, width: 2, height: 1))
        #expect(pixels(first.surface) == [UInt32](repeating: 0xFF11_2233, count: 12))
        #expect(Array(pixels(second.surface)[8...]) == [0xFF11_2233, 0xFFAA_BBCC, 0xFFAA_BBCC, 0xFF11_2233])
    }

    @Test func layouts() {
        #expect(WindowsKeyboardLayout(localName: "com.apple.keylayout.Czech").swapsYAndZ)
        #expect(!WindowsKeyboardLayout(localName: "com.apple.keylayout.Czech-QWERTY").swapsYAndZ)
        #expect(WindowsKeyboardLayout(localName: "cs-CZ").identifier == 0x0405)
        #expect(WindowsKeyboardLayout(localName: "com.apple.keylayout.US") == .us)
    }
}

func pixels(_ surface: CVReadOnlyPixelBuffer) -> [UInt32] {
    surface.withUnsafeBuffer { buffer in
        CVPixelBufferLockBaseAddress(buffer, .readOnly)
        defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
        let (width, height, stride) = (CVPixelBufferGetWidth(buffer), CVPixelBufferGetHeight(buffer), CVPixelBufferGetBytesPerRow(buffer))
        let base = CVPixelBufferGetBaseAddress(buffer)!
        return (0..<height).flatMap { row in
            Array(UnsafeBufferPointer(start: (base + row * stride).assumingMemoryBound(to: UInt32.self), count: width))
        }
    }
}

/// Místní server z testing/rdp/app-test.sh. Bez něj se tyto testy přeskočí.
enum LiveServer {
    static let environment = ProcessInfo.processInfo.environment
    static let port = environment["RDP_TEST_PORT"].flatMap(UInt16.init)
    static let password = environment["RDP_TEST_PASSWORD"] ?? ""
    static let user = "tester"
}

final class Prompts: PromptHandler {
    let asked = Mutex<[SessionPrompt]>([])
    let password: String
    let trusts: Bool

    init(password: String = LiveServer.password, trusts: Bool = true) {
        self.password = password
        self.trusts = trusts
    }

    func resolve(_ prompt: SessionPrompt) async -> PromptResponse {
        asked.withLock { $0.append(prompt) }
        switch prompt {
        case .credentials(let request): return request.attempt > 1 ? .cancel : .credentials(username: LiveServer.user, password: password)
        case .hostKey: return trusts ? .trustHostKey(remember: true) : .cancel
        default: return .cancel
        }
    }

    var hostKeyQuestions: [HostKeyChallenge] {
        asked.withLock { $0.compactMap { if case .hostKey(let challenge) = $0 { challenge } else { nil } } }
    }
}

@Suite(.serialized, .enabled(if: LiveServer.port != nil))
struct LiveTests {
    let store = InMemoryHostKeyStore()
    let peer = Endpoint(host: "127.0.0.1", port: LiveServer.port ?? 0)

    private func request(_ prompts: Prompts = Prompts()) -> ConnectionRequest {
        ConnectionRequest(
            options: SessionOptions(displays: .virtual([VirtualDisplayRequest(pointSize: PixelSize(width: 1600, height: 1000), scale: 1)])),
            transport: DirectTransportProvider(peer: peer), prompts: prompts
        )
    }

    private func failure(_ prompts: Prompts) async -> ConnectionFailure? {
        do throws(ConnectionFailure) {
            await (try RdpBackend(certificates: store).connect(request(prompts))).disconnect()
            return nil
        } catch { return error }
    }

    @Test(arguments: BackendConformance.allChecks)
    func conformance(check: BackendConformance.Check) async throws {
        let peer = peer
        let suite = BackendConformance(backend: RdpBackend(certificates: store)) {
            ConnectionRequest(transport: DirectTransportProvider(peer: peer), prompts: Prompts())
        }
        try await suite.run(check)
    }

    @Test func remembersTheApprovedCertificate() async throws {
        let first = Prompts(), second = Prompts()
        #expect(await failure(first) == nil)
        #expect(first.hostKeyQuestions.map(\.status) == [.unknown])
        #expect(await failure(second) == nil)
        #expect(second.hostKeyQuestions.isEmpty)
    }

    @Test func aRefusedCertificateStops() async {
        #expect(await failure(Prompts(trusts: false)) == .hostKeyRejected(host: "127.0.0.1"))
        #expect(await store.knownKey(for: peer) == nil)
    }

    @Test func aChangedCertificateIsReportedAsChanged() async {
        await store.remember(KnownHostKey(algorithm: RdpBackend.certificateAlgorithm, keyData: Data(repeating: 7, count: 32), fingerprint: "starý"), for: peer)
        let prompts = Prompts(trusts: false)
        #expect(await failure(prompts) == .hostKeyRejected(host: "127.0.0.1"))
        #expect(prompts.hostKeyQuestions.map(\.status) == [.changed(previousFingerprint: "starý")])
    }

    @Test func aWrongPasswordAsksAgain() async {
        let prompts = Prompts(password: "špatné")
        #expect(await failure(prompts) == .cancelled)
        let attempts = prompts.asked.withLock { $0.compactMap { if case .credentials(let request) = $0 { request.attempt } else { nil } } }
        #expect(attempts == [1, 2])
    }

    @Test func showsTheRightPictureAndTakesInput() async throws {
        let session = try await RdpBackend(certificates: store).connect(request())
        let frames = session.frames(for: RdpCore.display)
        var picture: [UInt32] = []
        for _ in 0..<40 {
            guard let frame = await frames.next() else { break }
            picture = pixels(frame.surface)
            #expect(frame.pixelSize == PixelSize(width: 1600, height: 1000))
            if picture[360 * 1600 + 660] != 0xFF00_0000 { break }
        }
        // Červené okno hodin; komprese smí barvu trochu posunout.
        let red = picture[360 * 1600 + 660]
        #expect((0xB0...0xD0).contains(red >> 16 & 0xFF) && red & 0xFF < 0x40, "\(String(red, radix: 16))")
        for event: InputEvent in [
            .pointer(PointerEvent(display: RdpCore.display, position: PixelPoint(x: 800, y: 500), buttons: .primary, layoutGeneration: 1)),
            .text("ahoj"), .releaseAll,
        ] { session.input.send(event) }
        try await Task.sleep(for: .milliseconds(200))
        #expect(session.state == .connected)
        await session.disconnect()
    }

    @Test func releasesEverythingAfterwards() async throws {
        weak var core: RdpCore?
        do {
            let session = try await RdpBackend(certificates: store).connect(request())
            core = (session as? RdpSession)?.core
            #expect(core != nil)
            await session.disconnect()
        }
        for _ in 0..<100 where core != nil { try await Task.sleep(for: .milliseconds(50)) }
        #expect(core == nil)
    }
}

struct UnreachableTests {
    @Test func aClosedPortFailsWithoutAsking() async {
        let prompts = Prompts()
        let request = ConnectionRequest(
            transport: DirectTransportProvider(peer: Endpoint(host: "127.0.0.1", port: 1), connectTimeout: .seconds(2)), prompts: prompts
        )
        do throws(ConnectionFailure) {
            _ = try await RdpBackend(certificates: InMemoryHostKeyStore()).connect(request)
            Issue.record("připojení nemělo projít")
        } catch {
            if case .unreachable = error {} else { Issue.record("nečekaná chyba \(error)") }
        }
        #expect(prompts.asked.withLock { $0.isEmpty })
    }
}
