using System.Collections.Concurrent;
using System.Diagnostics;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;
using Rfb.Core.Protocol;
using Rfb.Core.Session;
using Rfb.Core.Tests.Protocol;
using Rfb.Core.Tests.Session;
using Rfb.Core.Wire;

namespace Rfb.Cli;

/// <summary>
/// Poškozené zprávy od Macu. Každý pokus smí skončit jen chybou, se kterou se počítá: žádná jiná výjimka, uváznutí ani
/// nepřevzatá chyba úlohy. Semínko pokusu se vypíše, takže jde zopakovat.
/// </summary>
internal static class Fuzz
{
    private const int Workers = 4;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly SessionTuning Tuning = new()
    {
        InputSettlingTime = TimeSpan.Zero, HandshakeTimeout = TimeSpan.FromSeconds(1), FirstPictureTimeout = TimeSpan.FromSeconds(1),
        LayoutGrace = TimeSpan.FromMilliseconds(100), CloseDrainLimit = TimeSpan.FromMilliseconds(200),
    };

    private static readonly (string Name, int Weight, Func<Random, Task<string>> Run)[] Targets =
    [
        ("parser", 40, Parser), ("dekodér", 40, Decoder), ("přihlášení", 1, Login), ("relace", 3, Session),
    ];

    public static async Task<int> RunAsync(double minutes, int seed, CancellationToken cancellation)
    {
        var counts = new ConcurrentDictionary<string, int>();
        var problems = new ConcurrentQueue<string>();
        TaskScheduler.UnobservedTaskException += (_, args) => problems.Enqueue($"nepřevzatá chyba úlohy: {args.Exception}");
        var schedule = Targets.SelectMany(target => Enumerable.Repeat(target, target.Weight)).ToArray();
        var number = 0;
        var memory = 0L;
        var watch = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Task.Run(async () =>
        {
            while (watch.Elapsed.TotalMinutes < minutes && problems.IsEmpty && !cancellation.IsCancellationRequested)
            {
                var round = Interlocked.Increment(ref number);
                var random = new Random(HashCode(seed, round));
                var target = schedule[random.Next(schedule.Length)];
                try
                {
                    var outcome = await target.Run(random).WaitAsync(Limit, CancellationToken.None);
                    memory = Math.Max(memory, Environment.WorkingSet);
                    counts.AddOrUpdate($"{target.Name}: {outcome}", 1, (_, count) => count + 1);
                }
                catch (Exception error)
                {
                    problems.Enqueue($"{target.Name}, --seed {seed}, pokus {round}: {error}");
                }
            }
        }, CancellationToken.None)));
        GC.Collect();
        GC.WaitForPendingFinalizers();

        Console.WriteLine($"{number} pokusů za {watch.Elapsed.TotalSeconds:F0} s, semínko {seed}, nejvíc paměti {memory >> 20} MB");
        foreach (var (outcome, count) in counts.OrderBy(entry => entry.Key, StringComparer.Ordinal)) Console.WriteLine($"  {outcome,-50}{count,9}");
        foreach (var problem in problems) Console.Error.WriteLine($"CHYBA: {problem}");
        return problems.IsEmpty ? 0 : 1;
    }

    /// <summary>System.HashCode má v každém běhu jiné semínko, a pokus by nešel zopakovat.</summary>
    private static int HashCode(int seed, int round) => unchecked(seed * 486187739 + round * 16777619);

    private static Task<string> Parser(Random random)
    {
        var stream = ServerBytes.Mutate(ServerBytes.SampleStream, random);
        try { ServerBytes.Events(stream, random.Next(1, 200), random.Next(1, 5000)); }
        catch (MalformedException) { return Task.FromResult("odmítnuto"); }
        return Task.FromResult("přečteno");
    }

    private static readonly byte[] Tables = [2, .. Enumerable.Repeat((byte)16, 128)];

    private static Task<string> Decoder(Random random)
    {
        using var picture = new Framebuffer(new(256, 128));
        picture.WriteAdaptive(Tables, default);
        var outcome = "nakresleno";
        for (var step = 0; step < 4; step++)
        {
            // Občas obdélník, který s obsahem nesouhlasí nebo se nevejde.
            var area = random.Next(8) == 0 ? new PixelRect(random.Next(300), random.Next(200), random.Next(65536), random.Next(65536)) : new(0, 0, 256, 128);
            try
            {
                if (random.Next(4) == 0) picture.WriteAdaptive(ScriptedMac.WhiteTiles(512), new(0, 0, 256, 128));
                else if (random.Next(2) == 0) picture.WriteZlib(ServerBytes.Mutate(Deflate.CompressSyncFlushed(new byte[256 * 128 * 4]), random), area);
                else if (random.Next(3) == 0) picture.WriteAdaptive([(byte)random.Next(3), (byte)random.Next(40), (byte)random.Next(40), 0, 0, (byte)random.Next(6, 60), .. Noise(random, 2000)], area);
                else picture.WriteAdaptive(ServerBytes.Mutate(ScriptedMac.WhiteTiles(512), random), area);
            }
            catch (Exception error) when (error is CompressionException or AdaptiveTilesException or MalformedException)
            {
                outcome = "odmítnuto";
            }
        }
        return Task.FromResult(outcome);
    }

    private static byte[] Noise(Random random, int most)
    {
        var bytes = new byte[random.Next(most)];
        random.NextBytes(bytes);
        return bytes;
    }

    /// <summary>Poškozené bajty na drátě od verze přes přihlášení až do záznamů.</summary>
    private static async Task<string> Login(Random random)
    {
        var target = random.Next(9);
        var writes = 0;
        var (client, server) = PipeEnd.Pair(new()
        {
            ChunkLimit = random.Next(3) == 0 ? random.Next(1, 100) : int.MaxValue,
            Tamper = data => Interlocked.Increment(ref writes) == target + 1 ? ServerBytes.Mutate(data, random) : data,
        });
        var mac = new ScriptedMac(server, new());
        try
        {
            await using var session = (MacSession)await ConnectAsync(client);
            var end = await Task.WhenAny(session.Completion, Task.Delay(50)) == session.Completion ? (await session.Completion).Kind.ToString() : "běží";
            if (session.UnexpectedError is { } error) throw new InvalidOperationException("chyba v relaci", error);
            return $"relace, {end}";
        }
        catch (ConnectionFailedException failure)
        {
            return failure.Kind.ToString();
        }
        finally
        {
            await LeaveAsync(mac);
        }
    }

    /// <summary>Řádně zabalené, ale poškozené zprávy v běžící relaci, zatímco s ní aplikace pracuje.</summary>
    private static async Task<string> Session(Random random)
    {
        var (client, server) = PipeEnd.Pair();
        var mac = new ScriptedMac(server, new() { Screens = [new(77, new(0, 0, 64, 48), IsMain: true), new(78, new(64, 0, 40, 40), 1)] });
        try
        {
            await using var session = (MacSession)await ConnectAsync(client);
            session.LayoutChanged += layout => session.ReadPicture((pixels, _, size) => { if (pixels.Length != size.Width * size.Height * 4) throw new InvalidOperationException("velikost obrazu"); });
            for (var step = 0; step < 30 && !session.Completion.IsCompleted; step++)
            {
                var message = Messages[random.Next(Messages.Length)];
                mac.Send(random.Next(10) == 0 ? ServerBytes.Mutate(message, random) : message);
                Act(session, random);
                if (random.Next(4) == 0) await Task.Yield();
            }
            if (random.Next(2) == 0) mac.HangUp();
            await Task.WhenAny(session.Completion, Task.Delay(30));
            await session.DisposeAsync();
            if (session.UnexpectedError is { } error) throw new InvalidOperationException("chyba v relaci", error);
            return (await session.Completion).Kind.ToString();
        }
        finally
        {
            await LeaveAsync(mac);
        }
    }

    private static void Act(MacSession session, Random random)
    {
        var generation = session.Layout.Generation - random.Next(2);
        switch (random.Next(9))
        {
            case 0: session.SendKey(new((ushort)random.Next(0xE8), (KeyPhase)random.Next(3), random.Next(2) == 0 ? "ř" : null)); break;
            case 1: session.SendText("Příliš 👍"); break;
            case 2: session.SendScroll(new(random.Next(100), random.Next(100)), new(random.NextDouble() * 50, -3, random.Next(2) == 0), generation); break;
            case 3: session.SelectDisplay(random.Next(3) switch { 0 => 77, 1 => 78, _ => null }); break;
            case 4: session.SetSuspended(random.Next(2) == 0); break;
            case 5: session.SendClipboard(new("text", random.Next(2) == 0)); break;
            case 6: session.ReadPicture((_, _, _) => { }); break;
            case 7: _ = session.FetchClipboardAsync().ContinueWith(fetch => fetch.Exception, TaskScheduler.Default); break;
            default: session.SendPointer(new(random.Next(-10, 120), random.Next(-10, 60)), (PointerButtons)random.Next(8), generation); break;
        }
    }

    private static readonly byte[][] Messages =
    [
        ServerBytes.Status(MiscStatus.PasteboardChanged), ServerBytes.Status(MiscStatus.PointerHidden), [0x02],
        ScriptedMac.Update(RfbEncoding.AppleDisplayLayout, ServerBytes.Counted16(ServerBytes.MixedLayout)),
        ScriptedMac.Update(RfbEncoding.AppleDisplayLayout, ServerBytes.Counted16(ServerBytes.Layout(64, 48, 77, 4, [new(77, 2, new(0, 0, 24, 32), new(0, 0, 48, 64))]))),
        ScriptedMac.Update(RfbEncoding.Raw, new byte[16 * 16 * 4], 8, 8, 16, 16),
        ScriptedMac.Update(RfbEncoding.AppleAdaptive, ServerBytes.Counted32(Tables)),
        ScriptedMac.Update(RfbEncoding.AppleAdaptive, ServerBytes.Counted32(ScriptedMac.WhiteTiles(48)), 0, 0, 64, 48),
        ScriptedMac.Update(RfbEncoding.AppleCursorPosition, [], 5, 7),
        ScriptedMac.Update(RfbEncoding.AppleCursorImage, ServerBytes.Join([0, 0, 0, 9], ServerBytes.Counted32(Deflate.Compress(new byte[8 * 8 * 5]))), 1, 1, 8, 8),
        ScriptedMac.Update(RfbEncoding.AppleKeyboardSource, ServerBytes.Counted16([0, 1, 0, 0, 0, 1, 0, 3, .. "abc"u8])),
        ScriptedMac.Update(RfbEncoding.DesktopSize, [], 0, 0, 90, 70),
        ServerBytes.Hex("1f 00 00 00 00000001 00000010 00000003 aabbcc"),
        ServerBytes.Accessibility, ServerBytes.UserRequest, ServerBytes.SystemInfo, ServerBytes.Drag, ServerBytes.CapturedDrop,
    ];

    private static Task<IDesktopSession> ConnectAsync(Stream client) => MacSession.ConnectAsync(
        _ => Task.FromResult(client), new("fuzz", 1), new(), (request, _) => ValueTask.FromResult(request.Attempt == 1 ? new Credentials("tester", "s3cret") : null), null, Tuning, default);

    /// <summary>Co si o poškozeném spojení myslí zkušební Mac, nezajímá; musí ale skončit.</summary>
    private static async Task LeaveAsync(ScriptedMac mac)
    {
        mac.Stream.Dispose();
        await ((Task)mac.Serving).ContinueWith(serving => serving.Exception, TaskScheduler.Default).WaitAsync(Limit);
    }
}
