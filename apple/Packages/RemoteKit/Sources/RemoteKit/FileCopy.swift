import Foundation
import Synchronization

/// Přístup k souboru nebo složce, kterou uživatel vybral v okně systému. Platí, dokud na něj někdo drží odkaz.
public final class ScopedFile: Sendable {
    public let url: URL
    private let isScoped: Bool

    public init(_ url: URL) {
        self.url = url
        isScoped = url.startAccessingSecurityScopedResource()
    }

    deinit { if isScoped { url.stopAccessingSecurityScopedResource() } }
}

/// Jeden přenos. Píše se vždycky do dočasného souboru vedle cíle, takže pod skutečným jménem není nikdy půlka.
enum FileCopy {
    typealias Progress = @Sendable (_ done: UInt64, _ total: UInt64?) -> Void

    /// Nahraje soubor na server.
    ///
    /// - Parameter temporary: Jméno dočasného souboru. Nový pokus dostane stejné, takže přepíše zbytek po přerušeném.
    @concurrent
    static func upload(_ source: ScopedFile, to target: String, replacing: Bool, temporary: String, server: any FileServer, progress: @escaping Progress) async throws {
        let local = try describe(source.url)
        var target = target, permissions = local.permissions
        if replacing, let old = try await existing(target, temporary, server) {
            guard old.kind == .file else { throw FileError.notAFile(old.shownName) }
            // Odkaz zůstane odkazem a soubor nedostane širší práva, než měl.
            target = try await server.resolve(target)
            permissions = old.permissions ?? permissions
        }
        let unfinished = RemotePath.joined(RemotePath.parent(target) ?? "/", temporary)
        let sent = Mutex<UInt64>(0)
        do {
            try await server.send(source.url, to: unfinished, permissions: permissions) { bytes in
                sent.withLock { $0 = bytes }
                progress(bytes, local.size)
            }
            guard let arrived = try await server.file(at: unfinished, followsLink: false), arrived.size == nil || arrived.size == sent.withLock({ $0 }) else { throw FileError.incomplete }
            try Task.checkCancellation()
            // Server by jinak řekl jen to, že nechce.
            if !replacing, try await server.file(at: target, followsLink: false) != nil { throw FileError.exists(FileNames.shown(RemotePath.name(target))) }
            try await server.move(unfinished, to: target, replacing: replacing)
        } catch {
            // Uklidit je potřeba i po zrušení, kdy už by úloha další volání odmítla.
            await Task { try? await server.removeFile(unfinished) }.value
            throw error
        }
    }

    /// Soubor, který se má přepsat. Předchozí pokus mohl skončit zrovna, když byl odložený stranou, pak ho nejdřív vrátí na místo.
    private static func existing(_ target: String, _ temporary: String, _ server: any FileServer) async throws -> RemoteFile? {
        if let file = try await server.file(at: target, followsLink: true) { return file }
        let place = (try? await server.resolve(target)) ?? target, folder = RemotePath.parent(place) ?? "/"
        let aside = FileNames.aside(RemotePath.joined(folder, temporary))
        guard try await server.file(at: aside, followsLink: false) != nil else { return nil }
        do { try await server.move(aside, to: place, replacing: false) } catch { throw Transfers.Remnant(reason: error, warning: setAside(place, aside)) }
        return try await server.file(at: target, followsLink: true)
    }

    private static func setAside(_ path: String, _ aside: String) -> String {
        "Původní soubor „\(FileNames.shown(RemotePath.name(path)))“ může být na serveru schovaný pod názvem \(RemotePath.name(aside))."
    }

    /// Přepsání na serveru, který neumí vyměnit soubor naráz: starý ustoupí stranou a zmizí, až když je nový na místě.
    static func replaceInSteps(_ destination: String, with path: String, server: any FileServer) async throws {
        let aside = FileNames.aside(path)
        var isAside = true
        do {
            try await server.move(destination, to: aside, replacing: false)
        } catch {
            // Server to ještě mohl udělat, jen se to aplikace nedozvěděla.
            if error as? FileError == .connectionLost { throw Transfers.Remnant(reason: error, warning: setAside(destination, aside)) }
            // Mezitím ho mohl někdo smazat, pak není co odkládat.
            guard error is FileError, try await server.file(at: destination, followsLink: false) == nil else { throw error }
            isAside = false
        }
        do {
            try await server.move(path, to: destination, replacing: false)
        } catch {
            // Vrátit se musí i po zrušení.
            let isBack = await Task { (try? await server.move(aside, to: destination, replacing: false)) != nil }.value
            if isAside, !isBack { throw Transfers.Remnant(reason: error, warning: setAside(destination, aside)) }
            throw error
        }
        if isAside { await Task { try? await server.removeFile(aside) }.value }
    }

    /// Stáhne soubor ze serveru do složky v zařízení.
    @concurrent
    static func download(_ path: String, into folder: ScopedFile, as name: String, replacing: Bool, temporary: String, server: any FileServer, progress: @escaping Progress) async throws {
        guard let file = try await server.file(at: path, followsLink: true) else { throw FileError.missing }
        guard file.kind == .file else { throw FileError.notAFile(file.shownName) }
        let received = Mutex<UInt64>(0)
        try await save(into: folder, as: name, replacing: replacing, temporary: temporary) { unfinished in
            try await server.fetch(path, to: unfinished) { bytes in
                received.withLock { $0 = bytes }
                progress(bytes, file.size)
            }
            // Síťový disk umí část zápisu zahodit.
            let size = (try FileManager.default.attributesOfItem(atPath: unfinished.path)[.size] as? NSNumber)?.uint64Value
            guard size == received.withLock({ $0 }) else { throw FileError.incomplete }
        }
    }

    /// Nechá `fetch` zapsat dočasný soubor nebo složku a pak je přejmenuje na cíl.
    static func save(into folder: ScopedFile, as name: String, replacing: Bool, temporary: String, fetch: (URL) async throws -> Void) async throws {
        let target = try destination(name, in: folder.url), unfinished = folder.url.appending(path: temporary)
        do {
            try await fetch(unfinished)
            try Task.checkCancellation()
            markAsDownloaded(unfinished)
            if replacing {
                // Na rozdíl od FileManageru vymění soubor naráz a složku nepřepíše.
                let status = unfinished.withUnsafeFileSystemRepresentation { from in target.withUnsafeFileSystemRepresentation { to in from.flatMap { from in to.map { rename(from, $0) } } ?? -1 } }
                if status != 0 { throw FileError.other("Soubor „\(name)“ nejde přepsat. \(String(cString: strerror(errno)))") }
            } else {
                do {
                    try FileManager.default.moveItem(at: unfinished, to: target)
                } catch CocoaError.fileWriteFileExists {
                    throw FileError.exists(name)
                }
            }
        } catch {
            try? FileManager.default.removeItem(at: unfinished)
            throw error
        }
    }

    /// Cíl přímo ve vybrané složce. Jméno už prošlo kontrolou, tohle je druhá pojistka.
    static func destination(_ name: String, in folder: URL) throws -> URL {
        let target = folder.appending(path: name, directoryHint: .notDirectory)
        guard FileNames.isSingle(name), target.deletingLastPathComponent().standardizedFileURL.path == folder.standardizedFileURL.path else { throw FileError.unusableName(FileNames.shown(name)) }
        return target
    }

    /// Velikost a práva souboru v zařízení. Soubor, který je zatím jen na iCloudu, se při tom stáhne.
    private static func describe(_ url: URL) throws -> (size: UInt64?, permissions: UInt16) {
        var failure: NSError?
        NSFileCoordinator().coordinate(readingItemAt: url, options: .withoutChanges, error: &failure) { _ in }
        if let failure { throw failure }
        guard try url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile == true else { throw FileError.notAFile(FileNames.shown(url.lastPathComponent)) }
        let attributes = try FileManager.default.attributesOfItem(atPath: url.path)
        // Jako `sftp`: na server jde soubor se stejnými právy, vlastník ho přečíst i změnit smí vždycky.
        return ((attributes[.size] as? NSNumber)?.uint64Value, (attributes[.posixPermissions] as? NSNumber).map { $0.uint16Value & 0o777 | 0o600 } ?? 0o644)
    }

    /// Na Macu řekne systému, že je obsah z internetu, takže se před spuštěním zeptá.
    private static func markAsDownloaded(_ item: URL) {
        #if os(macOS)
        var values = URLResourceValues()
        values.quarantineProperties = [kLSQuarantineTypeKey as String: kLSQuarantineTypeOtherDownload as String, kLSQuarantineAgentNameKey as String: "RemoteApps"]
        // Od Macu může přijít i celá složka nebo aplikace.
        let inside = FileManager.default.enumerator(at: item, includingPropertiesForKeys: nil)?.allObjects as? [URL] ?? []
        for var url in [item] + inside { try? url.setResourceValues(values) }
        #endif
    }
}

/// Mazání na serveru.
enum FileRemoval {
    /// Hloubka, kterou ještě smazat jde. Server by jinak mohl složky vymýšlet donekonečna.
    static let deepest = 100

    /// Smaže položku. Složku, ve které něco je, jen když si to uživatel vyžádal. Odkazy maže, ale nikdy nenásleduje.
    static func remove(_ path: String, withContents: Bool, server: any FileServer, depth: Int = 0) async throws {
        try Task.checkCancellation()
        guard depth <= deepest else { throw FileError.tooDeep }
        // Výpis složky může odkaz vydávat za to, kam vede.
        guard let file = try await server.file(at: path, followsLink: false) else { return }
        guard file.kind == .folder else { return try await server.removeFile(path) }
        while withContents {
            let listing = try await server.list(path)
            for file in listing.files {
                if file.kind == .folder {
                    try await remove(file.path, withContents: true, server: server, depth: depth + 1)
                } else {
                    try Task.checkCancellation()
                    try await server.removeFile(file.path)
                }
            }
            if listing.isComplete || listing.files.isEmpty { break }
        }
        try await server.removeEmptyFolder(path)
    }
}
