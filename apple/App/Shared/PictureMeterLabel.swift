import RemoteKit
import SwiftUI

/// Měření obrazu v rohu relace, když je zapnuté v Nastavení. Dotyky a myš propouští.
struct PictureMeterLabel: View {
    let session: SessionModel
    @AppStorage(PictureSettings.measuringKey) private var isShown = false
    @State private var text: String?

    var body: some View {
        ZStack {
            if isShown, let text {
                Text(text).font(.caption).monospacedDigit().dynamicTypeSize(...DynamicTypeSize.xxLarge)
                    .padding(.horizontal, 10).padding(.vertical, 5)
                    .background(.regularMaterial, in: .rect(cornerRadius: 8))
                    .padding(8)
                    .accessibilityIdentifier("měření")
            }
        }
        .allowsHitTesting(false)
        .environment(\.colorScheme, .dark)
        .task(id: isShown) {
            text = nil
            var meter = PictureMeter()
            while isShown, !Task.isCancelled {
                if let counters = await session.pictureCounters() {
                    // První čtení ještě nemá s čím srovnat.
                    if let reading = meter.read(counters) { text = reading }
                } else {
                    text = nil
                }
                try? await Task.sleep(for: .seconds(1))
            }
        }
    }
}
