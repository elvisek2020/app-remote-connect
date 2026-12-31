import RemoteDesktopInteraction
import RemoteKit
import RemoteSurface
import SwiftUI

struct SessionScreen: View {
    let session: SessionModel
    let connect: () -> Void
    let close: () -> Void
    @AppStorage("touchMode") private var storedTouchMode = ""
    @State private var isKeyboardShown = false
    @State private var showsControls = true
    @State private var visibleArea = CGRect.zero
    @Environment(\.verticalSizeClass) private var verticalSizeClass

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()
            TouchSurface(session: session, isLive: session.phase == .connected, isKeyboardShown: $isKeyboardShown, visibleArea: visibleArea)
                .ignoresSafeArea()
            VStack(spacing: 0) {
                // Při psaní na ležícím iPhonu zbývá na obraz jen úzký pruh; zavření i skrytí klávesnice má lišta kláves.
                if session.phase == .connected, !(isKeyboardShown && verticalSizeClass == .compact) { controls }
                // Prázdné místo mezi lištami: to, co z obrazu není zakryté ani klávesnicí.
                Color.clear
                    .contentShape(.rect).allowsHitTesting(false)
                    .onGeometryChange(for: CGRect.self) { $0.frame(in: .global) } action: { visibleArea = $0 }
                if session.phase == .connected, isKeyboardShown {
                    KeyBar(session: session, hide: { isKeyboardShown = false }, close: close)
                }
            }
            SessionStatusView(session: session, connect: connect, close: close)
        }
        .environment(\.colorScheme, .dark)
        .statusBarHidden()
        .persistentSystemOverlays(.hidden)
        .noticeAlert(session)
        .sheet(item: .constant(session.pendingPrompt)) { PromptSheet(session: session, prompt: $0.prompt) }
        .onAppear {
            session.touchMode = SessionModel.TouchMode(rawValue: storedTouchMode)
                ?? (UIDevice.current.userInterfaceIdiom == .phone ? .trackpad : .direct)
        }
        .onChange(of: session.touchMode) { storedTouchMode = session.touchMode.rawValue }
        .onChange(of: session.phase) { if session.phase != .connected { isKeyboardShown = false } }
    }

    private var controls: some View {
        HStack {
            Spacer()
            HStack(spacing: 4) {
                if showsControls {
                    Button("Odpojit", systemImage: "xmark", action: close)
                    Button("Klávesnice", systemImage: "keyboard") { isKeyboardShown.toggle() }
                    Menu("Zobrazení a dotyk", systemImage: "hand.point.up.left") {
                        Picker("Dotyk", selection: .init(get: { session.touchMode }, set: { session.touchMode = $0 })) {
                            Label("Jako trackpad", systemImage: "rectangle.and.hand.point.up.left").tag(SessionModel.TouchMode.trackpad)
                            Label("Přímo na obraz", systemImage: "hand.tap").tag(SessionModel.TouchMode.direct)
                        }
                        Button("Přizpůsobit obrazovce", systemImage: "arrow.down.right.and.arrow.up.left") { session.setZoom(.fit) }
                        Button("Skutečná velikost", systemImage: "1.magnifyingglass") { session.setZoom(.actualSize) }
                    }
                    if session.layout.displays.count > 1 { DisplayMenu(session: session) }
                    ShortcutMenu(session: session)
                    if session.profile.sharesClipboard {
                        PasteButton(payloadType: String.self) { texts in
                            if let text = texts.first { session.sendClipboard(text) }
                        }
                        .buttonBorderShape(.capsule)
                    }
                }
                Button(showsControls ? "Skrýt ovládání" : "Zobrazit ovládání", systemImage: showsControls ? "chevron.right" : "slider.horizontal.3") {
                    withAnimation(.snappy) { showsControls.toggle() }
                }
            }
            .labelStyle(ControlLabel())
            .padding(4)
            .background(.regularMaterial, in: .capsule)
        }
        .padding(.horizontal, 12)
        .padding(.top, 6)
    }
}

/// Ikona s dotykovou plochou širokou 44 bodů; text zůstává pro VoiceOver. S písmem roste jen tak, aby se do ní vešla.
struct ControlLabel: LabelStyle {
    var height: CGFloat = 40

    func makeBody(configuration: Configuration) -> some View {
        configuration.icon.dynamicTypeSize(...DynamicTypeSize.xxxLarge).frame(width: 44, height: height).contentShape(.rect)
            .accessibilityElement(children: .ignore)
            .accessibilityLabel { _ in configuration.title }
    }
}
