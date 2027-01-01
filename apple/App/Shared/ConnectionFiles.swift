import RemoteKit
import SwiftUI
import UniformTypeIdentifiers

extension UTType {
    /// Zašifrovaný soubor s připojeními, popsaný v project.yml.
    nonisolated static let remoteAppsExport = UTType(exportedAs: "cz.elvisek.remoteapps.export")
}

/// Soubor s připojeními k otevření. Obsah je pořád zašifrovaný.
struct OpenedFile: Identifiable, Sendable {
    let id = UUID()
    let name: String
    let data: Data

    /// Načte soubor a zkontroluje, co jde bez hesla.
    @concurrent
    nonisolated static func read(_ url: URL) async throws -> OpenedFile {
        let isScoped = url.startAccessingSecurityScopedResource()
        defer { if isScoped { url.stopAccessingSecurityScopedResource() } }
        // O bajt víc, než je povoleno: omylem vybraný velký soubor se pozná a celý se nečte.
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        let data = try handle.read(upToCount: ArchiveFile.largest + 1) ?? Data()
        // Co přijde přes AirDrop, to systém uloží do aplikace. Kopie tu nemá zůstat.
        if url.deletingLastPathComponent().standardizedFileURL == URL.documentsDirectory.appending(path: "Inbox").standardizedFileURL {
            try? FileManager.default.removeItem(at: url)
        }
        _ = try ArchiveFile(data)
        return OpenedFile(name: url.lastPathComponent, data: data)
    }
}

/// Zašifrovaný export pro systémové okno, které ho uloží.
nonisolated struct ExportDocument: FileDocument {
    static let readableContentTypes = [UTType.remoteAppsExport]
    let data: Data

    init(data: Data) { self.data = data }
    init(configuration: ReadConfiguration) throws { data = configuration.file.regularFileContents ?? Data() }
    func fileWrapper(configuration: WriteConfiguration) -> FileWrapper { FileWrapper(regularFileWithContents: data) }
}
