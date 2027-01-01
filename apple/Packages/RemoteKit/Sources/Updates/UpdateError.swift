import Foundation

public enum UpdateError: LocalizedError, Equatable {
    case noRelease, http(Int), unreadableRelease, missingAsset(ReleaseVersion), untrustedAddress
    case notInstallable, translocated, notWritable(String), tool(String)
    case noBundle, otherApp, badSignature, wrongVersion, notNewer, needsSystem(String), otherEntitlements
    case noProfile, profileExpired, profileWithoutThisMac, profileWithoutCertificate

    public var errorDescription: String? {
        switch self {
        case .noRelease: "Na GitHubu zatím není žádné vydání."
        case .http(let code): "GitHub odpověděl chybou \(code)."
        case .unreadableRelease: "Odpověď z GitHubu nejde přečíst."
        case .missingAsset(let version): "Ve vydání \(version) chybí aplikace pro Mac."
        case .untrustedAddress: "Aktualizace neleží na stránce projektu na GitHubu, proto ji nestahuji."
        case .notInstallable: "Tahle kopie není podepsaná vývojářským účtem, takže nejde ověřit, že nová verze je od stejného autora. Nainstaluj ji ručně."
        case .translocated: "macOS spustil RemoteApps z dočasného místa, kde ji vyměnit nejde. Ukonči ji, přetáhni ve Finderu do složky Aplikace a spusť odtamtud."
        case .notWritable(let folder): "Do složky \(folder) nemáš právo zapisovat. Přesuň RemoteApps do složky Aplikace, nebo ji aktualizuj z účtu správce."
        case .tool: "Balíček s aktualizací se nepodařilo rozbalit."
        case .noBundle: "Ve staženém balíčku není RemoteApps."
        case .otherApp: "Ve staženém balíčku je jiná aplikace, neinstaluji ji."
        case .badSignature: "Stažená aplikace není podepsaná stejně jako nainstalovaná, neinstaluji ji."
        case .wrongVersion: "Verze stažené aplikace neodpovídá vydání, neinstaluji ji."
        case .notNewer: "Stažená aplikace není novější než nainstalovaná, neinstaluji ji."
        case .needsSystem(let version): "Nová verze potřebuje macOS \(version) nebo novější."
        case .otherEntitlements: "Nová verze má jiná oprávnění a nedostala by se k uloženým heslům, neinstaluji ji."
        case .noProfile: "V nové verzi chybí povolení ke spuštění, neinstaluji ji."
        case .profileExpired: "Nové verzi už skončila platnost a nespustila by se. Počkej na další vydání."
        case .profileWithoutThisMac: "Nová verze nemá povoleno běžet na tomhle Macu, nespustila by se. Mac musí autor nejdřív přidat."
        case .profileWithoutCertificate: "Povolení ke spuštění v nové verzi neodpovídá jejímu podpisu, nespustila by se."
        }
    }
}
