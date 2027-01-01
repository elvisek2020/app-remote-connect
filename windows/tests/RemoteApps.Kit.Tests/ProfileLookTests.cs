using System.Text;
using System.Text.Json.Nodes;

namespace RemoteApps.Kit.Tests;

/// <summary>Vlastní ikona a barva připojení a volba neověřovat server.</summary>
public sealed class ProfileLookTests
{
    private static string Json(string kind, string more) =>
        $$"""{"schema":1,"id":"00000000-0000-4000-8000-000000000001","kind":"{{kind}}","name":"","host":"pc","port":22,"username":"jana","pictureMode":"standard","sharesClipboard":true{{(kind == "web" ? ",\"url\":\"https://pc/\"" : "")}}{{more}}}""";

    private static ConnectionProfile Decode(string json) => ProfileFile.Decode(Encoding.UTF8.GetBytes(json));
    private static JsonObject Encode(ConnectionProfile profile, string? existing = null) =>
        JsonNode.Parse(ProfileFile.Encode(profile, existing is null ? null : Encoding.UTF8.GetBytes(existing)))!.AsObject();

    [Theory, InlineData("macScreenSharing"), InlineData("windows"), InlineData("ssh"), InlineData("web")]
    public void EveryKindCanHaveItsOwnLook(string kind)
    {
        var json = Json(kind, ",\"icon\":\"server\",\"color\":\"teal\"");
        var profile = Decode(json);
        Assert.Equal(("Server", "Tyrkysová"), (profile.KnownIcon?.Title, profile.KnownColor?.Title));
        var saved = Encode(profile);
        Assert.Equal(("server", "teal"), ((string)saved["icon"]!, (string)saved["color"]!));
        // Zpátky na vzhled podle druhu: pole zmizí.
        saved = Encode(profile with { Icon = null, Color = null }, json);
        Assert.False(saved.ContainsKey("icon") || saved.ContainsKey("color"));
    }

    [Fact]
    public void ANewerLookIsShownByKindAndKept()
    {
        var profile = Decode(Json("ssh", ",\"icon\":\"raketa\",\"color\":\"duhová\""));
        Assert.Null(profile.KnownIcon);
        Assert.Null(profile.KnownColor);
        var saved = Encode(profile with { Name = "Jiný" });
        Assert.Equal(("raketa", "duhová"), ((string)saved["icon"]!, (string)saved["color"]!));
    }

    [Theory, InlineData(""), InlineData(",\"icon\":null,\"color\":null"), InlineData(",\"icon\":5,\"color\":[\"red\"]")]
    public void WithoutALookTheKindDecides(string fields)
    {
        var profile = Decode(Json("ssh", fields));
        Assert.Equal((null, null), (profile.Icon, profile.Color));
    }

    [Theory]
    [InlineData("ssh", "true", true)]
    [InlineData("windows", "true", true)]
    [InlineData("ssh", "false", false)]
    [InlineData("ssh", "1", false)]
    [InlineData("ssh", "\"true\"", false)]
    [InlineData("ssh", "null", false)]
    // K Macu se server ověřuje heslem a odkaz otevírá prohlížeč.
    [InlineData("macScreenSharing", "true", false)]
    [InlineData("web", "true", false)]
    public void OnlyTrueSkipsTheServerCheck(string kind, string value, bool expected)
    {
        var profile = Decode(Json(kind, $",\"skipsServerCheck\":{value}"));
        Assert.Equal(expected, profile.SkipsServerCheck);
        Assert.Equal(expected, Encode(profile).ContainsKey("skipsServerCheck"));
    }

    [Fact]
    public void TurningTheCheckBackOnRemovesTheField()
    {
        var json = Json("ssh", ",\"skipsServerCheck\":true");
        Assert.False(Encode(Decode(json) with { SkipsServerCheck = false }, json).ContainsKey("skipsServerCheck"));
        Assert.Equal(1, (int)Encode(Decode(json))["schema"]!);
    }
}
