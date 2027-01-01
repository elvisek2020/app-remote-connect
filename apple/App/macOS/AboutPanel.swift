import AppKit

/// Systémové okno O aplikaci.
enum AboutPanel {
    static func show() {
        let centered = NSMutableParagraphStyle()
        centered.alignment = .center
        let text: [NSAttributedString.Key: Any] = [.font: NSFont.systemFont(ofSize: NSFont.smallSystemFontSize), .foregroundColor: NSColor.labelColor, .paragraphStyle: centered]
        let credits = NSMutableAttributedString()
        func add(_ string: String, _ extra: [NSAttributedString.Key: Any] = [:]) { credits.append(NSAttributedString(string: string, attributes: text.merging(extra) { $1 })) }
        add(AppInfo.author + "\n")
        add(AppInfo.projectTitle, [.link: AppInfo.project])
        add("\n\n\(AppInfo.summary)", [.foregroundColor: NSColor.secondaryLabelColor])
        if let signature = AppInfo.signature { add("\n\n\(signature.text)", [.foregroundColor: signature.isEnding() ? NSColor.systemOrange : .secondaryLabelColor]) }
        add("\n\n\(AppInfo.copyright)\n")
        add(AppInfo.licensesTitle, [.link: AppInfo.licenses])
        // Prázdné číslo sestavení skryje závorku za verzí, je stejné. Copyright je už v textu, aby byly licence až pod ním.
        NSApp.orderFrontStandardAboutPanel(options: [
            .applicationName: AppInfo.name, .applicationVersion: AppInfo.version, .version: "", .credits: credits,
            .init(rawValue: "Copyright"): "",
        ])
        NSApp.activate()
    }
}
