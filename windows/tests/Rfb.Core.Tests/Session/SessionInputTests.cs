// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharingTests/InputAndDragTests.swift, ScriptedMacTests.swift), upraveno pro RemoteApps.

using Rfb.Core.Desktop;
using Rfb.Core.Keyboard;
using Rfb.Core.Protocol;
using Rfb.Core.Session;
using static Rfb.Core.Tests.Session.SessionRig;

namespace Rfb.Core.Tests.Session;

/// <summary>Klávesy a myš po cestě na Mac. Zkušební displej má 64 × 48 pixelů a dva pixely na bod.</summary>
public class SessionInputTests
{
    private static ScriptedMac.Pointer At(int x, int y, byte mask = 0) => new(mask, x, y);
    private static ScriptedMac.Key Press(uint keysym) => new(keysym, true);
    private static ScriptedMac.Key Release(uint keysym) => new(keysym, false);

    private static TimeSpan[] Delays(params double[] seconds) => [.. seconds.Select(TimeSpan.FromSeconds)];
    private static SessionRig Nudging(TimeProvider time, params double[] delays) => new() { Tuning = Quick with { Time = time, PointerNudgeDelays = Delays(delays) } };

    private static async Task<IReadOnlyList<ScriptedMac.Received>> InputAsync(SessionRig rig, int count)
    {
        await Until($"{count} událostí", () => rig.Mac.Input.Count >= count);
        // Nic navíc.
        await Task.Delay(20);
        return rig.Mac.Input;
    }

    // Podoba na drátě

    [Fact]
    public async Task InputGoesSealedToAMacThatTakesIt()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.SendPointer(new(10, 20), 0, 1);
        session.SendPointer(new(10, 20), PointerButtons.Left, 1);
        session.SendPointer(new(12, 22), PointerButtons.Left | PointerButtons.Right, 1);
        session.SendPointer(new(12, 22), PointerButtons.Middle, 1);
        session.SendKey(new(HidKey.A, KeyPhase.Down, "a"));
        session.SendKey(new(HidKey.A, KeyPhase.Repeat, "a"));
        session.SendKey(new(HidKey.A, KeyPhase.Up, null));
        session.SendKey(new(HidKey.LeftCommand, KeyPhase.Down, null));
        session.SendKey(new(HidKey.LeftCommand, KeyPhase.Up, null));
        Assert.Equal(
            [At(10, 20), At(10, 20, 1), At(12, 22, 3), At(12, 22, 4), Press(0x61), Press(0x61), Release(0x61), Press(0xffeb), Release(0xffeb)],
            await InputAsync(rig, 9));
        var input = rig.Mac.Sealed;
        Assert.Equal(9, input.Count);
        // Myš jde bez příznaků, aby Mac kliknutí počítal podle časů; klávesy nesou kód klávesy macOS.
        Assert.All(input.Take(4), item => Assert.Equal(EncryptedInput.PlainFlags, item.Flags));
        Assert.All(input.Skip(4), item => Assert.Equal(EncryptedInput.KeyCodeFlags, item.Flags));
        Assert.Equal(new EncryptedInput.KeyEvent(0xffeb, true, 0x28, 0x37), EncryptedInput.Parse(input[7].Block));
    }

    [Fact]
    public async Task AMacThatDoesNotTakeSealedInputGetsPlainEvents()
    {
        await using var rig = new SessionRig { Setup = new() { TakesEncryptedInput = false } };
        var session = await rig.ConnectAsync();
        session.SendPointer(new(3, 4), PointerButtons.Right, 1);
        session.SendKey(new(HidKey.A, KeyPhase.Down, "a"));
        session.ReleaseAll();
        Assert.Equal([At(3, 4, 2), Press(0x61), Release(0x61), At(3, 4)], await InputAsync(rig, 4));
        Assert.Empty(rig.Mac.Sealed);
        Assert.True(session.Info.IsEncrypted);
    }

    /// <summary>Klik zadržený po přihlášení patří k rozložení, ve kterém vznikl; v jiném by trefil něco jiného.</summary>
    [Fact]
    public async Task AHeldClickIsDroppedWhenTheLayoutChanges()
    {
        var time = new ManualTime();
        await using var rig = new SessionRig { Tuning = Quick with { Time = time, InputSettlingTime = TimeSpan.FromSeconds(2) } };
        var session = await rig.ConnectAsync();
        session.SendKey(new(HidKey.A, KeyPhase.Down, "a"));
        session.SendKey(new(HidKey.A, KeyPhase.Up, null));
        session.SendPointer(new(10, 20), PointerButtons.Left, 1);
        rig.Mac.ChangeScreens([new(78, new(0, 0, 32, 24), IsMain: true)]);
        await Until("nové rozložení", () => session.Layout.Generation == 2);
        // Tlačítko se pořád drží: pohyb nesmí na novém místě kliknout.
        session.SendPointer(new(5, 6), PointerButtons.Left, 2);
        time.Advance(2.1);
        session.SendPointer(new(5, 6), 0, 2);
        session.SendPointer(new(5, 6), PointerButtons.Left, 2);
        Assert.Equal([Press(0x61), Release(0x61), At(5, 6), At(5, 6), At(5, 6, 1)], await InputAsync(rig, 5));
    }

    [Fact]
    public async Task EachEventCarriesTheTimeSinceTheOneBefore()
    {
        var time = new ManualTime();
        await using var rig = new SessionRig { Tuning = Quick with { Time = time } };
        var session = await rig.ConnectAsync();
        session.SendKey(new(HidKey.A, KeyPhase.Down, "a"));
        time.Advance(0.060);
        session.SendKey(new(HidKey.A, KeyPhase.Up, null));
        time.Advance(0.120);
        session.SendPointer(new(5, 6), 0, 1);
        await InputAsync(rig, 3);
        Assert.Equal([0u, 60_000, 120_000], rig.Mac.Sealed.Select(item => item.ElapsedMicroseconds));
    }

    [Fact]
    public async Task ATypedSymbolComesWithItsShiftKey()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.SendText("!");
        Assert.Equal([Press(0xffe1), Press(0x21), Release(0x21), Release(0xffe1)], await InputAsync(rig, 4));
        session.SendText(new string('x', InputPipeline.MaximumTextLength + 1));
        Assert.Equal(4, (await InputAsync(rig, 4)).Count);
    }

    // Pozice

    [Fact]
    public async Task APositionOutsideThePictureIsPressedToItsEdge()
    {
        // Displeje různě vysoké: pod menším je díra.
        await using var rig = new SessionRig { Setup = new() { Screens = [new(1, new(0, 0, 100, 60)), new(2, new(100, 0, 64, 200), IsMain: true)] } };
        var session = await rig.ConnectAsync();
        PixelPoint[] points = [new(-5, -5), new(63.9, 10.9), new(1000, 1000), new(30, 90), new(99, 150), new(double.NaN, 5)];
        foreach (var point in points) session.SendPointer(point, 0, 1);
        Assert.Equal([At(0, 0), At(63, 10), At(163, 199), At(30, 59), At(100, 150)], await InputAsync(rig, 5));
    }

    /// <summary>Ztracené puštění by nechalo tlačítko na Macu dole.</summary>
    [Fact]
    public async Task AButtonReleaseFromAnOldLayoutStillReachesTheMac()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.SendPointer(new(10, 20), PointerButtons.Left, 1);
        rig.Mac.ChangeScreens([new(77, new(0, 0, 100, 80), IsMain: true)]);
        await Until("nové rozložení", () => session.Layout.Generation == 2);
        session.SendPointer(new(11, 21), PointerButtons.Left, 1);
        session.SendPointer(new(12, 22), 0, 1);
        session.SendPointer(new(13, 23), 0, 1);
        session.SendScroll(new(13, 23), new(0, 5, false), 1);
        Assert.Equal([At(10, 20, 1), At(10, 20)], await InputAsync(rig, 2));
    }

    [Fact]
    public async Task ScrollingCountsPointsAndKeepsTheRemainder()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        // Zoubek je deset bodů; přesný posun je v pixelech, dva na bod.
        session.SendScroll(new(5, 6), new(0, 1, false), 1);
        session.SendScroll(new(5, 6), new(0, -0.25, false), 1);
        session.SendScroll(new(5, 6), new(0, -0.05, false), 1);
        for (var index = 0; index < 4; index++) session.SendScroll(new(5, 6), new(1, -3, true), 1);
        session.SendScroll(new(5, 6), new(double.NaN, double.PositiveInfinity, true), 1);
        var scrolls = (await InputAsync(rig, 7)).Cast<ScriptedMac.Scroll>().ToList();
        Assert.Equal(new(0, 10, 5, 6, false), scrolls[0]);
        Assert.Equal(new(0, -2, 5, 6, false), scrolls[1]);
        Assert.Equal((0 + 2, 10 - 3 - 6), (scrolls.Sum(scroll => scroll.DeltaX), scrolls.Sum(scroll => scroll.DeltaY)));
        Assert.All(scrolls.Skip(3), scroll => Assert.True(scroll.IsContinuous));
    }

    // Co je dole

    [Fact]
    public async Task NothingStaysHeldOnceItIsLetGoOf()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.SendKey(new(HidKey.LeftShift, KeyPhase.Down, null));
        session.SendKey(new(HidKey.A, KeyPhase.Down, "A"));
        session.SendPointer(new(7, 8), PointerButtons.Left, 1);
        session.ReleaseAll();
        session.ReleaseAll();
        session.SendKey(new(HidKey.A, KeyPhase.Up, null));
        session.SendPointer(new(7, 8), 0, 1);
        Assert.Equal(
            [Press(0xffe1), Press(0x41), At(7, 8, 1), Release(0x41), Release(0xffe1), At(7, 8), At(7, 8)],
            await InputAsync(rig, 7));
    }

    [Fact]
    public async Task HidingTheWindowLetsGoAndDropsInput()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        session.SendKey(new(HidKey.LeftShift, KeyPhase.Down, null));
        session.SetSuspended(true);
        session.SendKey(new(HidKey.A, KeyPhase.Down, "a"));
        session.SendText("x");
        session.SendPointer(new(1, 1), PointerButtons.Left, 1);
        session.SetSuspended(false);
        session.SendKey(new(HidKey.LeftControl, KeyPhase.Down, null));
        Assert.Equal([Press(0xffe1), Release(0xffe1), Press(0xffe3)], await InputAsync(rig, 3));
    }

    /// <summary>Mac v prvních vteřinách po přihlášení vstup zahazuje, a tak čeká a odejde pak v pořadí.</summary>
    [Fact]
    public async Task InputIsHeldUntilTheMacWillTakeItThenArrivesInOrder()
    {
        var time = new ManualTime();
        await using var rig = new SessionRig { Tuning = Quick with { Time = time, InputSettlingTime = TimeSpan.FromSeconds(2.6) } };
        var session = await rig.ConnectAsync();
        session.SendPointer(new(10, 20), 0, 1);
        session.SendPointer(new(10, 20), PointerButtons.Left, 1);
        session.SendKey(new(HidKey.LeftShift, KeyPhase.Down, null));
        // Puštění při schování okna nesmí předběhnout stisk, který ještě čeká.
        session.SetSuspended(true);
        session.SetSuspended(false);
        time.Advance(2.5);
        await Task.Delay(50);
        Assert.Empty(rig.Mac.Input);
        time.Advance(0.2);
        session.SendKey(new(HidKey.A, KeyPhase.Down, "a"));
        Assert.Equal([At(10, 20), At(10, 20, 1), Press(0xffe1), Release(0xffe1), At(10, 20), Press(0x61)], await InputAsync(rig, 6));
    }

    /// <summary>Pohyby na ucpaném spojení se slijí do posledního, stisk po nich a jeho místo zůstanou.</summary>
    [Fact]
    public async Task MovesOnABackedUpConnectionCollapseButClicksAreKept()
    {
        await using var rig = new SessionRig();
        var session = await rig.ConnectAsync();
        rig.Mac.StallViewer(true);
        for (var step = 0; step < 3000; step++) session.SendPointer(new(step % 60, 10), 0, 1);
        session.SendPointer(new(33, 10), PointerButtons.Left, 1);
        rig.Mac.StallViewer(false);
        await Until("stisk", () => rig.Mac.Input.Contains(At(33, 10, 1)));
        var received = rig.Mac.Input;
        Assert.InRange(received.Count, 10, 1000);
        Assert.Equal([At(2999 % 60, 10), At(33, 10, 1)], received.TakeLast(2));

        // Samotný pohyb odejde, jakmile se cesta uvolní, i když po něm nic nepřijde.
        rig.Mac.StallViewer(true);
        for (var step = 0; step < 3000; step++) session.SendPointer(new(step % 50, 11), PointerButtons.Left, 1);
        rig.Mac.StallViewer(false);
        await Until("poslední pohyb", () => rig.Mac.Input[^1].Equals(At(2999 % 50, 11, 1)));
    }

    // Pošťouchnutí kurzoru

    [Fact]
    public async Task APointerAtRestIsNudgedAPointAsideAndBack()
    {
        var time = new ManualTime();
        await using var rig = Nudging(time, 1, 2, 3);
        var session = await rig.ConnectAsync();
        session.SendPointer(new(10, 20), 0, 1);
        for (var nudge = 1; nudge <= 3; nudge++)
        {
            time.Advance(1);
            Assert.Equal(1 + 2 * nudge, (await InputAsync(rig, 1 + 2 * nudge)).Count);
        }
        Assert.Equal([At(10, 20), At(12, 20), At(10, 20)], rig.Mac.Input.Take(3));
        Assert.Null(session.Input.PendingNudge);
        time.Advance(10);
        Assert.Equal(7, (await InputAsync(rig, 7)).Count);
    }

    /// <summary>Opustit okraj a vrátit se na něj by spustilo aktivní roh nebo Dock; vstoupit na něj taky.</summary>
    [Fact]
    public async Task ANudgeNeitherLeavesNorEntersAnEdge()
    {
        await using var rig = Nudging(new ManualTime(), 10);
        var session = await rig.ConnectAsync();
        (ushort X, ushort Y)? Nudge(int x, int y)
        {
            session.SendPointer(new(x, y), 0, 1);
            return session.Input.PendingNudge?.Nudge;
        }
        Assert.Equal(((ushort)63, (ushort)22), Nudge(63, 20));
        Assert.Equal(((ushort)60, (ushort)47), Nudge(62, 47));
        Assert.Equal(((ushort)59, (ushort)47), Nudge(61, 47));
        Assert.Equal(((ushort)3, (ushort)20), Nudge(1, 20));
        Assert.Null(Nudge(63, 47));
        Assert.Null(Nudge(0, 0));

        // Displej užší, než je na pohyb potřeba: rozměry píše Mac.
        rig.Mac.ChangeScreens([new(77, new(0, 0, 1, 48), IsMain: true)]);
        await Until("úzký displej", () => session.Layout.Generation == 2);
        session.SendPointer(new(0, 20), 0, 2);
        Assert.Equal(((ushort)0, (ushort)22), session.Input.PendingNudge!.Value.Nudge);
    }

    [Fact]
    public async Task NoNudgeDuringADragAndAfterAClickOnlyOnceItCannotBecomeADoubleClick()
    {
        var time = new ManualTime();
        await using var rig = Nudging(time, 0.02);
        var session = await rig.ConnectAsync();
        session.SendPointer(new(10, 20), 0, 1);
        Assert.NotNull(session.Input.PendingNudge);
        session.SendPointer(new(10, 20), PointerButtons.Left, 1);
        session.SendPointer(new(30, 31), PointerButtons.Left, 1);
        Assert.Null(session.Input.PendingNudge);
        session.SendPointer(new(30, 31), 0, 1);
        // Ani pohyb hned po kliknutí pošťouchnutí neuspíší.
        session.SendPointer(new(32, 31), 0, 1);
        time.Advance(0.59);
        Assert.Equal(5, (await InputAsync(rig, 5)).Count);
        time.Advance(0.02);
        Assert.Equal([At(34, 31), At(32, 31)], (await InputAsync(rig, 7)).Skip(5));
    }

    [Fact]
    public async Task TypingCallsOffTheLaterNudges()
    {
        var time = new ManualTime();
        await using var rig = Nudging(time, 1, 2);
        var session = await rig.ConnectAsync();
        void Type(ushort key) { session.SendKey(new(key, KeyPhase.Down, null)); session.SendKey(new(key, KeyPhase.Up, null)); }
        session.SendPointer(new(10, 20), 0, 1);
        Assert.Equal(2, session.Input.PendingNudge!.Value.Due.Count);
        Type(HidKey.DownArrow);
        Assert.Single(session.Input.PendingNudge!.Value.Due);
        // Po prvním pošťouchnutí už psaní zruší i zbytek.
        session.SendPointer(new(12, 20), 0, 1);
        time.Advance(1);
        Type(HidKey.UpArrow);
        Assert.Null(session.Input.PendingNudge);
        // Kliknutí mohlo otevřít nabídku, kterou šipky procházejí. Puštění ⌘ po kliknutí psaní není.
        session.SendPointer(new(12, 20), PointerButtons.Left, 1);
        session.SendPointer(new(12, 20), 0, 1);
        Type(HidKey.LeftCommand);
        Assert.NotNull(session.Input.PendingNudge);
        session.SendText("a");
        Assert.Null(session.Input.PendingNudge);
    }

    [Fact]
    public async Task AHiddenCursorIsNudgedOnceItIsBack()
    {
        var time = new ManualTime();
        await using var rig = Nudging(time, 1, 2);
        var session = await rig.ConnectAsync();
        rig.Mac.SendStatus((ushort)MiscStatus.PointerHidden);
        await Until("schovaný kurzor", () => !session.Cursor.IsVisible);
        session.SendPointer(new(10, 20), 0, 1);
        time.Advance(1);
        Assert.Single(await InputAsync(rig, 1));
        Assert.Single(session.Input.PendingNudge!.Value.Due);
        rig.Mac.SendStatus((ushort)MiscStatus.PointerShown);
        await Until("kurzor zpátky", () => session.Cursor.IsVisible);
        time.Advance(1);
        Assert.Equal(3, (await InputAsync(rig, 3)).Count);
    }

    [Fact]
    public async Task TheMacsOwnMouseAScrollOrAnotherLayoutCallsOffANudge()
    {
        var time = new ManualTime();
        await using var rig = Nudging(time, 10);
        var session = await rig.ConnectAsync();
        session.SendPointer(new(10, 20), 0, 1);
        rig.Mac.SendCursorPosition(40, 30);
        await Until("pohyb na Macu", () => session.Cursor.RemotePosition is not null);
        Assert.Null(session.Input.PendingNudge);

        // Při posouvání žádné; po něm je pod kurzorem něco jiného.
        session.SendPointer(new(10, 20), PointerButtons.Left, 1);
        session.SendScroll(new(10, 20), new(0, 1, false), 1);
        Assert.Null(session.Input.PendingNudge);
        session.SendPointer(new(10, 20), 0, 1);
        session.SendScroll(new(10, 20), new(0, 1, false), 1);
        Assert.NotNull(session.Input.PendingNudge);

        // V novém rozložení kurzor není tam, kde jsme ho nechali.
        rig.Mac.ChangeScreens([new(77, new(0, 0, 100, 80), IsMain: true)]);
        await Until("nové rozložení", () => session.Layout.Generation == 2);
        session.SendScroll(new(10, 20), new(0, 1, false), 2);
        Assert.Null(session.Input.PendingNudge);
        var count = rig.Mac.Input.Count;
        time.Advance(12);
        Assert.Equal(6, (await InputAsync(rig, count)).Count);
    }

    /// <summary>Pošťouchnutí jde až za pohybem, který na ucpaném spojení čeká, jinak by tvar po něm nepřišel nikdy.</summary>
    [Fact]
    public async Task ANudgeWaitsForABackedUpConnection()
    {
        await using var rig = Nudging(TimeProvider.System, 0.02);
        var session = await rig.ConnectAsync();
        rig.Mac.StallViewer(true);
        for (var step = 0; step < 3000; step++) session.SendPointer(new(10 + step % 40, 20), 0, 1);
        await Task.Delay(100);
        rig.Mac.StallViewer(false);
        var last = 10 + 2999 % 40;
        await Until("pošťouchnutí", () => rig.Mac.Input.TakeLast(3).SequenceEqual([At(last, 20), At(last + 2, 20), At(last, 20)]));
    }

    [Fact]
    public async Task ANudgeGoesAfterInputStillHeld()
    {
        var time = new ManualTime();
        await using var rig = new SessionRig { Tuning = Quick with { Time = time, InputSettlingTime = TimeSpan.FromSeconds(5), PointerNudgeDelays = Delays(1) } };
        var session = await rig.ConnectAsync();
        session.SendPointer(new(10, 20), 0, 1);
        session.SendKey(new(HidKey.LeftShift, KeyPhase.Down, null));
        time.Advance(2);
        time.Advance(4);
        Assert.Equal([At(10, 20), Press(0xffe1), At(12, 20), At(10, 20)], await InputAsync(rig, 4));
    }
}
