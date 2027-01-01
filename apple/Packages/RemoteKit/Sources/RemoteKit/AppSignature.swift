import Foundation
import Security

/// Do kdy systém aplikaci spustí. Vývojářský podpis má dva konce, profil a certifikát, a platí ten dřívější.
public struct AppSignature: Sendable, Hashable {
    /// Jak dlouho předem na konec upozornit.
    static let warning: TimeInterval = 30 * 24 * 3600

    public let expires: Date

    /// Podpis běžící aplikace. Nil v simulátoru a u sestavení bez profilu, které žádný konec nemá.
    public static func current(_ bundle: Bundle = .main) -> AppSignature? {
        #if os(macOS)
        let profile = bundle.bundleURL.appending(path: "Contents/embedded.provisionprofile")
        #else
        let profile = bundle.bundleURL.appending(path: "embedded.mobileprovision")
        #endif
        guard let data = try? Data(contentsOf: profile), let program = bundle.executableURL else { return nil }
        return AppSignature(profile: data, program: end(of: program))
    }

    /// - Parameters:
    ///   - profile: Soubor profilu. Jeho podpis ověřuje systém při instalaci a spuštění.
    ///   - program: Konec spustitelného souboru, kde je podpis i s certifikátem. iOS ho jinak než ze souboru nevydá.
    init?(profile: Data, program: Data) {
        struct Content: Decodable {
            let ExpirationDate: Date
            let DeveloperCertificates: [Data]
        }
        // Obsah je v podepsané obálce v čitelné podobě.
        guard let start = profile.range(of: Data("<?xml".utf8)), let end = profile.range(of: Data("</plist>".utf8), in: start.lowerBound..<profile.endIndex),
              let content = try? PropertyListDecoder().decode(Content.self, from: profile[start.lowerBound..<end.upperBound]) else { return nil }
        // V profilu bývá certifikátů víc, v podpisu je celý ten použitý. Kdyby tam nebyl, rozhoduje nejdřívější.
        let used = content.DeveloperCertificates.filter { program.range(of: $0) != nil }
        let ends = (used.isEmpty ? content.DeveloperCertificates : used).compactMap(Self.end(ofCertificate:))
        expires = ends.reduce(content.ExpirationDate, min)
    }

    public init(expires: Date) { self.expires = expires }

    private static func end(ofCertificate data: Data) -> Date? {
        SecCertificateCreateWithData(nil, data as CFData).flatMap { SecCertificateCopyNotValidAfterDate($0) as Date? }
    }

    /// Podpis je poslední v souboru. Zabere nanejvýš desítky kB, víc jen otisky stránek před ním.
    private static func end(of program: URL) -> Data {
        guard let handle = try? FileHandle(forReadingFrom: program) else { return Data() }
        defer { try? handle.close() }
        do {
            let length = try handle.seekToEnd(), tail: UInt64 = 1024 * 1024
            try handle.seek(toOffset: length > tail ? length - tail : 0)
            return try handle.readToEnd() ?? Data()
        } catch {
            return Data()
        }
    }

    /// Blíží se konec, nebo už je po něm.
    public func isEnding(now: Date = .now) -> Bool { expires.timeIntervalSince(now) < Self.warning }

    private var day: String { expires.formatted(Date.FormatStyle(locale: Locale(identifier: "cs_CZ")).day().month(.defaultDigits).year()) }

    /// Řádek do okna O aplikaci.
    public var text: String { "Podpis platí do \(day)" }

    /// Upozornění do seznamu. Nil, dokud je času dost.
    public func warningText(now: Date = .now) -> String? {
        guard isEnding(now: now) else { return nil }
        return expires > now
            ? "Podpis aplikace platí jen do \(day), potom se nespustí. Nainstaluj do té doby novou verzi."
            : "Podpis aplikace skončil \(day). Nainstaluj novou verzi, tahle se příště nemusí spustit."
    }
}
