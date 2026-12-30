import RemoteDesktopCore
import RemoteKit
import SwiftUI

/// Co se s připojením děje, když zrovna není vidět živý obraz.
struct SessionStatusView: View {
    let session: any RemoteConnection
    let connect: () -> Void
    let close: () -> Void

    var body: some View {
        switch session.phase {
        case .connected: EmptyView()
        case .idle: card { retry("Připojit") }
        case .connecting(let step):
            card {
                ProgressView()
                Text(step?.text ?? "Připojuji").font(.headline)
                Button("Zrušit", action: close)
            }
        case .reconnecting(let attempt):
            card {
                ProgressView()
                Text("Spojení se přerušilo").font(.headline)
                Text("Obnovuji ho, pokus \(attempt).").foregroundStyle(.secondary)
                Button("Odpojit", action: close)
            }
        case .failed(let failure):
            card {
                Image(systemName: "exclamationmark.triangle").font(.largeTitle).foregroundStyle(.orange)
                Text(failure.title(for: session.profile.kind)).font(.headline)
                Text(failure.advice(for: session.profile.kind)).foregroundStyle(.secondary)
                details(failure.detail)
                retry("Zkusit znovu")
            }
        case .ended(let reason):
            card {
                Text(reason.title(for: session.profile.kind)).font(.headline)
                details(reason.detail)
                retry("Připojit znovu")
            }
        }
    }

    @ViewBuilder private func details(_ text: String?) -> some View {
        if let text {
            DisclosureGroup("Podrobnosti") { Text(text).font(.footnote).textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading) }
        }
    }

    private func retry(_ title: String) -> some View {
        HStack {
            Button("Zavřít", action: close)
            Button(title, action: connect).buttonStyle(.borderedProminent)
        }
    }

    private func card(@ViewBuilder _ content: () -> some View) -> some View {
        VStack(spacing: 12, content: content)
            .multilineTextAlignment(.center)
            .padding(24)
            .frame(maxWidth: 380)
            .background(.regularMaterial, in: .rect(cornerRadius: 20))
            .padding()
    }
}

/// Nabídky společné pro lištu na Macu i na iPhonu a iPadu.
struct DisplayMenu: View {
    let session: SessionModel

    var body: some View {
        Menu("Displej", systemImage: "display.2") {
            ForEach(session.layout.displays) { display in
                Button { session.select(display.id) } label: {
                    let size = display.pixelSize
                    if display.id == session.selectedDisplay {
                        Label("\(display.name) (\(size.width) × \(size.height))", systemImage: "checkmark")
                    } else {
                        Text("\(display.name) (\(size.width) × \(size.height))")
                    }
                }
            }
        }
    }
}

extension View {
    /// Sdělení, které spojení nepřerušilo, ale uživatel o něm má vědět.
    func noticeAlert(_ session: (any RemoteConnection)?) -> some View {
        alert("Upozornění", isPresented: .init(get: { session?.notice != nil }, set: { if !$0 { session?.notice = nil } })) {
            Button("OK") {}
        } message: {
            Text(session?.notice ?? "")
        }
    }
}
