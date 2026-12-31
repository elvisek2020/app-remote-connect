// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocolTests/HandshakeTests.swift, EncryptedInputTests.swift, InputAndPasteboardTests.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using Rfb.Core.Desktop;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;
using static Rfb.Core.Tests.Protocol.ServerBytes;

namespace Rfb.Core.Tests.Protocol;

public class ClientMessageTests
{
    [Fact]
    public void ViewerInfoMatchesAppleViewer() => Assert.Equal(
        "2100003e" + "0001" + "00000002" + "00000006" + "00000001" + "00000000" + "0000001a" + "00000006" + "00000002"
            + "b0000c0390000000000040000000000000000000000000000000000000000000",
        Hex(ClientMessage.ViewerInfo()));

    [Fact]
    public void FixedControlMessages()
    {
        Assert.Equal("120000010001000100000001", Hex(ClientMessage.StartEncryption()));
        Assert.Equal("1200000200010000", Hex(ClientMessage.EnableInboundDecryption()));
        Assert.Equal("0a000001", Hex(ClientMessage.SetMode(ViewerMode.Control)));
        Assert.Equal("1500000100000000", Hex(ClientMessage.AutoPasteboard(true)));
        Assert.Equal("1500000200000000", Hex(ClientMessage.AutoPasteboard(false)));
        Assert.Equal("0b000000deadbeef", Hex(ClientMessage.PasteboardFetch(0xdead_beef)));
        Assert.Equal("0d01000000000000", Hex(ClientMessage.SetDisplay(null)));
        Assert.Equal("0d00000000000004", Hex(ClientMessage.SetDisplay(4)));
        Assert.Equal("08003fe0000000000000", Hex(ClientMessage.SetServerScaling(0.5)));
        Assert.Equal("81", Hex(ClientMessage.ClientInit(ClientInitFlags.Shared | ClientInitFlags.Extended)));
        foreach (var factor in new[] { 0, -1, 1.5, double.NaN }) Assert.Throws<ArgumentOutOfRangeException>(() => ClientMessage.SetServerScaling(factor));
    }

    [Fact]
    public void StandardRfbMessages()
    {
        Assert.Equal("000000002018000100ff00ff00ff100800000000", Hex(ClientMessage.SetPixelFormat(PixelFormat.Bgrx)));
        Assert.Equal("020000030000000600000451ffffff20", Hex(ClientMessage.SetEncodings([RfbEncoding.Zlib, RfbEncoding.AppleDisplayLayout, RfbEncoding.LastRect])));
        Assert.Equal("03010001000200030004", Hex(ClientMessage.FramebufferUpdateRequest(true, 1, 2, 3, 4)));
        Assert.Equal("040100000000ff0d", Hex(ClientMessage.KeyEvent(0xff0d, true)));
        Assert.Equal("0502012c0005", Hex(ClientMessage.PointerEvent(2, 300, 5)));
    }

    [Fact]
    public void StandardListsNameNoCodecWeCannotDecode()
    {
        Assert.Equal(RfbEncoding.Zlib, EncodingLists.StandardFull[^1]);
        Assert.Equal([RfbEncoding.AppleAdaptive, RfbEncoding.Zlib], EncodingLists.StandardAdaptive.TakeLast(2));
        Assert.DoesNotContain(EncodingLists.StandardFull.Concat(EncodingLists.StandardAdaptive), item => item is RfbEncoding.Zrle or RfbEncoding.AppleMediaStream);
    }

    [Fact]
    public void AutoFramebufferUpdateIntervals()
    {
        Assert.Equal("09000001000000000000000008000600", Hex(ClientMessage.AutoFramebufferUpdate(TimeSpan.Zero, 2048, 1536)));
        Assert.Equal("09000001000f42400000000000010001", Hex(ClientMessage.AutoFramebufferUpdate(TimeSpan.FromSeconds(1), 1, 1)));
        Assert.Equal("09000001ffffffff0000000000010001", Hex(ClientMessage.AutoFramebufferUpdate(null, 1, 1)));
        Assert.Equal("09000001fffffffe0000000000010001", Hex(ClientMessage.AutoFramebufferUpdate(TimeSpan.MaxValue, 1, 1)));
        Assert.Equal("09000001000000000000000000010001", Hex(ClientMessage.AutoFramebufferUpdate(TimeSpan.FromSeconds(-1), 1, 1)));
    }

    [Fact]
    public void ScrollCarriesDistanceInEveryForm()
    {
        var message = ClientMessage.Scroll(40, -25, 640, 480);
        Assert.Equal(58, message.Length);
        Assert.Equal(
            "17000036" + "0001" + "000b" + "0004fffe0000" + "00040000fffd800000000000" + "00000028ffffffe700000000"
                + "000000000000000000000000" + "00000002" + "028001e0",
            Hex(message));
        Assert.Equal(0, ClientMessage.Scroll(10, 10, 0, 0, isContinuous: false)[^5]);
    }

    [Fact]
    public void ScrollClampsInsteadOfWrapping()
    {
        var reader = new WireReader(ClientMessage.Scroll(int.MaxValue, int.MinValue, 0, 0));
        reader.Skip(8);
        Assert.Equal((short.MaxValue, short.MinValue, (short)0), (reader.I16(), reader.I16(), reader.I16()));
        Assert.Equal((int.MaxValue, int.MinValue, 0), (reader.I32(), reader.I32(), reader.I32()));
        Assert.Equal((int.MaxValue, int.MinValue, 0), (reader.I32(), reader.I32(), reader.I32()));
    }

    [Fact]
    public void ButtonMaskUsesAppleNumbering()
    {
        Assert.Equal(0, ClientMessage.ButtonMask(PointerButtons.None));
        Assert.Equal(1, ClientMessage.ButtonMask(PointerButtons.Left));
        Assert.Equal(2, ClientMessage.ButtonMask(PointerButtons.Right));
        Assert.Equal(4, ClientMessage.ButtonMask(PointerButtons.Middle));
        Assert.Equal(3, ClientMessage.ButtonMask(PointerButtons.Left | PointerButtons.Right | (PointerButtons)8));
    }
}

/// <summary>Bloky proti dvěma, které poslala aplikace Screen Sharing do macOS 27.0.1.</summary>
public class EncryptedInputTests
{
    /// <summary>Levé tlačítko v (1914, 140), 159 218 µs po předchozí události.</summary>
    private static readonly byte[] RecordedPointer = Hex("00 00 00 00 00 00 00 02 6d f2 ff 01 07 7a 00 8c");
    /// <summary>„c“ dolů 1 595 257 µs po předchozí události, typ klávesnice 0x5b, kód klávesy 8.</summary>
    private static readonly byte[] RecordedKey = Hex("ff 01 00 00 00 63 00 18 57 79 00 00 00 5b 00 08");

    [Fact]
    public void BlocksMatchScreenSharing()
    {
        Assert.Equal(RecordedPointer, EncryptedInput.PointerBlock(1, 1914, 140, 159_218));
        Assert.Equal(new EncryptedInput.PointerEvent(1, 1914, 140), EncryptedInput.Parse(RecordedPointer));
        Assert.Equal(RecordedKey, EncryptedInput.KeyBlock(0x63, true, 1_595_257, 0x5b, 0x08));
        Assert.Equal(new EncryptedInput.KeyEvent(0x63, true, 0x5b, 0x08), EncryptedInput.Parse(RecordedKey));
    }

    [Fact]
    public void KeysymOnlyBlockLeavesTheTrailingSixBytesZero()
    {
        var block = EncryptedInput.KeyBlock(0x63, true, 1_595_257);
        Assert.Equal([.. RecordedKey[..10], 0, 0, 0, 0, 0, 0], block);
        Assert.Equal(new EncryptedInput.KeyEvent(0x63, true), EncryptedInput.Parse(block));
    }

    [Fact]
    public void BlocksReadBackAsWhatWasPutIn()
    {
        foreach (var (mask, x, y, elapsed) in new (byte, ushort, ushort, uint)[]
            { (0, 0, 0, 0), (1, 10, 20, 1), (5, 0xffff, 0xffff, uint.MaxValue), (2, 0x1234, 0xabcd, 16_667) })
        {
            var block = EncryptedInput.PointerBlock(mask, x, y, elapsed);
            Assert.Equal(EncryptedInput.BlockLength, block.Length);
            Assert.Equal(new EncryptedInput.PointerEvent(mask, x, y), EncryptedInput.Parse(block));
            Assert.Equal(elapsed, BinaryPrimitives.ReadUInt32BigEndian(block.AsSpan(6)));
        }
        // Značka myši uvnitř času nesmí z klávesy udělat myš.
        foreach (var (keysym, isDown, elapsed, type, code) in new (uint, bool, uint, ushort, ushort)[]
        {
            (0x61, true, 0, 0x28, 0), (0xffbe, false, 250_000, 0x28, 0x7a), (0xffeb, true, uint.MaxValue, 0x5b, 0x37), (0x0100_20ac, false, 0xff00_00ff, 0, 0),
        })
        {
            var block = EncryptedInput.KeyBlock(keysym, isDown, elapsed, type, code);
            Assert.Equal(new EncryptedInput.KeyEvent(keysym, isDown, type, code), EncryptedInput.Parse(block));
            Assert.Equal(elapsed, BinaryPrimitives.ReadUInt32BigEndian(block.AsSpan(6)));
        }
    }

    [Fact]
    public void MessageIsTheTypeTheFlagsAndTheSealedBlock() =>
        Assert.Equal([0x10, 0x03, .. RecordedKey], EncryptedInput.Message(EncryptedInput.KeyCodeFlags, RecordedKey));

    [Fact]
    public void BlocksThatAreNotEventsAreRefused()
    {
        Assert.Null(EncryptedInput.Parse([]));
        Assert.Null(EncryptedInput.Parse(RecordedPointer.AsSpan(0, 15)));
        Assert.Null(EncryptedInput.Parse([.. RecordedKey, 0]));
        Assert.Null(EncryptedInput.Parse(new byte[16]));
        Assert.Null(EncryptedInput.Parse(Hex("01 01 00 00 00 63 00 00 00 00 fe 01 00 0a 00 14")));
    }
}
