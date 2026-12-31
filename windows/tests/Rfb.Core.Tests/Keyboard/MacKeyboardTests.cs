// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharingTests/InputAndDragTests.swift), upraveno pro RemoteApps.

using Rfb.Core.Desktop;
using Rfb.Core.Keyboard;
using Rfb.Core.Protocol;

namespace Rfb.Core.Tests.Keyboard;

/// <summary>Od klávesy ve Windows po stisk na Macu.</summary>
public class MacKeyboardTests
{
    private const string Czech = "com.apple.keylayout.Czech", Us = "com.apple.keylayout.US", Pinyin = "com.apple.inputmethod.SCIM.ITABC";

    private static MacKeyboard On(string inputSource, params ushort[] held)
    {
        var keyboard = new MacKeyboard();
        keyboard.SourceChanged(inputSource, false);
        foreach (var key in held) Assert.NotNull(keyboard.Send(new(key, KeyPhase.Down, null)));
        return keyboard;
    }

    /// <summary>Stiskne a pustí klávesu a ověří, že se pustilo totéž.</summary>
    private static KeyStroke? Press(MacKeyboard keyboard, ushort key, string? characters)
    {
        var down = keyboard.Send(new(key, KeyPhase.Down, characters));
        var up = keyboard.Send(new(key, KeyPhase.Up, null));
        Assert.Equal(down is { } stroke ? stroke with { IsDown = false } : null, up);
        return down;
    }

    private static KeyStroke Stroke(uint keysym, ushort? code) => new(keysym, code, true);
    private static uint Unicode(char character) => 0x0100_0000u | character;

    /// <summary>Číselná řada a písmena s háčky na české klávesnici tady i na Macu.</summary>
    [Fact]
    public void CzechKeysOnACzechMac()
    {
        var keyboard = On(Czech);
        foreach (var (key, character, code) in new (ushort, char, ushort)[]
        {
            (HidKey.Digit2, 'ě', 0x13), (HidKey.Digit3, 'š', 0x14), (HidKey.Digit4, 'č', 0x15), (HidKey.Digit5, 'ř', 0x17), (HidKey.Digit6, 'ž', 0x16),
            (HidKey.Digit7, 'ý', 0x1A), (HidKey.Digit8, 'á', 0x1C), (HidKey.Digit9, 'í', 0x19), (HidKey.Digit0, 'é', 0x1D),
            (HidKey.OpenBracket, 'ú', 0x21), (HidKey.Semicolon, 'ů', 0x29), (HidKey.Y, 'z', 0x10), (HidKey.Z, 'y', 0x06),
        }) Assert.Equal(Stroke(character < 0x100 ? character : Unicode(character), code), Press(keyboard, key, character.ToString()));
        Assert.Equal(Stroke('2', 0x13), Press(On(Czech, HidKey.LeftShift), HidKey.Digit2, "2"));
    }

    [Fact]
    public void CzechLettersOnAnAmericanMacGoAsCharacters()
    {
        var keyboard = On(Us);
        foreach (var (key, character) in new (ushort, char)[] { (HidKey.Digit2, 'ě'), (HidKey.Digit7, 'ý'), (HidKey.Semicolon, 'ů') })
            Assert.Equal(Stroke(character < 0x100 ? character : Unicode(character), null), Press(keyboard, key, character.ToString()));
        // „z“ z české klávesnice se na americkém Macu stiskne tam, kde je.
        Assert.Equal(Stroke('z', 0x06), Press(keyboard, HidKey.Y, "z"));
    }

    /// <summary>AltGr drží na Macu pravý Option. Kde Mac píše znak s Option jinou klávesou, stiskne se ta, jinak jde znak sám.</summary>
    [Theory]
    [InlineData(HidKey.V, "@", 0x13)]
    [InlineData(HidKey.X, "#", 0x14)]
    [InlineData(HidKey.B, "{", 0x19)]
    [InlineData(HidKey.N, "}", 0x1D)]
    [InlineData(HidKey.F, "[", 0x21)]
    [InlineData(HidKey.G, "]", 0x1E)]
    [InlineData(HidKey.E, "€", 0x0F)]
    [InlineData(HidKey.Digit1, "~", 0x17)]
    [InlineData(HidKey.Q, "\\", null)]
    [InlineData(HidKey.W, "|", null)]
    public void AltGrCharactersOnACzechMac(ushort key, string character, int? code)
    {
        var keysym = character == "€" ? Unicode('€') : character[0];
        Assert.Equal(Stroke(keysym, (ushort?)code), Press(On(Czech, HidKey.RightOption), key, character));
        // Americký Mac je s Option nenapíše, jde tedy znak.
        if (key != HidKey.E) Assert.Equal(Stroke(keysym, null), Press(On(Us, HidKey.RightOption), key, character));
    }

    [Theory]
    [InlineData(Czech)]
    [InlineData("com.apple.keylayout.Czech-QWERTY")]
    [InlineData(Us)]
    public void ShortcutsWork(string layout)
    {
        Assert.Equal(Stroke('c', 0x08), Press(On(layout, HidKey.LeftCommand), HidKey.C, "c"));
        Assert.Equal(Stroke('c', 0x08), Press(On(layout, HidKey.LeftControl), HidKey.C, "c"));
        // Caps Lock ze zkratky nedělá zkratku se Shiftem.
        Assert.Equal(Stroke('c', 0x08), Press(On(layout, HidKey.LeftCommand), HidKey.C, "C"));
        Assert.Equal(Stroke('V', 0x09), Press(On(layout, HidKey.LeftCommand, HidKey.LeftShift), HidKey.V, "V"));
        // „z“ je pokaždé tam, kde ho má Mac, ať se tady píše na jakékoli klávesnici.
        var z = MacKeyMap.ForInputSource(layout)!.StrokeFor("z")!.Value.KeyCode;
        Assert.Equal(Stroke('z', z), Press(On(layout, HidKey.LeftCommand), HidKey.Y, "z"));
        Assert.Equal(Stroke('z', z), Press(On(layout, HidKey.LeftCommand), HidKey.Z, "z"));
    }

    /// <summary>Snímky obrazovky ⌘⇧3 až ⌘⇧6 fungují z české („4“) i americké („$“) klávesnice.</summary>
    [Theory]
    [InlineData(Czech)]
    [InlineData(Us)]
    public void ScreenshotShortcutsGoByTheKey(string layout)
    {
        foreach (var (key, characters, code) in new (ushort, string, ushort)[]
        {
            (HidKey.Digit3, "3#", 0x14), (HidKey.Digit4, "4$", 0x15), (HidKey.Digit5, "5%", 0x17), (HidKey.Digit6, "6^", 0x16),
        })
        {
            foreach (var character in characters)
                Assert.Equal(Stroke(character, code), Press(On(layout, HidKey.LeftCommand, HidKey.LeftShift), key, character.ToString()));
        }
        // Bez Shiftu napíše česká klávesnice „č“; na americkém Macu rozhodne místo.
        Assert.Equal((ushort)0x15, Press(On(layout, HidKey.LeftCommand), HidKey.Digit4, "č")?.KeyCode);
    }

    /// <summary>Levý Alt ve Windows znak nezmění. Klávesa jde s Option na Mac a keysym nese, co z ní Mac udělá.</summary>
    [Fact]
    public void LeftOptionIsLeftToTheMac()
    {
        Assert.Equal(Stroke(0xa1, 0x12), Press(On(Us, HidKey.LeftOption), HidKey.Digit1, "1"));
        Assert.Equal(Stroke(0xdf, 0x01), Press(On(Us, HidKey.LeftOption), HidKey.S, "s"));
        Assert.Equal(Stroke('@', 0x13), Press(On(Czech, HidKey.LeftOption), HidKey.Digit2, "ě"));
        // Pravý Alt na americké klávesnici také znak nezmění.
        Assert.Equal(Stroke(0xdf, 0x01), On(Us, HidKey.RightOption).Send(new(HidKey.S, KeyPhase.Down, "s", IsAltGrUnused: true)));
        // Option-e je na americkém Macu mrtvá klávesa: rozhoduje kód.
        Assert.Equal((ushort)0x0E, Press(On(Us, HidKey.LeftOption), HidKey.E, "e")?.KeyCode);
    }

    /// <summary>Rozložení „Čeština (QWERTY)“ má na AltGr právě to, co je na americké klávesnici bez něj.</summary>
    [Theory]
    [InlineData(0x2F, "[")]
    [InlineData(0x30, "]")]
    [InlineData(HidKey.Semicolon, ";")]
    [InlineData(HidKey.Slash, "/")]
    [InlineData(HidKey.Equal, "=")]
    public void AltGrCharacterThatMatchesTheUsKeyIsStillFinished(ushort key, string character)
    {
        Assert.Equal(Stroke(character[0], null), Press(On(Us, HidKey.RightOption), key, character));
        Assert.Equal(character[0], Press(On(Czech, HidKey.RightOption), key, character)?.Keysym);
    }

    [Fact]
    public void DeadKeyIsNotPressedBecauseItsLetterComesAsText()
    {
        var keyboard = On(Czech);
        Assert.Null(Press(keyboard, HidKey.Equal, null));
        Assert.Null(Press(On(Czech, HidKey.LeftShift), HidKey.Equal, null));
        Assert.Null(Press(On(Czech, HidKey.RightOption), HidKey.Digit2, ""));
        Assert.Equal([Stroke(0xf3, null), new(0xf3, null, false)], keyboard.Type("ó"));
        Assert.Equal([Stroke(Unicode('ň'), null), new(Unicode('ň'), null, false)], keyboard.Type("n\u030c"));
        // Ve zkratce mrtvá klávesa nic neskládá a rozhoduje místo.
        Assert.Equal((ushort)0x18, Press(On(Us, HidKey.LeftCommand), HidKey.Equal, null)?.KeyCode);
    }

    [Fact]
    public void HeldKeyRepeatsAsWhatItWasPressedAs()
    {
        var keyboard = On(Us, HidKey.LeftShift);
        Assert.Equal(Stroke('A', 0), keyboard.Send(new(HidKey.A, KeyPhase.Down, "A")));
        Assert.Null(keyboard.Send(new(HidKey.A, KeyPhase.Down, "A")));
        Assert.Null(keyboard.Send(new(HidKey.LeftShift, KeyPhase.Repeat, null)));
        Assert.Equal(new KeyStroke(X11Keysym.ShiftLeft, 0x38, false), keyboard.Send(new(HidKey.LeftShift, KeyPhase.Up, null)));
        Assert.Equal(Stroke('A', 0), keyboard.Send(new(HidKey.A, KeyPhase.Repeat, "a")));
        Assert.Equal(new KeyStroke('A', 0, false), keyboard.Send(new(HidKey.A, KeyPhase.Up, "a")));
        Assert.Null(keyboard.Send(new(HidKey.A, KeyPhase.Up, "a")));
    }

    [Fact]
    public void ReleaseAllLetsGoOfModifiersLast()
    {
        var keyboard = On(Us, HidKey.LeftCommand, HidKey.LeftShift);
        keyboard.Send(new(HidKey.C, KeyPhase.Down, "c"));
        Assert.Equal([new('C', 8, false), new(X11Keysym.ShiftLeft, 0x38, false), new(X11Keysym.SuperLeft, 0x37, false)], keyboard.ReleaseAll());
        Assert.Empty(keyboard.ReleaseAll());
        Assert.Equal(Stroke('c', 8), Press(keyboard, HidKey.C, "c"));
    }

    [Fact]
    public void KeysWithoutAMacCodeStayKeysymOnly()
    {
        var keyboard = On(Us);
        Assert.Equal(Stroke(0xff63, null), Press(keyboard, HidKey.Insert, null));
        Assert.Equal(Stroke(X11Keysym.CapsLock, null), Press(keyboard, HidKey.CapsLock, null));
        Assert.Null(Press(keyboard, 0x74, null));
        // Kana nemá keysym, ale kód ano.
        Assert.Equal(Stroke(X11Keysym.Void, 0x68), Press(keyboard, 0x90, null));
        // Mac, který šifrovaný vstup nebere, kód klávesy nedostane nikam zapsat.
        Assert.Equal(Stroke('a', null), Press(new(sendsKeyCodes: false), HidKey.A, "a"));
        Assert.Null(Press(new(sendsKeyCodes: false), 0x90, null));
    }

    /// <summary>S čínským vstupem klávesa „.“ píše „。“, znak „.“ zůstane tečkou.</summary>
    [Fact]
    public void WhatIsTypedKeyByKeyReachesAnInputMethodAsKeys()
    {
        var keyboard = On(Pinyin);
        Assert.Equal([null, (ushort)0x2C, (ushort)0x2C, null], keyboard.Type("?").Select(stroke => stroke.KeyCode));
        Assert.All(keyboard.Type("ok."), stroke => Assert.Null(stroke.KeyCode));
        Assert.All(keyboard.Type("。"), stroke => Assert.Null(stroke.KeyCode));
        keyboard.SourceChanged(Pinyin, isSecureInputActive: true);
        Assert.All(keyboard.Type("?"), stroke => Assert.Null(stroke.KeyCode));
    }

    [Fact]
    public void LayoutUnderAnInputMethodIsTheLastOneNamed()
    {
        var keyboard = new MacKeyboard();
        Assert.Same(MacKeyMap.Us, keyboard.Layout);
        keyboard.SourceChanged(Czech, false);
        keyboard.SourceChanged(Pinyin, false);
        Assert.True(keyboard.IsInputMethodOn);
        Assert.Same(MacKeyMap.ForInputSource(Czech), keyboard.Layout);
        keyboard.SourceChanged("", false);
        Assert.NotNull(keyboard.Layout);
        keyboard.SourceChanged("org.example.keylayout.Mine", false);
        Assert.False(keyboard.IsInputMethodOn);
        Assert.Null(keyboard.Layout);
    }

    [Fact]
    public void TypingLeavesHeldModifiersAlone()
    {
        Assert.Equal("+⇧ ! -⇧", MacTypingTests.Describe(On(Us).Type("!")));
        Assert.Equal("!", MacTypingTests.Describe(On(Us, HidKey.LeftShift).Type("!")));
    }

    [Fact]
    public void StrokeKnowsItsBlock()
    {
        var withCode = Stroke(0x63, 8);
        Assert.Equal(EncryptedInput.KeyCodeFlags, withCode.Flags);
        Assert.Equal(new EncryptedInput.KeyEvent(0x63, true, 0x28, 8), EncryptedInput.Parse(withCode.Block(5)));
        var keysymOnly = new KeyStroke(0x63, null, false);
        Assert.Equal(EncryptedInput.PlainFlags, keysymOnly.Flags);
        Assert.Equal(new EncryptedInput.KeyEvent(0x63, false), EncryptedInput.Parse(keysymOnly.Block(5)));
    }
}
