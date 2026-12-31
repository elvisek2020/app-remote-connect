using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public class KeyboardMapperTests
{
    // Skenovací kódy, tak jak je hlásí háček; 0x100 znamená rozšířenou klávesu.
    private const int Ctrl = 0x1D, RCtrl = 0x11D, Alt = 0x38, AltGr = 0x138, Shift = 0x2A, RShift = 0x136, Win = 0x15B, RWin = 0x15C;
    private const int Tab = 0x0F, Enter = 0x1C, A = 0x1E, C = 0x2E, V = 0x2F, Delete = 0x153, Fake = 0x21D;

    /// <summary>Klávesnice v zadaném rozložení; vrací stručný zápis toho, co dostal Mac.</summary>
    private sealed class Keys(KeyTextSource? text = null, bool isRemoteWindows = false)
    {
        public readonly KeyboardMapper Mapper = new(text) { IsRemoteWindows = isRemoteWindows };
        public KeyboardResult Last;

        public string Down(int key, int vk = 0, bool injected = false) => Send(key, vk, true, injected);
        public string Up(int key, int vk = 0, bool injected = false) => Send(key, vk, false, injected);

        private string Send(int key, int vk, bool isDown, bool injected)
        {
            var isExtended = (key & 0x100) != 0 && key != Fake;
            Last = Mapper.Handle(new((ushort)(isExtended ? key & 0xFF : key), isExtended, (ushort)(vk != 0 ? vk : DefaultVk(key)), isDown, injected));
            return Text(Last.Keys) + (Last.Text is { } typed ? $"\"{typed}\"" : "");
        }

        private static int DefaultVk(int key) => key switch { Delete => 0x2E, Ctrl or Fake => 0xA2, RCtrl => 0xA3, Alt => 0xA4, AltGr => 0xA5, Shift => 0xA0, RShift => 0xA1, Win => 0x5B, RWin => 0x5C, _ => 0xFF };
    }

    private static string Text(IEnumerable<KeyInput> keys) => string.Concat(keys.Select(key => key.Phase switch { KeyPhase.Down => "+", KeyPhase.Up => "-", _ => "=" } + Name(key.Usage)));

    private static string Name(ushort usage) => usage switch
    {
        0xE0 => "⌃", 0xE1 => "⇧", 0xE2 => "⌥", 0xE3 => "⌘", 0xE4 => "⌃R", 0xE5 => "⇧R", 0xE6 => "⌥R", 0xE7 => "⌘R", 0x2B => "Tab", 0x28 => "Enter",
        >= 0x04 and <= 0x1D => ((char)('A' + usage - 4)).ToString(), _ => $"[{usage:X2}]",
    };

    [Fact]
    public void ModifiersAreMapped()
    {
        var keys = new Keys();
        foreach (var (key, name) in new[] { (Ctrl, "⌘"), (RCtrl, "⌃R"), (Alt, "⌥"), (AltGr, "⌥R"), (Win, "⌃"), (RWin, "⌃R"), (Shift, "⇧"), (RShift, "⇧R") })
        {
            Assert.Equal($"+{name}", keys.Down(key));
            Assert.True(keys.Last.Swallow);
            Assert.Equal("", keys.Down(key));
            Assert.True(keys.Last.Swallow);
            Assert.Equal($"-{name}", keys.Up(key));
            Assert.True(keys.Last.Swallow);
        }
        keys.Mapper.Mapping = KeyMapping.Swapped;
        foreach (var (key, name) in new[] { (Ctrl, "⌃"), (RCtrl, "⌃R"), (Alt, "⌥"), (AltGr, "⌥R"), (Win, "⌘"), (RWin, "⌘R"), (Shift, "⇧"), (RShift, "⇧R") })
        {
            Assert.Equal($"+{name}", keys.Down(key));
            Assert.Equal($"-{name}", keys.Up(key));
        }
    }

    [Fact]
    public void CtrlCIsCommandC()
    {
        KeyTextQuery query = default;
        var keys = new Keys(asked => { query = asked; return new("c"); });
        Assert.Equal("+⌘", keys.Down(Ctrl));
        Assert.Equal("+C", keys.Down(C));
        Assert.Equal("c", keys.Last.Keys[0].Characters);
        Assert.Equal(new(C, false, 0xFF, false, false, IsShortcut: true), query);
        Assert.Equal("-C", keys.Up(C));
        Assert.Equal("-⌘", keys.Up(Ctrl));
    }

    [Fact]
    public void AHeldKeyRepeatsAsItWasPressed()
    {
        var typed = "ř";
        var keys = new Keys(_ => new(typed));
        Assert.Equal("+A", keys.Down(A));
        typed = "něco jiného";
        Assert.Equal("=A", keys.Down(A));
        Assert.Equal("ř", keys.Last.Keys[0].Characters);
        Assert.Equal("-A", keys.Up(A));
        Assert.Equal("", keys.Up(A));
        Assert.False(keys.Last.Swallow);
    }

    [Fact]
    public void AltGrDropsTheControlWindowsInvents()
    {
        KeyTextQuery query = default;
        var keys = new Keys(asked => { query = asked; return new("@"); });
        Assert.Equal("", keys.Down(Fake));
        Assert.True(keys.Last.Swallow);
        Assert.Equal("+⌥R", keys.Down(AltGr));
        Assert.Equal("", keys.Down(Fake) + keys.Down(AltGr));
        Assert.Equal("+V", keys.Down(V));
        Assert.Equal("@", keys.Last.Keys[0].Characters);
        Assert.True(query is { AltGr: true, IsShortcut: false });
        Assert.Equal("-V", keys.Up(V));
        Assert.Equal("", keys.Up(Fake));
        Assert.True(keys.Last.Swallow);
        Assert.Equal("-⌥R", keys.Up(AltGr));
        Assert.Empty(keys.Mapper.ReleaseAll());
    }

    [Fact]
    public void RealControlSurvivesAltGr()
    {
        var keys = new Keys();
        Assert.Equal("+⌘", keys.Down(Ctrl));
        Assert.Equal("+⌥R", keys.Down(Fake) + keys.Down(AltGr));
        Assert.Equal("-⌥R", keys.Up(Fake) + keys.Up(AltGr));
        Assert.Equal("+C", keys.Down(C));
        Assert.Equal("-C-⌘", keys.Up(C) + keys.Up(Ctrl));
    }

    [Fact]
    public void AltTabIsCommandTabUntilAltComesUp()
    {
        var keys = new Keys();
        Assert.Equal("+⌥", keys.Down(Alt));
        Assert.Equal("-⌥+⌘+Tab", keys.Down(Tab));
        Assert.Equal("-Tab", keys.Up(Tab));
        Assert.Equal("+Tab", keys.Down(Tab));
        Assert.Equal("-Tab", keys.Up(Tab));
        Assert.Equal("+⇧", keys.Down(Shift));
        Assert.Equal("+Tab", keys.Down(Tab));
        Assert.Equal("-Tab-⇧", keys.Up(Tab) + keys.Up(Shift));
        Assert.Equal("-⌘", keys.Up(Alt));
        Assert.Equal("+⌥", keys.Down(Alt));
    }

    [Fact]
    public void AltShiftTabIsCommandShiftTab()
    {
        var keys = new Keys();
        Assert.Equal("+⌥+⇧", keys.Down(Alt) + keys.Down(Shift));
        Assert.Equal("-⌥+⌘+Tab", keys.Down(Tab));
        Assert.Equal("-⌘-Tab-⇧", keys.Up(Alt) + keys.Up(Tab) + keys.Up(Shift));
    }

    [Theory]
    [InlineData(Win, "⌃")]
    [InlineData(RCtrl, "⌃R")]
    public void ControlTabIsLeftAlone(int key, string name)
    {
        var keys = new Keys();
        Assert.Equal($"+{name}+Tab", keys.Down(key) + keys.Down(Tab));
    }

    [Fact]
    public void AltTabWithAnotherShortcutIsLeftAlone()
    {
        var keys = new Keys();
        Assert.Equal("+⌘+⌥+Tab", keys.Down(Ctrl) + keys.Down(Alt) + keys.Down(Tab));
        keys = new();
        Assert.Equal("+⌃+⌥+Tab", keys.Down(Win) + keys.Down(Alt) + keys.Down(Tab));
    }

    [Fact]
    public void CtrlTabStaysControlTab()
    {
        var keys = new Keys();
        Assert.Equal("+⌘", keys.Down(Ctrl));
        Assert.Equal("-⌘+⌃+Tab", keys.Down(Tab));
        Assert.Equal("-Tab+⇧+Tab-Tab-⇧", keys.Up(Tab) + keys.Down(Shift) + keys.Down(Tab) + keys.Up(Tab) + keys.Up(Shift));
        // Ctrl se drží dál a přijde běžná zkratka.
        Assert.Equal("-⌃+⌘+C", keys.Down(C));
        Assert.Equal("-C-⌘", keys.Up(C) + keys.Up(Ctrl));

        keys.Mapper.Mapping = KeyMapping.Swapped;
        Assert.Equal("+⌃+Tab-Tab+C-C-⌃", keys.Down(Ctrl) + keys.Down(Tab) + keys.Up(Tab) + keys.Down(C) + keys.Up(C) + keys.Up(Ctrl));
        Assert.Equal("+⌥-⌥+⌘+Tab", keys.Down(Alt) + keys.Down(Tab));
    }

    [Fact]
    public void CtrlAltEnterTogglesFullScreenAndIsNeverSent()
    {
        var keys = new Keys();
        keys.Down(Ctrl);
        keys.Down(Alt);
        Assert.Equal("", keys.Down(Enter));
        Assert.Equal(new(true, LocalCommand.ToggleFullScreen), (keys.Last.Swallow, keys.Last.Command));
        Assert.Equal("", keys.Down(Enter));
        Assert.Equal((true, LocalCommand.None), (keys.Last.Swallow, keys.Last.Command));
        Assert.Equal("", keys.Up(Enter));
        Assert.True(keys.Last.Swallow);
        Assert.Equal("-⌘-⌥", keys.Up(Ctrl) + keys.Up(Alt));

        keys.Down(Ctrl);
        keys.Down(Alt);
        keys.Down(Shift);
        Assert.Equal("+Enter", keys.Down(Enter));
        Assert.Equal(LocalCommand.None, keys.Last.Command);
    }

    [Fact]
    public void AltGrEnterIsNotTheFullScreenShortcut()
    {
        var keys = new Keys();
        keys.Down(Fake);
        keys.Down(AltGr);
        Assert.Equal("+Enter", keys.Down(Enter));
    }

    [Fact]
    public void CtrlAltDeleteBelongsToWindows()
    {
        var keys = new Keys();
        keys.Down(Ctrl);
        keys.Down(Alt);
        Assert.Equal("-⌥-⌘", keys.Down(Delete));
        Assert.False(keys.Last.Swallow);
        Assert.Equal("", keys.Up(Delete) + keys.Up(Alt) + keys.Up(Ctrl));
        Assert.Equal("+[4C]", keys.Down(Delete));
    }

    [Theory]
    [InlineData(0x3A, 0x14)]
    [InlineData(0x145, 0x90)]
    [InlineData(0x46, 0x91)]
    [InlineData(0x130, 0xAF)] // hlasitost
    [InlineData(0x15F, 0x5F)] // spánek
    [InlineData(0, 0x41)]
    public void LocksAndSystemKeysStayLocal(int scan, int vk)
    {
        var keys = new Keys();
        Assert.Equal("", keys.Down(scan, vk));
        Assert.False(keys.Last.Swallow);
        Assert.Equal("", keys.Up(scan, vk));
        Assert.False(keys.Last.Swallow);
    }

    [Fact]
    public void NumericPadFollowsNumLock()
    {
        var keys = new Keys();
        Assert.Equal("+[5F]-[5F]", keys.Down(0x47, 0x67) + keys.Up(0x47, 0x67));
        Assert.Equal("+[4A]", keys.Down(0x47, 0x24));
        // Num Lock se přepnul uprostřed stisku.
        Assert.Equal("-[4A]", keys.Up(0x47, 0x67));
        Assert.Equal("+[4C]-[4C]", keys.Down(0x53, 0x2E) + keys.Up(0x53, 0x2E));
        Assert.Equal("+[56]+[57]", keys.Down(0x4A, 0x6D) + keys.Down(0x4E, 0x6B));
        Assert.Equal("", keys.Down(0x4C, 0x0C));
        Assert.False(keys.Last.Swallow);
        // Shift, který Windows kolem numerické klávesnice pouští a tisknou samy.
        Assert.Equal("+⇧", keys.Down(Shift));
        Assert.Equal("", keys.Up(0x22A, 0xA0) + keys.Down(0x22A, 0xA0));
        Assert.Equal("-⇧", keys.Up(Shift));
    }

    [Fact]
    public void TwoKeysForOneAreReleasedWithTheLast()
    {
        var keys = new Keys();
        Assert.Equal("+⌃R", keys.Down(RCtrl) + keys.Down(RWin));
        Assert.Equal("", keys.Up(RCtrl));
        Assert.Equal("-⌃R", keys.Up(RWin));
        Assert.Equal("+[4A]", keys.Down(0x147, 0x24) + keys.Down(0x47, 0x24));
        Assert.Equal("-[4A]", keys.Up(0x147, 0x24) + keys.Up(0x47, 0x24));
        // Alt+Tab drží ⌘, k tomu přijde a zmizí Ctrl.
        Assert.Equal("+⌥-⌥+⌘+Tab-Tab", keys.Down(Alt) + keys.Down(Tab) + keys.Up(Tab));
        Assert.Equal("", keys.Down(Ctrl) + keys.Up(Ctrl));
        Assert.Equal("-⌘", keys.Up(Alt));
    }

    [Fact]
    public void AMissedKeyUpIsMadeUpFor()
    {
        var keys = new Keys();
        Assert.Equal("+A+C-C", keys.Down(A) + keys.Down(C) + keys.Up(C));
        // Klávesnice opakuje jen poslední klávesu, takže tohle je nový stisk.
        Assert.Equal("-A+A", keys.Down(A));
        Assert.Equal("=A", keys.Down(A));
        Assert.Equal("-A", keys.Up(A));
        Assert.Empty(keys.Mapper.ReleaseAll());
    }

    [Fact]
    public void InjectedKeysDoNotInterruptRepeating()
    {
        var keys = new Keys();
        Assert.Equal("+A+C-C=A", keys.Down(A) + keys.Down(C, injected: true) + keys.Up(C, injected: true) + keys.Down(A));
    }

    [Fact]
    public void AMappingChangeDoesNotTouchWhatIsHeld()
    {
        var keys = new Keys();
        Assert.Equal("+⌘", keys.Down(Ctrl));
        keys.Mapper.Mapping = KeyMapping.Swapped;
        Assert.Equal("+C-C", keys.Down(C) + keys.Up(C));
        Assert.Equal("-⌘+⌃", keys.Up(Ctrl) + keys.Down(Ctrl));
        keys.Mapper.Mapping = KeyMapping.Shortcuts;
        Assert.Equal("+Tab-Tab+C-C-⌃", keys.Down(Tab) + keys.Up(Tab) + keys.Down(C) + keys.Up(C) + keys.Up(Ctrl));
    }

    [Fact]
    public void ReleaseAllLetsGoInReverseWithModifiersLast()
    {
        var keys = new Keys();
        keys.Down(Ctrl);
        keys.Down(A);
        keys.Down(Shift);
        keys.Down(C);
        Assert.Equal("-C-A-⇧-⌘", Text(keys.Mapper.ReleaseAll()));
        Assert.Equal("", keys.Up(C) + keys.Up(Shift) + keys.Up(A) + keys.Up(Ctrl));
        Assert.False(keys.Last.Swallow);
    }

    [Fact]
    public void KeysHeldBeforeTheFocusBelongToWindowsToo()
    {
        var keys = new Keys();
        Assert.Equal("+⌘", Text(keys.Mapper.Activate([0xA2, 0x11, 0x01, 0x41])));
        // Windows stisk viděly, musí vidět i uvolnění, jinak by jim klávesa zůstala viset.
        Assert.Equal("", keys.Down(Ctrl));
        Assert.False(keys.Last.Swallow);
        Assert.Equal("+C-C", keys.Down(C) + keys.Up(C));
        Assert.True(keys.Last.Swallow);
        Assert.Equal("-⌘", keys.Up(Ctrl));
        Assert.False(keys.Last.Swallow);
        Assert.Equal("", keys.Down(A, 0x41) + keys.Up(A, 0x41));
        Assert.False(keys.Last.Swallow);
        Assert.Equal("+A", keys.Down(A, 0x41));
        // S AltGr hlásí Windows i levý Ctrl, který nikdo nedrží.
        Assert.Equal("-A", keys.Up(A, 0x41));
        Assert.Equal("+⌥R", Text(keys.Mapper.Activate([0xA2, 0xA5])));
        Assert.Equal("", keys.Up(Fake));
        Assert.False(keys.Last.Swallow);
        Assert.Equal("-⌥R", keys.Up(AltGr));
        Assert.Equal("+⌘", keys.Down(Ctrl));
        Assert.True(keys.Last.Swallow);
    }

    /// <summary>Bez znaku na AltGr je pravý Alt obyčejný Option: znak se zjistí bez něj a o účinku rozhodne Mac.</summary>
    [Fact]
    public void RightAltWithoutAnAltGrCharacterIsOption()
    {
        var keys = new Keys(query => new(query.AltGr ? null : "s"));
        keys.Down(AltGr);
        Assert.Equal("+S", keys.Down(0x1F));
        Assert.Equal(new KeyInput(0x16, KeyPhase.Down, "s", IsAltGrUnused: true), keys.Last.Keys[0]);
        var czech = new Keys(query => new(query.AltGr ? "đ" : "s"));
        czech.Down(AltGr);
        czech.Down(0x1F);
        Assert.Equal(new KeyInput(0x16, KeyPhase.Down, "đ"), czech.Last.Keys[0]);
    }

    [Fact]
    public void DeadKeysAreComposedHere()
    {
        var answers = new Queue<KeyText>([new("´", IsDead: true), new("é"), new("e"), new("ˇ", IsDead: true), new("\b"), new("ˇ", IsDead: true)]);
        var keys = new Keys(_ => answers.Dequeue());
        Assert.Equal("", keys.Down(0x0D));
        Assert.True(keys.Last.Swallow);
        Assert.Equal("+⇧-⇧", keys.Down(Shift) + keys.Up(Shift));
        Assert.Equal("", keys.Up(0x0D));
        Assert.Equal("\"é\"", keys.Down(0x12));
        Assert.Equal("", keys.Down(0x12) + keys.Up(0x12));
        Assert.Equal("+E-E", keys.Down(0x12) + keys.Up(0x12));
        // Backspace po háčku zruší jen ten háček, o kterém Mac neví.
        Assert.Equal("", keys.Down(0x0D) + keys.Up(0x0D));
        Assert.Equal("", keys.Down(0x0E) + keys.Up(0x0E));
        Assert.True(keys.Last.Swallow);
        // Ve zkratce rozhoduje poloha klávesy.
        keys.Down(Ctrl);
        Assert.Equal("+[2E]", keys.Down(0x0D));
        Assert.Null(keys.Last.Keys[0].Characters);
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\u0003")]
    [InlineData("\u007F")]
    [InlineData("\uF700")]
    [InlineData("")]
    [InlineData(null)]
    public void OnlyPrintableTextCounts(string? junk)
    {
        var keys = new Keys(_ => new(junk));
        Assert.Equal("+A", keys.Down(A));
        Assert.Null(keys.Last.Keys[0].Characters);
    }

    [Fact]
    public void EmojiAndInjectedTextBecomeText()
    {
        const int packet = 0xE7;
        var keys = new Keys();
        Assert.Equal("", keys.Mapper.Handle(new(0xD83D, false, packet, true, true)).Text ?? "");
        Assert.Equal("🐎", keys.Mapper.Handle(new(0xDC0E, false, packet, true, true)).Text);
        // Znak s bitem 0x200 není vymyšlená klávesa.
        Assert.Equal("ȝ", keys.Mapper.Handle(new(0x021D, false, packet, true, true)).Text);
        Assert.Equal("\n", keys.Mapper.Handle(new('\r', false, packet, true, true)).Text);
        Assert.Null(keys.Mapper.Handle(new(0xDC0E, false, packet, true, true)).Text);
        Assert.Null(keys.Mapper.Handle(new('a', false, packet, false, true)).Text);
        Assert.Empty(keys.Mapper.ReleaseAll());
    }

    [Fact]
    public void ScanCodeTable()
    {
        ushort? Usage(int key) => KeyUsage.FromScanCode((ushort)(key & 0xFF), (key & 0x100) != 0);
        // Řady klávesnice v pořadí skenovacích kódů proti kódům HID.
        const string letters = "qwertyuiop..\0.asdfghjkl;'`.\\zxcvbnm";
        for (var i = 0; i < letters.Length; i++)
            if (char.IsAsciiLetter(letters[i])) Assert.Equal(0x04 + letters[i] - 'a', (int)Usage(0x10 + i)!.Value);
        for (var i = 0; i < 10; i++) Assert.Equal(0x1E + i, (int)Usage(0x02 + i)!.Value);
        for (var i = 0; i < 10; i++) Assert.Equal(0x3A + i, (int)Usage(0x3B + i)!.Value);
        for (var i = 0; i < 11; i++) Assert.Equal(0x68 + i, (int)Usage(0x64 + i)!.Value);
        Assert.Equal([0x44, 0x45, 0x73], new[] { 0x57, 0x58, 0x76 }.Select(scan => (int)Usage(scan)!.Value));
        var digits = new[] { 0x52, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49 };
        for (var digit = 0; digit < 10; digit++) Assert.Equal(digit == 0 ? 0x62 : 0x58 + digit, (int)Usage(digits[digit])!.Value);
        foreach (var (key, usage) in new[]
        {
            (0x56, 0x64), (0x2B, 0x31), (0x137, 0x46), (0x54, 0x46), (0x45, 0x48), (0x146, 0x48), (0x145, 0x53), (0x46, 0x47), (0x15D, 0x65), (0x11C, 0x58),
            (0x135, 0x54), (0x147, 0x4A), (0x148, 0x52), (0x149, 0x4B), (0x14B, 0x50), (0x14D, 0x4F), (0x14F, 0x4D), (0x150, 0x51), (0x151, 0x4E), (0x152, 0x49), (0x153, 0x4C),
        }) Assert.Equal(usage, (int)Usage(key)!.Value);
        Assert.Null(Usage(0x130));
        // Jediné dvojice pro tutéž klávesu jsou ty, které má i klávesnice.
        var all = Enumerable.Range(0, 0x200).Select(Usage).OfType<ushort>().ToList();
        Assert.Equal([0x46, 0x48, 0xE5], all.GroupBy(usage => (int)usage).Where(group => group.Count() > 1).Select(group => group.Key).Order());
    }

    // Vzdálené Windows

    /// <summary>Zdejší rozložení se nesmí ptát: znaky i mrtvé klávesy si složí vzdálené Windows.</summary>
    private static Keys ForWindows() => new(_ => throw new InvalidOperationException(), isRemoteWindows: true);

    [Theory]
    [InlineData(KeyMapping.Shortcuts)]
    [InlineData(KeyMapping.Swapped)]
    public void WindowsGetEveryKeyAsItIs(KeyMapping mapping)
    {
        var keys = ForWindows();
        keys.Mapper.Mapping = mapping;
        foreach (var (key, usage) in new[]
        {
            (Ctrl, 0xE0), (Shift, 0xE1), (Alt, 0xE2), (Win, 0xE3), (RCtrl, 0xE4), (RShift, 0xE5), (AltGr, 0xE6), (RWin, 0xE7),
            (A, 0x04), (Tab, 0x2B), (0x0D, 0x2E), (0x56, 0x64), (0x15D, 0x65), (0x01, 0x29), (0x137, 0x46), (0x3B, 0x3A),
        })
        {
            keys.Down(key);
            Assert.Equal([new KeyInput((ushort)usage, KeyPhase.Down, null)], keys.Last.Keys);
            Assert.True(keys.Last.Swallow);
            keys.Up(key);
            Assert.Equal([new KeyInput((ushort)usage, KeyPhase.Up, null)], keys.Last.Keys);
            Assert.True(keys.Last.Swallow);
        }
    }

    [Fact]
    public void WindowsShortcutsAreNotTranslated()
    {
        var keys = ForWindows();
        Assert.Equal("+⌥+Tab-Tab+Tab-Tab-⌥", keys.Down(Alt) + keys.Down(Tab) + keys.Up(Tab) + keys.Down(Tab) + keys.Up(Tab) + keys.Up(Alt));
        Assert.Equal("+⌥+[3D]-[3D]-⌥", keys.Down(Alt) + keys.Down(0x3E) + keys.Up(0x3E) + keys.Up(Alt));
        Assert.Equal("+⌃+C=C-C+Tab-Tab-⌃", keys.Down(Ctrl) + keys.Down(C) + keys.Down(C) + keys.Up(C) + keys.Down(Tab) + keys.Up(Tab) + keys.Up(Ctrl));
        Assert.Equal("+⌘-⌘", keys.Down(Win) + keys.Up(Win));
        // AltGr bez levého Ctrl, který si Windows vymyslely; vzdálené si vymyslí vlastní.
        Assert.Equal("+⌥R+V-V-⌥R", keys.Down(Fake) + keys.Down(AltGr) + keys.Down(V) + keys.Up(V) + keys.Up(Fake) + keys.Up(AltGr));
        Assert.Equal("🐎", keys.Mapper.Handle(new(0xD83D, false, 0xE7, true, true)).Text + keys.Mapper.Handle(new(0xDC0E, false, 0xE7, true, true)).Text);
        Assert.Equal("", keys.Down(0x130, 0xAF));
        Assert.False(keys.Last.Swallow);
    }

    [Fact]
    public void WindowsDecideAboutTheNumericPadThemselves()
    {
        var keys = ForWindows();
        Assert.Equal("+[5F]-[5F]", keys.Down(0x47, 0x24) + keys.Up(0x47, 0x24));
        Assert.Equal("+[4A]-[4A]", keys.Down(0x147, 0x24) + keys.Up(0x147, 0x24));
        Assert.Equal("+[5D]-[5D]", keys.Down(0x4C, 0x0C) + keys.Up(0x4C, 0x0C));
    }

    [Theory]
    [InlineData(0x3A, 0x14, "[39]")]
    [InlineData(0x145, 0x90, "[53]")]
    [InlineData(0x46, 0x91, "[47]")]
    public void LocksGoToBothWindows(int scan, int vk, string name)
    {
        var keys = ForWindows();
        Assert.Equal($"+{name}", keys.Down(scan, vk));
        Assert.Equal((false, false), (keys.Last.Swallow, keys.Last.ChangesLocks));
        Assert.Equal("", keys.Down(scan, vk));
        Assert.False(keys.Last.Swallow);
        Assert.Equal($"-{name}", keys.Up(scan, vk));
        Assert.Equal((false, true), (keys.Last.Swallow, keys.Last.ChangesLocks));
        // Stisk viděl ještě jiný program, stav se ale změnil.
        Assert.Equal("", keys.Up(scan, vk));
        Assert.True(keys.Last.ChangesLocks);
    }

    [Theory]
    [InlineData(Enter, 0, LocalCommand.ToggleFullScreen, true)]
    [InlineData(0x147, 0x24, LocalCommand.FocusToolbar, true)]
    [InlineData(0x47, 0x24, LocalCommand.FocusToolbar, false)]
    [InlineData(0x147, 0x24, LocalCommand.FocusToolbar, false)]
    public void LocalShortcutsStayHere(int key, int vk, LocalCommand command, bool isRemoteWindows)
    {
        var keys = new Keys(isRemoteWindows: isRemoteWindows);
        keys.Down(Ctrl);
        keys.Down(Alt);
        Assert.Equal("", keys.Down(key, vk));
        Assert.Equal((true, command), (keys.Last.Swallow, keys.Last.Command));
        Assert.Equal("", keys.Down(key, vk));
        Assert.Equal((true, LocalCommand.None), (keys.Last.Swallow, keys.Last.Command));
        Assert.Equal("", keys.Up(key, vk));
        Assert.True(keys.Last.Swallow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryPressIsReleasedExactlyOnce(bool isRemoteWindows)
    {
        // Ať se děje cokoli, na druhé straně se stisky a uvolnění střídají a po ztrátě fokusu nic nezůstane.
        int[] pool = [Ctrl, RCtrl, Alt, AltGr, Fake, Shift, RShift, 0x22A, Win, RWin, Tab, Enter, A, C, V, Delete, 0x47, 0x147, 0x53, 0x0D, 0x145, 0x3A, 0x130];
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            var isDead = false;
            var keys = new Keys(_ => new("x", isDead = random.Next(6) == 0), isRemoteWindows);
            HashSet<ushort> down = [];
            for (var step = 0; step < 400; step++)
            {
                IEnumerable<KeyInput> sent;
                switch (random.Next(60))
                {
                    case 0: sent = keys.Mapper.ReleaseAll(); break;
                    case 1: sent = keys.Mapper.Activate([(ushort)random.Next(0xA0, 0xA6), 0x5B, 0x24]); break;
                    case 2: keys.Mapper.Mapping = (KeyMapping)random.Next(2); continue;
                    default:
                        var key = pool[random.Next(pool.Length)];
                        var vk = key is 0x47 or 0x53 && random.Next(2) == 0 ? 0x24 : key == 0x145 ? 0x90 : key == 0x3A ? 0x14 : 0;
                        if (random.Next(2) == 0) keys.Down(key, vk, random.Next(10) == 0); else keys.Up(key, vk, random.Next(10) == 0);
                        sent = keys.Last.Keys;
                        break;
                }
                Apply(sent);
            }
            Apply(keys.Mapper.ReleaseAll());
            Assert.Empty(down);

            void Apply(IEnumerable<KeyInput> events)
            {
                foreach (var key in events)
                {
                    if (key.Phase == KeyPhase.Down) Assert.True(down.Add(key.Usage), $"dvojí stisk {key}, seed {seed}");
                    else if (key.Phase == KeyPhase.Up) Assert.True(down.Remove(key.Usage), $"uvolnění bez stisku {key}, seed {seed}");
                    else Assert.Contains(key.Usage, down);
                }
            }
        }
    }
}
