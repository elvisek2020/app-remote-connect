using Rfb.Core.Desktop;

namespace RemoteApps.Kit;

public enum KeyMapping
{
    /// <summary>Levý Ctrl = ⌘, pravý Ctrl a klávesa Windows = ⌃. Ctrl+C je ⌘C.</summary>
    Shortcuts,
    /// <summary>Ctrl = ⌃, klávesa Windows = ⌘. Pro práci v terminálu.</summary>
    Swapped,
}

/// <summary>Událost z klávesnicového háčku (`KBDLLHOOKSTRUCT`).</summary>
/// <param name="ScanCode">Celé pole `scanCode`, nejen spodní bajt: bit 0x200 prozradí klávesy, které si Windows
/// vymyslely. Když je nula (některé programy), doplň ho přes `MapVirtualKeyEx`.</param>
/// <param name="IsExtended">`LLKHF_EXTENDED`</param>
/// <param name="IsInjected">`LLKHF_INJECTED`</param>
public readonly record struct WindowsKeyEvent(ushort ScanCode, bool IsExtended, ushort VirtualKey, bool IsDown, bool IsInjected = false);

/// <summary>Dotaz, co klávesa píše. Stav modifikátorů je potřeba vzít odsud, protože o spolknutých klávesách
/// Windows nevědí; jen Caps Lock platí podle `GetKeyState`.</summary>
/// <param name="AltGr">Pro `ToUnicodeEx` znamená stisknutý Ctrl i Alt.</param>
/// <param name="IsShortcut">Drží se ⌘ nebo ⌃: dotaz nesmí změnit rozepsanou mrtvou klávesu (příznak 4).</param>
public readonly record struct KeyTextQuery(ushort ScanCode, bool IsExtended, ushort VirtualKey, bool Shift, bool AltGr, bool IsShortcut);

/// <param name="IsDead">Klávesa sama nic nenapsala a čeká na písmeno (háček, čárka).</param>
public readonly record struct KeyText(string? Characters, bool IsDead = false);

/// <summary>Po mrtvé klávese vrací další dotaz složený znak, jako `ToUnicodeEx`.</summary>
public delegate KeyText KeyTextSource(KeyTextQuery query);

/// <summary>Zkratky, které zůstávají v okně relace: Ctrl+Alt+Enter a Ctrl+Alt+Home.</summary>
public enum LocalCommand { None, ToggleFullScreen, FocusToolbar }

/// <param name="Swallow">Háček má událost spolknout, aby na ni nereagovaly Windows.</param>
/// <param name="Text">Text k odeslání po klávesách: složený znak, emoji.</param>
/// <param name="ChangesLocks">Pustil se Caps, Num nebo Scroll Lock, takže se má jeho stav poslat vzdáleným Windows.</param>
public readonly record struct KeyboardResult(
    bool Swallow, IReadOnlyList<KeyInput> Keys, string? Text = null, LocalCommand Command = LocalCommand.None, bool ChangesLocks = false)
{
    /// <summary>Klávesa patří Windows.</summary>
    public static KeyboardResult NotOurs => new(false, []);
    internal static KeyboardResult Ignored => new(true, []);
}

/// <summary>
/// Převádí klávesy z Windows na klávesy vzdáleného počítače a rozhoduje, které si relace vezme. Každý stisk si pamatuje, co se za
/// něj odeslalo, takže uvolnění sedí i po změně mapování. Volá se jen z jednoho vlákna.
/// </summary>
public sealed class KeyboardMapper(KeyTextSource? text = null)
{
    // Fyzická klávesa je skenovací kód, u rozšířených s bitem 0x100.
    private const ushort LeftCtrl = 0x1D, RightCtrl = 0x11D, LeftAlt = 0x38, AltGr = 0x138;
    private const ushort LeftShift = 0x2A, RightShift = 0x36, LeftWindows = 0x15B, RightWindows = 0x15C;
    private const ushort SimulatedBit = 0x200;
    private const ushort VkClear = 0x0C, VkCapsLock = 0x14, VkHome = 0x24, VkDelete = 0x2E, VkNumLock = 0x90, VkScrollLock = 0x91, VkPacket = 0xE7;

    private sealed class Press
    {
        public required ushort Key { get; init; }
        /// <summary>Co se drží na Macu; 0, když se za klávesu nic neposlalo.</summary>
        public ushort Sent { get; set; }
        /// <summary>Co znamenala při stisku; liší se od <see cref="Sent"/>, když ji Tab dočasně změnil.</summary>
        public ushort Original { get; init; }
        public string? Characters { get; init; }
        public bool IsAltGrUnused { get; init; }
        /// <summary>Stisk šel do Windows, takže tam musí i uvolnění.</summary>
        public bool IsForeign { get; init; }
        public bool IsModifier => Key is LeftCtrl or RightCtrl or LeftAlt or AltGr or LeftShift or RightShift or LeftWindows or RightWindows;
    }

    /// <summary>V pořadí stisku.</summary>
    private readonly List<Press> _presses = [];
    /// <summary>Klávesy držené už při získání fokusu; dokud se nepustí, patří Windows.</summary>
    private readonly HashSet<ushort> _foreignKeys = [];
    /// <summary>Jen naposledy stisknutou klávesu může klávesnice opakovat.</summary>
    private ushort? _lastDown;
    private bool _isComposing;
    private char _highSurrogate;

    /// <summary>Platí pro další stisky; co se už drží, se pustí tak, jak se stisklo.</summary>
    public KeyMapping Mapping { get; set; }

    /// <summary>Na druhé straně jsou Windows: každá klávesa jde sama za sebe a znaky, mrtvé klávesy i AltGr si složí
    /// vzdálené rozložení. <see cref="Mapping"/> se nepoužije.</summary>
    public bool IsRemoteWindows { get; init; }

    public KeyboardResult Handle(WindowsKeyEvent key)
    {
        if (key.VirtualKey == VkPacket) return Packet(key);
        if ((key.ScanCode & SimulatedBit) != 0) return Simulated(key);
        if (_foreignKeys.Contains(key.VirtualKey))
        {
            if (!key.IsDown) _foreignKeys.Remove(key.VirtualKey);
            return KeyboardResult.NotOurs;
        }
        var physical = Physical(key.ScanCode, key.IsExtended);
        if (key.VirtualKey is VkCapsLock or VkNumLock or VkScrollLock) return LockKey(key, physical);
        return key.IsDown ? Down(key, physical) : Up(physical);
    }

    /// <summary>Pustí všechno, nejdřív obyčejné klávesy, pak modifikátory. Volat při každé ztrátě fokusu.</summary>
    public IReadOnlyList<KeyInput> ReleaseAll()
    {
        List<KeyInput> output = [];
        foreach (var press in _presses.AsEnumerable().Reverse().OrderBy(press => press.IsModifier).ToList()) Release(press, output);
        _foreignKeys.Clear();
        _lastDown = null;
        _isComposing = false;
        _highSurrogate = '\0';
        return output;
    }

    /// <summary>Okno získalo fokus. Modifikátory, které už uživatel drží, se na Macu doplní, jinak by z Ctrl+C
    /// bylo písmeno c; jejich uvolnění ale dostanou i Windows.</summary>
    /// <param name="heldKeys">Virtuální kódy držených kláves, modifikátory rozlišené na levé a pravé.</param>
    public IReadOnlyList<KeyInput> Activate(IEnumerable<ushort> heldKeys)
    {
        var output = ReleaseAll().ToList();
        var keys = heldKeys.ToHashSet();
        // S AltGr hlásí Windows i levý Ctrl, který nikdo nedrží.
        if (keys.Contains(0xA5)) keys.Remove(0xA2);
        foreach (var held in keys)
        {
            ushort modifier = held switch
            {
                0xA0 => LeftShift, 0xA1 => RightShift, 0xA2 => LeftCtrl, 0xA3 => RightCtrl,
                0xA4 => LeftAlt, 0xA5 => AltGr, 0x5B => LeftWindows, 0x5C => RightWindows,
                _ => 0,
            };
            if (modifier != 0) Add(new() { Key = modifier, Sent = ModifierUsage(modifier), Original = ModifierUsage(modifier), IsForeign = true }, output);
            // Tlačítka myši a obecné kódy Shift, Ctrl a Alt klávesy nejsou.
            else if (held is > 6 and not (0x10 or 0x11 or 0x12)) _foreignKeys.Add(held);
        }
        return output;
    }

    private KeyboardResult Down(WindowsKeyEvent key, ushort physical)
    {
        List<KeyInput> output = [];
        var isRepeat = _lastDown == physical || key.IsInjected;
        // Vložené události klávesnice neví, takže jí opakování nepřeruší.
        if (!key.IsInjected) _lastDown = physical;
        if (Find(physical) is { } held)
        {
            if (held.IsForeign) return KeyboardResult.NotOurs;
            if (held.IsModifier || (isRepeat && held.Sent == 0)) return KeyboardResult.Ignored;
            if (isRepeat) return new(true, [Input(held, KeyPhase.Repeat)]);
            // Mezitím se stiskla jiná klávesa, takže tohle je nový stisk a uvolnění se ztratilo.
            Release(held, output);
        }

        if (ModifierUsage(physical) is var modifier and not 0)
        {
            Add(new() { Key = physical, Sent = modifier, Original = modifier }, output);
            return new(true, output);
        }

        var hasCtrl = IsHeld(LeftCtrl) || IsHeld(RightCtrl);
        var hasAlt = IsHeld(LeftAlt) || IsHeld(AltGr);
        // Zabezpečovací obrazovku otevřou Windows samy a uvolnění kláves se sem už nedostane.
        if (hasCtrl && hasAlt && key.VirtualKey == VkDelete) return new(false, [.. output, .. ReleaseAll()]);
        if (Usage(key) is not { } usage) return new(false, output);

        var command = usage is KeyUsage.Enter or KeyUsage.KeypadEnter ? LocalCommand.ToggleFullScreen
            : key.VirtualKey == VkHome ? LocalCommand.FocusToolbar
            : LocalCommand.None;
        if (command != LocalCommand.None && hasCtrl && hasAlt
            && !IsHeld(LeftShift) && !IsHeld(RightShift) && !IsHeld(LeftWindows) && !IsHeld(RightWindows))
        {
            Add(new() { Key = physical }, output);
            return new(true, output, Command: command);
        }

        if (IsRemoteWindows)
        {
            Add(new() { Key = physical, Sent = usage }, output);
            return new(true, output);
        }

        if (usage == KeyUsage.Tab) PrepareTab(output); else RestoreCommand(output);
        var isShortcut = IsDownOnMac(KeyUsage.LeftCommand) || IsDownOnMac(KeyUsage.RightCommand)
            || IsDownOnMac(KeyUsage.LeftControl) || IsDownOnMac(KeyUsage.RightControl);
        var query = new KeyTextQuery(
            key.ScanCode, key.IsExtended, key.VirtualKey, IsHeld(LeftShift) || IsHeld(RightShift), IsDownOnMac(KeyUsage.RightOption), isShortcut);
        var typed = text?.Invoke(query) ?? default;
        // Rozložení bez AltGr (nebo klávesa, která s ním nic nepíše) vrátí prázdno. Pravý Alt je pak obyčejný Option.
        var isAltGrUnused = query.AltGr && !typed.IsDead && !_isComposing && Printable(typed.Characters) is null;
        if (isAltGrUnused) typed = text?.Invoke(query with { AltGr = false }) ?? default;
        var characters = typed.IsDead ? null : Printable(typed.Characters);
        if (!isShortcut)
        {
            // Mrtvé klávesy se skládají tady podle rozložení ve Windows a Mac dostane až hotový znak.
            if (typed.IsDead || (_isComposing && characters is not null))
            {
                _isComposing = typed.IsDead;
                Add(new() { Key = physical }, output);
                return new(true, output, characters);
            }
            if (_isComposing && usage == KeyUsage.Backspace)
            {
                // Zruší jen rozepsaný háček. Mac o něm neví a smazal by předchozí písmeno.
                _isComposing = false;
                Add(new() { Key = physical }, output);
                return new(true, output);
            }
            _isComposing = false;
        }
        Add(new() { Key = physical, Sent = usage, Characters = characters, IsAltGrUnused = isAltGrUnused }, output);
        return new(true, output);
    }

    private KeyboardResult Up(ushort physical)
    {
        if (_lastDown == physical) _lastDown = null;
        if (Find(physical) is not { } press) return KeyboardResult.NotOurs;
        List<KeyInput> output = [];
        Release(press, output);
        return new(!press.IsForeign, output);
    }

    /// <summary>Zámky dostanou i zdejší Windows. Caps Lock se u Macu projeví už v napsaných znacích a kontrolky sedí.</summary>
    private KeyboardResult LockKey(WindowsKeyEvent key, ushort physical)
    {
        if (!IsRemoteWindows) return KeyboardResult.NotOurs;
        if (!key.IsDown) return Up(physical) with { ChangesLocks = true };
        _lastDown = physical;
        List<KeyInput> output = [];
        if (!IsHeld(physical) && Usage(key) is { } usage) Add(new() { Key = physical, Sent = usage, IsForeign = true }, output);
        return new(false, output);
    }

    /// <summary>Levý Ctrl před AltGr a uvolnění Shiftu kolem numerické klávesnice si Windows vymýšlejí. Druhá strana je
    /// nedostane a spolknou se podle klávesy, ke které patří.</summary>
    private KeyboardResult Simulated(WindowsKeyEvent key)
    {
        var code = (ushort)(key.ScanCode & 0xFF);
        var owner = Find(code == LeftCtrl ? AltGr : code);
        return (owner is null ? key.IsDown : !owner.IsForeign) ? KeyboardResult.Ignored : KeyboardResult.NotOurs;
    }

    /// <summary>Znak bez klávesy (emoji, správce hesel); ve skenovacím kódu je jednotka UTF-16.</summary>
    private KeyboardResult Packet(WindowsKeyEvent key)
    {
        if (!key.IsDown) return KeyboardResult.Ignored;
        var unit = (char)key.ScanCode;
        var high = _highSurrogate;
        _highSurrogate = char.IsHighSurrogate(unit) ? unit : '\0';
        var characters = char.IsLowSurrogate(unit) && high != 0 ? new string([high, unit])
            : char.IsSurrogate(unit) ? null
            : unit is '\r' or '\n' ? "\n"
            : unit == '\t' ? "\t"
            : Printable(unit.ToString());
        return new(true, [], characters);
    }

    private void PrepareTab(List<KeyInput> output)
    {
        var hasCommand = IsDownOnMac(KeyUsage.LeftCommand) || IsDownOnMac(KeyUsage.RightCommand);
        if (IsDownOnMac(KeyUsage.LeftControl) || IsDownOnMac(KeyUsage.RightControl)) return;
        if (!hasCommand)
        {
            // Alt+Tab je ⌘Tab. ⌘ zastupuje Alt až do jeho uvolnění, jinak by přepínač aplikací zmizel.
            Substitute(LeftAlt, KeyUsage.LeftCommand, output);
            Substitute(AltGr, KeyUsage.RightCommand, output);
        }
        else if (!IsHeld(LeftAlt) && !IsHeld(AltGr) && Find(LeftCtrl)?.Original == KeyUsage.LeftCommand)
        {
            // Ctrl+Tab přepíná panely i na Macu.
            Substitute(LeftCtrl, KeyUsage.LeftControl, output);
        }
    }

    /// <summary>Ctrl po Ctrl+Tab je zase ⌘, když se drží dál a přijde jiná klávesa.</summary>
    private void RestoreCommand(List<KeyInput> output)
    {
        if (Find(LeftCtrl)?.Original == KeyUsage.LeftCommand) Substitute(LeftCtrl, KeyUsage.LeftCommand, output);
    }

    private void Substitute(ushort key, ushort usage, List<KeyInput> output)
    {
        if (Find(key) is not { } press || press.Sent == usage) return;
        var old = press.Sent;
        press.Sent = usage;
        if (!IsDownOnMac(old)) output.Add(new(old, KeyPhase.Up, null));
        if (_presses.Count(other => other.Sent == usage) == 1) output.Add(new(usage, KeyPhase.Down, null));
    }

    // Dvě klávesy mohou na Macu být táž (pravý Ctrl a pravá klávesa Windows, Home dvakrát): stiskne se s první
    // a pustí s poslední.

    private void Add(Press press, List<KeyInput> output)
    {
        if (press.Sent != 0 && !IsDownOnMac(press.Sent)) output.Add(Input(press, KeyPhase.Down));
        _presses.Add(press);
    }

    private void Release(Press press, List<KeyInput> output)
    {
        _presses.Remove(press);
        if (press.Sent != 0 && !IsDownOnMac(press.Sent)) output.Add(Input(press, KeyPhase.Up));
    }

    private static KeyInput Input(Press press, KeyPhase phase) => new(press.Sent, phase, press.Characters, press.IsAltGrUnused);
    private Press? Find(ushort physical) => _presses.Find(press => press.Key == physical);
    private bool IsHeld(ushort physical) => Find(physical) is not null;
    private bool IsDownOnMac(ushort usage) => _presses.Exists(press => press.Sent == usage);

    /// <summary>Pro Windows je Ctrl zase Ctrl a klávesa Windows má kód klávesy ⌘, stejně jako v zaměněném mapování.</summary>
    private ushort ModifierUsage(ushort physical) => (physical, IsRemoteWindows ? KeyMapping.Swapped : Mapping) switch
    {
        (LeftShift, _) => KeyUsage.LeftShift,
        (RightShift, _) => KeyUsage.RightShift,
        (LeftAlt, _) => KeyUsage.LeftOption,
        (AltGr, _) => KeyUsage.RightOption,
        (LeftCtrl, KeyMapping.Shortcuts) => KeyUsage.LeftCommand,
        (LeftCtrl, _) => KeyUsage.LeftControl,
        (RightCtrl, _) => KeyUsage.RightControl,
        (LeftWindows, KeyMapping.Shortcuts) => KeyUsage.LeftControl,
        (LeftWindows, _) => KeyUsage.LeftCommand,
        (RightWindows, KeyMapping.Shortcuts) => KeyUsage.RightControl,
        (RightWindows, _) => KeyUsage.RightCommand,
        _ => 0,
    };

    /// <summary>Numerická klávesnice s vypnutým Num Lockem posouvá kurzor; na Macu by psala číslice vždycky.</summary>
    private ushort? Usage(WindowsKeyEvent key) =>
        !IsRemoteWindows && !key.IsExtended && key.ScanCode is >= 0x47 and <= 0x53 && key.VirtualKey is (>= 0x21 and <= 0x28) or 0x2D or VkDelete or VkClear
            ? KeyUsage.FromScanCode(key.ScanCode, true)
            : KeyUsage.FromScanCode(key.ScanCode, key.IsExtended);

    private static ushort Physical(ushort scanCode, bool isExtended) =>
        (ushort)(scanCode | (isExtended && scanCode != RightShift ? 0x100 : 0));

    /// <summary>Jen znaky, které patří k napsanému textu. Enter, Esc a zkratky s Ctrl dávají řídicí znaky.</summary>
    private static string? Printable(string? characters) =>
        !string.IsNullOrEmpty(characters) && characters.All(unit => !char.IsControl(unit) && unit is < '\uF700' or > '\uF8FF') ? characters : null;
}
