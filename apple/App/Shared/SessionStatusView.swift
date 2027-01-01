import RemoteDesktopCore
import RemoteKit
import SwiftUI

/// Co se s připojením děje, když zrovna není vidět živý obraz.
struct SessionStatusView: View {
    let session: any RemoteConnection
    let connect: () -> Void
    let close: () -> Void
    @State private var showsDetails = false
    @Environment(\.verticalSizeClass) private var verticalSizeClass
    @Environment(\.dynamicTypeSize) private var dynamicTypeSize

    var body: some View {
        switch session.phase {
        case .connected: EmptyView()
        case .idle: card { Text(session.profile.displayName).font(.headline) } actions: { retry("Připojit") }
        case .connecting(let step):
            card {
                ProgressView()
                Text(step?.text ?? "Připojuji").font(.headline)
            } actions: {
                secondary("Zrušit")
            }
        case .reconnecting(let attempt):
            card {
                ProgressView()
                Text("Spojení se přerušilo").font(.headline)
                Text("Obnovuji ho, pokus \(attempt).").foregroundStyle(.secondary)
            } actions: {
                secondary("Odpojit")
            }
        case .failed(let failure):
            card {
                // Na ležícím iPhonu je výška potřeba na text.
                if verticalSizeClass != .compact { Image(systemName: "exclamationmark.triangle").font(.largeTitle).foregroundStyle(.orange) }
                Text(failure.title(for: session.profile.kind)).font(.headline)
                Text(failure.advice(for: session.profile.kind)).foregroundStyle(.secondary)
                details(failure.detail)
            } actions: {
                retry("Zkusit znovu")
            }
        case .ended(let reason):
            card {
                Text(reason.title(for: session.profile.kind)).font(.headline)
                if let text = reason.redirection { Text(text).foregroundStyle(.secondary) }
                details(reason.detail)
            } actions: {
                retry("Připojit znovu")
            }
        }
    }

    @ViewBuilder private func details(_ text: String?) -> some View {
        if let text {
            DisclosureGroup("Podrobnosti", isExpanded: $showsDetails) { Text(text).font(.footnote).textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading) }
        }
    }

    @ViewBuilder private func retry(_ title: String) -> some View {
        Button(action: connect) { ButtonColumn.title(title) }.buttonStyle(.borderedProminent)
        secondary("Zavřít")
    }

    private func secondary(_ title: String) -> some View {
        Button(action: close) { ButtonColumn.title(title) }.buttonStyle(.bordered)
    }

    /// Tlačítka jsou pod sebou a stejně velká. Dlouhý text se posouvá, aby na ležícím iPhonu zůstala vidět.
    private func card(@ViewBuilder _ content: () -> some View, @ViewBuilder actions: () -> some View) -> some View {
        let text = VStack(spacing: 12, content: content)
        return VStack(spacing: 16) {
            ViewThatFits(in: .vertical) {
                text
                ScrollView { text }.scrollBounceBehavior(.basedOnSize)
            }
            ButtonColumn(spacing: 8) { actions() }.controlSize(.large)
        }
        .multilineTextAlignment(.center)
        .padding(verticalSizeClass == .compact ? 16 : 24)
        // Na ležícím iPhonu by se dvě tlačítka s největším písmem na dvou řádcích nevešla, širší karta je nechá na jednom.
        .frame(maxWidth: verticalSizeClass == .compact && dynamicTypeSize.isAccessibilitySize ? 480 : 380)
        .background(.regularMaterial, in: .rect(cornerRadius: 20))
        .padding()
    }
}

/// Tlačítka pod sebou, stejně široká a vysoká jako nejvyšší z nich: velkým písmem se některý popisek zalomí a jiný ne.
nonisolated struct ButtonColumn: Layout {
    var spacing: CGFloat

    /// Popisek, který tlačítko roztáhne na celé vyhrazené místo.
    @MainActor static func title(_ text: String) -> some View {
        Text(text).multilineTextAlignment(.center).frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    /// S ikonou před textem.
    @MainActor static func title(_ text: String, symbol: String) -> some View {
        HStack(spacing: 10) {
            Image(systemName: symbol).accessibilityHidden(true)
            Text(text).multilineTextAlignment(.center)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private func buttonHeight(_ buttons: Subviews, width: CGFloat?) -> CGFloat {
        buttons.map { $0.sizeThatFits(ProposedViewSize(width: width, height: nil)).height }.max() ?? 0
    }

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let count = CGFloat(subviews.count), width = proposal.width ?? subviews.map { $0.sizeThatFits(.unspecified).width }.max() ?? 0
        return CGSize(width: width, height: count * buttonHeight(subviews, width: width) + max(0, count - 1) * spacing)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let height = buttonHeight(subviews, width: bounds.width)
        for (index, button) in subviews.enumerated() {
            button.place(at: CGPoint(x: bounds.minX, y: bounds.minY + CGFloat(index) * (height + spacing)), proposal: ProposedViewSize(width: bounds.width, height: height))
        }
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
