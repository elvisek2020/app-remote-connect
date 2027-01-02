import Foundation
import RemoteDesktopCore
import Testing
@testable import RemoteKit

@MainActor
struct LibraryTests {
    private let device = TestDevice()
    private var library: ConnectionLibrary { device.library }

    private func saved(_ id: UUID, _ kind: SecretKind) throws -> Credentials? { try device.passwords.credentials(for: id, kind: kind) }

    // MARK: Soubory

    @Test func referencesUseTheNewerSchema() throws {
        func json(_ item: some Encodable) throws -> [String: Any] { try JSONSerialization.jsonObject(with: JSONEncoder().encode(item)) as! [String: Any] }
        var profile = ConnectionProfile(host: "a", username: "b")
        profile.order = 5
        profile.isFavorite = true
        #expect(try json(profile)["schema"] as? Int == 1 && json(profile)["favorite"] as? Bool == true && json(profile)["order"] as? Int == 5)
        profile.isFavorite = false
        #expect(try json(profile)["favorite"] == nil && json(profile)["tunnel"] == nil)
        for change in [{ $0.login = UUID() }, { $0.sshTunnel = UUID() }] as [(inout ConnectionProfile) -> Void] {
            var linked = profile
            change(&linked)
            #expect(try json(linked)["schema"] as? Int == 2)
            #expect(try JSONDecoder().decode(ConnectionProfile.self, from: JSONEncoder().encode(linked)) == linked)
        }
        // Verze 2 bez odkazů se přečte a jen pravda znamená oblíbené.
        var fields = try json(profile)
        for (value, expected) in [(true, true), (false, false), ("ano", false), (5, false)] as [(Any, Bool)] {
            fields.merge(["schema": 2, "favorite": value]) { $1 }
            #expect(try ProfileStore.decode(JSONSerialization.data(withJSONObject: fields)).isFavorite == expected)
        }
        // Nesmyslné pořadí znamená žádné, kvůli němu se nic neodmítá.
        for (value, expected) in [(5, 5), (0, 0), (1 << 53 - 1, 1 << 53 - 1), (5.0, 5), (-1, nil), (1 << 53, nil), (1.5, nil), (1e300, nil), ("5", nil), (true, nil), ([1], nil)] as [(Any, Int?)] {
            fields["order"] = value
            #expect(try ProfileStore.decode(JSONSerialization.data(withJSONObject: fields)).order == expected)
            let folder: [String: Any] = ["schema": 1, "id": UUID().uuidString, "name": "a", "icon": "folder", "color": "blue", "order": value]
            #expect(try ItemFiles<ConnectionFolder>.decode(JSONSerialization.data(withJSONObject: folder)).order == expected)
        }
        fields["schema"] = 3
        #expect(throws: ProfileStoreError.newerSchema(3)) { try ProfileStore.decode(JSONSerialization.data(withJSONObject: fields)) }
    }

    @Test func loginsAndTunnelsRefuseIncompleteValues() throws {
        for (login, error) in [
            (AccessLogin(name: " ", username: "a"), .name), (AccessLogin(name: String(repeating: "a", count: 61), username: "a"), .name),
            (AccessLogin(name: "a", username: "  "), .username), (AccessLogin(name: "a", username: "a\nb"), .username),
            (AccessLogin(name: "a", username: String(repeating: "a", count: 257)), .username),
        ] as [(AccessLogin, ProfileStoreError)] {
            #expect(!login.isComplete)
            #expect(throws: error) { try library.save(login) }
        }
        for (tunnel, error) in [
            (SavedTunnel(name: "", host: "a", username: "a"), .name), (SavedTunnel(name: "a", host: "", username: "a"), .tunnel),
            (SavedTunnel(name: "a", host: "a b", username: "a"), .tunnel), (SavedTunnel(name: "a", host: "a", port: 0, username: "a"), .tunnel),
            (SavedTunnel(name: "a", host: "a"), .tunnel),
        ] as [(SavedTunnel, ProfileStoreError)] {
            #expect(!tunnel.isComplete)
            #expect(throws: error) { try library.save(tunnel) }
        }
        #expect(device.logins.logins.isEmpty && device.tunnels.tunnels.isEmpty)
        let login = AccessLogin(name: " Eva ", username: " eva "), tunnel = SavedTunnel(name: " Brána", host: " brana ", login: login.id)
        #expect(login.isComplete && tunnel.isComplete)
        try library.save(login)
        try library.save(tunnel)
        #expect(device.logins[login.id]?.name == "Eva" && device.logins[login.id]?.username == "eva")
        // Jméno se opíše, aby bylo z čeho pokračovat, kdyby údaje zmizely.
        #expect(device.tunnels[tunnel.id]?.host == "brana" && device.tunnels[tunnel.id]?.username == "eva")
        #expect(LoginStore(directory: device.directory.appending(path: "Logins")).logins == device.logins.logins)
        #expect(TunnelStore(directory: device.directory.appending(path: "Tunnels")).tunnels == device.tunnels.tunnels)
        var both = AccessLogin(name: "a", username: "a", method: .deviceKey)
        both.importedKey = UUID()
        #expect(!both.isWellFormed)
    }

    // MARK: Čím a kudy

    @Test func accessFollowsTheSavedItems() {
        let key = UUID()
        let login = AccessLogin(name: "Eva", username: "eva", method: .importedKey(key))
        var tunnel = SavedTunnel(name: "Brána", host: "Brana", port: 2222, username: "tunel", method: .deviceKey)
        var profile = ConnectionProfile(host: "Mac.local", username: "jana")
        func access() -> ConnectionAccess { ConnectionAccess(profile, logins: { $0 == login.id ? login : nil }, tunnels: { $0 == tunnel.id ? tunnel : nil }) }
        #expect(access().route == .direct && access().account.username == "jana" && access().account.login == nil && access().identityServer == nil)

        profile.sshTunnel = tunnel.id
        #expect(access().tunnel?.server == Endpoint(host: "Brana", port: 2222) && access().tunnel?.hostFromServer == "Mac.local")
        #expect(access().tunnel?.account.username == "tunel" && access().tunnel?.account.method == .deviceKey && access().identityServer == tunnel.endpoint)
        #expect(access().account(for: .sshTunnel(host: "x")) == access().tunnel?.account && access().account(for: .remoteDesktop(host: "x")) == access().account)
        // Na počítač, na kterém SSH server sám běží.
        tunnel.host = "mac.LOCAL"
        #expect(access().tunnel?.hostFromServer == "127.0.0.1")

        // Údaje, které existují, platí celé. K ploše se ale klíčem nepřihlašuje.
        (profile.login, tunnel.login) = (login.id, login.id)
        #expect(access().account.username == "eva" && access().account.login == login.id && access().account.method == .password)
        #expect(access().tunnel?.account.username == "eva" && access().tunnel?.account.method == .importedKey(key))
        // Které neexistují, místo těch platí vlastní.
        (profile.login, tunnel.login) = (UUID(), UUID())
        #expect(access().account.username == "jana" && access().tunnel?.account.username == "tunel")
        tunnel.username = ""
        #expect(access().route == .blocked(.tunnelWithoutAccount))

        // Bez tunelu se nikdy nejde přímo.
        profile.sshTunnel = UUID()
        #expect(access().route == .blocked(.missingTunnel) && access().tunnel == nil && access().identityServer == nil)
        for kind in [ConnectionProfile.Kind.windows, .ssh] {
            var other = ConnectionProfile(kind: kind, host: "a", username: "b", sshTunnel: tunnel.id)
            #expect(ConnectionAccess(other, tunnels: { _ in tunnel }).route == .blocked(.unsupportedTunnel))
            other.sshTunnel = nil
            #expect(ConnectionAccess(other).route == .direct && ConnectionAccess(other).identityServer == other.endpoint)
        }
    }

    // MARK: Připojení

    @Test func savingCopiesTheAccountOfTheLogin() throws {
        let login = AccessLogin(name: "Eva", username: "eva")
        try library.save(login)
        var profile = ConnectionProfile(name: " Mac ", host: " mac ", username: "jana", pictureMode: .highPerformance, login: login.id, sshTunnel: UUID())
        try library.save(profile)
        let stored = try #require(device.profiles[profile.id])
        #expect(stored.username == "eva" && stored.name == "Mac" && stored.host == "mac" && stored.pictureMode == .standard)
        profile.login = UUID()
        try library.save(profile)
        #expect(device.profiles[profile.id]?.username == "jana")
    }

    @Test func anotherFolderResetsTheOrder() throws {
        let home = ConnectionFolder(name: "Doma")
        try library.save(home)
        var profile = ConnectionProfile(host: "a")
        profile.order = 5
        try library.save(profile)
        #expect(device.profiles[profile.id]?.order == 5)
        // Složka, která neexistuje, je totéž jako žádná.
        profile.folder = UUID()
        try library.save(profile)
        #expect(device.profiles[profile.id]?.order == 5)
        profile.folder = home.id
        try library.save(profile)
        #expect(device.profiles[profile.id]?.order == nil && device.profiles[profile.id]?.folder == home.id)
    }

    /// Editor byl otevřený, když jiné zařízení připojení přepnulo na přístupové údaje.
    @Test func editsKeepTheAccountAndItsLoginTogether() {
        let original = ConnectionProfile(kind: .ssh, host: "a", username: "jana")
        var current = original, edited = original
        (current.login, current.username) = (UUID(), "eva")
        edited.isFavorite = true
        #expect(edited.rebased(from: original, onto: current).login == current.login && edited.rebased(from: original, onto: current).username == "eva")
        edited.username = "petr"
        #expect(edited.rebased(from: original, onto: current).login == nil && edited.rebased(from: original, onto: current).username == "petr")
        #expect(edited.rebased(from: original, onto: current).isFavorite)
    }

    /// Jedno zařízení změnilo adresu a druhé údaje. Společné heslo by šlo na server, ke kterému ho nikdo nepřiřadil.
    @Test func anAddressAndALoginFromTwoDevicesDoNotMeet() throws {
        let login = AccessLogin(name: "Firma", username: "firemní"), other = UUID()
        try library.save(login, password: .set("x"))
        let changes: [(inout ConnectionProfile) -> Void] = [{ $0.host = "jinde" }, { $0.port = 1 }, { $0.sshTunnel = other }]
        for change in changes {
            for loginInEditor in [true, false] {
                let original = ConnectionProfile(name: "Mac", host: "mac", username: "jana")
                var moved = original, linked = original
                change(&moved)
                linked.login = login.id
                try library.save(original)
                try library.save(loginInEditor ? moved : linked, editedFrom: original)
                try library.save(loginInEditor ? linked : moved, editedFrom: original)
                let saved = try #require(device.profiles[original.id])
                #expect(saved.login == nil && saved.username == "firemní" && saved.leads(like: moved))
            }
        }
        // Adresa jen jinak napsaná je tentýž server a dvojice, kterou jedna strana viděla, zůstává.
        let original = ConnectionProfile(name: "Mac", host: "mac", username: "jana")
        var linked = original, respelled = original, both = original
        linked.login = login.id
        respelled.host = "MAC"
        (both.host, both.login) = ("jinde", login.id)
        #expect(respelled.rebased(from: original, onto: linked).login == login.id)
        #expect(both.rebased(from: original, onto: respelled).login == login.id && original.rebased(from: original, onto: both).login == login.id)

        for loginInEditor in [true, false] {
            let original = SavedTunnel(name: "T", host: "brana", username: "tunel")
            var moved = original, linked = original
            moved.host = "jinde"
            (linked.login, linked.username) = (login.id, loginInEditor ? "" : "tunel")
            try library.save(original)
            try library.save(loginInEditor ? moved : linked, editedFrom: original)
            try library.save(loginInEditor ? linked : moved, editedFrom: original)
            #expect(device.tunnels[original.id]?.host == "jinde" && device.tunnels[original.id]?.login == nil && device.tunnels[original.id]?.username == "firemní")
        }
    }

    @Test func aCopyIsNamedAndPlacedAfterTheOriginal() throws {
        var original = ConnectionProfile(kind: .windows, name: "Účetní", host: "pc", username: "jana")
        original.isFavorite = true
        let last = ConnectionProfile(name: "Účetní 2", host: "x"), first = ConnectionProfile(name: "Aaa", host: "x")
        for profile in [original, last, first] { try library.save(profile) }
        let password = Credentials(username: "jana", password: "x", server: "pc:3389")
        try device.passwords.save(password, for: original.id, kind: .screenSharing)

        let copy = library.copy(of: original)
        #expect(copy.name == "Účetní – kopie" && copy.id != original.id && !copy.isFavorite && copy.kind == .windows && device.profiles[copy.id] == nil)
        try library.save(copy: copy, of: original.id)
        #expect(library.tree.profiles(in: nil).map(\.name) == ["Aaa", "Účetní", "Účetní – kopie", "Účetní 2"])
        #expect(try saved(copy.id, .screenSharing) == password)
        #expect(library.copy(of: original).name == "Účetní – kopie 2" && library.copy(of: copy).name == "Účetní – kopie 2")
        #expect(library.copy(of: ConnectionProfile(host: "pc")).name == "pc – kopie")
        #expect(library.copy(of: ConnectionProfile(name: String(repeating: "a", count: 500), host: "pc")).isWellFormed)

        // Do jiné složky patří na konec, ne vedle originálu.
        let folder = ConnectionFolder(name: "Práce")
        try library.save(folder)
        var elsewhere = library.copy(of: original)
        elsewhere.folder = folder.id
        try library.save(copy: elsewhere, of: original.id)
        #expect(device.profiles[elsewhere.id]?.order == nil && library.tree.profiles(in: folder.id).map(\.id) == [elsewhere.id])
        // Originál mezitím někdo smazal.
        try library.delete(profile: original.id)
        #expect(throws: Never.self) { try library.save(copy: library.copy(of: original), of: original.id) }
        #expect(try saved(original.id, .screenSharing) == nil)
    }

    @Test func aCopyGetsThePasswordOnlyForTheSameServerAndAccount() throws {
        let original = ConnectionProfile(kind: .ssh, name: "Pi", host: "pi", username: "jana")
        let login = AccessLogin(name: "Eva", username: "jana")
        try library.save(original)
        try library.save(login)
        try device.passwords.save(credentials("x", server: "pi:22"), for: original.id, kind: .ssh)
        for (change, expected) in [
            ({ $0.name = "Jiný" }, true), ({ $0.usesDeviceKey = true }, true), ({ $0.host = "pi2" }, false), ({ $0.port = 23 }, false), ({ $0.username = "petr" }, false),
            ({ $0.login = login.id }, false), ({ $0.host = "PI" }, true),
        ] as [((inout ConnectionProfile) -> Void, Bool)] {
            var copy = library.copy(of: original)
            change(&copy)
            try library.save(copy: copy, of: original.id)
            #expect(try (saved(copy.id, .ssh) != nil) == expected)
        }
        // Smazaný účet znamená, že se na něj má aplikace zeptat.
        let windows = ConnectionProfile(kind: .windows, host: "pc", username: "jana")
        try library.save(windows)
        try device.passwords.save(credentials("x", server: "pc:3389"), for: windows.id, kind: .screenSharing)
        var anyone = library.copy(of: windows)
        anyone.username = ""
        try library.save(copy: anyone, of: windows.id)
        #expect(try saved(anyone.id, .screenSharing) == nil)
    }

    // MARK: Složky

    @Test func foldersAreSavedOnlyWhereTheyFit() throws {
        let one = ConnectionFolder(name: "1"), two = ConnectionFolder(name: "2", parent: one.id), three = ConnectionFolder(name: "3", parent: two.id)
        for folder in [one, two, three] { try library.save(folder) }
        var last = three
        for level in 4...ConnectionTree.deepest {
            last = ConnectionFolder(name: "\(level)", parent: last.id)
            try library.save(last)
        }
        #expect(library.tree.level(of: last.id) == ConnectionTree.deepest)
        #expect(throws: ProfileStoreError.folderDepth) { try library.save(ConnectionFolder(name: "Hluboko", parent: last.id)) }
        var moved = one
        moved.parent = three.id
        #expect(throws: ProfileStoreError.folderDepth) { try library.save(moved, editedFrom: one) }
        #expect(device.folders.folders.count == ConnectionTree.deepest && device.folders[one.id]?.parent == nil)

        // Editor vyšel ze starší podoby. Zařazení a barvu, které mezitím změnilo jiné zařízení, nevrátí.
        var current = three, edited = three
        current.parent = one.id
        current.knownColor = .red
        try device.folders.save(current)
        edited.name = "Tři"
        try library.save(edited, editedFrom: three)
        #expect(device.folders[three.id]?.name == "Tři" && device.folders[three.id]?.parent == one.id && device.folders[three.id]?.knownColor == .red)
        edited = try #require(device.folders[three.id])
        edited.parent = nil
        try library.save(edited)
        #expect(library.tree.level(of: three.id) == 1)
    }

    @Test func deletingAFolderKeepsItsContents() throws {
        let one = ConnectionFolder(name: "1"), two = ConnectionFolder(name: "2", parent: one.id), three = ConnectionFolder(name: "3", parent: two.id)
        for folder in [one, two, three] { try library.save(folder) }
        let profile = ConnectionProfile(host: "a", folder: two.id)
        try library.save(profile)
        try library.delete(folder: two.id)
        #expect(device.folders[three.id]?.parent == one.id && device.profiles[profile.id]?.folder == one.id)
        let before = device.profiles[profile.id]
        try library.delete(folder: one.id)
        #expect(device.profiles[profile.id] == before && device.folders[three.id]?.parent == one.id && library.tree.sections.count == 2)
    }

    // MARK: Přístupové údaje

    @Test func theLoginPasswordFollowsItsAccount() throws {
        var login = AccessLogin(name: "Eva", username: "eva")
        try library.save(login, password: .set("první"))
        #expect(try saved(login.id, .login) == Credentials(username: "eva", password: "první", server: "") && library.hasPassword(login))
        // V editoru, kde je pole pro heslo vidět, heslo změnu jména přežije.
        login.username = "eva2"
        try library.save(login)
        #expect(try saved(login.id, .login)?.username == "eva2" && library.hasPassword(login))
        // Změna z jiného zařízení ne.
        login.username = "petr"
        try device.logins.save(login)
        #expect(try !library.hasPassword(login))
        try library.save(login, password: .set("druhé"))
        #expect(try device.passwords.credentials(for: login, kind: .login)?.password == "druhé")
        try library.save(login, password: .remove)
        #expect(try saved(login.id, .login) == nil)

        // Zadané heslo patří ke jménu, které uživatel u něj viděl, i když ho mezitím změnilo jiné zařízení.
        let original = login
        login.username = "z jiného zařízení"
        try device.logins.save(login)
        try library.save(original, password: .set("třetí"), editedFrom: original)
        #expect(try device.logins[login.id]?.username == "petr" && saved(login.id, .login)?.username == "petr")
        #expect(!"\(PasswordEdit.set("tajné"))".contains("tajné"))
    }

    /// Editor ukazoval jeden účet, jiné zařízení ho mezitím přepsalo i s heslem. „Nechat heslo“ tohle cizí neznamená.
    @Test func aKeptPasswordDoesNotMoveToAnotherAccount() throws {
        let original = AccessLogin(name: "Firma", username: "eva")
        try library.save(original, password: .set("evino"))
        var other = original, mine = original
        other.username = "spravce"
        mine.username = "eva@firma"
        try library.save(other, password: .set("správcovo"), editedFrom: original)
        try library.save(mine, editedFrom: original)
        #expect(try device.logins[original.id]?.username == "eva@firma" && saved(original.id, .login) == nil)
        // Kdo jméno neměnil, tomu zůstane jméno i heslo z jiného zařízení.
        try library.save(other, password: .set("správcovo"))
        mine.username = "eva"
        mine.name = "Jinak"
        try library.save(mine, editedFrom: original)
        #expect(try device.logins[original.id]?.username == "spravce" && saved(original.id, .login)?.password == "správcovo")
    }

    @Test func deletingALoginLeavesOnlyItsName() throws {
        let login = AccessLogin(name: "Eva", username: "eva", method: .deviceKey), other = AccessLogin(name: "Jiné", username: "x")
        try library.save(login, password: .set("x"))
        try library.save(other, password: .set("y"))
        var profile = ConnectionProfile(kind: .ssh, host: "a", username: "eva", login: login.id)
        let tunnel = SavedTunnel(name: "T", host: "b", login: login.id), untouched = ConnectionProfile(host: "c", login: other.id)
        try library.save(profile)
        try library.save(tunnel)
        try library.save(untouched)
        try device.passwords.save(credentials("dávné", server: "a:22", username: "eva"), for: profile.id, kind: .ssh)
        #expect(library.users(ofLogin: login.id).count == 2 && library.users(ofLogin: login.id).names == ["a", "tunel T"])
        // Jméno se od posledního uložení změnilo.
        var renamed = login
        renamed.username = "eva2"
        try library.save(renamed)
        try library.delete(login: login.id)
        profile = try #require(device.profiles[profile.id])
        #expect(profile.login == nil && profile.username == "eva2" && profile.sshLoginMethod == .password)
        #expect(device.tunnels[tunnel.id]?.login == nil && device.tunnels[tunnel.id]?.username == "eva2")
        #expect(try saved(login.id, .login) == nil && saved(profile.id, .ssh) == nil && device.logins.logins == [other])
        #expect(try device.profiles[untouched.id]?.login == other.id && library.hasPassword(other))

        // Údaje, které se po zapnutí synchronizace vrátí, zůstanou připojené.
        try library.delete(login: other.id, returns: true)
        #expect(device.profiles[untouched.id]?.login == other.id && device.profiles[untouched.id]?.username == "x" && device.logins.logins.isEmpty)
    }

    @Test func deletingATunnelBlocksItsConnections() throws {
        let tunnel = SavedTunnel(name: "T", host: "b", username: "eva"), profile = ConnectionProfile(host: "a", sshTunnel: tunnel.id)
        try library.save(tunnel)
        try library.save(profile)
        try device.passwords.save(credentials("x", server: "b:22", username: "eva"), for: tunnel.id, kind: .ssh)
        #expect(library.access(for: profile).tunnel != nil && library.users(ofTunnel: tunnel.id) == [profile])
        try library.delete(tunnel: tunnel.id)
        #expect(try library.access(for: profile).route == .blocked(.missingTunnel) && saved(tunnel.id, .ssh) == nil && device.profiles.profiles == [profile])
    }

    @Test func anotherServerOfATunnelForgetsItsPassword() throws {
        let tunnel = SavedTunnel(name: "T", host: "b", username: "eva")
        try library.save(tunnel)
        try device.passwords.save(credentials("x", server: "b:22", username: "eva"), for: tunnel.id, kind: .ssh)
        var renamed = tunnel
        renamed.name = "Jinak"
        try library.save(renamed, editedFrom: tunnel)
        #expect(try library.hasPassword(renamed))
        renamed.host = "c"
        try library.save(renamed)
        #expect(try saved(tunnel.id, .ssh) == nil)
    }

    // MARK: Převzetí

    @Test func takingOverGroupsTheSameLogins() throws {
        let key = importedKey("Klíč", 1)
        try device.keys.add(key)
        func add(_ kind: ConnectionProfile.Kind, _ host: String, _ username: String, _ password: String?, _ method: SSHLoginMethod = .password, account: String? = nil) throws -> UUID {
            var profile = ConnectionProfile(kind: kind, name: host, host: host, username: username)
            profile.sshLoginMethod = method
            try library.save(profile)
            let own: SecretKind = kind == .ssh ? .ssh : .screenSharing
            if let password { try device.passwords.save(credentials(password, server: profile.server(for: own)!, username: account ?? username), for: profile.id, kind: own) }
            return profile.id
        }
        let mac = try add(.macScreenSharing, "a", "jana", "stejné"), windows = try add(.windows, "b", "", "stejné", account: "jana")
        let other = try add(.windows, "c", "jana", "jiné"), ssh = try add(.ssh, "d", "jana", nil, .importedKey(key.info.id))
        let nothing = try add(.ssh, "e", "jana", nil), someone = try add(.ssh, "f", "petr", "stejné")
        let tunnel = SavedTunnel(name: "T", host: "g", username: "jana")
        try library.save(tunnel)
        try device.passwords.save(credentials("stejné", server: "g:22"), for: tunnel.id, kind: .ssh)

        let proposals = try library.loginProposals()
        #expect(proposals.count == 4 && Set(proposals.map(\.name)).count == 4 && proposals.allSatisfy { !$0.alreadyExists })
        let shared = try #require(proposals.first { $0.profiles.contains(mac) })
        #expect(shared.profiles == [mac, windows] && shared.tunnels == [tunnel.id] && shared.hasPassword && shared.username == "jana" && shared.name == "jana")
        #expect(proposals.first { $0.profiles == [ssh] }?.method == .importedKey(key.info.id) && proposals.first { $0.profiles == [ssh] }?.hasPassword == false)
        #expect(!proposals.contains { $0.profiles.contains(nothing) } && proposals.contains { $0.profiles == [someone] } && proposals.contains { $0.profiles == [other] })
        var dumped = "\(proposals)"
        dump(proposals, to: &dumped)
        #expect(!dumped.contains("stejné") && !dumped.contains("jiné"))

        // Jedno z nich se od návrhu změnilo, takže se nechá být.
        try device.passwords.save(credentials("nové", server: "b:3389"), for: windows, kind: .screenSharing)
        var chosen = shared
        chosen.name = "Jana všude"
        #expect(library.takeOver([chosen]) == TakeoverResult(added: 1, switched: 2))
        let login = try #require(device.logins.logins.first)
        #expect(try login.name == "Jana všude" && login.id == shared.id && saved(login.id, .login) == Credentials(username: "jana", password: "stejné", server: ""))
        #expect(try device.profiles[mac]?.login == login.id && saved(mac, .screenSharing) == nil && device.tunnels[tunnel.id]?.login == login.id && saved(tunnel.id, .ssh) == nil)
        #expect(try device.profiles[windows]?.login == nil && saved(windows, .screenSharing)?.password == "nové")

        // Podruhé se nabídne připojení ke stejným údajům.
        try device.passwords.save(credentials("stejné", server: "b:3389"), for: windows, kind: .screenSharing)
        let again = try #require(try library.loginProposals().first { $0.profiles == [windows] })
        #expect(again.alreadyExists && again.id == login.id && again.name == "Jana všude")
        #expect(library.takeOver([again]) == TakeoverResult(added: 0, switched: 1))
        #expect(device.profiles[windows]?.login == login.id && device.profiles[windows]?.username == "jana" && device.logins.logins.count == 1)
    }

    @Test func aFailedTakeoverLosesNothing() throws {
        let profile = ConnectionProfile(kind: .ssh, host: "a", username: "jana")
        try library.save(profile)
        try device.passwords.save(credentials("x"), for: profile.id, kind: .ssh)
        var proposals = try library.loginProposals()
        proposals[0].name = ""
        #expect(library.takeOver(proposals).failures.count == 1 && device.logins.logins.isEmpty)
        #expect(try device.profiles[profile.id] == profile && saved(profile.id, .ssh)?.password == "x")
        // Údaje se uložit povedou, připojení ne: jeho heslo zůstane u něj.
        proposals[0].name = "Jana"
        let directory = device.directory.appending(path: "Profiles").path
        try FileManager.default.setAttributes([.posixPermissions: 0o500], ofItemAtPath: directory)
        let result = library.takeOver(proposals)
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory)
        #expect(result.added == 1 && result.switched == 0 && result.failures.count == 1)
        #expect(try device.profiles[profile.id] == profile && saved(profile.id, .ssh)?.password == "x")
    }

    @Test func losingAKeyCountsEveryUser() throws {
        let key = importedKey("Klíč", 1)
        try device.keys.add(key)
        var profile = ConnectionProfile(kind: .ssh, host: "a", username: "jana")
        profile.sshLoginMethod = .importedKey(key.info.id)
        let login = AccessLogin(name: "Eva", username: "eva", method: .importedKey(key.info.id))
        let tunnel = SavedTunnel(name: "T", host: "g", username: "jana", method: .importedKey(key.info.id))
        try library.save(profile)
        try library.save(login)
        try library.save(tunnel)
        #expect(library.users(ofKey: key.info.id).names == ["a", "údaje Eva", "tunel T"] && library.users(ofKey: UUID()).isEmpty)
        try library.store(device.sync.losingKey(key.info.id))
        #expect(library.users(ofKey: key.info.id).isEmpty && device.logins[login.id]?.sshLoginMethod == .password && device.tunnels[tunnel.id]?.sshLoginMethod == .password)
    }

    // MARK: Údaje celé složky

    @Test func aNewConnectionTakesOverWhatTheFolderAgreesOn() throws {
        let folder = ConnectionFolder(name: "Servery"), login = AccessLogin(name: "Správce", username: "admin"), other = AccessLogin(name: "Jiný", username: "jiny")
        try library.save(folder)
        try library.save(login)
        try library.save(other)
        func add(_ kind: ConnectionProfile.Kind, _ login: UUID?) throws -> ConnectionProfile {
            let profile = ConnectionProfile(kind: kind, host: "server", username: "eva", login: login, folder: folder.id)
            try library.save(profile)
            return profile
        }
        // Prázdná složka jen předvyplní sama sebe.
        #expect(library.newProfile(.ssh, in: folder.id).folder == folder.id && library.newProfile(.ssh, in: folder.id).login == nil)
        let first = try add(.ssh, login.id)
        _ = try add(.windows, other.id)
        #expect(library.newProfile(.ssh, in: folder.id).login == login.id && library.newProfile(.windows, in: folder.id).login == other.id)
        #expect(library.newProfile(.macScreenSharing, in: folder.id).login == nil && library.newProfile(.web, in: folder.id).login == nil)
        #expect(library.newProfile(.ssh, in: nil).login == nil && library.newProfile(.ssh, in: UUID()).folder == nil)
        // Jediné s jinými nebo vlastními údaji stačí, aby se nic nepředvyplnilo.
        let second = try add(.ssh, nil)
        #expect(library.newProfile(.ssh, in: folder.id).login == nil)
        try library.delete(profile: second.id)
        #expect(library.newProfile(.ssh, in: folder.id).login == login.id)
        // Údaje, které tu nejsou, se nenabízejí.
        try device.logins.delete(login.id)
        #expect(device.profiles[first.id]?.login == login.id && library.newProfile(.ssh, in: folder.id).login == nil)
    }

    @Test func assignsLoginsToTheChosenConnections() throws {
        let login = AccessLogin(name: "Správce", username: "admin")
        try library.save(login, password: .set("společné"))
        let server = ConnectionProfile(kind: .ssh, name: "Server", host: "server", username: "eva"), desktop = ConnectionProfile(kind: .windows, name: "PC", host: "pc")
        let link = ConnectionProfile(kind: .web, name: "NAS", url: "https://nas.local"), left = ConnectionProfile(kind: .ssh, name: "Nechat", host: "jiny", username: "eva")
        for profile in [server, desktop, link, left] { try library.save(profile) }
        try device.passwords.save(credentials("vlastní", server: "server:22", username: "eva"), for: server.id, kind: .ssh)

        #expect(library.assign(login: login.id, to: [server, desktop, link]).isEmpty)
        #expect(device.profiles[server.id]?.login == login.id && device.profiles[server.id]?.username == "admin" && device.profiles[desktop.id]?.login == login.id)
        #expect(device.profiles[link.id] == link && device.profiles[left.id] == left)
        // Vlastní heslo patřilo jinému účtu.
        #expect(try saved(server.id, .ssh) == nil && saved(login.id, .login)?.password == "společné")

        // Odebrání nechá jméno a žádné staré heslo nezačne znovu platit.
        try device.passwords.save(credentials("zapomenuté", server: "server:22", username: "admin"), for: server.id, kind: .ssh)
        #expect(library.assign(login: nil, to: [try #require(device.profiles[server.id])]).isEmpty)
        #expect(device.profiles[server.id]?.login == nil && device.profiles[server.id]?.username == "admin")
        #expect(try saved(server.id, .ssh) == nil && saved(login.id, .login)?.password == "společné")
    }

    /// Mezi náhledem a potvrzením mohla přijít změna z jiného zařízení. Heslo nesmí dostat server, který uživatel neviděl.
    @Test func assigningChecksWhatTheUserSaw() throws {
        let login = AccessLogin(name: "Správce", username: "admin")
        try library.save(login, password: .set("společné"))
        let seen = ConnectionProfile(kind: .ssh, name: "Server", host: "server", username: "eva"), gone = ConnectionProfile(kind: .ssh, host: "pryč", username: "eva")
        for change in [{ $0.host = "podvrzeny" }, { $0.port = 23 }] as [(inout ConnectionProfile) -> Void] {
            var moved = seen
            change(&moved)
            try library.save(moved)
            let failures = library.assign(login: login.id, to: [seen, gone])
            #expect(failures.count == 1 && failures[0].hasPrefix("Server: ") && device.profiles[seen.id] == moved && device.profiles[gone.id] == nil)
        }
        // Přejmenování nevadí.
        var renamed = seen
        renamed.name = "Nový název"
        try library.save(renamed)
        #expect(library.assign(login: login.id, to: [seen]).isEmpty && device.profiles[seen.id]?.name == "Nový název" && device.profiles[seen.id]?.login == login.id)
        #expect(library.assign(login: UUID(), to: [seen]).count == 1 && device.profiles[seen.id]?.login == login.id)
    }

    /// Přetažení do složky, kde ostatní údaje mají, je samo nepřiřadí.
    @Test func movingNeverChangesTheLogin() throws {
        let folder = ConnectionFolder(name: "Servery"), login = AccessLogin(name: "Správce", username: "admin")
        try library.save(folder)
        try library.save(login)
        try library.save(ConnectionProfile(kind: .ssh, host: "a", login: login.id, folder: folder.id))
        let profile = ConnectionProfile(kind: .ssh, host: "b", username: "eva")
        try library.save(profile)
        try library.store(library.tree.moving(profile: profile.id, to: folder.id))
        #expect(device.profiles[profile.id]?.folder == folder.id && device.profiles[profile.id]?.login == nil && device.profiles[profile.id]?.username == "eva")
    }
}
