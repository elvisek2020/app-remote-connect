import Foundation

/// Verze aplikace RRRRMMDD.HHMM (čas sestavení); porovnává se po číselných složkách.
public struct ReleaseVersion: Comparable, Sendable, CustomStringConvertible {
    public let components: [Int]
    public let description: String

    /// Přijme `20261231.2350` i značku `v20261231.2350`; jiný tvar vrátí `nil`.
    public init?(_ text: String) {
        let trimmed = text.hasPrefix("v") ? String(text.dropFirst()) : text
        var components: [Int] = []
        for part in trimmed.split(separator: ".", omittingEmptySubsequences: false) {
            // Int by přijal i znaménko.
            guard part.utf8.allSatisfy({ (48...57).contains($0) }), let number = Int(part) else { return nil }
            components.append(number)
        }
        self.components = components
        description = trimmed
    }

    public static func < (lhs: ReleaseVersion, rhs: ReleaseVersion) -> Bool {
        for index in 0..<max(lhs.components.count, rhs.components.count) {
            let left = index < lhs.components.count ? lhs.components[index] : 0
            let right = index < rhs.components.count ? rhs.components[index] : 0
            if left != right { return left < right }
        }
        return false
    }

    public static func == (lhs: ReleaseVersion, rhs: ReleaseVersion) -> Bool { !(lhs < rhs) && !(rhs < lhs) }
}

/// Poslední vydání z GitHubu (`/repos/{repo}/releases/latest`).
public struct Release: Sendable {
    public let version: ReleaseVersion
    public let zipURL: URL

    /// Stejný název v každém vydání.
    public static let assetName = "RemoteApps-macOS.zip"

    public init(version: ReleaseVersion, zipURL: URL) {
        self.version = version
        self.zipURL = zipURL
    }

    public static func parse(_ data: Data) throws(UpdateError) -> Release {
        struct Payload: Decodable {
            struct Asset: Decodable {
                let name: String
                let browser_download_url: URL
            }
            let tag_name: String
            let assets: [Asset]
        }
        guard let payload = try? JSONDecoder().decode(Payload.self, from: data), let version = ReleaseVersion(payload.tag_name) else { throw .unreadableRelease }
        guard let zip = payload.assets.first(where: { $0.name == assetName }) else { throw .missingAsset(version) }
        return Release(version: version, zipURL: zip.browser_download_url)
    }
}
