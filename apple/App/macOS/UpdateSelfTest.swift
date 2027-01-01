#if DEBUG
import AppKit
import RemoteKit
import SwiftUI
import Updates

/// Zkouška aktualizace bez GitHubu, spouští ji testing/mac/update-test.sh. „Vydání“ i vyměňovaná aplikace leží v dočasné složce,
/// na otázky odpovídá test a všechno zapisuje do `log.txt`. Proměnné prostředí mají zkušební aplikace v Info.plist (`LSEnvironment`),
/// takže je dostane i verze, kterou spustí skript výměny.
enum UpdateSelfTest {
    /// `REMOTEAPPS_UPDATE_TEST`: dočasná složka testu s `latest.json` a balíčky.
    static let folder = ProcessInfo.processInfo.environment["REMOTEAPPS_UPDATE_TEST"].map { URL(filePath: $0, directoryHint: .isDirectory) }
    private static let argument = "-RemoteAppsUpdateTest"

    /// Zkušební sestavení spuštěné kvůli aktualizaci se bez oddělených dat ukončí dřív, než by na ta skutečná sáhlo.
    static func protectRealData() {
        let isUpdate = !Set(ProcessInfo.processInfo.arguments).isDisjoint(with: [argument, UpdateInstaller.updatedArgument, UpdateInstaller.failedArgument])
        if isUpdate || folder != nil, TestSupport.dataDirectory == nil || folder == nil { exit(3) }
    }

    /// Zapíše okno a vybere první tlačítko, tedy souhlas.
    static func answer(_ alert: NSAlert) -> NSApplication.ModalResponse {
        log("okno", "\(alert.messageText) | \(alert.informativeText.replacing("\n", with: " ")) | \(alert.buttons.map(\.title).joined(separator: ", "))")
        return .alertFirstButtonReturn
    }

    static func run(_ updates: UpdateController, app: AppModel) async {
        guard folder != nil else { return }
        log("start", AppInfo.version)
        // Po výměně aplikaci nechá běžet, ukončí ji skript.
        guard let step = UserDefaults.standard.string(forKey: String(argument.dropFirst())) else { return }
        try? await Task.sleep(for: .seconds(1))
        switch step {
        case "check": await updates.check(interactive: true)
        case "automatic":
            updates.checkAutomatically()
            try? await Task.sleep(for: .seconds(4))
            while updates.isBusy { try? await Task.sleep(for: .milliseconds(100)) }
        case "session":
            await openSession(app)
            await updates.check(interactive: true)
        case "sheet":
            let sheet = NSPanel(contentRect: .init(x: 0, y: 0, width: 200, height: 100), styleMask: .titled, backing: .buffered, defer: false)
            NSApp.windows.first { $0.isVisible && $0.level == .normal }?.beginSheet(sheet) { _ in }
            await updates.check(interactive: true)
            // Otevřený list ukončení brání.
            exit(0)
        case "reject": await tryPackages()
        case "windows": await showWindows(updates, app)
        default: log("chyba", "neznámý krok \(step)")
        }
        NSApp.terminate(nil)
    }

    /// Každý balíček z `packages/` se vydává za novou verzi z `latest.json`; do záznamu jde, proč neprošel.
    private static func tryPackages() async {
        guard let folder, let current = ReleaseVersion(AppInfo.version) else { return }
        let packages = (try? FileManager.default.contentsOfDirectory(at: folder.appending(path: "packages"), includingPropertiesForKeys: nil)) ?? []
        for package in packages.sorted(by: { $0.path < $1.path }) {
            var result = "přijato"
            do {
                let version = try await UpdateController.source().latestRelease().version
                let unpacked = try await UpdateController.source().download(Release(version: version, zipURL: package))
                defer { try? FileManager.default.removeItem(at: unpacked) }
                try PackageCheck.check(unpacked.appending(path: UpdateInstaller.appName), release: version, current: current)
            } catch let error as UpdateError {
                result = "\(error)"
            } catch {
                result = "jiná chyba: \(error)"
            }
            log(package.deletingPathExtension().lastPathComponent, result)
        }
    }

    /// Relace k serveru, který spojení přijme a mlčí, takže se pořád připojuje.
    private static func openSession(_ app: AppModel) async {
        guard let port = ProcessInfo.processInfo.environment["REMOTEAPPS_UPDATE_TEST_PORT"].flatMap(Int.init) else { return }
        var profile = ConnectionProfile(kind: .ssh)
        profile.host = "127.0.0.1"
        profile.port = .init(port)
        do { try app.save(profile) } catch { return log("chyba", "\(error)") }
        app.session(for: profile.id)?.connect()
        try? await Task.sleep(for: .seconds(1))
    }

    /// Snímky oken pro kontrolu vzhledu a položky nabídky.
    private static func showWindows(_ updates: UpdateController, _ app: AppModel) async {
        let menu = NSApp.mainMenu?.items.first?.submenu?.items ?? []
        log("nabídka", menu.map { $0.isSeparatorItem ? "—" : $0.title + ($0.keyEquivalent.isEmpty ? "" : " ⌘\($0.keyEquivalent)") }.joined(separator: " / "))
        let before = Set(NSApp.windows)
        AboutPanel.show()
        if let about = NSApp.windows.first(where: { !before.contains($0) && $0.isVisible }) {
            await snapshot("o-aplikaci", of: about)
            about.close()
        }
        let settings = NSWindow(contentViewController: NSHostingController(rootView: SettingsView(updates: updates).environment(app).defaultAppStorage(AppDefaults.store)))
        settings.title = "Nastavení"
        settings.styleMask = [.titled, .closable]
        settings.isReleasedWhenClosed = false
        settings.makeKeyAndOrderFront(nil)
        await snapshot("nastaveni", of: settings)
        settings.close()
    }

    private static func snapshot(_ name: String, of window: NSWindow) async {
        try? await Task.sleep(for: .seconds(1))
        guard let folder, let view = window.contentView?.superview, let image = view.bitmapImageRepForCachingDisplay(in: view.bounds) else {
            return log("chyba", "snímek \(name)")
        }
        view.cacheDisplay(in: view.bounds, to: image)
        try? image.representation(using: .png, properties: [:])?.write(to: folder.appending(path: "\(name).png"))
        log("okno-id", "\(name) \(window.windowNumber)")
        // Skript mezitím může vyfotit skutečné okno.
        try? await Task.sleep(for: .seconds(1.5))
    }

    private static func log(_ name: String, _ text: String) {
        guard let file = folder?.appending(path: "log.txt") else { return }
        let line = Data("\(name): \(text)\n".utf8)
        if let handle = try? FileHandle(forWritingTo: file) {
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: line)
            try? handle.close()
        } else {
            try? line.write(to: file)
        }
    }
}
#endif
