import AppleScreenSharing
import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import SwiftSSH2

/// Soubor nebo složka na serveru.
public struct RemoteFile: Identifiable, Hashable, Sendable {
    public enum Kind: Hashable, Sendable {
        case file, folder, link
        /// Zařízení, roura a podobně. Přenést nejde.
        case other
    }

    /// Jméno přesně tak, jak ho poslal server. Ukazovat se má `shownName`.
    public var name: String
    public var path: String
    public var kind: Kind
    public var size: UInt64?
    public var modified: Date?
    /// Přístupová práva, jen spodních devět bitů.
    var permissions: UInt16?

    /// Po bajtech. Linux může mít vedle sebe dvě jména, která se liší jen zápisem diakritiky a pro Swift jsou stejná.
    public var id: Data { Self.id(of: path) }
    public static func id(of path: String) -> Data { Data(path.utf8) }
    public var shownName: String { FileNames.shown(name) }
    public var isHidden: Bool { name.utf8.first == UInt8(ascii: ".") }

    init(path: String, kind: Kind, size: UInt64? = nil, modified: Date? = nil, permissions: UInt16? = nil) {
        (self.path, self.kind, self.size, self.modified, self.permissions) = (path, kind, size, modified, permissions)
        name = RemotePath.name(path)
    }
}

/// Obsah složky.
struct FolderListing: Sendable {
    var files: [RemoteFile]
    /// Je to všechno. Obrovská složka se celá nečte.
    var isComplete = true
    /// Kolik položek má jméno, které by vedlo jinam, takže se neukazují.
    var unusableCount = 0
}

/// Co okno Soubory a přenosy potřebují od serveru. Chyby hlásí jako `FileError`.
protocol FileServer: Sendable {
    func home() async throws -> String
    /// Obsah složky v pořadí, v jakém ho poslal server, bez položek se jménem, které by vedlo jinam.
    func list(_ folder: String) async throws -> FolderListing
    /// Nil, když na cestě nic není.
    func file(at path: String, followsLink: Bool) async throws -> RemoteFile?
    /// Skutečná cesta bez symbolických odkazů.
    func resolve(_ path: String) async throws -> String
    func makeFolder(_ path: String) async throws
    func removeFile(_ path: String) async throws
    func removeEmptyFolder(_ path: String) async throws
    /// - Parameter replacing: Přepíše soubor, který na nové cestě je. Bez toho s ním přejmenování selže.
    func move(_ path: String, to destination: String, replacing: Bool) async throws
    /// Vrátí se, až když už nic zapisovat nebude, i po zrušení.
    func send(_ file: URL, to path: String, permissions: UInt16, progress: @escaping @Sendable (UInt64) -> Void) async throws
    /// Nepovedené a zrušené stažení po sobě nic nenechá.
    func fetch(_ path: String, to file: URL, progress: @escaping @Sendable (UInt64) -> Void) async throws
}

/// Proč se se souborem něco nepovedlo, pro uživatele.
public enum FileError: LocalizedError, Hashable, Sendable {
    case connectionLost
    case missing
    case notAllowed
    case refused
    case unsupported
    /// Něco se stejným jménem vzniklo až po tom, co se aplikace zeptala.
    case exists(String)
    case unusableName(String)
    case notAFile(String)
    case incomplete
    case tooDeep
    case other(String)

    public var errorDescription: String? {
        switch self {
        case .connectionLost: "Spojení se přerušilo."
        case .missing: "Soubor nebo složka tu už není."
        case .notAllowed: "Účet na serveru na to nemá právo."
        case .refused: "Server to odmítl. Zkontroluj práva, volné místo a jestli složka není plná."
        case .unsupported: "Server tohle neumí."
        case .exists(let name): "„\(name)“ tam mezitím vzniklo. Zkus to znovu s jiným názvem."
        case .unusableName(let name): "„\(name)“ stáhnout nejde, má v názvu zpětné lomítko. Nejdřív to přejmenuj."
        case .notAFile(let name): "„\(name)“ není obyčejný soubor, přenést jde jen ten."
        case .incomplete: "Soubor nedorazil celý. Zkus to znovu."
        case .tooDeep: "Složka má uvnitř příliš mnoho úrovní."
        case .other(let text): text
        }
    }

    /// Chyba v tomhle zařízení. Co nejde říct líp, řekne systém.
    init(local error: any Error) {
        switch error {
        case let error as FileError: self = error
        case CocoaError.fileWriteOutOfSpace, POSIXError.ENOSPC: self = .other("V zařízení není dost místa.")
        case CocoaError.fileReadNoPermission, CocoaError.fileWriteNoPermission: self = .other("K tomuhle místu v zařízení nemá aplikace přístup.")
        case CocoaError.fileNoSuchFile, CocoaError.fileReadNoSuchFile: self = .other("Soubor nebo složka v zařízení už není.")
        default: self = .other(error.localizedDescription)
        }
    }
}

// MARK: - SFTP

/// Soubory na SSH serveru.
struct SFTPServer: FileServer {
    /// Víc položek se ze složky nenačte. Server by jinak mohl posílat bez konce.
    static let longestListing = 20_000

    let files: SFTPFileTransfer

    func home() async throws -> String { try await translated { try await files.resolve(".") } }

    func list(_ folder: String) async throws -> FolderListing {
        let entries = try await translated { try await files.entries(of: folder, limit: Self.longestListing) }
        let usable = Self.usable(entries, name: \.name)
        return FolderListing(files: usable.map { RemoteFile(path: RemotePath.joined(folder, $0.name), $0.attributes) }, isComplete: entries.count < Self.longestListing, unusableCount: entries.count - usable.count)
    }

    /// Položky, se kterými jde pracovat. Dvě se stejným jménem by seznam pletl, jiný zápis diakritiky je ale na serveru jiný soubor.
    static func usable<Entry>(_ entries: [Entry], name: (Entry) -> String) -> [Entry] {
        var seen = Set<Data>()
        return entries.filter { FileNames.isSingle(name($0)) && seen.insert(Data(name($0).utf8)).inserted }
    }

    func file(at path: String, followsLink: Bool) async throws -> RemoteFile? {
        do {
            return RemoteFile(path: path, try await translated { try await files.attributes(of: path, followsLink: followsLink) })
        } catch FileError.missing {
            return nil
        }
    }

    func resolve(_ path: String) async throws -> String { try await translated { try await files.resolve(path) } }
    func makeFolder(_ path: String) async throws { try await translated { try await files.makeDirectory(path) } }
    func removeFile(_ path: String) async throws { try await translated { try await files.removeFile(path) } }
    func removeEmptyFolder(_ path: String) async throws { try await translated { try await files.removeDirectory(path) } }

    func move(_ path: String, to destination: String, replacing: Bool) async throws {
        guard replacing else { return try await translated { try await files.rename(path, to: destination) } }
        do {
            try await translated { try await files.replace(destination, with: path) }
        } catch FileError.unsupported {
            try await FileCopy.replaceInSteps(destination, with: path, server: self)
        }
    }

    func send(_ file: URL, to path: String, permissions: UInt16, progress: @escaping @Sendable (UInt64) -> Void) async throws {
        try await translated { try await files.send(file, to: path, permissions: permissions, progress: progress) }
    }

    func fetch(_ path: String, to file: URL, progress: @escaping @Sendable (UInt64) -> Void) async throws {
        try await translated { try await files.fetch(path, to: file, progress: progress) }
    }

    private func translated<Value>(_ work: () async throws -> Value) async throws -> Value {
        do { return try await work() } catch let error as SSHError { throw FileError(error) }
    }
}

extension RemoteFile {
    init(path: String, _ attributes: SFTPAttributes) {
        let kind: Kind = attributes.isDirectory ? .folder : attributes.isSymbolicLink ? .link : attributes.isSpecial ? .other : .file
        self.init(path: path, kind: kind, size: kind == .file ? attributes.size : nil, modified: attributes.modified, permissions: attributes.permissions.map { $0 & 0o777 })
    }
}

extension FileError {
    init(_ error: SSHError) {
        if error.isConnectionLoss {
            self = .connectionLost
            return
        }
        self = switch error {
        case .sftp(.noSuchFile): .missing
        case .sftp(.permissionDenied): .notAllowed
        case .sftp(.failure): .refused
        case .sftp(.unsupported): .unsupported
        case .incompleteDownload: .incomplete
        case .library(_, let message): .other("Server odpověděl nečekaně. \(message)")
        default: .other("Server odpověděl nečekaně.")
        }
    }

    init(_ error: NativeFileTransferError) {
        self = switch error {
        case .notFound(let path): .other("„\(FileNames.shown(RemotePath.name(path)))“ na Macu není, nebo k tomu účet nemá přístup.")
        case .refused(let folder, _): .other("Mac do složky \(FileNames.shown(folder)) neuložil. Účet tam možná nesmí zapisovat.")
        case .noAnswer: .other("Mac přestal odpovídat.")
        case .abortedByMac(let status): .other("Mac přenos přerušil (chyba \(status)).")
        case .sessionEnded: .connectionLost
        case .browsingUnsupported: .unsupported
        case .malformed(let detail): .other("Mac odpověděl nečekaně. \(detail)")
        case .sourceChanged(let name): .other("„\(FileNames.shown(name))“ se během posílání změnil.")
        case .nothingToSend(let name): .notAFile(FileNames.shown(name))
        }
    }
}
