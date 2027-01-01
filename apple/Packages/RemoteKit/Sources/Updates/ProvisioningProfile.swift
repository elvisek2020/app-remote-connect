#if os(macOS)
import Foundation
import IOKit
import Security

/// Povolení, se kterým macOS vývojářsky podepsanou aplikaci spustí. Platí jen do data konce a na vyjmenovaných Macech.
struct ProvisioningProfile {
    let expires: Date
    let devices: Set<String>
    let allowsAllDevices: Bool
    /// Certifikáty, kterými smí být aplikace podepsaná.
    let certificates: [Data]

    /// Soubor `embedded.provisionprofile`. Podpis Applu na něm kontroluje systém při spuštění.
    init(contentsOf file: URL) throws(UpdateError) {
        guard let data = try? Data(contentsOf: file) else { throw .noProfile }
        var decoder: CMSDecoder?, content: CFData?
        guard CMSDecoderCreate(&decoder) == errSecSuccess, let decoder,
              data.withUnsafeBytes({ CMSDecoderUpdateMessage(decoder, $0.baseAddress!, $0.count) }) == errSecSuccess,
              CMSDecoderFinalizeMessage(decoder) == errSecSuccess,
              CMSDecoderCopyContent(decoder, &content) == errSecSuccess, let content else { throw .noProfile }
        try self.init(plist: content as Data)
    }

    init(plist: Data) throws(UpdateError) {
        struct Content: Decodable {
            let ExpirationDate: Date
            let ProvisionedDevices: [String]?
            let ProvisionsAllDevices: Bool?
            let DeveloperCertificates: [Data]
        }
        guard let content = try? PropertyListDecoder().decode(Content.self, from: plist) else { throw .noProfile }
        expires = content.ExpirationDate
        devices = Set((content.ProvisionedDevices ?? []).map { $0.uppercased() })
        allowsAllDevices = content.ProvisionsAllDevices ?? false
        certificates = content.DeveloperCertificates
    }

    /// Spustil by s ním systém aplikaci podepsanou tímhle certifikátem na tomhle Macu?
    func check(certificate: Data?, device: String?, now: Date) throws(UpdateError) {
        guard expires > now else { throw .profileExpired }
        guard allowsAllDevices || device.map({ devices.contains($0.uppercased()) }) == true else { throw .profileWithoutThisMac }
        guard let certificate, certificates.contains(certificate) else { throw .profileWithoutCertificate }
    }

    /// Označení tohoto Macu v profilech (Provisioning UDID z Informací o systému). Zůstává v aplikaci, nikam se neposílá.
    static func thisDevice() -> String? {
        let chosen = IORegistryEntryFromPath(kIOMainPortDefault, "IODeviceTree:/chosen")
        guard chosen != 0 else { return nil }
        defer { IOObjectRelease(chosen) }
        func number(_ key: String) -> UInt64? {
            guard let data = IORegistryEntryCreateCFProperty(chosen, key as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue() as? Data, data.count <= 8 else { return nil }
            return data.reversed().reduce(0) { $0 << 8 | UInt64($1) }
        }
        guard let chip = number("chip-id"), let unique = number("unique-chip-id") else { return nil }
        return String(format: "%08llX-%016llX", chip, unique)
    }
}
#endif
