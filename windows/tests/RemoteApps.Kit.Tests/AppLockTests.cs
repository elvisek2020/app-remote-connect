namespace RemoteApps.Kit.Tests;

public sealed class AppLockTests
{
    private sealed class FakeVerifier : IOwnerVerifier
    {
        public readonly List<string> Reasons = [];
        public Func<Task<OwnerCheck>> Answer = () => Task.FromResult(OwnerCheck.Verified);

        public Task<OwnerCheck> VerifyAsync(string reason)
        {
            Reasons.Add(reason);
            return Answer();
        }
    }

    private static readonly TimeSpan Active = TimeSpan.Zero;
    private readonly ManualTime _time = new();
    private readonly FakeVerifier _verifier = new();

    private AppLock Create(int leaving = 1, int? idle = null, bool isOn = true) => new(_time, _verifier, LockOptions.Of(isOn, leaving, idle));

    private async Task<AppLock> CreateUnlocked(int leaving = 1, int? idle = null)
    {
        var appLock = Create(leaving, idle);
        Assert.Equal(OwnerCheck.Verified, await appLock.UnlockAsync());
        _verifier.Reasons.Clear();
        return appLock;
    }

    [Fact]
    public void StartsLockedOnlyWhenTurnedOn()
    {
        Assert.True(Create().IsLocked);
        var off = Create(isOn: false);
        Assert.False(off.IsLocked);
        // Bez zapnutého zámku by nebylo jak odemknout.
        off.Lock();
        off.SetPresent(false);
        _time.Advance(100_000);
        off.Check(TimeSpan.FromDays(1));
        Assert.False(off.IsLocked);
    }

    [Theory]
    [InlineData(OwnerCheck.Canceled)]
    [InlineData(OwnerCheck.NotSetUp)]
    [InlineData(OwnerCheck.ForbiddenByPolicy)]
    [InlineData(OwnerCheck.Busy)]
    [InlineData(OwnerCheck.TooManyAttempts)]
    [InlineData(OwnerCheck.Failed)]
    public async Task OnlyAVerifiedOwnerUnlocks(OwnerCheck result)
    {
        var appLock = Create();
        var changes = 0;
        appLock.Changed += () => changes++;
        _verifier.Answer = () => Task.FromResult(result);
        Assert.Equal(result, await appLock.UnlockAsync());
        Assert.True(appLock.IsLocked);
        Assert.Equal(0, changes);
        _verifier.Answer = () => Task.FromResult(OwnerCheck.Verified);
        await appLock.UnlockAsync();
        Assert.False(appLock.IsLocked);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task LocksSomeTimeAfterLeaving()
    {
        var appLock = await CreateUnlocked();
        appLock.SetPresent(false);
        _time.Advance(59);
        appLock.Check(Active);
        Assert.False(appLock.IsLocked);
        appLock.SetPresent(true);
        _time.Advance(600);
        appLock.Check(Active);
        Assert.False(appLock.IsLocked);
        appLock.SetPresent(false);
        _time.Advance(60);
        appLock.Check(Active);
        Assert.True(appLock.IsLocked);
    }

    [Fact]
    public async Task LocksImmediatelyWhenAskedTo()
    {
        var appLock = await CreateUnlocked(leaving: 0);
        appLock.SetPresent(false);
        Assert.True(appLock.IsLocked);
    }

    /// <summary>Počítač spal a návrat do aplikace přišel dřív než pravidelná kontrola.</summary>
    [Fact]
    public async Task ReturningTooLateLocks()
    {
        var appLock = await CreateUnlocked();
        appLock.SetPresent(false);
        _time.Advance(3600);
        appLock.SetPresent(true);
        Assert.True(appLock.IsLocked);
    }

    [Fact]
    public async Task LocksWhenIdle()
    {
        var appLock = await CreateUnlocked(idle: 5);
        _time.Advance(299);
        appLock.Check(TimeSpan.FromSeconds(299));
        Assert.False(appLock.IsLocked);
        _time.Advance(1);
        appLock.Check(TimeSpan.FromSeconds(10));
        Assert.False(appLock.IsLocked);
        _time.Advance(290);
        appLock.Check(TimeSpan.FromSeconds(300));
        Assert.True(appLock.IsLocked);
    }

    [Fact]
    public async Task IdlenessIsNotWatchedByDefault()
    {
        var appLock = await CreateUnlocked();
        _time.Advance(100_000);
        appLock.Check(TimeSpan.FromDays(1));
        Assert.False(appLock.IsLocked);
    }

    /// <summary>Ověření obličejem není vstup z klávesnice, takže systém dál hlásí dlouhou nečinnost.</summary>
    [Fact]
    public async Task UnlockingCountsAsActivity()
    {
        var appLock = Create(idle: 5);
        _time.Advance(3600);
        await appLock.UnlockAsync();
        appLock.Check(TimeSpan.FromHours(1));
        Assert.False(appLock.IsLocked);
        _time.Advance(300);
        appLock.Check(TimeSpan.FromHours(1));
        Assert.True(appLock.IsLocked);
    }

    /// <summary>Okno Windows Hello odsune aplikaci na pozadí a fokus vrátí až chvíli po výsledku.</summary>
    [Fact]
    public async Task VerificationIsNotLeaving()
    {
        var appLock = Create(leaving: 0);
        var answer = new TaskCompletionSource<OwnerCheck>();
        _verifier.Answer = () => answer.Task;
        var unlocking = appLock.UnlockAsync();
        appLock.SetPresent(false);
        answer.SetResult(OwnerCheck.Verified);
        await unlocking;
        _time.Advance(1);
        appLock.Check(Active);
        Assert.False(appLock.IsLocked);
        appLock.SetPresent(true);
        _time.Advance(60);
        appLock.Check(Active);
        Assert.False(appLock.IsLocked);
    }

    [Fact]
    public async Task LocksWhenTheUserDoesNotReturnAfterVerification()
    {
        var appLock = Create(leaving: 0);
        var answer = new TaskCompletionSource<OwnerCheck>();
        _verifier.Answer = () => answer.Task;
        var unlocking = appLock.UnlockAsync();
        appLock.SetPresent(false);
        answer.SetResult(OwnerCheck.Verified);
        await unlocking;
        _time.Advance(AppLock.Grace.TotalSeconds);
        appLock.Check(Active);
        Assert.True(appLock.IsLocked);
    }

    [Fact]
    public async Task AsksOnlyOnceAtATime()
    {
        var appLock = Create();
        var answer = new TaskCompletionSource<OwnerCheck>();
        _verifier.Answer = () => answer.Task;
        var first = appLock.UnlockAsync();
        Assert.Equal(OwnerCheck.Busy, await appLock.UnlockAsync());
        Assert.Single(_verifier.Reasons);
        answer.SetResult(OwnerCheck.Canceled);
        await first;
        _ = appLock.UnlockAsync();
        Assert.Equal(2, _verifier.Reasons.Count);
    }

    [Theory]
    // Zapnutí a vypnutí.
    [InlineData(false, 1, null, true, 1, null, true)]
    [InlineData(true, 1, null, false, 1, null, true)]
    // Delší časy.
    [InlineData(true, 0, 5, true, 1, 5, true)]
    [InlineData(true, 1, 5, true, 1, 15, true)]
    [InlineData(true, 1, 30, true, 1, null, true)]
    // Přísnější zámek a volby vypnutého.
    [InlineData(true, 15, null, true, 0, null, false)]
    [InlineData(true, 1, null, true, 1, 30, false)]
    [InlineData(true, 1, 15, true, 1, 5, false)]
    [InlineData(false, 0, 5, false, 15, null, false)]
    public async Task WeakeningTheLockNeedsTheOwner(bool isOn, int leaving, int? idle, bool nextIsOn, int nextLeaving, int? nextIdle, bool needsOwner)
    {
        var appLock = Create(leaving, idle, isOn);
        if (isOn) await appLock.UnlockAsync();
        _verifier.Reasons.Clear();
        var (before, next) = (appLock.Options, LockOptions.Of(nextIsOn, nextLeaving, nextIdle));
        _verifier.Answer = () => Task.FromResult(OwnerCheck.NotSetUp);
        Assert.Equal(needsOwner ? OwnerCheck.NotSetUp : OwnerCheck.Verified, await appLock.ChangeAsync(next));
        Assert.Equal(needsOwner ? 1 : 0, _verifier.Reasons.Count);
        Assert.Equal(needsOwner ? before : next, appLock.Options);
        _verifier.Answer = () => Task.FromResult(OwnerCheck.Verified);
        await appLock.ChangeAsync(next);
        Assert.Equal(next, appLock.Options);
        Assert.False(appLock.IsLocked);
    }

    [Fact]
    public async Task ALockedApplicationCannotBeChanged()
    {
        var appLock = Create();
        Assert.Equal(OwnerCheck.Canceled, await appLock.ChangeAsync(LockOptions.Of(false, 1, null)));
        Assert.Empty(_verifier.Reasons);
        Assert.True(appLock.Options.IsOn);
    }

    /// <summary>Kdo nechá okno Windows Hello otevřené a odejde, toho zamkne nečinnost a rozepsaná změna se zahodí.</summary>
    [Fact]
    public async Task LockingDuringAChangeDropsIt()
    {
        var appLock = await CreateUnlocked(idle: 5);
        var answer = new TaskCompletionSource<OwnerCheck>();
        _verifier.Answer = () => answer.Task;
        var change = appLock.ChangeAsync(LockOptions.Of(false, 1, null));
        _time.Advance(300);
        appLock.Check(TimeSpan.FromMinutes(5));
        Assert.True(appLock.IsLocked);
        answer.SetResult(OwnerCheck.Verified);
        Assert.Equal(OwnerCheck.Canceled, await change);
        Assert.True(appLock is { IsLocked: true, Options.IsOn: true });
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(15, 15)]
    [InlineData(-1, 1)]
    [InlineData(int.MaxValue, 1)]
    public void UnknownDelaysFromTheFileAreReplaced(int leaving, int expected)
    {
        Assert.Equal(TimeSpan.FromMinutes(expected), LockOptions.Of(true, leaving, null).AfterLeaving);
        Assert.Null(LockOptions.Of(true, leaving, leaving == 15 ? 7 : null).WhenIdle);
    }
}
