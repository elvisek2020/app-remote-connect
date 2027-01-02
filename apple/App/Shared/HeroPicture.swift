import SwiftUI

/// Obrázek na hlavní stránce. Jen zdobí, VoiceOver ho přeskočí.
struct HeroPicture: View {
    var body: some View {
        Image(decorative: "Hero").resizable().aspectRatio(2, contentMode: .fit)
            .clipShape(.rect(cornerRadius: 24))
    }
}

#if os(iOS)
/// Pruh nad seznamem. Na šířku se ukáže jen střed obrázku a zbytek doplní přechod v barvách jeho krajů, aby se okna neuřízla.
struct HeroBanner: View {
    @Environment(\.verticalSizeClass) private var verticalSizeClass
    @Environment(\.horizontalSizeClass) private var horizontalSizeClass

    private static let edges: [Gradient.Stop] = [
        .init(color: Color(red: 0.03, green: 0.09, blue: 0.47), location: 0),
        .init(color: Color(red: 0.04, green: 0.12, blue: 0.52), location: 0.35),
        .init(color: Color(red: 0.11, green: 0.31, blue: 0.86), location: 0.65),
        .init(color: Color(red: 0.13, green: 0.35, blue: 0.93), location: 1),
    ]

    private var height: CGFloat { verticalSizeClass == .compact ? 100 : horizontalSizeClass == .regular ? 170 : 130 }

    var body: some View {
        Color.clear
            .frame(maxWidth: .infinity).frame(height: height)
            .background { LinearGradient(stops: Self.edges, startPoint: .leading, endPoint: .trailing) }
            .overlay {
                Color.clear.frame(maxWidth: height * 3)
                    .overlay { Image(decorative: "Hero").resizable().scaledToFill() }
                    .clipped()
                    .mask {
                        LinearGradient(
                            stops: [.init(color: .clear, location: 0), .init(color: .black, location: 0.12), .init(color: .black, location: 0.88), .init(color: .clear, location: 1)],
                            startPoint: .leading, endPoint: .trailing
                        )
                    }
            }
            .clipShape(.rect(cornerRadius: 20))
            .accessibilityHidden(true)
    }
}
#endif
