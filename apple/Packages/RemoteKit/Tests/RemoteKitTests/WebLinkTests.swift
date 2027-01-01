import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Testing
@testable import RemoteKit

@MainActor
struct WebLinkTests {
    private let device = TestDevice()

    @Test(arguments: [
        ("nas.local", "https://nas.local"), (" nas.local:5001/web \n", "https://nas.local:5001/web"), ("http://nas.local", "http://nas.local"),
        ("nas.local/presmeruj?na=http://jinam", "https://nas.local/presmeruj?na=http://jinam"), ("ftp://nas.local", "ftp://nas.local"), ("  ", ""),
    ])
    func theSchemeMayBeLeftOut(text: String, expected: String) { #expect(WebLink.completed(text) == expected) }

    @Test(arguments: [
        ("https://nas.local", "nas.local", 443), ("HTTP://Nas.Local:5000/web?a=b#c", "Nas.Local", 5000), ("http://192.0.2.1/", "192.0.2.1", 80),
        ("https://[2001:db8::1]:8006/", "2001:db8::1", 8006), ("https://example.com/~jana@firma", "example.com", 443),
    ] as [(String, String, UInt16)])
    func knowsWhereALinkLeads(text: String, host: String, port: UInt16) throws {
        let link = try #require(WebLink(text))
        #expect(link.host == host && link.port == port && link.url.absoluteString == text)
    }

    @Test(arguments: [
        "", "nas.local", "https:nas.local", "https://", "https:///cesta", "https://:443/", "https://nas.local:0/", "https://nas.local:70000/", "ftp://nas.local/",
        "file:///etc/passwd", "javascript:alert(1)", "https://javascript:alert(1)", "https://jana@nas.local/", "https://jana:heslo@nas.local/", "https://@nas.local/",
        "https://nas.local /", " https://nas.local/", "https://nas.local/\n", "https://nas.local/\0", "https://nas.local/\u{202E}gpj", "https://nas.local/\u{200F}a",
        "https://dobry.example\\@zly.example/", "https://dobry.example%2F.zly.example/", "https://dobry%40zly.example/",
    ])
    func refusesEverythingElse(text: String) { #expect(WebLink(text) == nil) }

    @Test func aLinkHasItsLimit() {
        let start = "https://nas.local/"
        #expect(WebLink(start + String(repeating: "a", count: 2048 - start.count)) != nil)
        #expect(WebLink(start + String(repeating: "a", count: 2049 - start.count)) == nil)
    }

    private func decode(_ url: Any, _ fields: [String: Any] = [:]) throws -> ConnectionProfile {
        try ProfileStore.decode(JSONSerialization.data(withJSONObject: [
            "schema": 1, "id": Fixture.id(1).uuidString, "kind": "web", "name": "", "host": "jinam", "port": 22, "username": "jana", "pictureMode": "highPerformance",
            "sharesClipboard": true, "url": url,
        ].merging(fields) { $1 }))
    }

    /// Kdyby se použil server nebo účet z ostatních polí, ukazoval by seznam něco jiného, než co se otevře.
    @Test func onlyTheAddressCounts() throws {
        let link = try decode("https://nas.local:5001/web", [
            "schema": 2, "login": UUID().uuidString, "usesDeviceKey": true, "sshTunnel": UUID().uuidString, "tunnel": ["host": "brana", "port": 22, "username": "a"], "favorite": true, "order": 7,
        ])
        var expected = ConnectionProfile(id: Fixture.id(1), kind: .web, url: "https://nas.local:5001/web")
        expected.isFavorite = true
        expected.order = 7
        #expect(link == expected && link.schema == 1)
        #expect(link.host == "nas.local" && link.port == 5001 && link.username.isEmpty && !link.sharesClipboard && link.pictureMode == .standard)
        #expect(link.displayName == "nas.local" && link.address == "https://nas.local:5001/web" && link.webLink?.url.absoluteString == link.url)
        #expect(ConnectionAccess(link).identityServer == nil && ConnectionAccess(link).route == .blocked(.webLink))
        #expect(ConnectionProfile.Kind.web.title == "Web" && ConnectionProfile.Kind.web.defaultPort == 443 && ConnectionProfile.Kind.listed.contains(.web))
        #expect(link.server(for: .screenSharing) == nil && link.server(for: .ssh) == nil)
    }

    @Test func aWrongAddressSpoilsTheLink() {
        for url in ["ftp://nas.local", "nas.local", "https://jana@nas.local", "", NSNull(), 5] as [Any] { #expect(throws: (any Error).self) { try decode(url) } }
    }

    @Test func savesWhatTheAddressSays() throws {
        var link = device.library.newProfile(.web, in: nil)
        #expect(!link.isComplete && link.webLink == nil)
        #expect(throws: ProfileStoreError.link) { try device.library.save(link) }
        // Editor schéma nevyžaduje.
        link.url = " nas.local:8443/stav "
        #expect(!link.isComplete && link.trimmed().isComplete)
        link.username = "jana"
        link.login = UUID()
        try device.library.save(link)
        let file = device.directory.appending(path: "Profiles/\(link.id.uuidString).json")
        let fields = try #require(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        #expect(Set(fields.keys) == ["host", "id", "kind", "name", "pictureMode", "port", "schema", "sharesClipboard", "url", "username"])
        #expect(fields["host"] as? String == "nas.local" && fields["port"] as? Int == 8443 && fields["url"] as? String == "https://nas.local:8443/stav" && fields["schema"] as? Int == 1)
        // Úprava adresy na jednom zařízení a názvu na druhém.
        let original = try #require(device.profiles[link.id])
        var renamed = original, moved = original
        renamed.name = "NAS"
        moved.url = "http://jiny.local"
        try device.library.save(renamed, editedFrom: original)
        try device.library.save(moved, editedFrom: original)
        let saved = try #require(device.profiles[link.id])
        #expect(saved.name == "NAS" && saved.url == "http://jiny.local" && saved.host == "jiny.local" && saved.port == 80)
        #expect(ProfileStore(directory: file.deletingLastPathComponent()).profiles == [saved])
    }

    /// Odkaz heslo nikdy nemá, ani po připojení, které import přepsal na odkaz se stejným serverem.
    @Test func aLinkHasNoPassword() async throws {
        let desktop = ConnectionProfile(kind: .windows, host: "pc", port: 443), password = credentials("tajné", server: "pc:443")
        try device.profiles.save(desktop)
        try device.passwords.save(password, for: desktop.id, kind: .screenSharing)
        let link = ConnectionProfile(id: desktop.id, kind: .web, url: "https://pc/")
        for kind in SecretKind.allCases { #expect(!link.accepts(password, kind: kind)) }
        try device.profiles.save(link, discardingFrom: device.passwords)
        #expect(try device.passwords.credentials(for: desktop.id, kind: .screenSharing) == nil)
        try device.passwords.save(password, for: desktop.id, kind: .screenSharing)
        #expect(try ConnectionExport(device.library, includesSecrets: true).passwordCount == 0)
        #expect(try device.library.loginProposals().isEmpty)
        let copy = device.library.copy(of: link)
        try device.library.save(copy: copy, of: link.id)
        #expect(device.profiles[copy.id]?.url == "https://pc/")
        #expect(try device.passwords.credentials(for: copy.id, kind: .screenSharing) == nil)
    }

    @Test func aLinkHasNoSession() async {
        let link = ConnectionProfile(kind: .web, url: "https://pc/"), backend = TestBackend()
        let model = SessionModel(profile: link, services: SessionServices(secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore(), makeBackend: { _ in backend }))
        model.connect()
        for _ in 0..<1000 where model.isBusy { try? await Task.sleep(for: .milliseconds(2)) }
        guard case .failed(let failure) = model.phase else { Issue.record("\(model.phase)"); return }
        #expect(failure.advice(for: .web) == "Webový odkaz se otevírá v prohlížeči." && backend.attemptCount == 0 && !SessionModel.isWorthRetrying(failure))
    }

    @Test func travelsThroughSync() throws {
        let clock = TestClock(), ipad = TestDevice(clock), mac = TestDevice(clock)
        for device in [ipad, mac] { device.sync.setEnabled(true) }
        let link = ConnectionProfile(kind: .web, name: "NAS", url: "https://nas.local/")
        try ipad.save(link)
        exchange(ipad, mac)
        #expect(mac.profiles.profiles == [link] && mac.sync.newerItemCount == 0)
    }
}

struct TmuxTests {
    /// Stejný text má mít i aplikace pro Windows, bajt po bajtu.
    @Test func theCommandIsTheSharedOne() {
        let expected = "exec /bin/sh -c 'PATH=\"$PATH:/opt/homebrew/bin:/usr/local/bin:/opt/bin\"; export PATH; if command -v tmux >/dev/null 2>&1; then exec tmux -u new-session -A -s "
            + "remoteapps; fi; printf \"\\033[2mNa serveru není tmux, otevírám běžný terminál.\\033[0m\\r\\n\"; exec \"${SHELL:-/bin/sh}\" -l'"
        #expect(TmuxSession.command(TmuxSession.standardName).map { Array($0.utf8) } == Array(expected.utf8))
        #expect(!expected.contains("\u{1B}") && !expected.contains("\n"))
    }

    @Test(arguments: ["a", "Domov_2-b", "12345678901234567890123456789012"]) func acceptsSafeNames(name: String) {
        #expect(TmuxSession.isValid(name) && TmuxSession.command(name)?.contains(" -s \(name); fi;") == true)
    }

    @Test(arguments: ["123456789012345678901234567890123", "", "a b", "a'; rm -rf ~; '", "$(id)", "`id`", "a\n", "a.b", "a:1", "č", "１", "a\0"])
    func onlyASafeNameGetsIntoTheCommand(name: String) { #expect(!TmuxSession.isValid(name) && TmuxSession.command(name) == nil) }

    @Test func aWrongNameMeansAnOrdinaryTerminal() throws {
        func decode(_ tmux: Any, kind: String = "ssh") throws -> ConnectionProfile {
            try ItemFiles.decode(JSONSerialization.data(withJSONObject: [
                "schema": 1, "id": UUID().uuidString, "kind": kind, "name": "", "host": "pi", "port": 22, "username": "pi", "pictureMode": "standard", "sharesClipboard": true, "tmux": tmux,
            ] as [String: Any]))
        }
        #expect(try decode("prace").tmux == "prace" && decode("prace").schema == 1 && decode("prace", kind: "windows").tmux == nil)
        for wrong in ["a b", "", NSNull(), true, ["prace"]] as [Any] {
            let profile = try decode(wrong)
            #expect(try profile.tmux == nil && !String(decoding: JSONEncoder().encode(profile), as: UTF8.self).contains("tmux"))
        }
    }

    @Test func theEditorHasToFixTheName() {
        var profile = ConnectionProfile(kind: .ssh, host: "pi", username: "pi", tmux: TmuxSession.standardName)
        #expect(profile.isComplete)
        let other = ConnectionProfile(id: profile.id, kind: .ssh, host: "pi", username: "pi")
        // Otevřená relace se má změnou volby obnovit.
        #expect(!profile.connects(like: other) && profile.rebased(from: other, onto: other).tmux == TmuxSession.standardName)
        profile.tmux = " prace "
        #expect(!profile.isComplete && profile.trimmed().isComplete && profile.trimmed().tmux == "prace")
        profile.tmux = "můj server"
        #expect(!profile.trimmed().isComplete)
    }

    @MainActor @Test func theDropMessageTellsTheTruth() {
        #expect(TerminalModel.reconnectText(isInTmux: true) == "Spojení se přerušilo, obnovuji ho.")
        #expect(TerminalModel.reconnectText(isInTmux: false).hasSuffix("Programy běžící mimo tmux nebo screen skončily."))
    }
}
