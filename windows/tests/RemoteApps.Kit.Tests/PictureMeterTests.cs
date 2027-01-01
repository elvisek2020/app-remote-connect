using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public class PictureMeterTests
{
    private static readonly PixelSize Size = new(1920, 1080);

    [Fact]
    public void RatesAreForTheLastSecondAndTheTotalGrows()
    {
        var time = new ManualTime();
        var meter = new PictureMeter(time);
        time.Advance(30);
        meter.Restart();
        time.Advance(1);
        Assert.Equal("10 sn./s · 2 kB/s · celkem 2 kB · H.264 · 1920 × 1080", meter.Read(new(2048, 10, "H.264"), Size));
        time.Advance(2);
        Assert.StartsWith("25 sn./s · 1 kB/s · celkem 4 kB · ", meter.Read(new(4096, 60, "H.264"), Size));
        time.Advance(1);
        Assert.StartsWith("0 sn./s · 0 B/s · celkem 4 kB · ", meter.Read(new(4096, 60, "H.264"), Size));
    }

    /// <summary>Nové spojení počítá od nuly, uživatel ale chce vědět, kolik přišlo dohromady.</summary>
    [Fact]
    public void AReconnectKeepsTheTotal()
    {
        var time = new ManualTime();
        var meter = new PictureMeter(time);
        meter.Restart();
        time.Advance(1);
        meter.Read(new(5000, 100, "Adaptive"), Size);
        time.Advance(20);
        meter.Restart();
        time.Advance(1);
        // Kódování, které se ještě neví, v textu není.
        Assert.Equal("3 sn./s · 100 B/s · celkem 5 kB · 1920 × 1080", meter.Read(new(100, 3, null), Size));
    }

    /// <summary>Stejná čísla jako PictureMeter.swift, jinak by se měření z různých zařízení nedala porovnat.</summary>
    [Theory]
    [InlineData(999, "999 B")]
    [InlineData(1_000, "1 kB")]
    [InlineData(999_499, "999 kB")]
    [InlineData(999_500, "1 MB")]
    [InlineData(95_449_999, "95,4 MB")]
    [InlineData(100_000_000, "100 MB")]
    [InlineData(1_234_567_890, "1,23 GB")]
    public void SizesAreDecimal(long size, string expected) => Assert.Equal(expected, PictureMeter.Bytes(size).Replace('.', ','));

    /// <summary>Dvě čtení těsně po sobě nesmějí dělit nulou.</summary>
    [Fact]
    public void ReadingTwiceAtOnceIsHarmless()
    {
        var meter = new PictureMeter(new ManualTime());
        meter.Restart();
        meter.Read(new(100, 1, null), Size);
        Assert.StartsWith("0 sn./s · 0 B/s", meter.Read(new(100, 1, null), Size));
    }
}
