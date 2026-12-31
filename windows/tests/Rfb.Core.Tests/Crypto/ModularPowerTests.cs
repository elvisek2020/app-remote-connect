// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCryptoTests/SRPLoginTests.swift), upraveno pro RemoteApps.

using System.Numerics;
using Rfb.Core.Crypto;

namespace Rfb.Core.Tests.Crypto;

public class ModularPowerTests
{
    private static BigInteger Number(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
    private static byte[] Bytes(BigInteger value) => value.ToByteArray(isUnsigned: true, isBigEndian: true);

    private static BigInteger Power(BigInteger number, BigInteger exponent, BigInteger modulus)
    {
        var context = new ModularPower(Bytes(modulus));
        return Number(ModularPower.Bytes(context.Power(ModularPower.Limbs(Bytes(number % modulus), context.Count), Bytes(exponent))));
    }

    /// <summary>Proti obecné aritmetice BigInteger na náhodných lichých modulech.</summary>
    [Theory]
    [InlineData(64), InlineData(128), InlineData(192), InlineData(512), InlineData(1024), InlineData(4096)]
    public void AgreesWithGeneralArithmetic(int bits)
    {
        var generator = new SeededGenerator((ulong)bits);
        for (var round = 0; round < 12; round++)
        {
            var modulus = Number(generator.Bytes(bits / 8)) | 1 | (BigInteger.One << (bits - 1));
            var context = new ModularPower(Bytes(modulus));
            BigInteger a = Number(generator.Bytes(bits / 8 + 2)), b = Number(generator.Bytes(bits / 8)) % modulus;
            var exponent = Number(generator.Bytes(8 + generator.Below(33)));
            Assert.Equal(BigInteger.ModPow(a, exponent, modulus), Power(a, exponent, modulus));

            a %= modulus;
            ulong[] left = ModularPower.Limbs(Bytes(a), context.Count), right = ModularPower.Limbs(Bytes(b), context.Count);
            Assert.Equal(a * b % modulus, Number(ModularPower.Bytes(context.Multiply(left, right))));
            Assert.Equal((a - b + modulus) % modulus, Number(ModularPower.Bytes(context.Subtract(left, right))));
            Assert.Equal((b - a + modulus) % modulus, Number(ModularPower.Bytes(context.Subtract(right, left))));
        }
    }

    [Fact]
    public void EdgeCases()
    {
        BigInteger modulus = 1_000_003;
        Assert.Equal(1, Power(12345, 0, modulus));
        Assert.Equal(0, Power(0, 5, modulus));
        Assert.Equal(8, Power(modulus + 2, 3, modulus));
        Assert.Equal(1, Power(modulus - 1, 2, modulus));
        // Nejvyšší slovo samé jedničky: tady je závěrečné odečtení potřeba nejvíc.
        var wide = (BigInteger.One << 256) - 189;
        Assert.Equal(BigInteger.ModPow(wide - 3, wide - 2, wide), Power(wide - 3, wide - 2, wide));
        Assert.Throws<ArgumentException>(() => new ModularPower([4]));
        Assert.Throws<ArgumentException>(() => new ModularPower([1]));
        Assert.Throws<ArgumentException>(() => ModularPower.Limbs([1, 0, 0, 0, 0, 0, 0, 0, 0], 1));
    }

    /// <summary>g^(N−1) = 1 a pro N = 2q + 1 je g^q = N − 1, tedy g generuje celou grupu.</summary>
    [Fact]
    public void FermatHoldsInTheSrpGroup()
    {
        var modulus = Number(SrpLogin.Modulus);
        Assert.Equal(SrpLogin.Length * 8, modulus.GetBitLength());
        Assert.Equal(1, Power(5, modulus - 1, modulus));
        Assert.Equal(modulus - 1, Power(5, (modulus - 1) / 2, modulus));
    }

    [Fact]
    public void LeadingZerosInTheExponentChangeNothing()
    {
        var context = SrpLogin.Arithmetic;
        Assert.Equal(context.Power(SrpLogin.Generator, [3, 7]), context.Power(SrpLogin.Generator, [0, 0, 0, 3, 7]));
    }

    [Fact]
    public void MultiplyAddKeepsEveryCarry()
    {
        var generator = new SeededGenerator(7);
        var ones = Enumerable.Repeat((byte)0xff, 64).ToArray();
        for (var round = 0; round < 200; round++)
        {
            var (a, b, c) = round == 0 ? (ones, ones, ones) : (generator.Bytes(64), generator.Bytes(64), generator.Bytes(64));
            var sum = ModularPower.MultiplyAdd(a, b, c);
            Assert.Equal(128, sum.Length);
            Assert.Equal(Number(a) + Number(b) * Number(c), Number(sum));
        }
    }
}
