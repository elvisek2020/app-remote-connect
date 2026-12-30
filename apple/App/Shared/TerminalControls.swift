import SwiftUI

/// Velikost písma terminálu, společná pro všechna připojení na tomto zařízení.
enum TerminalFont {
    static let key = "terminalFontSize"
    static let range = 8.0...28.0
    #if os(macOS)
    static let standard = 13.0
    #else
    static let standard = 12.0
    #endif
}

struct FontSizeButtons: View {
    @AppStorage(TerminalFont.key) private var size = TerminalFont.standard

    var body: some View {
        Button("Zmenšit písmo", systemImage: "textformat.size.smaller") { size = max(size - 1, TerminalFont.range.lowerBound) }
            .disabled(size <= TerminalFont.range.lowerBound)
        Button("Zvětšit písmo", systemImage: "textformat.size.larger") { size = min(size + 1, TerminalFont.range.upperBound) }
            .disabled(size >= TerminalFont.range.upperBound)
    }
}
