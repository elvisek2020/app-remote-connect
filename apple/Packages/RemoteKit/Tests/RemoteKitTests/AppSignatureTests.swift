#if os(macOS)
import Foundation
import Testing
@testable import RemoteKit

struct AppSignatureTests {
    private func certificate(days: Int) throws -> Data {
        let folder = temporaryDirectory()
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = folder.appending(path: "certifikat")
        try KeyFactory.run("/usr/bin/openssl", [
            "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", folder.appending(path: "klic").path, "-subj", "/CN=zkouska", "-days", String(days), "-outform", "DER", "-out", file.path,
        ])
        return try Data(contentsOf: file)
    }

    /// Obálka kolem obsahu se nečte, takže stačí cokoli.
    private func profile(expires: Date, _ certificates: [Data]) throws -> Data {
        let content = try PropertyListSerialization.data(fromPropertyList: ["ExpirationDate": expires, "DeveloperCertificates": certificates, "Name": "cokoli"], format: .xml, options: 0)
        return Data([0x30, 0x82, 1, 2]) + content + Data([0, 0xFF, 1])
    }

    @Test func theEarlierEndCounts() throws {
        let day: TimeInterval = 24 * 3600, used = try certificate(days: 50), other = try certificate(days: 10), now = Date.now
        func days(_ signature: AppSignature?) -> Int? { signature.map { Int(($0.expires.timeIntervalSince(now) / day).rounded()) } }
        let program = Data(count: 100) + used + Data(count: 50)
        // Jiný certifikát v profilu nerozhoduje, i když skončí dřív.
        #expect(days(AppSignature(profile: try profile(expires: now + 90 * day, [other, used]), program: program)) == 50)
        #expect(days(AppSignature(profile: try profile(expires: now + 20 * day, [other, used]), program: program)) == 20)
        // Když se použitý nenajde, platí to horší.
        #expect(days(AppSignature(profile: try profile(expires: now + 90 * day, [other, used]), program: Data())) == 10)
        #expect(days(AppSignature(profile: try profile(expires: now + 90 * day, []), program: program)) == 90)
        #expect(AppSignature(profile: Data("nesmysl".utf8), program: program) == nil && AppSignature(profile: Data("<?xml </plist>".utf8), program: program) == nil)
    }

    @Test func warnsThirtyDaysAhead() {
        let day: TimeInterval = 24 * 3600, end = Date(timeIntervalSince1970: 1_823_000_000), signature = AppSignature(expires: end)
        // Systém dává do data úzké pevné mezery.
        func plain(_ text: String?) -> String { (text ?? "").replacing("\u{202F}", with: " ").replacing("\u{A0}", with: " ") }
        #expect(plain(signature.text) == "Podpis platí do 8. 10. 2027")
        #expect(!signature.isEnding(now: end - 30 * day) && signature.warningText(now: end - 31 * day) == nil)
        #expect(signature.isEnding(now: end - 30 * day + 1) && plain(signature.warningText(now: end - 5 * day)).contains("platí jen do 8. 10. 2027"))
        #expect(signature.warningText(now: end + 1)?.hasPrefix("Podpis aplikace skončil") == true)
    }

    /// Testovací program profil nemá, stejně jako sestavení pro simulátor.
    @Test func aBuildWithoutAProfileHasNoEnd() { #expect(AppSignature.current(Bundle(path: "/System/Applications/Chess.app")!) == nil) }
}
#endif
