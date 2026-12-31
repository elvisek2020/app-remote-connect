namespace RemoteApps.Ssh;

/// <param name="Connect">Navázání spojení a pozdrav serveru dohromady. Počítač, který spí, se probouzí i deset vteřin.</param>
/// <param name="Answer">Jeden krok s běžícím serverem. Čas, kdy uživatel píše heslo, se nepočítá.</param>
/// <param name="KeepAlive">Jak často se kontroluje, že server žije. Třetí mlčení po sobě znamená ztracené spojení.</param>
internal sealed record SshTimeouts(TimeSpan Connect, TimeSpan Answer, TimeSpan KeepAlive)
{
    public static readonly SshTimeouts Standard = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(12));
}
