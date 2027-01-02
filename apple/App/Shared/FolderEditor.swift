import RemoteKit
import SwiftUI

struct FolderEditor: View {
    @Environment(AppModel.self) private var app
    @Environment(\.dismiss) private var dismiss
    @State private var folder: ConnectionFolder
    private let original: ConnectionFolder
    private let isNew: Bool
    private let onSave: (ConnectionFolder) -> Void
    @State private var problem: String?
    @FocusState private var isNameFocused: Bool

    init(folder: ConnectionFolder, isNew: Bool, onSave: @escaping (ConnectionFolder) -> Void = { _ in }) {
        _folder = State(initialValue: folder)
        original = folder
        self.isNew = isNew
        self.onSave = onSave
    }

    var body: some View {
        // Složek může být pět set a strom se pokaždé počítá znovu.
        let tree = app.tree, shown = shownParent
        FormSheet(
            title: isNew ? "Nová složka" : "Upravit složku", isChanged: folder != original,
            cancel: { dismiss() }, confirm: .init(title: "Uložit", isEnabled: canSave, perform: save)
        ) {
            Section {
                HStack(spacing: 14) {
                    FolderBadge(folder, size: 44)
                    TextField("Název", text: $folder.name, prompt: Text("Název složky")).labelsHidden().font(.title3).accessibilityLabel("Název")
                        .focused($isNameFocused).submitLabel(.done).onSubmit { if canSave { save() } }
                }
                Picker(selection: parent) {
                    Text("Nejvyšší úroveň").tag(UUID?.none)
                    FolderOptions(tree: tree) { isOffered($0, in: tree, shown) }
                } label: {
                    Text("Umístění")
                } currentValueLabel: {
                    Text(shownParent.flatMap { app.folders[$0]?.name } ?? "Nejvyšší úroveň")
                }
            } footer: {
                if let problem {
                    Text(problem).foregroundStyle(.red)
                } else if !canSave, !folder.name.isEmpty, folder.name.count >= ConnectionFolder.longestName {
                    Text("Název může mít nejvýš \(ConnectionFolder.longestName) znaků.").foregroundStyle(.red)
                }
            }
            StyleSections(
                icon: .init(get: { folder.icon }, set: { if let icon = $0.flatMap(ConnectionFolder.Icon.init) { folder.knownIcon = icon } }),
                color: .init(get: { folder.color }, set: { if let color = $0.flatMap(ConnectionFolder.Color.init) { folder.knownColor = color } })
            )
        }
        .scrollDismissesKeyboard(.immediately)
        .onAppear { isNameFocused = isNew }
    }

    /// Kam se složka i s podsložkami vejde. Vybrané místo zůstává v nabídce, i kdyby se mezitím zaplnilo.
    private func isOffered(_ other: ConnectionFolder, in tree: ConnectionTree, _ shown: UUID?) -> Bool {
        other.id == shown || (isNew ? tree.canAddFolder(to: other.id) : tree.canMove(folder: folder.id, to: other.id))
    }

    /// Kde se složka ukazuje. Odkaz na složku, která tu není, zůstane, dokud uživatel nevybere jinou.
    private var shownParent: UUID? { folder.parent == original.parent && !isNew ? app.tree.parent(of: folder.id) : folder.parent.flatMap { app.folders[$0]?.id } }
    private var parent: Binding<UUID?> { Binding { shownParent } set: { folder.parent = $0 } }

    private var canSave: Bool { ConnectionFolder.validName(folder.name) != nil }

    private func save() {
        do {
            try app.save(folder, editedFrom: isNew ? nil : original)
            onSave(folder)
            dismiss()
        } catch {
            problem = error.localizedDescription
        }
    }
}
