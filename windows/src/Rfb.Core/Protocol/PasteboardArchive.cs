// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/PasteboardArchive.swift), upraveno pro RemoteApps.

using System.Text;
using System.Text.Unicode;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;
using Rfb.Core.Wire;

namespace Rfb.Core.Protocol;

/// <summary>Do schránky Macu se nevejde ani samotný text.</summary>
public sealed class PasteboardTooLargeException() : Exception("Schránka je na odeslání do Macu příliš velká.");

/// <summary>Jedna položka schránky: data podle názvu typu (UTI).</summary>
public sealed record PasteboardItem(IReadOnlyDictionary<string, byte[]> Representations)
{
    public PasteboardItem(string text) : this(new Dictionary<string, byte[]> { [PasteboardArchive.TextType] = Encoding.UTF8.GetBytes(text) }) { }

    public string? Text =>
        Representations.TryGetValue(PasteboardArchive.TextType, out var data) && Utf8.IsValid(data) ? Encoding.UTF8.GetString(data) : null;
}

/// <summary>
/// Formát, ve kterém schránka cestuje: položky za sebou, v každé počet typů a u každého typu název, vyhrazené slovo,
/// značky klíč–hodnota a data. Všechny počty jsou 32bitové. Celé je to zabalené zlibem.
/// </summary>
public static class PasteboardArchive
{
    public const string TextType = "public.utf8-plain-text";
    private const string MarkerPrefix = "org.nspasteboard.";
    /// <summary>Kterými značkami správci hesel označují obsah, který nemá nikam dál.</summary>
    private static readonly string[] ConfidentialMarkers = [MarkerPrefix + "ConcealedType", MarkerPrefix + "TransientType"];

    /// <summary>Větší typy se při čtení přeskočí: zkopírovaný obrázek může mít mnoho megabajtů.</summary>
    private const int MaximumFlavorSize = 64 << 20;
    private const int MaximumName = 1024;
    private const int MaximumItems = 4096;
    /// <summary>Víc zabalených dat neposílá ani prohlížeč od Applu.</summary>
    public const int MaximumSentLength = 7 << 20;

    private static readonly HashSet<string> TextFlavors =
    [
        TextType, "public.utf16-plain-text", "public.utf16-external-plain-text", "public.plain-text", "NSStringPboardType",
    ];

    /// <summary>Prázdný seznam dá archiv, který schránku Macu vymaže.</summary>
    public static byte[] Encode(IReadOnlyList<PasteboardItem> items)
    {
        var writer = new WireWriter(256);
        var usable = items.Where(item => item.Representations.Count > 0).ToList();
        // Mazání je jedna položka bez typů. (Typ bez dat by Mac vzal jako slib.)
        if (usable.Count == 0) return writer.U32(0).ToArray();
        foreach (var item in usable)
        {
            // Typ bez dat je slib, že je dodáme později, a to nikdy neděláme.
            var flavors = item.Representations.Where(flavor => flavor.Value.Length > 0).OrderBy(flavor => flavor.Key, StringComparer.Ordinal).ToList();
            writer.U32((uint)flavors.Count);
            foreach (var (name, data) in flavors)
            {
                var encodedName = Encoding.UTF8.GetBytes(name);
                writer.U32((uint)encodedName.Length).Bytes(encodedName).U32(0).U32(0).U32((uint)data.Length).Bytes(data);
            }
        }
        return writer.ToArray();
    }

    /// <summary>Čte rozbalený archiv. Typy bez dat (sliby) vynechá.</summary>
    public static IReadOnlyList<PasteboardItem> Decode(ReadOnlySpan<byte> archive)
    {
        // Archiv je celý, takže čtení za konec je chyba, ne čekání.
        var reader = new WireReader(archive).Sub(archive.Length);
        List<PasteboardItem> items = [];
        while (!reader.IsAtEnd)
        {
            if (items.Count >= MaximumItems) throw new MalformedException("schránka má příliš mnoho položek");
            var flavorCount = reader.U32();
            // Každý typ zabere aspoň šestnáct bajtů, takže víc jich tu být nemůže.
            if (flavorCount > reader.Remaining / 16 + 1) throw new MalformedException($"položka schránky uvádí {flavorCount} typů");
            var representations = new Dictionary<string, byte[]>();
            for (var flavor = 0; flavor < flavorCount; flavor++)
            {
                var name = Encoding.UTF8.GetString(reader.Span(reader.Length32(MaximumName, "název typu ve schránce")));
                reader.Skip(4);
                var tagCount = reader.U32();
                if (tagCount > reader.Remaining / 8 + 1) throw new MalformedException($"typ ve schránce uvádí {tagCount} značek");
                for (var index = 0; index < tagCount; index++)
                {
                    var tagClass = reader.Span(reader.Length32(MaximumName, "druh značky ve schránce"));
                    var tag = reader.Span(reader.Length32(int.MaxValue, "značka ve schránce"));
                    // Dynamický typ přijde beze jména, jen se značkami; pod prázdným jménem by se jich víc přepsalo.
                    if (name.Length == 0 && tag.Length is > 0 and <= MaximumName && !tagClass.IsEmpty)
                        name = $"dyn.{Encoding.UTF8.GetString(tagClass)}={Encoding.UTF8.GetString(tag)}";
                }
                var length = reader.Length32(int.MaxValue, "data ve schránce");
                var isWanted = name.Length > 0 && !representations.ContainsKey(name);
                if (isWanted && length is > 0 and <= MaximumFlavorSize) representations[name] = reader.Take(length);
                // RemoteApps: značka (důvěrné, dočasné) platí už tím, že tu je, i prázdná.
                else if (isWanted && length == 0 && name.StartsWith(MarkerPrefix, StringComparison.Ordinal)) representations[name] = [];
                else reader.Skip(length);
            }
            if (representations.Count > 0) items.Add(new(representations));
        }
        return items;
    }

    /// <summary>Celá zpráva, která obsah vloží do schránky Macu. Dokud se nevejde, vynechává největší typ, který není text.</summary>
    /// <exception cref="PasteboardTooLargeException">Nevejde se ani text.</exception>
    public static byte[] Message(IReadOnlyList<PasteboardItem> items, uint token = 0)
    {
        var archive = Encode(items);
        var compressed = Deflate.CompressSyncFlushed(archive);
        while (compressed.Length > MaximumSentLength)
        {
            var (owner, largest) = items
                .SelectMany(item => item.Representations.Where(flavor => !TextFlavors.Contains(flavor.Key)).Select(flavor => (item, flavor)))
                .DefaultIfEmpty()
                .MaxBy(candidate => candidate.flavor.Value?.Length);
            if (owner is null) throw new PasteboardTooLargeException();
            items = [.. items.Select(item => ReferenceEquals(item, owner) ? new(item.Representations.Where(flavor => flavor.Key != largest.Key).ToDictionary()) : item)];
            // Prázdná zpráva by schránku Macu vymazala, a to uživatel také nekopíroval.
            if (items.All(item => item.Representations.Count == 0)) throw new PasteboardTooLargeException();
            archive = Encode(items);
            compressed = Deflate.CompressSyncFlushed(archive);
        }
        return new WireWriter(16 + compressed.Length).U8(ClientMessageType.PasteboardData).Zeros(3)
            .U32(token).U32((uint)archive.Length).U32((uint)compressed.Length).Bytes(compressed).ToArray();
    }

    /// <summary>Text pro schránku Macu. Důvěrný dostane značku, podle které ho správci schránky neukládají.</summary>
    public static byte[] Message(ClipboardText text)
    {
        var item = new PasteboardItem(text.Text);
        // Značka nesmí být prázdná: typ bez dat by Mac vzal jako slib.
        return Message([text.IsConfidential ? new(new Dictionary<string, byte[]>(item.Representations) { [ConfidentialMarkers[0]] = [1] }) : item]);
    }

    /// <summary>Rozbalí a přečte, co Mac poslal.</summary>
    public static IReadOnlyList<PasteboardItem> Items(PasteboardData data)
    {
        // Prázdná schránka přijde s nulovou délkou a pár bajty prázdného proudu.
        if (data.IsPromisesOnly || data.UncompressedLength <= 0) return [];
        byte[] archive;
        try
        {
            archive = InflateStream.InflateWhole(data.Compressed, data.UncompressedLength);
        }
        catch (CompressionException error)
        {
            throw new MalformedException($"schránku nejde rozbalit: {error.Failure}");
        }
        return archive.Length == data.UncompressedLength
            ? Decode(archive)
            : throw new MalformedException($"schránka má po rozbalení {archive.Length} B místo {data.UncompressedLength} B");
    }

    /// <summary>První text ve schránce, nebo null, když v ní žádný není.</summary>
    public static ClipboardText? Text(IReadOnlyList<PasteboardItem> items) =>
        items.Select(item => item.Text).FirstOrDefault(text => text is not null) is { } text
            ? new(text, items.Any(item => ConfidentialMarkers.Any(item.Representations.ContainsKey)))
            : null;
}
