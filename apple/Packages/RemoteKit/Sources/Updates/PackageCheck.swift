#if os(macOS)
import Foundation
import Security

/// Ověření, že stažená aplikace je novější verze té, která běží, a že ji systém na tomhle Macu spustí.
public enum PackageCheck {
    /// - Parameters:
    ///   - release: Verze, pod kterou vydání na GitHubu vyšlo.
    ///   - current: Verze, která běží.
    public static func check(_ app: URL, release: ReleaseVersion, current: ReleaseVersion) throws(UpdateError) {
        guard isPlainBundle(app) else { throw .noBundle }
        guard let running = runningCode() else { throw .notInstallable }
        var candidate: SecStaticCode?
        guard SecStaticCodeCreateWithPath(app as CFURL, [], &candidate) == errSecSuccess, let candidate, let found = Signing(candidate) else { throw .badSignature }
        guard found.info["CFBundleIdentifier"] as? String == running.signing.info["CFBundleIdentifier"] as? String else { throw .otherApp }

        // Stejný podpis a bundle id, celý obsah včetně vnořeného kódu a žádný odkaz ven z aplikace.
        let flags = SecCSFlags(rawValue: kSecCSCheckAllArchitectures | kSecCSCheckNestedCode | kSecCSStrictValidate | kSecCSRestrictSymlinks)
        guard found.team == running.signing.team, SecStaticCodeCheckValidity(candidate, flags, running.requirement) == errSecSuccess else { throw .badSignature }

        for key in ["CFBundleShortVersionString", "CFBundleVersion"] {
            guard let version = (found.info[key] as? String).flatMap(ReleaseVersion.init), version == release else { throw .wrongVersion }
        }
        guard release > current else { throw .notNewer }
        if let system = found.info["LSMinimumSystemVersion"] as? String, !isSystem(atLeast: system) { throw .needsSystem(system) }

        guard found.access == running.signing.access else { throw .otherEntitlements }
        let profile = try ProvisioningProfile(contentsOf: app.appending(path: "Contents/embedded.provisionprofile"))
        try profile.check(certificate: found.certificate, device: ProvisioningProfile.thisDevice(), now: .now)
    }

    /// Bez podpisu vývojářským účtem není proti čemu novou verzi ověřit.
    public static var canVerify: Bool { runningCode() != nil }

    private static func isPlainBundle(_ app: URL) -> Bool {
        let values = try? app.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
        return values?.isDirectory == true && values?.isSymbolicLink == false
            && FileManager.default.fileExists(atPath: app.appending(path: "Contents/Info.plist").path)
    }

    private static func isSystem(atLeast text: String) -> Bool {
        guard let needed = ReleaseVersion(text) else { return false }
        let system = ProcessInfo.processInfo.operatingSystemVersion
        return ReleaseVersion("\(system.majorVersion).\(system.minorVersion).\(system.patchVersion)").map { $0 >= needed } ?? false
    }

    private static func runningCode() -> (signing: Signing, requirement: SecRequirement)? {
        var code: SecCode?, fixed: SecStaticCode?, requirement: SecRequirement?
        guard SecCodeCopySelf([], &code) == errSecSuccess, let code,
              SecCodeCopyStaticCode(code, [], &fixed) == errSecSuccess, let fixed,
              SecCodeCopyDesignatedRequirement(fixed, [], &requirement) == errSecSuccess, let requirement,
              let signing = Signing(fixed), signing.team != nil else { return nil }
        return (signing, requirement)
    }

    /// Co podpis o aplikaci říká.
    private struct Signing {
        let info: [String: Any]
        let team: String?
        let certificate: Data?
        /// Oprávnění, podle kterých Klíčenka pozná, že hesla patří téhle aplikaci.
        let access: Access

        struct Access: Equatable {
            let application, team: String?
            let keychainGroups: [String]?
        }

        init?(_ code: SecStaticCode) {
            var found: CFDictionary?
            guard SecCodeCopySigningInformation(code, SecCSFlags(rawValue: kSecCSSigningInformation | kSecCSRequirementInformation), &found) == errSecSuccess,
                  let found = found as? [String: Any], let info = found[kSecCodeInfoPList as String] as? [String: Any] else { return nil }
            self.info = info
            team = found[kSecCodeInfoTeamIdentifier as String] as? String
            certificate = (found[kSecCodeInfoCertificates as String] as? [SecCertificate])?.first.map { SecCertificateCopyData($0) as Data }
            let entitlements = found[kSecCodeInfoEntitlementsDict as String] as? [String: Any] ?? [:]
            access = Access(
                application: entitlements["com.apple.application-identifier"] as? String, team: entitlements["com.apple.developer.team-identifier"] as? String,
                keychainGroups: entitlements["keychain-access-groups"] as? [String]
            )
        }
    }
}
#endif
