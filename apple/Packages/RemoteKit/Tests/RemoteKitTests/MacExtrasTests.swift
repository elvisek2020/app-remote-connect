import AppleScreenSharing
import Foundation
import RemoteDesktopCore
import RemoteDesktopSimulated
import RemoteDesktopTransport
import Synchronization
import Testing
@testable import RemoteKit

/// O jaký obraz si aplikace simulovanému Macu řekla.
private let pictureScales = Mutex<[ObjectIdentifier: [Double]]>([:])

extension SimulatedSession: @retroactive PictureScaling {
    public var canScalePicture: Bool { info.mode == .standard }
    public func setPictureScale(_ factor: Double) async { pictureScales.withLock { $0[ObjectIdentifier(self), default: []].append(factor) } }
}

/// Zakrytí obrazovky, soubory přes Sdílení obrazovky a menší obraz.
@MainActor
struct MacExtrasTests {
    private let base = SessionModelTests()
    private let folder: TemporaryFolder
    init() throws { folder = try TemporaryFolder() }

    private func isCurtained(_ backend: TestBackend) -> Bool? { backend.last?.capabilities.curtain.value?.isCurtained }

    // MARK: - Zakrytí

    @Test func theCurtainFollowsTheMac() async {
        let backend = TestBackend(), model = await base.connected(backend)
        #expect(model.curtain == .lowered)
        model.setCurtained(true)
        await base.wait("zakrytí") { model.curtain == .raised }
        #expect(isCurtained(backend) == true)
        model.setCurtained(false)
        await base.wait("zrušení") { model.curtain == .lowered }
        await model.close()
        #expect(model.curtain == .unavailable(UnavailableReason.sessionText))
    }

    /// Poslední stav zakrytí před koncem spojení. Odpojená relace už ho neukáže.
    private func lastCurtain(_ events: AsyncStream<SessionEvent>) async -> Bool? {
        var last: Bool?
        for await case .capabilitiesChanged(let capabilities) in events { last = capabilities.curtain.value?.isCurtained ?? last }
        return last
    }

    @Test func closingLowersTheCurtain() async throws {
        let backend = TestBackend(), model = await base.connected(backend)
        let events = try #require(backend.last).events()
        model.setCurtained(true)
        await base.wait("zakrytí") { model.curtain == .raised }
        await model.close()
        #expect(await lastCurtain(events) == false)
    }

    /// Konec aplikace na hlavní vlákno nečeká.
    @Test func quittingLowersTheCurtain() async throws {
        let backend = TestBackend(), model = await base.connected(backend)
        #expect(model.releaseCurtain() == nil)
        let events = try #require(backend.last).events()
        model.setCurtained(true)
        await base.wait("zakrytí") { model.curtain == .raised }
        let release = try #require(model.releaseCurtain())
        // Zavřená relace už v aplikaci není a zavírat se teprve začne. Podruhé se proto jen připojí k rozdělanému.
        #expect(model.releaseCurtain() == release)
        await Self.holdingMainThread(until: release)
        #expect(await lastCurtain(events) == false)
        await model.close()
    }

    /// Jako `willTerminate`: hlavní vlákno stojí, takže nic, co ho potřebuje, mezitím doběhnout nemůže.
    private static func holdingMainThread(until release: Task<Void, Never>) async {
        func wait() -> DispatchTimeoutResult {
            let isDone = DispatchSemaphore(value: 0)
            Task.detached {
                await release.value
                isDone.signal()
            }
            return isDone.wait(timeout: .now() + 2)
        }
        #expect(wait() == .success)
    }

    /// Zrušený přenos se ještě uklízí, zakrytí na něj ale nečeká.
    @Test func closingLowersTheCurtainBeforeTransfersEnd() async throws {
        let backend = TestBackend(), model = await base.connected(backend)
        let events = try #require(backend.last).events()
        model.setCurtained(true)
        await base.wait("zakrytí") { model.curtain == .raised }
        // Přenos, který zrušení neposlouchá.
        model.macFiles.transfers.add(.upload, name: "velký", target: "velký", total: nil) { _ in
            await withCheckedContinuation { done in DispatchQueue.global().asyncAfter(deadline: .now() + 3) { done.resume() } }
        }
        await base.wait("přenos") { model.macFiles.transfers.isActive }
        let start = ContinuousClock.now
        let closing = Task { await model.close() }
        #expect(await lastCurtain(events) == false)
        #expect(ContinuousClock.now - start < .milliseconds(800))
        await closing.value
    }

    /// Zamčená aplikace zakrytí nemění a po odemčení ho jde zrušit.
    @Test func lockingLeavesTheCurtainInReach() async {
        let model = await base.connected(TestBackend())
        model.setCurtained(true)
        await base.wait("zakrytí") { model.curtain == .raised }
        model.setInputBlocked(true)
        #expect(model.curtain == .raised)
        model.setInputBlocked(false)
        model.setCurtained(false)
        await base.wait("zrušení") { model.curtain == .lowered }
        await model.close()
    }

    /// Když se spojení ztratí a nevrátí, uživatel se dozví, že Mac může být pořád zakrytý.
    @Test func aLostSessionWarnsAboutTheCurtain() async {
        let backend = TestBackend(), model = await base.connected(backend)
        model.setCurtained(true)
        await base.wait("zakrytí") { model.curtain == .raised }
        backend.scenario.withLock { $0.failure = (.reachingHost, .unreachable(host: "mac.local", detail: "")) }
        backend.last?.simulateDisconnect(.connectionLost(detail: ""))
        await base.wait("konec pokusů") { if case .failed = model.phase { true } else { false } }
        #expect(model.notice?.contains("zakrytá") == true)
    }

    /// Uživatel relaci zavře při obnovování. Zakrytí už zrušit nejde, ale dozvědět se o něm musí.
    @Test func closingALostSessionStillWarns() async {
        let backend = TestBackend()
        let model = SessionModel(profile: base.profile, services: SessionServices(
            secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore(), makeBackend: { _ in backend }, reconnectDelays: [.seconds(60)]
        ))
        model.connect()
        await base.wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"))
        await base.wait("připojení") { model.phase == .connected }
        model.setCurtained(true)
        await base.wait("zakrytí") { model.curtain == .raised }
        #expect(model.curtainWarning == nil)
        backend.last?.simulateDisconnect(.connectionLost(detail: ""))
        await base.wait("výpadek") { model.phase == .reconnecting(attempt: 1) }
        #expect(model.curtainWarning?.contains("zakrytá") == true)
        await model.close()
        #expect(model.curtainWarning == nil)
    }

    @Test func windowsHaveNoCurtain() async {
        let model = base.model(TestBackend(), profile: ConnectionProfile(kind: .windows, host: "pc.local", username: "demo"))
        model.connect()
        await base.wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"))
        await base.wait("připojení") { model.phase == .connected }
        #expect(model.curtain == .unavailable(UnavailableReason.sessionText) && model.macFiles.obstacle != nil)
        await model.close()
    }

    // MARK: - Soubory

    @Test func filesGoToTheMacAndBack() async throws {
        let backend = TestBackend { $0.transferRate = 10_000_000 }, model = await base.connected(backend), files = model.macFiles
        #expect(files.obstacle == nil)
        files.send([try folder.write("Ahoj", "pozdrav.txt")], to: "/Users/demo/Desktop")
        await base.wait("odeslání") { files.transfers.items.last?.state == .finished }
        let back = try TemporaryFolder()
        try back.write("starý", "pozdrav.txt")
        files.fetch("/Users/demo/Desktop/pozdrav.txt", into: back.url)
        await base.wait("otázka") { files.transfers.conflict != nil }
        files.transfers.answer(.replace)
        await base.wait("stažení") { files.transfers.items.count == 2 && !files.transfers.isActive }
        #expect(back.names == ["pozdrav.txt"] && back.text("pozdrav.txt") == "Ahoj")
        files.fetch("/Users/demo/neni", into: back.url)
        await base.wait("chyba") { files.transfers.items.count == 3 && !files.transfers.isActive }
        guard case .failed = files.transfers.items[2].state else { Issue.record("\(files.transfers.items[2].state)"); return }
        #expect(back.names == ["pozdrav.txt"])
        await model.close()
        #expect(files.obstacle != nil)
    }

    /// Mac, který na nahrávání odpoví podle testu.
    private struct ScriptedMac: FileTransfer {
        typealias Steps = AsyncThrowingStream<TransferProgress, any Error>
        let answer: @Sendable (Steps.Continuation) -> Void
        let canBrowse = false
        func defaultUploadDirectory() async throws -> String { "~/Downloads" }
        func list(directory: String) async throws -> [RemoteFileEntry] { [] }
        func upload(from localFile: URL, toDirectory remoteDirectory: String) -> Steps { Steps { answer($0) } }
        func download(_ remotePath: String, to localFile: URL) -> Steps { Steps { $0.finish(throwing: NativeFileTransferError.noAnswer) } }
    }

    private func send(_ answer: @escaping @Sendable (ScriptedMac.Steps.Continuation) -> Void) throws -> MacFiles {
        let files = MacFiles()
        files.update(.available(ScriptedMac(answer: answer)))
        files.send([try folder.write("film", "film.mov")], to: MacFiles.standardFolder)
        return files
    }

    @Test(arguments: [("film 2.mov", "film 2.mov"), ("film.mov", nil)]) func theNameOnTheMacIsShown(saved: String, shown: String?) async throws {
        let files = try send {
            $0.yield(TransferProgress(bytesTransferred: 4, totalBytes: 4))
            $0.yield(TransferProgress(bytesTransferred: 4, totalBytes: 4, savedName: saved))
            $0.finish()
        }
        await base.wait("odeslání") { !files.transfers.isActive }
        #expect(files.transfers.items.map(\.state) == [.finished] && files.transfers.items[0].savedName == shown && files.transfers.items[0].warning == nil)
    }

    /// Mac si nechá, co přišlo, pod skutečným jménem. Aplikace proto nesmí tvrdit, že po zrušeném nahrání nic nezbylo.
    @Test func aCanceledUploadWarnsAboutTheRest() async throws {
        let files = try send { $0.yield(TransferProgress(bytesTransferred: 2, totalBytes: 4)) }
        await base.wait("začátek") { files.transfers.items[0].done == 2 }
        files.transfers.cancelAll()
        await base.wait("zrušení") { !files.transfers.isActive }
        #expect(files.transfers.items[0].state == .canceled && files.transfers.items[0].warning?.contains("film.mov") == true)
    }

    /// Opakovaný přenos by vedle neúplného souboru uložil další. Co se ještě nezačalo posílat, se zopakovat smí.
    @Test(arguments: [2, 0]) func onlyAnUploadThatDidNotStartIsRepeated(sent: UInt64) async throws {
        let attempts = Mutex(0)
        let files = try send {
            $0.yield(TransferProgress(bytesTransferred: sent, totalBytes: 4))
            if attempts.withLock({ $0 += 1; return $0 }) == 1 { $0.finish(throwing: NativeFileTransferError.sessionEnded) } else { $0.finish() }
        }
        await base.wait("výpadek") { files.transfers.items[0].state != .running && attempts.withLock { $0 } == 1 }
        #expect((files.transfers.items[0].state == .waiting) == (sent == 0) && (files.transfers.items[0].warning == nil) == (sent == 0))
        files.transfers.resume()
        await base.wait("konec") { !files.transfers.isActive }
        #expect(attempts.withLock { $0 } == (sent == 0 ? 2 : 1))
        // Uživatel ho zopakovat může.
        if sent > 0 { files.transfers.retry(files.transfers.items[0].id) }
        await base.wait("opakování") { files.transfers.items[0].state == .finished }
        #expect(files.transfers.items[0].warning == nil)
    }

    @Test func aRefusedUploadLeavesNothing() async throws {
        let files = try send {
            $0.yield(TransferProgress(bytesTransferred: 4, totalBytes: 4))
            $0.finish(throwing: NativeFileTransferError.refused(directory: "~/Downloads", status: 5))
        }
        await base.wait("odmítnutí") { !files.transfers.isActive }
        guard case .failed = files.transfers.items[0].state else { Issue.record("\(files.transfers.items[0].state)"); return }
        #expect(files.transfers.items[0].warning == nil)
    }

    @Test(arguments: ["", "Downloads", "~jana/x", "/a\u{202E}b"]) func wrongFoldersAreRefused(_ path: String) { #expect(MacFiles.problem(folder: path) != nil) }
    @Test(arguments: ["~", "~/Downloads", "/Users/Shared", "/"]) func usualFoldersAreFine(_ path: String) { #expect(MacFiles.problem(folder: path) == nil) }
    @Test(arguments: ["", "/", "~/a.txt", "a.txt"]) func aFileNeedsItsWholePath(_ path: String) { #expect(MacFiles.problem(file: path) != nil) }

    // MARK: - Menší obraz

    @Test func aSmallerPictureIsRememberedForTheConnection() async throws {
        let backend = TestBackend(), kept = Mutex<[Bool]>([])
        let services = SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore(), makeBackend: { _ in backend })
            .choosingPicture(wantsSmaller: { _ in kept.withLock { $0.last ?? false } }, keep: { _, isSmaller in kept.withLock { $0.append(isSmaller) } })
        let model = SessionModel(profile: base.profile, services: services)
        #expect(!model.usesSmallerPicture && !model.canUseSmallerPicture)
        model.connect()
        await base.wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"))
        await base.wait("připojení") { model.phase == .connected }
        #expect(model.canUseSmallerPicture)
        model.setSmallerPicture(true)
        let session = ObjectIdentifier(try #require(backend.last))
        await base.wait("žádost") { pictureScales.withLock { $0[session] } == [0.5] }
        model.setSmallerPicture(false)
        await base.wait("zpátky") { pictureScales.withLock { $0[session] } == [0.5, 1] }
        #expect(kept.withLock { $0 } == [true, false])
        await model.close()
        // Rychlé připojení se nikde nepamatuje.
        kept.withLock { $0 = [true] }
        #expect(SessionModel(profile: base.profile, services: services).usesSmallerPicture)
        #expect(!SessionModel(profile: base.profile, services: services.temporary()).usesSmallerPicture)
    }
}
