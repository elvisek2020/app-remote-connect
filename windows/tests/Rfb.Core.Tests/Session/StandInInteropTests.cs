using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rfb.Core.Desktop;
using Rfb.Core.Session;
using static Rfb.Core.Tests.Session.SessionRig;

namespace Rfb.Core.Tests.Session;

/// <summary>Test proti náhradnímu Macu ve Swiftu; bez něj se přeskočí.</summary>
internal static class StandIn
{
    public static string? Variable(string name) => Environment.GetEnvironmentVariable($"REMOTEAPPS_STANDIN_{name}") is { Length: > 0 } value ? value : null;
    public static string? SkipReason => Variable("PORT") is null ? "Neběží náhradní Mac (chybí REMOTEAPPS_STANDIN_PORT). Spusť testing/mac/test.sh." : null;
}

public sealed class StandInFactAttribute : FactAttribute { public StandInFactAttribute() => Skip = StandIn.SkipReason; }
public sealed class StandInTheoryAttribute : TheoryAttribute { public StandInTheoryAttribute() => Skip = StandIn.SkipReason; }

/// <summary>
/// Klient v C# proti skriptu ve Swiftu přes skutečné TCP. Obě strany psal někdo jiný, takže se tu pozná i omyl, na kterém
/// by se klient se zkušebním Macem v C# shodli.
/// </summary>
public class StandInInteropTests
{
    private static readonly Endpoint Mac = new("127.0.0.1", ushort.Parse(StandIn.Variable("PORT") ?? "0"));
    private static readonly PixelSize Screen = new(1280, 800);

    // Server

    private static List<JsonElement> Journal(string name, int? connection = null)
    {
        using var file = new FileStream(StandIn.Variable("RECORD")!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var lines = new StreamReader(file).ReadToEnd().Split('\n');
        // Poslední kus nemusí být dopsaný.
        return [.. lines[..^1].Select(line => JsonDocument.Parse(line).RootElement).Where(line =>
            line.GetProperty("event").GetString() == name && (connection is null || line.TryGetProperty("connection", out var number) && number.GetInt32() == connection))];
    }

    private static async Task CommandAsync(string line)
    {
        var before = Journal("command").Count;
        await File.AppendAllTextAsync(StandIn.Variable("COMMANDS")!, line + "\n");
        await Until($"příkaz {line.Split(' ')[0]}", () => Journal("command").Count > before);
        Assert.True(Journal("command")[^1].GetProperty("ok").GetBoolean(), line);
    }

    private static int LastConnection => Journal("connected")[^1].GetProperty("connection").GetInt32();

    /// <summary>Server neviděl nic, čemu nerozumí, a klient odešel řádně.</summary>
    private static async Task WasCleanAsync(int connection)
    {
        await Until("konec spojení", () => Journal("closed", connection).Count > 0);
        Assert.False(Journal("closed", connection)[0].TryGetProperty("error", out var error), error.ToString());
        Assert.Empty(Journal("unexpected", connection));
        Assert.Empty(Journal("misreadFirstMessage", connection));
    }

    private static async Task<MacSession> ConnectAsync(SessionTuning? tuning = null, string? password = null) => (MacSession)await MacSession.ConnectAsync(
        token => TcpConnector.ConnectAsync(Mac, token), Mac, new(),
        (request, _) => ValueTask.FromResult(request.Attempt == 1 ? new Credentials(StandIn.Variable("USER")!, password ?? StandIn.Variable("PASSWORD")!) : null),
        null, tuning ?? Quick, default);

    // Scénáře

    [StandInFact]
    public async Task TheDefaultSessionLogsInWithSrpAndShowsAdaptiveTiles()
    {
        await CommandAsync("scenario normal");
        await using (var session = await MacSession.ConnectAsync(
            Mac, new(), (_, _) => ValueTask.FromResult<Credentials?>(new(StandIn.Variable("USER")!, StandIn.Variable("PASSWORD")!)), null, default))
        {
            Assert.Equal(("Zkušební Mac", true, true), (session.Info.RemoteName, session.Info.IsEncrypted, session.Info.IsServerAuthenticated));
            Assert.Equal(Screen, session.Layout.Size);
            await Until("bílý obraz", () => Shows((MacSession)session, Screen, (_, _) => [255, 255, 255]));
            await Until("kurzor", () => session.Cursor.Image is { Width: 12, Height: 18, HotspotX: 1, HotspotY: 2 });
            await CommandAsync("repaint 80 40 160 80 2");
            await Until("překreslení", () => Shows((MacSession)session, Screen, (x, y) => x is >= 80 and < 240 && y is >= 40 and < 120 ? [175, 175, 175] : [255, 255, 255]));
        }
        var connection = LastConnection;
        await WasCleanAsync(connection);
        var login = Assert.Single(Journal("login", connection));
        Assert.Equal((36, true), (login.GetProperty("type").GetInt32(), login.GetProperty("accepted").GetBoolean()));
        Assert.Equal(["viewerInfo", "mode:1", "autoPasteboard", "encryption:1", "encryption:2"],
            Journal("prelude", connection)[0].GetProperty("messages").EnumerateArray().Select(message => message.GetString()!));
        Assert.Equal("adaptive", Assert.Single(Journal("encodings", connection)).GetProperty("picture").GetString());
    }

    [StandInFact]
    public async Task AWholeSessionWorks()
    {
        await CommandAsync("scenario normal");
        await CommandAsync("screens 2");
        await using var session = await ConnectAsync();
        var connection = LastConnection;
        Assert.Equal([77u, 78u], session.Layout.Displays.Select(display => display.Id));
        await Until("oba displeje", () => Shows(session, new(2560, 800), (x, y) => ScriptedMac.Pixel(x, y)));

        session.SelectDisplay(78);
        await Until("druhý displej", () => Shows(session, Screen, (x, y) => ScriptedMac.Pixel(x + 1280, y)));
        await CommandAsync("repaint 100 50 400 300 3");
        await Until("překreslení", () => Shows(session, Screen, (x, y) => ScriptedMac.Pixel(x + 1280, y, x is >= 100 and < 500 && y is >= 50 and < 350 ? 3 : 0)));
        session.SelectDisplay(null);
        await Until("zase oba", () => session.Layout.Displays.Count == 2);
        await CommandAsync("screens 1");
        await Until("jeden displej", () => Shows(session, Screen, (x, y) => ScriptedMac.Pixel(x, y)));
        await CommandAsync("size 640 480");
        await Until("menší displej", () => Shows(session, new(640, 480), (x, y) => ScriptedMac.Pixel(x, y)));
        await CommandAsync("size 1280 800");
        await Until("původní velikost", () => session.Layout.Size == Screen);

        // Vstup
        var generation = session.Layout.Generation;
        session.SendPointer(new(10, 20), 0, generation);
        session.SendPointer(new(10, 20), PointerButtons.Right, generation);
        session.SendPointer(new(10, 20), 0, generation);
        session.SendScroll(new(10, 20), new(0, -2, false), generation);
        session.SendKey(new(0xE3, KeyPhase.Down, null));
        session.SendKey(new(0x06, KeyPhase.Down, "c"));
        session.SendKey(new(0x06, KeyPhase.Up, null));
        session.ReleaseAll();
        await Until("klávesy", () => Journal("key", connection).Count >= 4);
        Assert.Equal([0, 2, 0], Journal("pointer", connection).Select(pointer => pointer.GetProperty("mask").GetInt32()));
        Assert.Equal([(0xffeb, true), (0x63, true), (0x63, false), (0xffeb, false)],
            Journal("key", connection).Select(key => (key.GetProperty("keysym").GetInt32(), key.GetProperty("down").GetBoolean())));
        Assert.All(Journal("key", connection).Concat(Journal("pointer", connection)), input => Assert.True(input.GetProperty("sealed").GetBoolean()));
        Assert.Equal(11, Assert.Single(Journal("gesture", connection)).GetProperty("kind").GetInt32());

        // Sdělení a kurzor
        var notices = new ConcurrentQueue<NoticeKind>();
        session.Notice += notice => notices.Enqueue(notice.Kind);
        foreach (var command in new[] { "lock", "unlock", "keyboard cs secure", "keyboard cs", "bell", "status 10", "status 9", "cursor 2", "pointer 300 200" }) await CommandAsync(command);
        await Until("sdělení", () => notices.Count >= 7 && session.Cursor is { RemotePosition: not null, Image.Width: 9 });
        Assert.Equal([NoticeKind.RemoteScreenLocked, NoticeKind.RemoteScreenUnlocked, NoticeKind.SecureInputOn, NoticeKind.SecureInputOff,
            NoticeKind.Bell, NoticeKind.ControlDenied, NoticeKind.ControlAllowed], notices);
        Assert.Equal(new PixelPoint(300, 200), session.Cursor.RemotePosition);

        // Schránka oběma směry
        var changes = 0;
        session.RemoteClipboardChanged += () => Interlocked.Increment(ref changes);
        await CommandAsync("secret žluťoučký kůň");
        await Until("oznámení", () => changes > 0);
        var fetched = await session.FetchClipboardAsync();
        Assert.Equal(("žluťoučký kůň", true), (fetched!.Text, fetched.IsConfidential));
        await CommandAsync("pasteboard běžný text");
        await Until("druhé oznámení", () => changes > 1);
        fetched = await session.FetchClipboardAsync();
        Assert.Equal(("běžný text", false), (fetched!.Text, fetched.IsConfidential));
        session.SendClipboard(new("z klienta", IsConfidential: true));
        await Until("schránka na serveru", () => Journal("pasteboard", connection).Count > 0);
        var flavors = Journal("pasteboard", connection)[0].GetProperty("items")[0].EnumerateArray().ToDictionary(flavor => flavor.GetProperty("type").GetString()!);
        Assert.Equal(["org.nspasteboard.ConcealedType", "public.utf8-plain-text"], flavors.Keys.Order());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("z klienta"u8)), flavors["public.utf8-plain-text"].GetProperty("sha256").GetString());

        // Putující obdélník a schované okno
        var updates = 0;
        session.PictureChanged += _ => Interlocked.Increment(ref updates);
        await CommandAsync("move 20");
        await Until("pohyb", () => updates > 30);
        session.SetSuspended(true);
        await Until("vypnuté posílání", () => !Journal("autoUpdate", connection)[^1].GetProperty("on").GetBoolean());
        await Task.Delay(100);
        var before = updates;
        await Task.Delay(300);
        Assert.Equal(before, updates);
        session.SetSuspended(false);
        await Until("obraz zpátky", () => updates > before + 5);
        await CommandAsync("move 0");
        await session.DisposeAsync();
        await WasCleanAsync(connection);
    }

    [StandInTheory]
    [InlineData("wrong-proof", FailureKind.ServerNotAuthenticated)]
    [InlineData("no-srp", FailureKind.IdentityUnverifiable)]
    [InlineData("stripped", FailureKind.NotEncrypted)]
    [InlineData("wrong-version", FailureKind.OtherProtocol)]
    [InlineData("refused", FailureKind.PermissionDenied)]
    [InlineData("wrong-password", FailureKind.Cancelled)]
    public async Task ALoginThatMustFailFails(string scenario, FailureKind kind)
    {
        await CommandAsync($"scenario {(scenario == "wrong-password" ? "normal" : scenario)}");
        var failure = await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectAsync(password: scenario == "wrong-password" ? "spatne" : null));
        // Po špatném hesle přijde druhý dotaz a na něj test odpoví zrušením.
        Assert.Equal(kind, failure.Kind);
        await CommandAsync("scenario normal");
        var connection = scenario == "wrong-password" ? Journal("login")[^1].GetProperty("connection").GetInt32() : LastConnection;
        await Until("odpojení", () => Journal("disconnected", connection).Count > 0);
        var received = Journal("disconnected", connection)[0].GetProperty("received").GetInt32();
        if (scenario is "wrong-version") Assert.Equal(0, received);
        if (scenario is "no-srp" or "refused") Assert.Equal(12, received);
        if (scenario is "refused") Assert.Equal("Příliš mnoho připojení.", failure.Detail);
        var logins = Journal("login", connection);
        Assert.All(logins, login => Assert.Equal(36, login.GetProperty("type").GetInt32()));
        Assert.Equal(scenario is "wrong-proof" or "stripped" or "wrong-password" ? 1 : 0, logins.Count);
    }

    [StandInTheory]
    [InlineData("close", EndKind.RemoteClosed)]
    [InlineData("reset", EndKind.ConnectionLost)]
    [InlineData("silent", EndKind.ConnectionLost)]
    public async Task ASessionEndsHalfway(string scenario, EndKind kind)
    {
        await CommandAsync($"scenario {scenario}");
        await using var session = await ConnectAsync(Quick with { ControlSilenceLimit = TimeSpan.FromSeconds(4) });
        await CommandAsync("scenario normal");
        var watch = Stopwatch.StartNew();
        var end = await session.Completion.WaitAsync(Patience);
        Assert.Equal(kind, end.Kind);
        if (scenario == "silent") Assert.InRange(watch.Elapsed.TotalSeconds, 4, 9);
    }

    [StandInFact]
    public async Task TheCapturedPictureArrivesWhole()
    {
        await CommandAsync("scenario normal");
        await CommandAsync("size 2048 64");
        await CommandAsync("picture captured");
        await using (var session = await ConnectAsync(Quick with { StartsInFullQuality = false }))
        {
            var digest = "";
            session.ReadPicture((pixels, _, size) =>
            {
                Assert.Equal(new(2048, 64), size);
                // Otisk počítá s neprůhlednou černou tam, kam Mac nic neposlal.
                var opaque = pixels.ToArray();
                for (var index = 3; index < opaque.Length; index += 4) opaque[index] = 255;
                digest = Convert.ToHexStringLower(SHA256.HashData(opaque));
            });
            Assert.Equal("f39cbc17c9377392ebc929922f5dba500187ff331320e2884f513fe704ba2680", digest);
        }
        await WasCleanAsync(LastConnection);
        await CommandAsync("picture pattern");
        await CommandAsync("size 1280 800");
    }

    [StandInFact]
    public void TheRecordHoldsNoSecrets()
    {
        using var file = new FileStream(StandIn.Variable("RECORD")!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var record = new StreamReader(file, Encoding.UTF8).ReadToEnd();
        Assert.DoesNotContain(StandIn.Variable("PASSWORD")!, record);
        Assert.DoesNotContain("z klienta", record);
    }
}
