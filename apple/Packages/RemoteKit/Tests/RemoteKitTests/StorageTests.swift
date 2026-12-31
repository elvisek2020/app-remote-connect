import ARDProtocol
import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Testing
@testable import RemoteKit

func temporaryDirectory() -> URL {
    FileManager.default.temporaryDirectory.appending(path: "remotekit-\(UUID().uuidString)", directoryHint: .isDirectory)
}

@MainActor
struct ProfileTests {
    @Test(arguments: ConnectionProfile.PictureMode.allCases)
    func everyProfileDemandsServerProofAndEncryption(mode: ConnectionProfile.PictureMode) {
        let options = ConnectionProfile(host: "mac.local", pictureMode: mode).sessionOptions()
        #expect(options.requiresServerAuthentication)
        #expect(options.requiresEncryption)
    }

    @Test func savesAndLoads() throws {
        let directory = temporaryDirectory()
        let store = ProfileStore(directory: directory)
        let profile = ConnectionProfile(name: "Domácí Mac", host: "mac.local", username: "jana", tunnel: .init(username: "jana"))
        try store.save(profile)
        #expect(ProfileStore(directory: directory).profiles == [profile])
        try store.delete(profile.id)
        #expect(ProfileStore(directory: directory).profiles.isEmpty)
    }

    @Test func leavesDamagedAndNewerFilesAlone() throws {
        let directory = temporaryDirectory()
        let store = ProfileStore(directory: directory)
        let good = ConnectionProfile(name: "A", host: "a")
        try store.save(good)
        let newer = Data(#"{"schema": 99, "id": "x"}"#.utf8)
        try newer.write(to: directory.appending(path: "novy.json"))
        try Data("rozbité".utf8).write(to: directory.appending(path: "rozbity.json"))
        store.reload()
        #expect(store.profiles == [good])
        #expect(store.unreadableFiles == ["novy.json", "rozbity.json"])
        #expect(try Data(contentsOf: directory.appending(path: "novy.json")) == newer)
    }

    @Test func tunnelRouteUsesLoopbackOnTheSameMachine() {
        var profile = ConnectionProfile(host: "mac.local", tunnel: .init(username: "jana"))
        #expect(profile.tunnelRoute?.server == Endpoint(host: "mac.local", port: 22))
        #expect(profile.tunnelRoute?.hostFromServer == "127.0.0.1")
        profile.tunnel?.host = "brana.example"
        #expect(profile.tunnelRoute?.server.host == "brana.example")
        #expect(profile.tunnelRoute?.hostFromServer == "mac.local")
    }

    @Test func changingTheTargetForgetsPasswords() {
        let old = ConnectionProfile(name: "Mac", host: "a", username: "jana", tunnel: .init(username: "jana"))
        var new = old
        new.name = "Jiný název"
        #expect(new.invalidatedSecrets(comparedTo: old).isEmpty)
        new.host = "b"
        #expect(new.invalidatedSecrets(comparedTo: old) == [.screenSharing, .ssh])
        new = old
        new.username = "petr"
        #expect(new.invalidatedSecrets(comparedTo: old) == [.screenSharing])
        // Heslo k tunelu patří SSH serveru, ne cíli za ním.
        new = old
        new.tunnel?.host = "brana"
        #expect(old.server(for: .ssh) == "a:22" && new.server(for: .ssh) == "brana:22")
        #expect(new.invalidatedSecrets(comparedTo: old) == [.ssh])
        new.tunnel = nil
        #expect(new.server(for: .ssh) == nil)
        #expect(ConnectionProfile(kind: .ssh, host: "FE80::1", port: 2222).server(for: .ssh) == "[fe80::1]:2222")
    }

    /// Volba z aplikace pro Windows a složka, která tu není, přežijí uložení.
    /// Editor byl otevřený, když připojení změnilo jiné zařízení. Uložení nesmí vrátit, na co uživatel nesáhl.
    @Test func editsApplyToTheCurrentVersion() {
        let original = ConnectionProfile(kind: .ssh, name: "Pi", host: "s1", username: "eva")
        var current = original, edited = original
        current.host = "s2"
        current.port = 2222
        current.sshLoginMethod = .deviceKey
        edited.name = "Malina"
        var expected = current
        expected.name = "Malina"
        let saved = edited.rebased(from: original, onto: current)
        #expect(saved == expected && saved.invalidatedSecrets(comparedTo: current).isEmpty)

        // Adresa a port patří k sobě.
        edited.port = 23
        #expect(edited.rebased(from: original, onto: current).endpoint.description == "s1:23")
        edited.sshLoginMethod = .importedKey(original.id)
        #expect(edited.rebased(from: original, onto: current).sshLoginMethod == .importedKey(original.id))
        #expect(edited.rebased(from: original, onto: original) == edited)

        // Vysoký výkon přes tunel nejde.
        let mac = ConnectionProfile(host: "mac")
        var fast = mac, tunnelled = mac
        fast.pictureMode = .highPerformance
        tunnelled.tunnel = .init(username: "eva")
        #expect(fast.rebased(from: mac, onto: tunnelled) == tunnelled)
    }

    @Test func aNewNameOrFolderIsTheSameConnection() {
        let profile = ConnectionProfile(name: "Pi", host: "pi", username: "eva")
        var other = profile
        other.name = "Malina"
        other.folder = UUID()
        #expect(profile.connects(like: other))
        other.port = 1
        #expect(!profile.connects(like: other))
    }

    @Test func keepsWhatOnlyWindowsKnows() throws {
        let id = UUID(), folder = UUID()
        let json = #"{"schema":1,"id":"\#(id)","kind":"windows","name":"","host":"pc","port":3389,"username":"","pictureMode":"standard","sharesClipboard":true,"windowsKeyboard":"swapped","folder":"\#(folder)"}"#
        var profile = try ProfileStore.decode(Data(json.utf8))
        profile.name = "PC"
        let directory = temporaryDirectory()
        try ProfileStore(directory: directory).save(profile)
        let saved = try #require(ProfileStore(directory: directory)[id])
        #expect(saved == profile && saved.windowsKeyboard == "swapped" && saved.folder == folder)
    }

    @Test func doesNotOverwriteUnreadableFiles() throws {
        let directory = temporaryDirectory()
        let store = ProfileStore(directory: directory)
        let (damaged, newer, foreign) = (UUID(), UUID(), UUID())
        try store.save(ConnectionProfile(host: "a"))
        let contents: [(UUID, Data, ProfileStoreError)] = [
            (damaged, Data("rozbité".utf8), .unreadable), (newer, Data(#"{"schema": 99}"#.utf8), .newerSchema(99)),
            // Kopie jiného připojení pod cizím jménem.
            (foreign, try JSONEncoder().encode(ConnectionProfile(host: "b")), .unreadable),
        ]
        for (id, data, _) in contents { try data.write(to: directory.appending(path: "\(id.uuidString).json")) }
        store.reload()
        #expect(store.unreadableIDs == [damaged, newer, foreign] && store.profiles.count == 1)
        for (id, data, error) in contents {
            #expect(throws: error) { try store.save(ConnectionProfile(id: id, host: "x")) }
            #expect(try Data(contentsOf: directory.appending(path: "\(id.uuidString).json")) == data)
        }
    }
}

@MainActor
struct FolderTests {
    @Test func savesAndLoads() throws {
        let directory = temporaryDirectory()
        let store = FolderStore(directory: directory)
        var folder = ConnectionFolder(name: "  Servery ", icon: .server, color: .red)
        try store.save(folder)
        #expect(store.folders.map(\.name) == ["Servery"])
        folder.name = "Doma"
        try store.save(folder)
        #expect(FolderStore(directory: directory).folders == [folder])
        #expect(try FileManager.default.contentsOfDirectory(atPath: directory.path) == ["\(folder.id.uuidString).json"])
        for bad in ["", "  ", String(repeating: "a", count: 61), "a\nb"] {
            #expect(throws: ProfileStoreError.folderName) { try store.save(ConnectionFolder(name: bad)) }
        }
        #expect(ConnectionFolder.validName(String(repeating: "👨‍👩‍👧", count: 60)) != nil)
        try store.delete(folder.id)
        #expect(FolderStore(directory: directory).folders.isEmpty)
    }

    @Test func keepsUnknownIconsAndColors() throws {
        let id = UUID(), directory = temporaryDirectory()
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let file = directory.appending(path: "\(id.uuidString).json")
        try Data(#"{"schema":1,"id":"\#(id)","name":"A","icon":"raketa","color":"zlatá"}"#.utf8).write(to: file)
        let store = FolderStore(directory: directory)
        var folder = try #require(store[id])
        #expect(folder.knownIcon == .folder && folder.knownColor == .blue)
        folder.name = "B"
        try store.save(folder)
        #expect(FolderStore(directory: directory)[id]?.icon == "raketa" && FolderStore(directory: directory)[id]?.color == "zlatá")
        folder.knownIcon = .key
        #expect(folder.icon == "key" && folder.color == "zlatá")
    }

    @Test func leavesDamagedAndNewerFilesAlone() throws {
        let directory = temporaryDirectory()
        let store = FolderStore(directory: directory)
        let good = ConnectionFolder(name: "A"), newer = UUID()
        try store.save(good)
        let data = Data(#"{"schema":2}"#.utf8)
        try data.write(to: directory.appending(path: "\(newer.uuidString).json"))
        try Data("x".utf8).write(to: directory.appending(path: "rozbity.json"))
        try JSONEncoder().encode(good).write(to: directory.appending(path: "kopie.json"))
        store.reload()
        #expect(store.folders == [good] && Set(store.unreadableFiles) == ["\(newer.uuidString).json", "rozbity.json", "kopie.json"])
        #expect(throws: ProfileStoreError.newerSchema(2)) { try store.save(ConnectionFolder(id: newer, name: "B")) }
        #expect(try Data(contentsOf: directory.appending(path: "\(newer.uuidString).json")) == data)
    }

    /// Jména podle docs/FORMAT.md; aplikace pro Windows používá tatáž.
    @Test func matchesTheSharedFormat() {
        #expect(ConnectionFolder.Icon.allCases.count == 24 && ConnectionFolder.Color.allCases.count == 10)
        #expect(ConnectionFolder.Icon.allCases.first == .folder && ConnectionFolder.Color.allCases.first == .blue)
    }

    @Test func sectionsAreSortedWithTheRestLast() throws {
        let store = FolderStore(directory: temporaryDirectory())
        let ten = ConnectionFolder(name: "Byt 10"), two = ConnectionFolder(name: "byt 2")
        try store.save(ten)
        try store.save(two)
        let profiles = [
            ConnectionProfile(name: "a", folder: ten.id), ConnectionProfile(name: "b"), ConnectionProfile(name: "c", folder: UUID()), ConnectionProfile(name: "d", folder: ten.id),
        ]
        let sections = store.sections(of: profiles)
        #expect(sections.map(\.id) == [two.id, ten.id, nil])
        #expect(sections.map { $0.profiles.map(\.name) } == [[], ["a", "d"], ["b", "c"]])
        #expect(store.sections(of: [profiles[0]]).map(\.id) == [two.id, ten.id])
    }
}

/// Soubor s cizím časem.
@MainActor
struct ItemFileTests {
    @Test func aForeignTimeIsPartOfTheWrite() throws {
        let directory = temporaryDirectory(), files = ItemFiles<ConnectionFolder>(directory: directory)
        var folder = ConnectionFolder(name: "Doma")
        try files.write(folder)
        folder.name = "Byt"
        let time = Date(timeIntervalSince1970: 1_000_000)
        try files.write(folder, modified: time)
        #expect(files.load().items == [folder] && files.modified(folder.id) == time)
        #expect(try FileManager.default.contentsOfDirectory(atPath: directory.path) == ["\(folder.id.uuidString).json"])
        // Rozepsaný soubor po pádu není položka a nic nerozbije.
        try Data("{".utf8).write(to: directory.appending(path: "\(folder.id.uuidString).tmp"))
        #expect(files.load().items == [folder] && files.load().unreadable.isEmpty)
        try files.write(folder, modified: .imported)
        #expect(files.modified(folder.id) == .imported)
    }
}

struct HostKeyTests {
    let server = Endpoint(host: "Mac.local", port: 22)
    let key = KnownHostKey(algorithm: "ssh-ed25519", keyData: Data([1, 2, 3]), fingerprint: "SHA256:abc")

    @Test func persistsAndForgets() async throws {
        let file = temporaryDirectory().appending(path: "hosts.json")
        await HostKeyFileStore(file: file).remember(key, for: server)
        let reopened = HostKeyFileStore(file: file)
        #expect(await reopened.knownKey(for: Endpoint(host: "mac.local", port: 22)) == key)
        #expect(await reopened.knownKey(for: Endpoint(host: "mac.local", port: 2222)) == nil)
        try await reopened.forget(server)
        #expect(await HostKeyFileStore(file: file).knownKey(for: server) == nil)
    }

    @Test func damagedFileNeverLooksLikeAnUnknownServer() async throws {
        let directory = temporaryDirectory()
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let file = directory.appending(path: "hosts.json")
        try Data("poškozeno".utf8).write(to: file)
        let store = HostKeyFileStore(file: file)
        #expect(await store.knownKey(for: server) != nil)
        await store.remember(key, for: server)
        #expect(try Data(contentsOf: file) == Data("poškozeno".utf8))
        // Vědomé zapomenutí úložiště opraví a poškozený soubor nechá stranou.
        try await store.forget(server)
        #expect(await store.knownKey(for: server) == nil)
        await store.remember(key, for: server)
        #expect(await HostKeyFileStore(file: file).knownKey(for: server) == key)
        #expect(try FileManager.default.contentsOfDirectory(atPath: directory.path).count == 2)
    }
}

struct KeyTests {
    /// Klávesa z tohoto Macu musí na vzdáleném Macu dostat tentýž kód.
    @Test func macKeyCodesSurviveTheRoundTrip() {
        // Help a Caps Lock knihovna podle kódu záměrně neposílá.
        let exceptions: Set<UInt16> = [0x72, 0x39]
        for (virtual, _) in MacKeyCodes.table where !exceptions.contains(virtual) {
            let key = MacKeyCodes.key(for: virtual)
            #expect(key.flatMap(MacVirtualKeyCode.forKey) == virtual, "kód \(String(virtual, radix: 16))")
        }
        #expect(Set(MacKeyCodes.table.values).count == MacKeyCodes.table.count)
    }

    @Test func onlyPrintableTextCounts() {
        #expect(KeyText.printable("ř") == "ř")
        #expect(KeyText.printable("€") == "€")
        for junk in ["", "\u{3}", "\u{F700}", "\u{7F}", "UIKeyInputUpArrow"] { #expect(KeyText.printable(junk) == nil) }
        #expect(KeyText.printable(nil) == nil)
    }
}

@MainActor
struct WindowsProfileTests {
    /// Profil uložený pilotní verzí, která ještě neznala Windows ani plné rozlišení.
    @Test func olderFilesStillOpen() throws {
        let json = #"{"schema":1,"id":"7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A11","kind":"macScreenSharing","name":"","host":"mac.local","port":5900,"username":"jana","pictureMode":"standard","sharesClipboard":true}"#
        let profile = try ProfileStore.decode(Data(json.utf8))
        #expect(profile.kind == .macScreenSharing)
        #expect(profile.usesFullResolution == nil)
    }

    @Test func windowsDefaults() {
        let profile = ConnectionProfile(kind: .windows, host: "pc", pictureMode: .highPerformance, tunnel: .init())
        #expect(profile.port == 3389)
        #expect(profile.isComplete)
        #expect(profile.tunnelRoute == nil)
        #expect(profile.sessionOptions().mode == .require(.standard))
        #expect(profile.sessionOptions().requiresServerAuthentication)
    }
}
