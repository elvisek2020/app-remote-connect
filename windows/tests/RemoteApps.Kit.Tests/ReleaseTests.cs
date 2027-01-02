using System.Net;
using System.Text;

namespace RemoteApps.Kit.Tests;

public sealed class ReleaseTests
{
    private sealed class FakeGitHub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    private static ReleaseVersion Version(string text) => ReleaseVersion.Parse(text)!;
    private static Release Parse(string json) => Release.Parse(Encoding.UTF8.GetBytes(json));
    private static string Answer(string tag, string assets) => $$"""{"tag_name": "{{tag}}", "html_url": "https://example.com/podvrh", "assets": [{{assets}}]}""";
    private const string Mac = """{"name": "RemoteApps-macOS.zip", "label": "", "browser_download_url": "https://example.com/a"}""";

    [Fact]
    public void ComparesBuildTimes()
    {
        Assert.True(Version("20261231.0905").CompareTo(Version("v20261231.2350")) < 0);
        Assert.True(Version("20270101.0000").CompareTo(Version("20261231.2350")) > 0);
        Assert.Equal(0, Version("v20261231.2350").CompareTo(Version("20261231.2350")));
        Assert.Equal("20261231.2350", Version("v20261231.2350").ToString());
        Assert.True(Version("0.1").CompareTo(Version("20261231")) < 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v")]
    [InlineData("z vývoje")]
    [InlineData("-1")]
    [InlineData("+20261231.2350")]
    [InlineData("20261231.")]
    [InlineData("20261231. 2350")]
    [InlineData("20261231.2350\n")]
    [InlineData("20261231.2350\0")]
    [InlineData("2026-12-31")]
    [InlineData("٢٠٢٦")]
    [InlineData("99999999999999999999")]
    [InlineData("1/../../x")]
    public void RejectsMalformedVersions(string? text) => Assert.Null(ReleaseVersion.Parse(text));

    /// <summary>Přiložený program mohl vzniknout dřív než vydání. Nabízet ho podle značky vydání by znamenalo nabízet ho donekonečna.</summary>
    [Fact]
    public void KnowsTheVersionOfTheProgramInside()
    {
        var release = Parse(Answer("v20270103.1205", Mac + """, {"name": "RemoteApps-Windows.exe", "label": "RemoteApps-Windows.exe 20270102.0830"}"""));
        Assert.Equal("20270102.0830", release.Version.ToString());
        Assert.Equal("https://github.com/elvisek2020/app-remote-connect/releases/tag/v20270103.1205", release.Page.AbsoluteUri);
    }

    /// <summary>Bez podpisu jde vydání jen otevřít v prohlížeči. Adresy se skládají tady, z odpovědi se neberou.</summary>
    [Fact]
    public void KnowsWhetherTheProgramIsSigned()
    {
        const string program = """{"name": "RemoteApps-Windows.exe", "browser_download_url": "https://example.com/a"}""";
        const string signature = """{"name": "RemoteApps-Windows.exe.sig", "browser_download_url": "https://example.com/b"}""";
        Assert.False(Parse(Answer("v20270103.1205", program + ", " + Mac)).IsSigned);
        foreach (var assets in new[] { program + ", " + signature, signature + ", " + program })
        {
            var release = Parse(Answer("v20270103.1205", assets));
            Assert.True(release.IsSigned);
            Assert.Equal("https://github.com/elvisek2020/app-remote-connect/releases/download/v20270103.1205/RemoteApps-Windows.exe", release.Program.AbsoluteUri);
            Assert.Equal("https://github.com/elvisek2020/app-remote-connect/releases/download/v20270103.1205/RemoteApps-Windows.exe.sig", release.Signature.AbsoluteUri);
        }
        Assert.Contains("chybí aplikace pro Windows", Assert.Throws<UpdateException>(() => Parse(Answer("v20270103.1205", signature))).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "label": null""")]
    [InlineData(""", "label": "Program pro Windows" """)]
    public void WithoutALabelTheReleaseVersionCounts(string label) =>
        Assert.Equal("20270103.1205", Parse(Answer("v20270103.1205", $$"""{"name": "RemoteApps-Windows.exe"{{label}}}""")).Version.ToString());

    [Fact]
    public void ReportsUnusableReleases()
    {
        Assert.Contains("chybí aplikace pro Windows", Assert.Throws<UpdateException>(() => Parse(Answer("v20270103.1205", Mac))).Message);
        foreach (var json in new[] { "", "[]", "{}", Answer("beta", Mac), Answer("v1/../../../x", Mac), """{"tag_name": 5, "assets": []}""", """{"tag_name": "v1", "assets": {}}""", """{"tag_name": "v1", "assets": [{"label": "x"}]}""" })
            Assert.Contains("nejde přečíst", Assert.Throws<UpdateException>(() => Parse(json)).Message);
    }

    [Fact]
    public async Task AsksWithoutSayingAnythingAboutTheUser()
    {
        HttpRequestMessage? request = null;
        var release = await Release.FetchLatestAsync(Version("20270101.0900"), new FakeGitHub(sent =>
        {
            request = sent;
            return new(HttpStatusCode.OK) { Content = new StringContent(Answer("v20270103.1205", """{"name": "RemoteApps-Windows.exe"}""")) };
        }));
        Assert.Equal("20270103.1205", release.Version.ToString());
        Assert.Equal(Release.Latest, request!.RequestUri);
        Assert.Equal(["Accept: application/vnd.github+json", "User-Agent: RemoteApps/20270101.0900"],
            request.Headers.Select(header => $"{header.Key}: {string.Join(' ', header.Value)}").Order());
    }

    [Fact]
    public async Task ExplainsWhatWentWrong()
    {
        async Task<string> Problem(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
            (await Assert.ThrowsAsync<UpdateException>(() => Release.FetchLatestAsync(Version("1"), new FakeGitHub(answer)))).Message;

        Assert.Contains("žádné vydání", await Problem(_ => new(HttpStatusCode.NotFound)));
        Assert.Contains("chybí aplikace", await Problem(_ => new(HttpStatusCode.OK) { Content = new StringContent(Answer("v20270103.1205", Mac)) }));
        Assert.Contains("403", await Problem(_ => new(HttpStatusCode.Forbidden)));
        Assert.Contains("neodpovídá", await Problem(_ => throw new HttpRequestException()));
        Assert.Contains("neodpovídá", await Problem(_ => throw new TaskCanceledException()));
        Assert.Contains("neodpovídá", await Problem(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[2 * 1024 * 1024]) }));
    }

    /// <summary>Vydání jen pro Mac je běžná věc. Kdyby neplatilo za proběhlou kontrolu, ptala by se aplikace každou hodinu.</summary>
    [Fact]
    public async Task OnlyAnAnswerCountsAsACheck()
    {
        async Task<bool> IsAnswer(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
            (await Assert.ThrowsAsync<UpdateException>(() => Release.FetchLatestAsync(Version("1"), new FakeGitHub(answer)))).IsAnswer;

        Assert.True(await IsAnswer(_ => new(HttpStatusCode.NotFound)));
        Assert.True(await IsAnswer(_ => new(HttpStatusCode.OK) { Content = new StringContent(Answer("v20270103.1205", Mac)) }));
        Assert.False(await IsAnswer(_ => new(HttpStatusCode.Forbidden)));
        Assert.False(await IsAnswer(_ => new(HttpStatusCode.OK) { Content = new StringContent("<html>") }));
        Assert.False(await IsAnswer(_ => throw new HttpRequestException()));
    }

    [Fact]
    public void ChecksOnceADay()
    {
        var now = new DateTimeOffset(2027, 1, 3, 12, 0, 0, TimeSpan.FromHours(1));
        Assert.True(Release.IsCheckDue(null, now));
        Assert.False(Release.IsCheckDue(now.AddHours(-23), now));
        Assert.True(Release.IsCheckDue(now.AddDays(-1), now));
        // Hodiny někdo vrátil zpátky.
        Assert.True(Release.IsCheckDue(now.AddDays(30), now));
    }
}
