namespace RemoteApps.Ssh;

/// <param name="Connect">Navázání spojení a pozdrav serveru dohromady. Počítač, který spí, se probouzí i deset vteřin.</param>
/// <param name="Answer">Jeden krok s běžícím serverem. Čas, kdy uživatel píše heslo, se nepočítá.</param>
/// <param name="Stall">Jak dlouho smí stát přenos souboru nebo práce se složkou. Disk v NASu se ze spánku roztáčí i dvacet vteřin.</param>
/// <param name="KeepAlive">Jak často se kontroluje, že server žije. <see cref="MaximumSilence"/>. mlčení po sobě znamená ztracené spojení.</param>
internal sealed record SshTimeouts(TimeSpan Connect, TimeSpan Answer, TimeSpan KeepAlive, TimeSpan Stall)
{
    public const int MaximumSilence = 3;

    public static readonly SshTimeouts Standard = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(60));
}
