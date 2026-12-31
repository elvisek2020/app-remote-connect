// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopCore/MacTyping.swift), upraveno pro RemoteApps.

using System.Globalization;
using System.Text;
using Rfb.Core.Protocol;

namespace Rfb.Core.Keyboard;

/// <summary>Jedna klávesa dolů nebo nahoru, tak jak ji má dostat Mac.</summary>
/// <param name="KeyCode">Kód klávesy v macOS; null, když si ji Mac má podle keysymu najít sám.</param>
public readonly record struct KeyStroke(uint Keysym, ushort? KeyCode, bool IsDown)
{
    /// <summary>Příznaky pro <see cref="EncryptedInput.Message"/>.</summary>
    public byte Flags => KeyCode is null ? EncryptedInput.PlainFlags : EncryptedInput.KeyCodeFlags;

    /// <summary>Blok k zašifrování.</summary>
    public byte[] Block(uint elapsedMicroseconds) => KeyCode is { } code
        ? EncryptedInput.KeyBlock(Keysym, IsDown, elapsedMicroseconds, MacVirtualKeyCode.AnsiKeyboardType, code)
        : EncryptedInput.KeyBlock(Keysym, IsDown, elapsedMicroseconds);
}

/// <summary>
/// Píše text na Mac tak, jak by ho psala jeho klávesnice, i s modifikátory. Mac si klávesu ke keysymu najde sám, ale
/// stisk modifikátoru nepošle. Aplikace, která předává kódy kláves dál (virtuální stroj), by pak místo „!“ napsala „1“.
/// Modifikátor navíc na samotném Macu nevadí, ten se řídí keysymem.
/// </summary>
public static class MacTyping
{
    /// <param name="layout">Rozložení na Macu; u neznámého se počítá jen s tím, že velké písmeno chce Shift.</param>
    /// <param name="held">Keysymy, které jsou už dole; jejich modifikátory se znovu netisknou ani nepouštějí.</param>
    public static List<KeyStroke> Strokes(string text, MacKeyMap? layout, IReadOnlyCollection<uint> held)
    {
        var isShiftHeld = held.Contains(X11Keysym.ShiftLeft) || held.Contains(X11Keysym.ShiftRight);
        var isOptionHeld = held.Contains(X11Keysym.MetaLeft) || held.Contains(X11Keysym.MetaRight);
        List<KeyStroke> strokes = [];
        List<uint> pressed = [];
        var characters = StringInfo.GetTextElementEnumerator(text);
        while (characters.MoveNext())
        {
            var character = characters.GetTextElement();
            var key = layout?.StrokeFor(character);
            var needed = key?.Modifiers ?? (layout is null && IsCapital(character) ? KeyModifiers.LeftShift : KeyModifiers.None);
            List<uint> wanted = [];
            if (!isOptionHeld && needed.HasAny(KeyModifiers.Option)) wanted.Add(X11Keysym.MetaLeft);
            if (!isShiftHeld && needed.HasAny(KeyModifiers.Shift)) wanted.Add(X11Keysym.ShiftLeft);
            // Dokud další znaky chtějí stejné modifikátory, zůstávají dole.
            Release(keysym => !wanted.Contains(keysym));
            foreach (var keysym in wanted.Except(pressed)) strokes.Add(new(keysym, null, true));
            pressed = wanted;
            foreach (var keysym in X11Keysym.ForText(character))
            {
                strokes.Add(new(keysym, key?.KeyCode, true));
                strokes.Add(new(keysym, key?.KeyCode, false));
            }
        }
        Release(_ => true);
        return strokes;

        void Release(Predicate<uint> isDone)
        {
            for (var index = pressed.Count - 1; index >= 0; index--)
                if (isDone(pressed[index])) strokes.Add(new(pressed[index], null, false));
        }
    }

    private static bool IsCapital(string character) =>
        Rune.TryGetRuneAt(character, 0, out var rune) && rune.Utf16SequenceLength == character.Length
        && Rune.IsUpper(rune) && Rune.ToLowerInvariant(rune) != rune;
}
