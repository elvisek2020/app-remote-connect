// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopCore/Input.swift), upraveno pro RemoteApps.

namespace Rfb.Core.Keyboard;

/// <summary>Fyzické klávesy podle kódů USB HID (stránka 0x07). Určují místo na klávesnici, ne znak.</summary>
public static class HidKey
{
    public const ushort
        A = 0x04, B = 0x05, C = 0x06, D = 0x07, E = 0x08, F = 0x09, G = 0x0A, H = 0x0B, I = 0x0C, J = 0x0D, K = 0x0E, L = 0x0F, M = 0x10,
        N = 0x11, O = 0x12, P = 0x13, Q = 0x14, R = 0x15, S = 0x16, T = 0x17, U = 0x18, V = 0x19, W = 0x1A, X = 0x1B, Y = 0x1C, Z = 0x1D;

    public const ushort
        Digit1 = 0x1E, Digit2 = 0x1F, Digit3 = 0x20, Digit4 = 0x21, Digit5 = 0x22,
        Digit6 = 0x23, Digit7 = 0x24, Digit8 = 0x25, Digit9 = 0x26, Digit0 = 0x27;

    public const ushort
        Return = 0x28, Escape = 0x29, Backspace = 0x2A, Tab = 0x2B, Space = 0x2C, Hyphen = 0x2D, Equal = 0x2E, OpenBracket = 0x2F,
        CloseBracket = 0x30, Backslash = 0x31, NonUSPound = 0x32, Semicolon = 0x33, Quote = 0x34, GraveAccent = 0x35, Comma = 0x36,
        Period = 0x37, Slash = 0x38, CapsLock = 0x39, NonUSBackslash = 0x64, Application = 0x65;

    public const ushort
        F1 = 0x3A, F2 = 0x3B, F3 = 0x3C, F4 = 0x3D, F5 = 0x3E, F6 = 0x3F, F7 = 0x40, F8 = 0x41, F9 = 0x42, F10 = 0x43, F11 = 0x44, F12 = 0x45,
        F13 = 0x68, F14 = 0x69, F15 = 0x6A, F16 = 0x6B, F17 = 0x6C, F18 = 0x6D, F19 = 0x6E, F20 = 0x6F, F24 = 0x73;

    public const ushort
        PrintScreen = 0x46, ScrollLock = 0x47, Pause = 0x48, Insert = 0x49, Home = 0x4A, PageUp = 0x4B, Delete = 0x4C, End = 0x4D,
        PageDown = 0x4E, RightArrow = 0x4F, LeftArrow = 0x50, DownArrow = 0x51, UpArrow = 0x52;

    public const ushort
        KeypadNumLock = 0x53, KeypadSlash = 0x54, KeypadAsterisk = 0x55, KeypadHyphen = 0x56, KeypadPlus = 0x57, KeypadEnter = 0x58,
        Keypad1 = 0x59, Keypad2 = 0x5A, Keypad3 = 0x5B, Keypad4 = 0x5C, Keypad5 = 0x5D, Keypad6 = 0x5E, Keypad7 = 0x5F, Keypad8 = 0x60,
        Keypad9 = 0x61, Keypad0 = 0x62, KeypadPeriod = 0x63, KeypadEqual = 0x67;

    public const ushort
        LeftControl = 0xE0, LeftShift = 0xE1, LeftOption = 0xE2, LeftCommand = 0xE3,
        RightControl = 0xE4, RightShift = 0xE5, RightOption = 0xE6, RightCommand = 0xE7;

    /// <summary>Příznak, který klávesa drží, pokud je to modifikátor.</summary>
    public static KeyModifiers Modifier(ushort key) => key switch
    {
        LeftShift => KeyModifiers.LeftShift,
        RightShift => KeyModifiers.RightShift,
        LeftControl => KeyModifiers.LeftControl,
        RightControl => KeyModifiers.RightControl,
        LeftOption => KeyModifiers.LeftOption,
        RightOption => KeyModifiers.RightOption,
        LeftCommand => KeyModifiers.LeftCommand,
        RightCommand => KeyModifiers.RightCommand,
        _ => KeyModifiers.None,
    };
}

[Flags]
public enum KeyModifiers : ushort
{
    None = 0,
    LeftShift = 1 << 0,
    RightShift = 1 << 1,
    LeftControl = 1 << 2,
    RightControl = 1 << 3,
    LeftOption = 1 << 4,
    RightOption = 1 << 5,
    LeftCommand = 1 << 6,
    RightCommand = 1 << 7,
    CapsLock = 1 << 8,

    Shift = LeftShift | RightShift,
    Control = LeftControl | RightControl,
    Option = LeftOption | RightOption,
    Command = LeftCommand | RightCommand,
}

internal static class KeyModifiersExtensions
{
    public static bool HasAny(this KeyModifiers held, KeyModifiers wanted) => (held & wanted) != 0;
}

/// <summary>Stisk klávesy popsaný tak, jak ho vidí macOS.</summary>
/// <param name="Key">Null, když je známý jen znak.</param>
/// <param name="Characters">Co klávesa napsala i s modifikátory. Null u mrtvé klávesy nebo když to má rozhodnout Mac.</param>
/// <param name="CharactersIgnoringModifiers">Co by napsala jen se Shiftem.</param>
/// <param name="Modifiers">Držené modifikátory, bez této klávesy.</param>
public readonly record struct KeyEvent(
    ushort? Key, string? Characters = null, string? CharactersIgnoringModifiers = null, KeyModifiers Modifiers = KeyModifiers.None);
