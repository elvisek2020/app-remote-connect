import Foundation
import RemoteDesktopCore
import RemoteDesktopTransport
import Synchronization
import Testing
@testable import RemoteKit

private func decoded(_ fields: [String: Any]) throws -> ConnectionProfile {
    let base: [String: Any] = [
        "schema": 1, "id": UUID().uuidString, "kind": "ssh", "name": "", "host": "pi", "port": 22, "username": "eva", "pictureMode": "standard", "sharesClipboard": true,
    ]
    return try ItemFiles.decode(JSONSerialization.data(withJSONObject: base.merging(fields) { $1 }))
}

private func object(_ profile: ConnectionProfile) throws -> [String: Any] {
    try #require(JSONSerialization.jsonObject(with: JSONEncoder().encode(profile)) as? [String: Any])
}

/// Vlastní ikona a barva připojení.
@MainActor
struct ProfileLookTests {
    @Test func namesSurviveAndUnknownOnesLookLikeTheKind() throws {
        var profile = try decoded(["icon": "server", "color": "teal"])
        #expect(profile.knownIcon == .server && profile.knownColor == .teal && profile.schema == 1)
        #expect(try object(profile)["icon"] as? String == "server" && object(profile)["color"] as? String == "teal")
        profile.knownIcon = nil
        profile.knownColor = nil
        #expect(try object(profile)["icon"] == nil && object(profile)["color"] == nil)

        let newer = try decoded(["icon": "ikona-z-budoucna", "color": "barva-z-budoucna"])
        #expect(newer.knownIcon == nil && newer.knownColor == nil && newer.isWellFormed)
        #expect(try object(newer)["icon"] as? String == "ikona-z-budoucna" && object(newer)["color"] as? String == "barva-z-budoucna")
    }

    @Test func aBadValueDoesNotSpoilTheConnection() throws {
        let profile = try decoded(["icon": 5, "color": ["x"]])
        #expect(profile.icon == nil && profile.color == nil && profile.host == "pi")
        #expect(try !decoded(["icon": String(repeating: "a", count: 65)]).isWellFormed && !decoded(["color": "a\nb"]).isWellFormed)
    }

    /// Vzhled nic neříká o tom, kam se připojuje, takže kvůli němu relace nekončí a při souběhu se nevrací.
    @Test func itIsOnlyALook() throws {
        let plain = try decoded([:])
        var edited = plain, elsewhere = plain
        edited.knownIcon = .home
        elsewhere.knownColor = .red
        #expect(plain.connects(like: edited) && edited.connects(like: elsewhere))
        let merged = edited.rebased(from: plain, onto: elsewhere)
        #expect(merged.knownIcon == .home && merged.knownColor == .red)
    }

    @Test func travelsThroughSyncAndExport() async throws {
        let clock = TestClock(), ipad = TestDevice(clock), mac = TestDevice(clock)
        for device in [ipad, mac] { device.sync.setEnabled(true) }
        var profile = ConnectionProfile(kind: .web, name: "NAS", url: "https://nas.example")
        profile.knownIcon = .storage
        profile.knownColor = .orange
        try ipad.save(profile)
        exchange(ipad, mac)
        #expect(mac.profiles.profiles == [profile])

        let file = try await ConnectionExport(mac.library, includesSecrets: false).encrypted(password: "dlouhé heslo")
        let other = TestDevice(clock)
        let archive = try await ConnectionImport.open(file, password: "dlouhé heslo")
        #expect(archive.apply(overwriting: false, into: other.library).added == 1)
        #expect(other.profiles.profiles == [profile])
    }
}

/// Volba neověřovat server.
@MainActor
struct ServerCheckTests {
    private let clock = TestClock()

    private func unchecked(_ kind: ConnectionProfile.Kind = .ssh, host: String = "server.example") -> ConnectionProfile {
        var profile = ConnectionProfile(kind: kind, host: host, username: "eva")
        profile.skipsServerCheck = true
        return profile
    }

    @Test func onlyTrueCountsAndOnlyWhereThereIsAKey() throws {
        #expect(try decoded(["skipsServerCheck": true]).skipsServerCheck && decoded(["kind": "windows", "skipsServerCheck": true]).skipsServerCheck)
        for value in [false, 1, "true", NSNull()] as [Any] {
            #expect(try !decoded(["skipsServerCheck": value]).skipsServerCheck)
        }
        #expect(try object(decoded([:]))["skipsServerCheck"] == nil && object(unchecked())["skipsServerCheck"] as? Bool == true)
        #expect(unchecked().schema == 1)
        // U Macu ho aplikace nepoužije, ale nechá být.
        let mac = try decoded(["kind": "macScreenSharing", "skipsServerCheck": true])
        #expect(!mac.skipsServerCheck)
        #expect(try object(mac)["skipsServerCheck"] as? Bool == true)
        #expect(!unchecked(.macScreenSharing).normalized().skipsServerCheck)
    }

    @Test func itDecidesHowToConnect() {
        var checked = unchecked()
        checked.skipsServerCheck = false
        #expect(!checked.connects(like: unchecked()))
    }

    /// Jedno zařízení změnilo adresu, druhé vypnulo kontrolu. U nového serveru ji nevypnul nikdo.
    @Test func anAddressAndASkippedCheckFromTwoDevicesDoNotMeet() {
        let original = ConnectionProfile(kind: .ssh, host: "a.example", username: "eva")
        var moved = original, skipping = original, both = original, respelled = original
        moved.host = "b.example"
        skipping.skipsServerCheck = true
        (both.host, both.skipsServerCheck) = ("b.example", true)
        respelled.host = "A.example"
        #expect(!moved.rebased(from: original, onto: skipping).skipsServerCheck && !skipping.rebased(from: original, onto: moved).skipsServerCheck)
        #expect(both.rebased(from: original, onto: moved).skipsServerCheck && original.rebased(from: original, onto: both).skipsServerCheck)
        #expect(respelled.rebased(from: original, onto: skipping).skipsServerCheck)
        // Vypnutí platí vždycky.
        #expect(!original.rebased(from: skipping, onto: skipping).skipsServerCheck)
    }

    @Test func importNeverTurnsItOn() async throws {
        let device = TestDevice(clock), library = device.library, kept = unchecked(), moved = unchecked(.windows, host: "pc.example"), plain = unchecked(host: "c.example")
        for profile in [kept, moved, plain] { try library.save(profile) }
        let file = try await ConnectionExport(library, includesSecrets: false).encrypted(password: "dlouhé heslo")
        let archive = try await ConnectionImport.open(file, password: "dlouhé heslo")
        #expect(archive.profiles.allSatisfy { !$0.skipsServerCheck })

        // Nové zařízení: ani vlastní záloha kontrolu nevypne.
        let other = TestDevice(clock)
        #expect(try archive.preview(overwriting: false, into: other.library).checkedAgainCount == 3)
        #expect(archive.apply(overwriting: false, into: other.library).checkedAgain == 3)
        #expect(other.profiles.profiles.count == 3 && other.profiles.profiles.allSatisfy { !$0.skipsServerCheck })

        // Přepsání ji nechá jen u stejného serveru, a kde ji uživatel mezitím vypnul, tam ji nevrátí.
        var elsewhere = moved, checked = plain
        elsewhere.host = "jinde.example"
        checked.skipsServerCheck = false
        try library.save(elsewhere)
        try library.save(checked)
        #expect(try archive.preview(overwriting: true, into: library).checkedAgainCount == 2)
        #expect(try archive.preview(overwriting: false, into: library).checkedAgainCount == 0)
        let result = archive.apply(overwriting: true, into: library)
        #expect(result.overwritten == 3 && result.checkedAgain == 2)
        #expect(device.profiles[kept.id]?.skipsServerCheck == true && device.profiles[moved.id] == checkedCopy(of: moved) && device.profiles[plain.id] == checked)
    }

    private func checkedCopy(of profile: ConnectionProfile) -> ConnectionProfile {
        var profile = profile
        profile.skipsServerCheck = false
        return profile
    }

    /// Přijme nový i změněný klíč bez ptaní, uložený nezmění a k tunelu Macu se volba nedostane.
    @Test func theKeyIsAcceptedAndNothingIsRemembered() async {
        let hostKeys = InMemoryHostKeyStore(), old = KnownHostKey(algorithm: "ssh-ed25519", keyData: Data([1]), fingerprint: "SHA256:starý")
        let services = SessionServices(secrets: InMemorySecretStore(), hostKeys: hostKeys)
        for kind in [ConnectionProfile.Kind.ssh, .windows] {
            let profile = unchecked(kind), server = profile.endpoint
            await hostKeys.remember(old, for: server)
            let seen = services.hostKeys(for: profile)
            #expect(await seen.knownKey(for: server) == nil)
            await seen.remember(KnownHostKey(algorithm: "ssh-ed25519", keyData: Data([2]), fingerprint: "SHA256:nový"), for: server)
            #expect(await hostKeys.knownKey(for: server) == old)
            #expect(await services.hostKeys(for: checkedCopy(of: profile)).knownKey(for: server) == old)

            let broker = LoginBroker(profile: profile, secrets: InMemorySecretStore())
            for (automatic, status) in [(false, HostKeyChallenge.Status.unknown), (true, .changed(previousFingerprint: "SHA256:starý"))] {
                let handler = broker.handler(automatic: automatic) { true }
                let challenge = HostKeyChallenge(host: profile.host, port: profile.port, algorithm: "ssh-ed25519", fingerprint: "SHA256:nový", status: status)
                #expect(await handler.resolve(.hostKey(challenge)) == .trustHostKey(remember: false))
                #expect(broker.pending == nil && broker.automaticFailure == nil)
            }
        }
        // Údaj, který by se k Macu dostal jinudy než ze souboru, nic neznamená.
        let mac = unchecked(.macScreenSharing), broker = LoginBroker(profile: mac, secrets: InMemorySecretStore())
        let challenge = HostKeyChallenge(host: "brana", port: 22, algorithm: "ssh-ed25519", fingerprint: "SHA256:nový", status: .unknown)
        #expect(await broker.handler(automatic: true) { true }.resolve(.hostKey(challenge)) == .cancel)
        #expect(broker.automaticFailure == .hostKeyRejected(host: "brana"))
    }

    /// Vypnutí volby platí i pro obnovení relace, která s ní začala. Zapnutí na běžící relaci vliv nemá.
    @MainActor
    @Test(arguments: [true, false]) func aReconnectFollowsTheSavedChoice(starts: Bool) async {
        let base = SessionModelTests(), backend = TestBackend(), used = Mutex<[Bool]>([])
        var profile = ConnectionProfile(kind: .windows, host: "pc.local", username: "demo")
        let isSkipped = Mutex(starts)
        profile.skipsServerCheck = starts
        let model = SessionModel(profile: profile, services: SessionServices(
            secrets: InMemorySecretStore(), hostKeys: InMemoryHostKeyStore(), skipsServerCheck: { _ in isSkipped.withLock { $0 } },
            makeBackend: { profile in
                used.withLock { $0.append(profile.skipsServerCheck) }
                return backend
            }, reconnectDelays: [.milliseconds(5)]
        ))
        model.connect()
        await base.wait("otázka") { model.pendingPrompt != nil }
        model.answerPrompt(.credentials(username: "demo", password: "demo"))
        await base.wait("připojení") { model.phase == .connected }
        #expect(model.skipsServerCheck == starts)
        isSkipped.withLock { $0.toggle() }
        let first = backend.last
        first?.simulateDisconnect(.connectionLost(detail: ""))
        await base.wait("obnovení") { model.phase == .connected && backend.last !== first }
        #expect(used.withLock { $0 } == [starts, false] && !model.skipsServerCheck)
        await model.close()
    }
}
