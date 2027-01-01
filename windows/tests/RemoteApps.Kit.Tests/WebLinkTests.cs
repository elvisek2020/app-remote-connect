using System.Text;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit.Tests;

public sealed class WebLinkTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");
    private readonly InMemorySecretStore _secrets = new();
    private readonly Library _library;

    public WebLinkTests() => _library = new(_directory, _secrets, new InMemorySshKeyStore());
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    [Theory]
    [InlineData("nas.local", "https://nas.local")]
    [InlineData(" nas.local:5001/web \n", "https://nas.local:5001/web")]
    [InlineData("http://nas.local", "http://nas.local")]
    [InlineData("nas.local/presmeruj?na=http://jinam", "https://nas.local/presmeruj?na=http://jinam")]
    [InlineData("ftp://nas.local", "ftp://nas.local")]
    [InlineData("  ", "")]
    public void TheSchemeMayBeLeftOut(string text, string expected) => Assert.Equal(expected, WebLink.Complete(text));

    [Theory]
    [InlineData("https://nas.local", "nas.local", 443)]
    [InlineData("HTTP://Nas.Local:5000/web?a=b#c", "nas.local", 5000)]
    [InlineData("http://192.0.2.1/", "192.0.2.1", 80)]
    [InlineData("https://[2001:db8::1]:8006/", "2001:db8::1", 8006)]
    [InlineData("https://example.com/~jana@firma", "example.com", 443)]
    public void KnowsWhereALinkLeads(string text, string host, int port)
    {
        var link = WebLink.Parse(text);
        Assert.Equal((host, port), (link!.DnsSafeHost, link.Port));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nas.local")]
    [InlineData("https:nas.local")]
    [InlineData("https://")]
    [InlineData("https:///cesta")]
    [InlineData("https://:443/")]
    [InlineData("https://nas.local:0/")]
    [InlineData("https://nas.local:70000/")]
    [InlineData("ftp://nas.local/")]
    [InlineData("file:///c:/windows/system32/calc.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://javascript:alert(1)")]
    [InlineData("https://jana@nas.local/")]
    [InlineData("https://jana:heslo@nas.local/")]
    [InlineData("https://@nas.local/")]
    [InlineData("https://nas.local /")]
    [InlineData(" https://nas.local/")]
    [InlineData("https://nas.local/\n")]
    [InlineData("https://nas.local/\u0000")]
    [InlineData("https://nas.local/\u202Egpj")]
    public void RefusesEverythingElse(string? text) => Assert.Null(WebLink.Parse(text));

    [Fact]
    public void ALinkHasItsLimit()
    {
        const string start = "https://nas.local/";
        Assert.NotNull(WebLink.Parse(start + new string('a', 2048 - start.Length)));
        Assert.Null(WebLink.Parse(start + new string('a', 2049 - start.Length)));
    }

    private static string Json(string url, string more = "") =>
        $$"""{"schema":1,"id":"00000000-0000-4000-8000-000000000001","kind":"web","name":"","host":"jinam","port":22,"username":"jana","pictureMode":"highPerformance","sharesClipboard":true,"url":{{url}}{{more}}}""";

    private static ConnectionProfile Decode(string json) => ProfileFile.Decode(Encoding.UTF8.GetBytes(json));

    /// <summary>Platí jen adresa: kdyby se použil server nebo účet z ostatních polí, ukazoval by seznam něco jiného, než co se otevře.</summary>
    [Fact]
    public void OnlyTheAddressCounts()
    {
        var link = Decode(Json("\"https://nas.local:5001/web\"",
            ",\"login\":\"00000000-0000-4000-8000-000000000050\",\"usesDeviceKey\":true,\"tunnel\":{\"host\":\"brana\",\"port\":22,\"username\":\"a\"},\"favorite\":true,\"order\":7"));
        Assert.Equal(new()
        {
            Id = new("00000000-0000-4000-8000-000000000001"), Kind = ProfileKind.Web, Url = "https://nas.local:5001/web", Host = "nas.local", Port = 5001, SharesClipboard = false,
            IsFavorite = true, Order = 7,
        }, link);
        Assert.Equal(("nas.local", "https://nas.local:5001/web"), (link.DisplayName, link.Address));
        Assert.Null(link.IdentityServer);
        Assert.Null(Texts.Limitation(link));
        Assert.Equal(("Web", 443), (ProfileKind.Web.Title(), ProfileKind.Web.DefaultPort()));
    }

    [Theory, InlineData("\"ftp://nas.local\""), InlineData("\"nas.local\""), InlineData("\"https://jana@nas.local\""), InlineData("\"\""), InlineData("null"), InlineData("5")]
    public void AWrongAddressSpoilsTheLink(string url) => Assert.Throws<InvalidDataException>(() => Decode(Json(url)));

    [Fact]
    public void SavesWhatTheAddressSays()
    {
        _library.Save(_library.New(ProfileKind.Web, null) with { Url = "http://192.0.2.1/stav", Username = "jana", Login = Guid.NewGuid() });
        var saved = Assert.Single(new Library(_directory, _secrets, new InMemorySshKeyStore()).Profiles.Profiles);
        var file = JsonNode.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_directory, "Profiles")))))!.AsObject();
        Assert.Equal(["host", "id", "kind", "name", "pictureMode", "port", "schema", "sharesClipboard", "url", "username"], file.Select(field => field.Key));
        Assert.Equal(("web", "192.0.2.1", 80, "", "standard", false, 1, "http://192.0.2.1/stav"), ((string)file["kind"]!, (string)file["host"]!, (int)file["port"]!,
            (string)file["username"]!, (string)file["pictureMode"]!, (bool)file["sharesClipboard"]!, (int)file["schema"]!, (string)file["url"]!));
        Assert.True(saved.IsComplete);
        Assert.False((saved with { Url = "nas.local" }).IsComplete);
    }

    /// <summary>Odkaz heslo nikdy nemá, ani po připojení, které import přepsal na odkaz se stejným serverem.</summary>
    [Fact]
    public void ALinkHasNoPassword()
    {
        var desktop = new ConnectionProfile { Kind = ProfileKind.Windows, Host = "pc", Port = 443, Username = "" };
        _library.Profiles.Save(desktop);
        _secrets.Save(desktop.Id, new("jana", "tajné", "pc:443"));
        var link = desktop with { Kind = ProfileKind.Web, Url = "https://pc/" };
        Assert.False(link.Accepts("pc:443", "jana"));
        _library.Profiles.Save(link);
        Assert.Null(_secrets.Load(desktop.Id));
        _secrets.Save(desktop.Id, new("jana", "tajné", "pc:443"));
        Assert.DoesNotContain("tajné", Encoding.UTF8.GetString(ExportContent.Write(_library, includesSecrets: true).Content));
        Assert.Empty(_library.ProposeLogins());
        var copy = _library.CopyOf(_library.Profiles.Find(desktop.Id)!);
        _library.SaveCopy(copy, desktop.Id);
        Assert.Equal("https://pc/", _library.Profiles.Find(copy.Id)!.Url);
        Assert.Null(_secrets.Load(copy.Id));
        Assert.True(desktop.InvalidatesPassword(link));
    }

    [Fact]
    public void ALinkHasNoSession()
    {
        var link = new ConnectionProfile { Kind = ProfileKind.Web, Url = "https://pc/" }.Normalized();
        Assert.Throws<ArgumentException>(() => new SessionController(link, new((_, _, _) => throw new NotSupportedException(), _secrets, new TestUi())));
        Assert.Throws<ArgumentException>(() => new TerminalController(link, new((_, _, _, _) => throw new NotSupportedException(), _secrets, new TestUi())));
    }

    /// <summary>Pole `url` u jiného druhu aplikace nezná, takže ho nechá být.</summary>
    [Fact]
    public void AnAddressOfAnotherKindIsLeftAlone()
    {
        var json = Json("\"cokoli\"").Replace("\"web\"", "\"windows\"");
        var profile = Decode(json);
        Assert.Null(profile.Url);
        Assert.Equal("cokoli", (string)JsonNode.Parse(ProfileFile.Encode(profile, Encoding.UTF8.GetBytes(json)))!["url"]!);
    }
}
