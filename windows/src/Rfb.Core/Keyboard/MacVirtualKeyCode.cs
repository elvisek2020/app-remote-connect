// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/MacVirtualKeyCode.swift), upraveno pro RemoteApps.

using System.Collections.Frozen;

namespace Rfb.Core.Keyboard;

/// <summary>Kódy kláves v macOS (<c>kVK_*</c>) pro fyzické klávesy.</summary>
public static class MacVirtualKeyCode
{
    /// <summary>Typ klávesnice (<c>kKeyboardANSI</c>), který se posílá vedle kódu klávesy.</summary>
    public const ushort AnsiKeyboardType = 0x28;

    /// <summary>Kód klávesy na tomto místě; null, když ji Mac nemá. Chybí i Insert (na Macu Help), který Mac zahazuje,
    /// a Caps Lock, který bere podle keysymu.</summary>
    public static ushort? ForKey(ushort key) => Table.TryGetValue(key, out var code) ? code : null;

    /// <summary>
    /// Klávesa, kterou na Macu s tímto rozložením stisknout. Null, když tam totéž žádná neudělá a znak musí jít sám.
    ///
    /// Význam dává kódu rozložení na Macu a klávesnice tady může mít jiné. Stiskne se proto ta, která tam s drženými
    /// modifikátory napíše totéž; ta na stejném místě, pokud to umí. Mrtvá klávesa se hledá podle diakritiky.
    /// Ve zkratce rozhoduje znak bez modifikátorů, a kde ho rozložení Macu nemá (⌘ a azbuka), rozhoduje místo.
    /// Místo rozhoduje i u neznámého rozložení (<paramref name="layout"/> je null).
    /// </summary>
    public static ushort? ForEvent(KeyEvent key, MacKeyMap? layout)
    {
        if (key.Key is not { } physical || ForKey(physical) is not { } position) return null;
        if (layout is null || physical is (>= HidKey.KeypadNumLock and <= HidKey.KeypadPeriod) or HidKey.KeypadEqual) return position;
        var held = key.Modifiers;
        var hasShift = held.HasAny(KeyModifiers.Shift);
        // RemoteApps: ⌘⇧3 až ⌘⇧6 jsou snímky obrazovky a macOS je pozná podle klávesy. Klávesnice s jinými znaky
        // na číslicích by jinak poslala něco úplně jiného.
        if (hasShift && held.HasAny(KeyModifiers.Command) && physical is >= HidKey.Digit3 and <= HidKey.Digit6) return position;

        var isDead = false;
        var typed = key.Characters;
        if (held.HasAny(KeyModifiers.Command | KeyModifiers.Control) || (typed is null && held.HasAny(KeyModifiers.Option)))
        {
            // Co z klávesy udělá Option, je na Macu.
            held &= ~KeyModifiers.Option;
            typed = hasShift ? key.CharactersIgnoringModifiers?.ToUpperInvariant() : key.CharactersIgnoringModifiers?.ToLowerInvariant();
        }
        else if (typed is null)
        {
            typed = key.CharactersIgnoringModifiers;
            isDead = true;
        }
        else
        {
            return layout.KeyFor(typed, held, position);
        }
        if (typed is null || !X11Keysym.IsSingle(typed)) return position;
        if (layout.KeyFor(typed, held, position, isDead) is { } code) return code;
        return isDead || layout.StrokeFor(typed) is null ? position : null;
    }

    private static readonly FrozenDictionary<ushort, ushort> Table = new Dictionary<ushort, ushort>
    {
        [HidKey.A] = 0x00, [HidKey.S] = 0x01, [HidKey.D] = 0x02, [HidKey.F] = 0x03, [HidKey.H] = 0x04, [HidKey.G] = 0x05,
        [HidKey.Z] = 0x06, [HidKey.X] = 0x07, [HidKey.C] = 0x08, [HidKey.V] = 0x09, [HidKey.B] = 0x0B, [HidKey.Q] = 0x0C,
        [HidKey.W] = 0x0D, [HidKey.E] = 0x0E, [HidKey.R] = 0x0F, [HidKey.Y] = 0x10, [HidKey.T] = 0x11, [HidKey.O] = 0x1F,
        [HidKey.U] = 0x20, [HidKey.I] = 0x22, [HidKey.P] = 0x23, [HidKey.L] = 0x25, [HidKey.J] = 0x26, [HidKey.K] = 0x28,
        [HidKey.N] = 0x2D, [HidKey.M] = 0x2E,

        [HidKey.Digit1] = 0x12, [HidKey.Digit2] = 0x13, [HidKey.Digit3] = 0x14, [HidKey.Digit4] = 0x15, [HidKey.Digit6] = 0x16,
        [HidKey.Digit5] = 0x17, [HidKey.Digit9] = 0x19, [HidKey.Digit7] = 0x1A, [HidKey.Digit8] = 0x1C, [HidKey.Digit0] = 0x1D,

        [HidKey.Equal] = 0x18, [HidKey.Hyphen] = 0x1B, [HidKey.CloseBracket] = 0x1E, [HidKey.OpenBracket] = 0x21,
        [HidKey.Return] = 0x24, [HidKey.Quote] = 0x27, [HidKey.Semicolon] = 0x29, [HidKey.Backslash] = 0x2A,
        [HidKey.NonUSPound] = 0x2A, [HidKey.Comma] = 0x2B, [HidKey.Slash] = 0x2C, [HidKey.Period] = 0x2F,
        [HidKey.Tab] = 0x30, [HidKey.Space] = 0x31, [HidKey.GraveAccent] = 0x32, [HidKey.Backspace] = 0x33,
        [HidKey.Escape] = 0x35, [HidKey.NonUSBackslash] = 0x0A,

        // Japonská klávesnice: _, ¥, かな a 英数
        [0x87] = 0x5E, [0x89] = 0x5D, [0x90] = 0x68, [0x91] = 0x66,

        [HidKey.RightCommand] = 0x36, [HidKey.LeftCommand] = 0x37, [HidKey.LeftShift] = 0x38,
        [HidKey.LeftOption] = 0x3A, [HidKey.LeftControl] = 0x3B, [HidKey.RightShift] = 0x3C,
        [HidKey.RightOption] = 0x3D, [HidKey.RightControl] = 0x3E,

        [HidKey.F1] = 0x7A, [HidKey.F2] = 0x78, [HidKey.F3] = 0x63, [HidKey.F4] = 0x76, [HidKey.F5] = 0x60,
        [HidKey.F6] = 0x61, [HidKey.F7] = 0x62, [HidKey.F8] = 0x64, [HidKey.F9] = 0x65, [HidKey.F10] = 0x6D,
        [HidKey.F11] = 0x67, [HidKey.F12] = 0x6F, [HidKey.F13] = 0x69, [HidKey.F14] = 0x6B, [HidKey.F15] = 0x71,
        [HidKey.F16] = 0x6A, [HidKey.F17] = 0x40, [HidKey.F18] = 0x4F, [HidKey.F19] = 0x50, [HidKey.F20] = 0x5A,

        [HidKey.Application] = 0x6E, [HidKey.Home] = 0x73, [HidKey.PageUp] = 0x74, [HidKey.Delete] = 0x75,
        [HidKey.End] = 0x77, [HidKey.PageDown] = 0x79, [HidKey.LeftArrow] = 0x7B, [HidKey.RightArrow] = 0x7C,
        [HidKey.DownArrow] = 0x7D, [HidKey.UpArrow] = 0x7E,

        [HidKey.KeypadPeriod] = 0x41, [HidKey.KeypadAsterisk] = 0x43, [HidKey.KeypadPlus] = 0x45,
        [HidKey.KeypadNumLock] = 0x47, [HidKey.KeypadSlash] = 0x4B, [HidKey.KeypadEnter] = 0x4C,
        [HidKey.KeypadHyphen] = 0x4E, [HidKey.KeypadEqual] = 0x51,
        [HidKey.Keypad0] = 0x52, [HidKey.Keypad1] = 0x53, [HidKey.Keypad2] = 0x54, [HidKey.Keypad3] = 0x55, [HidKey.Keypad4] = 0x56,
        [HidKey.Keypad5] = 0x57, [HidKey.Keypad6] = 0x58, [HidKey.Keypad7] = 0x59, [HidKey.Keypad8] = 0x5B, [HidKey.Keypad9] = 0x5C,
    }.ToFrozenDictionary();
}
