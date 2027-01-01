/// Pokračování v `tmux` podle docs/FORMAT.md: po výpadku se terminál vrátí do stejné relace.
public enum TmuxSession {
    public static let standardName = "remoteapps"
    static let longestName = 32

    /// Název jde do příkazu na serveru, takže v něm nesmí být nic, co by shell četl jinak.
    public static func isValid(_ name: String) -> Bool {
        (1...longestName).contains(name.utf8.count) && name.utf8.allSatisfy {
            switch $0 {
            case UInt8(ascii: "a")...UInt8(ascii: "z"), UInt8(ascii: "A")...UInt8(ascii: "Z"), UInt8(ascii: "0")...UInt8(ascii: "9"), UInt8(ascii: "-"), UInt8(ascii: "_"): true
            default: false
            }
        }
    }

    /// Příkaz místo obyčejného shellu, v obou aplikacích bajt po bajtu stejný. Bez `tmux` na serveru otevře běžný terminál.
    /// - Returns: Nil, když název nejde použít.
    static func command(_ name: String) -> String? {
        guard isValid(name) else { return nil }
        return #"exec /bin/sh -c 'PATH="$PATH:/opt/homebrew/bin:/usr/local/bin:/opt/bin"; export PATH; "#
            + #"if command -v tmux >/dev/null 2>&1; then exec tmux -u new-session -A -s \#(name); fi; "#
            + #"printf "\033[2mNa serveru není tmux, otevírám běžný terminál.\033[0m\r\n"; exec "${SHELL:-/bin/sh}" -l'"#
    }
}
