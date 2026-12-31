// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/ARDSessionCore.swift), upraveno pro RemoteApps.

using Rfb.Core.Desktop;

namespace Rfb.Core.Keyboard;

/// <summary>
/// Klávesnice jedné relace: pamatuje si, co je dole a jaké rozložení má Mac, a z kláves a textu dělá stisky pro Mac.
/// Není pro souběžné použití.
/// </summary>
/// <param name="sendsKeyCodes">False pro Mac, který nebere <see cref="Protocol.EncryptedInput"/>: stisky pak nesou jen keysym.</param>
public sealed class MacKeyboard(bool sendsKeyCodes = true)
{
    private readonly record struct Pressed(uint Keysym, ushort? KeyCode);

    /// <summary>V pořadí stisku.</summary>
    private readonly OrderedDictionary<ushort, Pressed> _down = [];

    /// <summary>Null u rozložení, které s macOS nechodí. Dokud ho Mac neohlásí, počítá se s americkým.</summary>
    public MacKeyMap? Layout { get; private set; } = MacKeyMap.Us;
    public bool IsInputMethodOn { get; private set; }
    /// <summary>Na Macu je kurzor v poli pro heslo.</summary>
    public bool IsSecureInputActive { get; private set; }

    /// <summary>Mac ohlásil zapnuté rozložení (<see cref="Protocol.RectangleBody.KeyboardSource"/>).</summary>
    public void SourceChanged(string inputSourceId, bool isSecureInputActive)
    {
        IsSecureInputActive = isSecureInputActive;
        IsInputMethodOn = MacKeyMap.IsInputMethod(inputSourceId);
        // Metoda vstupu píše nad rozložením, které bylo zapnuté před ní, a to už Mac nehlásí.
        if (!IsInputMethodOn && inputSourceId.Length > 0) Layout = MacKeyMap.ForInputSource(inputSourceId);
    }

    /// <summary>Stisk pro jednu klávesu; null, když se nemá nic poslat.</summary>
    public KeyStroke? Send(KeyInput input)
    {
        if (input.Phase == KeyPhase.Up)
        {
            // Pouští se to, co se stisklo, ať teď klávesa píše cokoli.
            return _down.Remove(input.Usage, out var released) ? new(released.Keysym, released.KeyCode, false) : null;
        }
        if (_down.TryGetValue(input.Usage, out var held))
        {
            // Mac sám drženou klávesu neopakuje. Opakovaný modifikátor (posílají ho Windows) by ale bral jako dvojí stisk.
            var repeats = input.Phase == KeyPhase.Repeat && HidKey.Modifier(input.Usage) == KeyModifiers.None && input.Usage != HidKey.CapsLock;
            return repeats ? new(held.Keysym, held.KeyCode, true) : null;
        }
        if (Translate(input) is not { } pressed) return null;
        _down[input.Usage] = pressed;
        return new(pressed.Keysym, pressed.KeyCode, true);
    }

    /// <summary>Stisky, které napíšou text.</summary>
    public IReadOnlyList<KeyStroke> Type(string text)
    {
        // Metoda vstupu skládá jen z kláves: tečka poslaná jako znak zůstane tečkou, klávesa napíše „。“.
        // Vložený text má naopak zůstat, jak je.
        var usesKeys = sendsKeyCodes && IsInputMethodOn && !IsSecureInputActive && text is [< (char)0x80];
        var strokes = MacTyping.Strokes(text, Layout, [.. _down.Values.Select(key => key.Keysym)]);
        return usesKeys ? strokes : [.. strokes.Select(stroke => stroke with { KeyCode = null })];
    }

    /// <summary>Pustí všechno, co je dole, od naposledy stisknutého; modifikátory tak drží déle než klávesy pod nimi.</summary>
    public IReadOnlyList<KeyStroke> ReleaseAll()
    {
        KeyStroke[] strokes = [.. _down.Values.Reverse().Select(key => new KeyStroke(key.Keysym, key.KeyCode, false))];
        _down.Clear();
        return strokes;
    }

    private Pressed? Translate(KeyInput input)
    {
        var held = _down.Keys.Aggregate(KeyModifiers.None, (all, key) => all | HidKey.Modifier(key));
        var typed = string.IsNullOrEmpty(input.Characters) ? null : input.Characters;
        var isShortcut = held.HasAny(KeyModifiers.Command | KeyModifiers.Control);
        // Psací klávesa beze znaku je ve Windows mrtvá a hotové písmeno přijde jako text; na Macu by se složilo podruhé.
        if (typed is null && !isShortcut && !held.HasAny(KeyModifiers.LeftOption) && IsPrinting(input.Usage)) return null;

        // Znak z AltGr je hotový. Levý Alt (a pravý tam, kde ho rozložení nepoužívá) znak nezmění, a co udělá Option, je tedy na Macu.
        var isAltGr = typed is not null && held.HasAny(KeyModifiers.RightOption) && !input.IsAltGrUnused;
        var isOptionLeftToMac = !isShortcut && !isAltGr && held.HasAny(KeyModifiers.Option);
        var key = new KeyEvent(input.Usage, isShortcut || isOptionLeftToMac ? null : typed, isShortcut && isAltGr ? null : typed, held);

        var code = MacVirtualKeyCode.ForEvent(key, Layout);
        // Do pole pro heslo bere Mac keysym, a tak v něm musí být to, co by Option na Macu napsal.
        if (isOptionLeftToMac) key = key with { Characters = code is { } pressed ? Layout?.TextOf(pressed, held) : typed };
        if (!sendsKeyCodes) code = null;
        return (X11Keysym.ForEvent(key) ?? (code is null ? null : X11Keysym.Void)) is { } keysym ? new(keysym, code) : null;
    }

    private static bool IsPrinting(ushort key) => X11Keysym.UsLayout(key) is not null || key is HidKey.NonUSPound or HidKey.NonUSBackslash;
}
