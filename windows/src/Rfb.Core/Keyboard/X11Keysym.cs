// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopCore/X11Keysym.swift), upraveno pro RemoteApps.

using System.Globalization;
using System.Text;

namespace Rfb.Core.Keyboard;

/// <summary>
/// Převádí klávesy a znaky na keysymy, které nese RFB, podle tabulky Macu: Option jde jako Meta a Command jako Super
/// (Alt by dorazil jako Command). Znakem se tu rozumí jeden grafém v řetězci, protože může mít víc kódů.
/// </summary>
public static class X11Keysym
{
    public const uint BackSpace = 0xff08, Tab = 0xff09, Return = 0xff0d, Escape = 0xff1b, Delete = 0xffff;
    public const uint ShiftLeft = 0xffe1, ShiftRight = 0xffe2, ControlLeft = 0xffe3, ControlRight = 0xffe4, CapsLock = 0xffe5;
    /// <summary>Na Macu Option.</summary>
    public const uint MetaLeft = 0xffe7, MetaRight = 0xffe8;
    /// <summary>Na Macu Command.</summary>
    public const uint SuperLeft = 0xffeb, SuperRight = 0xffec;
    /// <summary>Žádný znak: pro klávesu, kterou určuje něco jiného.</summary>
    public const uint Void = 0xffffff;

    private const uint Unicode = 0x0100_0000;

    /// <summary>Keysym klávesy, která nemá znak nebo u které rozhoduje místo.</summary>
    public static uint? ForKey(ushort key) => key switch
    {
        HidKey.Return => Return,
        HidKey.Escape => Escape,
        HidKey.Backspace => BackSpace,
        HidKey.Delete => Delete,
        HidKey.Tab => Tab,
        HidKey.Space => 0x20,
        HidKey.LeftArrow => 0xff51,
        HidKey.UpArrow => 0xff52,
        HidKey.RightArrow => 0xff53,
        HidKey.DownArrow => 0xff54,
        HidKey.Home => 0xff50,
        HidKey.End => 0xff57,
        HidKey.PageUp => 0xff55,
        HidKey.PageDown => 0xff56,
        HidKey.Insert => 0xff63,
        HidKey.PrintScreen => 0xff61,
        HidKey.ScrollLock => 0xff14,
        HidKey.Pause => 0xff13,
        HidKey.Application => 0xff67,
        HidKey.CapsLock => CapsLock,
        HidKey.LeftShift => ShiftLeft,
        HidKey.RightShift => ShiftRight,
        HidKey.LeftControl => ControlLeft,
        HidKey.RightControl => ControlRight,
        HidKey.LeftOption => MetaLeft,
        HidKey.RightOption => MetaRight,
        HidKey.LeftCommand => SuperLeft,
        HidKey.RightCommand => SuperRight,
        HidKey.KeypadEnter => 0xff8d,
        HidKey.KeypadSlash => 0xffaf,
        HidKey.KeypadAsterisk => 0xffaa,
        HidKey.KeypadHyphen => 0xffad,
        HidKey.KeypadPlus => 0xffab,
        HidKey.KeypadPeriod => 0xffae,
        HidKey.KeypadEqual => 0xffbd,
        HidKey.KeypadNumLock => 0xff7f,
        HidKey.Keypad0 => 0xffb0,
        >= HidKey.F1 and <= HidKey.F12 => 0xffbe + (uint)(key - HidKey.F1),
        >= HidKey.F13 and <= HidKey.F24 => 0xffca + (uint)(key - HidKey.F13),
        >= HidKey.Keypad1 and <= HidKey.Keypad9 => 0xffb1 + (uint)(key - HidKey.Keypad1),
        _ => null,
    };

    /// <summary>Keysym znaku; null, když jich znak potřebuje víc (viz <see cref="ForText"/>) nebo žádný nemá.</summary>
    public static uint? ForCharacter(string character) => ForText(character) is [var keysym] ? keysym : null;

    /// <summary>
    /// Keysymy, které napíšou jeden znak. Znak z více kódů (písmeno s oddělenou diakritikou, emoji s odstínem pleti) se
    /// nejdřív složí a zbytek jde po jednom; vzdálený systém ho zase spojí. Mac čte keysym jako jednu jednotku UTF-16,
    /// takže znaky nad U+FFFF jdou jako dvě poloviny (👍 jako D83D a DC4D).
    /// </summary>
    public static IReadOnlyList<uint> ForText(string character)
    {
        // CR LF je jeden znak a jeden konec řádku.
        if (character == "\r\n") return [Return];
        var text = WellFormed(character);
        if (text.EnumerateRunes().Skip(1).Any()) text = text.Normalize();
        List<uint> keysyms = [];
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsBmp) { if (ForScalar((uint)rune.Value) is { } keysym) keysyms.Add(keysym); }
            else foreach (var unit in rune.ToString()) keysyms.Add(Unicode | unit);
        }
        return keysyms;
    }

    private static uint? ForScalar(uint scalar) => scalar switch
    {
        0x0a or 0x0d => Return,
        0x09 => Tab,
        0x08 => BackSpace,
        0x1b => Escape,
        0x7f => Delete,
        (>= 0x20 and <= 0x7e) or (>= 0xa0 and <= 0xff) => scalar,
        >= 0x100 => Unicode | scalar,
        _ => null,
    };

    /// <summary>
    /// Keysym pro stisk klávesy. Klávesy určené místem mají přednost před znakem. S Command nebo Control je to zkratka:
    /// velikost písmene se řídí Shiftem, protože server si Shift z velikosti odvozuje.
    /// </summary>
    public static uint? ForEvent(KeyEvent key)
    {
        if (key.Key is { } position && ForKey(position) is { } named) return named;
        var hasShift = key.Modifiers.HasAny(KeyModifiers.Shift);
        var us = key.Key is { } printing ? UsLayout(printing) : null;
        if (key.Modifiers.HasAny(KeyModifiers.Command | KeyModifiers.Control))
        {
            var letter = key.CharactersIgnoringModifiers is { Length: > 0 } text ? StringInfo.GetNextTextElement(text) : hasShift ? us?.Shifted : us?.Plain;
            if (letter is null) return null;
            return ForCharacter(hasShift ? letter.ToUpperInvariant() : letter.ToLowerInvariant());
        }
        if (key.Characters is { } characters && IsSingle(characters)) return ForCharacter(characters);
        if (us is not { } pair) return null;
        // Caps Lock mění jen písmena a Shift ho ruší.
        var capsApplies = key.Modifiers.HasAny(KeyModifiers.CapsLock) && char.IsAsciiLetter(pair.Plain[0]);
        return ForCharacter(hasShift != capsApplies ? pair.Shifted : pair.Plain);
    }

    /// <summary>Co píše klávesa na americké klávesnici, pro případ, že událost znak nenese.</summary>
    internal static (string Plain, string Shifted)? UsLayout(ushort key)
    {
        const string plain = "abcdefghijklmnopqrstuvwxyz1234567890", shifted = "ABCDEFGHIJKLMNOPQRSTUVWXYZ!@#$%^&*()";
        if (key is >= HidKey.A and <= HidKey.Digit0) return (plain[key - HidKey.A].ToString(), shifted[key - HidKey.A].ToString());
        return key switch
        {
            HidKey.Hyphen => ("-", "_"),
            HidKey.Equal => ("=", "+"),
            HidKey.OpenBracket => ("[", "{"),
            HidKey.CloseBracket => ("]", "}"),
            HidKey.Backslash => ("\\", "|"),
            HidKey.Semicolon => (";", ":"),
            HidKey.Quote => ("'", "\""),
            HidKey.GraveAccent => ("`", "~"),
            HidKey.Comma => (",", "<"),
            HidKey.Period => (".", ">"),
            HidKey.Slash => ("/", "?"),
            _ => null,
        };
    }

    internal static bool IsSingle(string text) => text.Length > 0 && StringInfo.GetNextTextElementLength(text) == text.Length;

    /// <summary>Bez osamocených polovin náhradních párů, na kterých by <see cref="string.Normalize()"/> spadlo.</summary>
    internal static string WellFormed(string text) =>
        text.EnumerateRunes().Contains(Rune.ReplacementChar) ? string.Concat(text.EnumerateRunes().Where(rune => rune != Rune.ReplacementChar)) : text;
}
