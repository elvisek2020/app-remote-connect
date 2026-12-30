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
