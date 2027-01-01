// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharingTests/ScriptedMacTests.swift), upraveno pro RemoteApps.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using Rfb.Core.Crypto;
using Rfb.Core.Desktop;
using Rfb.Core.Protocol;
using Rfb.Core.Session;
using Rfb.Core.Wire;
using static Rfb.Core.Tests.Session.SessionRig;

namespace Rfb.Core.Tests.Session;

/// <summary>Relace proti Macu ze skriptu: každý krok i selhání, ke kterým se skutečný Mac nedonutí.</summary>
public class MacSessionTests
{
    private static readonly PixelSize Small = new(64, 48);
    private static byte[] Pattern(int x, int y) => ScriptedMac.Pixel(x, y);

    // Navázání

    [Fact]
    public async Task LogsInSetsUpEncryptionAndShowsTheMacsPixelsExactly()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        Assert.Equal([ConnectionPhase.ReachingHost, ConnectionPhase.Negotiating, ConnectionPhase.Authenticating, ConnectionPhase.PreparingDisplays], rig.Phases);
        Assert.Equal(new CredentialRequest(Server, 1), Assert.Single(rig.Asked));
        Assert.Equal(new("Zkušební Mac", Server, true, true, "SRP, záznamy AES-128"), session.Info);
        Assert.True(rig.Mac.IsProofAccepted);
        // Úvod jde nešifrovaně a právě v tomhle pořadí, jinak Mac jeho část ignoruje.
        Assert.Equal([new ScriptedMac.ViewerInfo(62), new ScriptedMac.Mode(1), new ScriptedMac.AutoPasteboard(), new ScriptedMac.Encryption(1), new ScriptedMac.Encryption(2)], rig.Mac.Prelude);
        await Until("žádosti o obraz", () => rig.Mac.Messages.Count >= 5);
        var messages = rig.Mac.Messages;
        Assert.IsType<ScriptedMac.PixelFormatSet>(messages[0]);
        Assert.IsType<ScriptedMac.Encodings>(messages[1]);
        Assert.Equal([new ScriptedMac.DisplaySelected(null), new ScriptedMac.UpdateRequest(false, 0, 0, 64, 48), new ScriptedMac.AutoUpdate(0, 64, 48)], messages.Skip(2).Take(3));

        Assert.Equal((1, Small), (session.Layout.Generation, session.Layout.Size));
        var display = new RemoteDisplay(77, "Displej 1", new(Small), 2, true);
        Assert.Equal([display], session.Layout.Displays);
        Assert.Equal([display], session.Layout.AllDisplays);
        Assert.True(Shows(session, Small, Pattern));
    }

    [Theory, InlineData(1), InlineData(2), InlineData(3), InlineData(7), InlineData(61), InlineData(4096)]
    public async Task SurvivesAnyReadSize(int chunk)
    {
        await using var rig = new SessionRig { Downstream = () => new() { ChunkLimit = chunk } };
        var session = await rig.ConnectAsync();
        Assert.True(Shows(session, Small, Pattern));
        rig.Mac.Repaint(new(3, 3, 20, 20), 5);
        await Until("překreslení", () => Shows(session, Small, (x, y) => ScriptedMac.Pixel(x, y, x is >= 3 and < 23 && y is >= 3 and < 23 ? 5 : 0)));
    }

    /// <summary>Rozdělené by macOS 15.6 zacyklily až do restartu démona.</summary>
    [Fact]
    public async Task TheLoginTypeAndTheFirstMessageGoInOneWrite()
    {
        await using var rig = new SessionRig();
        await rig.ConnectAsync();
        Assert.Equal([12, SrpLogin.FirstMessage("tester").Length], rig.Mac.Stream.Incoming.Writes.Take(2));
    }

    [Fact]
    public async Task AWrongPasswordIsAskedForAgainOnANewConnection()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync("spatne", "s3cret");
        Assert.Equal([1, 2], rig.Asked.Select(asked => asked.Attempt));
        Assert.Null(rig.Asked[0].PreviousFailure);
        Assert.NotNull(rig.Asked[1].PreviousFailure);
        Assert.Equal([false, true], rig.Macs.Select(mac => mac.IsProofAccepted));
        Assert.True(Shows(session, Small, Pattern));
    }

    /// <summary>Jinak by to vypadalo jako výpadek sítě a obnovování by odmítnuté heslo posílalo dál.</summary>
    [Fact]
    public async Task ARejectedPasswordIsNotHiddenByAFailureOfTheNextConnection()
    {
        await using var rig = new SessionRig();
        var failure = await Assert.ThrowsAsync<ConnectionFailedException>(() => MacSession.ConnectAsync(
            token => rig.Macs.Count == 0 ? rig.OpenAsync(token) : throw new ConnectionFailedException(FailureKind.Unreachable),
            Server, rig.Options, (request, _) => { rig.Asked.Add(request); return ValueTask.FromResult<Credentials?>(new("tester", "spatne")); }, null, rig.Tuning, default));
        Assert.Equal(FailureKind.AuthenticationFailed, failure.Kind);
        Assert.Single(rig.Asked);
    }

    /// <summary>Aplikace na nové rozložení odpovídá výběrem displeje, i takového, který se objevil až s ním.</summary>
    [Fact]
    public async Task ANewDisplayCanBeSelectedFromTheLayoutEvent()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.LayoutChanged += _ => session.SelectDisplay(99);
        rig.Mac.ChangeScreens([new(77, new(0, 0, 64, 48), IsMain: true), new(99, new(64, 0, 32, 48))]);
        await Until("výběr displeje", () => rig.Mac.Messages.Contains(new ScriptedMac.DisplaySelected(99)));
    }

    [Fact]
    public async Task ThreeWrongPasswordsEndTheAttempt()
    {
        await using var rig = new SessionRig();
        var failure = await rig.FailsAsync(FailureKind.AuthenticationFailed, "a", "b", "c", "s3cret");
        Assert.DoesNotContain("s3cret", failure.ToString());
        Assert.Equal(3, rig.Asked.Count);
        Assert.Equal(3, rig.Macs.Count);
    }

    [Fact]
    public async Task DecliningThePasswordCancels()
    {
        await using var rig = new SessionRig();
        await rig.FailsAsync(FailureKind.Cancelled, [null]);
        Assert.Null(rig.Mac.LoginName);
    }

    [Fact]
    public async Task APasswordTooLongIsRefusedWithoutBeingSent()
    {
        await using var rig = new SessionRig();
        await rig.ConnectAsync(new string('x', 1025), "s3cret");
        Assert.Contains("dlouhé", rig.Asked[1].PreviousFailure);
        Assert.Null(rig.Macs[0].IsProofAccepted);
    }

    [Theory, InlineData(0u), InlineData(1u)]
    public async Task AMacThatCannotProveItselfIsRefusedWhateverItsResultSays(uint resultWord)
    {
        await using var rig = new SessionRig { Setup = new() { ForgesProof = true, ResultWord = resultWord } };
        await rig.FailsAsync(FailureKind.ServerNotAuthenticated);
        Assert.Single(rig.Asked);
    }

    [Fact]
    public async Task ARefusalAfterAGoodProofIsStillARefusal()
    {
        await using var rig = new SessionRig { Setup = new() { ResultWord = 1 } };
        await rig.FailsAsync(FailureKind.AuthenticationFailed, "s3cret", "s3cret", "s3cret");
    }

    [Theory, InlineData(new byte[] { 30, 33, 35 }), InlineData(new byte[] { 2 }), InlineData(new byte[] { 1 }), InlineData(new byte[] { 35 })]
    public async Task WithoutSrpNothingButTheVersionIsSent(byte[] types)
    {
        await using var rig = new SessionRig { Setup = new() { SecurityTypes = types } };
        await rig.FailsAsync(FailureKind.IdentityUnverifiable);
        Assert.Equal([12], rig.Mac.Stream.Incoming.Writes);
    }

    [Fact]
    public async Task AMacThatSaysItWillNotEncryptIsRefused()
    {
        await using var rig = new SessionRig { Setup = new() { StripsSetEncryption = true } };
        await rig.FailsAsync(FailureKind.NotEncrypted);
        // Po přihlášení odešel jen ClientInit.
        Assert.Equal(4, rig.Mac.Stream.Incoming.Writes.Count);
        Assert.Equal(1, rig.Mac.Stream.Incoming.Writes[^1]);
    }

    [Fact]
    public async Task AServerThatIsNotAMacIsAnotherProtocolAndNothingIsAsked()
    {
        await using var rig = new SessionRig { Setup = new() { Version = "RFB 003.008\n" } };
        await rig.FailsAsync(FailureKind.OtherProtocol);
        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Mac.Stream.Incoming.Writes);
    }

    [Fact]
    public async Task SomethingThatIsNotRfbIsAViolation()
    {
        await using var rig = new SessionRig { Setup = new() { Version = "SSH-2.0-OpenSSH_9.9\r\n" } };
        await rig.FailsAsync(FailureKind.ProtocolViolation);
    }

    [Fact]
    public async Task ARefusalBeforeTheLoginCarriesTheMacsReason()
    {
        await using var rig = new SessionRig { Setup = new() { Refusal = "Příliš mnoho připojení." } };
        Assert.Equal("Příliš mnoho připojení.", (await rig.FailsAsync(FailureKind.PermissionDenied)).Detail);
    }

    [Fact]
    public async Task AnswersThisClientCannotUseAreRefused()
    {
        await using (var plain = new SessionRig { Setup = new() { AnswersInPlainForm = true } }) await plain.FailsAsync(FailureKind.UnsupportedServer);
        await using var select = new SessionRig { Setup = new() { Flags = ServerFlags.Extended | ServerFlags.SessionSelectFollows } };
        await select.FailsAsync(FailureKind.ProtocolViolation);
    }

    [Fact]
    public async Task AMacThatGoesQuietTimesOut()
    {
        var tuning = Quick with { HandshakeTimeout = TimeSpan.FromMilliseconds(300), FirstPictureTimeout = TimeSpan.FromMilliseconds(500) };
        // Uprostřed verze a po ní; druhé zdržení je až za dotazem na heslo.
        foreach (var bytes in new[] { 0, 5, 12 })
        {
            var (client, server) = PipeEnd.Pair();
            await server.WriteAsync("RFB 003.889\n"u8.ToArray()[..bytes]);
            var watch = Stopwatch.StartNew();
            var failure = await Assert.ThrowsAsync<ConnectionFailedException>(() => MacSession.ConnectAsync(
                _ => Task.FromResult<Stream>(client), Server, new(), (_, _) => ValueTask.FromResult<Credentials?>(new("a", "b")), null, tuning, default));
            Assert.Equal(FailureKind.TimedOut, failure.Kind);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
            Assert.True(client.IsDisposed);
        }
        await using var rig = new SessionRig { Setup = new() { SendsPicture = false }, Tuning = tuning };
        await rig.FailsAsync(FailureKind.TimedOut);
    }

    /// <summary>Zrušit jde v každém kroku a soket se zavře hned.</summary>
    [Theory, InlineData("otevírání"), InlineData("verze"), InlineData("heslo"), InlineData("přihlášení"), InlineData("obraz")]
    public async Task CancellingClosesTheConnectionAtOnce(string step)
    {
        using var cancel = new CancellationTokenSource();
        await using var rig = new SessionRig { Setup = new() { SendsPicture = false } };
        PipeEnd? silent = null;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = MacSession.ConnectAsync(async token =>
        {
            if (step == "otevírání") { reached.SetResult(); await Task.Delay(Timeout.Infinite, token); }
            if (step is not ("verze" or "přihlášení")) return await rig.OpenAsync(token);
            (silent, var server) = PipeEnd.Pair();
            if (step == "přihlášení") await server.WriteAsync("RFB 003.889\n"u8.ToArray(), default);
            if (step == "verze") reached.SetResult();
            return silent;
        }, Server, new(), async (_, _) =>
        {
            if (step is "heslo" or "přihlášení") reached.SetResult();
            // Dotaz, který na zrušení nereaguje, nesmí nic zdržet.
            if (step == "heslo") await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return new("tester", "s3cret");
        }, null, Quick, cancel.Token);
        if (step == "obraz") await Until("rozložení", () => rig.Macs.Count > 0 && rig.Mac.Messages.Count >= 5);
        else await reached.Task.WaitAsync(Patience);
        await Task.Delay(20);

        var watch = Stopwatch.StartNew();
        cancel.Cancel();
        var failure = await Assert.ThrowsAsync<ConnectionFailedException>(() => connecting.WaitAsync(Patience));
        Assert.Equal(FailureKind.Cancelled, failure.Kind);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"{watch.ElapsedMilliseconds} ms");
        if (silent is not null) Assert.True(silent.IsDisposed);
        if (rig.Macs.Count > 0) await rig.Mac.Serving.WaitAsync(Patience);
    }

    /// <summary>Proud useknutý kdekoli od verze po první obraz skončí srozumitelnou chybou, nikdy visením.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task AStreamCutAnywhereFailsCleanly(bool isReset)
    {
        long whole;
        await using (var rig = new SessionRig())
        {
            await rig.ConnectAsync();
            whole = rig.Mac.Stream.Outgoing.Delivered;
        }
        var positions = Enumerable.Range(0, 30).Concat(Enumerable.Range(0, 60).Select(index => (int)(whole * index / 60))).Distinct().ToList();
        await Parallel.ForEachAsync(positions, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (position, _) =>
        {
            var reset = new IOException("reset", new SocketException((int)SocketError.ConnectionReset));
            await using var rig = new SessionRig { Downstream = () => new() { CutAfter = position, CutWith = isReset ? reset : null } };
            try { await rig.ConnectAsync().WaitAsync(Patience, CancellationToken.None); }
            catch (ConnectionFailedException failure)
            {
                Assert.Equal(FailureKind.Unreachable, failure.Kind);
                return;
            }
            // Velikost záznamů se mezi běhy o pár bajtů liší, obraz tedy mohl těsně projít.
            Assert.Equal(isReset ? EndKind.ConnectionLost : EndKind.RemoteClosed, (await rig.EndAsync()).Kind);
        });
    }

    // Obraz

    [Fact]
    public async Task ARepaintedRectangleChangesOnlyItsPixelsAndSaysWhere()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        var damages = new ConcurrentQueue<PixelRect>();
        session.PictureChanged += damage => damages.Enqueue(damage.Bounds);
        // Tři po sobě: každý je další kus jednoho proudu zlib.
        PixelRect[] areas = [new(8, 4, 16, 10), new(40, 30, 5, 7), new(0, 0, 64, 1)];
        var before = session.Statistics;
        Assert.True(before is { ReceivedBytes: > 0, Frames: > 0, Encoding: "Zlib" }, before.ToString());
        for (var index = 0; index < 3; index++) rig.Mac.Repaint(areas[index], index + 1);
        await Until("tři změny", () => damages.Count >= 3);
        Assert.Equal(areas, damages);
        Assert.Equal(before.Frames + 3, session.Statistics.Frames);
        Assert.True(session.Statistics.ReceivedBytes > before.ReceivedBytes);
        Assert.True(Shows(session, Small, (x, y) =>
        {
            var generation = 0;
            for (var index = 0; index < 3; index++) if (areas[index].Contains(new PixelPoint(x, y))) generation = index + 1;
            return ScriptedMac.Pixel(x, y, generation);
        }));
    }

    [Fact]
    public async Task AdaptiveQualityIsAskedForAndDecoded()
    {
        await using var rig = new SessionRig { Tuning = Quick with { StartsInFullQuality = false } };
        var session = await rig.ConnectAsync();
        Assert.True(Shows(session, Small, (_, _) => [255, 255, 255]));
        Assert.Equal("Adaptive", session.Statistics.Encoding);
        // Dlaždice jsou v seznamu před zlibem, takže jimi Mac kóduje.
        var list = Assert.Single(rig.Mac.Messages.OfType<ScriptedMac.Encodings>()).List;
        Assert.Equal([(int)RfbEncoding.AppleAdaptive, (int)RfbEncoding.Zlib], list.Where(code => code is (int)RfbEncoding.AppleAdaptive or (int)RfbEncoding.Zlib or (int)RfbEncoding.Zrle));
    }

    [Fact]
    public async Task AdaptiveTilesThatCannotBeDecodedLeadToFullQuality()
    {
        await using var rig = new SessionRig { Setup = new() { BreaksAdaptive = true }, Tuning = Quick with { StartsInFullQuality = false } };
        var session = await rig.ConnectAsync();
        await Until("bezeztrátový obraz", () => Shows(session, Small, Pattern));
        var lists = rig.Mac.Messages.OfType<ScriptedMac.Encodings>().ToList();
        Assert.Equal(2, lists.Count);
        Assert.DoesNotContain((int)RfbEncoding.AppleAdaptive, lists[1].List);
        // Dlaždice, které Mac odeslal ještě před přepnutím, už nic nemění a o nic dalšího se kvůli nim nežádá.
        rig.Mac.SendRectangle(RfbEncoding.AppleAdaptive, [0, 0, 0, 3, 0, 3, 5], width: 64, height: 48);
        rig.Mac.Repaint(new(0, 0, 8, 8), 2);
        await Until("další změna", () => Shows(session, Small, (x, y) => ScriptedMac.Pixel(x, y, x < 8 && y < 8 ? 2 : 0)));
        Assert.Equal(2, rig.Mac.Messages.OfType<ScriptedMac.UpdateRequest>().Count());
    }

    [Fact]
    public async Task AServerWithoutLayoutsIsOneScreenOfItsFramebuffer()
    {
        await using var rig = new SessionRig { Setup = new() { SendsLayout = false }, Tuning = Quick with { LayoutGrace = TimeSpan.FromMilliseconds(100) } };
        var session = await rig.ConnectAsync();
        Assert.Equal(Small, Assert.Single(session.Layout.Displays).Frame.Size);
        Assert.True(Shows(session, Small, Pattern));
        // Bez rozložení platí nová velikost z DesktopSize.
        rig.Mac.SendRectangle(RfbEncoding.DesktopSize, [], width: 100, height: 20);
        await Until("nová velikost", () => session.Layout.Size == new PixelSize(100, 20));
    }

    [Fact]
    public async Task AResizeShowsTheNewPicture()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        var seen = new ConcurrentQueue<(DesktopLayout Layout, PixelSize Picture)>();
        session.LayoutChanged += layout => session.ReadPicture((_, _, size) => seen.Enqueue((layout, size)));
        rig.Mac.ChangeScreens([new(77, new(0, 0, 200, 120), IsMain: true)]);
        await Until("nový obraz", () => Shows(session, new(200, 120), Pattern));
        var (changed, picture) = Assert.Single(seen);
        Assert.Equal((2, new(200, 120), new(200, 120)), (changed.Generation, changed.Size, picture));
        // Stejné displeje podruhé (třeba po zamčení) nejsou změna, ale o obraz se říká znovu: Mac posílání změn vypnul.
        var requests = rig.Mac.Messages.OfType<ScriptedMac.AutoUpdate>().Count();
        rig.Mac.SendLayout(DisplayLayoutFlags.OnConsole);
        await Until("nová žádost", () => rig.Mac.Messages.OfType<ScriptedMac.AutoUpdate>().Count() > requests);
        Assert.Single(seen);
    }

    [Fact]
    public async Task TwoDisplaysCanBeShownTogetherOrOneAtATime()
    {
        ScriptedMac.ScreenSetup[] screens = [new(78, new(0, 0, 100, 60), 1), new(77, new(100, 0, 64, 48), IsMain: true)];
        await using var rig = new SessionRig { Setup = new() { Screens = screens } };
        var session = await rig.ConnectAsync();
        var both = session.Layout;
        // Hlavní displej je první, ať leží kdekoli.
        Assert.Equal([new(77, "Displej 1", new(100, 0, 64, 48), 2, true), new(78, "Displej 2", new(0, 0, 100, 60), 1, false)], both.Displays);
        Assert.Equal(new(164, 60), both.Size);

        session.SelectDisplay(78);
        await Until("druhý displej", () => Shows(session, new(100, 60), Pattern));
        Assert.Equal([new(78, "Displej 2", new(0, 0, 100, 60), 1, false)], session.Layout.Displays);
        Assert.Equal(both.Displays, session.Layout.AllDisplays);
        session.SelectDisplay(77);
        await Until("první displej", () => Shows(session, Small, (x, y) => ScriptedMac.Pixel(x + 100, y)));
        // Vybraný displej leží od nuly, i když ho Mac má vpravo.
        Assert.Equal(new(Small), Assert.Single(session.Layout.Displays).Frame);

        session.SelectDisplay(5);
        session.SelectDisplay(77);
        session.SelectDisplay(null);
        await Until("oba", () => session.Layout.Displays.Count == 2);
        Assert.Equal([null, 78u, 77u, null], rig.Mac.Messages.OfType<ScriptedMac.DisplaySelected>().Select(selected => selected.Id));
    }

    [Fact]
    public async Task UpdatesAreArmedForTheWholeScreenAndOffWhileSuspended()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        IReadOnlyList<ScriptedMac.Received> Updates() => [.. rig.Mac.Messages.Where(message => message is ScriptedMac.AutoUpdate or ScriptedMac.UpdateRequest)];
        ScriptedMac.Received whole = new ScriptedMac.UpdateRequest(false, 0, 0, 64, 48), on = new ScriptedMac.AutoUpdate(0, 64, 48), off = new ScriptedMac.AutoUpdate(uint.MaxValue, 64, 48);
        session.SetSuspended(true);
        session.SetSuspended(true);
        await Until("vypnutí", () => Updates().Contains(off));
        // I nové rozložení nechá posílání vypnuté.
        rig.Mac.ChangeScreens([new(77, new(0, 0, 64, 48), IsMain: true)]);
        await Until("druhé vypnutí", () => Updates().Count >= 4);
        session.SetSuspended(false);
        await Until("zapnutí", () => Updates().Count >= 6);
        Assert.Equal([whole, on, off, off, whole, on], Updates());
    }

    [Fact]
    public async Task ThePictureStandsStillWhileItIsRead()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        for (var generation = 1; generation <= 200; generation++) rig.Mac.Repaint(new(Small), generation);
        var reads = 0;
        while (reads < 100)
        {
            session.ReadPicture((pixels, _, _) =>
            {
                var before = SHA256.HashData(pixels);
                Thread.Sleep(1);
                Assert.Equal(before, SHA256.HashData(pixels));
            });
            reads++;
        }
    }

    // Sdělení a kurzor

    [Fact]
    public async Task NoticesFromBeforeTheHandoverAreNotLost()
    {
        await using var rig = new SessionRig
        {
            Setup = new()
            {
                LayoutFlags = DisplayLayoutFlags.OnConsole | DisplayLayoutFlags.LockScreen, Heartbeat = TimeSpan.FromMilliseconds(50),
                Flags = ServerFlags.ObserveOnly | ServerFlags.Extended,
            },
        };
        var session = await rig.ConnectAsync();
        var notices = new ConcurrentQueue<NoticeKind>();
        session.Notice += notice => notices.Enqueue(notice.Kind);
        await Until("sdělení", () => notices.Count >= 2);
        rig.Mac.SendLayout(DisplayLayoutFlags.OnConsole);
        rig.Mac.Send([0x02]);
        await Until("další sdělení", () => notices.Count >= 4);
        Assert.Equal([NoticeKind.ControlDenied, NoticeKind.RemoteScreenLocked, NoticeKind.RemoteScreenUnlocked, NoticeKind.Bell], notices);
    }

    [Fact]
    public async Task TheMacSaysWhetherItTakesInputAndWhenItGuardsAPassword()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        var notices = new ConcurrentQueue<NoticeKind>();
        session.Notice += notice => notices.Enqueue(notice.Kind);
        foreach (ushort status in new ushort[] { 9, 10, 10, 9, 4, 999 }) rig.Mac.SendStatus(status);
        rig.Mac.SendKeyboard("com.apple.keylayout.US");
        rig.Mac.SendKeyboard("com.apple.keylayout.US", isSecure: true);
        rig.Mac.SendKeyboard("com.apple.keylayout.Czech", isSecure: true);
        rig.Mac.SendKeyboard("com.apple.keylayout.Czech");
        await Until("sdělení", () => notices.Count >= 4);
        Assert.Equal([NoticeKind.ControlDenied, NoticeKind.ControlAllowed, NoticeKind.SecureInputOn, NoticeKind.SecureInputOff], notices);
    }

    [Fact]
    public async Task TheCursorFollowsTheMac()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        Assert.Equal(new(null, true), session.Cursor);
        var states = new ConcurrentQueue<CursorState>();
        session.CursorChanged += states.Enqueue;
        rig.Mac.SendCursor(3, 9, 18, 4, 9);
        rig.Mac.SendStatus(11);
        rig.Mac.SendStatus(12);
        rig.Mac.SendCursorPosition(40, 30);
        await Until("čtyři změny", () => states.Count >= 4);
        var last = session.Cursor;
        Assert.Equal((9, 18, 4, 9), (last.Image!.Width, last.Image.Height, last.Image.HotspotX, last.Image.HotspotY));
        Assert.Equal([true, false, true, true], states.Select(state => state.IsVisible));
        Assert.Equal(new PixelPoint(40, 30), last.RemotePosition);

        // Vlastní pohyb pozici od Macu zruší a jeho ozvěna není nová.
        session.SendPointer(new(12, 13), 0, session.Layout.Generation);
        Assert.Null(session.Cursor.RemotePosition);
        rig.Mac.SendCursorPosition(12, 13);
        rig.Mac.SendCursorPosition(50, 5);
        await Until("další pohyb", () => states.Count >= 5);
        Assert.Equal(new PixelPoint(50, 5), states.Last().RemotePosition);
    }

    // Schránka

    [Fact]
    public async Task TheClipboardTravelsBothWaysWithItsConfidentialMark()
    {
        var secret = new PasteboardItem(new Dictionary<string, byte[]> { [PasteboardArchive.TextType] = "žluťoučký kůň"u8.ToArray(), ["org.nspasteboard.ConcealedType"] = [] });
        await using var rig = new SessionRig { Setup = new() { Pasteboard = [secret] } };
        var session = await rig.ConnectAsync();
        var changes = 0;
        session.RemoteClipboardChanged += () => Interlocked.Increment(ref changes);
        rig.Mac.SendStatus((ushort)MiscStatus.PasteboardChanged);
        await Until("oznámení", () => changes == 1);
        var text = await session.FetchClipboardAsync().WaitAsync(Patience);
        Assert.Equal(("žluťoučký kůň", true), (text!.Text, text.IsConfidential));
        Assert.DoesNotContain("kůň", text.ToString());

        for (var index = 0; index < 5; index++) session.SendClipboard(new($"z klienta {index}", IsConfidential: index == 4));
        await Until("schránky", () => rig.Mac.Messages.OfType<ScriptedMac.Pasteboard>().Count() >= 5);
        var sent = rig.Mac.Messages.OfType<ScriptedMac.Pasteboard>().Select(message => PasteboardArchive.Text(PasteboardArchive.Items(message.Data))).ToList();
        Assert.Equal(Enumerable.Range(0, 5).Select(index => $"z klienta {index}"), sent.Select(item => item!.Text));
        Assert.Equal([false, false, false, false, true], sent.Select(item => item!.IsConfidential));
    }

    [Fact]
    public async Task AnAnnouncementFromBeforeTheHandoverIsNotLost()
    {
        await using var rig = new SessionRig { Setup = new() { Heartbeat = TimeSpan.FromMilliseconds(50) } };
        var session = await rig.ConnectAsync();
        rig.Mac.SendStatus((ushort)MiscStatus.PasteboardChanged);
        await Task.Delay(150);
        var changes = 0;
        session.RemoteClipboardChanged += () => Interlocked.Increment(ref changes);
        await Until("oznámení", () => changes == 1);
        Assert.Null(await session.FetchClipboardAsync());
    }

    [Fact]
    public async Task AFetchNobodyAnswersEndsOrCanBeCancelled()
    {
        await using var rig = new SessionRig { Setup = new() { AnswersPasteboard = false, Heartbeat = null }, Tuning = Quick with { ClipboardFetchLimit = TimeSpan.FromMilliseconds(200) } };
        var session = await rig.ConnectAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => session.FetchClipboardAsync().WaitAsync(Patience));

        await using var patient = new SessionRig { Setup = rig.Setup };
        session = await patient.ConnectAsync();
        using var cancel = new CancellationTokenSource();
        var fetch = session.FetchClipboardAsync(cancel.Token);
        cancel.CancelAfter(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch.WaitAsync(Patience));
        var unfinished = session.FetchClipboardAsync();
        await session.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => unfinished.WaitAsync(Patience));
        await Assert.ThrowsAsync<IOException>(() => session.FetchClipboardAsync());
    }

    /// <summary>Vadný obsah pokazí jen tohle stažení, ne relaci.</summary>
    [Fact]
    public async Task AnUnreadableClipboardDoesNotEndTheSession()
    {
        await using var rig = new SessionRig { Setup = new() { AnswersPasteboard = false } };
        var session = await rig.ConnectAsync();
        var fetch = session.FetchClipboardAsync();
        await Until("žádost", () => rig.Mac.Messages.OfType<ScriptedMac.PasteboardFetch>().Any());
        var token = rig.Mac.Messages.OfType<ScriptedMac.PasteboardFetch>().Single().Token;
        rig.Mac.Send(new WireWriter().U8(0x1f).Zeros(3).U32(token + 7).U32(4).U32(1).U8(0).ToArray());
        rig.Mac.Send(new WireWriter().U8(0x1f).Zeros(3).U32(token).U32(4).U32(3).Bytes([1, 2, 3]).ToArray());
        await Assert.ThrowsAsync<MalformedException>(() => fetch.WaitAsync(Patience));
        Assert.False(session.Completion.IsCompleted);
    }

    [Fact]
    public async Task WithTheClipboardOffTheMacIsNotAskedToWatchIt()
    {
        await using var rig = new SessionRig { Options = new() { WantsClipboard = false }, Setup = new() { Pasteboard = [new("tajné")] } };
        var session = await rig.ConnectAsync();
        Assert.DoesNotContain(new ScriptedMac.AutoPasteboard(), rig.Mac.Prelude);
        session.SendClipboard(new("nic", false));
        Assert.Null(await session.FetchClipboardAsync());
        session.SendKey(new(0xE3, KeyPhase.Down, null));
        await Until("klávesa", () => rig.Mac.Input.Count > 0);
        Assert.DoesNotContain(rig.Mac.Messages, message => message is ScriptedMac.Pasteboard or ScriptedMac.PasteboardFetch);
    }

    // Konec

    [Fact]
    public async Task TheMacHangingUpEndsTheSessionAndSaysWhy()
    {
        await using var rig = new SessionRig();
        await rig.ConnectAsync();
        rig.Mac.SendStatus((ushort)MiscStatus.SessionEndedByUser);
        await Task.Delay(20);
        rig.Mac.HangUp();
        var end = await rig.EndAsync();
        Assert.Equal(EndKind.RemoteClosed, end.Kind);
        Assert.Contains("uživatel", end.Detail);

        await using var reset = new SessionRig();
        await reset.ConnectAsync();
        reset.Mac.HangUp(new IOException("reset", new SocketException((int)SocketError.ConnectionReset)));
        Assert.Equal(EndKind.ConnectionLost, (await reset.EndAsync()).Kind);
    }

    public static TheoryData<string> Violations => ["neznámá zpráva", "obří obdélník", "nové klíče", "vadný zlib", "obdélník mimo obraz"];

    [Theory, MemberData(nameof(Violations))]
    public async Task ABrokenProtocolEndsTheSessionAsAViolation(string kind)
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.SendKey(new(0xE1, KeyPhase.Down, null));
        rig.Mac.Send(kind switch
        {
            "neznámá zpráva" => [0xee, 1, 2, 3, 4, 5, 6, 7],
            "obří obdélník" => ScriptedMac.Update(RfbEncoding.Zlib, [0, 0, 0, 1, 7], 0, 0, 65535, 65535),
            "nové klíče" => ScriptedMac.Update(RfbEncoding.AppleRekey, new byte[36]),
            "vadný zlib" => ScriptedMac.Update(RfbEncoding.Zlib, [0, 0, 0, 3, 1, 2, 3], 0, 0, 8, 8),
            _ => ScriptedMac.Update(RfbEncoding.Raw, new byte[4 * 4], 63, 0, 4, 1),
        });
        Assert.Equal(EndKind.ProtocolViolation, (await rig.EndAsync()).Kind);
        Assert.Null(session.UnexpectedError);
        // Spojení ještě nese, takže se drženého Shiftu Mac zbaví.
        await Until("puštění", () => rig.Mac.Input.Contains(new ScriptedMac.Key(0xffe1, false)));
    }

    [Fact]
    public async Task AMacThatGoesQuietEndsTheSessionAsLost()
    {
        var time = new ManualTime();
        await using var rig = new SessionRig { Setup = new() { Heartbeat = null }, Tuning = Quick with { Time = time } };
        var session = await rig.ConnectAsync();
        time.Advance(14);
        await Task.Delay(20);
        Assert.False(session.Completion.IsCompleted);
        // Cokoli od Macu počítání ruší.
        rig.Mac.SendStatus(4);
        await Task.Delay(100);
        time.Advance(14);
        Assert.False(session.Completion.IsCompleted);
        time.Advance(2);
        Assert.Equal(EndKind.ConnectionLost, (await rig.EndAsync()).Kind);
        time.Advance(2);
        await session.DisposeAsync();
        Assert.Equal(0, time.TimerCount);
    }

    [Fact]
    public async Task TeardownLetsGoOfHeldInputAndClosesBeforeReturning()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.SendKey(new(0xE3, KeyPhase.Down, null));
        session.SendPointer(new(5, 6), PointerButtons.Left, session.Layout.Generation);
        await session.DisposeAsync();
        Assert.Equal(new(EndKind.UserInitiated), await session.Completion);
        await rig.Mac.Serving.WaitAsync(Patience);
        Assert.Equal([new ScriptedMac.Key(0xffeb, true), new ScriptedMac.Pointer(1, 5, 6), new ScriptedMac.Key(0xffeb, false), new ScriptedMac.Pointer(0, 5, 6)], rig.Mac.Input);
        // Po konci už nic nevadí ani nic nedělá.
        session.SendKey(new(0x04, KeyPhase.Down, "a"));
        session.SendText("x");
        session.SendPointer(new(1, 1), 0, 1);
        session.SendScroll(new(1, 1), new(0, 1, false), 1);
        session.SelectDisplay(77);
        session.SetSuspended(true);
        session.SendClipboard(new("x", false));
        session.ReleaseAll();
        Assert.True(Shows(session, Small, Pattern));
        await session.DisposeAsync();
    }

    /// <summary>Obsluha události smí relaci zavřít a synchronně na to počkat; stejně tak čtení obrazu.</summary>
    [Theory, InlineData("událost"), InlineData("čtení obrazu"), InlineData("deset vláken")]
    public async Task ClosingFromAnywhereDoesNotDeadlock(string place)
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        var closed = new TaskCompletionSource<bool>();
        void Close() => closed.TrySetResult(Task.Run(async () => await session.DisposeAsync()).Wait(5000) && session.DisposeAsync().AsTask().Wait(5000));
        var later = 0;
        switch (place)
        {
            case "událost":
                session.PictureChanged += _ => { if (closed.Task.IsCompleted) later++; else Close(); };
                for (var index = 0; index < 20; index++) rig.Mac.Repaint(new(0, 0, 8, 8), index);
                break;
            case "čtení obrazu":
                session.ReadPicture((_, _, _) => Close());
                break;
            default:
                await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(Close)));
                break;
        }
        Assert.True(await closed.Task.WaitAsync(Patience));
        Assert.Equal(EndKind.UserInitiated, (await rig.EndAsync()).Kind);
        await rig.Mac.Serving.WaitAsync(Patience);
        Assert.Equal(0, later);
    }

    /// <summary>Kdo přestane odebírat, nesmí zdržet zavření.</summary>
    [Fact]
    public async Task AStalledPathDoesNotHoldUpClosing()
    {
        await using var rig = new SessionRig { Tuning = Quick with { CloseDrainLimit = TimeSpan.FromMilliseconds(200) } };
        var session = await rig.ConnectAsync();
        rig.Mac.StallViewer(true);
        session.SendKey(new(0xE3, KeyPhase.Down, null));
        var watch = Stopwatch.StartNew();
        await session.DisposeAsync().AsTask().WaitAsync(Patience);
        Assert.InRange(watch.ElapsedMilliseconds, 100, 3000);
    }

    [Fact]
    public async Task AMacThatTakesNothingIsGivenUp()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        rig.Mac.StallViewer(true);
        var noise = Convert.ToHexString(RandomNumberGenerator.GetBytes(6 << 20));
        for (var index = 0; index < 12 && !session.Completion.IsCompleted; index++) session.SendClipboard(new(noise, false));
        var end = await rig.EndAsync();
        Assert.Equal((EndKind.ConnectionLost, "Mac nestíhá přijímat, co mu posíláme."), (end.Kind, end.Detail));
    }

    [Fact]
    public async Task AFailingHandlerEndsTheSessionInsteadOfHidingInIt()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.PictureChanged += _ => throw new InvalidOperationException("tajný text");
        rig.Mac.Repaint(new(0, 0, 8, 8));
        var end = await rig.EndAsync();
        Assert.Equal((EndKind.ProtocolViolation, nameof(InvalidOperationException)), (end.Kind, end.Detail));
        Assert.IsType<InvalidOperationException>(session.UnexpectedError);
    }

    /// <summary>Ani jedna z cest ke konci nesmí nechat úlohu s výjimkou, kterou nikdo nepřevzal.</summary>
    [Fact]
    public async Task NoTaskExceptionGoesUnobserved()
    {
        var unobserved = new ConcurrentQueue<Exception>();
        void Note(object? sender, UnobservedTaskExceptionEventArgs args) => unobserved.Enqueue(args.Exception);
        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            await Run();
            for (var round = 0; round < 3; round++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(20);
            }
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }

        static async Task Run()
        {
            for (var round = 0; round < 25; round++)
            {
                await using var rig = new SessionRig { Setup = new() { AnswersPasteboard = false }, Downstream = () => new() { ChunkLimit = round % 3 == 0 ? 5 : int.MaxValue } };
                var session = await rig.ConnectAsync();
                Assert.True(Shows(session, Small, Pattern));
                _ = session.FetchClipboardAsync().ContinueWith(fetch => fetch.Exception);
                if (round % 5 == 1) rig.Mac.HangUp(new IOException("reset"));
                if (round % 5 == 2) rig.Mac.Send([0xee]);
                if (round % 5 == 3) await session.DisposeAsync();
            }
            using var cancel = new CancellationTokenSource();
            await using var cancelled = new SessionRig();
            var connecting = MacSession.ConnectAsync(cancelled.OpenAsync, Server, new(), (_, _) =>
            {
                cancel.CancelAfter(5);
                return ValueTask.FromResult<Credentials?>(new("tester", new string('x', 1025)));
            }, null, Quick, cancel.Token);
            await Assert.ThrowsAsync<ConnectionFailedException>(() => connecting);
        }
    }
}
