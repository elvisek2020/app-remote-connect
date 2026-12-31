// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocolTests/ServerParserTests.swift, WireTests.swift, HostileInputTests.swift), upraveno pro RemoteApps.

using Rfb.Core.Desktop;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;
using static Rfb.Core.Tests.Protocol.ServerBytes;

namespace Rfb.Core.Tests.Protocol;

public class ServerMessageParserTests
{
    [Fact]
    public void ParsesEveryKind()
    {
        string[] expected =
        [
            "status(4)", "bell",
            "begin(1)", "layout(2)", "end",
            "begin(7)", "cursor(7,3:010203)@2,1", "cursor(7,0:)@0,0", "cursorPos(10,20)", "keyboard(com.apple.keylayout.ABC,True)",
            "ignored", "ignored", "ignored", "end",
            "begin(5)", "raw(16:", "zlib(300:", "ignored", "adaptive(2:0404)", "desktopSize(800x600)", "end",
            "skipped(03,13)", "pasteboard(42,True,16,3:aabbcc)",
            "begin(0)", "end",
            "begin(65535)", "raw(4:", "last", "end",
            "status(2)",
            "skipped(15,17)", "skipped(23,26)", "skipped(23,18)", $"skipped(51,{SystemInfo.Length})",
            "skipped(20,19)", "skipped(1e,30)", "skipped(22,66)", "skipped(22,140)", "skipped(22,37)", "skipped(22,18)",
        ];
        var events = Events(SampleStream, SampleStream.Length);
        Assert.Equal(expected.Length, events.Count);
        Assert.All(expected.Zip(events), pair => Assert.StartsWith(pair.First, pair.Second));
    }

    [Fact]
    public void SameEventsAtEveryChunking()
    {
        var reference = Events(SampleStream, SampleStream.Length);
        Assert.Equal(reference, Events(SampleStream, 1));
        for (var split = 1; split < SampleStream.Length; split++) Assert.Equal(reference, Events(SampleStream, split, SampleStream.Length));
        var random = new Random(7);
        for (var round = 0; round < 200; round++)
        {
            var sizes = Enumerable.Range(0, SampleStream.Length).Select(_ => random.Next(1, 98)).ToArray();
            Assert.Equal(reference, Events(SampleStream, sizes));
        }
    }

    [Fact]
    public void BadSystemInfoIsSteppedOver() =>
        // Délka uvnitř přesahuje zprávu; vlastní délka zprávy ji ale pořád ohraničuje.
        Assert.Equal(["skipped(51,27)", "bell"], Events([.. Hex("51 00 00000015 0001 00000009 00000000 00000000 00000099 aabbcc"), 2], 100));

    [Fact]
    public void ShortFieldInAFramedBodyDoesNotStallTheBuffer()
    {
        // Jméno rozložení klávesnice přesahuje svůj rámec; neohraničené čtení by na něj čekalo navždy.
        var stream = Join(Update(Rectangle(RfbEncoding.AppleKeyboardSource, Counted16(Hex("0001 0000")))), [2]);
        Assert.Equal(["begin(1)", "unusable", "end", "bell"], Events(stream, stream.Length));
    }

    [Fact]
    public void RekeyRectangleCarriesExactlyItsBody()
    {
        byte[] body = [.. Enumerable.Range(0, 36).Select(value => (byte)value)];
        var buffer = new InboundBuffer();
        buffer.Append([.. Update(Rectangle(RfbEncoding.AppleRekey, body)), 0xee, 0xee, 0xee]);
        var parser = new ServerMessageParser();
        Assert.True(parser.TryNext(buffer, out var began));
        Assert.Equal(new ServerEvent.UpdateBegan(1), began);
        Assert.True(parser.TryNext(buffer, out var next));
        Assert.Equal(body, Assert.IsType<RectangleBody.Rekey>(Assert.IsType<ServerEvent.Rectangle>(next).Body).WrappedKeys);
        // Co následuje, je šifrované a musí v bufferu zůstat netknuté.
        Assert.True(buffer.TryParse((ref WireReader reader) => reader.Rest(), out var rest));
        Assert.Equal([0xee, 0xee, 0xee], rest);
        Assert.True(parser.IsInsideUpdate);
        Assert.True(parser.TryNext(buffer, out var ended));
        Assert.IsType<ServerEvent.UpdateEnded>(ended);
        Assert.False(parser.IsInsideUpdate);
    }

    [Fact]
    public void ShortStatusIsSteppedOver() =>
        Assert.Equal(["skipped(14,6)", "status(4)"], Events(Join(Hex("14 00 0002 0001"), Status(MiscStatus.Heartbeat)), 100));

    [Theory]
    [InlineData("7f 00 00 00")] // neznámý typ
    [InlineData("03 000000 00100001")] // textová schránka
    [InlineData("1f 00 00 00 00000000 00000010 7fffffff")] // schránka
    [InlineData("1f 00 00 00 00000000 7fffffff 00000000")]
    [InlineData("1f 00 00 00 00000000 ffffffff ffffffff")]
    [InlineData("1e 000000 00000001 00001001")] // cíl tažení
    [InlineData("20 000000 00000001 00000001 06400001")] // tažení
    [InlineData("20 000000 00000001 06400001 00000001")]
    [InlineData("22 00 00000007")] // přenos souborů
    [InlineData("22 00 00014001")]
    [InlineData("51 00 01000001")] // informace o systému
    [InlineData("51 00 ffffffff")]
    [InlineData("0000 0001 0000 0000 0001 0001 00000005")] // kódování, o které nikdo nežádal
    [InlineData("0000 0001 0000 0000 0001 0001 00000006 7fffffff")] // zlib
    [InlineData("0000 0001 0000 0000 0001 0001 00000010 7fffffff")] // ZRLE
    [InlineData("0000 0001 0000 0000 0001 0001 000003f3 ffffffff")] // Adaptive
    [InlineData("0000 0001 0000 0000 0000 0000 00000450 00000001 40000000")] // kurzor
    [InlineData("0000 0001 0000 0000 ffff ffff 00000000")] // nezabalené pixely: 32bitový součin by přetekl
    [InlineData("0000 0001 0000 0000 8000 8000 00000000")] // …a tady by vyšel přesně nula
    public void UnreadableStreamIsRefusedBeforeWaitingForIt(string hex) =>
        Assert.Throws<MalformedException>(() => Events(Hex(hex), 100));

    [Fact]
    public void UnusableLayoutIsSteppedOver()
    {
        // Vzniká u Macu bez displeje, při přepnutí uživatele nebo odpojení displeje; další rozložení hned následuje.
        var ten = new Edges(0, 0, 10, 10);
        byte[][] bad =
        [
            Layout(10, 10, null, 0, []),
            Layout(0, 0, null, 0, [new(1, 1, ten, ten)]),
            Layout(10, 10, null, 0, [new(1, 1, default, default)]),
            Layout(10, 10, null, 0, [new(1, 1, ten, ten)], declaredCount: 26),
        ];
        foreach (var payload in bad)
        {
            var stream = Update(
                Rectangle(RfbEncoding.AppleDisplayLayout, Counted16(payload)), Rectangle(RfbEncoding.AppleDisplayLayout, Counted16(MixedLayout)));
            Assert.Equal(["begin(2)", "unusable", "layout(2)", "end"], Events(stream, stream.Length));
        }
    }

    [Fact]
    public void ManyMessagesInOneLargeAppend()
    {
        var events = Events([.. Enumerable.Range(0, 50_000).SelectMany(_ => Status(MiscStatus.Heartbeat))], int.MaxValue);
        Assert.Equal(50_000, events.Count);
    }

    /// <summary>Náhodné a poškozené proudy v náhodných kusech: buď události, nebo <see cref="MalformedException"/>, nic jiného.</summary>
    [Fact]
    public void RandomBytesNeverBreakTheParser()
    {
        byte[] types = [0x00, 0x02, 0x03, 0x14, 0x15, 0x1e, 0x1f, 0x20, 0x22, 0x23, 0x51];
        RfbEncoding[] encodings = Enum.GetValues<RfbEncoding>();
        var random = new Random(2026);
        int events = 0, refused = 0;
        for (var round = 0; round < 80_000; round++)
        {
            var stream = round % 2 == 0 ? Mutate(SampleStream, random) : Noise();
            var parser = new ServerMessageParser();
            var buffer = new InboundBuffer();
            try
            {
                for (var offset = 0; offset < stream.Length;)
                {
                    var size = Math.Min(random.Next(1, 200), stream.Length - offset);
                    buffer.Append(stream.AsSpan(offset, size));
                    offset += size;
                    while (parser.TryNext(buffer, out _)) events++;
                }
            }
            catch (MalformedException) { refused++; }
        }
        Assert.InRange(refused, 10_000, 70_000);
        Assert.True(events > 200_000, $"jen {events} událostí");

        // Čistý šum by skončil hned u prvního bajtu, proto začíná platným typem zprávy a kódováním.
        byte[] Noise()
        {
            var writer = new WireWriter();
            for (var part = random.Next(1, 6); part > 0; part--)
            {
                var type = types[random.Next(types.Length)];
                writer.U8(type);
                if (type == 0) writer.U8(0).U16(1).U64((ulong)random.NextInt64() & 0x003f_003f_003f_003f).I32((int)encodings[random.Next(encodings.Length)]);
                var noise = new byte[random.Next(60)];
                random.NextBytes(noise);
                // Většina délek má být malá, jinak by se jen čekalo na data.
                for (var index = 0; index < noise.Length; index++) if (random.Next(3) > 0) noise[index] = 0;
                writer.Bytes(noise);
            }
            return writer.ToArray();
        }
    }
}

public class DisplayLayoutTests
{
    private static DisplayLayout Read(byte[] payload) => Parse(payload, DisplayLayout.Parse);

    [Fact]
    public void ParsesMixedDensityCombinedLayout()
    {
        var layout = Read(MixedLayout);
        Assert.Equal(5, layout.Version);
        Assert.Null(layout.CurrentScreen);
        Assert.Equal(DisplayLayoutFlags.OnConsole, layout.Flags);
        Assert.Equal(new(4480, 1800), layout.Framebuffer);
        Assert.Equal(
            [
                new(4, 2, 1, new(0, 0, 1600, 900), new(0, 0, 3200, 1800), ScreenFlags.Main),
                new(1, 1, 1, new(1600, 0, 1280, 800), new(3200, 0, 1280, 800), ScreenFlags.None),
            ],
            layout.Screens);
    }

    [Fact]
    public void VirtualDisplayAtLoginWindow()
    {
        var layout = Read(Layout(2880, 1800, null, 0x15, [new(9, 2, new(0, 0, 900, 1440), new(0, 0, 1800, 2880), Flags: 5)]));
        Assert.Equal(DisplayLayoutFlags.OnVirtualDisplay | DisplayLayoutFlags.OnConsole | DisplayLayoutFlags.LoginWindow, layout.Flags);
        Assert.True(layout.Screens[0].Flags.HasFlag(ScreenFlags.DynamicVirtual));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-2)]
    public void DerivesDensityWhenMacStatesNone(double stated)
    {
        var layout = Read(Layout(1440, 900, 3, 4, [new(3, stated, new(0, 0, 900, 1440), new(0, 0, 900, 1440), Scale: 0.5)]));
        Assert.Equal(3u, layout.CurrentScreen);
        Assert.Equal((2, 0.5), (layout.Screens[0].Density, layout.Screens[0].ServerScale));
    }

    [Fact]
    public void KeepsFirstOfAMirrorSetAndDropsUnusableRecords()
    {
        var full = new Edges(0, 0, 1080, 1920);
        var layout = Read(Layout(1920, 1080, null, 4,
        [
            new(1, 1, full, full, Flags: 3), new(2, 1, full, full, Flags: 2), new(3, 1, default, default),
            new(4, 9, new(0, 1920, 100, 2020), new(0, 1920, 100, 2020)),
        ]));
        // Čtvrtý uvádí nemožnou hustotu, ale z rozměrů vychází 1, takže zůstane.
        Assert.Equal([(1u, 1d), (4u, 1d)], layout.Screens.Select(screen => (screen.Id, screen.Density)));
    }

    [Theory]
    [InlineData(0x5u, 0x5u)] // macOS 27 píše big-endian
    [InlineData(0x0500_0000u, 0x5u)]
    [InlineData(0x1000_0000u, 0x10u)]
    [InlineData(0x0000_0115u, 0x115u)] // co dává smysl, se neobrací, ani s neznámými bity
    [InlineData(0x0100_0001u, 0x0100_0001u)]
    public void FlagsInEitherByteOrder(uint raw, uint expected)
    {
        var ten = new Edges(0, 0, 10, 10);
        Assert.Equal((DisplayLayoutFlags)expected, Read(Layout(10, 10, null, raw, [new(1, 1, ten, ten)])).Flags);
    }

    [Fact]
    public void NegativeEdgesAreSigned() => Assert.Equal(
        new PixelRect(-1000, -500, 1000, 1000),
        Read(Layout(1000, 1000, null, 4, [new(1, 1, new(-500, -1000, 500, 0), new(0, 0, 1000, 1000))])).Screens[0].Points);

    [Fact]
    public void RejectsBadCountsAndSizes()
    {
        var ten = new Edges(0, 0, 10, 10);
        ScreenRecord[] one = [new(1, 1, ten, ten)];
        byte[][] bad =
        [
            new byte[10], Layout(10, 10, null, 0, []), Layout(10, 10, null, 0, one, 26), Layout(10, 10, null, 0, one, 2), Layout(0, 10, null, 0, one),
            Layout(10, 10, null, 0, [new(1, 1, default, default)]),
            // 65535 × 65535 by v 32 bitech přeteklo do záporu.
            Layout(65535, 65535, null, 4, [new(1, 1, new(0, 0, 2000, 2000), new(0, 0, 2000, 2000))]),
        ];
        Assert.All(bad, payload => Assert.Throws<MalformedException>(() => Read(payload)));
        // Tři 6K displeje vedle sebe se ještě vejdou.
        Read(Layout(18048, 3384, null, 4, [new(1, 2, new(0, 0, 1692, 9024), new(0, 0, 3384, 18048))]));
    }

    [Fact]
    public void LayoutsSurviveDamage() => Survives(MixedLayout, 4, data =>
    {
        var layout = Read(data);
        Assert.NotEmpty(layout.Screens);
        Assert.True((long)layout.Framebuffer.Width * layout.Framebuffer.Height <= DisplayLayout.MaximumFramebufferPixels);
    }, rounds: 4000);
}
