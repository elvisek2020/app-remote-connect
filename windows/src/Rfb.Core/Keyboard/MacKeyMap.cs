// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (RemoteDesktopCore/MacKeyMap.swift), upraveno pro RemoteApps.

using System.Collections.Concurrent;

namespace Rfb.Core.Keyboard;

/// <summary>Co píše která klávesa Macu v jednom z rozložení, která má macOS v sobě, na klávesnici ANSI.</summary>
public sealed class MacKeyMap
{
    /// <param name="KeyCode">Kód klávesy v macOS.</param>
    /// <param name="Modifiers">Levý Shift a levý Option, jeden z nich, nebo nic.</param>
    public readonly record struct Stroke(ushort KeyCode, KeyModifiers Modifiers);

    /// <param name="IsDead">Sama nic nenapíše, <paramref name="Text"/> přidá jako diakritiku k dalšímu písmenu.</param>
    private readonly record struct Key(string Text, bool IsDead);

    private const string InputSourcePrefix = "com.apple.keylayout.";
    private const char DeadMark = '◌';
    private const ushort SpaceKey = 49;

    private static readonly KeyModifiers[] Layers =
        [KeyModifiers.None, KeyModifiers.LeftShift, KeyModifiers.LeftOption, KeyModifiers.LeftShift | KeyModifiers.LeftOption];

    private static readonly Dictionary<string, string> Lines = ReadLines();
    private static readonly ConcurrentDictionary<string, MacKeyMap> Known = new();

    /// <summary>Po vrstvách podle modifikátorů, v nich podle kódu klávesy.</summary>
    private readonly Key[][] _keys;
    private readonly Dictionary<string, Stroke> _strokes = new() { [" "] = new(SpaceKey, KeyModifiers.None) };

    public static MacKeyMap Us { get; } = ForInputSource(InputSourcePrefix + "US")!;

    /// <summary>Rozložení podle názvu, který hlásí Mac. Null pro neznámé rozložení a pro metody vstupu.</summary>
    public static MacKeyMap? ForInputSource(string inputSource) =>
        inputSource.StartsWith(InputSourcePrefix, StringComparison.Ordinal) && Lines.TryGetValue(inputSource[InputSourcePrefix.Length..], out var line)
            ? Known.GetOrAdd(line, static text => new(text))
            : null;

    /// <summary>Metoda vstupu text skládá (čínština, japonština…) nad rozložením, které bylo zapnuté před ní.</summary>
    public static bool IsInputMethod(string inputSource) =>
        inputSource.Contains(".inputmethod.", StringComparison.Ordinal) || inputSource.EndsWith("PinyinKeyboard", StringComparison.Ordinal);

    private MacKeyMap(string line)
    {
        _keys = [.. line.Split('\t').Skip(1).Select(layer => layer.Split(' ').Select(Read).ToArray())];
        for (var layer = 0; layer < Layers.Length; layer++)
        {
            for (var code = 0; code < _keys[layer].Length; code++)
            {
                var (text, isDead) = _keys[layer][code];
                if (!isDead && X11Keysym.IsSingle(text)) _strokes.TryAdd(text, new((ushort)code, Layers[layer]));
            }
        }

        static Key Read(string key) => key.StartsWith(DeadMark) ? new(key[1..].Normalize(), true) : new(key.Normalize(), false);
    }

    /// <summary>Klávesa, která znak napíše s co nejméně modifikátory. Null, když na rozložení není nebo potřebuje mrtvou klávesu.</summary>
    public Stroke? StrokeFor(string character) => _strokes.TryGetValue(Composed(character), out var stroke) ? stroke : null;

    /// <summary>Klávesa, která text napíše právě s těmito modifikátory (Shift, Option); ta na místě
    /// <paramref name="preferred"/>, pokud to umí.</summary>
    /// <param name="isDead">Hledá se mrtvá klávesa, která text přidá k dalšímu písmenu.</param>
    public ushort? KeyFor(string text, KeyModifiers modifiers, ushort preferred, bool isDead = false)
    {
        if (text.Length == 0) return null;
        var layer = Layer(modifiers);
        var wanted = new Key(Composed(text), isDead);
        if (preferred < layer.Length && layer[preferred] == wanted) return preferred;
        if (text == " ") return SpaceKey;
        return Array.IndexOf(layer, wanted) is >= 0 and var code ? (ushort)code : null;
    }

    /// <summary>Znak, který klávesa s těmito modifikátory napíše; null pro mrtvou nebo prázdnou.</summary>
    public string? TextOf(ushort keyCode, KeyModifiers modifiers) =>
        Layer(modifiers) is var layer && keyCode < layer.Length && layer[keyCode] is { IsDead: false, Text.Length: > 0 } key ? key.Text : null;

    private Key[] Layer(KeyModifiers modifiers) =>
        _keys[(modifiers.HasAny(KeyModifiers.Shift) ? 1 : 0) + (modifiers.HasAny(KeyModifiers.Option) ? 2 : 0)];

    private static string Composed(string text) => X11Keysym.WellFormed(text).Normalize();

    /// <summary>Na řádku jsou názvy rozložení oddělené čárkou a čtyři vrstvy kláves oddělených mezerou (bez modifikátoru,
    /// Shift, Option, obojí). Kolečko před znakem značí mrtvou klávesu.</summary>
    private static Dictionary<string, string> ReadLines()
    {
        using var stream = typeof(MacKeyMap).Assembly.GetManifestResourceStream("MacKeyboardLayouts.txt")
            ?? throw new InvalidOperationException("V sestavení chybí rozložení klávesnic.");
        using var reader = new StreamReader(stream);
        var lines = new Dictionary<string, string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            foreach (var name in line[..line.IndexOf('\t')].Split(',')) lines[name] = line;
        }
        return lines;
    }
}
