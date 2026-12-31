// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocolTests/HandshakeTests.swift), upraveno pro RemoteApps.

using System.Text;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;
using static Rfb.Core.Tests.Protocol.ServerBytes;

namespace Rfb.Core.Tests.Protocol;

/// <summary>Zachycené bajty poslalo Sdílení obrazovky v macOS 27.0.</summary>
public class HandshakeTests
{
    [Fact]
    public void VersionRoundTrip()
    {
        Assert.Equal("RFB 003.889\n"u8.ToArray(), ProtocolVersion.Apple.Encode());
        Assert.Equal(ProtocolVersion.Apple, Parse("RFB 003.889\n"u8.ToArray(), ProtocolVersion.Parse));
        Assert.Equal(new(3, 8), Parse("RFB 003.008\n"u8.ToArray(), ProtocolVersion.Parse));
    }

    [Theory]
    [InlineData("RFB 003.889 ")]
    [InlineData("HTTP/1.1 200")]
    [InlineData("RFB 3.889\n\n\n")]
    [InlineData("RFB 00a.889\n")]
    [InlineData("RFB +03.889\n")]
    public void VersionRejectsGarbage(string line) =>
        Assert.Throws<MalformedException>(() => Parse(Encoding.ASCII.GetBytes(line), ProtocolVersion.Parse));

    [Fact]
    public void CapturedSecurityOffer()
    {
        var offer = Parse(Hex("04 1e 21 24 23"), SecurityOffer.Parse);
        Assert.Null(offer.RefusalReason);
        Assert.Equal([SecurityType.DiffieHellman, SecurityType.Rsa, SecurityType.Srp, SecurityType.Kerberos], offer.Types);
    }

    [Fact]
    public void SecurityRefusalCarriesReason()
    {
        Assert.Equal("busy", Parse(Hex("00 00000004 62757379"), SecurityOffer.Parse).RefusalReason);
        Assert.Throws<MalformedException>(() => Parse(Hex("00 7fffffff"), SecurityOffer.Parse));
        Assert.Throws<MalformedException>(() => Parse(Hex("00 ffffffff"), SecurityOffer.Parse));
    }

    private static readonly byte[] CapturedServerInit = Hex("""
        0800 0600 2018000100ff00ff00ff100800000000 00000020
        000000000052bff6e72fec000000000000000000000053747564696f204d6163
        """);

    [Fact]
    public void CapturedExtendedServerInit()
    {
        var reader = new WireReader(CapturedServerInit);
        var server = ServerInit.Parse(ref reader, extended: true);
        Assert.True(reader.IsAtEnd);
        Assert.Equal((2048, 1536), (server.FramebufferWidth, server.FramebufferHeight));
        Assert.Equal(PixelFormat.Bgrx, server.PixelFormat);
        Assert.Equal("Studio Mac", server.Name);
        Assert.Equal(ServerFlags.MayControl | ServerFlags.Extended, server.Flags!.Value & (ServerFlags)0x1f);
        Assert.True(server.Accepts(ClientMessageType.EncryptedInputEvent));
        Assert.True(server.Accepts(ClientMessageType.Event2));
        Assert.True(server.Accepts(ClientMessageType.SetEncryption));
        Assert.True(server.Accepts(ClientMessageType.ViewerInfo));
        Assert.False(server.Accepts(0x01));
        Assert.Equal(29, Enumerable.Range(0, 256).Count(type => server.Accepts((byte)type)));
    }

    [Fact]
    public void PlainServerInitKeepsWholeName()
    {
        var server = Parse(MakeServerInit("Linux box"u8.ToArray()), (ref WireReader reader) => ServerInit.Parse(ref reader, extended: true));
        Assert.Equal("Linux box", server.Name);
        Assert.Null(server.Flags);
        Assert.False(server.Accepts(ClientMessageType.SetEncryption));
    }

    [Fact]
    public void ServerInitRejectsAbsurdName()
    {
        var writer = new WireWriter().U16(1).U16(1);
        PixelFormat.Bgrx.Write(writer);
        Assert.Throws<MalformedException>(() =>
            Parse(writer.U32(0x4000_0000).ToArray(), (ref WireReader reader) => ServerInit.Parse(ref reader, extended: true)));
    }

    [Fact]
    public void MessageBitmapIsMostSignificantBitFirst()
    {
        var bitmap = new MessageBitmap([0x80, 0x40, 0, 0x04]);
        Assert.Equal([0, 9, 0x1d], Enumerable.Range(0, 256).Where(type => bitmap.Contains((byte)type)));
    }

    [Fact]
    public void HandshakeParsersSurviveDamage()
    {
        Survives(ProtocolVersion.Apple.Encode(), 1, data => Parse(data, ProtocolVersion.Parse));
        Survives([4, 30, 33, 36, 35], 2, data => Parse(data, SecurityOffer.Parse));
        Survives(Hex("00 00000005 4e6f70652e"), 3, data => Parse(data, SecurityOffer.Parse));
        Survives(CapturedServerInit, 4, data => Parse(data, (ref WireReader reader) => ServerInit.Parse(ref reader, extended: true)));
    }

    private static byte[] MakeServerInit(byte[] name)
    {
        var writer = new WireWriter().U16(1024).U16(768);
        PixelFormat.Bgrx.Write(writer);
        return writer.Bytes(Counted32(name)).ToArray();
    }
}
