import Foundation
import Testing
@testable import Updates

@Suite("Aktualizace: verze a odpověď GitHubu")
struct ReleaseTests {
    @Test func comparesBuildTimes() throws {
        let older = try #require(ReleaseVersion("20261231.0905"))
        let newer = try #require(ReleaseVersion("v20261231.2350"))
        #expect(older < newer)
        #expect(try #require(ReleaseVersion("20270101.0000")) > newer)
        #expect(ReleaseVersion("v20261231.2350") == ReleaseVersion("20261231.2350"))
        #expect(newer.description == "20261231.2350")
        // Sestavení z Xcode bez skriptu a starší vydání před zavedením verzí.
        #expect(try #require(ReleaseVersion("0")) < older)
        #expect(try #require(ReleaseVersion("0.1")) < older)
    }

    @Test(arguments: ["", "v", "v1.x", "latest", "-1", "+20261231.2350", "20261231.", "20261231. 2350", "2026-12-31", "٢٠٢٦", "99999999999999999999"])
    func rejectsMalformedVersions(_ text: String) { #expect(ReleaseVersion(text) == nil) }

    @Test func parsesLatestRelease() throws {
        let json = """
        {"tag_name": "v20261231.2350", "html_url": "https://github.com/x", "body": "…",
         "assets": [
           {"name": "RemoteApps-Windows.exe", "browser_download_url": "https://example.com/RemoteApps-Windows.exe"},
           {"name": "RemoteApps-macOS.zip", "size": 1, "browser_download_url": "https://example.com/RemoteApps-macOS.zip"}
         ]}
        """
        let release = try Release.parse(Data(json.utf8))
        #expect(release.version.description == "20261231.2350")
        #expect(release.zipURL.absoluteString == "https://example.com/RemoteApps-macOS.zip")
    }

    @Test func reportsUnusableReleases() throws {
        let windowsOnly = #"{"tag_name": "v20261231.2350", "assets": [{"name": "RemoteApps-Windows.exe", "browser_download_url": "https://example.com/a"}]}"#
        #expect(throws: UpdateError.missingAsset(try #require(ReleaseVersion("20261231.2350")))) { try Release.parse(Data(windowsOnly.utf8)) }
        #expect(throws: UpdateError.unreadableRelease) { try Release.parse(Data("{}".utf8)) }
        #expect(throws: UpdateError.unreadableRelease) { try Release.parse(Data(#"{"tag_name": "beta", "assets": []}"#.utf8)) }
    }

    /// Balíček se bere jen ze stránky projektu, i kdyby odpověď ukazovala jinam.
    @Test(arguments: [
        "https://example.com/RemoteApps-macOS.zip", "http://github.com/elvisek2020/app-remote-connect/releases/download/v1/RemoteApps-macOS.zip",
        "file:///tmp/RemoteApps-macOS.zip", "https://github.com/elvisek2020/app-remote-connect/releases/download/../../../../x/RemoteApps-macOS.zip",
    ])
    func refusesForeignDownloads(_ address: String) async throws {
        let release = Release(version: try #require(ReleaseVersion("1")), zipURL: try #require(URL(string: address)))
        await #expect(throws: UpdateError.untrustedAddress) { try await UpdateSource(version: "1").download(release) }
    }

    @Test func headersSayOnlyNameAndVersion() {
        let configuration = UpdateSource(version: "20261231.2350").session().configuration
        #expect(configuration.httpAdditionalHeaders as? [String: String] == [
            "User-Agent": "RemoteApps/20261231.2350", "Accept": "application/vnd.github+json, application/octet-stream", "Accept-Language": "en",
        ])
        #expect(!configuration.httpShouldSetCookies)
    }
}
