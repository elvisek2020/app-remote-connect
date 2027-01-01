import RemoteKit
import SwiftUI

/// Údaje o aplikaci, stejné v okně na Macu i na obrazovce iPhonu a iPadu.
enum AppInfo {
    static let name = "RemoteApps"
    static let author = "Autor: ElvisEK"
    static let summary = "Vzdálený přístup k Macu, Windows a SSH"
    static let copyright = "© 2027 ElvisEK"
    static let licensesTitle = "Licence použitých součástí"
    static let project = URL(string: "https://github.com/elvisek2020/app-remote-connect")!
    static let projectTitle = "github.com/elvisek2020/app-remote-connect"
    static let licenses = URL(string: "https://github.com/elvisek2020/app-remote-connect/blob/main/apple/THIRD_PARTY_LICENSES.md")!

    /// Čas sestavení RRRRMMDD.HHMM, dosazují ho skripty install.sh a publish.sh. Sestavení z Xcode má 0.
    static var version: String { Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0" }

    /// Do kdy platí podpis. Nil v simulátoru a u sestavení bez podpisu.
    static let signature: AppSignature? = {
        #if DEBUG
        if let signature = TestSupport.signature { return signature }
        #endif
        return .current()
    }()
}

#if os(iOS)
/// O aplikaci na iPhonu a iPadu. Mac má místo ní systémové okno (`AboutPanel`).
struct AboutView: View {
    @Environment(\.dismiss) private var dismiss
    @ScaledMetric private var iconSize = 96.0

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(spacing: 4) {
                    AppIcon(size: iconSize).padding(.bottom, 12)
                    Text(AppInfo.name).font(.title2.bold()).accessibilityAddTraits(.isHeader)
                    Text("Verze \(AppInfo.version)").textSelection(.enabled)
                    if let signature = AppInfo.signature { Text(signature.text).foregroundStyle(signature.isEnding() ? .orange : .secondary) }
                    VStack(spacing: 4) {
                        Text(AppInfo.author)
                        Link(AppInfo.projectTitle, destination: AppInfo.project)
                    }
                    .padding(.top, 16)
                    Text(AppInfo.summary).foregroundStyle(.secondary).padding(.top, 16)
                    VStack(spacing: 4) {
                        Text(AppInfo.copyright)
                        Link(AppInfo.licensesTitle, destination: AppInfo.licenses)
                    }
                    .padding(.top, 16)
                }
                .font(.subheadline)
                .multilineTextAlignment(.center)
                .frame(maxWidth: .infinity)
                .padding(24)
            }
            .scrollBounceBehavior(.basedOnSize)
            .navigationTitle("O aplikaci")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { ToolbarItem(placement: .confirmationAction) { Button("Hotovo") { dismiss() } } }
        }
    }
}
#endif
