import RemoteKit
import SwiftUI

/// Obrazovka zamčené aplikace. Nesmí z ní jít poznat, k čemu je kdo připojený.
struct LockView: View {
    let lock: AppLock
    /// Některé připojení běží.
    let isConnected: () -> Bool
    #if os(macOS)
    let quit: () -> Void
    #endif

    var body: some View {
        VStack(spacing: 20) {
            AppIcon(size: 80)
            VStack(spacing: 6) {
                Text("\(AppInfo.name) je zamčená").font(.title2.bold()).accessibilityAddTraits(.isHeader)
                if isConnected() { Text("Připojení běží dál.").foregroundStyle(.secondary) }
            }
            if let problem = lock.lastUnlock?.advice { Text(problem).font(.callout).fixedSize(horizontal: false, vertical: true) }
            ButtonColumn(spacing: 8) {
                Button { Task { await lock.unlock() } } label: { ButtonColumn.title("Odemknout") }
                    .buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction).disabled(lock.isVerifying)
                #if os(macOS)
                // Kdo se nemůže ověřit, by se jí jinak nezbavil.
                Button(action: quit) { ButtonColumn.title("Ukončit \(AppInfo.name)") }.buttonStyle(.bordered)
                #endif
            }
            .controlSize(.large).frame(maxWidth: 240)
        }
        .multilineTextAlignment(.center)
        .padding(32)
        .frame(maxWidth: 400)
    }
}

/// Ikona, jakou má aplikace na ploše.
struct AppIcon: View {
    let size: Double

    var body: some View {
        #if os(macOS)
        Image(nsImage: NSApp.applicationIconImage).resizable().frame(width: size, height: size).accessibilityHidden(true)
        #else
        if let icon = Self.image {
            Image(uiImage: icon).resizable().frame(width: size, height: size).clipShape(.rect(cornerRadius: size * 0.225, style: .continuous)).accessibilityHidden(true)
        }
        #endif
    }

    #if os(iOS)
    /// V katalogu obrázků pod svým jménem není.
    private static let image: UIImage? = {
        let icons = Bundle.main.infoDictionary?["CFBundleIcons"] as? [String: Any]
        let primary = icons?["CFBundlePrimaryIcon"] as? [String: Any]
        return (primary?["CFBundleIconFiles"] as? [String])?.last.flatMap(UIImage.init(named:))
    }()
    #endif
}

/// Pravidelná kontrola zámku: odchod na Macu a nečinnost všude. Běží, jen když je co hlídat.
final class LockWatch {
    private let lock: AppLock
    /// Jak dlouho podle systému nikdo nesáhl na klávesnici ani myš. Nil, když to systém neříká.
    private let idle: () -> Duration?
    private var timer: Timer?

    init(_ lock: AppLock, idle: @escaping () -> Duration?) { (self.lock, self.idle) = (lock, idle) }

    func update() {
        timer?.invalidate()
        timer = nil
        guard lock.options.isOn, !lock.isLocked else { return }
        let timer = Timer(timeInterval: 2, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                self.lock.check(idle: self.idle())
            }
        }
        timer.tolerance = 0.5
        // I s otevřenou nabídkou, při tažení a v modálním okně.
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }
}
