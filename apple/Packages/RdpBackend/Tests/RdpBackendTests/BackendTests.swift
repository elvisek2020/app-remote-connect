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

    /// Stejné rozložení čeká knihovna (rdp/core/src/lib.rs).
    @Test func optionsMatchTheLibrary() {
        #expect(MemoryLayout<RdpOptions>.size == 72 && MemoryLayout<RdpStatistics>.size == 24)
        #expect(MemoryLayout<RdpOptions>.offset(of: \.graphics) == 56 && MemoryLayout<RdpOptions>.offset(of: \.shared_folder) == 64)
        #expect(RdpGraphics.allCases.map(\.code) == [0, 1, 2])
        let backend = RdpBackend(certificates: InMemoryHostKeyStore())
        #expect(backend.graphics == .classic && backend.sharedFolder == nil)
    }

    @Test func measurements() {
        #expect(RdpMeasurement(RdpStatistics()) == RdpMeasurement())
        let known = RdpMeasurement(RdpStatistics(received_bytes: 7, frames: 2, encoding: UInt32(RDP_ENCODING_H264), folder: UInt32(RDP_FOLDER_SHARED)))
        #expect(known.receivedBytes == 7 && known.encoding == .h264 && known.folder == .shared)
        let other = RdpMeasurement(RdpStatistics(received_bytes: 0, frames: 0, encoding: 99, folder: UInt32(RDP_FOLDER_FAILED)))
        #expect(other.encoding == nil && other.folder == .failed)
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
    /// Vlastní server z testing/rdp/server, který umí i grafický kanál s H.264 a sdílenou složku.
    static let ownPort = environment["RDP_TEST_PORT_DESKTOP"].flatMap(UInt16.init)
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

    @Test(arguments: RdpGraphics.allCases) func showsTheRightPictureAndTakesInput(graphics: RdpGraphics) async throws {
        var backend = RdpBackend(certificates: store)
        backend.graphics = graphics
        let session = try await backend.connect(request())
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
        let measured = try #require(session as? any RdpMeasuring)
        #expect(measured.measurement.receivedBytes > 1000 && measured.measurement.folder == .undecided)
        // FreeRDP si v grafickém kanálu kodek vybírá samo.
        #expect(graphics == .classic ? measured.measurement.encoding == .classic : [.pipeline, .h264].contains(measured.measurement.encoding))
        await session.disconnect()
        #expect(measured.measurement.receivedBytes > 1000)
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

/// Zastupuje přístup ke složce.
private final class Access: Sendable {}

@Suite(.serialized, .enabled(if: LiveServer.ownPort != nil))
struct OwnServerTests {
    private func connect(_ graphics: RdpGraphics, folder: RdpSharedFolder? = nil) async throws -> any RdpMeasuring {
        var backend = RdpBackend(certificates: InMemoryHostKeyStore())
        (backend.graphics, backend.sharedFolder) = (graphics, folder)
        let peer = Endpoint(host: "127.0.0.1", port: LiveServer.ownPort ?? 0)
        // Zkušební server obslouží jedno spojení a další hned zavře, dokud nedoběhne konec předchozího.
        for _ in 0..<100 {
            do {
                let session = try await backend.connect(ConnectionRequest(transport: DirectTransportProvider(peer: peer), prompts: Prompts()))
                return try #require(session as? any RdpMeasuring)
            } catch ConnectionFailure.unreachable {}
            try await Task.sleep(for: .milliseconds(100))
        }
        throw ConnectionFailure.unreachable(host: peer.host, detail: "server je pořád obsazený")
    }

    private func wait(_ condition: () -> Bool) async throws {
        for _ in 0..<100 where !condition() { try await Task.sleep(for: .milliseconds(100)) }
    }

    @Test(arguments: [(RdpGraphics.classic, RdpMeasurement.Encoding.classic), (.pipeline, .pipeline), (.h264, .h264)])
    func usesTheChosenPicture(graphics: RdpGraphics, encoding: RdpMeasurement.Encoding) async throws {
        let session = try await connect(graphics)
        // Kodeky se v grafickém kanálu střídají, stačí, že se žádaný objevil.
        var seen: Set<RdpMeasurement.Encoding> = []
        try await wait {
            if let encoding = session.measurement.encoding { seen.insert(encoding) }
            return seen.contains(encoding)
        }
        #expect(seen.contains(encoding))
        await session.disconnect()
    }

    /// Server ze složky přečte ahoj.txt a jeden soubor do ní uloží, viz testing/rdp/server/src/disk.rs.
    @Test func sharesOnlyTheFolderAndLetsItGo() async throws {
        let folder = FileManager.default.temporaryDirectory.appending(path: "rdp-\(UUID().uuidString)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        try Data("dobrý den".utf8).write(to: folder.appending(path: "ahoj.txt"))
        weak var held: Access?
        var shared: RdpSharedFolder? = {
            let access = Access()
            held = access
            return RdpSharedFolder(path: folder.path(percentEncoded: false), access: access)
        }()
        let session = try await connect(.classic, folder: shared)
        shared = nil
        try await wait { session.measurement.folder != .undecided }
        #expect(session.measurement.folder == .shared && held != nil)
        try await wait { (try? FileManager.default.contentsOfDirectory(atPath: folder.path).count) == 2 }
        #expect(try FileManager.default.contentsOfDirectory(atPath: folder.path).count == 2)
        await session.disconnect()
        try await wait { held == nil }
        #expect(held == nil)
    }

    /// Server pošle klienta jinam, viz testing/rdp/server/src/main.rs. Aplikace za ním nejde a řekne kam.
    @Test func aRedirectionEndsTheSession() async throws {
        let session = try await connect(.classic)
        try await wait { session.capabilities.clipboard.isAvailable }
        try await session.capabilities.clipboard.value?.sendToRemote([ClipboardItem(text: "presmeruj jinam.example 127.0.0.9")])
        try await wait { session.state.isDisconnected }
        guard case .disconnected(.protocolViolation(let detail)) = session.state else { Issue.record("\(session.state)"); return }
        #expect(RdpBackend.isRedirection(detail) && detail.contains("jinam.example"))
    }

    @Test func aMissingFolderDoesNotStopTheSession() async throws {
        let session = try await connect(.classic, folder: RdpSharedFolder(path: "/neni/\(UUID().uuidString)", access: 0))
        try await wait { session.measurement.folder != .undecided }
        #expect(session.measurement.folder == .failed && session.state == .connected)
        await session.disconnect()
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
