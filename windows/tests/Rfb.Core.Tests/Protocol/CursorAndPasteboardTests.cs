// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocolTests/InputAndPasteboardTests.swift, HostileInputTests.swift), upraveno pro RemoteApps.

using System.Text;
using Rfb.Core.Desktop;
using Rfb.Core.Pixels;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;
using static Rfb.Core.Tests.Protocol.ServerBytes;

namespace Rfb.Core.Tests.Protocol;

public class CursorCacheTests
{
    /// <summary>Tvar 2 × 2: pixely BGRX, za nimi zvlášť průhlednost.</summary>
    private static readonly byte[] Shape = [255, 0, 0, 99, 0, 255, 0, 99, 0, 0, 255, 99, 200, 100, 50, 99, 255, 128, 0, 255];

    private static CursorImage? Store(CursorCache cache, uint id, byte[] deflated, int width = 2, int height = 2, ushort x = 0, ushort y = 0) =>
        cache.Apply(id, new(x, y, (ushort)width, (ushort)height, RfbEncoding.AppleCursorImage), deflated);

    private static CursorImage? Select(CursorCache cache, uint id) => Store(cache, id, [], 0, 0);

    [Fact]
    public void StoresThenSelects()
    {
        var cache = new CursorCache();
        var image = Store(cache, 7, Deflate.Compress(Shape), x: 1)!;
        Assert.Equal((2, 2, 1, 0), (image.Width, image.Height, image.HotspotX, image.HotspotY));
        // Přednásobené rovinou průhlednosti; čtvrtý bajt pixelu se nebere.
        Assert.Equal([255, 0, 0, 255, 0, 128, 0, 128, 0, 0, 0, 0, 200, 100, 50, 255], image.Pixels);
        Assert.Same(image, Select(cache, 7));
        Assert.Null(Select(cache, 8));
    }

    [Fact]
    public void NewShapeUnderAnOldIdIsANewImage()
    {
        var cache = new CursorCache();
        var first = Store(cache, 7, Deflate.Compress(Shape));
        var second = Store(cache, 7, Deflate.Compress([1, .. Shape[1..]]));
        Assert.NotEqual(first, second);
        Assert.Same(second, Select(cache, 7));
    }

    [Fact]
    public void BadShapesAreSkippedWithoutDisturbingGoodOnes()
    {
        var cache = new CursorCache();
        var good = Store(cache, 1, Deflate.Compress(Shape));
        Assert.Null(Store(cache, 2, [1, 2, 3]));
        Assert.Null(Store(cache, 3, Deflate.Compress(Shape), 3, 3));
        Assert.Null(Store(cache, 4, Deflate.Compress(Shape), 4000, 4000));
        Assert.Null(Store(cache, 5, Deflate.Compress(Shape), 0, 2));
        Assert.Null(Store(cache, 6, Deflate.Compress(Shape), 1, 1));
        Assert.Same(good, Select(cache, 1));
    }

    [Fact]
    public void CacheIsBounded()
    {
        var cache = new CursorCache();
        var shape = Deflate.Compress(Shape);
        for (uint id = 0; id < 300; id++)
        {
            Store(cache, id, shape);
            // Desítka se pořád používá, takže přežije starší i novější sousedy.
            if (id > 10) Select(cache, 10);
        }
        Assert.Null(Select(cache, 0));
        Assert.Null(Select(cache, 11));
        Assert.NotNull(Select(cache, 10));
        Assert.NotNull(Select(cache, 299));
    }

    [Fact]
    public void LargeShapesStayWithinTheByteBudget()
    {
        var shape = Deflate.Compress(new byte[256 * 256 * 5]);
        Assert.True(shape.Length < 2048);
        var cache = new CursorCache();
        for (uint id = 0; id < 200; id++) Assert.NotNull(Store(cache, id, shape, 256, 256));
        // Do 16 MB se vejde 64 tvarů po 256 KB.
        Assert.Equal(Enumerable.Range(136, 64), Enumerable.Range(0, 200).Where(id => Select(cache, (uint)id) is not null));
        Assert.Null(Store(cache, 999, Deflate.Compress(new byte[257 * 257 * 5]), 257, 257));
    }

    [Fact]
    public void ShapesSurviveDamageAndAnySize()
    {
        var cache = new CursorCache();
        var shape = Deflate.Compress([.. new byte[32 * 32 * 4], .. Enumerable.Repeat((byte)0xff, 32 * 32)]);
        var random = new Random(8);
        for (var round = 0; round < 3000; round++)
        {
            var (width, height) = round % 2 == 0 ? (32, 32) : (random.Next(65536), random.Next(65536));
            if (Store(cache, (uint)round % 300, round % 3 == 0 ? shape : Mutate(shape, random), width, height) is { } image)
                Assert.Equal(image.Width * image.Height * 4, image.Pixels.Length);
        }
    }
}

public class PasteboardArchiveTests
{
    private const string Concealed = "org.nspasteboard.ConcealedType";

    private static PasteboardItem Item(params (string Name, byte[] Data)[] flavors) => new(flavors.ToDictionary(flavor => flavor.Name, flavor => flavor.Data));

    private static WireWriter Counted(WireWriter writer, string text) => writer.Bytes(Counted32(Encoding.UTF8.GetBytes(text)));

    /// <summary>Typ bez značek.</summary>
    private static WireWriter Flavor(WireWriter writer, string name, string data) => Counted(Counted(writer, name).U32(0).U32(0), data);

    private static PasteboardData Received(byte[] message)
    {
        var reader = new WireReader(message);
        reader.Skip(8);
        var uncompressed = reader.U32();
        return new(false, 0, (int)uncompressed, reader.Take((int)reader.U32()));
    }

    [Fact]
    public void TextRoundTrip()
    {
        var archive = PasteboardArchive.Encode([new("héllo wörld")]);
        Assert.Equal("0000000100000016", Hex(archive[..8]));
        Assert.Equal("héllo wörld", Assert.Single(PasteboardArchive.Decode(archive)).Text);
    }

    [Fact]
    public void EmptyClearsWithAnItemOfNoFlavors()
    {
        Assert.Equal([0, 0, 0, 0], PasteboardArchive.Encode([]));
        Assert.Equal([0, 0, 0, 0], PasteboardArchive.Encode([Item()]));
        Assert.Empty(PasteboardArchive.Decode([0, 0, 0, 0]));
        Assert.Empty(PasteboardArchive.Decode([]));
    }

    [Theory]
    [InlineData(Concealed)]
    [InlineData("org.nspasteboard.TransientType")]
    public void EmptyConfidentialMarkerIsKept(string marker)
    {
        var items = PasteboardArchive.Decode(Flavor(Flavor(new WireWriter().U32(2), marker, ""), PasteboardArchive.TextType, "tajné").ToArray());
        Assert.Empty(items[0].Representations[marker]);
        Assert.Equal(new ClipboardText("tajné", true), PasteboardArchive.Text(items));
    }

    [Fact]
    public void MarkerInAnotherItemStillMakesTheTextConfidential()
    {
        Assert.Equal(new ClipboardText("tajné", true), PasteboardArchive.Text([new("tajné"), Item((Concealed, []))]));
        Assert.Equal(new ClipboardText("běžné", false), PasteboardArchive.Text([Item(("public.png", [1])), new("běžné"), new("další")]));
        Assert.Null(PasteboardArchive.Text([Item((PasteboardArchive.TextType, [0xff, 0xfe]))]));
        Assert.Null(PasteboardArchive.Text([]));
    }

    [Fact]
    public void ConfidentialTextIsSentWithItsMarker()
    {
        var items = PasteboardArchive.Items(Received(PasteboardArchive.Message(new ClipboardText("tajné", true))));
        Assert.Equal(new ClipboardText("tajné", true), PasteboardArchive.Text(items));
        // Prázdnou značku by Mac vzal jako slib dat, která nikdy nepřijdou.
        Assert.NotEmpty(items[0].Representations[Concealed]);
        Assert.Equal(new ClipboardText("běžné", false), PasteboardArchive.Text(PasteboardArchive.Items(Received(PasteboardArchive.Message(new ClipboardText("běžné", false))))));
    }

    [Fact]
    public void MultipleItemsAndFlavorsWithTagsAndPromises()
    {
        var writer = Counted(new WireWriter().U32(2), PasteboardArchive.TextType).U32(0).U32(1);
        Counted(Counted(Counted(writer, "key"), "value"), "first");
        Flavor(writer, "public.png", "");
        Flavor(writer.U32(1), "com.example.blob", "\u0001\u0002\u0003");
        var items = PasteboardArchive.Decode(writer.ToArray());
        Assert.Equal(2, items.Count);
        Assert.Equal("first", items[0].Text);
        Assert.Single(items[0].Representations);
        Assert.Equal([1, 2, 3], Assert.Single(items[1].Representations, flavor => flavor.Key == "com.example.blob").Value);
    }

    [Fact]
    public void MessageFramesACompressedArchive()
    {
        var text = string.Concat(Enumerable.Repeat("paste ", 500));
        var message = PasteboardArchive.Message([new PasteboardItem(text)], 0x0a0b_0c0d);
        Assert.Equal("1f0000000a0b0c0d", Hex(message[..8]));
        var received = Received(message);
        Assert.Equal(message.Length - 16, received.Compressed.Length);
        Assert.True(received.Compressed.Length < received.UncompressedLength / 10);
        // Vyprázdněný, ale neukončený proud: na konci je synchronizační značka bez kontrolního součtu.
        Assert.Equal("0000ffff", Hex(message[^4..]));
        Assert.Equal(text, Assert.Single(PasteboardArchive.Items(received)).Text);
    }

    [Theory]
    [InlineData("7fffffff")]
    [InlineData("00000001 7fffffff")]
    [InlineData("00000001 00000001 41 00000000 7fffffff")]
    [InlineData("00000001 00000001 41 00000000 00000000 00000009 0102")]
    [InlineData("00000001 00000001 41 00000000 00000000 ffffffff 0102")]
    [InlineData("ffffffff")]
    [InlineData("0000")]
    public void HostileArchivesAreRejected(string hex) => Assert.Throws<MalformedException>(() => PasteboardArchive.Decode(Hex(hex)));

    [Fact]
    public void ReceivedDataMustInflateToTheStatedLength()
    {
        Assert.Throws<MalformedException>(() => PasteboardArchive.Items(new(false, 0, 4, Deflate.Compress(new byte[4000]))));
        Assert.Throws<MalformedException>(() => PasteboardArchive.Items(new(false, 0, 5000, Deflate.Compress(new byte[4000]))));
        // Prázdnou schránku Mac pošle jako nulovou délku a prázdný proud.
        Assert.Empty(PasteboardArchive.Items(new(false, 0, 0, Deflate.CompressSyncFlushed([]))));
        Assert.Empty(PasteboardArchive.Items(new(true, 0, 0, [])));
    }

    [Fact]
    public void NamelessTypesDoNotOverwriteOneAnother()
    {
        var writer = new WireWriter().U32(3);
        foreach (var (mime, data) in new[] { ("image/png", "1"), ("text/x-made-up", "2") })
            Counted(Counted(Counted(Counted(writer, "").U32(0).U32(1), "public.mime-type"), mime), data);
        Flavor(writer, PasteboardArchive.TextType, "text");
        var item = Assert.Single(PasteboardArchive.Decode(writer.ToArray()));
        Assert.Equal(3, item.Representations.Count);
        Assert.Equal("1"u8.ToArray(), item.Representations["dyn.public.mime-type=image/png"]);
        Assert.Equal("text", item.Text);
    }

    [Fact]
    public void OversizedPasteboardKeepsItsText()
    {
        // Náhodná data nejdou zabalit, takže 8 MB neprojde; text a malý obrázek ano.
        var noise = new byte[8 << 20];
        new Random(11).NextBytes(noise);
        var message = PasteboardArchive.Message([Item((PasteboardArchive.TextType, "caption"u8.ToArray()), ("public.tiff", noise), ("public.png", new byte[100]))]);
        Assert.True(message.Length <= PasteboardArchive.MaximumSentLength + 16);
        var sent = Assert.Single(PasteboardArchive.Items(Received(message)));
        Assert.Equal("caption", sent.Text);
        Assert.Equal(["public.png", PasteboardArchive.TextType], sent.Representations.Keys);
        // Samotný obrázek, který se nevejde, se odmítne; prázdná zpráva by schránku Macu vymazala.
        Assert.Throws<PasteboardTooLargeException>(() => PasteboardArchive.Message([Item(("public.tiff", noise))]));
        Assert.Throws<PasteboardTooLargeException>(() => PasteboardArchive.Message([Item((PasteboardArchive.TextType, noise))]));
    }

    [Fact]
    public void ArchivesSurviveDamage() => Survives(
        PasteboardArchive.Encode([Item((PasteboardArchive.TextType, "abc"u8.ToArray()), ("public.rtf", new byte[40]))]), 5,
        data =>
        {
            // Čekat tu není na co: archiv je celý, takže jediná dovolená chyba je MalformedException.
            try { PasteboardArchive.Decode(data); } catch (TruncatedException) { Assert.Fail("čekání na další data"); }
        }, rounds: 10_000);
}
