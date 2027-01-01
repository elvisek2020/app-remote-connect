using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp.Tests;

/// <summary>Co stínový server FreeRDP neumí, proti testing/rdp/server: schránka, znaky, zámky a změna velikosti.</summary>
[Collection("live")]
public class DesktopTests
{
    private readonly long _start = Live.ServerLogLength;

    /// <summary>Co server od začátku testu dostal.</summary>
    private string[] Received => Live.ServerLog(_start);

    private Task UntilReceivedAsync(params string[] lines) =>
        Live.UntilAsync(string.Join(", ", lines), () => Received.Intersect(lines).Count() == lines.Distinct().Count());

    private static Task<IDesktopSession> ConnectAsync(Prompts? prompts = null, RdpPreferences? preferences = null) =>
        Live.ConnectAsync(prompts, port: Live.DesktopPort, preferences: preferences);

    /// <summary>Grafickým kanálem kreslí server jiné barvy než běžným obrazem, takže se pozná, kudy obraz opravdu přišel.</summary>
    [LiveFact]
    public async Task ThePictureComesTheChosenWay()
    {
        foreach (var (graphics, encoding) in new[] { (RdpGraphics.Pipeline, "grafický kanál"), (RdpGraphics.H264, "H.264") })
        {
            await using var session = await ConnectAsync(preferences: new(graphics));
            await Live.UntilAsync($"barvy, {graphics}", () => session.HasColor(400, 200, 0x20A040) && session.HasColor(400, 800, 0xE08020) && session.HasColor(1200, 500, 0x8020A0));
            Assert.Equal(encoding, session.Statistics.Encoding);
            Assert.True(session.Statistics.Frames > 0);
        }
        Assert.Contains("graficky kanal h264-444", string.Join('\n', Received));
    }

    /// <summary>Server pošle běžící relaci na jiný počítač. Aplikace za ním nejde, neobnovuje spojení a řekne, kam měla jít.</summary>
    [LiveFact]
    public async Task ARedirectionElsewhereEndsTheSession()
    {
        await using var session = await ConnectAsync();
        session.SendClipboard(new("presmeruj jinam.example 127.0.0.9", false));
        var end = await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(EndKind.Redirected, end.Kind);
        Assert.StartsWith("Cíl: jinam.example", end.Detail);
    }

    /// <summary>Server do složky vidí a zapíše, ven se nedostane. Chybějící složka relaci nezastaví.</summary>
    [LiveFact]
    public async Task OnlyTheSharedFolderIsVisible()
    {
        var outside = Directory.CreateTempSubdirectory("ra-slozka-");
        try
        {
            // Složka s diakritikou: cesta jde do knihovny v UTF-8.
            var folder = outside.CreateSubdirectory("sdílená žluťoučká").FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "ahoj.txt"), "dobrý den");
            await File.WriteAllTextAsync(Path.Combine(outside.FullName, "tajne.txt"), "tajné");
            File.CreateSymbolicLink(Path.Combine(folder, "odkaz.txt"), "../tajne.txt");
            Directory.CreateSymbolicLink(Path.Combine(folder, "ven"), "..");

            await using (var session = await ConnectAsync(preferences: new(SharedFolder: folder)))
            {
                await UntilReceivedAsync("disk hotovo");
                Assert.Equal(FolderSharing.Shared, ((IFolderSharing)session).SharedFolder);
            }
            Assert.Contains(@"disk cteni \ahoj.txt dobrý den", Received);
            foreach (var path in new[] { @"\..\tajne.txt", @"\odkaz.txt", @"\ven\tajne.txt", @"\..\podstrceny.txt", @"\ven\podstrceny.txt" })
                Assert.Contains($"disk odmitnuto {path}", Received);
            Assert.Equal("kůň od serveru", await File.ReadAllTextAsync(Path.Combine(folder, "Od serveru žluťoučký.txt")));
            Assert.False(File.Exists(Path.Combine(outside.FullName, "podstrceny.txt")));

            await using var missing = await ConnectAsync(preferences: new(SharedFolder: Path.Combine(outside.FullName, "není")));
            await Live.UntilAsync("stav složky", () => ((IFolderSharing)missing).SharedFolder == FolderSharing.Failed);
            Assert.False(missing.Completion.IsCompleted);
        }
        finally { outside.Delete(recursive: true); }
    }

    [LiveFact]
    public async Task TheDesktopFollowsTheWindow()
    {
        await using var session = await ConnectAsync();
        Assert.Equal(Live.Size, session.Layout.Size);
        await Live.UntilAsync("barvy", () => session.HasColor(100, 100, 0xC02020) && session.HasColor(1500, 900, 0x2040C0));
        List<DesktopLayout> layouts = [];
        var isConsistent = true;
        session.LayoutChanged += layouts.Add;
        session.PictureChanged += damage => session.ReadPicture((pixels, stride, size) =>
        {
            isConsistent &= size == session.Layout.Size && pixels.Length == stride * size.Height && new PixelRect(size).Contains(damage.Bounds);
        });
        var desktop = (IResizableDesktop)session;
        // Z rychlých změn zbude poslední; lichou šířku Windows neumí.
        foreach (var width in new[] { 900, 1000, 1101 }) desktop.Resize(new(new(width, 700), 150));
        await Live.UntilAsync("nová velikost", () => session.Layout.Size == new PixelSize(1100, 700) && session.HasColor(1000, 690, 0x2040C0) && session.HasColor(10, 10, 0xC02020));
        Assert.Equal(1.5, session.Layout.Displays[0].Scale);
        Assert.Equal(layouts[^1].Generation, layouts.Count + 1);
        Assert.True(isConsistent);
        Assert.Contains("plocha 1100x700 150", Received);
        // Stejná velikost nic nepřeruší a relace dál poslouchá.
        desktop.Resize(new(new(1100, 700), 150));
        await Task.Delay(1500);
        Assert.False(session.Completion.IsCompleted);
    }

    [LiveFact]
    public async Task TextAndLocksReachTheServer()
    {
        await using var session = await ConnectAsync();
        var locks = (ILockKeys)session;
        session.SendKey(new(KeyUsage.LeftControl, KeyPhase.Down, null));
        locks.SynchronizeLocks(capsLock: true, numLock: false, scrollLock: true);
        locks.SynchronizeLocks(capsLock: false, numLock: true, scrollLock: false);
        session.SendKey(new(KeyUsage.LeftControl, KeyPhase.Up, null));
        session.SendKey(new(KeyUsage.RightCommand, KeyPhase.Down, null));
        session.SendText("ř😀\n");
        session.SendScroll(new(5, 6), new(-1, -1, false), session.Layout.Generation);
        session.ReleaseAll();
        session.SendKey(new(KeyUsage.Pause, KeyPhase.Down, null));
        await UntilReceivedAsync("nahoru 5ce", "nahoru 45");
        Assert.Equal(
            ["dolu 1d", "zamky 5", "dolu 1d", "zamky 2", "dolu 1d", "nahoru 1d", "dolu 5ce", "znak 0159", "znak d83d", "znak de00", "dolu 1c", "nahoru 1c", "nahoru 5ce", "dolu 1d1", "dolu 45", "nahoru 1d1", "nahoru 45"],
            Received.Where(line => line.Split(' ')[0] is "dolu" or "nahoru" or "znak" or "zamky"));
        Assert.Contains("mys Move { x: 5, y: 6 }", Received);
        Assert.Contains("mys VerticalScroll { value: -120 }", Received);
        Assert.Contains("mys HorizontalScroll { value: 120 }", Received);
    }

    [LiveFact]
    public async Task TheClipboardGoesBothWays()
    {
        await using var session = await ConnectAsync();
        var changes = 0;
        session.RemoteClipboardChanged += () => Interlocked.Increment(ref changes);
        Assert.Null(await session.FetchClipboardAsync());

        session.SendClipboard(new("vrat Příliš žluťoučký 😀\ndruhý řádek", false));
        await UntilReceivedAsync(@"schranka vrat Příliš žluťoučký 😀\r\ndruhý řádek");
        await Live.UntilAsync("nabídka", () => Volatile.Read(ref changes) == 1);
        var text = await session.FetchClipboardAsync();
        Assert.Equal(new ClipboardText("Příliš žluťoučký 😀\ndruhý řádek", false), text);
        // Souběžné žádosti dostanou každá svou odpověď.
        var both = await Task.WhenAll(session.FetchClipboardAsync(), session.FetchClipboardAsync());
        Assert.All(both, answer => Assert.Equal(text, answer));

        // Tajný text ze serveru se neohlásí a ten předchozí přestane platit.
        session.SendClipboard(new("tajne heslo", false));
        await UntilReceivedAsync("schranka tajne heslo");
        await Task.Delay(300);
        Assert.Null(await session.FetchClipboardAsync());
        Assert.Equal(1, changes);
        // Tajný text odsud vůbec neodejde.
        session.SendClipboard(new("vrat moje heslo", true));
        await Task.Delay(300);
        Assert.DoesNotContain(Received, line => line.Contains("moje heslo"));
        Assert.Equal(3, Received.Count(line => line == "zadost o schranku"));
    }

    /// <summary>Velký log ve schránce Windows se jen nepřenese; dřív ukončil celou relaci.</summary>
    [LiveFact]
    public async Task AHugeClipboardIsSkipped()
    {
        await using var session = await ConnectAsync();
        var changes = 0;
        session.RemoteClipboardChanged += () => Interlocked.Increment(ref changes);
        session.SendClipboard(new("hodne 9000000", false));
        await Live.UntilAsync("velká nabídka", () => Volatile.Read(ref changes) == 1);
        Assert.Null(await session.FetchClipboardAsync());
        session.SendClipboard(new("vrat ahoj", false));
        await Live.UntilAsync("malá nabídka", () => Volatile.Read(ref changes) == 2);
        Assert.Equal("ahoj", (await session.FetchClipboardAsync())?.Text);
        Assert.False(session.Completion.IsCompleted);
    }

    /// <summary>Program, který schránku nabídl a neodpovídá, nesmí nic zdržet ani po konci relace.</summary>
    [LiveFact]
    public async Task AnUnansweredClipboardGivesUp()
    {
        var session = await ConnectAsync();
        var offered = new TaskCompletionSource();
        session.RemoteClipboardChanged += () => offered.TrySetResult();
        session.SendClipboard(new("mlc", false));
        await offered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.FetchClipboardAsync(cancel.Token));
        Assert.Null(await session.FetchClipboardAsync());
        var last = session.FetchClipboardAsync();
        await session.DisposeAsync();
        Assert.Null(await last.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [LiveFact]
    public async Task ItsPasswordIsCheckedToo()
    {
        var prompts = new Prompts { Passwords = new(["špatné", Live.Password]) };
        await (await ConnectAsync(prompts)).DisposeAsync();
        Assert.Equal([1, 2], prompts.Attempts);
    }
}
