// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopCoreTests/X11KeysymTests.swift, MacTypingTests.swift, ARDProtocolTests/InputAndPasteboardTests.swift, EncryptedInputTests.swift), upraveno pro RemoteApps.

using System.Text;
using Rfb.Core.Keyboard;
using static Rfb.Core.Keyboard.KeyModifiers;

namespace Rfb.Core.Tests.Keyboard;

public class X11KeysymTests
{
    [Theory]
    [InlineData("a", 0x61u)]
    [InlineData("é", 0xe9u)]
    [InlineData("e\u0301", 0xe9u)] // písmeno s oddělenou čárkou se složí
    [InlineData("€", 0x0100_20acu)]
    [InlineData("❤\ufe0f", 0x0100_2764u, 0x0100_fe0fu)]
    [InlineData("👍🏽", 0x0100_d83du, 0x0100_dc4du, 0x0100_d83cu, 0x0100_dffdu)] // Mac čte po jednotkách UTF-16
    [InlineData("🇫🇷", 0x0100_d83cu, 0x0100_ddebu, 0x0100_d83cu, 0x0100_ddf7u)]
    [InlineData("👩\u200d💻", 0x0100_d83du, 0x0100_dc69u, 0x0100_200du, 0x0100_d83du, 0x0100_dcbbu)]
    [InlineData("q\u0301", 0x71u, 0x0100_0301u)] // složená podoba neexistuje
    [InlineData("\n", 0xff0du)]
    [InlineData("\r\n", 0xff0du)]
    [InlineData("\t", 0xff09u)]
    [InlineData("\u0001")]
    public void CharactersBecomeKeysyms(string character, params uint[] keysyms)
    {
        Assert.Equal(keysyms, X11Keysym.ForText(character));
        Assert.Equal(keysyms.Length == 1 ? keysyms[0] : null, X11Keysym.ForCharacter(character));
    }

    [Fact]
    public void LoneSurrogatesAreLeftOut()
    {
        Assert.Empty(X11Keysym.ForText("\ud83d"));
        Assert.Equal([0x61u], X11Keysym.ForText("a\udc4d"));
    }

    [Theory]
    [InlineData(HidKey.PrintScreen, 0xff61u)]
    [InlineData(HidKey.ScrollLock, 0xff14u)]
    [InlineData(HidKey.Pause, 0xff13u)]
    [InlineData(HidKey.Application, 0xff67u)]
    [InlineData(HidKey.F13, 0xffcau)]
    [InlineData(HidKey.F20, 0xffd1u)]
    [InlineData((ushort)0x70, 0xffd2u)]
    [InlineData(HidKey.F24, 0xffd5u)]
    [InlineData((ushort)0x74, null)]
    public void KeysWithoutCharactersHaveKeysyms(ushort key, uint? keysym) => Assert.Equal(keysym, X11Keysym.ForKey(key));

    private static uint? Keysym(ushort? key, string? characters = null, string? ignoring = null, KeyModifiers modifiers = None) =>
        X11Keysym.ForEvent(new(key, characters, ignoring, modifiers));

    [Fact]
    public void NamedKeysWinOverCharacters()
    {
        Assert.Equal(0xff0du, Keysym(HidKey.Return, "\r"));
        Assert.Equal(0xff1bu, Keysym(HidKey.Escape, "\u001b"));
        Assert.Equal(0xff08u, Keysym(HidKey.Backspace, "\u007f"));
        Assert.Equal(0xffffu, Keysym(HidKey.Delete));
        Assert.Equal(0xff09u, Keysym(HidKey.Tab, "\t"));
        Assert.Equal(0x20u, Keysym(HidKey.Space, " "));
        Assert.Equal([0xff51u, 0xff52u, 0xff53u, 0xff54u], new[] { HidKey.LeftArrow, HidKey.UpArrow, HidKey.RightArrow, HidKey.DownArrow }.Select(key => Keysym(key)!.Value));
        Assert.Equal([0xff50u, 0xff57u, 0xff55u, 0xff56u], new[] { HidKey.Home, HidKey.End, HidKey.PageUp, HidKey.PageDown }.Select(key => Keysym(key)!.Value));
        Assert.Equal([0xffbeu, 0xffc9u, 0xffcau, 0xffb0u, 0xffb9u], new[] { HidKey.F1, HidKey.F12, HidKey.F13, HidKey.Keypad0, HidKey.Keypad9 }.Select(key => Keysym(key)!.Value));
    }

    [Fact]
    public void ModifiersUseTheKeysymsAMacMapsToItsOwnKeys()
    {
        Assert.Equal(0xffe7u, Keysym(HidKey.LeftOption));
        Assert.Equal(0xffe8u, Keysym(HidKey.RightOption));
        Assert.Equal(0xffebu, Keysym(HidKey.LeftCommand));
        Assert.Equal(0xffecu, Keysym(HidKey.RightCommand));
        Assert.Equal(0xffe3u, Keysym(HidKey.LeftControl));
        Assert.Equal(0xffe2u, Keysym(HidKey.RightShift));
    }

    [Fact]
    public void TypedCharactersMapDirectly()
    {
        Assert.Equal(0x61u, Keysym(HidKey.A, "a"));
        Assert.Equal(0x41u, Keysym(HidKey.A, "A", "a", LeftShift));
        Assert.Equal(0xe9u, Keysym(HidKey.E, "é", "e", LeftOption));
        Assert.Equal(0x0100_20acu, Keysym(HidKey.Digit2, "€", "2", LeftOption | LeftShift));
        Assert.Equal(0xdfu, Keysym(null, "ß"));
        Assert.Equal(0x0100_3042u, Keysym(null, "あ"));
        Assert.Null(Keysym(null, "😀"));
    }

    [Fact]
    public void ShortcutsSendTheLetterWhoseCaseMatchesShift()
    {
        Assert.Equal(0x7au, Keysym(HidKey.Z, "Z", "Z", LeftCommand | CapsLock));
        Assert.Equal(0x5au, Keysym(HidKey.Z, "z", "z", LeftCommand | LeftShift));
        Assert.Equal(0x63u, Keysym(HidKey.C, "\u0003", "c", LeftControl));
        Assert.Equal(0x73u, Keysym(HidKey.S, "ß", "s", LeftOption | LeftCommand));
        Assert.Equal(0x31u, Keysym(HidKey.Digit1, "1", "1", RightCommand));
    }

    [Fact]
    public void FallsBackToUsLayoutWithoutCharacters()
    {
        Assert.Equal(0x71u, Keysym(HidKey.Q));
        Assert.Equal(0x51u, Keysym(HidKey.Q, modifiers: LeftShift));
        Assert.Equal(0x51u, Keysym(HidKey.Q, modifiers: CapsLock));
        Assert.Equal(0x71u, Keysym(HidKey.Q, modifiers: CapsLock | LeftShift));
        Assert.Equal(0x25u, Keysym(HidKey.Digit5, modifiers: LeftShift));
        Assert.Equal(0x35u, Keysym(HidKey.Digit5, modifiers: CapsLock));
        Assert.Equal(0x3fu, Keysym(HidKey.Slash, modifiers: LeftCommand | LeftShift));
        Assert.Null(Keysym(null));
    }
}

public class MacTypingTests
{
    private const string Us = "com.apple.keylayout.US";

    /// <summary>„+“ a „-“ před modifikátorem říká dolů a nahoru; ostatní klávesy jsou zapsané svým znakem.</summary>
    internal static string Describe(IEnumerable<KeyStroke> strokes)
    {
        HashSet<uint> down = [];
        List<string> typed = [];
        foreach (var stroke in strokes)
        {
            Assert.True(stroke.IsDown ? down.Add(stroke.Keysym) : down.Remove(stroke.Keysym));
            if (stroke.Keysym is X11Keysym.ShiftLeft or X11Keysym.MetaLeft)
                typed.Add((stroke.IsDown ? "+" : "-") + (stroke.Keysym == X11Keysym.ShiftLeft ? "⇧" : "⌥"));
            else if (stroke.IsDown)
                typed.Add(((char)(stroke.Keysym & 0xffff)).ToString());
        }
        Assert.Empty(down);
        return string.Join(' ', typed);
    }

    private static string Typed(string text, string inputSource, params uint[] held) =>
        Describe(MacTyping.Strokes(text, MacKeyMap.ForInputSource(inputSource), held));

    [Fact]
    public void SymbolIsTypedWithTheModifiersItTakes()
    {
        Assert.Equal("a +⇧ ! -⇧ b", Typed("a!b", Us));
        Assert.Equal("+⌥ å -⌥", Typed("å", Us));
        Assert.Equal("+⌥ +⇧ € -⇧ -⌥", Typed("€", Us));
        Assert.Equal("1 - = [ ] ; ' , . / ` \\   é", Typed("1-=[];',./`\\ é", Us));
    }

    [Fact]
    public void ModifierStaysDownThroughARunThatNeedsIt()
    {
        Assert.Equal("+⇧ A B ! -⇧ c", Typed("AB!c", Us));
        Assert.Equal("+⇧ A +⌥ € -⇧ å -⌥", Typed("A€å", Us));
    }

    [Fact]
    public void ModifierAlreadyHeldIsLeftAlone()
    {
        Assert.Equal("A", Typed("A", Us, X11Keysym.ShiftRight));
        Assert.Equal("+⇧ € -⇧", Typed("€", Us, X11Keysym.MetaLeft));
    }

    [Fact]
    public void EveryLayoutHasItsOwnModifiers()
    {
        Assert.Equal("a +⇧ Ä -⇧ +⌥ { -⌥ +⇧ & -⇧", Typed("aÄ{&", "com.apple.keylayout.German"));
        Assert.Equal("+⇧ 1 -⇧ &", Typed("1&", "com.apple.keylayout.French"));
        Assert.Equal("+⇧ Ё -⇧ ё", Typed("Ёё", "com.apple.keylayout.Russian"));
    }

    [Fact]
    public void OnAnUnknownLayoutOnlyACapitalTakesShift() => Assert.Equal("a { +⇧ Ä -⇧", Typed("a{Ä", "org.example.keylayout.Mine"));

    [Theory]
    [InlineData("com.apple.keylayout.Czech")]
    [InlineData("com.apple.keylayout.Czech-QWERTY")]
    public void CzechTextOnACzechMac(string layout)
    {
        Assert.Equal("ě š č ř ž ý á í é ú ů", Typed("ěščřžýáíéúů", layout));
        // Písmena, která na Macu potřebují mrtvou klávesu, jdou jen jako znak.
        Assert.Equal("ď ť ň ó Ř Ě", Typed("ďťňóŘĚ", layout));
        Assert.Equal("+⌥ @ # { } [ ] -⌥ \\ +⇧ | -⇧ +⌥ ~ € -⌥", Typed("@#{}[]\\|~€", layout));
        Assert.Equal("+⇧ 1 2 3 -⇧ + =", Typed("123+=", layout));
    }

    [Fact]
    public void CzechTextOnAnAmericanMac()
    {
        Assert.Equal("ě š č ř ž ý á í é ú ů", Typed("ěščřžýáíéúů", Us));
        Assert.Equal("+⇧ @ # { } -⇧ [ ] \\ +⇧ | ~ +⌥ € -⇧ -⌥", Typed("@#{}[]\\|~€", Us));
    }

    [Fact]
    public void BrokenTextIsTypedWithoutItsBrokenParts() => Assert.Equal("a b", Typed("a\ud83db", Us));
}

public class MacKeyMapTests
{
    private static MacKeyMap Layout(string name) => MacKeyMap.ForInputSource("com.apple.keylayout." + name)!;

    [Fact]
    public void CharacterIsOnTheKeyThatTypesIt()
    {
        Assert.Equal(new(6, None), MacKeyMap.Us.StrokeFor("z"));
        Assert.Equal(new(49, None), MacKeyMap.Us.StrokeFor(" "));
        Assert.Equal(new(16, None), Layout("German").StrokeFor("z"));
        Assert.Equal(new(37, LeftOption), Layout("German").StrokeFor("@"));
        Assert.Equal(new(23, LeftShift), Layout("French").StrokeFor("5"));
        Assert.Null(MacKeyMap.Us.StrokeFor("ф"));
        // Rozložená podoba je tentýž znak.
        Assert.Equal(new(19, None), Layout("Czech").StrokeFor("e\u030c"));
    }

    [Fact]
    public void KeyAtTheSamePlaceComesFirst()
    {
        Assert.Equal((ushort)0, MacKeyMap.Us.KeyFor("a", None, 0));
        Assert.Equal((ushort)50, MacKeyMap.Us.KeyFor("`", LeftShift | LeftOption, 50));
        Assert.Null(MacKeyMap.Us.KeyFor("a", LeftOption, 0));
    }

    [Fact]
    public void DeadKeyTypesNoCharacterByItself()
    {
        var german = Layout("German");
        Assert.Null(german.StrokeFor("´"));
        Assert.Equal((ushort)24, german.KeyFor("´", None, 0, isDead: true));
        Assert.Equal((ushort)24, german.KeyFor("`", LeftShift, 0, isDead: true));
        Assert.Null(german.KeyFor("´", None, 24));
        Assert.Null(german.TextOf(24, None));
        Assert.Equal("@", german.TextOf(37, RightOption));
        Assert.Null(german.TextOf(1000, None));
    }

    [Fact]
    public void LayoutsThatTypeTheSameShareTheirKeys()
    {
        Assert.Same(MacKeyMap.Us, Layout("ABC"));
        Assert.Same(Layout("German"), Layout("Austrian"));
    }

    [Fact]
    public void OnlyLayoutsThatComeWithMacOSAreKnown()
    {
        Assert.Null(MacKeyMap.ForInputSource("com.apple.keylayout.NoSuchLayout"));
        Assert.Null(MacKeyMap.ForInputSource("com.apple.inputmethod.SCIM.ITABC"));
        Assert.True(MacKeyMap.IsInputMethod("com.apple.inputmethod.SCIM.ITABC"));
        Assert.True(MacKeyMap.IsInputMethod("com.apple.keylayout.PinyinKeyboard"));
        Assert.False(MacKeyMap.IsInputMethod("com.apple.keylayout.ABC"));
    }

    [Fact]
    public void EveryLayoutInTheTableLoads()
    {
        using var reader = new StreamReader(typeof(MacKeyMap).Assembly.GetManifestResourceStream("MacKeyboardLayouts.txt")!, Encoding.UTF8);
        var names = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).SelectMany(line => line[..line.IndexOf('\t')].Split(',')).ToList();
        Assert.True(names.Count > 240);
        Assert.All(names, name => Assert.NotNull(Layout(name).StrokeFor(" ")));
    }
}

public class MacVirtualKeyCodeTests
{
    [Fact]
    public void MapsPhysicalKeysToMacOSVirtualKeyCodes()
    {
        Assert.Equal(0x28, MacVirtualKeyCode.AnsiKeyboardType);
        foreach (var (key, code) in new (ushort, ushort)[]
        {
            (HidKey.A, 0x00), (HidKey.S, 0x01), (HidKey.C, 0x08), (HidKey.W, 0x0D), (HidKey.E, 0x0E), (HidKey.M, 0x2E),
            (HidKey.Digit1, 0x12), (HidKey.Digit5, 0x17), (HidKey.Digit6, 0x16), (HidKey.Digit0, 0x1D),
            (HidKey.Return, 0x24), (HidKey.Tab, 0x30), (HidKey.Space, 0x31), (HidKey.GraveAccent, 0x32),
            (HidKey.Backspace, 0x33), (HidKey.Escape, 0x35), (HidKey.Delete, 0x75),
            (HidKey.RightCommand, 0x36), (HidKey.LeftCommand, 0x37), (HidKey.LeftShift, 0x38),
            (HidKey.LeftOption, 0x3A), (HidKey.LeftControl, 0x3B), (HidKey.RightShift, 0x3C),
            (HidKey.RightOption, 0x3D), (HidKey.RightControl, 0x3E),
            (HidKey.F1, 0x7A), (HidKey.F12, 0x6F), (HidKey.F17, 0x40), (HidKey.F20, 0x5A),
            (HidKey.Home, 0x73), (HidKey.PageUp, 0x74), (HidKey.End, 0x77), (HidKey.PageDown, 0x79),
            (HidKey.LeftArrow, 0x7B), (HidKey.RightArrow, 0x7C), (HidKey.DownArrow, 0x7D), (HidKey.UpArrow, 0x7E),
            (HidKey.Keypad0, 0x52), (HidKey.Keypad8, 0x5B), (HidKey.Keypad9, 0x5C), (HidKey.KeypadEnter, 0x4C),
            (HidKey.NonUSBackslash, 0x0A), (HidKey.NonUSPound, 0x2A), (HidKey.Application, 0x6E),
        }) Assert.Equal(code, MacVirtualKeyCode.ForKey(key));
    }

    [Fact]
    public void KeysWithoutAMacVirtualKeyCodeAreLeftUnmapped()
    {
        foreach (var key in new[] { HidKey.Insert, HidKey.CapsLock, HidKey.PrintScreen, HidKey.ScrollLock, HidKey.Pause }) Assert.Null(MacVirtualKeyCode.ForKey(key));
        for (ushort key = 0; key <= 0xff; key++) Assert.False(MacVirtualKeyCode.ForKey(key) is 0x72 or 0x3f);
    }

    private static ushort? Pressed(ushort key, string? characters, string layout, KeyModifiers modifiers = None, string? ignoring = null) =>
        MacVirtualKeyCode.ForEvent(new(key, characters, ignoring ?? characters, modifiers), MacKeyMap.ForInputSource("com.apple.keylayout." + layout));

    [Fact]
    public void KeyThatTypesTheSameThereIsPressedWhereItIs()
    {
        Assert.Equal((ushort)0x10, Pressed(HidKey.Y, "z", "German"));
        Assert.Equal((ushort)0x12, Pressed(HidKey.Digit1, "!", "US", LeftShift));
        Assert.Equal((ushort)0x53, Pressed(HidKey.Keypad1, "1", "French"));
        Assert.Equal((ushort)0x24, Pressed(HidKey.Return, null, "German"));
    }

    [Fact]
    public void OnAnotherLayoutTheKeyThatTypesTheCharacterIsPressed()
    {
        Assert.Equal((ushort)0x10, Pressed(HidKey.Z, "z", "German"));
        Assert.Equal((ushort)0x1B, Pressed(HidKey.Slash, "?", "German", LeftShift));
        // Tam Shift-7, tady jedna klávesa: znak jde sám.
        Assert.Null(Pressed(HidKey.Slash, "/", "German"));
        Assert.Null(Pressed(HidKey.A, "ф", "US"));
    }

    [Fact]
    public void DeadKeyIsPressedForItsAccent()
    {
        Assert.Equal((ushort)0x2D, Pressed(HidKey.N, null, "German", LeftOption, "n"));
        Assert.Equal((ushort)0x18, Pressed(HidKey.Equal, null, "German"));
        Assert.Equal((ushort)0x0A, Pressed(HidKey.GraveAccent, null, "German", ignoring: "^"));
        Assert.Null(Pressed(HidKey.GraveAccent, "^", "German"));
    }

    [Fact]
    public void ShortcutGoesByTheLetterAndThenByThePlace()
    {
        Assert.Equal((ushort)0x10, Pressed(HidKey.Z, null, "German", LeftCommand, "z"));
        Assert.Equal((ushort)0x00, Pressed(HidKey.A, null, "US", LeftCommand, "ф"));
        Assert.Equal((ushort)0x00, Pressed(HidKey.A, null, "Russian", LeftCommand, "ф"));
        Assert.Equal((ushort)0x00, Pressed(HidKey.A, null, "US", LeftCommand | CapsLock, "A"));
        // Na místě „+“ je tam klávesa jiného příkazu.
        Assert.Null(Pressed(HidKey.CloseBracket, null, "US", LeftCommand, "+"));
    }

    [Fact]
    public void CharacterTypedWithOptionStaysThatCharacter()
    {
        Assert.Equal((ushort)0x25, Pressed(HidKey.L, "@", "German", LeftOption, "l"));
        Assert.Null(Pressed(HidKey.L, "@", "US", LeftOption, "l"));
        Assert.Equal((ushort)0x12, Pressed(HidKey.Digit1, "¡", "US", LeftOption, "1"));
        Assert.Equal((ushort)0x25, Pressed(HidKey.L, null, "German", LeftOption, "l"));
    }

    [Fact]
    public void CharacterIsNotPressedOnADeadKeyOrUnderCapsLock()
    {
        Assert.Null(Pressed(HidKey.Quote, "'", "USInternational-PC"));
        Assert.Null(Pressed(HidKey.A, "A", "US", CapsLock));
    }

    [Fact]
    public void OnAnUnknownLayoutThePlaceDecides() => Assert.Equal((ushort)0x06, Pressed(HidKey.Z, "z", "NoSuchLayout"));
}
