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
                    FolderOptions(tree: app.tree, isOffered: isOffered)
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
            Section {
                grid(ConnectionFolder.Color.allCases, title: \.title, isSelected: { $0.rawValue == folder.color }) { folder.knownColor = $0 } label: { color in
                    Circle().fill(FolderTint(color)).frame(width: 30, height: 30)
                        .overlay { if color.rawValue == folder.color { Image(systemName: "checkmark").font(.footnote.bold()).foregroundStyle(.background) } }
                }
            } header: {
                Text("Barva")
            }
            Section {
                grid(ConnectionFolder.Icon.allCases, title: \.title, isSelected: { $0.rawValue == folder.icon }) { folder.knownIcon = $0 } label: { icon in
                    let isSelected = icon.rawValue == folder.icon
                    Image(systemName: icon.symbol).font(.title3)
                        .foregroundStyle(isSelected ? AnyShapeStyle(FolderTint(folder.knownColor)) : AnyShapeStyle(.secondary))
                        .frame(width: 44, height: 40)
                        .background { if isSelected { RoundedRectangle(cornerRadius: 10).fill(FolderTint(folder.knownColor).opacity(0.16)) } }
                }
            } header: {
                Text("Ikona")
            } footer: {
                if ConnectionFolder.Icon(rawValue: folder.icon) == nil || ConnectionFolder.Color(rawValue: folder.color) == nil {
                    Text("Složka má ikonu nebo barvu z novější verze aplikace. Když nevybereš jinou, zůstane jí.")
                }
            }
        }
        .scrollDismissesKeyboard(.immediately)
        .onAppear { isNameFocused = isNew }
    }

    /// Kam se složka i s podsložkami vejde. Vybrané místo zůstává v nabídce, i kdyby se mezitím zaplnilo.
    private func isOffered(_ other: ConnectionFolder) -> Bool {
        let tree = app.tree
        return other.id == shownParent || (isNew ? tree.canAddFolder(to: other.id) : tree.canMove(folder: folder.id, to: other.id))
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

    private func grid<Item: Hashable>(
        _ items: [Item], title: KeyPath<Item, String>, isSelected: @escaping (Item) -> Bool, select: @escaping (Item) -> Void,
        @ViewBuilder label: @escaping (Item) -> some View
    ) -> some View {
        LazyVGrid(columns: [GridItem(.adaptive(minimum: 44), spacing: 6)], spacing: 6) {
            ForEach(items, id: \.self) { item in
                Button { select(item) } label: { label(item).frame(minWidth: 44, minHeight: 44).contentShape(.rect) }
                    .buttonStyle(.plain)
                    .help(item[keyPath: title])
                    .accessibilityLabel(item[keyPath: title])
                    .accessibilityAddTraits(isSelected(item) ? .isSelected : [])
            }
        }
        .padding(.vertical, 4)
    }
}
