import Foundation
import RemoteDesktopCore
import Testing
@testable import RemoteKit

/// Položky s poli, která tahle verze nezná. Pravidla jsou v docs/FORMAT.md.
@MainActor
struct UnknownFieldsTests {
    private let clock = TestClock()
    private let extra: [String: Any] = [
        "zvuk": "ano", "pocet": 5, "velke": UInt64.max, "podil": 0.1, "ano": true, "nic": NSNull(), "seznam": [1, "dvě", [false]] as [Any], "objekt": ["a": ["b": 1.5]],
    ]

    private func object(_ data: Data) throws -> [String: Any] { try #require(JSONSerialization.jsonObject(with: data) as? [String: Any]) }
    private func object(_ item: some Encodable) throws -> [String: Any] { try object(JSONEncoder().encode(item)) }

    /// Uložená položka, jak by ji zapsala novější verze aplikace.
    private func newer<Item: StoredItem>(_ item: Item) throws -> Item {
        try ItemFiles.decode(JSONSerialization.data(withJSONObject: object(item).merging(extra) { $1 }))
    }

    private func hasExtra(_ data: [String: Any]) -> Bool { NSDictionary(dictionary: data.filter { extra.keys.contains($0.key) }).isEqual(to: extra) }

    private func items() throws -> (ConnectionProfile, ConnectionFolder, AccessLogin, SavedTunnel) {
        let login = try newer(AccessLogin(name: "Údaje", username: "eva")), folder = try newer(ConnectionFolder(name: "Doma"))
        return (
            try newer(ConnectionProfile(kind: .ssh, name: "Pi", host: "pi", username: "eva", folder: folder.id)), folder, login,
            try newer(SavedTunnel(name: "Brána", host: "brana", username: "eva"))
        )
    }

    @Test func survivesEncoding() throws {
        func check<Item: StoredItem>(_ item: Item) throws {
            #expect(try hasExtra(object(item)))
            #expect(try ItemFiles<Item>.decode(JSONEncoder().encode(item)) == item)
        }
        let (profile, folder, login, tunnel) = try items()
        try check(profile)
        try check(folder)
        try check(login)
        try check(tunnel)
        // Verzi položky neznámé pole nezvyšuje.
        #expect(try object(profile)["schema"] as? Int == 1)
    }

    /// Editor, hvězda, přesun a převzetí údajů položku ukládají z toho, co načetly.
    @Test func survivesEditsOfEveryKind() throws {
        let device = TestDevice(clock), library = device.library
        let (profile, folder, login, tunnel) = try items()
        try library.save(folder)
        try library.save(login)
        try library.save(tunnel)
        try library.save(profile)
        func edited<Item>(_ item: Item, _ change: (inout Item) -> Void) -> Item {
            var item = item
            change(&item)
            return item
        }
        try library.save(edited(profile) { $0.name = "Malina" }, editedFrom: profile)
        try library.save(edited(folder) { $0.name = "Byt" }, editedFrom: folder)
        try library.save(edited(login) { $0.username = "jana" }, editedFrom: login)
        try library.save(edited(tunnel) { $0.port = 2222 }, editedFrom: tunnel)
        try library.store(library.tree.moving(profile: profile.id, to: nil))
        #expect(library.assign(login: login.id, to: [try #require(device.profiles[profile.id])]).isEmpty)
        for (directory, id) in [("Profiles", profile.id), ("Folders", folder.id), ("Logins", login.id), ("Tunnels", tunnel.id)] {
            #expect(try hasExtra(object(Data(contentsOf: device.directory.appending(path: "\(directory)/\(id.uuidString).json")))), "\(directory)")
        }
        #expect(device.profiles[profile.id]?.name == "Malina" && device.profiles[profile.id]?.login == login.id)
    }

    @Test func theNewerVersionDecides() throws {
        let (profile, folder, login, tunnel) = try items()
        // Editor vyšel z podoby bez nich, mezitím je uložilo jiné zařízení.
        let plain = ConnectionProfile(id: profile.id, kind: .ssh, name: "Pi", host: "pi", username: "eva", folder: folder.id)
        var edited = plain
        edited.name = "Malina"
        #expect(edited.rebased(from: plain, onto: profile).unknownFields == profile.unknownFields)
        #expect(plain != profile && plain.connects(like: profile) && profile.connects(like: plain))
        #expect(ConnectionFolder(id: folder.id, name: "A").rebased(from: ConnectionFolder(id: folder.id, name: "B"), onto: folder).unknownFields == folder.unknownFields)
        #expect(AccessLogin(id: login.id, name: "A").rebased(from: AccessLogin(id: login.id, name: "B"), onto: login).unknownFields == login.unknownFields)
        #expect(SavedTunnel(id: tunnel.id, name: "A").rebased(from: SavedTunnel(id: tunnel.id, name: "B"), onto: tunnel).unknownFields == tunnel.unknownFields)
    }

    @Test func travelsThroughSync() throws {
        let ipad = TestDevice(clock), mac = TestDevice(clock)
        for device in [ipad, mac] { device.sync.setEnabled(true) }
        let (profile, folder, login, tunnel) = try items()
        try ipad.save(folder)
        try ipad.save(login)
        try ipad.save(tunnel)
        try ipad.save(profile)
        exchange(ipad, mac)
        #expect(mac.profiles.profiles == [profile] && mac.folders.folders == [folder] && mac.logins.logins == [login] && mac.tunnels.tunnels == [tunnel])
        // Úprava na druhém zařízení je nesmí smazat ani na prvním.
        clock.pass(10)
        var changed = profile
        changed.isFavorite = true
        try mac.save(changed)
        exchange(ipad, mac)
        #expect(ipad.profiles.profiles == [changed])
        #expect(try hasExtra(object(Data(contentsOf: ipad.directory.appending(path: "Profiles/\(profile.id.uuidString).json")))))
        #expect(ipad.changes.last?.changedProfiles == [profile.id] && mac.sync.state == .on)
        // Po spuštění není co slučovat.
        let before = mac.shared
        mac.restart()
        #expect(mac.shared == before)
    }

    @Test func exportCarriesThemButImportDropsThem() async throws {
        let device = TestDevice(clock), library = device.library
        let (profile, folder, login, tunnel) = try items()
        try library.save(folder)
        try library.save(login)
        try library.save(tunnel)
        try library.save(profile)
        let file = try await ConnectionExport(library, includesSecrets: false).encrypted(password: "dlouhé heslo")
        let content = try object(try await ArchiveFile(file).decrypt(password: "dlouhé heslo"))
        for name in ["profiles", "folders", "logins", "tunnels"] { #expect(try hasExtra(#require((content[name] as? [[String: Any]])?.first)), "\(name)") }

        let archive = try await ConnectionImport.open(file, password: "dlouhé heslo"), other = TestDevice(clock)
        #expect(archive.apply(overwriting: false, into: other.library).failures.isEmpty)
        #expect(other.profiles[profile.id]?.unknownFields == UnknownFields() && other.folders[folder.id]?.unknownFields == UnknownFields())
        #expect(other.logins[login.id]?.unknownFields == UnknownFields() && other.tunnels[tunnel.id]?.unknownFields == UnknownFields())
        // Přepsání nechá neznámá pole té položky, která tu je.
        let result = archive.apply(overwriting: true, into: library)
        #expect(result.overwritten == 1 && result.folders == 1)
        #expect(device.profiles[profile.id] == profile && device.folders[folder.id] == folder && device.logins[login.id] == login && device.tunnels[tunnel.id] == tunnel)
    }

    /// Pole jednoho druhu připojení jsou u jiného neznámá, ne špatná.
    @Test func fieldsOfAnotherKindAreLeftAlone() throws {
        var fields = try object(ConnectionProfile(kind: .windows, host: "pc"))
        fields.merge(["tmux": "prace", "url": 5]) { $1 }
        let profile: ConnectionProfile = try ItemFiles.decode(JSONSerialization.data(withJSONObject: fields))
        #expect(profile.tmux == nil && profile.url == nil)
        #expect(try object(profile)["tmux"] as? String == "prace" && object(profile)["url"] as? Int == 5)
    }
}

/// Položky, které uložila novější verze aplikace.
@MainActor
struct NewerItemsTests {
    private let clock = TestClock()

    private func profile(_ id: UUID, _ fields: [String: Any] = [:]) throws -> Data {
        try JSONSerialization.data(withJSONObject: [
            "schema": 1, "id": id.uuidString, "kind": "ssh", "name": "", "host": "pi", "port": 22, "username": "eva", "pictureMode": "standard", "sharesClipboard": true,
        ].merging(fields) { $1 })
    }

    private func record(_ item: Data, _ fields: [String: Any] = [:]) throws -> Data {
        try JSONSerialization.data(withJSONObject: ["schema": 1, "modified": 5, "deleted": false, "device": "B", "item": JSONSerialization.jsonObject(with: item)].merging(fields) { $1 })
    }

    @Test func localFilesAreToldApart() throws {
        let directory = temporaryDirectory(), newerSchema = UUID(), newerKind = UUID()
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let damaged: [Data] = [
            Data("rozbité".utf8), Data(), try profile(UUID(), ["kind": ""]), try profile(UUID(), ["kind": "a b"]),
            // Neznámý druh, ale zbytek je poškozený.
            try profile(UUID(), ["kind": "vnc", "port": "x"]), try profile(UUID(), ["kind": "web", "url": "ftp://a"]), try profile(UUID(), ["kind": "web"]),
        ]
        for data in damaged { try data.write(to: directory.appending(path: "\(UUID().uuidString).json")) }
        // Obsah patří jiné položce, než říká název.
        try profile(UUID(), ["kind": "vnc"]).write(to: directory.appending(path: "\(UUID().uuidString).json"))
        try Data(#"{"schema": 99}"#.utf8).write(to: directory.appending(path: "kopie.json"))
        try Data(#"{"schema": 99, "id": "jinak"}"#.utf8).write(to: directory.appending(path: "\(newerSchema.uuidString).json"))
        try profile(newerKind, ["kind": "vnc", "novinka": 1]).write(to: directory.appending(path: "\(newerKind.uuidString).json"))

        let store = ProfileStore(directory: directory)
        #expect(store.newerItems == [newerSchema, newerKind] && store.profiles.isEmpty)
        #expect(store.unreadableFiles.count == damaged.count + 4 && store.damagedFiles.count == damaged.count + 2)
        #expect(store.unreadableIDs.isSuperset(of: store.newerItems))
        // Neznámý druh se nesmí přepsat stejně jako novější verze.
        #expect(throws: ProfileStoreError.newerKind(newerKind)) { try store.save(ConnectionProfile(id: newerKind, host: "x")) }
        #expect(ProfileStoreError.newerKind(newerKind).localizedDescription == ProfileStoreError.newerSchema(3).localizedDescription)
    }

    @Test func syncCountsThemOnce() throws {
        let device = TestDevice(clock), cloud = CloudStore(keychain: device.keychain)
        let newerSchema = UUID(), newerKind = UUID(), folder = UUID(), key = UUID(), record99 = UUID()
        let newer = Data(#"{"schema": 99}"#.utf8)
        device.sync.setEnabled(true)
        #expect(device.sync.newerItemCount == 0 && device.sync.newerItemsText == nil)
        for (name, data) in [
            "profile.\(newerSchema.uuidString)": try record(profile(newerSchema, ["schema": 3])), "profile.\(newerKind.uuidString)": try record(profile(newerKind, ["kind": "vnc"])),
            "profile.\(record99.uuidString)": newer, "folder.\(folder.uuidString)": try record(newer), "sshkey.\(key.uuidString)": try record(newer),
            // Heslo ke stejnému připojení se podruhé nepočítá.
            "secret.ssh.\(newerSchema.uuidString)": try record(newer),
            // Poškozené: špatný záznam, jiné číslo, starší verze záznamu, neznámý druh v rozbité položce, cizí klíč.
            "profile.\(UUID().uuidString)": Data("x".utf8), "tunnel.\(UUID().uuidString)": Data(), "login.\(UUID().uuidString)": Data(#"{"schema": 0}"#.utf8),
            "profile.\(UUID().uuidString) ": newer, "budoucí.\(UUID().uuidString)": newer,
        ] { try cloud.set(data, for: name) }
        for broken in [["kind": "vnc", "host": 5], ["kind": "vnc", "id": UUID().uuidString]] as [[String: Any]] {
            let id = UUID()
            try cloud.set(try record(profile(id, broken)), for: "profile.\(id.uuidString)")
        }
        let damagedRecord = UUID()
        try cloud.set(try record(profile(damagedRecord, ["kind": "vnc"]), ["device": "a\nb"]), for: "profile.\(damagedRecord.uuidString)")
        device.sync.merge()
        #expect(device.sync.newerItemCount == 5 && device.sync.state == .on && device.profiles.profiles.isEmpty)

        // Totéž v zařízení je pořád jedna položka, další se přičte.
        let directory = device.directory.appending(path: "Profiles"), here = UUID()
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        for id in [newerKind, here] { try profile(id, ["kind": "vnc"]).write(to: directory.appending(path: "\(id.uuidString).json")) }
        device.profiles.reload()
        #expect(device.sync.newerItemCount == 6)
        #expect(device.sync.newerItemsText == "6 položek je z novější verze. Aktualizuj aplikaci.")
        // Bez synchronizace zbývají jen místní soubory.
        device.sync.setEnabled(false)
        #expect(device.sync.newerItemCount == 2)
    }

    /// Záznam neznámého druhu zůstane na iCloudu beze změny a položku v zařízení nesmaže.
    @Test func aNewerKindIsNotTouched() throws {
        let device = TestDevice(clock), id = UUID(), here = ConnectionProfile(id: id, kind: .ssh, host: "pi", username: "eva")
        try device.save(here)
        let data = try record(profile(id, ["kind": "vnc"]), ["modified": 1_900_000_000_000])
        try CloudStore(keychain: device.keychain).set(data, for: "profile.\(id.uuidString)")
        device.sync.setEnabled(true)
        #expect(device.profiles.profiles == [here] && device.sync.newerItemCount == 1)
        #expect(try CloudStore(keychain: device.keychain).entries()["profile.\(id.uuidString)"] == data)
    }

    @Test func textsFollowTheCount() {
        #expect(SyncModel.newerItemsText(1) == "1 položka je z novější verze. Aktualizuj aplikaci.")
        #expect(SyncModel.newerItemsText(3) == "3 položky jsou z novější verze. Aktualizuj aplikaci.")
        #expect(SyncModel.newerItemsText(5) == "5 položek je z novější verze. Aktualizuj aplikaci.")
        #expect(SyncModel.newerItemsText(22) == "22 položek je z novější verze. Aktualizuj aplikaci.")
    }
}
