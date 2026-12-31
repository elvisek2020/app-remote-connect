// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDCryptoTests/SRPLoginTests.swift), upraveno pro RemoteApps.

namespace Rfb.Core.Tests.Crypto;

/// <summary>Průběh SRP spočítaný nezávislou implementací (Python, jejíž přihlášení skutečný Mac přijal) s danými klíči.</summary>
internal static class Transcript
{
    public const ulong Iterations = 1000;
    public static readonly byte[] PrivateKey = Convert.FromHexString("030a11181f262d343b424950575e656c737a81888f969da4abb2b9c0c7ced5dce3eaf1f8ff060d141b222930373e454c535a61686f767d848b9299a0a7aeb5bc");
    public static readonly byte[] Salt = Convert.FromHexString("0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20");
    public static readonly byte[] B = Convert.FromHexString(
        "768da1fa71f01f8c1f533495f959d1856a728d17b733e442806413cf35aed4900517c78b2b2928b803744d3fdf8797dcfca3041a2e85ef7fc3f295358183c7e5" +
        "77e264c9415e72561da18ea8160e6bd0c7c88678b78e1d9961e2c5845ff4baf30b2825d0a53ece12a29980a2ccfae8b63da4a0e0c05eda334d0e87ad9f4657c5" +
        "0bda399e0785aeb1999bcc2db3a9de6dd55aca2bde3d7dff58f04576608b68b716a048ace74c0f0c76da3d1708aff6c7b481efb30c926ebcc0327403e2cce09c" +
        "6d323d5a37454fdef9f0c66e9e7e800a22cc179092b8c9255fe3a638f8bfa331fad5e7e58d4801e3971eaaee048d8a9040e54da8f7cf54a833f5a8174df668a3" +
        "e3815c51f48831c8e34711c544d2ff7bdfd6d1a70dfa94c4d396d9eb1c72384eaaeada8baa8a6600e108d329d84ba681db68b4e311d5de26d4d958cd29e8ff42" +
        "0da822b9e542b30d89bedf3364a763d92a217f5de9fa61ffb8d2baf2ba0d7d2c8ebbc50046a169ec95c1bbeaa7bfc987f9eb4e4b31fb9b4314d81e65bc95ba22" +
        "bc8b875405e250065f3e9dc13dea1544c754b91e81a898e39f63b434b3e7ffb5bd5d7ae6911ed0e0a24bdc71af63f22f0c7d5a355feddf3f06fd8a51915d8b2e" +
        "af8cacf50930a3d3c2c1a4545a91f04c1705dc540e198fdae683ef6f9fcfea3abcf57ba1b67281fcbf7f831c115f534d37ce72f3207c60cd822adafe1d9118ba");
    public static readonly byte[] A = Convert.FromHexString(
        "12c9695688297e723a06fa102a1bf81fe1012660e6922f0fb01f35dec08cd0a4ab8765baf6056fe9112b928e0d9d2675e211341c118d1cd12430fd5068866979" +
        "6f7cce33f097ab6892e9b87acd603cb782d0d8d0ffac15beb5c37fc7dcc5cc2e1d49fb4401ac5ee7fff10da4c5107e84005e24879fc9c74a51d8cc129947f702" +
        "f2f6fbcff7033977f32e61627d10ab39c304ef52819766edd03a5b9572be4e40b11b839cf46cdd10c525adb60ece9896d6a931bf3b09d673e5a6c9c0c479920c" +
        "d65480da28031bab6e0c348763ae1d1e14f94d7e63a9027f8d1eb8b1a0cdfc51e81522b62fda0a7bbecc6cc6bafe02cbc05af1382a96fbdfb806acc57841b7da" +
        "69cff94db65be91dc92c434ae80d395539a91b96ea93d0a7226b54d65dc59a25b03fadb21b578de73cfac0b0e61dd6a3f847ccc8bd37b7267438f94eda4f1d8e" +
        "3b12dbe2e521ca76e377ae5016d05096d65d4f8fcc8ca3ce6a11e09a88ced3fb402dca66c09815559d1807a5bc9beed488b51b3397773bcd47ad51373cdf1e37" +
        "5882b98004c79d1b7af77961f86c8a2a3258796d23f0ef6e1d95269f94b63d59f4a65a16157a2e0fe2968a2e7ba9e0516c59054d8618fd2ed021170c466f9750" +
        "909ea60fb095c76f17c1d7f2b4813879f41679c9531bf5d64405dd44229e88827ae0c5ca7ab21408ca0a5486b52a67abcd6217336ad0e8b3d42486e08420d09d");
    public static readonly byte[] M1 = Convert.FromHexString("902cd640d87fd5ea58d9c740f9ceb098a9e89bafd262b764acae711f09da1776f1f937d3a60fb5477375dcd5ba6054f8f7fb35effc2c33611cc059a08d2a01aa");
    public static readonly byte[] M2 = Convert.FromHexString("08453b2f3a8e39828cac0a1c863acdf2341c625dae5a72e0bf33343e44297c523f0111eb3d768da8272abf9ddededd8566b21e305cb88fae7229e5835677540e");
    public static readonly byte[] WrapKey = Convert.FromHexString("1a355091882c0b273358c8902e24e11b");
}

/// <summary>Záznam SRP, který Mac ukládá pro účet s heslem „password“ (`dscl . -read /Users/… ShadowHashData`).</summary>
internal static class MacRecord
{
    public const ulong Iterations = 156250;
    public static readonly byte[] Salt = Convert.FromHexString("aa1126e638792cd3c1355147b5ce0949105acd5aecb6267556b3329e49dec004");
    public static readonly byte[] Verifier = Convert.FromHexString(
        "a003cfea261abf926924d7f341a833ea9bd3e34fad62a522f80740094c26df08d9d8d1f8de974d2a03de631a1e79a2221387787cf8195b6093e026e1884e6506" +
        "997f0050514238b229c8d28406901003ff684368ab02cd5dc865a4c48020db618816fe32ebea6814e05dcc60981f3da13c74ec72487b690475de491b7c05ce2e" +
        "326b662adcc99c0ebb4357e8ba72c0124d0c0d27b602f0bcfb3dcea611b13bdaddf2f8c27da2df25048b7bb214f6ec4623f5dfa0494f8a8d53eb5bcde26987cc" +
        "44e954c7793379870b42863231cbefd52d97cd1f1d8cea657b7765e1f2c55385dbe3dd5677d603136409c25b095243b44946855991992cd789eb455f22d35d1c" +
        "07739aeaaaed2e18444f14aea399a50f39444f57ce3d4bf522ae1ac0cebc32422182ffa4335fc6185d18c12da575869d07725fda8e6941273e8f9889aa377d09" +
        "9e9a53e25b43954c08677be498be835c43dcaf20457a752dce7b081e48610c2cb0c20d0a2f49abb747910488a25ddad50fbdb9e437ef5f27dcdc3b7c5769f375" +
        "f6fe80e6f13e6ed4eb53ad3bb7e530dc6863a0a23148828eb15db9b150d03e9884c1720cd3495ed9adbb68d990edcf209d4c9e29bb71c842ddd7a669f4d7e91b" +
        "74acba8e58192af878a39fbc2558903930f4d572b8ceeb0d29608a8ab0bddc0d696637a6796a2eca2135382d1bd10fd1db23831487b6c9919478df6303cac1fa");
}
