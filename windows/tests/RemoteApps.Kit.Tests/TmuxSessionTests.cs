using System.Text;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit.Tests;

public sealed class TmuxSessionTests
{
    /// <summary>Stejný text má mít i aplikace pro Apple, bajt po bajtu.</summary>
    [Fact]
    public void TheCommandIsTheSharedOne()
    {
        const string expected = "exec /bin/sh -c 'PATH=\"$PATH:/opt/homebrew/bin:/usr/local/bin:/opt/bin\"; export PATH; if command -v tmux >/dev/null 2>&1; then exec tmux -u new-session -A -s "
            + "remoteapps; fi; printf \"\\033[2mNa serveru není tmux, otevírám běžný terminál.\\033[0m\\r\\n\"; exec \"${SHELL:-/bin/sh}\" -l'";
        Assert.Equal(expected, TmuxSession.Command(TmuxSession.StandardName));
        Assert.DoesNotContain('\e', expected);
        Assert.DoesNotContain('\n', expected);
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("Domov_2-b", true)]
    [InlineData("12345678901234567890123456789012", true)]
    [InlineData("123456789012345678901234567890123", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("a b", false)]
    [InlineData("a'; rm -rf ~; '", false)]
    [InlineData("$(id)", false)]
    [InlineData("a\n", false)]
    [InlineData("a.b", false)]
    [InlineData("a:1", false)]
    [InlineData("č", false)]
    [InlineData("１", false)]
    public void OnlyASafeNameGetsIntoTheCommand(string? name, bool isValid)
    {
        Assert.Equal(isValid, TmuxSession.IsValid(name));
        Assert.Equal(isValid, TmuxSession.Command(name) is not null);
    }

    private static string Json(string kind, string tmux) =>
        $$"""{"schema":1,"id":"00000000-0000-4000-8000-000000000001","kind":"{{kind}}","name":"","host":"pi","port":22,"username":"pi","pictureMode":"standard","sharesClipboard":true,"tmux":{{tmux}}}""";

    [Theory]
    [InlineData("\"prace\"", "prace")]
    [InlineData("\"a b\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("null", null)]
    [InlineData("true", null)]
    [InlineData("[\"prace\"]", null)]
    public void AWrongNameMeansAnOrdinaryTerminal(string tmux, string? expected)
    {
        var data = Encoding.UTF8.GetBytes(Json("ssh", tmux));
        var profile = ProfileFile.Decode(data);
        Assert.Equal(expected, profile.Tmux);
        var written = JsonNode.Parse(ProfileFile.Encode(profile, data))!;
        Assert.Equal((expected, 1), ((string?)written["tmux"], (int)written["schema"]!));
        Assert.False(JsonNode.Parse(ProfileFile.Encode(profile with { Tmux = "a b" }, data))!.AsObject().ContainsKey("tmux"));
        Assert.False(JsonNode.Parse(ProfileFile.Encode(profile with { Tmux = null }, data))!.AsObject().ContainsKey("tmux"));
    }

    [Fact]
    public void OtherKindsKeepItUnused()
    {
        var data = Encoding.UTF8.GetBytes(Json("windows", "\"prace\""));
        var profile = ProfileFile.Decode(data);
        Assert.Null(profile.Tmux);
        Assert.Equal("prace", (string)JsonNode.Parse(ProfileFile.Encode(profile, data))!["tmux"]!);
    }
}
