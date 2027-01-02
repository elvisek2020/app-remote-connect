namespace RemoteApps.Kit.Tests;

public sealed class InstallOfferTests
{
    private const string Older = "20270101.1652", Newer = "20270102.0901";

    private static InstallOffer Offer(string? running, string? installed, bool isInstalled = false, bool isDeclined = false, bool isRequested = false) =>
        InstallChoice.Of(ReleaseVersion.Parse(running), isInstalled, ReleaseVersion.Parse(installed), isDeclined, isRequested);

    [Theory]
    [InlineData(Newer, null, InstallOffer.Install)]
    [InlineData(Newer, Older, InstallOffer.Update)]
    [InlineData(Newer, Newer, InstallOffer.Same)]
    [InlineData(Older, Newer, InstallOffer.Newer)]
    // Poškozený nainstalovaný program se nahradí.
    [InlineData(Older, "1.0 poškozeno", InstallOffer.Install)]
    public void TheOfferDependsOnWhatIsInstalled(string running, string? installed, InstallOffer expected) => Assert.Equal(expected, Offer(running, installed));

    [Fact]
    public void TheInstalledProgramJustRuns()
    {
        Assert.Equal(InstallOffer.None, Offer(Newer, Newer, isInstalled: true));
        Assert.Equal(InstallOffer.None, Offer(Newer, Newer, isInstalled: true, isRequested: true));
    }

    [Fact]
    public void ADevelopmentCopyIsNeverInstalled()
    {
        Assert.Equal(InstallOffer.None, Offer("z vývoje", null, isRequested: true));
        Assert.Equal(InstallOffer.None, Offer("z vývoje", Older));
    }

    [Fact]
    public void DecliningLastsUntilSomethingIsInstalled()
    {
        Assert.Equal(InstallOffer.None, Offer(Newer, null, isDeclined: true));
        Assert.Equal(InstallOffer.Install, Offer(Newer, null, isDeclined: true, isRequested: true));
        Assert.Equal(InstallOffer.Update, Offer(Newer, Older, isDeclined: true));
        Assert.Equal(InstallOffer.Newer, Offer(Older, Newer, isDeclined: true));
    }
}
