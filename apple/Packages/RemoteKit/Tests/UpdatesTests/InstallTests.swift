#if os(macOS)
import Foundation
import Testing
@testable import Updates

@Suite("Aktualizace: povolení ke spuštění a výměna")
struct InstallTests {
    private let certificate = Data([1, 2, 3])
    private let now = Date(timeIntervalSince1970: 1_800_000_000)

    private func profile(expires: Date, devices: [String]? = ["0000AAAA-0011BBBB22223333"], everywhere: Bool? = nil) throws -> ProvisioningProfile {
        var plist: [String: Any] = ["ExpirationDate": expires, "DeveloperCertificates": [certificate], "Name": "cokoli"]
        plist["ProvisionedDevices"] = devices
        plist["ProvisionsAllDevices"] = everywhere
        return try ProvisioningProfile(plist: PropertyListSerialization.data(fromPropertyList: plist, format: .xml, options: 0))
    }

    @Test func profileHasToFitThisMac() throws {
        let valid = try profile(expires: now + 60)
        try valid.check(certificate: certificate, device: "0000aaaa-0011bbbb22223333", now: now)
        #expect(throws: UpdateError.profileExpired) { try valid.check(certificate: certificate, device: "0000AAAA-0011BBBB22223333", now: now + 60) }
        #expect(throws: UpdateError.profileWithoutThisMac) { try valid.check(certificate: certificate, device: "0000AAAA-0011BBBB22223334", now: now) }
        #expect(throws: UpdateError.profileWithoutThisMac) { try valid.check(certificate: certificate, device: nil, now: now) }
        #expect(throws: UpdateError.profileWithoutCertificate) { try valid.check(certificate: Data([9]), device: "0000AAAA-0011BBBB22223333", now: now) }
        #expect(throws: UpdateError.profileWithoutCertificate) { try valid.check(certificate: nil, device: "0000AAAA-0011BBBB22223333", now: now) }
        try profile(expires: now + 60, devices: nil, everywhere: true).check(certificate: certificate, device: nil, now: now)
        #expect(throws: UpdateError.profileWithoutThisMac) { try profile(expires: now + 60, devices: nil).check(certificate: certificate, device: "x", now: now) }
    }

    @Test func rejectsUnreadableProfile() {
        #expect(throws: UpdateError.noProfile) { try ProvisioningProfile(plist: Data("{}".utf8)) }
        #expect(throws: UpdateError.noProfile) { try ProvisioningProfile(contentsOf: URL(filePath: "/nic/embedded.provisionprofile")) }
        #expect(throws: UpdateError.noProfile) { try ProvisioningProfile(contentsOf: URL(filePath: "/etc/hosts")) }
    }

    /// Stejný tvar, jaký mají zařízení v profilech.
    @Test func knowsThisMac() throws {
        let device = try #require(ProvisioningProfile.thisDevice())
        #expect(device.wholeMatch(of: /[0-9A-F]{8}-[0-9A-F]{16}/) != nil)
    }

    @Test func refusesPlacesItCannotReplace() throws {
        let moved = URL(filePath: "/private/var/folders/x/AppTranslocation/1234/d/RemoteApps.app")
        #expect(throws: UpdateError.translocated) { try UpdateInstaller.check(moved) }
        #expect(throws: UpdateError.notWritable("/System/Applications")) { try UpdateInstaller.check(URL(filePath: "/System/Applications/Chess.app")) }
    }

    /// Skript výměny podle toho pozná novou verzi, která startuje pomalu. Jinak by ji za běhu vyměnil zpátky.
    @Test(arguments: ["Aplikace", "Složka č", "a 'b\" $(x) [y]"]) func theScriptFindsTheRunningApp(folder: String) throws {
        let root = URL.temporaryDirectory.appending(path: UUID().uuidString).resolvingSymlinksInPath()
        defer { try? FileManager.default.removeItem(at: root) }
        let app = root.appending(path: "\(folder)/RemoteApps.app"), program = app.appending(path: "Contents/MacOS/RemoteApps")
        try FileManager.default.createDirectory(at: program.deletingLastPathComponent(), withIntermediateDirectories: true)
        try FileManager.default.copyItem(at: URL(filePath: "/bin/sleep"), to: program)
        let line = try #require(UpdateInstaller.script.split(separator: "\n").first { $0.hasPrefix("is_running()") })
        func isRunning() throws -> Bool {
            let shell = Process()
            shell.executableURL = URL(filePath: "/bin/sh")
            shell.arguments = ["-c", "TARGET=$1\n\(line)\nis_running", "test", app.path]
            // Aplikace spuštěná z Finderu jazyk v prostředí nemá.
            shell.environment = ["PATH": "/usr/bin:/bin"]
            try shell.run()
            shell.waitUntilExit()
            return shell.terminationStatus == 0
        }
        #expect(try !isRunning())
        let process = Process()
        process.executableURL = program
        process.arguments = ["30"]
        try process.run()
        defer { process.terminate() }
        #expect(try isRunning())
    }

    /// Údaj z příkazové řádky nesmí vytvořit soubor jinde než v pracovní složce vedle aplikace.
    @Test func confirmsStartOnlyBesideTheApp() throws {
        let root = URL.temporaryDirectory.appending(path: UUID().uuidString).resolvingSymlinksInPath()
        defer { try? FileManager.default.removeItem(at: root) }
        let app = root.appending(path: "RemoteApps.app"), work = root.appending(path: ".RemoteApps-update-1"), other = root.appending(path: "jina")
        for folder in [work, other] { try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true) }
        for path in [work.path, other.path, work.path + "/../jina", "/tmp"] { UpdateInstaller.confirmStart(of: app, work: path) }
        #expect(FileManager.default.fileExists(atPath: work.appending(path: "started").path))
        #expect(!FileManager.default.fileExists(atPath: other.appending(path: "started").path))
    }
}
#endif
