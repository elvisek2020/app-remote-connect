namespace RemoteApps.Kit.Tests;

public sealed class QuickAddressTests
{
    [Theory]
    [InlineData("pc.local", null, "", "pc.local", null)]
    [InlineData(" pc.local\n", null, "", "pc.local", null)]
    [InlineData("pc.local:22", ProfileKind.Ssh, "", "pc.local", 22)]
    [InlineData("pc.local:3389", ProfileKind.Windows, "", "pc.local", 3389)]
    [InlineData("jana@mac.local:5900", ProfileKind.MacScreenSharing, "jana", "mac.local", 5900)]
    [InlineData("pc.local:8000", null, "", "pc.local", 8000)]
    [InlineData("jana@server", ProfileKind.Ssh, "jana", "server", null)]
    [InlineData("jana@server:2222", ProfileKind.Ssh, "jana", "server", 2222)]
    [InlineData("jana@firma.example@pc:3389", ProfileKind.Windows, "jana@firma.example", "pc", 3389)]
    [InlineData(@"FIRMA\jana@pc:3389", ProfileKind.Windows, @"FIRMA\jana", "pc", 3389)]
    [InlineData("ssh://server", ProfileKind.Ssh, "", "server", null)]
    [InlineData("SSH://jana@server:3389/", ProfileKind.Ssh, "jana", "server", 3389)]
    [InlineData("rdp://jana%40firma.example@pc", ProfileKind.Windows, "jana@firma.example", "pc", null)]
    [InlineData("vnc://mac.local", ProfileKind.MacScreenSharing, "", "mac.local", null)]
    [InlineData("[2001:db8::1]", null, "", "2001:db8::1", null)]
    [InlineData("jana@[fe80::1]:22", ProfileKind.Ssh, "jana", "fe80::1", 22)]
    public void ReadsAnAddress(string text, ProfileKind? kind, string username, string host, int? port)
    {
        var (address, problem) = QuickAddress.Parse(text);
        Assert.Null(problem);
        Assert.Equal(new(kind, username, host, (ushort?)port), address);
    }

    [Theory]
    [InlineData("https://nas.local", "ssh://, rdp:// nebo vnc://")]
    [InlineData("file:///etc/passwd", "ssh://, rdp:// nebo vnc://")]
    [InlineData("jana:tajne@server", "Heslo do adresy nepatří")]
    [InlineData("ssh://jana:tajne@server", "Heslo do adresy nepatří")]
    [InlineData("rdp://:@pc", "Heslo do adresy nepatří")]
    [InlineData("pc:0", "Port musí být")]
    [InlineData("pc:65536", "Port musí být")]
    [InlineData("pc:22a", "Port musí být")]
    [InlineData("pc:-1", "Port musí být")]
    [InlineData("2001:db8::1", "hranatých závorek")]
    [InlineData("[pc]:22", "není adresa")]
    [InlineData("[192.0.2.1]", "není adresa")]
    [InlineData("[::1]22", "není adresa")]
    [InlineData("pc zlo", "není adresa")]
    [InlineData("pc/cesta", "není adresa")]
    [InlineData("ssh://server/cesta", "není adresa")]
    [InlineData("ssh://server?a=b", "není adresa")]
    [InlineData("pc\u202Ezlo", "není adresa")]
    [InlineData(":22", "není adresa")]
    [InlineData("ja\u0007na@pc", "Jméno účtu")]
    [InlineData("ssh://ja%0Ana@pc", "Jméno účtu")]
    public void SaysWhatIsWrong(string text, string expected)
    {
        var (address, problem) = QuickAddress.Parse(text);
        Assert.Null(address);
        Assert.Contains(expected, problem);
        Assert.DoesNotContain("tajne", problem);
    }

    /// <summary>Uprostřed psaní se na chybějící zbytek nestěžuje.</summary>
    [Theory, InlineData(""), InlineData("  "), InlineData("ssh://"), InlineData("jana@"), InlineData("pc:"), InlineData("[2001:db8"), InlineData("jana@[")]
    public void AnUnfinishedAddressIsNotAProblem(string text) => Assert.Equal((null, null), QuickAddress.Parse(text));

    [Theory]
    [InlineData("server", false)]
    [InlineData("domácí mac", false)]
    [InlineData("jana:heslo@pc", false)]
    [InlineData("localhost", true)]
    [InlineData("pc.local", true)]
    [InlineData("192.0.2.1", true)]
    [InlineData("server:8022", true)]
    [InlineData("jana@server", true)]
    [InlineData("rdp://server", true)]
    [InlineData("[::1]", true)]
    public void TellsAnAddressFromAName(string text, bool isAddress) => Assert.Equal(isAddress, QuickAddress.IsLikely(text));

    [Fact]
    public void TheProfileUsesTheUsualPort()
    {
        var address = QuickAddress.Parse("jana@pc").Address!;
        var desktop = address.Profile(ProfileKind.Windows);
        Assert.Equal((ProfileKind.Windows, "pc", 3389, "jana", ""), (desktop.Kind, desktop.Host, desktop.Port, desktop.Username, desktop.Name));
        Assert.Equal(22, address.Profile(ProfileKind.Ssh).Port);
        Assert.Equal(2222, (address with { Port = 2222 }).Profile(ProfileKind.MacScreenSharing).Port);
        // Druhé připojení na stejnou adresu je jiná relace.
        Assert.NotEqual(address.Profile(ProfileKind.Ssh).Id, address.Profile(ProfileKind.Ssh).Id);
    }
}
