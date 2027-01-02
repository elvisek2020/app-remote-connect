import AppleScreenSharing
import Foundation
import Observation
import RemoteDesktopCore
import Synchronization

/// Soubory přes Sdílení obrazovky. Mac je umí jen přijmout do složky a poslat podle cesty, vypsat složku neumí.
@MainActor
@Observable
public final class MacFiles {
    public let transfers = Transfers()
    public var notice: String?
    /// Co uživatel napsal: kam se na Macu ukládá a co se z něj stahuje. Patří sem, aby to přežilo přepnutí záložky.
    public var folder = MacFiles.standardFolder
    public var path = ""
    /// Proč teď přenášet nejde. Nil, když jde.
    public private(set) var obstacle: String? = UnavailableReason.sessionText
    private var server: (any FileTransfer)?

    /// Kam se posílá, dokud uživatel nenapíše jinou složku. Mac vlnovku zná.
    public static let standardFolder = "~/Downloads"

    func update(_ capability: Capability<any FileTransfer>?) {
        server = capability?.value
        obstacle = capability.map { $0.unavailableReason?.text } ?? UnavailableReason.sessionText
        if server == nil { transfers.pause() } else { transfers.resume() }
    }

    /// Další otevření začne s prázdným formulářem.
    public func clearForm() { (folder, path) = (Self.standardFolder, "") }

    /// Proč se nedá použít složka na Macu. Nil, když je v pořádku.
    public static func problem(folder: String) -> String? {
        folder == "~" || folder.hasPrefix("~/") || folder.hasPrefix("/") ? plainProblem(folder) : "Napiš celou cestu, třeba \(standardFolder) nebo /Users/Shared."
    }

    /// Proč se nedá použít cesta k souboru na Macu.
    public static func problem(file: String) -> String? {
        guard file.hasPrefix("/"), file != "/" else { return "Napiš celou cestu od lomítka. Ve Finderu ji zkopíruješ klávesami ⌥⌘C." }
        return plainProblem(file)
    }

    private static func plainProblem(_ path: String) -> String? { path.utf8.count > 1000 || path.unicodeScalars.contains(where: \.isDeceptive) ? "Cesta je moc dlouhá nebo v ní jsou znaky, které nejsou vidět." : nil }

    /// Pošle soubory i celé složky. Když tam něco stejného jména je, Mac nové sám přejmenuje.
    public func send(_ urls: [URL], to folder: String) {
        if let problem = Self.problem(folder: folder) {
            notice = problem
            return
        }
        for source in urls.map(ScopedFile.init) {
            let name = source.url.lastPathComponent, target = RemotePath.joined(folder, name) + "\n\(UUID())"
            transfers.add(.upload, name: name, target: target, total: nil) { [weak self] progress in
                guard let server = await self?.server else { throw FileError.connectionLost }
                let sent = Mutex<UInt64>(0)
                do {
                    let saved = try await Self.follow(server.upload(from: source.url, toDirectory: folder)) { done, total in
                        sent.withLock { $0 = done }
                        progress(done, total)
                    }
                    if let saved, !saved.isEmpty, saved != name { await self?.transfers.saved(as: saved, target: target) }
                } catch {
                    let reason = Self.translated(error)
                    // Kam účet nesmí zapisovat, tam Mac nic neuložil.
                    if case .refused? = error as? NativeFileTransferError { throw reason }
                    guard sent.withLock({ $0 }) > 0 else { throw reason }
                    // Dočasné jméno Mac nenabízí. Opakovaný přenos by uložil vedle, pod jiným jménem.
                    throw Transfers.Remnant(reason: reason, warning: "Na Macu může zůstat neúplná kopie „\(FileNames.shown(name))“, smaž ji.", canRepeat: false)
                }
            }
        }
    }

    /// Stáhne soubor nebo složku podle cesty na Macu.
    public func fetch(_ path: String, into folder: URL) {
        if let problem = Self.problem(file: path) {
            notice = problem
            return
        }
        let place = ScopedFile(folder)
        transfers.prepare { [weak self] in
            guard let self else { return }
            do {
                guard let name = FileNames.local(RemotePath.name(path)) else { throw FileError.unusableName(FileNames.shown(path)) }
                let found = try await transfers.destination(for: name, in: Transfers.Batch(0), target: { FilesModel.target($0, in: place.url) }) { FilesModel.occupant($0, in: place.url) }
                guard let found else { return }
                let temporary = FileNames.temporary()
                transfers.add(.download, name: found.name, target: FilesModel.target(found.name, in: place.url), total: nil) { [weak self] progress in
                    guard let server = await self?.server else { throw FileError.connectionLost }
                    try await FileCopy.save(into: place, as: found.name, replacing: found.replaces, temporary: temporary) {
                        do { _ = try await Self.follow(server.download(path, to: $0), progress) } catch { throw Self.translated(error) }
                    }
                }
            } catch {
                notice = FileError(local: error).errorDescription
            }
        }
    }

    /// - Returns: Jméno, pod kterým Mac soubor uložil, když ho řekl.
    private nonisolated static func follow(_ steps: AsyncThrowingStream<TransferProgress, any Error>, _ progress: FileCopy.Progress) async throws -> String? {
        var saved: String?
        for try await step in steps {
            progress(step.bytesTransferred, step.totalBytes)
            saved = step.savedName ?? saved
        }
        // Zrušený odběr skončí bez chyby.
        try Task.checkCancellation()
        return saved
    }

    private nonisolated static func translated(_ error: any Error) -> any Error { (error as? NativeFileTransferError).map { FileError($0) } ?? error }

    func close() async { await transfers.close(within: .seconds(1)) }
}
