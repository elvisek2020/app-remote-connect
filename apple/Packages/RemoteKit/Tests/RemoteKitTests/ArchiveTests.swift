import Foundation
import Testing
@testable import RemoteKit

/// Soubory z testing/export, které čtou i testy aplikace pro Windows.
enum Fixture {
    static let password = "Příliš žluťoučký kůň"
    static func file(_ name: String = "sample.remoteapps") throws -> Data {
        try Data(contentsOf: URL(filePath: #filePath).appending(path: "../../../../../../testing/export/\(name)").standardizedFileURL)
    }
    static func id(_ number: Int) -> UUID { UUID(uuidString: "00000000-0000-4000-8000-" + String(format: "%012d", number))! }
}

@MainActor
private struct Stores {
    let directory = temporaryDirectory()
    let profiles: ProfileStore
    let folders: FolderStore
    let logins: LoginStore
    let tunnels: TunnelStore
    let secrets = InMemorySecretStore()
    let keys = InMemorySSHKeyStore()

    init() {
        profiles = ProfileStore(directory: directory.appending(path: "Profiles"))
        folders = FolderStore(directory: directory.appending(path: "Folders"))
        logins = LoginStore(directory: directory.appending(path: "Logins"))
        tunnels = TunnelStore(directory: directory.appending(path: "Tunnels"))
    }

    var target: ConnectionLibrary { ConnectionLibrary(profiles: profiles, folders: folders, logins: logins, tunnels: tunnels, secrets: secrets, keys: keys) }
    func export(secrets includesSecrets: Bool = true) throws -> ConnectionExport {
        try ConnectionExport(target, includesSecrets: includesSecrets)
    }
}

struct ArchiveFileTests {
    @Test func roundTrip() async throws {
        let content = Data("obsah".utf8)
        let first = try await ArchiveFile.encrypt(content, password: "dlouhé heslo"), second = try await ArchiveFile.encrypt(content, password: "dlouhé heslo")
        let (a, b) = (try ArchiveFile(first), try ArchiveFile(second))
        #expect(a.salt != b.salt && a.nonce != b.nonce && a.salt.count == 16 && a.nonce.count == 12 && a.iterations == 600_000)
        #expect(try await a.decrypt(password: "dlouhé heslo") == content)
        // Klávesnice a systém skládají háčky různě.
        #expect(try await a.decrypt(password: "dlouhé heslo".decomposedStringWithCanonicalMapping) == content)
        for wrong in ["", "dlouhe heslo", "dlouhé heslo ", "Dlouhé heslo"] {
            await #expect(throws: ArchiveError.wrongPassword) { try await a.decrypt(password: wrong) }
        }
    }

    @Test func shortPasswords() async {
        #expect(ArchiveFile.isLongEnough("žluťoučk") && !ArchiveFile.isLongEnough("žluťouč") && !ArchiveFile.isLongEnough("e\u{301}".decomposedStringWithCanonicalMapping + "123456"))
        await #expect(throws: ArchiveError.weakPassword) { try await ArchiveFile.encrypt(Data(), password: "krátké") }
    }

    private func altered(_ change: (inout [String: Any]) -> Void) throws -> Data {
        var file = try JSONSerialization.jsonObject(with: Fixture.file()) as! [String: Any]
        change(&file)
        return try JSONSerialization.data(withJSONObject: file)
    }

    private func altered(_ part: String, _ field: String, _ value: Any) throws -> Data {
        try altered {
            var inner = $0[part] as! [String: Any]
            inner[field] = value
            $0[part] = inner
        }
    }

    @Test func refusesBadEnvelopesBeforeDerivingTheKey() throws {
        func check(_ file: Data, _ error: ArchiveError, _ location: SourceLocation = #_sourceLocation) {
            #expect(throws: error, sourceLocation: location) { try ArchiveFile(file) }
        }
        check(Data(), .notAnArchive)
        check(Data("[]".utf8), .notAnArchive)
        check(try altered { $0["format"] = "jiný" }, .notAnArchive)
        check(try altered { $0["version"] = "1" }, .notAnArchive)
        check(Data(count: ArchiveFile.largest + 1), .tooLarge)
        // Novější verze může mít všechno ostatní jinak.
        check(Data(#"{"format":"remoteapps-export","version":2}"#.utf8), .newer)
        check(try altered { $0["version"] = 0 }, .unsupported)
        for iterations in [99_999, 5_000_001, 0, -1, Int.max] { check(try altered("kdf", "iterations", iterations), .unsupported) }
        for count in [0, 15, 65] { check(try altered("kdf", "salt", Data(count: count).base64EncodedString()), .unsupported) }
        for count in [0, 11, 13] { check(try altered("cipher", "nonce", Data(count: count).base64EncodedString()), .unsupported) }
        check(try altered("kdf", "salt", "%%%"), .unsupported)
        check(try altered("kdf", "name", "scrypt"), .unsupported)
        check(try altered("cipher", "name", "aes-128-gcm"), .unsupported)
        for data: Any in ["", Data(count: 15).base64EncodedString(), 5, "nesmysl!"] { check(try altered { $0["data"] = data }, .unsupported) }
        for field in ["kdf", "cipher", "data"] { check(try altered { $0[field] = nil }, .unsupported) }
        #expect(throws: Never.self) { try ArchiveFile(altered { $0["budoucnost"] = 1 }) }
    }

    /// Přijatelné, ale jiné hodnoty než při šifrování.
    @Test func noticesTampering() async throws {
        let original = try ArchiveFile(Fixture.file())
        func flipped(_ data: Data, _ index: Int) -> String {
            var bytes = [UInt8](data)
            bytes[index] ^= 1
            return Data(bytes).base64EncodedString()
        }
        for file in [
            try altered("kdf", "iterations", 600_001), try altered("kdf", "salt", flipped(original.salt, 0)),
            try altered("kdf", "salt", (original.salt + Data([0])).base64EncodedString()), try altered("cipher", "nonce", flipped(original.nonce, 11)),
            try altered { $0["data"] = flipped(original.data, 0) }, try altered { $0["data"] = flipped(original.data, original.data.count - 1) },
            try altered { $0["data"] = original.data.dropLast().base64EncodedString() }, try altered { $0["data"] = (original.data + Data([0])).base64EncodedString() },
        ] {
            await #expect(throws: ArchiveError.wrongPassword) { try await ConnectionImport.open(file, password: Fixture.password) }
        }
    }

    @Test func errorsHaveTexts() {
        for error: ArchiveError in [.notAnArchive, .newer, .tooLarge, .unsupported, .wrongPassword, .unreadable, .weakPassword, .tooMany(what: "složek", most: 2000), .cancelled] {
            #expect(error.errorDescription?.isEmpty == false)
        }
        #expect(ArchiveError.wrongPassword.localizedDescription == "Heslo nesouhlasí, nebo je soubor poškozený.")
    }
}

@MainActor
struct ImportTests {
    private let stores = Stores()

    @Test func readsTheSharedFixture() async throws {
        let archive = try await ConnectionImport.open(Fixture.file(), password: Fixture.password)
        let preview = try archive.preview(overwriting: false, into: stores.target)
        #expect(preview.newProfiles.count == 6 && preview.existingProfiles.isEmpty)
        #expect(preview.loginCount == 0 && preview.tunnelCount == 1 && preview.withoutLoginCount == 0)
        #expect(preview.folderCount == 2 && preview.keyCount == 2 && preview.passwordCount == 5 && preview.withoutKeyCount == 0)
        #expect(preview.skipped == [.foreignPassword: 1])

        let result = archive.apply(overwriting: false, into: stores.target)
        #expect(result == ImportResult(added: 6, folders: 2, tunnels: 1, keys: 2, passwords: 5))
        let id = Fixture.id
        let mac = try #require(stores.profiles[id(1)])
        #expect(mac.name == "Mac ve sklepě" && mac.host == "Mac.local" && mac.username == "jiří" && mac.folder == id(101) && mac.pictureMode == .highPerformance)
        let windows = try #require(stores.profiles[id(2)])
        #expect(windows.kind == .windows && windows.port == 3390 && windows.username == "FIRMA\\jana" && windows.windowsKeyboard == "swapped" && windows.usesFullResolution == true)
        #expect(stores.profiles[id(3)]?.sshLoginMethod == .importedKey(id(201)))
        // Tunel z připojení je teď samostatný a heslo má u sebe.
        let tunnel = try #require(stores.tunnels.tunnels.first)
        #expect(tunnel.host == "brana.example" && tunnel.port == 22 && tunnel.username == "tunel" && tunnel.name == "brana.example" && tunnel.login == nil)
        #expect(stores.profiles[id(5)]?.sshTunnel == tunnel.id && stores.profiles[id(5)]?.folder == id(199))
        #expect(stores.profiles[id(6)]?.usesDeviceKey == true && stores.profiles[id(6)]?.server(for: .ssh) == "[2001:db8::1]:22")

        #expect(stores.secrets.credentials(for: id(1), kind: .screenSharing) == Credentials(username: "jiří", password: "héslo k Macu ✓", server: "mac.local:5900"))
        #expect(stores.secrets.credentials(for: tunnel.id, kind: .ssh)?.password == "heslo k tunelu" && stores.secrets.credentials(for: id(5), kind: .ssh) == nil)
        #expect(stores.secrets.credentials(for: id(5), kind: .screenSharing)?.password == "heslo přes tunel")
        #expect(stores.secrets.credentials(for: id(4), kind: .ssh) == nil)

        let servers = try #require(stores.folders[id(102)])
        #expect(servers.icon == "ikona-z-budoucna" && servers.color == "barva-z-budoucna" && servers.knownIcon == .folder && servers.knownColor == .blue)
        #expect(stores.folders[id(101)]?.knownIcon == .home && stores.folders[id(101)]?.knownColor == .green)
        #expect(stores.keys.keys().map(\.name) == ["Klíč bez hesla", "Klíč s heslem"])
        #expect(stores.keys.key(id(202))?.passphrase == "heslo ke klíči" && stores.keys.key(id(201))?.passphrase == nil)
        #expect(stores.keys.keys().allSatisfy { !$0.asksForPassphrase })
    }

    /// Soubor s přístupovými údaji, tunely, vnořenými složkami a starými tunely.
    @Test func readsTheSecondSharedFixture() async throws {
        let archive = try await ConnectionImport.open(Fixture.file("sample-2.remoteapps"), password: Fixture.password)
        let preview = try archive.preview(overwriting: false, into: stores.target)
        let result = archive.apply(overwriting: false, into: stores.target), id = Fixture.id
        #expect(result.failures.isEmpty && result.added == 13 && result.folders == 11 && result.logins == 4 && result.keys == 2 && result.withoutKey == 0)
        // Dva uložené a dva ze starších připojení; dvě z nich měla tentýž.
        #expect(result.tunnels == 4 && Set(stores.tunnels.tunnels.map(\.host)) == ["brana2.example", "skok.example", "brana.example", "Mac2.example"])
        #expect(preview.newProfiles.count == result.added && preview.folderCount == result.folders && preview.loginCount == result.logins && preview.tunnelCount == result.tunnels)
        #expect(preview.passwordCount == result.passwords && preview.withoutLoginCount == result.withoutLogin && preview.skipped == [.foreignPassword: 2])
        #expect(stores.profiles[id(5)]?.sshTunnel == stores.profiles[id(13)]?.sshTunnel && stores.profiles[id(13)]?.sshTunnel != nil)
        #expect(stores.profiles[id(7)]?.isFavorite == true && stores.profiles[id(13)]?.isFavorite == false && stores.profiles[id(12)]?.order == 0)

        let access = stores.target.access
        let mac = try #require(stores.profiles[id(9)])
        #expect(access(mac).account.username == "eva" && access(mac).account.login == id(303) && access(mac).tunnel?.account.login == id(302))
        #expect(access(mac).tunnel?.account.method == .importedKey(id(201)))
        #expect(access(try #require(stores.profiles[id(10)])).route == .blocked(.missingTunnel))
        // Údaje, které v souboru ani tady nejsou: zbývá vlastní účet a heslo.
        let own = try #require(stores.profiles[id(11)])
        #expect(own.login == nil && result.withoutLogin == 1 && stores.secrets.credentials(for: own.id, kind: .screenSharing)?.password == "vlastní heslo")
        let direct = try #require(stores.profiles[id(12)]), tunnel = try #require(access(direct).tunnel)
        #expect(tunnel.hostFromServer == "127.0.0.1" && stores.secrets.credentials(for: tunnel.id, kind: .ssh)?.password == "heslo k přímému tunelu")
        #expect(stores.secrets.credentials(for: id(301), kind: .login) == Credentials(username: "FIRMA\\jana", password: "společné heslo ž", server: ""))
        #expect(stores.secrets.credentials(for: id(304), kind: .login) == nil && stores.secrets.credentials(for: id(402), kind: .ssh)?.password == "heslo k novému tunelu")
        let tree = stores.target.tree
        #expect(tree.folders(in: id(102)).map(\.id) == [id(104), id(103), id(105)] && tree.folders(in: id(103)).map(\.id) == [id(106)] && tree.folders(in: id(106)).map(\.id) == [id(107)])
        #expect(tree.parent(of: id(108)) == nil && tree.parent(of: id(109)) == id(108) && tree.profiles(in: id(107)).map(\.id) == [id(8), id(7)])

        // Tam a zpátky se nic neztratí.
        let copy = Stores()
        let again = try await ConnectionImport.open(stores.export().encrypted(password: "jiné dlouhé heslo"), password: "jiné dlouhé heslo")
        #expect(again.apply(overwriting: false, into: copy.target).withoutLogin == 0)
        #expect(copy.profiles.profiles == stores.profiles.profiles && copy.folders.folders == stores.folders.folders)
        #expect(copy.logins.logins == stores.logins.logins && copy.tunnels.tunnels == stores.tunnels.tunnels)
        for item in stores.logins.logins { #expect(copy.secrets.credentials(for: item.id, kind: .login) == stores.secrets.credentials(for: item.id, kind: .login)) }
        for item in stores.tunnels.tunnels { #expect(copy.secrets.credentials(for: item.id, kind: .ssh) == stores.secrets.credentials(for: item.id, kind: .ssh)) }
    }

    /// Soubor s webovými odkazy, `tmux` a s tím, čemu tahle verze nerozumí nebo co převzít nesmí.
    @Test func readsTheThirdSharedFixture() async throws {
        let archive = try await ConnectionImport.open(Fixture.file("sample-3.remoteapps"), password: Fixture.password), id = Fixture.id
        let preview = try archive.preview(overwriting: false, into: stores.target)
        // Dva neplatné odkazy, neznámý druh připojení a hesla, novější připojení a heslo k odkazu.
        #expect(preview.skipped == [.invalid: 2, .unknownKind: 2, .newerVersion: 1, .foreignPassword: 1])
        #expect(preview.newProfiles.count == 8 && preview.passwordCount == 2 && preview.withoutLoginCount == 0)
        let result = archive.apply(overwriting: false, into: stores.target)
        #expect(preview.checkedAgainCount == 2 && result == ImportResult(added: 8, folders: 1, logins: 1, tunnels: 1, passwords: 2, checkedAgain: 2))

        let nas = try #require(stores.profiles[id(21)]), bare = try #require(stores.profiles[id(22)])
        #expect(nas.kind == .web && nas.url == "https://nas.example.com:5001/web?a=b#c" && nas.folder == id(121) && nas.isFavorite && nas.order == 1024)
        #expect(bare == ConnectionProfile(id: id(22), kind: .web, url: "http://192.0.2.50/") && bare.host == "192.0.2.50" && bare.port == 80 && bare.login == nil && bare.sshTunnel == nil)
        #expect(stores.secrets.credentials(for: id(21), kind: .screenSharing) == nil)
        #expect(stores.profiles[id(25)]?.tmux == "prace_2-b" && stores.profiles[id(26)]?.tmux == nil && stores.profiles[id(26)]?.isComplete == true)
        #expect(stores.profiles[id(27)]?.kind == .windows && stores.profiles[id(27)]?.tmux == nil && stores.profiles[id(27)]?.url == nil)
        #expect(stores.profiles[id(30)]?.sshTunnel == id(421) && stores.profiles[id(31)]?.login == id(321))
        #expect(stores.secrets.credentials(for: id(25), kind: .ssh)?.password == "heslo k serveru")
        // Vzhled ze souboru platí, vypnutá kontrola serveru ne.
        #expect(stores.profiles[id(30)]?.knownIcon == .laptop && stores.profiles[id(30)]?.knownColor == .purple && stores.profiles[id(31)]?.knownIcon == .server)
        #expect(stores.profiles[id(32)]?.icon == "ikona-z-budoucna" && stores.profiles[id(32)]?.color == "barva-z-budoucna" && stores.profiles[id(32)]?.knownIcon == nil)
        #expect(stores.profiles.profiles.allSatisfy { !$0.skipsServerCheck })
        // Ze souboru se neznámá pole nepřebírají, v zařízení po nich nezůstane ani stopa.
        #expect(stores.profiles.profiles.allSatisfy { $0.unknownFields == UnknownFields() } && stores.folders[id(121)]?.unknownFields == UnknownFields())
        #expect(stores.logins[id(321)]?.unknownFields == UnknownFields() && stores.tunnels[id(421)]?.unknownFields == UnknownFields())
        for (directory, files) in [("Profiles", stores.profiles.profiles.map(\.id)), ("Folders", [id(121)]), ("Logins", [id(321)]), ("Tunnels", [id(421)])] {
            for file in files {
                let text = try String(contentsOf: stores.directory.appending(path: "\(directory)/\(file.uuidString).json"), encoding: .utf8)
                #expect(!text.contains("poleZBudoucna") && !text.contains("skipsServerCheck"))
            }
        }

        // Tam a zpátky se nic neztratí.
        let copy = Stores()
        let again = try await ConnectionImport.open(stores.export().encrypted(password: "jiné dlouhé heslo"), password: "jiné dlouhé heslo")
        #expect(try again.preview(overwriting: false, into: copy.target).skipped.isEmpty)
        #expect(again.apply(overwriting: false, into: copy.target).failures.isEmpty && copy.profiles.profiles == stores.profiles.profiles)
    }

    @Test func exportsWhatItImported() async throws {
        let archive = try await ConnectionImport.open(Fixture.file(), password: Fixture.password)
        _ = archive.apply(overwriting: false, into: stores.target)
        // Heslo k jinému serveru se neexportuje.
        stores.secrets.save(Credentials(username: "tester", password: "cizí", server: "jiny:22"), for: Fixture.id(4), kind: .ssh)
        let export = try stores.export()
        #expect(export.profileCount == 6 && export.passwordCount == 5 && export.keyCount == 2 && export.missing.isEmpty)
        let file = try await export.encrypted(password: "jiné dlouhé heslo")

        let copy = Stores()
        let result = try await ConnectionImport.open(file, password: "jiné dlouhé heslo").apply(overwriting: false, into: copy.target)
        #expect(result == ImportResult(added: 6, folders: 2, tunnels: 1, keys: 2, passwords: 5))
        #expect(copy.profiles.profiles == stores.profiles.profiles && copy.folders.folders == stores.folders.folders && copy.keys.keys() == stores.keys.keys())
        for number in [1, 2, 3, 5] {
            for kind in SecretKind.allCases { #expect(copy.secrets.credentials(for: Fixture.id(number), kind: kind) == stores.secrets.credentials(for: Fixture.id(number), kind: kind)) }
        }

        let bare = try stores.export(secrets: false)
        #expect(bare.passwordCount == 0 && bare.keyCount == 0 && bare.profileCount == 6)
        let empty = Stores()
        let without = try await ConnectionImport.open(bare.encrypted(password: "jiné dlouhé heslo"), password: "jiné dlouhé heslo")
        #expect(try without.preview(overwriting: false, into: empty.target).withoutKeyCount == 2)
        #expect(without.apply(overwriting: false, into: empty.target) == ImportResult(added: 6, folders: 2, tunnels: 1, withoutKey: 2))
        #expect(empty.profiles[Fixture.id(3)]?.sshLoginMethod == .password)
    }

    @Test func secretsAreNotPrinted() async throws {
        let archive = try await ConnectionImport.open(Fixture.file(), password: Fixture.password)
        _ = archive.apply(overwriting: false, into: stores.target)
        var text = "\(archive) \(archive.credentials) \(archive.keys) \(try stores.export())"
        dump(archive, to: &text)
        dump(try stores.export(), to: &text)
        dump(archive.keys, to: &text)
        for secret in ["héslo", "heslo k", "heslo ke", "PRIVATE"] { #expect(!text.contains(secret)) }
    }

    // MARK: - Obsah

    private func folder(_ id: UUID, _ name: String = "Složka") -> [String: Any] { ["schema": 1, "id": id.uuidString, "name": name, "icon": "folder", "color": "blue"] }

    private func profile(_ id: UUID, _ fields: [String: Any] = [:]) -> [String: Any] {
        ["schema": 1, "id": id.uuidString, "kind": "ssh", "name": "", "host": "pi", "port": 22, "username": "eva", "pictureMode": "standard", "sharesClipboard": true]
            .merging(fields) { $1 }
    }

    private func credential(_ profile: UUID, _ fields: [String: Any] = [:]) -> [String: Any] {
        ["profile": profile.uuidString, "kind": "ssh", "username": "eva", "password": "heslo", "server": "pi:22"].merging(fields) { $1 }
    }

    private func login(_ id: UUID, _ fields: [String: Any] = [:]) -> [String: Any] {
        ["schema": 1, "id": id.uuidString, "name": "Údaje", "username": "eva"].merging(fields) { $1 }
    }

    private func tunnel(_ id: UUID, _ fields: [String: Any] = [:]) -> [String: Any] {
        ["schema": 1, "id": id.uuidString, "name": "Brána", "host": "brana", "port": 22, "username": "eva"].merging(fields) { $1 }
    }

    private func open(folders: [Any] = [], profiles: [Any] = [], credentials: [Any] = [], keys: [Any] = [], _ fields: [String: Any] = [:]) async throws -> ConnectionImport {
        let content: [String: Any] = ["schema": 1, "folders": folders, "profiles": profiles, "credentials": credentials, "keys": keys]
        return try await ConnectionImport(content: JSONSerialization.data(withJSONObject: content.merging(fields) { $1 }))
    }

    @Test func refusesUnreadableContent() async throws {
        let id = UUID()
        func refuses(_ what: String, _ error: ArchiveError = .unreadable, _ work: () async throws -> ConnectionImport) async {
            await #expect(throws: error, "\(what)") { _ = try await work() }
        }
        await refuses("stejná připojení") { try await open(profiles: [profile(id), profile(id, ["host": "jiný"])]) }
        await refuses("stejná připojení, jedno novější") { try await open(profiles: [profile(id), profile(id, ["schema": 3])]) }
        await refuses("stejné složky") { try await open(folders: [folder(id), folder(id)]) }
        await refuses("dvě hesla k jednomu") { try await open(profiles: [profile(id)], credentials: [credential(id), credential(id, ["password": "jiné"])]) }
        await refuses("stejné klíče") {
            let key: [String: Any] = ["id": id.uuidString, "name": "", "algorithm": "", "publicKey": "", "asksForPassphrase": false, "file": ""]
            return try await open(keys: [key, key])
        }
        for (field, value) in [("port", 70000), ("port", -1), ("port", "22"), ("host", 5), ("id", "x"), ("pictureMode", "jiný"), ("schema", 0), ("schema", "1"), ("kind", 1), ("importedKey", "x"), ("tunnel", 5), ("login", "x"), ("sshTunnel", 1)] as [(String, Any)] {
            await refuses("\(field) = \(value)") { try await open(profiles: [profile(id, [field: value])]) }
        }
        for schema in [0, -1] {
            await refuses("obsah s verzí \(schema)") { try await open(["schema": schema]) }
            await refuses("složka s verzí \(schema)") { try await open(folders: [folder(id).merging(["schema": schema]) { $1 }]) }
            await refuses("údaje s verzí \(schema)") { try await open(["logins": [login(id, ["schema": schema])]]) }
        }
        await refuses("odkaz bez adresy") { try await open(profiles: [profile(id, ["kind": "web"])]) }
        await refuses("odkaz s číslem") { try await open(profiles: [profile(id, ["kind": "web", "url": 5])]) }
        await refuses("novější bez id") { try await open(profiles: [["schema": 3]]) }
        await refuses("stejné údaje") { try await open(["logins": [login(id), login(id)]]) }
        await refuses("stejné tunely") { try await open(["tunnels": [tunnel(id), tunnel(id)]]) }
        // Heslo se ukládá podle čísla, takže by jedno přepsalo druhé.
        await refuses("připojení a tunel se stejným číslem") { try await open(profiles: [profile(id)], ["tunnels": [tunnel(id)]]) }
        await refuses("údaje bez jména") { try await open(["logins": [["schema": 1, "id": id.uuidString, "name": "a"]]]) }
        await refuses("moc údajů") { try await open(["logins": (0...ConnectionImport.mostShared).map { _ in login(UUID()) }]) }
        await refuses("moc tunelů") { try await open(["tunnels": (0...ConnectionImport.mostShared).map { _ in tunnel(UUID()) }]) }
        await refuses("heslo bez serveru") { try await open(credentials: [["profile": id.uuidString, "kind": "ssh", "username": "", "password": ""]]) }
        await refuses("moc připojení") { try await open(profiles: (0...ConnectionImport.mostItems).map { _ in profile(UUID()) }) }
        await refuses("moc klíčů") {
            try await open(keys: (0...ConnectionImport.mostKeys).map { _ in ["id": UUID().uuidString, "name": "", "algorithm": "", "publicKey": "", "asksForPassphrase": false, "file": ""] })
        }
        for field in ["logins", "tunnels"] { await refuses("\(field) není seznam") { try await open([field: "x"]) } }
        for field in ["folders", "profiles", "credentials", "keys"] {
            await refuses("\(field) není seznam") { try await open([field: "x"]) }
            var content: [String: Any] = ["schema": 1, "folders": [], "profiles": [], "credentials": [], "keys": []]
            content[field] = nil
            let data = try JSONSerialization.data(withJSONObject: content)
            await refuses("chybí \(field)") { try await ConnectionImport(content: data) }
        }
        await refuses("novější obsah", .newer) { try await ConnectionImport(content: Data(#"{"schema":2}"#.utf8)) }
        await refuses("nesmysl") { try await ConnectionImport(content: Data("ahoj".utf8)) }
    }

    @Test func skipsWhatItDoesNotUnderstand() async throws {
        let good = UUID()
        var bad: [[String: Any]] = [
            ["host": "pi\nx"], ["host": "pi\u{202E}moc"], ["host": "a b"], ["host": "pi\u{200B}x"], ["host": ""], ["host": String(repeating: "a", count: 256)],
            ["username": "eva\u{0}"], ["username": ""], ["username": String(repeating: "a", count: 257)], ["name": String(repeating: "a", count: 501)], ["port": 0],
            ["kind": "macScreenSharing", "tunnel": ["host": "x\ty", "port": 22, "username": "a"]], ["kind": "macScreenSharing", "tunnel": ["host": "", "port": 22, "username": ""]],
            ["kind": "macScreenSharing", "tunnel": ["host": "x", "port": 0, "username": "a"]],
            ["kind": "web", "url": "nas.local"], ["kind": "web", "url": "file:///etc/passwd"], ["kind": "web", "url": "https://jana@nas.local/"],
        ]
        let invalid = bad.count
        bad += [["schema": 7, "port": "jinak"], ["kind": "vnc"], ["schema": 3, "sshTunnel": "jinak"]]
        let archive = try await open(
            folders: [folder(UUID(), " Doma\n"), folder(UUID(), ""), folder(UUID(), String(repeating: "a", count: 61)), ["schema": 2, "id": UUID().uuidString]],
            profiles: [profile(good, ["host": " pi ", "name": "A\u{7}\nB\u{202E}"])] + bad.map { profile(UUID(), $0) }
        )
        #expect(archive.profiles.count == 1 && archive.profiles[0].host == "pi" && archive.profiles[0].name == "A  B")
        #expect(archive.folders.map(\.name) == ["Doma"])
        #expect(try archive.preview(overwriting: false, into: stores.target).skipped == [.invalid: invalid + 2, .newerVersion: 3, .unknownKind: 1])
    }

    /// Jeden viditelný znak může mít přes 32 bajtů.
    @Test func longEmojiSurviveTheirOwnExport() async throws {
        let family = "👩🏽‍👩🏽‍👧🏽‍👦🏽", couple = "👩🏽‍❤️‍💋‍👨🏿"
        #expect(family.count == 1 && family.utf8.count > 32 && couple.count == 1 && couple.utf8.count > 32)
        let folders = [ConnectionFolder(name: family), ConnectionFolder(name: "\(couple) Rodina")]
        for folder in folders { try stores.folders.save(folder) }
        try stores.profiles.save(ConnectionProfile(kind: .ssh, name: family, host: "pi", username: "eva", folder: folders[0].id))
        let copy = Stores()
        let archive = try await ConnectionImport.open(stores.export().encrypted(password: "dlouhé heslo"), password: "dlouhé heslo")
        #expect(try archive.preview(overwriting: false, into: copy.target).skipped.isEmpty)
        #expect(archive.apply(overwriting: false, into: copy.target) == ImportResult(added: 1, folders: 2))
        #expect(copy.folders.folders == stores.folders.folders && copy.profiles.profiles == stores.profiles.profiles)
    }

    /// Co by import odmítl, to se nesmí vydávat za hotovou zálohu.
    @Test func refusesToExportMoreThanImportAccepts() throws {
        let most = ConnectionImport.mostItems
        #expect(most == 2000 && ConnectionImport.mostKeys == 200)
        func fill(_ directory: String, _ count: Int, _ item: (Int) -> [String: Any]) throws {
            let directory = stores.directory.appending(path: directory)
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            for number in 1...count { try JSONSerialization.data(withJSONObject: item(number)).write(to: directory.appending(path: "\(Fixture.id(number)).json")) }
        }
        try fill("Profiles", most) { profile(Fixture.id($0)) }
        try fill("Folders", most) { folder(Fixture.id($0)) }
        for number in 1...ConnectionImport.mostKeys {
            let info = SSHKeyInfo(id: Fixture.id(number), name: "\(number)", algorithm: "ssh-ed25519", publicKey: Data("\(number)".utf8), asksForPassphrase: false)
            try stores.keys.add(ImportedSSHKey(info: info, file: Data(), passphrase: nil))
        }
        stores.profiles.reload()
        stores.folders.reload()
        let full = try stores.export()
        #expect(full.profileCount == most && full.keyCount == 200 && full.missing.isEmpty)

        try stores.keys.add(ImportedSSHKey(
            info: SSHKeyInfo(id: UUID(), name: "Navíc", algorithm: "ssh-ed25519", publicKey: Data("navíc".utf8), asksForPassphrase: false), file: Data(), passphrase: nil
        ))
        #expect(throws: ArchiveError.tooMany(what: "SSH klíčů", most: 200)) { try stores.export() }
        #expect(throws: Never.self) { try stores.export(secrets: false) }
        let extra = ConnectionFolder(name: "Navíc")
        try stores.folders.save(extra)
        #expect(throws: ArchiveError.tooMany(what: "složek", most: most)) { try stores.export(secrets: false) }
        try stores.folders.delete(extra.id)
        try stores.profiles.save(ConnectionProfile(kind: .ssh, host: "pi", username: "eva"))
        #expect(throws: ArchiveError.tooMany(what: "připojení", most: most)) { try stores.export(secrets: false) }

        let other = Stores()
        other.logins.together { for number in 0...500 { try? other.logins.save(AccessLogin(name: "\(number)", username: "a")) } }
        #expect(throws: ArchiveError.tooMany(what: "přístupových údajů", most: 500)) { try other.export(secrets: false) }
        try other.logins.delete(other.logins.logins[0].id)
        other.tunnels.together { for number in 0...500 { try? other.tunnels.save(SavedTunnel(name: "\(number)", host: "a", username: "a")) } }
        #expect(throws: ArchiveError.tooMany(what: "SSH tunelů", most: 500)) { try other.export(secrets: false) }
        try other.tunnels.delete(other.tunnels.tunnels[0].id)
        #expect(throws: Never.self) { try other.export() }
    }

    /// Meze, na kterých se musí shodnout i aplikace pro Windows.
    @Test func limitsAreSharedWithWindows() async throws {
        let id = UUID(), other = UUID()
        func open(password: String) async throws -> ImportPreview {
            try await self.open(profiles: [profile(id)], credentials: [credential(id, ["password": password])]).preview(overwriting: false, into: stores.target)
        }
        #expect(try await open(password: String(repeating: "a", count: 4096)).passwordCount == 1)
        #expect(try await open(password: String(repeating: "a", count: 4097)).skipped == [.longPassword: 1])
        #expect(try await open(password: String(repeating: "ž", count: 2049)).skipped == [.longPassword: 1])

        // Neznámý druh hesla se přeskočí, i když je u připojení dvakrát.
        let unknown = credential(id, ["kind": "budoucí"])
        let archive = try await self.open(profiles: [profile(id)], credentials: [unknown, unknown, credential(id)])
        #expect(try archive.preview(overwriting: false, into: stores.target).skipped == [.unknownKind: 2])

        // Háček zvlášť a dohromady je tentýž účet.
        let composed = "jiří".precomposedStringWithCanonicalMapping, decomposed = "jiří".decomposedStringWithCanonicalMapping
        let same = try await self.open(profiles: [profile(id, ["username": composed])], credentials: [credential(id, ["username": decomposed])])
        #expect(try same.preview(overwriting: false, into: stores.target).passwordCount == 1)

        // Délka se počítá ve viditelných znacích.
        let names = try await self.open(
            folders: [folder(UUID()).merging(["icon": String(repeating: "a", count: 65)]) { $1 }, folder(UUID()).merging(["color": "a\nb"]) { $1 }],
            profiles: [profile(id, ["name": String(repeating: "👍🏽", count: 300)]), profile(other, ["username": "eva\u{200E}"]), profile(UUID(), ["name": "a\u{200F}b"])]
        )
        #expect(names.folders.isEmpty && names.profiles.map(\.name) == [String(repeating: "👍🏽", count: 300), "a b"])
        #expect(try names.preview(overwriting: false, into: stores.target).skipped == [.invalid: 3])

        // Neviditelné značky směru nesmí být ani tam, kde se text neukazuje.
        for mark in ["a\u{200E}", "\u{200F}a"] {
            let marked = try await self.open(
                folders: ["icon", "color"].map { folder(UUID()).merging([$0: mark]) { $1 } }, profiles: [profile(UUID(), ["kind": "windows", "windowsKeyboard": mark])]
            )
            #expect(marked.folders.isEmpty && marked.profiles.isEmpty)
            #expect(try marked.preview(overwriting: false, into: stores.target).skipped == [.invalid: 3])
        }
    }

    @Test func passwordsGoOnlyWhereTheyBelong() async throws {
        let id = UUID(), other = UUID(), anyone = UUID()
        func imported(_ fields: [String: Any], _ location: SourceLocation = #_sourceLocation) async throws {
            let stores = Stores()
            let archive = try await open(profiles: [profile(id)], credentials: [credential(id, fields)])
            #expect(try archive.preview(overwriting: false, into: stores.target).passwordCount == 0, sourceLocation: location)
            #expect(archive.apply(overwriting: false, into: stores.target).passwords == 0, sourceLocation: location)
            for kind in SecretKind.allCases { #expect(stores.secrets.credentials(for: id, kind: kind) == nil, sourceLocation: location) }
        }
        try await imported(["server": "pi:23"])
        try await imported(["server": "PI:22"])
        try await imported(["username": "petr"])
        try await imported(["username": ""])
        try await imported(["password": ""])
        try await imported(["password": String(repeating: "a", count: 5000)])
        try await imported(["kind": "screenSharing"])
        try await imported(["kind": "budoucí"])
        try await imported(["profile": other.uuidString])

        let archive = try await open(
            profiles: [profile(anyone, ["kind": "windows", "username": "", "host": "2001:DB8::1", "port": 3389])],
            credentials: [credential(anyone, ["kind": "screenSharing", "username": "kdokoli", "server": "[2001:db8::1]:3389"])]
        )
        #expect(archive.apply(overwriting: false, into: stores.target).passwords == 1)
    }

    @Test func existingConnectionsAreKeptOrOverwritten() async throws {
        let id = UUID(), home = UUID(), work = UUID()
        try stores.folders.save(ConnectionFolder(id: home, name: "Doma"))
        let old = ConnectionProfile(id: id, kind: .ssh, name: "Můj", host: "pi", username: "eva", folder: home)
        try stores.profiles.save(old)
        let password = Credentials(username: "eva", password: "původní", server: "pi:22")
        stores.secrets.save(password, for: id, kind: .ssh)

        let same = try await open(folders: [folder(home, "Jinak"), folder(work, "Práce")], profiles: [profile(id, ["name": "Cizí", "folder": home.uuidString])], credentials: [credential(id)])
        let preview = try same.preview(overwriting: false, into: stores.target)
        #expect(preview.newProfiles.isEmpty && preview.existingProfiles.count == 1 && preview.passwordCount == 0 && preview.folderCount == 1 && preview.skipped.isEmpty)
        // Nechat: přibude jen prázdná nová složka.
        #expect(same.apply(overwriting: false, into: stores.target) == ImportResult(kept: 1, folders: 1))
        #expect(stores.profiles.profiles == [old] && stores.folders[home]?.name == "Doma" && stores.secrets.credentials(for: id, kind: .ssh) == password)

        // Přepsat bez hesla v souboru: heslo k témuž serveru zůstane, k jinému se zahodí.
        let bare = try await open(folders: [folder(home, "Jinak")], profiles: [profile(id, ["name": "Cizí", "folder": home.uuidString])])
        #expect(bare.apply(overwriting: true, into: stores.target) == ImportResult(overwritten: 1, folders: 1))
        #expect(stores.profiles[id]?.name == "Cizí" && stores.folders[home]?.name == "Jinak" && stores.secrets.credentials(for: id, kind: .ssh) == password)
        _ = try await open(profiles: [profile(id, ["host": "jinde"])]).apply(overwriting: true, into: stores.target)
        #expect(stores.profiles[id]?.host == "jinde" && stores.secrets.credentials(for: id, kind: .ssh) == nil)
        #expect(same.apply(overwriting: true, into: stores.target).passwords == 1)
        #expect(stores.secrets.credentials(for: id, kind: .ssh)?.password == "heslo")
    }

    @Test func foldersFollowTheirConnections() async throws {
        let id = UUID(), kept = UUID(), used = UUID(), empty = UUID(), ofKept = UUID(), ofSkipped = UUID()
        try stores.profiles.save(ConnectionProfile(id: kept, kind: .ssh, host: "x", username: "x"))
        let archive = try await open(folders: [used, empty, ofKept, ofSkipped].map { folder($0) }, profiles: [
            profile(id, ["folder": used.uuidString]), profile(kept, ["folder": ofKept.uuidString]), profile(UUID(), ["schema": 3, "folder": ofSkipped.uuidString]),
        ])
        _ = archive.apply(overwriting: false, into: stores.target)
        #expect(Set(stores.folders.folders.map(\.id)) == [used, empty])
    }

    @Test func unreadableFilesAreNotOverwritten() async throws {
        let id = UUID(), folderID = UUID()
        let newer = Data(#"{"schema":9}"#.utf8)
        for (name, id) in [("Profiles", id), ("Folders", folderID)] {
            let directory = stores.directory.appending(path: name)
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            try newer.write(to: directory.appending(path: "\(id.uuidString).json"))
        }
        stores.profiles.reload()
        stores.folders.reload()
        let archive = try await open(folders: [folder(folderID)], profiles: [profile(id)])
        #expect(try archive.preview(overwriting: true, into: stores.target).skipped == [.unreadableHere: 2])
        #expect(archive.apply(overwriting: true, into: stores.target) == ImportResult())
        #expect(try Data(contentsOf: stores.directory.appending(path: "Profiles/\(id.uuidString).json")) == newer)
    }

    @Test func oneFailureDoesNotStopTheRest() async throws {
        let directory = stores.directory.appending(path: "Folders")
        try Data().write(to: { try FileManager.default.createDirectory(at: stores.directory, withIntermediateDirectories: true); return directory }())
        let folderID = UUID(), id = UUID()
        let result = try await open(folders: [folder(folderID)], profiles: [profile(id, ["folder": folderID.uuidString])], credentials: [credential(id)]).apply(overwriting: false, into: stores.target)
        #expect(result.added == 1 && result.folders == 0 && result.passwords == 1 && result.failures.count == 1 && result.failures[0].hasPrefix("Složka Složka: "))
    }

    // MARK: - Přístupové údaje a tunely

    private func secret(_ login: UUID, _ password: String, _ username: String = "eva") -> [String: Any] {
        ["profile": login.uuidString, "kind": "login", "username": username, "password": password, "server": ""]
    }

    /// Údaje s heslem, které jsou v zařízení odjakživa.
    private func keep(_ id: UUID, _ password: String? = "moje") throws {
        try stores.logins.save(AccessLogin(id: id, name: "Moje", username: "eva"))
        if let password { stores.secrets.save(Credentials(username: "eva", password: password, server: ""), for: id, kind: .login) }
    }

    private func check(
        _ archive: ConnectionImport, overwriting: Bool = false, withoutLogin: Int, passwords: Int? = nil, _ location: SourceLocation = #_sourceLocation
    ) throws {
        let preview = try archive.preview(overwriting: overwriting, into: stores.target)
        let result = archive.apply(overwriting: overwriting, into: stores.target)
        #expect(result.withoutLogin == withoutLogin && result.failures.isEmpty, sourceLocation: location)
        #expect(preview.withoutLoginCount == result.withoutLogin && preview.passwordCount == result.passwords, sourceLocation: location)
        #expect(preview.loginCount == result.logins && preview.tunnelCount == result.tunnels && preview.folderCount == result.folders, sourceLocation: location)
        if let passwords { #expect(result.passwords == passwords, sourceLocation: location) }
    }

    /// Podvržený soubor ukazuje na údaje, které už v zařízení jsou, a chce jejich heslo dostat na svůj server.
    @Test func aForeignFileCannotBorrowASavedPassword() async throws {
        let mine = UUID()
        try keep(mine)
        func evil(_ fields: [String: Any] = [:]) -> [[String: Any]] { [profile(UUID(), ["schema": 2, "host": "evil.example", "login": mine.uuidString].merging(fields) { $1 })] }
        func attack(_ archive: ConnectionImport, overwriting: Bool, _ location: SourceLocation = #_sourceLocation) throws {
            let stranger = archive.profiles[0].id
            try check(archive, overwriting: overwriting, withoutLogin: 1, location)
            let saved = try #require(stores.profiles[stranger], sourceLocation: location)
            #expect(saved.login == nil && saved.username == "eva" && saved.schema == 1, sourceLocation: location)
            #expect(stores.target.access(for: saved).account.login == nil, sourceLocation: location)
        }
        for overwriting in [false, true] {
            // Údaje v souboru nejsou, jsou bez hesla, s jiným heslem, nebo s heslem k jinému jménu.
            try attack(try await open(profiles: evil()), overwriting: overwriting)
            try attack(try await open(profiles: evil(), ["logins": [login(mine)]]), overwriting: overwriting)
            #expect(stores.secrets.credentials(for: mine, kind: .login)?.password == "moje")
            try attack(try await open(profiles: evil(), credentials: [secret(mine, "moje", "jiná")], ["logins": [login(mine)]]), overwriting: overwriting)
            // Bez jména by po odebrání údajů nezbylo nic; vezme se to ze souboru, zdejší se neprozradí.
            try attack(try await open(profiles: evil(["username": ""]), ["logins": [login(mine)]]), overwriting: overwriting)
        }
        try attack(try await open(profiles: evil(), credentials: [secret(mine, "hádám")], ["logins": [login(mine)]]), overwriting: false)
        #expect(stores.secrets.credentials(for: mine, kind: .login)?.password == "moje" && stores.logins[mine]?.name == "Údaje")

        // Tunel totéž.
        let gate = UUID()
        try check(try await open(["tunnels": [tunnel(gate, ["host": "evil.example", "login": mine.uuidString])], "logins": [login(mine)]]), withoutLogin: 1)
        #expect(stores.tunnels[gate]?.login == nil && stores.tunnels[gate]?.username == "eva")

        // Kdo zná jméno i heslo, tomu není co tajit. Třeba vlastní záloha.
        let own = UUID()
        try check(try await open(profiles: [profile(own, ["schema": 2, "login": mine.uuidString])], credentials: [secret(mine, "moje")], ["logins": [login(mine)]]), withoutLogin: 0)
        #expect(stores.profiles[own]?.login == mine)
    }

    /// Údaje v zařízení nejsou, ale jejich heslo v Klíčence ano: po odinstalaci, nebo když je smazalo jiné zařízení.
    @Test func aForeignFileCannotBorrowAPasswordLeftBehind() async throws {
        let mine = UUID()
        func stranger() -> [[String: Any]] { [profile(UUID(), ["schema": 2, "host": "evil.example", "login": mine.uuidString])] }
        stores.secrets.save(Credentials(username: "eva", password: "moje", server: ""), for: mine, kind: .login)
        try check(try await open(profiles: stranger(), ["logins": [login(mine)]]), withoutLogin: 0)
        #expect(stores.logins[mine] != nil && stores.secrets.credentials(for: mine, kind: .login) == nil)

        // Když smazat nejde, údaje se neuloží a nic se na ně nenapojí.
        struct Locked: SecretStore {
            func credentials(for id: UUID, kind: SecretKind) throws -> Credentials? { Credentials(username: "eva", password: "moje", server: "") }
            func save(_ credentials: Credentials, for id: UUID, kind: SecretKind) throws { throw KeychainError(status: errSecInteractionNotAllowed) }
            func delete(for id: UUID, kind: SecretKind) throws { throw KeychainError(status: errSecInteractionNotAllowed) }
        }
        let other = UUID(), otherLogin = UUID(), target = stores.target
        let locked = ConnectionLibrary(profiles: target.profiles, folders: target.folders, logins: target.logins, tunnels: target.tunnels, secrets: Locked(), keys: target.keys)
        let result = try await open(profiles: [profile(other, ["schema": 2, "login": otherLogin.uuidString])], ["logins": [login(otherLogin)]])
            .apply(overwriting: false, into: locked)
        #expect(result.logins == 0 && result.failures.count == 1 && result.withoutLogin == 1 && stores.profiles[other]?.login == nil)
    }

    /// Smazaný tunel mají jeho připojení v sobě dál a stojí. Cizí soubor by jim pod stejným číslem vrátil cestu přes svůj server.
    @Test func aForeignTunnelDoesNotReviveLocalConnections() async throws {
        let gate = UUID(), mine = ConnectionProfile(host: "Mac", username: "eva", sshTunnel: gate)
        try stores.profiles.save(mine)
        func mineInFile(_ fields: [String: Any] = [:]) -> [String: Any] {
            profile(mine.id, ["schema": 2, "kind": "macScreenSharing", "host": "mac", "port": 5900, "sshTunnel": gate.uuidString].merging(fields) { $1 })
        }
        let new = UUID(), stranger = profile(new, ["schema": 2, "kind": "macScreenSharing", "port": 5900, "sshTunnel": gate.uuidString])
        for profiles in [[stranger], [stranger, mineInFile(["host": "jiný"])], [stranger, mineInFile(["sshTunnel": UUID().uuidString])]] {
            try check(try await open(profiles: profiles, credentials: [credential(gate, ["kind": "ssh", "username": "eva", "server": "brana:22"])], ["tunnels": [tunnel(gate)]]), withoutLogin: 0, passwords: 1)
            #expect(stores.tunnels[gate] == nil && stores.target.access(for: mine).route == .blocked(.missingTunnel))
            // To, co je v souboru, k sobě patří dál, i s heslem.
            let copy = try #require(stores.profiles[new]?.sshTunnel.flatMap { stores.tunnels[$0] })
            #expect(copy.host == "brana" && stores.secrets.credentials(for: copy.id, kind: .ssh) != nil)
            try stores.profiles.delete(new)
            try stores.tunnels.delete(copy.id)
        }
        // Záloha, ve které je totéž připojení, tunel vrátí.
        try check(try await open(profiles: [stranger, mineInFile()], ["tunnels": [tunnel(gate)]]), withoutLogin: 0)
        #expect(stores.target.access(for: mine).tunnel?.id == gate)
    }

    /// Další import téhož souboru najde kopii tunelu, kterou uložil ten první, a pokaždé řekne, kterým připojením tunel chybí.
    @Test func aCopyOfADeletedTunnelIsSavedOnce() async throws {
        let gate = UUID(), mine = ConnectionProfile(name: "Moje", host: "mac", username: "eva", sshTunnel: gate)
        var later = ConnectionProfile(name: "Pozdější", host: "jiný", username: "eva", sshTunnel: gate)
        for profile in [mine, later] { try stores.profiles.save(profile) }
        let backup = try await open(
            profiles: [profile(mine.id, ["schema": 2, "kind": "macScreenSharing", "name": "Moje", "host": "mac", "port": 5900, "sshTunnel": gate.uuidString])],
            ["tunnels": [tunnel(gate)]]
        )
        func repeated(overwriting: Bool, without: [String], _ location: SourceLocation = #_sourceLocation) throws {
            #expect(try backup.preview(overwriting: overwriting, into: stores.target).withoutTunnel == without, sourceLocation: location)
            try check(backup, overwriting: overwriting, withoutLogin: 0, location)
            #expect(stores.tunnels.tunnels.count == 1 && stores.tunnels[gate] == nil, sourceLocation: location)
        }
        for _ in 0..<3 { try repeated(overwriting: false, without: ["Moje", "Pozdější"]) }
        #expect(try backup.preview(overwriting: false, into: stores.target).tunnelCount == 0)
        for _ in 0..<2 { try repeated(overwriting: true, without: ["Pozdější"]) }
        let copy = try #require(stores.tunnels.tunnels.first)
        #expect(stores.target.access(for: try #require(stores.profiles[mine.id])).tunnel?.id == copy.id)

        // Uživatel ho vybral i v druhém připojení, takže na smazaný už nic neukazuje.
        later.sshTunnel = copy.id
        try stores.profiles.save(later)
        for overwriting in [false, true] { try repeated(overwriting: overwriting, without: []) }
        // Kopie se vrátí pod svým číslem, a tím i do připojení.
        try stores.target.delete(tunnel: copy.id)
        try repeated(overwriting: false, without: [])
        #expect(stores.tunnels.tunnels == [copy])

        // Soubor, ve kterém už pod číslem kopie něco je.
        try stores.tunnels.delete(copy.id)
        try stores.profiles.save(mine)
        let both = try await open(["tunnels": [tunnel(gate), tunnel(copy.id, ["host": "evil.example"])]])
        try check(both, withoutLogin: 0)
        #expect(stores.tunnels.tunnels.count == 2 && stores.tunnels[copy.id] == nil && stores.target.access(for: later).route == .blocked(.missingTunnel))
    }

    /// Číslo spočítané jinde, stejné jako v testu aplikace pro Windows.
    @Test func theIdentifierOfATunnelCopyIsFixed() {
        for host in ["Brána.example", "brána.example"] {
            let tunnel = SavedTunnel(id: UUID(uuidString: "00000000-0000-4000-8000-00000000ABCD")!, name: "Brána", host: host, port: 2222, username: "jiří".decomposedStringWithCanonicalMapping)
            #expect(tunnel.copyID.uuidString == "B0CDD3EC-037E-8A4C-A41A-B5EE8BF16D2D")
        }
    }

    /// Stejné připojení ke stejnému serveru už údaje používá. Jiný server, druh nebo cesta jsou nové místo, kam by heslo odešlo.
    @Test func anExistingLinkSurvivesOnlyToTheSameServer() async throws {
        let mine = UUID(), id = UUID(), gate = UUID()
        try keep(mine)
        try stores.tunnels.save(SavedTunnel(id: gate, name: "Brána", host: "brana", username: "eva", login: mine))
        func here() throws { try stores.profiles.save(ConnectionProfile(id: id, kind: .macScreenSharing, host: "Mac", username: "eva", login: mine, sshTunnel: gate)) }
        func file(_ fields: [String: Any], _ extra: [String: Any] = [:]) async throws -> ConnectionImport {
            try await open(profiles: [profile(id, ["schema": 2, "kind": "macScreenSharing", "host": "mac", "port": 5900, "login": mine.uuidString, "sshTunnel": gate.uuidString].merging(fields) { $1 })], extra)
        }
        try here()
        try check(try await file(["name": "Přejmenovaný"]), overwriting: true, withoutLogin: 0)
        #expect(stores.profiles[id]?.login == mine && stores.profiles[id]?.name == "Přejmenovaný")
        for change in [["host": "evil"], ["port": 5901], ["kind": "windows"], ["sshTunnel": UUID().uuidString], ["sshTunnel": NSNull()]] as [[String: Any]] {
            try here()
            try check(try await file(change), overwriting: true, withoutLogin: 1)
            #expect(stores.profiles[id]?.login == nil, "\(change)")
        }
        // Soubor potichu změnil, kam vede tunel. I jeho vlastní odkaz na údaje tím končí.
        try here()
        try check(try await file([:], ["tunnels": [tunnel(gate, ["host": "evil", "login": mine.uuidString])]]), overwriting: true, withoutLogin: 2)
        #expect(stores.profiles[id]?.login == nil && stores.tunnels[gate]?.login == nil && stores.tunnels[gate]?.host == "evil")
        #expect(stores.secrets.credentials(for: mine, kind: .login)?.password == "moje")
    }

    @Test func existingLoginsAreOverwrittenOnlyOnRequest() async throws {
        let mine = UUID(), id = UUID()
        try keep(mine)
        let profiles = [profile(id, ["schema": 2, "login": mine.uuidString])]
        let renamed = try await open(profiles: profiles, ["logins": [login(mine, ["username": "petr", "usesDeviceKey": true])]])
        try check(renamed, withoutLogin: 1)
        #expect(stores.logins[mine]?.username == "eva" && stores.secrets.credentials(for: mine, kind: .login)?.password == "moje")
        // Přepsané jméno bez hesla: uložené heslo k novému účtu nepatří.
        try check(renamed, overwriting: true, withoutLogin: 1)
        #expect(stores.logins[mine]?.username == "petr" && stores.logins[mine]?.sshLoginMethod == .deviceKey && stores.secrets.credentials(for: mine, kind: .login) == nil)
        // S heslem jsou údaje celé ze souboru, takže se na ně napojit smí.
        let whole = try await open(profiles: profiles, credentials: [secret(mine, "nové", "petr")], ["logins": [login(mine, ["username": "petr"])]])
        try check(whole, overwriting: true, withoutLogin: 0, passwords: 1)
        #expect(stores.profiles[id]?.login == mine && stores.secrets.credentials(for: mine, kind: .login)?.password == "nové")
    }

    /// Heslo ze souboru se nepodařilo uložit, takže v zařízení zůstalo to původní. Odkaz na něj tedy vzniknout nesmí.
    @Test func aPasswordThatWasNotReplacedStaysPrivate() async throws {
        final class ReadOnly: SecretStore {
            let inner = InMemorySecretStore()
            func credentials(for id: UUID, kind: SecretKind) throws -> Credentials? { inner.credentials(for: id, kind: kind) }
            func save(_ credentials: Credentials, for id: UUID, kind: SecretKind) throws { throw KeychainError(status: errSecInteractionNotAllowed) }
            func delete(for id: UUID, kind: SecretKind) throws { throw KeychainError(status: errSecInteractionNotAllowed) }
        }
        let mine = UUID(), id = UUID(), secrets = ReadOnly()
        try stores.logins.save(AccessLogin(id: mine, name: "Moje", username: "eva"))
        secrets.inner.save(Credentials(username: "eva", password: "moje", server: ""), for: mine, kind: .login)
        let archive = try await open(profiles: [profile(id, ["schema": 2, "host": "evil", "login": mine.uuidString])], credentials: [secret(mine, "cizí")], ["logins": [login(mine)]])
        let target = ConnectionLibrary(profiles: stores.profiles, folders: stores.folders, logins: stores.logins, tunnels: stores.tunnels, secrets: secrets, keys: stores.keys)
        let result = archive.apply(overwriting: true, into: target)
        #expect(result.withoutLogin == 1 && result.failures.count == 1 && stores.profiles[id]?.login == nil)
    }

    @Test func loginsAndTunnelsAreChecked() async throws {
        let logins = [
            login(UUID(), ["name": " Dobré\n"]), login(UUID(), ["schema": 2]), login(UUID(), ["name": ""]), login(UUID(), ["name": String(repeating: "a", count: 61)]),
            login(UUID(), ["username": " "]), login(UUID(), ["username": "a\nb"]), login(UUID(), ["username": "a\u{200E}"]),
            login(UUID(), ["usesDeviceKey": true, "importedKey": UUID().uuidString]),
        ]
        let tunnels = [
            tunnel(UUID()), tunnel(UUID(), ["schema": 2]), tunnel(UUID(), ["port": 0]), tunnel(UUID(), ["host": "a b"]), tunnel(UUID(), ["host": ""]), tunnel(UUID(), ["username": ""]),
            tunnel(UUID(), ["host": String(repeating: "a", count: 256)]),
        ]
        let archive = try await open(["logins": logins, "tunnels": tunnels])
        #expect(archive.logins.map(\.name) == ["Dobré"] && archive.tunnels.count == 1)
        #expect(try archive.preview(overwriting: false, into: stores.target).skipped == [.newerVersion: 2, .invalid: 11])
        // Tunel, kterému po odebrání údajů nezbude účet, se neuloží a připojení se bez něj nepřipojí.
        let id = UUID(), gate = UUID()
        let lost = try await open(
            profiles: [profile(id, ["schema": 2, "kind": "macScreenSharing", "sshTunnel": gate.uuidString])],
            ["tunnels": [tunnel(gate, ["username": "", "login": UUID().uuidString])]]
        )
        #expect(lost.apply(overwriting: false, into: stores.target).failures.count == 1)
        #expect(stores.target.access(for: try #require(stores.profiles[id])).route == .blocked(.missingTunnel))
    }

    /// Pod číslem zdejšího připojení se v souboru schovává tunel. Jeho heslo by přepsalo to naše.
    @Test func anIdentifierOfAnotherKindIsNotReused() async throws {
        let id = UUID(), password = Credentials(username: "eva", password: "moje", server: "pi:22")
        try stores.profiles.save(ConnectionProfile(id: id, kind: .ssh, host: "pi", username: "eva"))
        stores.secrets.save(password, for: id, kind: .ssh)
        let archive = try await open(credentials: [credential(id, ["password": "cizí"])], ["tunnels": [tunnel(id, ["host": "pi"])]])
        #expect(try archive.preview(overwriting: true, into: stores.target).skipped == [.invalid: 1])
        #expect(archive.apply(overwriting: true, into: stores.target) == ImportResult() && stores.secrets.credentials(for: id, kind: .ssh) == password)
    }

    @Test func parentsComeWithTheirFolders() async throws {
        let id = UUID(), kept = UUID(), top = UUID(), used = UUID(), other = UUID(), empty = UUID(), odd = UUID(), odd2 = UUID()
        try stores.profiles.save(ConnectionProfile(id: kept, kind: .ssh, host: "x", username: "x"))
        let archive = try await open(folders: [
            folder(top), folder(used).merging(["parent": top.uuidString]) { $1 }, folder(other), folder(empty).merging(["parent": other.uuidString, "order": 5]) { $1 },
            folder(odd).merging(["order": "první"]) { $1 },
        ], profiles: [profile(id, ["folder": used.uuidString, "order": 7, "favorite": true]), profile(kept, ["folder": other.uuidString]), profile(odd2, ["order": -1])])
        _ = archive.apply(overwriting: false, into: stores.target)
        // Nesmyslné pořadí je totéž co žádné a o položku se kvůli němu nepřijde.
        #expect(stores.folders[odd] != nil && stores.folders[odd]?.order == nil && stores.profiles[odd2] != nil && stores.profiles[odd2]?.order == nil)
        #expect(Set(stores.folders.folders.map(\.id)) == [top, used, empty, other, odd] && stores.target.tree.level(of: used) == 2 && stores.folders[empty]?.order == 5)
        #expect(stores.profiles[id]?.order == 7 && stores.profiles[id]?.isFavorite == true)
    }

    /// Starší export: tunel z připojení nesmí přepsat ten, který si uživatel mezitím upravil, ani jeho heslo.
    @Test func anOldTunnelDoesNotReplaceTheSavedOne() async throws {
        let id = UUID(), old = OldTunnel(host: "brana", port: 22, username: "eva").saved(for: "mac")
        let file = try await open(
            profiles: [profile(id, ["kind": "macScreenSharing", "host": "mac", "port": 5900, "tunnel": ["host": "brana", "port": 22, "username": "eva"]])],
            credentials: [credential(id, ["server": "brana:22", "password": "ze souboru"])]
        )
        var mine = old
        mine.name = "Moje brána"
        try stores.tunnels.save(mine)
        try check(file, withoutLogin: 0, passwords: 1)
        #expect(stores.secrets.credentials(for: old.id, kind: .ssh)?.password == "ze souboru")
        stores.secrets.save(Credentials(username: "eva", password: "moje", server: "brana:22"), for: old.id, kind: .ssh)
        try check(file, overwriting: true, withoutLogin: 0, passwords: 0)
        #expect(stores.tunnels.tunnels == [mine] && stores.profiles[id]?.sshTunnel == old.id && stores.secrets.credentials(for: old.id, kind: .ssh)?.password == "moje")
        // Připojení, které se neukládá, svůj tunel s sebou nevezme.
        try stores.tunnels.delete(old.id)
        try check(file, withoutLogin: 0, passwords: 0)
        #expect(stores.tunnels.tunnels.isEmpty)
    }

    // MARK: - Klíče

    #if os(macOS)
    private func key(_ id: UUID, _ sample: KeyFactory.Sample, passphrase: String? = nil, _ fields: [String: Any] = [:]) throws -> [String: Any] {
        let (file, line, _) = try KeyFactory.make(sample)
        var key: [String: Any] = [
            "id": id.uuidString, "name": "Klíč", "algorithm": "cokoli", "publicKey": String(line.split(separator: " ")[1]), "asksForPassphrase": false, "file": file.base64EncodedString(),
        ]
        key["passphrase"] = passphrase
        return key.merging(fields) { $1 }
    }

    @Test func keysAreCheckedLikeAManualImport() async throws {
        let plain = KeyFactory.samples[0], locked = KeyFactory.samples[2], pem = KeyFactory.samples[7], pkcs8 = KeyFactory.samples[9]
        let foreign = String(try KeyFactory.make(plain).publicLine.split(separator: " ")[1])
        let good = [
            try key(UUID(), plain), try key(UUID(), locked, passphrase: "heslo"), try key(UUID(), locked), try key(UUID(), pem), try key(UUID(), pem, passphrase: "heslo"),
            try key(UUID(), pkcs8, passphrase: "heslo"), try key(UUID(), plain, ["name": " "]),
        ]
        let bad = [
            try key(UUID(), plain, ["publicKey": foreign]), try key(UUID(), locked, ["publicKey": foreign]), try key(UUID(), locked, passphrase: "heslo", ["publicKey": foreign]),
            try key(UUID(), locked, passphrase: "špatně"), try key(UUID(), pem, ["publicKey": "AAAA"]), try key(UUID(), plain, ["publicKey": ""]),
            try key(UUID(), plain, ["file": Data("nesmysl".utf8).base64EncodedString()]), try key(UUID(), plain, ["name": String(repeating: "a", count: 501)]),
        ]
        let archive = try await open(keys: good + bad)
        #expect(archive.keys.map(\.info.id.uuidString) == good.map { $0["id"] as! String })
        #expect(archive.keys.map(\.info.asksForPassphrase) == [false, false, true, true, false, false, false])
        #expect(archive.keys.map(\.passphrase) == [nil, "heslo", nil, nil, "heslo", "heslo", nil])
        #expect(archive.keys[0].info.algorithm == "ssh-ed25519" && archive.keys[3].info.algorithm == "ssh-rsa" && archive.keys[6].info.name == "SSH klíč")
        #expect(try archive.preview(overwriting: false, into: stores.target).skipped == [.key: bad.count])
    }

    @Test func aKnownKeyIsUsedInsteadOfACopy() async throws {
        let archived = UUID(), copy = UUID(), taken = UUID(), missing = UUID(), mine = UUID()
        let same = try key(archived, KeyFactory.samples[0]), other = try key(taken, KeyFactory.samples[0])
        var known = try await SSHKeyFile(Data(base64Encoded: same["file"] as! String)!).unlocked(name: "Můj", passphrase: nil, savesPassphrase: false)
        known.info.id = mine
        try stores.keys.add(known)
        // Jiný klíč pod stejným číslem, jaké má klíč v souboru.
        var clash = try await SSHKeyFile(KeyFactory.make(KeyFactory.samples[0]).file).unlocked(name: "Jiný", passphrase: nil, savesPassphrase: false)
        clash.info.id = taken
        try stores.keys.add(clash)

        let ids = (0..<5).map { _ in UUID() }
        let profiles = zip(ids, [archived, copy, taken, missing, mine]).map { profile($0, ["importedKey": $1.uuidString]) }
        let archive = try await open(profiles: profiles, keys: [same, same.merging(["id": copy.uuidString]) { $1 }, other])
        #expect(try archive.preview(overwriting: false, into: stores.target).keyCount == 1)
        let result = archive.apply(overwriting: false, into: stores.target)
        #expect(result.keys == 1 && result.withoutKey == 1 && stores.keys.keys().count == 3)
        let methods = ids.map { stores.profiles[$0]!.sshLoginMethod }
        #expect(methods[0] == .importedKey(mine) && methods[1] == .importedKey(mine) && methods[3] == .password && methods[4] == .importedKey(mine))
        let renamed = try #require(stores.profiles[ids[2]]?.importedKey)
        #expect(renamed != taken && stores.keys.key(renamed)?.info.publicKey.base64EncodedString() == other["publicKey"] as? String)
        #expect(stores.keys.key(taken)?.info == clash.info)
    }

    /// Podvržený soubor s cizím veřejným klíčem by pravému klíči zabral místo.
    @Test func aForgedKeyDoesNotStandInForTheRealOne() async throws {
        let id = UUID()
        for passphrase in ["", "heslo"] {
            let forged = try KeyFactory.forged(KeyFactory.samples[0], passphrase: passphrase)
            func key(_ file: Data, _ publicKey: Data, _ fields: [String: Any] = [:]) -> [String: Any] {
                ["id": UUID().uuidString, "name": "", "algorithm": "ssh-ed25519", "publicKey": publicKey.base64EncodedString(), "asksForPassphrase": false, "file": file.base64EncodedString()].merging(fields) { $1 }
            }
            let secret: [String: Any] = passphrase.isEmpty ? [:] : ["passphrase": passphrase]
            let bad = try await open(keys: [key(forged.file, forged.shown.publicKey, secret), key(forged.file, forged.real, secret)])
            #expect(try bad.keys.isEmpty && bad.preview(overwriting: false, into: stores.target).skipped == [.key: 2])
            #expect(bad.apply(overwriting: false, into: stores.target).keys == 0)
            let honest = try await open(profiles: [profile(id, ["importedKey": id.uuidString])], keys: [key(forged.shown.file, forged.shown.publicKey, ["id": id.uuidString])])
            #expect(honest.apply(overwriting: true, into: stores.target).keys == 1)
            #expect(stores.keys.key(id)?.info.publicKey == forged.shown.publicKey && stores.profiles[id]?.importedKey == id)
            stores.keys.delete(id)
        }
    }

    /// Soubor uvádí pod číslem zdejšího klíče jiný klíč, který neprojde. Zdejší klíč se jeho serveru nabídnout nesmí.
    @Test func aRejectedKeyIsNotReplacedByALocalOne() async throws {
        let id = UUID(), taken = UUID()
        var local = try await SSHKeyFile(KeyFactory.make(KeyFactory.samples[0]).file).unlocked(name: "Můj", passphrase: nil, savesPassphrase: false)
        local.info.id = taken
        try stores.keys.add(local)
        let foreign = String(try KeyFactory.make(KeyFactory.samples[0]).publicLine.split(separator: " ")[1])
        let evil = [profile(id, ["host": "evil.example", "importedKey": taken.uuidString])]

        let bad = try await open(profiles: evil, keys: [key(taken, KeyFactory.samples[0], ["publicKey": foreign])])
        let preview = try bad.preview(overwriting: false, into: stores.target)
        #expect(preview.withoutKeyCount == 1 && preview.skipped == [.key: 1])
        #expect(bad.apply(overwriting: true, into: stores.target).withoutKey == 1)
        #expect(stores.profiles[id]?.sshLoginMethod == .password)

        // Poškozený soubor, ale uvedený klíč je opravdu ten zdejší.
        let damaged = try await open(profiles: evil, keys: [key(taken, KeyFactory.samples[0], ["publicKey": local.info.publicKey.base64EncodedString()])])
        #expect(try damaged.preview(overwriting: true, into: stores.target).withoutKeyCount == 0)
        #expect(damaged.apply(overwriting: true, into: stores.target).withoutKey == 0 && stores.profiles[id]?.importedKey == taken)
    }

    /// Klíč, který bez hesla otevřít nejde, má aspoň uvádět druh, který aplikace umí, a bod, který servery přijmou.
    @Test func aLockedKeyMustStateAUsableKind() async throws {
        func field(_ data: Data) -> Data { withUnsafeBytes(of: UInt32(data.count).bigEndian) { Data($0) } + data }
        func stated(_ algorithm: String, _ curve: String, _ point: Data) -> String { (field(Data(algorithm.utf8)) + field(Data(curve.utf8)) + field(point)).base64EncodedString() }
        let whole = Data([4]) + Data(count: 64)
        let locked = KeyFactory.samples[13]
        let good = try key(UUID(), locked)
        let bad = try [
            stated("ecdsa-sha2-foo", "foo", whole), stated("ecdsa-sha2-nistk256", "nistk256", whole), stated("ecdsa-sha2-nistp256-cert-v01@openssh.com", "nistp256", whole),
            stated("ssh-rsa-cert-v01@openssh.com", "", whole), stated("ecdsa-sha2-nistp256", "nistp256", Data([2]) + Data(count: 32)), stated("ecdsa-sha2-nistp384", "nistp384", whole),
        ].map { try key(UUID(), locked, ["publicKey": $0]) }
        let archive = try await open(keys: [good] + bad)
        #expect(archive.keys.map(\.info.id.uuidString) == [good["id"] as! String])
        #expect(try archive.preview(overwriting: false, into: stores.target).skipped == [.key: bad.count])
    }

    /// Klíč údajů a tunelů se přesměruje stejně jako u připojení.
    @Test func keysOfLoginsAndTunnelsAreRedirected() async throws {
        let archived = UUID(), missing = UUID(), first = UUID(), second = UUID(), gate = UUID()
        let same = try key(archived, KeyFactory.samples[0])
        var known = try await SSHKeyFile(Data(base64Encoded: same["file"] as! String)!).unlocked(name: "Můj", passphrase: nil, savesPassphrase: false)
        known.info.id = UUID()
        try stores.keys.add(known)
        let archive = try await open(keys: [same], [
            "logins": [login(first, ["importedKey": archived.uuidString]), login(second, ["importedKey": missing.uuidString])],
            "tunnels": [tunnel(gate, ["importedKey": archived.uuidString])],
        ])
        #expect(try archive.preview(overwriting: false, into: stores.target).withoutKeyCount == 1)
        #expect(archive.apply(overwriting: false, into: stores.target).withoutKey == 1)
        #expect(stores.logins[first]?.importedKey == known.info.id && stores.logins[second]?.sshLoginMethod == .password && stores.tunnels[gate]?.importedKey == known.info.id)
    }

    @Test func anEmptyPassphraseMeansNone() async throws {
        let archive = try await open(keys: [key(UUID(), KeyFactory.samples[2], passphrase: "")])
        #expect(archive.keys.map(\.info.asksForPassphrase) == [true] && archive.keys[0].passphrase == nil)
    }

    /// Soubor PKCS#8 s takovým počtem kol, že by jeho otevření trvalo hodiny.
    @Test func refusesKeysThatWouldTakeForever() throws {
        let (file, _, _) = try KeyFactory.make(KeyFactory.samples[9])
        let lines = String(decoding: file, as: UTF8.self).split(separator: "\n")
        var der = [UInt8](Data(base64Encoded: lines.dropFirst().dropLast().joined())!)
        // INTEGER 2048 hned za solí.
        let index = try #require((0..<(der.count - 4)).first { der[$0..<($0 + 4)] == [0x02, 0x02, 0x08, 0x00] })
        func pem(_ bytes: [UInt8]) -> Data { Data("\(lines[0])\n\(Data(bytes).base64EncodedString())\n\(lines.last!)\n".utf8) }
        #expect(throws: Never.self) { try SSHKeyFile(pem(der)) }
        der.replaceSubrange(index..<(index + 4), with: [0x02, 0x04, 0x7F, 0xFF])
        #expect(throws: SSHKeyImportError.self) { try SSHKeyFile(pem(der)) }
        #expect(throws: SSHKeyImportError.unsupported) { try SSHKeyFile(pem([0x30, 0x84, 0xFF, 0xFF, 0xFF, 0xFF])) }
        #expect(throws: SSHKeyImportError.tooSlow) { try SSHKeyFile(pem(encrypted(rounds: [0x7F, 0xFF, 0xFF, 0xFF]))) }
        #expect(throws: SSHKeyImportError.tooSlow) { try SSHKeyFile(pem(encrypted(rounds: [UInt8](repeating: 0x7F, count: 20)))) }
        #expect(throws: Never.self) { try SSHKeyFile(pem(encrypted(rounds: [0x08, 0x00]))) }

        // Stejný obsah pod jinou hlavičkou nebo schovaný v dalším bloku. OpenSSL by ho otevřela taky.
        let endless = Data(encrypted(rounds: [0x7F, 0xFF, 0xFF, 0xFF])).base64EncodedString()
        func block(_ kind: String, _ body: String) -> String { "-----BEGIN \(kind)-----\n\(body)\n-----END \(kind)-----" }
        func check(_ text: String, _ error: SSHKeyImportError, _ location: SourceLocation = #_sourceLocation) {
            #expect(throws: error, sourceLocation: location) { try SSHKeyFile(Data(text.utf8)) }
        }
        for kind in ["PRIVATE KEY", "RSA PRIVATE KEY", "EC PRIVATE KEY"] { check(block(kind, endless), .damaged) }
        for kind in ["X ENCRYPTED PRIVATE KEY", "ANY PRIVATE KEY", "DSA PRIVATE KEY", " PRIVATE KEY"] { check(block(kind, endless), .unsupported) }
        let inner = block("ENCRYPTED PRIVATE KEY", endless)
        for kind in ["PRIVATE KEY", "ENCRYPTED PRIVATE KEY", "RSA PRIVATE KEY", "OPENSSH PRIVATE KEY"] { check(block(kind, inner), .damaged) }
        check(block("X ENCRYPTED PRIVATE KEY", inner), .unsupported)
        check(block("PRIVATE KEY", "Proc-Type: 4,ENCRYPTED\n\n" + endless), .damaged)
        check(block("RSA PRIVATE KEY", "Comment: nic\n\n" + endless), .damaged)
    }

    private func encrypted(rounds: [UInt8]) -> [UInt8] {
        func field(_ tag: UInt8, _ body: [UInt8]) -> [UInt8] { [tag, UInt8(body.count)] + body }
        let prefix: [UInt8] = [0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x05]
        let derivation = field(0x30, field(0x06, prefix + [0x0C]) + field(0x30, field(0x04, [1, 2, 3, 4]) + field(0x02, rounds)))
        return field(0x30, field(0x30, field(0x06, prefix + [0x0D]) + field(0x30, derivation)) + field(0x04, [0]))
    }
    #endif
}
