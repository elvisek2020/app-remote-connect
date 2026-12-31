// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/ARDSessionCore.swift), upraveno pro RemoteApps.

using Rfb.Core.Crypto;
using Rfb.Core.Desktop;
using Rfb.Core.Keyboard;
using Rfb.Core.Protocol;

namespace Rfb.Core.Session;

/// <summary>Kde displej leží v obrazu a jak se z pixelů obrazu dostat na souřadnice, které Mac čeká.</summary>
/// <param name="Scale">Pixely obrazu na bod.</param>
/// <param name="ServerScale">Zmenšení na straně Macu; pozice myši čte v nezmenšených pixelech.</param>
internal readonly record struct DisplayPlacement(PixelRect Frame, double Scale, double ServerScale);

/// <summary>
/// Klávesy, myš a kurzor jedné relace. Pamatuje si, co je na Macu dole, drží vstup, dokud ho Mac nepřijímá, a na ucpaném
/// spojení slučuje pohyby myši. Jde volat z libovolného vlákna; odesílá uvnitř zámku, aby se zprávy nepředběhly.
/// </summary>
internal sealed class InputPipeline
{
    /// <summary>Od kolika neodeslaných bajtů se pohyby slučují: pár stovek pohybů, tedy zlomek sekundy.</summary>
    public const int BacklogLimit = 16 << 10;
    /// <summary>Delší text se nepíše: je to na klávesy moc a patří do schránky.</summary>
    public const int MaximumTextLength = 100_000;
    private const int PointsPerNotch = 10;
    private static readonly TimeSpan BusyNudgeDelay = TimeSpan.FromMilliseconds(150);

    private readonly record struct WirePoint(ushort X, ushort Y);

    /// <summary>Kurzor v klidu bez stisknutého tlačítka, dokud ho čeká pošťouchnutí.</summary>
    /// <param name="FollowsClick">Kliknutí těsně předtím mohlo otevřít nabídku.</param>
    private sealed record RestingPointer(WirePoint At, WirePoint Nudge, int Generation, IReadOnlyList<TimeSpan> Due, bool WasNudged, bool FollowsClick);

    private readonly Outbound _outbound;
    private readonly InputCipher? _cipher;
    private readonly SessionTuning _tuning;
    private readonly MacKeyboard _keyboard;
    private readonly long _started;
    private readonly ITimer _holdTimer;
    private readonly ITimer _nudgeTimer;
    private readonly Lock _lock = new();

    private bool _isEnded;
    private bool _isSuspended;
    private int _generation;
    private IReadOnlyList<DisplayPlacement> _placements = [];
    private volatile CursorState _cursor = new(null, true);

    private PointerButtons _buttons;
    private WirePoint _lastPointer;
    /// <summary>Rozložení, ke kterému <see cref="_lastPointer"/> patří; null, dokud žádná pozice není.</summary>
    private int? _lastPointerGeneration;
    private TimeSpan? _lastRelease;
    private TimeSpan? _lastInputAt;
    private (double X, double Y) _scrollRemainder;

    private RestingPointer? _resting;
    /// <summary>Kdy se časovač pošťouchnutí ozve; null, když neběží.</summary>
    private TimeSpan? _nudgeWake;

    /// <summary>Vstup, který čeká, až ho Mac začne přijímat.</summary>
    private readonly List<(byte[] Message, bool IsKey)> _held = [];
    /// <summary>Tlačítka, jejichž stisk se zahodil se starým rozložením; do puštění se nepočítají.</summary>
    private PointerButtons _ignoredButtons;
    /// <summary>Poslední pohyb, který čeká na uvolnění ucpaného spojení.</summary>
    private byte[]? _pendingMove;

    public InputPipeline(Outbound outbound, InputCipher? cipher, SessionTuning tuning)
    {
        _outbound = outbound;
        _cipher = cipher;
        _tuning = tuning;
        _keyboard = new(sendsKeyCodes: cipher is not null);
        _started = tuning.Time.GetTimestamp();
        _nudgeTimer = tuning.Time.CreateTimer(_ => NudgeIfDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _holdTimer = tuning.Time.CreateTimer(_ => FlushHeld(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _holdTimer.Change(Whole(tuning.InputSettlingTime), Timeout.InfiniteTimeSpan);
        outbound.Written = FlushMove;
    }

    /// <summary>Čas od začátku relace.</summary>
    private TimeSpan Now => _tuning.Time.GetElapsedTime(_started);
    private bool IsHolding => Now < _tuning.InputSettlingTime;
    /// <summary>Časovače počítají v celých milisekundách; zaokrouhlení dolů by je budilo naprázdno.</summary>
    private static TimeSpan Whole(TimeSpan delay) => TimeSpan.FromMilliseconds(Math.Max(0, Math.Ceiling(delay.TotalMilliseconds)));

    public CursorState Cursor => _cursor;

    // Co hlásí Mac

    /// <summary>Od teď platí jen vstup pro tohle rozložení.</summary>
    public void SetLayout(int generation, IReadOnlyList<DisplayPlacement> placements)
    {
        lock (_lock)
        {
            if (_generation != generation)
            {
                // Pozice v nich platily pro staré rozložení a v novém by kliknutí skončilo jinde.
                _pendingMove = null;
                if (_held.RemoveAll(held => !held.IsKey) > 0) (_ignoredButtons, _buttons) = (_buttons, 0);
            }
            (_generation, _placements) = (generation, placements);
        }
    }

    public CursorState SetCursorImage(CursorImage image) { lock (_lock) return _cursor = _cursor with { Image = image }; }

    public CursorState SetCursorVisible(bool isVisible) { lock (_lock) return _cursor = _cursor with { IsVisible = isVisible }; }

    /// <summary>Kurzor na Macu posunul někdo jiný. Null, když je to jen ozvěna našeho pohybu.</summary>
    public CursorState? MovedByMac(ushort x, ushort y)
    {
        lock (_lock)
        {
            var at = new WirePoint(x, y);
            if (at == _lastPointer) return null;
            _lastPointer = at;
            _lastPointerGeneration = _generation;
            _resting = null;
            var scale = _placements.Count > 0 ? _placements[0].ServerScale : 1;
            return _cursor = _cursor with { RemotePosition = new(x * scale, y * scale) };
        }
    }

    /// <summary>Vrací true, když se změnilo, jestli Mac chrání psaní hesla.</summary>
    public bool KeyboardChanged(string inputSourceId, bool isSecureInputActive)
    {
        lock (_lock)
        {
            var before = _keyboard.IsSecureInputActive;
            _keyboard.SourceChanged(inputSourceId, isSecureInputActive);
            return before != isSecureInputActive;
        }
    }

    // Vstup

    public void Pointer(PixelPoint position, PointerButtons buttons, int generation)
    {
        lock (_lock)
        {
            if (_isEnded || _isSuspended) return;
            _ignoredButtons &= buttons;
            buttons &= ~_ignoredButtons;
            if (generation != _generation || Locate(position) is not var (at, display))
            {
                // Pozice ve starém rozložení nic neznamená, ale stisk a puštění ano: ztracené puštění by nechalo tlačítko
                // na Macu dole. Platí tam, kde kurzor byl naposledy.
                if (buttons == _buttons) return;
                _buttons = buttons;
                _resting = null;
                Deliver(PointerMessage(buttons, _lastPointer));
                return;
            }
            var moved = at != _lastPointer;
            var isRelease = _buttons != 0 && buttons == 0;
            var isMove = buttons == _buttons;
            _lastPointer = at;
            _lastPointerGeneration = generation;
            _buttons = buttons;
            if (_cursor.RemotePosition is not null) _cursor = _cursor with { RemotePosition = null };
            Deliver(PointerMessage(buttons, at), isMove);
            if (buttons != 0)
            {
                _resting = null;
            }
            else if (moved || isRelease)
            {
                // Kliknutí, které právě skončilo, může být první ze dvou, i když se po něm myš kousek pohne.
                if (isRelease) _lastRelease = Now;
                Rest(display);
            }
        }
    }

    public void Scroll(PixelPoint position, ScrollInput scroll, int generation)
    {
        lock (_lock)
        {
            if (_isEnded || _isSuspended) return;
            // Pohyb uprostřed posouvání by programy na Macu braly jako jeho konec.
            _resting = null;
            if (generation != _generation || Locate(position) is not var (at, display)) return;
            // Mac posouvá o vzdálenost v bodech.
            var unit = scroll.IsPrecise ? 1 / display.Scale : PointsPerNotch;
            double x = scroll.DeltaX * unit + _scrollRemainder.X, y = scroll.DeltaY * unit + _scrollRemainder.Y;
            if (!double.IsFinite(x) || !double.IsFinite(y)) return;
            double wholeX = Math.Truncate(x), wholeY = Math.Truncate(y);
            _scrollRemainder = (x - wholeX, y - wholeY);
            if (wholeX != 0 || wholeY != 0) Deliver(ClientMessage.Scroll(Clamped(wholeX), Clamped(wholeY), at.X, at.Y, scroll.IsPrecise));
            // Pod kurzorem je teď něco jiného.
            if (_buttons == 0) Rest(display);
        }
    }

    public void Key(KeyInput key)
    {
        lock (_lock)
        {
            if (_isEnded || _isSuspended) return;
            // Modifikátor patří ke kliknutí a pouští se hned po něm; psaní to není.
            if (key.Phase != KeyPhase.Up && HidKey.Modifier(key.Usage) == KeyModifiers.None) CallOffLaterNudges();
            if (_keyboard.Send(key) is { } stroke) Deliver(KeyMessage(stroke), isKey: true);
        }
    }

    /// <summary>False, když je text na psaní po klávesách příliš dlouhý; nepošle se z něj nic.</summary>
    public bool Text(string text)
    {
        if (text.Length > MaximumTextLength) return false;
        lock (_lock)
        {
            if (_isEnded || _isSuspended) return true;
            CallOffLaterNudges();
            foreach (var stroke in _keyboard.Type(text)) Deliver(KeyMessage(stroke), isKey: true);
        }
        return true;
    }

    public void ReleaseAll()
    {
        lock (_lock)
        {
            if (!_isEnded) DeliverReleases();
        }
    }

    /// <summary>Dokud je okno schované, vstup se zahazuje a na Macu nezůstane nic stisknuté.</summary>
    public void SetSuspended(bool suspended)
    {
        lock (_lock)
        {
            if (_isEnded || _isSuspended == suspended) return;
            if (suspended) DeliverReleases();
            _isSuspended = suspended;
        }
    }

    /// <summary>Pustí, co je dole, a dál už nic nepošle. Ať relace skončila jakkoli, spojení to ještě může donést.</summary>
    public void End()
    {
        lock (_lock)
        {
            if (_isEnded) return;
            _held.Clear();
            _pendingMove = null;
            foreach (var (message, _) in Releases()) _outbound.Send(message);
            _isEnded = true;
            _cipher?.Dispose();
        }
        _outbound.Written = null;
        _holdTimer.Dispose();
        _nudgeTimer.Dispose();
    }

    private void DeliverReleases()
    {
        foreach (var (message, isKey) in Releases()) Deliver(message, isKey: isKey);
    }

    private List<(byte[] Message, bool IsKey)> Releases()
    {
        _resting = null;
        List<(byte[], bool)> messages = [.. _keyboard.ReleaseAll().Select(stroke => (KeyMessage(stroke), true))];
        if (_buttons != 0)
        {
            _buttons = 0;
            messages.Add((PointerMessage(0, _lastPointer), false));
        }
        return messages;
    }

    // Zprávy

    /// <summary>Mikrosekundy od předchozí klávesy nebo myši; Mac podle nich pozná dvojklik.</summary>
    private uint ElapsedMicroseconds()
    {
        var now = Now;
        var elapsed = _lastInputAt is { } last ? now - last : TimeSpan.Zero;
        _lastInputAt = now;
        return (uint)Math.Clamp(elapsed.Ticks / TimeSpan.TicksPerMicrosecond, 0, uint.MaxValue);
    }

    private byte[] KeyMessage(KeyStroke stroke) =>
        _cipher?.Message(stroke.Flags, stroke.Block(ElapsedMicroseconds())) ?? ClientMessage.KeyEvent(stroke.Keysym, stroke.IsDown);

    private byte[] PointerMessage(PointerButtons buttons, WirePoint at)
    {
        var mask = ClientMessage.ButtonMask(buttons);
        return _cipher?.Message(EncryptedInput.PlainFlags, EncryptedInput.PointerBlock(mask, at.X, at.Y, ElapsedMicroseconds()))
            ?? ClientMessage.PointerEvent(mask, at.X, at.Y);
    }

    private static int Clamped(double value) => (int)Math.Clamp(value, int.MinValue, int.MaxValue);

    // Odesílání. Volá se jen pod zámkem.

    /// <summary>
    /// Pohyb na ucpaném spojení nahradí předchozí, který ještě neodešel: Mac by jinak po uvolnění přehrál celou starou
    /// dráhu. Stisky, puštění a klávesy se nezahazují nikdy a čekající pohyb jde před nimi.
    /// </summary>
    private void Deliver(byte[] message, bool isMove = false, bool isKey = false)
    {
        if (IsHolding)
        {
            _held.Add((message, isKey));
            return;
        }
        if (isMove && _outbound.QueuedBytes >= BacklogLimit)
        {
            _pendingMove = message;
            return;
        }
        SendHeld();
        SendPendingMove();
        _outbound.Send(message);
    }

    private void SendHeld()
    {
        foreach (var (message, _) in _held) _outbound.Send(message);
        _held.Clear();
    }

    private void SendPendingMove()
    {
        if (_pendingMove is not { } move) return;
        _pendingMove = null;
        _outbound.Send(move);
    }

    private void FlushHeld()
    {
        lock (_lock)
        {
            if (_isEnded) return;
            // Časovač se smí ozvat o chlup dřív.
            if (IsHolding) _holdTimer.Change(Whole(_tuning.InputSettlingTime - Now), Timeout.InfiniteTimeSpan);
            else SendHeld();
        }
    }

    /// <summary>Po každém zápisu: když se fronta uvolnila, odejde pohyb, který na ni čekal.</summary>
    private void FlushMove()
    {
        lock (_lock)
        {
            if (_isEnded || _pendingMove is null || _outbound.QueuedBytes >= BacklogLimit) return;
            SendHeld();
            SendPendingMove();
        }
    }

    // Pozice

    /// <summary>Displej pod bodem; mimo všechny ten nejbližší. Bod se přitiskne na jeho okraj.</summary>
    private (WirePoint At, DisplayPlacement Display)? Locate(PixelPoint position)
    {
        if (_placements.Count == 0) return null;
        var best = (Distance: double.PositiveInfinity, Point: position, Display: _placements[0]);
        foreach (var display in _placements)
        {
            var frame = display.Frame;
            var inside = new PixelPoint(Math.Clamp(position.X, frame.X, frame.MaxX - 1), Math.Clamp(position.Y, frame.Y, frame.MaxY - 1));
            // Zlomek za posledním pixelem k displeji ještě patří.
            var distance = frame.Contains(position) ? 0 : Math.Pow(position.X - inside.X, 2) + Math.Pow(position.Y - inside.Y, 2);
            if (distance < best.Distance) best = (distance, inside, display);
        }
        if (double.IsPositiveInfinity(best.Distance)) return null;
        return (new(Wire(best.Point.X, best.Display), Wire(best.Point.Y, best.Display)), best.Display);
    }

    private static ushort Wire(double value, DisplayPlacement display) => (ushort)Math.Clamp(Math.Floor(value / display.ServerScale), 0, ushort.MaxValue);

    // Pošťouchnutí stojícího kurzoru

    /// <summary>
    /// Mac hledá nový tvar kurzoru, jen když vidí pohyb, a každý pohyb vidí dřív, než na něj program pod kurzorem
    /// zareaguje. Kliknutí, posun nebo načtená stránka tvar změní bez pohybu. Bez dalšího pohybu bychom dál kreslili ten
    /// starý, proto se kurzor po chvíli klidu posune o bod a hned zpátky.
    /// </summary>
    private void Rest(DisplayPlacement display)
    {
        _resting = null;
        // Při změně displejů si Mac kurzor přesune sám, takže není tam, kde jsme ho nechali.
        if (_tuning.PointerNudgeDelays.Count == 0 || _lastPointerGeneration != _generation || NudgeFrom(_lastPointer, display) is not { } nudge) return;
        var now = Now;
        var earliest = _lastRelease is { } release ? release + _tuning.PointerNudgeDelayAfterClick : now;
        IReadOnlyList<TimeSpan> due = [.. _tuning.PointerNudgeDelays.Select(delay => now + delay > earliest ? now + delay : earliest)];
        _resting = new(_lastPointer, nudge, _generation, due, WasNudged: false, FollowsClick: earliest > now);
        ScheduleNudge(due[0]);
    }

    /// <summary>Pohyb dlouho po posledním, nebo po kliknutí, které mohlo otevřít nabídku, by klávesám vzal výběr v ní.
    /// První po pohybu patří ještě k němu.</summary>
    private void CallOffLaterNudges()
    {
        if (_resting is { } rest) _resting = rest.WasNudged || rest.FollowsClick ? null : rest with { Due = [rest.Due[0]] };
    }

    /// <summary>Časovač, který se ozve dřív, si nový čas najde sám; na každý pohyb myši se tak nepřestavuje.</summary>
    private void ScheduleNudge(TimeSpan at)
    {
        if (_nudgeWake is { } wake && wake <= at) return;
        _nudgeWake = at;
        _nudgeTimer.Change(Whole(at - Now), Timeout.InfiniteTimeSpan);
    }

    private void NudgeIfDue()
    {
        lock (_lock)
        {
            _nudgeWake = null;
            if (_isEnded) return;
            if (NextNudge() is { } next) ScheduleNudge(next);
            else _resting = null;
        }
    }

    /// <summary>Pošťouchne, je-li čas. Vrací, kdy se podívat znovu.</summary>
    private TimeSpan? NextNudge()
    {
        if (_resting is not { } rest) return null;
        var now = Now;
        if (rest.Due[0] > now) return rest.Due[0];
        // Na ucpaném spojení čeká pohyb; pošťouchnutí má jít až za ním.
        if (_pendingMove is not null || _outbound.QueuedBytes >= BacklogLimit) return now + BusyNudgeDelay;
        if (_isSuspended || _buttons != 0 || rest.Generation != _generation || rest.At != _lastPointer) return null;
        // Kurzor, který Mac při psaní schoval, by pohyb vrátil. Možná se už vrací sám; to pozná další pošťouchnutí.
        if (_cursor.IsVisible)
        {
            Deliver(PointerMessage(0, rest.Nudge));
            Deliver(PointerMessage(0, rest.At));
        }
        IReadOnlyList<TimeSpan> due = [.. rest.Due.Where(time => time > now)];
        if (due.Count == 0) return null;
        _resting = rest with { Due = due, WasNudged = true };
        return due[0];
    }

    /// <summary>O bod vedle v ose, na které kurzor není na okraji displeje, a ne na okraj: nesmí tím aktivní roh ani Dock
    /// opustit, ani do nich vstoupit. Null, když takové místo není.</summary>
    private static WirePoint? NudgeFrom(WirePoint at, DisplayPlacement display)
    {
        var point = Math.Max(1, (int)Math.Round(display.Scale / display.ServerScale, MidpointRounding.AwayFromZero));
        if (Step(at.X, display.Frame.X, display.Frame.Width) is { } x) return at with { X = x };
        if (Step(at.Y, display.Frame.Y, display.Frame.Height) is { } y) return at with { Y = y };
        return null;

        ushort? Step(int value, int origin, int length)
        {
            // Okraje na drátě. Rozměry píše Mac, displej tedy může být na pohyb moc úzký.
            int first = (int)Math.Floor(origin / display.ServerScale), last = (int)Math.Floor((origin + length - 1) / display.ServerScale);
            if (!IsInside(value)) return null;
            return IsInside(value + point) ? (ushort)(value + point) : IsInside(value - point) ? (ushort)(value - point) : null;
            bool IsInside(int candidate) => candidate > first && candidate < last && candidate is >= 0 and <= ushort.MaxValue;
        }
    }

    // Pro testy

    internal (IReadOnlyList<TimeSpan> Due, (ushort X, ushort Y) Nudge)? PendingNudge
    {
        get { lock (_lock) return _resting is { } rest ? (rest.Due, (rest.Nudge.X, rest.Nudge.Y)) : null; }
    }
}
