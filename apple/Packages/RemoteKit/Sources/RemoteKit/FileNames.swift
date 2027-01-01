import Foundation

/// Jména souborů při přenosu. Jméno od serveru je nedůvěryhodné: nesmí vést mimo složku, ve které ho server ukazuje, ani
/// předstírat něco jiného.
public enum FileNames {
    /// Kolik bajtů smí mít jméno v běžných souborových systémech.
    static let longest = 255

    /// Jméno jedné položky. Hledá se po znacích Unicode, lomítko s připojenou diakritikou je totiž pro Swift jiný znak.
    static func isSingle(_ name: String) -> Bool {
        !name.isEmpty && name != "." && name != ".." && !name.unicodeScalars.contains { $0 == "/" || $0 == "\0" }
    }

    /// Jméno, jak se má ukázat.
    public static func shown(_ name: String) -> String { replacingDeceptive(name, with: "\u{FFFD}") }

    /// Jméno, pod kterým se soubor uloží v tomhle zařízení. Nil, když ho stáhnout nejde.
    static func local(_ name: String) -> String? {
        guard isSingle(name), !name.unicodeScalars.contains("\\") else { return nil }
        return replacingDeceptive(name, with: "_")
    }

    /// Proč se nedá použít jméno, které napsal uživatel. Nil, když je v pořádku.
    public static func problem(_ name: String) -> String? {
        if name.isEmpty { return "Napiš název." }
        if !isSingle(name) { return "Název nesmí být tečka ani dvě tečky a nesmí v něm být lomítko." }
        if replacingDeceptive(name, with: "") != name { return "V názvu jsou znaky, které nejsou vidět." }
        return name.utf8.count > longest ? "Název je moc dlouhý." : nil
    }

    /// Volné jméno vedle stejného: „zpráva 2.txt“.
    static func numbered(_ name: String, _ number: Int) -> String {
        let suffix = (name as NSString).pathExtension
        var base = suffix.isEmpty ? name : (name as NSString).deletingPathExtension
        let ending = " \(number)" + (suffix.isEmpty ? "" : ".\(suffix)")
        while base.utf8.count + ending.utf8.count > longest, !base.isEmpty { base.removeLast() }
        return base + ending
    }

    /// Jméno rozdělaného souboru vedle cíle.
    static func temporary() -> String { ".remoteapps-\(UUID().uuidString.prefix(12).lowercased()).tmp" }

    /// Kam při přepisování ustoupí původní soubor. Podle dočasného jména ho najde i další pokus.
    static func aside(_ temporary: String) -> String { temporary + ".puvodni" }

    private static func replacingDeceptive(_ name: String, with replacement: String) -> String {
        var result = String.UnicodeScalarView()
        for scalar in name.unicodeScalars { if isDeceptive(scalar) { result.append(contentsOf: replacement.unicodeScalars) } else { result.append(scalar) } }
        return String(result)
    }

    /// Navíc proti názvům připojení i samotné značky směru textu.
    private static func isDeceptive(_ scalar: Unicode.Scalar) -> Bool {
        scalar.isDeceptive || scalar == "\u{200E}" || scalar == "\u{200F}" || scalar == "\u{061C}"
    }
}

/// Cesty na serveru. Oddělovač je v SFTP vždycky lomítko, i na Windows.
public enum RemotePath {
    private static let separator = UInt8(ascii: "/")

    static func joined(_ folder: String, _ name: String) -> String { folder.utf8.last == separator ? folder + name : folder + "/" + name }

    /// Nadřazená složka, nil u kořene.
    public static func parent(_ path: String) -> String? {
        let trimmed = path.utf8.count > 1 && path.utf8.last == separator ? String(path.unicodeScalars.dropLast()) : path
        guard trimmed != "/", let cut = trimmed.utf8.lastIndex(of: separator) else { return nil }
        return cut == trimmed.utf8.startIndex ? "/" : String(trimmed[..<cut])
    }

    /// Jméno poslední části, u kořene lomítko.
    public static func name(_ path: String) -> String {
        guard let parent = parent(path) else { return path }
        let rest = path.utf8.dropFirst(parent == "/" ? 1 : parent.utf8.count + 1)
        return String(Substring(rest.last == separator ? rest.dropLast() : rest))
    }

    /// Složka a všechny nad ní, od ní nahoru.
    public static func ancestors(_ path: String) -> [String] {
        Array(sequence(first: path) { parent($0) })
    }
}
