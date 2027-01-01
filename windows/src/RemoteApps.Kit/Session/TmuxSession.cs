namespace RemoteApps.Kit;

/// <summary>Pokračování v `tmux` podle docs/FORMAT.md: po výpadku se terminál vrátí do stejné relace.</summary>
public static class TmuxSession
{
    public const string StandardName = "remoteapps";
    public const int LongestName = 32;

    /// <summary>Název jde do příkazu na serveru, takže v něm nesmí být nic, co by shell četl jinak.</summary>
    public static bool IsValid(string? name) =>
        name is { Length: > 0 and <= LongestName } && name.All(unit => char.IsAsciiLetterOrDigit(unit) || unit is '-' or '_');

    /// <summary>Příkaz místo obyčejného shellu, v obou aplikacích bajt po bajtu stejný. Bez `tmux` na serveru otevře běžný terminál.</summary>
    /// <returns>Null, když připojení `tmux` nechce nebo název nejde použít.</returns>
    public static string? Command(string? name) => !IsValid(name) ? null :
        """exec /bin/sh -c 'PATH="$PATH:/opt/homebrew/bin:/usr/local/bin:/opt/bin"; export PATH; if command -v tmux >/dev/null 2>&1; then exec tmux -u new-session -A -s """
        + name
        + """; fi; printf "\033[2mNa serveru není tmux, otevírám běžný terminál.\033[0m\r\n"; exec "${SHELL:-/bin/sh}" -l'""";
}
