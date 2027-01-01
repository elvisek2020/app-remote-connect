import Foundation
import RdpBackend
import RemoteDesktopCore
import RemoteDesktopSimulated
import RemoteDesktopTransport
import Synchronization
import Testing
@testable import RemoteKit

/// Co simulovaná relace o sobě řekne. Bez záznamu se chová jako relace, která nic neměří.
private let measurements = Mutex<[ObjectIdentifier: RdpMeasurement]>([:])

extension SimulatedSession: @retroactive RdpMeasuring {
    public var measurement: RdpMeasurement { measurements.withLock { $0[ObjectIdentifier(self)] } ?? RdpMeasurement() }
}

/// Obraz, sdílená složka a měření.
@MainActor
struct WindowsExtrasTests {
    private let base = SessionModelTests()
    private let folder: TemporaryFolder
    private let defaults: UserDefaults
    private let profile = ConnectionProfile(kind: .windows, host: "pc.local", username: "demo")

    init() throws {
        folder = try TemporaryFolder()
        let name = "remoteapps-\(UUID().uuidString)"
        defaults = try #require(UserDefaults(suiteName: name))
        defaults.removePersistentDomain(forName: name)
    }

    private func model(_ backend: TestBackend, picture: WindowsPicture = .classic, folders: SharedFolders? = nil, isTemporary: Bool = false) -> SessionModel {
        let services = SessionServices(
            secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore(), makeBackend: { _ in backend }, reconnectDelays: [.milliseconds(5), .milliseconds(5)]
        ).choosingWindows(picture: { picture }, folder: { folders?.folder(of: $0) }, renew: { folders?.set($1, for: $0) })
        return SessionModel(profile: profile, services: isTemporary ? services.temporary() : services)
    }

    private func connect(_ model: SessionModel) async {
        model.connect()
        await base.wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"))
        await base.wait("připojení") { model.phase == .connected }
    }

    // MARK: - Uložená volba

    @Test func theFolderBelongsToOneConnectionAndServer() throws {
        let folders = SharedFolders(defaults), shared = try SharedFolder(folder.url)
        #expect(shared.name == folder.url.lastPathComponent)
        folders.set(shared, for: profile)
        #expect(SharedFolders(defaults).folder(of: profile) == shared)
        #expect(folders.folder(of: ConnectionProfile(kind: .windows, host: "pc.local", username: "demo")) == nil)

        // Jméno a zařazení na věci nic nemění, jiná adresa, port a druh ano. Ty může změnit i import nebo jiné zařízení.
        var changed = profile
        (changed.name, changed.username) = ("Práce", "jana")
        #expect(folders.folder(of: changed) == shared)
        changed.host = "jiny.local"
        #expect(folders.folder(of: changed) == nil)
        changed = profile
        changed.port = 3390
        #expect(folders.folder(of: changed) == nil)
        changed = profile
        changed.kind = .ssh
        #expect(folders.folder(of: changed) == nil)
        folders.set(shared, for: changed)
        #expect(folders.folder(of: profile) == nil)
    }

    @Test func aDeletedConnectionLosesItsFolder() throws {
        let folders = SharedFolders(defaults), other = ConnectionProfile(kind: .windows, host: "druhy.local", username: "demo")
        for profile in [profile, other] { folders.set(try SharedFolder(folder.url), for: profile) }
        folders.keep(only: [other])
        #expect(folders.folder(of: profile) == nil && folders.folder(of: other) != nil)
    }

    @Test func aFolderIsNotInTheExport() throws {
        SharedFolders(defaults).set(try SharedFolder(folder.url), for: profile)
        let text = String(decoding: try JSONEncoder().encode(profile), as: UTF8.self)
        #expect(!text.contains(folder.url.lastPathComponent))
    }

    // MARK: - Připojení

    @Test func theBackendGetsTheChoices() async throws {
        let folders = SharedFolders(defaults)
        folders.set(try SharedFolder(folder.url), for: profile)
        let backend = await model(TestBackend(), picture: .h264, folders: folders).configured(RdpBackend(certificates: InMemoryHostKeyStore()))
        #expect(backend.graphics == .h264)
        #expect(backend.sharedFolder.map { URL(filePath: $0.path).resolvingSymlinksInPath().path } == folder.url.resolvingSymlinksInPath().path)
        // Rychlé připojení není uložené, takže nic sdílet nemůže.
        let quick = await model(TestBackend(), picture: .pipeline, folders: folders, isTemporary: true).configured(RdpBackend(certificates: InMemoryHostKeyStore()))
        #expect(quick.graphics == .pipeline && quick.sharedFolder == nil)
    }

    @Test func aMissingFolderIsNotOffered() async throws {
        let folders = SharedFolders(defaults), place = folder.url.appending(path: "pryč", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
        folders.set(try SharedFolder(place), for: profile)
        try FileManager.default.removeItem(at: place)
        let backend = await model(TestBackend(), folders: folders).configured(RdpBackend(certificates: InMemoryHostKeyStore()))
        #expect(backend.sharedFolder == nil)
    }

    /// Uživatel sdílení vypnul, zatímco se čekalo na pomalý disk.
    @Test func aFolderTurnedOffMeanwhileIsNotShared() async throws {
        let shared = try SharedFolder(folder.url), reads = Mutex(0), renewals = Mutex(0)
        let services = SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore()).choosingWindows(
            picture: { .classic }, folder: { _ in reads.withLock { $0 += 1; return $0 } == 1 ? shared : nil }, renew: { _, _ in renewals.withLock { $0 += 1 } }
        )
        let backend = await SessionModel(profile: profile, services: services).configured(RdpBackend(certificates: InMemoryHostKeyStore()))
        #expect(backend.sharedFolder == nil && renewals.withLock { $0 } == 0 && reads.withLock { $0 } > 1)
    }

    private nonisolated static let redirection = "Server připojení předává jinému počítači (jinam.example:3389). Heslo mu aplikace neposlala."

    /// Celé vysvětlení je vidět hned, ne až v podrobnostech pod radou, která k němu nesedí.
    @Test func aRedirectionIsExplained() {
        let failure = ConnectionFailure.protocolViolation(detail: Self.redirection), reason = DisconnectReason.protocolViolation(detail: Self.redirection)
        #expect(failure.advice(for: .windows) == Self.redirection && failure.detail == nil && failure.title(for: .windows) == reason.title(for: .windows))
        #expect(reason.redirection == Self.redirection && reason.detail == nil && !reason.isRecoverable)
        let other = ConnectionFailure.protocolViolation(detail: "obraz")
        #expect(other.detail == "obraz" && other.redirection == nil && other.title(for: .windows) != failure.title(for: .windows))
    }

    /// Po selhání novějšího obrazu uživatel ví, co přepnout. U běžného ani u serveru, který posílá jinam, by rada k ničemu nebyla.
    @Test(arguments: [(WindowsPicture.h264, "obraz", true), (.classic, "obraz", false), (.h264, redirection, false)])
    func aBrokenPictureHasAdvice(picture: WindowsPicture, detail: String, isAdvised: Bool) async {
        let backend = TestBackend(), model = model(backend, picture: picture)
        _ = await model.configured(RdpBackend(certificates: InMemoryHostKeyStore()))
        await connect(model)
        backend.last?.simulateDisconnect(.protocolViolation(detail: detail))
        await base.wait("konec") { if case .ended = model.phase { true } else { false } }
        #expect((model.notice?.contains("Běžný") == true) == isAdvised)
        await model.close()
    }

    // MARK: - Měření

    private func counters(_ connection: Int, _ frames: UInt64, _ bytes: UInt64, encoding: String? = "H.264") -> PictureCounters {
        PictureCounters(source: .init(connection: connection, display: DisplayID(1)), frames: frames, receivedBytes: bytes, encoding: encoding, size: PixelSize(width: 1600, height: 1000))
    }

    /// Pevné mezery ze systému se v testu hůř čtou.
    private func read(_ meter: inout PictureMeter, _ counters: PictureCounters, _ time: ContinuousClock.Instant) -> String? {
        meter.read(counters, at: time)?.replacingOccurrences(of: "\u{A0}", with: " ").replacingOccurrences(of: "\u{202F}", with: " ")
    }

    @Test func theMeterCountsPerSecond() {
        var meter = PictureMeter()
        let start = ContinuousClock.now
        #expect(read(&meter, counters(1, 100, 1_000_000), start) == nil)
        #expect(read(&meter, counters(1, 150, 5_000_000), start + .seconds(2)) == "25 sn./s · 2 MB/s · celkem 5 MB · H.264 · 1600 × 1000")
        #expect(read(&meter, counters(1, 150, 5_000_000, encoding: nil), start + .seconds(3)) == "0 sn./s · 0 kB/s · celkem 5 MB · 1600 × 1000")
        // Nové spojení počítá snímky od nuly, data dál.
        #expect(read(&meter, counters(2, 3, 6_000_000), start + .seconds(4))?.hasPrefix("1 MB/s · celkem 6 MB") == true)
        #expect(read(&meter, counters(2, 13, 6_000_000), start + .seconds(5))?.hasPrefix("10 sn./s") == true)
    }

    @Test func receivedDataSurviveAReconnect() async throws {
        let backend = TestBackend(), model = model(backend)
        #expect(await model.pictureCounters() == nil)
        await connect(model)
        let first = try #require(backend.last)
        measurements.withLock { $0[ObjectIdentifier(first)] = { var it = RdpMeasurement(); (it.receivedBytes, it.encoding) = (500, .pipeline); return it }() }
        let before = try #require(await model.pictureCounters())
        #expect(before.receivedBytes == 500 && before.encoding == "grafický kanál" && before.frames > 0 && !before.size.isEmpty)
        first.simulateDisconnect(.connectionLost(detail: ""))
        await base.wait("obnovení") { model.phase == .connected && backend.last !== first }
        let second = try #require(backend.last)
        measurements.withLock { $0[ObjectIdentifier(second)] = { var it = RdpMeasurement(); it.receivedBytes = 20; return it }() }
        let after = try #require(await model.pictureCounters())
        #expect(after.receivedBytes == 520 && after.source != before.source)
        await model.close()
        #expect(await model.pictureCounters() == nil)
        // Nové připojení uživatelem začíná od nuly.
        await connect(model)
        #expect(await model.pictureCounters()?.receivedBytes == 0)
        await model.close()
    }

    /// Spojení k Macu se počítá cestou, i když jde tunelem nebo přes UDP.
    @Test func theTransportCountsWhatArrives() async throws {
        let received = ByteCounter(), transport = MeteredTransport(base: FakeTransport(), received: received)
        #expect(transport.peer.host == "mac.local" && !transport.isTunnelled && transport.supportsDatagrams)
        let stream = try await transport.openStream(port: 5900)
        try await stream.write(Data(count: 99))
        #expect(try await stream.read(upTo: 10) == Data(count: 7))
        #expect(stream.isMetered == true && received.value == 7)
        let channel = try await transport.openDatagramChannel(DatagramOptions(remotePort: 5901)), seen = Mutex(0)
        channel.start(onReceive: { datagram in seen.withLock { $0 += datagram.payload.count } }, onClose: { _ in })
        #expect(channel.localPort == 1234 && seen.withLock { $0 } == 30 && received.value == 37)
    }
}

private struct FakeTransport: TransportProvider {
    let peer = Endpoint(host: "mac.local", port: 5900)
    let isTunnelled = false, supportsDatagrams = true
    func openStream(port: UInt16) async throws -> any ByteStream { Stream() }
    func openDatagramChannel(_ options: DatagramOptions) async throws -> any DatagramChannel { Channel() }

    private struct Stream: ByteStream {
        func read(upTo maxLength: Int) async throws -> Data? { Data(count: 7) }
        func write(_ data: Data) async throws {}
        func close() async {}
        var isMetered: Bool? { true }
    }

    private struct Channel: DatagramChannel {
        let localPort: UInt16 = 1234
        func start(onReceive: @escaping @Sendable (Datagram) -> Void, onClose: @escaping @Sendable (TransportError?) -> Void) {
            for size in [10, 20] { onReceive(Datagram(payload: Data(count: size), receivedAt: .now)) }
        }
        func send(_ payload: Data) {}
        func close() {}
    }
}
