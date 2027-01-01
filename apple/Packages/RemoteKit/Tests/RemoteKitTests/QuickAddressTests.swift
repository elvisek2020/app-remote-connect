import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Synchronization
import Testing
@testable import RemoteKit

/// Stejné případy jako v aplikaci pro Windows (QuickAddressTests.cs).
struct QuickAddressTests {
    @Test(arguments: [
        ("pc.local", nil, "", "pc.local", nil), (" pc.local\n", nil, "", "pc.local", nil), ("pc.local:22", .ssh, "", "pc.local", 22),
        ("pc.local:3389", .windows, "", "pc.local", 3389), ("jana@mac.local:5900", .macScreenSharing, "jana", "mac.local", 5900), ("pc.local:8000", nil, "", "pc.local", 8000),
        ("jana@server", .ssh, "jana", "server", nil), ("jana@server:2222", .ssh, "jana", "server", 2222),
        ("jana@firma.example@pc:3389", .windows, "jana@firma.example", "pc", 3389), (#"FIRMA\jana@pc:3389"#, .windows, #"FIRMA\jana"#, "pc", 3389),
        ("ssh://server", .ssh, "", "server", nil), ("SSH://jana@server:3389/", .ssh, "jana", "server", 3389),
        ("rdp://jana%40firma.example@pc", .windows, "jana@firma.example", "pc", nil), ("vnc://mac.local", .macScreenSharing, "", "mac.local", nil),
        ("[2001:db8::1]", nil, "", "2001:db8::1", nil), ("jana@[fe80::1]:22", .ssh, "jana", "fe80::1", 22), ("[fe80::1%en0]:22", .ssh, "", "fe80::1%en0", 22),
    ] as [(String, ConnectionProfile.Kind?, String, String, UInt16?)])
    func readsAnAddress(text: String, kind: ConnectionProfile.Kind?, username: String, host: String, port: UInt16?) {
        #expect(QuickAddress.read(text) == .address(QuickAddress(kind: kind, username: username, host: host, port: port)))
    }

    @Test(arguments: [
        ("https://nas.local", "ssh://, rdp:// nebo vnc://"), ("file:///etc/passwd", "ssh://, rdp:// nebo vnc://"), ("jana:tajne@server", "Heslo do adresy nepatří"),
        ("ssh://jana:tajne@server", "Heslo do adresy nepatří"), ("rdp://:@pc", "Heslo do adresy nepatří"), ("pc:0", "Port musí být"), ("pc:65536", "Port musí být"),
        ("pc:22a", "Port musí být"), ("pc:-1", "Port musí být"), ("pc:+1", "Port musí být"), ("2001:db8::1", "hranatých závorek"), ("[pc]:22", "není adresa"), ("[192.0.2.1]", "není adresa"),
        ("[::1]22", "není adresa"), ("[fe80::1%]", "není adresa"), ("pc zlo", "není adresa"), ("pc/cesta", "není adresa"), ("ssh://server/cesta", "není adresa"), ("ssh://server?a=b", "není adresa"),
        ("pc\u{202E}zlo", "není adresa"), (":22", "není adresa"), ("ja\u{7}na@pc", "Jméno účtu"), ("ssh://ja%0Ana@pc", "Jméno účtu"),
    ])
    func saysWhatIsWrong(text: String, expected: String) {
        guard case .invalid(let problem) = QuickAddress.read(text) else { Issue.record("\(text) prošlo"); return }
        #expect(problem.contains(expected) && !problem.contains("tajne"))
    }

    /// Uprostřed psaní se na chybějící zbytek nestěžuje.
    @Test(arguments: ["", "  ", "ssh://", "jana@", "pc:", "[2001:db8", "jana@["]) func anUnfinishedAddressIsNotAProblem(text: String) {
        #expect(QuickAddress.read(text) == .unfinished)
    }

    @Test func tellsAnAddressFromAName() {
        for name in ["server", "domácí mac", "jana:heslo@pc", "", "https://nas.local"] { #expect(!QuickAddress.isLikely(name), "\(name)") }
        for address in ["localhost", "pc.local", "192.0.2.1", "server:8022", "jana@server", "rdp://server", "[::1]"] { #expect(QuickAddress.isLikely(address), "\(address)") }
    }

    @Test func theProfileUsesTheUsualPort() {
        var address = QuickAddress(username: "jana", host: "pc")
        let desktop = address.profile(.windows)
        #expect(desktop.kind == .windows && desktop.endpoint == Endpoint(host: "pc", port: 3389) && desktop.username == "jana" && desktop.name.isEmpty && desktop.isComplete)
        #expect(address.profile(.ssh).port == 22 && address.profile(.ssh).id != address.profile(.ssh).id)
        address.port = 2222
        #expect(address.profile(.macScreenSharing).port == 2222)
        // Terminál se bez účtu nepřihlásí a nezeptá se na něj.
        address.username = ""
        #expect(!address.profile(.ssh).isComplete && address.profile(.windows).isComplete)
    }
}

/// Relace, která nikde uložená není.
@MainActor
struct TemporaryConnectionTests {
    /// Úložiště, na které rychlé připojení nesmí sáhnout.
    private final class Watched: SecretStore {
        let uses = Mutex(0)
        func credentials(for id: UUID, kind: SecretKind) -> Credentials? { uses.withLock { $0 += 1 }; return nil }
        func save(_ credentials: Credentials, for id: UUID, kind: SecretKind) { uses.withLock { $0 += 1 } }
        func delete(for id: UUID, kind: SecretKind) { uses.withLock { $0 += 1 } }
    }

    private let secrets = Watched()
    private let backend = TestBackend()

    private func wait(_ what: String, until condition: () -> Bool) async {
        for _ in 0..<1000 {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(5))
        }
        Issue.record("nedočkal jsem se: \(what)")
    }

    private func services() -> SessionServices {
        let backend = backend
        return SessionServices(secrets: secrets, hostKeys: InMemoryHostKeyStore(), makeBackend: { _ in backend }, reconnectDelays: [.milliseconds(5), .milliseconds(5)])
    }

    private func connected(_ profile: ConnectionProfile) async -> SessionModel {
        let model = SessionModel(profile: profile, services: services().temporary())
        model.connect()
        await wait("otázka na heslo") { model.pendingPrompt != nil }
        // Ani kdyby si někdo o uložení řekl.
        model.answerPrompt(.credentials(username: "demo", password: "demo"), remember: true)
        await wait("připojení") { model.phase == .connected }
        return model
    }

    @Test func nothingIsReadOrSaved() async {
        let model = await connected(QuickAddress(username: "", host: "mac.local").profile(.macScreenSharing))
        #expect(model.isTemporary && secrets.uses.withLock { $0 } == 0 && model.notice == nil)
        #expect(!SessionModel(profile: model.profile, services: services()).isTemporary)
        // K uložení se nabídne i účet, který uživatel zadal až při přihlášení. Heslo ne.
        #expect(model.profileToSave.username == "demo" && model.profileToSave.id == model.profile.id)
        await model.close()
        #expect(!model.login.hasVerified && secrets.uses.withLock { $0 } == 0)
    }

    @Test func thePasswordLastsOnlyForTheSession() async {
        let model = await connected(QuickAddress(username: "demo", host: "mac.local").profile(.macScreenSharing))
        // Výpadek relaci nekončí, obnoví se bez ptaní.
        backend.last?.simulateDisconnect(.connectionLost(detail: ""))
        await wait("obnovení") { backend.attemptCount == 2 && model.phase == .connected }
        #expect(model.pendingPrompt == nil && model.login.hasVerified)
        // Konec relace heslo zahodí, i když okno zůstalo otevřené.
        backend.last?.simulateDisconnect(.remoteClosed(detail: nil))
        await wait("konec") { model.phase == .ended(.remoteClosed(detail: nil)) }
        #expect(!model.login.hasVerified)
        model.connect()
        await wait("nová otázka") { model.pendingPrompt != nil }
        await model.close()
    }

    /// Uložené připojení se na konci relace chová jako dosud.
    @Test func savedConnectionsKeepTheirPassword() async {
        let model = SessionModel(profile: ConnectionProfile(host: "mac.local", username: "demo"), services: services())
        model.connect()
        await wait("otázka na heslo") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"))
        await wait("připojení") { model.phase == .connected }
        backend.last?.simulateDisconnect(.remoteClosed(detail: nil))
        await wait("konec") { model.phase == .ended(.remoteClosed(detail: nil)) }
        #expect(model.login.hasVerified)
        await model.close()
    }

    /// Klíč serveru se schvaluje a hlídá stejně jako u uložených.
    @Test func serversAreStillVerified() async {
        let hostKeys = InMemoryHostKeyStore(), services = SessionServices(secrets: secrets, hostKeys: hostKeys)
        let server = Endpoint(host: "a", port: 22), key = KnownHostKey(algorithm: "ssh-ed25519", keyData: Data([1]), fingerprint: "SHA256:a")
        await hostKeys.remember(key, for: server)
        #expect(await services.temporary().hostKeys.knownKey(for: server) == key)
    }
}
