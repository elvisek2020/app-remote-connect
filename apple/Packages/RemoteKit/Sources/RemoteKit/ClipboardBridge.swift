import Foundation
import RemoteDesktopCore

/// Systémová schránka tohoto zařízení.
@MainActor
public protocol LocalPasteboard: AnyObject {
    var changeCount: Int { get }
    /// Prostý text, nebo `nil`, když schránka text nemá nebo je označený jako důvěrný.
    func plainText() -> String?
    func setPlainText(_ text: String)
}

/// Drží textovou schránku obou počítačů stejnou, dokud má okno relace fokus.
///
/// Co bylo ve schránce před připojením, se neposílá: přenáší se až to, co uživatel zkopíruje potom.
@MainActor
final class ClipboardBridge {
    static let maximumBytes = 4 * 1024 * 1024
    /// Značka správců hesel pro obsah, který se nemá nikam přenášet.
    static let concealedTypes = ["org.nspasteboard.ConcealedType", "org.nspasteboard.TransientType"]

    private let pasteboard: any LocalPasteboard
    private let sync: any ClipboardSync
    private var seenChange: Int
    private var isActive = false
    /// Aplikace je zamčená, takže se nesmí dokončit ani rozdělaný přenos.
    private var isBlocked = false
    private var pendingOffer: RemoteClipboardOffer?
    private var tasks: [Task<Void, Never>] = []

    init(pasteboard: any LocalPasteboard, sync: any ClipboardSync) {
        self.pasteboard = pasteboard
        self.sync = sync
        seenChange = pasteboard.changeCount
        let offers = sync.remoteOffers()
        tasks.append(Task { [weak self] in
            for await offer in offers {
                guard let self, !Task.isCancelled else { return }
                self.pendingOffer = offer
                if self.isActive { await self.takePendingOffer() }
            }
        })
        tasks.append(Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .milliseconds(400))
                guard let self else { return }
                if self.isActive { await self.sendIfChanged() }
            }
        })
    }

    func setActive(_ active: Bool, isBlocked: Bool = false) {
        self.isBlocked = isBlocked
        guard isActive != active else { return }
        isActive = active
        guard active else { return }
        tasks.append(Task { [weak self] in
            // Než na úlohu přijde řada, může být okno bez fokusu nebo aplikace zamčená.
            guard let self, self.isActive else { return }
            // Co se zkopírovalo tady, je novější než to, co čekalo na druhé straně.
            if await self.sendIfChanged() { self.pendingOffer = nil }
            if self.isActive { await self.takePendingOffer() }
        })
    }

    func stop() {
        isActive = false
        for task in tasks { task.cancel() }
        tasks = []
    }

    @discardableResult
    private func sendIfChanged() async -> Bool {
        let change = pasteboard.changeCount
        guard change != seenChange else { return false }
        seenChange = change
        guard let text = pasteboard.plainText(), !text.isEmpty, text.utf8.count <= Self.maximumBytes else { return false }
        do {
            try await sync.sendToRemote([ClipboardItem(text: text)])
            return true
        } catch {
            return false
        }
    }

    private func takePendingOffer() async {
        guard let offer = pendingOffer else { return }
        pendingOffer = nil
        let changeBefore = pasteboard.changeCount
        let loaded = try? await offer.load()
        if isBlocked {
            if pendingOffer == nil { pendingOffer = offer }
            return
        }
        guard let items = loaded, !Task.isCancelled,
              !items.contains(where: { item in Self.concealedTypes.contains { item.representations[$0] != nil } }),
              let text = items.compactMap(\.text).first, !text.isEmpty, text.utf8.count <= Self.maximumBytes,
              // Mezitím mohl uživatel něco zkopírovat tady, a to má přednost.
              pasteboard.changeCount == changeBefore
        else { return }
        pasteboard.setPlainText(text)
        seenChange = pasteboard.changeCount
    }
}
