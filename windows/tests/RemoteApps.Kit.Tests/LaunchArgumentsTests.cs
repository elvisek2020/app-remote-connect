namespace RemoteApps.Kit.Tests;

public sealed class LaunchArgumentsTests
{
    public static TheoryData<LaunchArguments> Kinds =>
    [
        new(LaunchKind.Normal), new(LaunchKind.Install), new(LaunchKind.Uninstall), new(LaunchKind.UpdateFailed),
        new(LaunchKind.AfterUpdate, 4321, LaunchArguments.NewSignal()),
    ];

    [Theory, MemberData(nameof(Kinds))]
    public void WhatOneProcessSaysTheOtherUnderstands(LaunchArguments launch) => Assert.Equal(launch, LaunchArguments.Parse(launch.ToArguments()));

    [Theory]
    [InlineData]
    [InlineData(@"C:\Data\domov.remoteapps")]
    [InlineData("--neznámý")]
    [InlineData("uninstall")]
    [InlineData("/uninstall")]
    // Pokyn platí jen na začátku, jinak by stačilo soubor tak pojmenovat.
    [InlineData(@"C:\Data\domov.remoteapps", "--uninstall")]
    [InlineData("--after-update")]
    [InlineData("--after-update", "12")]
    [InlineData("--after-update", "-12", "RemoteApps-update-0123456789abcdef0123456789abcdef")]
    [InlineData("--after-update", "12", "RemoteApps-update-0123456789abcdef")]
    [InlineData("--after-update", "12", "Cizí-0123456789abcdef0123456789abcdef")]
    public void AnythingElseIsAnOrdinaryStart(params string[] arguments) => Assert.Equal(new(LaunchKind.Normal), LaunchArguments.Parse(arguments));

    [Fact]
    public void EveryUpdateHasItsOwnSignal() => Assert.NotEqual(LaunchArguments.NewSignal(), LaunchArguments.NewSignal());
}
