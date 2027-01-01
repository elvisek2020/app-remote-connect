import Foundation

/// Kde se hledá a odkud se stahuje nová verze.
public struct UpdateSource: Sendable {
    public static let repository = "elvisek2020/app-remote-connect"
    public static let latest = URL(string: "https://api.github.com/repos/\(repository)/releases/latest")!

    private let address: URL
    private let downloads: String
    private let version: String

    /// - Parameter downloads: Čím musí začínat adresa balíčku.
    public init(version: String, address: URL = latest, downloads: String = "https://github.com/\(repository)/releases/download/") {
        self.version = version
        self.address = address
        self.downloads = downloads
    }

    public func latestRelease() async throws -> Release {
        let (data, response) = try await session().data(from: address)
        try Self.check(response)
        return try Release.parse(data)
    }

    /// Stáhne balíček a rozbalí ho do nové dočasné složky. Obsah ještě není ověřený.
    public func download(_ release: Release) async throws -> URL {
        guard release.zipURL.absoluteString.hasPrefix(downloads), !release.zipURL.pathComponents.contains("..") else { throw UpdateError.untrustedAddress }
        let (file, response) = try await session().download(from: release.zipURL)
        defer { try? FileManager.default.removeItem(at: file) }
        try Self.check(response)
        let folder = URL.temporaryDirectory.appending(path: "RemoteAppsUpdate-\(UUID().uuidString)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        #if os(macOS)
        do {
            try await run("/usr/bin/ditto", "-x", "-k", file.path, folder.path)
        } catch {
            try? FileManager.default.removeItem(at: folder)
            throw error
        }
        #endif
        return folder
    }

    /// Z hlaviček se nesmí poznat nic o uživateli, jen název a verze aplikace. Systém by jinak přidal svůj jazyk a cookies.
    func session() -> URLSession {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpAdditionalHeaders = ["User-Agent": "RemoteApps/\(version)", "Accept": "application/vnd.github+json, application/octet-stream", "Accept-Language": "en"]
        configuration.httpShouldSetCookies = false
        configuration.httpCookieAcceptPolicy = .never
        configuration.requestCachePolicy = .reloadIgnoringLocalCacheData
        configuration.timeoutIntervalForRequest = 20
        return URLSession(configuration: configuration)
    }

    private static func check(_ response: URLResponse) throws(UpdateError) {
        guard let status = (response as? HTTPURLResponse)?.statusCode, status != 200 else { return }
        throw status == 404 ? .noRelease : .http(status)
    }
}

#if os(macOS)
func run(_ tool: String, _ arguments: String...) async throws {
    let process = Process()
    process.executableURL = URL(filePath: tool)
    process.arguments = arguments
    process.standardOutput = FileHandle.nullDevice
    process.standardError = FileHandle.nullDevice
    let status: Int32 = try await withCheckedThrowingContinuation { continuation in
        process.terminationHandler = { continuation.resume(returning: $0.terminationStatus) }
        do {
            try process.run()
        } catch {
            process.terminationHandler = nil
            continuation.resume(throwing: error)
        }
    }
    guard status == 0 else { throw UpdateError.tool(URL(filePath: tool).lastPathComponent) }
}
#endif
