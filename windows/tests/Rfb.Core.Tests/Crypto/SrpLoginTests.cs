// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCryptoTests/SRPLoginTests.swift), upraveno pro RemoteApps.

using System.Numerics;
using System.Text;
using Rfb.Core.Crypto;
using Rfb.Core.Wire;

namespace Rfb.Core.Tests.Crypto;

public class SrpLoginTests
{
    private const string MacOptions = "mda=SHA-512,replay_detection,conf+int=ChaCha20-Poly1305,kdf=SALTED-SHA512-PBKDF2";

    private static readonly SrpLogin.Challenge Offer = new(SrpLogin.Modulus, [5], Transcript.Salt, Transcript.B, Transcript.Iterations, MacOptions);

    private static SrpLogin.Response Respond(SrpLogin.Challenge challenge, string password = "password") => SrpLogin.Respond(challenge, password, Transcript.PrivateKey);

    private static SrpLogin.Challenge Parse(byte[] message)
    {
        var reader = new WireReader(message);
        var challenge = SrpLogin.ParseChallenge(ref reader);
        Assert.True(reader.IsAtEnd);
        return challenge;
    }

    private static byte[]? ParseVerdict(byte[] message)
    {
        var reader = new WireReader(message);
        return SrpLogin.ParseVerdict(ref reader);
    }

    private static byte[] ChallengeFields(SrpLogin.Challenge challenge, byte reuse = 0) => new WireWriter()
        .U8(reuse)
        .U16((ushort)challenge.Modulus.Length).Bytes(challenge.Modulus)
        .U16((ushort)challenge.Generator.Length).Bytes(challenge.Generator)
        .U8((byte)challenge.Salt.Length).Bytes(challenge.Salt)
        .U16((ushort)challenge.ServerPublicKey.Length).Bytes(challenge.ServerPublicKey)
        .U64(challenge.Iterations)
        .U16((ushort)challenge.Options.Length).Bytes(Encoding.UTF8.GetBytes(challenge.Options))
        .ToArray();

    private static byte[] Add(byte[] number, int amount) =>
        (new BigInteger(number, isUnsigned: true, isBigEndian: true) + amount).ToByteArray(isUnsigned: true, isBigEndian: true);

    [Fact]
    public void MatchesAnIndependentTranscriptByteForByte()
    {
        var response = Respond(Offer);
        Assert.Equal(Transcript.M2, response.ExpectedServerProof);
        Assert.Equal(Transcript.WrapKey, response.WrapKey);
        // Zpráva 3: délky, A, M1, volby a prázdný IV.
        var reader = new WireReader(response.Message);
        Assert.Equal(response.Message.Length - 4, (int)reader.U32());
        Assert.Equal(response.Message.Length - 8, (int)reader.U32());
        Assert.Equal(512, reader.U16());
        Assert.Equal(Transcript.A, reader.Take(512));
        Assert.Equal(64, reader.U8());
        Assert.Equal(Transcript.M1, reader.Take(64));
        Assert.Equal("mda=SHA-512,replay_detection,kdf=SALTED-SHA512-PBKDF2", Encoding.UTF8.GetString(reader.Take(reader.U16())));
        Assert.Equal(0, reader.U8());
        Assert.True(reader.IsAtEnd);
    }

    public static TheoryData<string> LoginNames => [.. SwiftVectors.Logins.Select(login => login.Name)];

    [Theory, MemberData(nameof(LoginNames))]
    public void MatchesTheSwiftCodeByteForByte(string name)
    {
        var login = SwiftVectors.Logins.Single(login => login.Name == name);
        var offer = Offer with { Salt = Convert.FromHexString(login.Salt), Iterations = login.Iterations, ServerPublicKey = Convert.FromHexString(login.B) };
        var response = SrpLogin.Respond(offer, login.Password, Convert.FromHexString(login.PrivateKey));
        Assert.Equal(login.Message, Convert.ToHexStringLower(response.Message));
        Assert.Equal(login.ServerProof, Convert.ToHexStringLower(response.ExpectedServerProof));
        Assert.Equal(login.WrapKey, Convert.ToHexStringLower(response.WrapKey));
    }

    [Fact]
    public void ThePasswordKeyReproducesAMacsStoredVerifier()
    {
        static byte[] Verifier(string password) => ModularPower.Bytes(SrpLogin.Arithmetic.Power(
            SrpLogin.Generator, SrpLogin.PasswordKey(Encoding.UTF8.GetBytes(password), MacRecord.Salt, MacRecord.Iterations)));
        Assert.Equal(MacRecord.Verifier, Verifier("password"));
        Assert.NotEqual(MacRecord.Verifier, Verifier("Password"));
    }

    [Fact]
    public void TheFirstMessageIsOneBufferWithTheTypeAndNamesTheAccountTwice()
    {
        Assert.Equal([36, 0, 0, 0, 0x11, 0, 0, 0, 0x0d, 0, 3, .. "dev"u8, 0, 3, .. "dev"u8, 0, 0, 0], SrpLogin.FirstMessage("dev"));
        Assert.Equal(SwiftVectors.FirstMessageForJiri, Convert.ToHexStringLower(SrpLogin.FirstMessage("jiří")));
        Assert.Equal(1 + 8 + 2 * 257 + 3, SrpLogin.FirstMessage(new string('x', 255)).Length);
        Assert.Equal(SrpError.CredentialTooLong, Assert.Throws<SrpException>(() => SrpLogin.FirstMessage(new string('x', 256))).Error);
        // Limit je v bajtech, ne ve znacích.
        Assert.Throws<SrpException>(() => SrpLogin.FirstMessage(new string('ř', 128)));
    }

    [Fact]
    public void ParsesTheChallengeAsAMacSendsIt()
    {
        var sent = Offer with { Iterations = 156_250 };
        Assert.Equivalent(sent, Parse(SrpLogin.Framed(ChallengeFields(sent))), strict: true);
    }

    [Fact]
    public void ATruncatedChallengeWaitsAndABadlyFramedOneIsMalformed()
    {
        var fields = ChallengeFields(Offer);
        var message = SrpLogin.Framed(fields);
        for (var length = 0; length < message.Length; length++) Assert.Throws<TruncatedException>(() => Parse(message[..length]));

        // Pole useknuté uvnitř bufferu se správnou délkou už další data nespraví.
        for (var length = 0; length < fields.Length; length++) Assert.Throws<MalformedException>(() => Parse(SrpLogin.Framed(fields[..length])));

        Assert.Throws<MalformedException>(() => Parse(SrpLogin.Framed(ChallengeFields(Offer, reuse: 1))));
        Assert.Throws<MalformedException>(() => Parse(SrpLogin.Framed(ChallengeFields(Offer with { ServerPublicKey = new byte[513] }))));
        Assert.Throws<MalformedException>(() => Parse(SrpLogin.Framed(ChallengeFields(Offer with { Modulus = new byte[ushort.MaxValue] }))));
        // Vnější délka přes mez, obří, a vnitřní, která nesouhlasí.
        Assert.Throws<MalformedException>(() => Parse([0, 1, 0, 1]));
        Assert.Throws<MalformedException>(() => Parse([0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff]));
        Assert.Throws<MalformedException>(() => Parse([0, 0, 0, 3, 0, 0, 0]));
        foreach (var change in new[] { -1, 1 })
        {
            var skewed = message.ToArray();
            skewed[7] = (byte)(skewed[7] + change);
            Assert.Throws<MalformedException>(() => Parse(skewed));
        }
        Assert.Throws<MalformedException>(() => Parse([0, 0, 0, 8, 0xff, 0xff, 0xff, 0xff, 0, 0, 0, 0]));
    }

    [Fact]
    public void ReadsTheMacsProofOrItsRefusal()
    {
        var accepted = SrpLogin.Framed(new WireWriter().U8(64).Bytes(Transcript.M2).U8(16).Bytes(new byte[16]).U16(0).U32(0).ToArray());
        var reader = new WireReader([.. accepted, 0, 0, 0, 0]);
        Assert.Equal(Transcript.M2, SrpLogin.ParseVerdict(ref reader));
        Assert.Equal(0u, reader.U32());

        Assert.Null(ParseVerdict([0, 0, 0, 1]));
        Assert.Null(ParseVerdict([0, 0, 0, 0]));
        Assert.Throws<TruncatedException>(() => ParseVerdict(accepted[..^1]));
        Assert.Throws<MalformedException>(() => ParseVerdict([0xff, 0xff, 0xff, 0xff]));
        Assert.Throws<MalformedException>(() => ParseVerdict([0, 0, 0, 8, 0, 0, 0, 5, 1, 2, 3, 4]));
        // Důkaz delší než buffer.
        Assert.Throws<MalformedException>(() => ParseVerdict(SrpLogin.Framed([64, 1, 2, 3])));
    }

    [Fact]
    public void AWrongProofFromTheMacIsCaught()
    {
        SrpLogin.Verify(Transcript.M2, Transcript.M2);
        var forged = Transcript.M2.ToArray();
        forged[40] ^= 1;
        foreach (var proof in new[] { forged, Transcript.M2[..32], [], [.. Transcript.M2, 0], Transcript.M1 })
            Assert.Equal(SrpError.ServerNotAuthenticated, Assert.Throws<SrpException>(() => SrpLogin.Verify(proof, Transcript.M2)).Error);
    }

    [Fact]
    public void WeakOrForeignParametersAreRefused()
    {
        static void Refused(SrpLogin.Challenge challenge) =>
            Assert.Equal(SrpError.InvalidParameters, Assert.Throws<SrpException>(() => Respond(challenge)).Error);

        Refused(Offer with { Modulus = [.. Enumerable.Repeat((byte)0xff, 192)] });
        Refused(Offer with { Modulus = Add(SrpLogin.Modulus, -2) });
        Refused(Offer with { Modulus = [] });
        Refused(Offer with { Generator = [2] });
        Refused(Offer with { Generator = [] });
        Refused(Offer with { Options = "" });
        Refused(Offer with { Options = "mda=SHA-1,replay_detection" });
        Refused(Offer with { Options = "mda=SHA-512,replay_detection" });
        Refused(Offer with { Options = "kdf=SALTED-SHA512-PBKDF2" });
        Refused(Offer with { Options = "mda=SHA-512x,kdf=SALTED-SHA512-PBKDF2" });
        foreach (var iterations in new ulong[] { 0, 10, 999, 20_000_001, 1UL << 40, (1UL << 32) + 1000, ulong.MaxValue }) Refused(Offer with { Iterations = iterations });
        Refused(Offer with { Salt = [] });
        // B ≡ 0 by sdílené tajemství prozradilo komukoli.
        Refused(Offer with { ServerPublicKey = [] });
        Refused(Offer with { ServerPublicKey = new byte[512] });
        Refused(Offer with { ServerPublicKey = SrpLogin.Modulus });
        Refused(Offer with { ServerPublicKey = Add(SrpLogin.Modulus, 1) });
        Refused(Offer with { ServerPublicKey = [.. Enumerable.Repeat((byte)0xff, 512)] });
    }

    [Fact]
    public void TheBoundariesThemselvesAreAccepted()
    {
        Respond(Offer with { ServerPublicKey = Add(SrpLogin.Modulus, -1) });
        // Nuly na začátku a velikost písmen nic nemění.
        var same = Respond(Offer with { Generator = [0, 0, 5], Options = MacOptions.ToLowerInvariant() });
        Assert.Equal(Transcript.M2, same.ExpectedServerProof);
    }

    [Fact]
    public void PasswordLimitIsInBytes()
    {
        Respond(Offer, new string('x', 1024));
        Assert.Equal(SrpError.CredentialTooLong, Assert.Throws<SrpException>(() => Respond(Offer, new string('x', 1025))).Error);
        Assert.Equal(SrpError.CredentialTooLong, Assert.Throws<SrpException>(() => Respond(Offer, new string('ř', 513))).Error);
    }

    [Fact]
    public void EveryLoginUsesAFreshPrivateKey()
    {
        SrpLogin.Response one = SrpLogin.Respond(Offer, "password"), other = SrpLogin.Respond(Offer, "password");
        Assert.NotEqual(one.Message, other.Message);
        Assert.NotEqual(one.WrapKey, other.WrapKey);
    }

    /// <summary>Co přijde před ověřením, může být cokoli; poškozené kopie smí skončit jen jako vadná nebo neúplná zpráva.</summary>
    [Fact]
    public void LoginMessagesSurviveDamage()
    {
        var generator = new SeededGenerator(36);
        var message = SrpLogin.Framed(ChallengeFields(Offer));
        for (var round = 0; round < 1500; round++)
        {
            foreach (var parse in new Action<byte[]>[] { bytes => { var reader = new WireReader(bytes); SrpLogin.ParseChallenge(ref reader); }, bytes => ParseVerdict(bytes) })
            {
                try { parse(generator.Damaged(message)); }
                catch (Exception error) when (error is MalformedException or TruncatedException) { }
            }
        }
    }
}
