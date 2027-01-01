import AppKit
import Observation
import RemoteKit
import Updates

/// Aktualizace z GitHubu: RemoteApps → Zkontrolovat aktualizace…, tlačítko v Nastavení a automaticky nejvýš jednou denně.
@Observable
final class UpdateController {
    enum Key {
        static let isAutomatic = "autoCheckUpdates"
        static let lastCheck = "lastUpdateCheck"
        static let skippedVersion = "skippedUpdateVersion"
    }

    static let defaults: UserDefaults = {
        #if DEBUG
        // Zkouška aktualizace má vlastní bundle id, takže i vlastní předvolby.
        if TestSupport.dataDirectory != nil, UpdateSelfTest.folder == nil { return UserDefaults(suiteName: "cz.elvisek.remoteapps.test")! }
        #endif
        return .standard
    }()

    private(set) var isBusy = false
    @ObservationIgnored private let app: AppModel
    @ObservationIgnored private var progress: NSPanel?
    /// Neúspěšný pokus se neukládá, ale bez připojení k internetu se nemá zkoušet při každém přepnutí do aplikace.
    @ObservationIgnored private var lastAttempt: Date?

    private static let day: TimeInterval = 24 * 60 * 60

    init(app: AppModel) {
        self.app = app
        NotificationCenter.default.addObserver(forName: NSApplication.didFinishLaunchingNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.finishPreviousUpdate() }
        }
        // Aplikace může běžet celé dny, spuštění by jako příležitost nestačilo. Sestavení z Xcode by se nabízelo vyměnit pořád.
        #if !DEBUG
        NotificationCenter.default.addObserver(forName: NSApplication.didBecomeActiveNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.checkAutomatically() }
        }
        #endif
    }

    // MARK: - Kontrola

    /// Nabídka a tlačítko v Nastavení.
    func check() { Task { await check(interactive: true) } }

    /// Nejvýš jednou denně a jen ve chvíli, kdy to nikoho nevyruší.
    func checkAutomatically() {
        guard isDue else { return }
        Task {
            try? await Task.sleep(for: .seconds(3))
            if isDue { await check(interactive: false) }
        }
    }

    private var isDue: Bool {
        guard Self.defaults.object(forKey: Key.isAutomatic) as? Bool ?? true, !isBusy, isIdle else { return false }
        let last = Self.defaults.object(forKey: Key.lastCheck) as? Date ?? .distantPast
        // Datum v budoucnosti zbylo po změně hodin.
        return !(0..<Self.day).contains(-last.timeIntervalSinceNow) && lastAttempt.map { -$0.timeIntervalSinceNow > 60 * 60 } ?? true
    }

    /// Nic neběží, uživatel nemá nic rozepsaného a není zamčeno, takže ho otázka nevyruší.
    private var isIdle: Bool { runningSessions.isEmpty && !hasOpenSheet && !app.lock.isLocked }
    private var runningSessions: [any RemoteConnection] { app.connections.filter(\.isBusy) }
    private var hasOpenSheet: Bool { NSApp.modalWindow != nil || NSApp.windows.contains { $0.attachedSheet != nil } }

    func check(interactive: Bool) async {
        guard !isBusy else { return }
        isBusy = true
        lastAttempt = .now
        defer { isBusy = false }
        // Kdo s aktualizací souhlasil, musí se dozvědět i o chybě, hned od prvního kroku.
        var wasAccepted = false
        do {
            let source = Self.source()
            let release = try await source.latestRelease()
            guard let current = ReleaseVersion(AppInfo.version), release.version > current else {
                rememberCheck()
                if interactive { await inform("Máš nejnovější verzi", "\(AppInfo.name) \(AppInfo.version) je aktuální.") }
                return
            }
            if !interactive {
                // Mezitím mohl uživatel něco otevřít, nabídne se to příště.
                guard isIdle else { return }
                rememberCheck()
                if Self.defaults.string(forKey: Key.skippedVersion) == release.version.description { return }
            }
            rememberCheck()
            switch await offer(release, current: current, canSkip: !interactive) {
            case .alertFirstButtonReturn:
                wasAccepted = true
                try await install(release, from: source, current: current)
            case .alertThirdButtonReturn: Self.defaults.set(release.version.description, forKey: Key.skippedVersion)
            default: break
            }
        } catch {
            hideProgress()
            // Bez hlášky, když se nikdo neptal; zkusí se to znovu.
            if interactive || wasAccepted { await inform("Aktualizace se nepovedla", error.localizedDescription, style: .warning) }
        }
    }

    private func rememberCheck() { Self.defaults.set(Date.now, forKey: Key.lastCheck) }

    static func source() -> UpdateSource {
        #if DEBUG
        if let folder = UpdateSelfTest.folder {
            return UpdateSource(version: AppInfo.version, address: folder.appending(path: "latest.json"), downloads: folder.absoluteString)
        }
        #endif
        return UpdateSource(version: AppInfo.version)
    }

    // MARK: - Instalace

    private func install(_ release: Release, from source: UpdateSource, current: ReleaseVersion) async throws {
        let target = Bundle.main.bundleURL
        try UpdateInstaller.check(target)
        guard !hasOpenSheet else { return await askToFinish() }
        let announced = runningSessions.count
        showProgress("Stahuji \(AppInfo.name) \(release.version)…")
        let installer = try await prepare(release, from: source, replacing: target, current: current)
        hideProgress()
        // Stahování nic neblokuje, uživatel se mezitím mohl připojit nebo začít něco upravovat.
        guard !hasOpenSheet else {
            installer.discard()
            return await askToFinish()
        }
        if runningSessions.count > announced, await !confirmEndingSessions() { return installer.discard() }
        let script: Process
        do { script = try installer.start(version: release.version) } catch {
            installer.discard()
            throw error
        }
        await closeSessions()
        NSApp.terminate(nil)
        // Sem se dostane, jen když se aplikace neukončila. Skript by po ní čekal minutu.
        script.terminate()
        installer.discard()
        await inform("Aktualizace se nepovedla", "\(AppInfo.name) se nepodařilo ukončit. Zavři otevřená okna a zkus to znovu.", style: .warning)
    }

    /// Stažené po sobě uklidí hned, na konci aplikace by na to už nebyla příležitost.
    private func prepare(_ release: Release, from source: UpdateSource, replacing target: URL, current: ReleaseVersion) async throws -> UpdateInstaller {
        let folder = try await source.download(release)
        defer { try? FileManager.default.removeItem(at: folder) }
        let new = folder.appending(path: UpdateInstaller.appName)
        try PackageCheck.check(new, release: release.version, current: current)
        return try await UpdateInstaller.prepare(new, replacing: target, release: release.version, current: current)
    }

    /// Řádně odpojí relace. Na server, který neodpovídá, se nečeká.
    private func closeSessions() async {
        let connections = app.connections
        var waiting = connections.count
        for session in connections {
            Task {
                await session.close()
                waiting -= 1
            }
        }
        let deadline = ContinuousClock.now + .seconds(3)
        while waiting > 0, .now < deadline { try? await Task.sleep(for: .milliseconds(50)) }
    }

    /// Dokončí výměnu po spuštění skriptem aktualizace.
    private func finishPreviousUpdate() {
        let arguments = ProcessInfo.processInfo.arguments
        func value(_ name: String) -> String? { arguments.firstIndex(of: name).flatMap { arguments.indices.contains($0 + 1) ? arguments[$0 + 1] : nil } }
        // Až po otevření oken: verze, která spadne při startu, se nesmí počítat jako spuštěná. Na odemčení aplikace se nečeká, skript
        // by mezitím vrátil původní.
        Task {
            if let work = value(UpdateInstaller.updatedArgument) { UpdateInstaller.confirmStart(of: Bundle.main.bundleURL, work: work) }
            if let version = value(UpdateInstaller.failedArgument).flatMap(ReleaseVersion.init) {
                Self.defaults.set(version.description, forKey: Key.skippedVersion)
                await inform("Aktualizace se nepovedla", "Verze \(version) se na tomhle Macu nespustila, proto zůstává původní \(AppInfo.version). Sama se už nabízet nebude.", style: .warning)
            }
            #if DEBUG
            await UpdateSelfTest.run(self, app: app)
            #endif
        }
    }

    // MARK: - Okna

    private func offer(_ release: Release, current: ReleaseVersion, canSkip: Bool) async -> NSApplication.ModalResponse {
        var text = "Verze \(release.version), teď máš \(current). Stáhne se z GitHubu, \(AppInfo.name) se ukončí, vymění a znovu spustí."
        if !runningSessions.isEmpty { text += "\n\n\(sessionsNote)" }
        return await show(alert("Je dostupná nová verze", text, buttons: ["Nainstalovat a restartovat", "Později"] + (canSkip ? ["Přeskočit tuto verzi"] : [])))
    }

    private func confirmEndingSessions() async -> Bool {
        await show(alert("Nová verze je připravená", sessionsNote, buttons: ["Ukončit a aktualizovat", "Zrušit"])) == .alertFirstButtonReturn
    }

    private var sessionsNote: String {
        runningSessions.count == 1 ? "Máš otevřené připojení, aktualizace ho ukončí." : "Máš otevřená připojení (\(runningSessions.count)), aktualizace je ukončí."
    }

    private func askToFinish() async { await inform("Máš rozepsané okno", "Ulož ho nebo zavři a aktualizaci spusť znovu.") }

    private func inform(_ title: String, _ text: String, style: NSAlert.Style = .informational) async { _ = await show(alert(title, text, style: style)) }

    func alert(_ title: String, _ text: String, buttons: [String] = ["OK"], style: NSAlert.Style = .informational) -> NSAlert {
        let alert = NSAlert()
        alert.alertStyle = style
        alert.messageText = title
        alert.informativeText = text
        for button in buttons { alert.addButton(withTitle: button) }
        return alert
    }

    private func show(_ alert: NSAlert) async -> NSApplication.ModalResponse {
        #if DEBUG
        if UpdateSelfTest.folder != nil { return UpdateSelfTest.answer(alert) }
        #endif
        while true {
            await app.lock.untilUnlocked()
            NSApp.activate()
            let response = alert.runModal()
            // Hlášení zavřel zámek, uživatel ještě neodpověděl.
            if response != .abort { return response }
        }
    }

    private func showProgress(_ text: String) {
        let spinner = NSProgressIndicator()
        spinner.style = .spinning
        spinner.controlSize = .small
        spinner.startAnimation(nil)
        let stack = NSStackView(views: [spinner, NSTextField(labelWithString: text)])
        stack.edgeInsets = NSEdgeInsets(top: 20, left: 20, bottom: 20, right: 24)
        let panel = NSPanel(contentRect: .zero, styleMask: [.titled], backing: .buffered, defer: false)
        panel.title = "Aktualizace"
        panel.contentView = stack
        panel.isReleasedWhenClosed = false
        panel.setContentSize(stack.fittingSize)
        panel.center()
        panel.makeKeyAndOrderFront(nil)
        progress = panel
    }

    private func hideProgress() {
        progress?.close()
        progress = nil
    }
}
