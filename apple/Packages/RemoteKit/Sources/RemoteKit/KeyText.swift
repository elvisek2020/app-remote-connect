/// Znaky, které opravdu patří k napsanému textu. Systémy hlásí u šipek, funkčních kláves a zkratek
/// s Control i řídicí a soukromé znaky, které by druhá strana brala jako text.
public enum KeyText {
    public static func printable(_ text: String?) -> String? {
        guard let text, !text.isEmpty, !text.hasPrefix("UIKeyInput") else { return nil }
        for scalar in text.unicodeScalars {
            switch scalar.value {
            case 0..<0x20, 0x7F..<0xA0, 0xF700...0xF8FF: return nil
            default: continue
            }
        }
        return text
    }
}
