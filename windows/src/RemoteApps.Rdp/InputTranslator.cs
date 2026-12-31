using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp;

/// <summary>Jeden krok vstupu pro Windows.</summary>
internal abstract record RdpInput
{
    private RdpInput() { }

    public sealed record Key(Scancode Code, bool IsDown) : RdpInput;
    /// <summary>Stisk i puštění najednou, jak to dělá sama klávesnice.</summary>
    public sealed record Pause : RdpInput;
    /// <param name="Unit">Jednotka UTF-16, kterou Windows vloží jako znak bez ohledu na rozložení klávesnice.</param>
    public sealed record Unicode(char Unit, bool IsDown) : RdpInput
    {
        // Znak může být kus hesla.
        public override string ToString() => "Unicode(…)";
    }
    public sealed record Mouse(ushort Flags, short Wheel, ushort X, ushort Y) : RdpInput;
}

/// <summary>
/// Převádí vstup na události RDP a pamatuje si, co je na druhé straně stisknuté. Klávesy jdou podle pozice: na obou
/// stranách jsou Windows, takže znaky, mrtvé klávesy i AltGr složí vzdálené rozložení. Jako znaky se posílá jen text.
/// </summary>
internal sealed class InputTranslator
{
    private const ushort MoveFlag = 0x0800, DownFlag = 0x8000, VerticalWheel = 0x0200, HorizontalWheel = 0x0400;
    private static readonly (PointerButtons Button, ushort Flag)[] Buttons =
        [(PointerButtons.Left, 0x1000), (PointerButtons.Right, 0x2000), (PointerButtons.Middle, 0x4000)];

    /// <summary>Držené klávesy v pořadí stisku.</summary>
    private readonly List<(ushort Usage, Scancode Code)> _pressed = [];
    /// <summary>Naposledy se stiskl Alt nebo klávesa Windows. Puštění bez další klávesy by otevřelo nabídku.</summary>
    private bool _isMenuKeyAlone;
    private PointerButtons _buttons;
    private (ushort X, ushort Y)? _position;
    private (double X, double Y) _wheel;

    /// <summary>Měřítko vzdálené plochy; podle něj se přepočítává posun touchpadem.</summary>
    public double Scale { get; set; } = 1;

    // Klávesnice

    public IReadOnlyList<RdpInput> Key(KeyInput key)
    {
        if (key.Usage == KeyUsage.Pause) return key.Phase == KeyPhase.Down ? PressPause() : [];
        var held = _pressed.FindIndex(press => press.Usage == key.Usage);
        if (key.Phase == KeyPhase.Up) return held < 0 ? [] : Release(held);
        if (held >= 0) return key.Phase == KeyPhase.Repeat && !IsModifier(key.Usage) ? [new RdpInput.Key(_pressed[held].Code, true)] : [];
        if (key.Phase == KeyPhase.Repeat || Scancode.From(key.Usage) is not { } code) return [];
        _isMenuKeyAlone = key.Usage is KeyUsage.LeftOption or KeyUsage.RightOption or KeyUsage.LeftCommand or KeyUsage.RightCommand;
        var isShared = IsHeld(code);
        _pressed.Add((key.Usage, code));
        return isShared ? [] : [new RdpInput.Key(code, true)];
    }

    /// <summary>Klávesnice s Ctrl místo Pause hlásí Break, který přerušuje programy.</summary>
    private RdpInput[] PressPause()
    {
        _isMenuKeyAlone = false;
        return _pressed.Exists(press => press.Usage is KeyUsage.LeftControl or KeyUsage.RightControl)
            ? [new RdpInput.Key(Scancode.ControlPause, true), new RdpInput.Key(Scancode.ControlPause, false)]
            : [new RdpInput.Pause()];
    }

    /// <summary>Znovu stiskne, co se drží, po události, při které Windows všechny klávesy pustily.</summary>
    public IReadOnlyList<RdpInput> PressHeldAgain() =>
        [.. _pressed.Select(press => press.Code).Distinct().Select(code => new RdpInput.Key(code, true))];

    public static IReadOnlyList<RdpInput> Text(string text)
    {
        List<RdpInput> steps = [];
        foreach (var unit in text.ReplaceLineEndings("\n"))
        {
            if (unit is '\n' or '\t')
            {
                var code = unit == '\n' ? Scancode.Enter : Scancode.Tab;
                steps.AddRange([new RdpInput.Key(code, true), new RdpInput.Key(code, false)]);
            }
            else
            {
                steps.AddRange([new RdpInput.Unicode(unit, true), new RdpInput.Unicode(unit, false)]);
            }
        }
        return steps;
    }

    // Dvě klávesy mohou mít týž kód (# a \): stiskne se s první a pustí s poslední.
    private bool IsHeld(Scancode code) => _pressed.Exists(press => press.Code == code);

    private IReadOnlyList<RdpInput> Release(int index)
    {
        var code = _pressed[index].Code;
        _pressed.RemoveAt(index);
        return IsHeld(code) ? [] : [new RdpInput.Key(code, false)];
    }

    private static bool IsModifier(ushort usage) => usage is >= KeyUsage.LeftControl and <= KeyUsage.RightCommand;

    // Myš

    public IReadOnlyList<RdpInput> Pointer(PixelPoint position, PointerButtons buttons)
    {
        var steps = Move(position);
        SetButtons(buttons, steps);
        return steps;
    }

    /// <summary>Jeden zub kolečka je 120 jednotek. Touchpad posouvá obsah o skutečnou vzdálenost, zhruba 50 bodů na zub;
    /// drobné kroky se sčítají, protože některé programy malé hodnoty zahazují.</summary>
    public IReadOnlyList<RdpInput> Scroll(PixelPoint position, ScrollInput scroll)
    {
        if (!double.IsFinite(scroll.DeltaX) || !double.IsFinite(scroll.DeltaY)) return [];
        var steps = Move(position);
        var units = scroll.IsPrecise ? 120 / (50 * Scale) : 120;
        // Kladné DeltaX posouvá obsah doprava, kladné vodorovné kolečko naopak.
        _wheel = (Turn(HorizontalWheel, _wheel.X - scroll.DeltaX * units, steps), Turn(VerticalWheel, _wheel.Y + scroll.DeltaY * units, steps));
        return steps;
    }

    private double Turn(ushort flag, double units, List<RdpInput> steps)
    {
        var remaining = Math.Clamp(units, -1200, 1200);
        while (Math.Abs(remaining) >= 30 && _position is var (x, y))
        {
            var step = (short)Math.Clamp(remaining, -240, 240);
            steps.Add(new RdpInput.Mouse(flag, step, x, y));
            remaining -= step;
            _isMenuKeyAlone = false;
        }
        return remaining;
    }

    private List<RdpInput> Move(PixelPoint point)
    {
        var next = (Coordinate(point.X), Coordinate(point.Y));
        if (_position == next) return [];
        _position = next;
        return [new RdpInput.Mouse(MoveFlag, 0, next.Item1, next.Item2)];

        static ushort Coordinate(double value) => double.IsNaN(value) ? (ushort)0 : (ushort)Math.Clamp(value, 0, ushort.MaxValue);
    }

    private void SetButtons(PointerButtons next, List<RdpInput> steps)
    {
        if (_position is not var (x, y)) return;
        foreach (var (button, flag) in Buttons)
            if ((_buttons & ~next & button) != 0) steps.Add(new RdpInput.Mouse(flag, 0, x, y));
        foreach (var (button, flag) in Buttons)
        {
            if ((next & ~_buttons & button) == 0) continue;
            steps.Add(new RdpInput.Mouse((ushort)(flag | DownFlag), 0, x, y));
            _isMenuKeyAlone = false;
        }
        _buttons = next;
    }

    /// <summary>Pustí všechno, nejdřív obyčejné klávesy, pak modifikátory.</summary>
    public IReadOnlyList<RdpInput> ReleaseAll()
    {
        List<RdpInput> steps = [];
        SetButtons(PointerButtons.None, steps);
        // Ctrl před puštěním Altu nebo klávesy Windows zabrání otevření nabídky.
        if (_isMenuKeyAlone && _pressed.Count > 0 && !IsHeld(Scancode.Control))
            steps.AddRange([new RdpInput.Key(Scancode.Control, true), new RdpInput.Key(Scancode.Control, false)]);
        while (_pressed.Count > 0)
            steps.AddRange(Release(_pressed.FindLastIndex(press => !IsModifier(press.Usage)) is var plain and >= 0 ? plain : _pressed.Count - 1));
        _wheel = default;
        return steps;
    }
}
