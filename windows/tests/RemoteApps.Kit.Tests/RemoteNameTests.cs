namespace RemoteApps.Kit.Tests;

public sealed class RemoteNameTests
{
    [Theory]
    [InlineData("zpráva.pdf", true)]
    [InlineData(".profile", true)]
    [InlineData("...", true)]
    [InlineData(" mezera ", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("../../etc/passwd", false)]
    [InlineData(@"..\..\Windows", false)]
    [InlineData("a\0b", false)]
    public void ANameMustStayInItsFolder(string name, bool expected)
    {
        Assert.Equal(expected, RemoteName.IsInside(name));
        Assert.Equal(expected, RemoteName.IsValid(name));
    }

    /// <summary>Takový soubor na serveru být může, ale pojmenovat ho tak z aplikace nejde.</summary>
    [Theory, InlineData("a\nb"), InlineData("faktura\u202Efdp.exe"), InlineData("a\u001B[2J")]
    public void InvisibleCharactersAreShownButNotWritten(string name)
    {
        Assert.True(RemoteName.IsInside(name));
        Assert.False(RemoteName.IsValid(name));
        Assert.Contains('\uFFFD', RemoteName.Shown(name));
        Assert.DoesNotContain('\u202E', RemoteName.Shown(name));
        Assert.DoesNotContain('\u202E', RemoteName.ForWindows(name));
    }

    [Theory]
    [InlineData("zpráva 2027.pdf", "zpráva 2027.pdf")]
    [InlineData("10:30?.txt", "10_30_.txt")]
    [InlineData("soubor.txt:skrytý", "soubor.txt_skrytý")]
    [InlineData("a<b>c\"d|e*f", "a_b_c_d_e_f")]
    [InlineData(@"..\..\evil.exe", ".._.._evil.exe")]
    [InlineData("../evil", ".._evil")]
    [InlineData("..", "._")]
    [InlineData(".", "_")]
    [InlineData("", "_")]
    [InlineData("tečka.", "tečka_")]
    [InlineData("mezera ", "mezera_")]
    [InlineData("a\tb", "a_b")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("Com1.tar.gz", "_Com1.tar.gz")]
    [InlineData("LPT¹", "_LPT¹")]
    [InlineData("aux .txt", "_aux .txt")]
    [InlineData("conout$", "_conout$")]
    [InlineData("com10", "com10")]
    [InlineData("console.log", "console.log")]
    public void EveryNameCanBeSavedInWindows(string name, string expected)
    {
        Assert.Equal(expected, RemoteName.ForWindows(name));
        Assert.Equal(expected, RemoteName.ForWindows(expected));
        var folder = Path.Combine(Path.GetTempPath(), "stažené");
        Assert.Equal(folder, Path.GetDirectoryName(RemoteName.LocalPath(folder, name)));
        Assert.Equal(folder, Path.GetDirectoryName(RemoteName.LocalPath(folder + Path.DirectorySeparatorChar, name)));
    }

    [Theory]
    [InlineData("zpráva.pdf", "zpráva (2).pdf")]
    [InlineData("archiv.tar.gz", "archiv.tar (2).gz")]
    [InlineData("README", "README (2)")]
    [InlineData(".profile", ".profile (2)")]
    public void ACopyGetsANumber(string name, string expected) => Assert.Equal(expected, RemoteName.Numbered(name, 2));

    [Theory]
    [InlineData("/", null)]
    [InlineData("", null)]
    [InlineData("/etc", "/")]
    [InlineData("/home/jana/", "/home")]
    [InlineData("/C:/Users", "/C:")]
    public void KnowsTheFolderAbove(string path, string? expected) => Assert.Equal(expected, RemotePath.Parent(path));

    [Theory]
    [InlineData("/etc", "/etc")]
    [InlineData(" ~ ", "/home/jana")]
    [InlineData("~/web", "/home/jana/web")]
    [InlineData("web/../log", "/var/web/../log")]
    [InlineData("", "/var")]
    public void UnderstandsATypedPath(string text, string expected) => Assert.Equal(expected, RemotePath.Typed(text, "/var", "/home/jana"));

    [Fact]
    public void JoinsPaths()
    {
        Assert.Equal("/etc", RemotePath.Combine("/", "etc"));
        Assert.Equal("/etc/ssh", RemotePath.Combine("/etc", "ssh"));
    }
}
