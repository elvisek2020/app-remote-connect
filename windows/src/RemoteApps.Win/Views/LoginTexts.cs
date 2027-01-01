using RemoteApps.Kit;

namespace RemoteApps.Win.Views;

/// <summary>Popisy přístupových údajů. Heslo v nich nikdy není, jen jestli je uložené.</summary>
internal static class LoginTexts
{
    private const int LongestList = 8;

    /// <summary>Čím se údaje přihlašují.</summary>
    /// <param name="withKey">Klíč se týká jen SSH.</param>
    public static string Method(SharedLogin login, bool withKey = true)
    {
        var key = withKey ? Key(login.SshLogin) : null;
        string password;
        try { password = App.Current.Logins.HasPassword(login) ? "uložené heslo" : key is null ? "zeptá se na heslo" : "se zeptá na heslo"; }
        catch (SecretStoreException) { password = "heslo nejde přečíst"; }
        return key is null ? password : $"{key}, jinak {password}";
    }

    private static string? Key(SshLoginMethod method)
    {
        if (method is SshLoginMethod.DeviceKey) return "klíč zařízení";
        if (method is not SshLoginMethod.ImportedKey(var id)) return null;
        try { return App.Current.Keys.List().FirstOrDefault(key => key.Id == id) is { } key ? $"klíč {key.Name}" : "klíč, který tu není"; }
        catch (SecretStoreException) { return "klíč nejde přečíst"; }
    }

    /// <summary>Kdo klíč opravdu používá. Připojení s přístupovými údaji si vlastní klíč jen pamatuje.</summary>
    public static Users UsersOf(SshKeyInfo key)
    {
        var users = App.Current.Library.UsersOf(key);
        return users with { Profiles = [.. users.Profiles.Where(profile => App.Current.Logins.Of(profile) is null)] };
    }

    /// <summary>Kolik čeho položku používá; prázdný text, když nic.</summary>
    public static string Count(Users users) => string.Join(", ", new[]
    {
        // „Připojení“ má ve všech pádech stejný tvar.
        users.Profiles.Count == 0 ? null : $"{users.Profiles.Count} připojení",
        users.Logins.Count == 0 ? null : $"přístupové údaje: {users.Logins.Count}",
        users.Tunnels.Count == 0 ? null : $"SSH tunely: {users.Tunnels.Count}",
    }.OfType<string>());

    /// <summary>„1 další připojení“, „5 dalších připojení“.</summary>
    public static string Others(int count) => $"{count} {(count < 5 ? "další" : "dalších")} připojení";

    /// <summary>Názvy všeho, co položku používá, po řádcích.</summary>
    public static string List(Users users) => string.Join('\n', new[]
    {
        Line("Připojení", [.. users.Profiles.Select(profile => profile.DisplayName)]),
        Line("Přístupové údaje", [.. users.Logins.Select(login => login.Name)]),
        Line("SSH tunely", [.. users.Tunnels.Select(tunnel => tunnel.Name)]),
    }.OfType<string>());

    private static string? Line(string title, IReadOnlyList<string> names) => names.Count == 0 ? null
        : $"{title}: {string.Join(", ", names.Take(LongestList))}{(names.Count > LongestList ? $" a další ({names.Count - LongestList})" : "")}";
}
