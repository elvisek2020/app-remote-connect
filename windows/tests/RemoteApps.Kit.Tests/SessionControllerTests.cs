using System.Net.Sockets;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public sealed class SessionControllerTests
{
    private static readonly double[] Delays = [1, 2, 4, 8, 15, 15];

    private readonly TestUi _ui = new();
    private readonly ManualTime _time = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly FakeClipboard _clipboard = new();
    private readonly ConnectionProfile _profile = new() { Host = "Mac.local", Username = "demo" };
    private readonly List<FakeSession> _sessions = [];
    private readonly List<string> _states = [];
    private int _attempts;
    private string _password = "demo";
    private Func<int, Exception?> _failure = _ => null;
    private Func<FakeSession> _makeSession = () => new();

    /// <summary>Chová se jako jádro: ptá se, dokud heslo nesedí nebo uživatel otázku nezruší.</summary>
    private async Task<IDesktopSession> Connector(ConnectionProfile profile, CredentialProvider credentials, IProgress<ConnectionPhase> progress, CancellationToken cancellation)
    {
        var number = Interlocked.Increment(ref _attempts);
        progress.Report(ConnectionPhase.ReachingHost);
        if (_failure(number) is { } error) throw error;
        progress.Report(ConnectionPhase.Authenticating);
        for (var attempt = 1; ; attempt++)
        {
            var answer = await credentials(new(profile.Endpoint, attempt, attempt > 1 ? "špatné heslo" : null), cancellation);
            if (answer is null) throw new ConnectionFailedException(FailureKind.Cancelled);
            if (answer.Password == _password) break;
        }
        var session = _makeSession();
        lock (_sessions) _sessions.Add(session);
        return session;
    }

    private SessionController Make(SessionConnector? connector = null, ConnectionProfile? profile = null, IReadOnlyList<TimeSpan>? delays = null, KeyTextSource? text = null)
    {
        var services = new SessionServices(connector ?? Connector, _secrets, _ui) { Time = _time, Clipboard = _clipboard, KeyText = text };
        var controller = new SessionController(profile ?? _profile, delays is null ? services : services with { ReconnectDelays = delays });
        controller.StateChanged += state => _states.Add(state switch
        {
            SessionState.Connecting connecting => connecting.Phase?.ToString() ?? "Connecting",
            SessionState.Reconnecting reconnecting => $"Reconnecting {reconnecting.Attempt}",
            SessionState.Failed failed => $"Failed {failed.Kind}",
            SessionState.Ended ended => $"Ended {ended.Reason.Kind}",
            _ => state.GetType().Name,
        });
        return controller;
    }

    private FakeSession Last { get { lock (_sessions) return _sessions[^1]; } }

    private SessionController Connected(bool remember = false, KeyTextSource? text = null)
    {
        var controller = Make(text: text);
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer(controller.Login.Pending!, new("demo", _password), remember);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        return controller;
    }

    private void Remember(string password = "demo", string server = "mac.local:5900", string username = "demo") => _secrets.Save(_profile.Id, new(username, password, server));

    // Připojení a heslo

    [Fact]
    public void ConnectsThroughAllPhases()
    {
        var controller = Connected();
        Assert.Equal(["Connecting", "ReachingHost", "Authenticating", "Connected"], _states);
        Assert.Same(Last, controller.Session);
        Assert.Equal("Mac", controller.Info!.RemoteName);
        controller.Connect();
        Assert.Equal(1, _attempts);
    }

    [Fact]
    public void SavesThePasswordOnlyAfterItWorked()
    {
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        var first = controller.Login.Pending!;
        Assert.Equal(("demo", 1), (first.Username, first.Request.Attempt));
        controller.Login.Answer(first, new("demo", "špatné"), remember: true);
        _ui.Until("druhá otázka", () => controller.Login.Pending?.Request.Attempt == 2);
        Assert.Null(_secrets.Load(_profile.Id));
        Assert.Equal("špatné heslo", controller.Login.Pending!.Request.PreviousFailure);
        // Opožděná odpověď na první otázku nesmí platit pro druhou.
        controller.Login.Answer(first, new("demo", "demo"), remember: true);
        Assert.NotNull(controller.Login.Pending);
        controller.Login.Answer(controller.Login.Pending!, new("demo", "demo"), remember: true);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal(new("demo", "demo", "mac.local:5900"), _secrets.Load(_profile.Id));
    }

    [Fact]
    public void DoesNotSaveWithoutBeingAskedAndRemovesTheOldOne()
    {
        Remember("staré");
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka po odmítnutí", () => controller.Login.Pending?.Request.Attempt == 2);
        controller.Login.Answer(controller.Login.Pending!, new("demo", "demo"));
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Null(_secrets.Load(_profile.Id));
    }

    [Fact]
    public void UsesTheSavedPasswordWithoutAsking()
    {
        Remember();
        var controller = Make();
        var prompts = 0;
        controller.Login.PendingChanged += () => prompts++;
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal(0, prompts);
        Assert.NotNull(_secrets.Load(_profile.Id));
    }

    [Theory]
    [InlineData("jiny.local:5900", "demo")]
    [InlineData("mac.local:5901", "demo")]
    [InlineData("mac.local:5900", "petr")]
    public void NeverSendsASavedPasswordElsewhere(string server, string username)
    {
        Remember("demo", server, username);
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        Assert.Equal(1, controller.Login.Pending!.Request.Attempt);
    }

    [Fact]
    public void NeverSendsASavedPasswordWhenTheCoreTalksToAnotherServer()
    {
        Remember();
        Credentials? given = new("", "");
        var controller = Make(async (_, credentials, _, cancellation) =>
        {
            given = await credentials(new(new("zlý.local", 5900), 1), cancellation);
            throw new ConnectionFailedException(FailureKind.Cancelled);
        });
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer(controller.Login.Pending!, null);
        _ui.Until("konec", () => controller.State is SessionState.Idle);
        Assert.Null(given);
    }

    [Fact]
    public void ARejectedSavedPasswordIsNotTriedAgain()
    {
        Remember("staré");
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending?.Request.Attempt == 2);
        controller.Login.Answer(controller.Login.Pending!, null);
        _ui.Until("zrušení", () => controller.State is SessionState.Idle);
        controller.Connect();
        _ui.Until("rovnou otázka", () => controller.Login.Pending is not null);
        Assert.Equal(1, controller.Login.Pending!.Request.Attempt);
    }

    [Fact]
    public void CancellingThePromptReturnsToIdle()
    {
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer(controller.Login.Pending!, null);
        _ui.Until("klid", () => controller.State is SessionState.Idle);
        Assert.False(controller.IsBusy);
    }

    [Fact]
    public void AFailingSecretStoreDoesNotBreakTheSession()
    {
        var notices = new List<SessionNotice>();
        var services = new SessionServices(Connector, new BrokenSecretStore(), _ui) { Time = _time };
        var controller = new SessionController(_profile, services);
        controller.Notice += notices.Add;
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer(controller.Login.Pending!, new("demo", "demo"), remember: true);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal("Heslo se nepodařilo uložit. Trezor je zamčený.", Assert.Single(notices).Text());
    }

    private sealed class BrokenSecretStore : ISecretStore
    {
        public SavedCredentials? Load(Guid profile) => throw new SecretStoreException("Trezor je zamčený.");
        public void Save(Guid profile, SavedCredentials credentials) => throw new SecretStoreException("Trezor je zamčený.");
        public void Delete(Guid profile) => throw new SecretStoreException("Trezor je zamčený.");
    }

    [Fact]
    public void ForgettingReachesTheRunningSession()
    {
        Remember();
        var controller = Make();
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        controller.Login.Forget();
        _secrets.Delete(_profile.Id);
        Last.End.SetResult(new(EndKind.RemoteClosed));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
    }

    [Fact]
    public void DemoNeitherAsksNorStores()
    {
        var controller = Make(DemoSession.ConnectAsync, new() { Kind = ProfileKind.Demo });
        controller.Connect();
        _ui.Until("ukázka", () => controller.State is SessionState.Connected);
        Assert.Equal(1u, controller.SelectedDisplay);
        _ = controller.CloseAsync();
    }

    // Bezpečnost a chyby

    [Theory]
    [InlineData(false, true, FailureKind.NotEncrypted)]
    [InlineData(true, false, FailureKind.IdentityUnverifiable)]
    public void RefusesASessionTheCoreShouldNotHaveAccepted(bool encrypted, bool authenticated, FailureKind expected)
    {
        Remember();
        _makeSession = () => new(new("Mac", new("mac.local", 5900), encrypted, authenticated, ""));
        var controller = Make();
        controller.Connect();
        _ui.Until("odmítnutí", () => controller.State is SessionState.Failed);
        Assert.Equal(new SessionState.Failed(expected), controller.State);
        Assert.True(Last.IsDisposed);
        Assert.Null(controller.Session);
    }

    [Fact]
    public void TranslatesErrorsWithoutLeakingUnknownText()
    {
        (Exception, SessionState)[] cases =
        [
            (new ConnectionFailedException(FailureKind.Busy, "obsazeno"), new SessionState.Failed(FailureKind.Busy, "obsazeno")),
            (new ConnectionFailedException(FailureKind.TimedOut), new SessionState.Failed(FailureKind.TimedOut)),
            (new OperationCanceledException(), new SessionState.Failed(FailureKind.TimedOut)),
            (new InvalidOperationException("tajné heslo"), new SessionState.Failed(FailureKind.ProtocolViolation, "InvalidOperationException")),
        ];
        foreach (var (error, expected) in cases)
        {
            _failure = _ => error;
            var controller = Make();
            controller.Connect();
            _ui.Until("chyba", () => controller.State is SessionState.Failed);
            Assert.Equal(expected, controller.State);
        }
        _failure = _ => new SocketException((int)SocketError.HostUnreachable);
        var last = Make();
        last.Connect();
        _ui.Until("chyba", () => last.State is SessionState.Failed { Kind: FailureKind.Unreachable, Detail: not null });
    }

    [Theory]
    [InlineData(ProfileKind.Windows, false)]
    [InlineData(ProfileKind.Ssh, false)]
    [InlineData(ProfileKind.MacScreenSharing, true)]
    public void RefusesProfilesItCannotOpen(ProfileKind kind, bool hasTunnel)
    {
        var profile = _profile with { Kind = kind, Tunnel = hasTunnel ? new(Username: "a") : null };
        var controller = Make(profile: profile);
        controller.Connect();
        Assert.Equal(new SessionState.Failed(FailureKind.OtherProtocol, Texts.Limitation(profile)), controller.State);
        Assert.Equal(0, _attempts);
    }

    // Obnovení

    [Fact]
    public void ReconnectsAfterLosingTheNetwork()
    {
        var controller = Connected();
        var first = Last;
        first.End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        Assert.False(first.HasListeners);
        Assert.Null(controller.Session);
        Assert.Equal(new(100, 50), controller.Layout.Size);
        _ui.Settle();
        Assert.Equal(1, _attempts);
        _time.Advance(1);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        Assert.NotSame(first, controller.Session);
        Assert.True(first.IsDisposed);
        Assert.Null(controller.Login.Pending);
        Assert.Equal(["Reconnecting 1", "Connected"], _states[^2..]);
        controller.SendPointer(new(1, 2), PointerButtons.Left);
        Assert.Contains((new PixelPoint(1, 2), PointerButtons.Left, 1), Last.Input);
    }

    [Fact]
    public void GivesUpAfterAllDelays()
    {
        var controller = Connected();
        _failure = _ => new ConnectionFailedException(FailureKind.Unreachable, "nikdo doma");
        Last.End.SetResult(new(EndKind.ConnectionLost));
        for (var i = 0; i < Delays.Length; i++)
        {
            _ui.Until($"pokus {i + 1}", () => controller.State is SessionState.Reconnecting reconnecting && reconnecting.Attempt == i + 1);
            _time.Advance(Delays[i] - 0.001);
            _ui.Settle(15);
            Assert.Equal(1 + i, _attempts);
            _time.Advance(0.001);
            _ui.Until("pokus proběhl", () => _attempts == 2 + i);
        }
        _ui.Until("konec", () => controller.State is SessionState.Failed);
        Assert.Equal(new SessionState.Failed(FailureKind.Unreachable, "nikdo doma"), controller.State);
        _time.Advance(1000);
        _ui.Settle();
        Assert.Equal(7, _attempts);
        Assert.False(controller.IsBusy);
    }

    [Fact]
    public void NeverRetriesARejectedPassword()
    {
        var controller = Connected();
        var prompts = 0;
        controller.Login.PendingChanged += () => prompts++;
        _password = "nové";
        Last.End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        _time.Advance(1);
        _ui.Until("konec", () => controller.State is SessionState.Failed);
        Assert.Equal(new SessionState.Failed(FailureKind.AuthenticationFailed, "špatné heslo"), controller.State);
        _time.Advance(1000);
        _ui.Settle();
        Assert.Equal(2, _attempts);
        Assert.Equal(0, prompts);
        // Teprve uživatel to zkusí znovu, a rovnou s otázkou.
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is { Request.Attempt: 1 });
    }

    [Fact]
    public void AnAutomaticAttemptNeverAsks()
    {
        var controller = Connected();
        controller.Login.Forget();
        Last.End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        _time.Advance(1);
        _ui.Until("konec", () => controller.State is SessionState.Failed { Kind: FailureKind.AuthenticationFailed });
        Assert.Null(controller.Login.Pending);
    }

    [Theory]
    [InlineData(EndKind.RemoteClosed)]
    [InlineData(EndKind.ProtocolViolation)]
    [InlineData(EndKind.UserInitiated)]
    public void DoesNotReconnectAfterOtherEnds(EndKind kind)
    {
        var controller = Connected();
        Last.End.SetResult(new(kind, "důvod"));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        Assert.Equal(new SessionState.Ended(new(kind, "důvod")), controller.State);
        _time.Advance(1000);
        _ui.Settle();
        Assert.Equal(1, _attempts);
        _ui.Until("úklid", () => Last.IsDisposed);
    }

    [Fact]
    public void ACompletionThatBreaksItsPromiseStillEndsTheSession()
    {
        var controller = Connected();
        Last.End.SetException(new InvalidOperationException("tajné"));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        Assert.Equal(new SessionState.Ended(new(EndKind.ProtocolViolation, "InvalidOperationException")), controller.State);
    }

    // Zavření

    [Fact]
    public void ClosingWhileAskingEndsCleanly()
    {
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        var prompt = controller.Login.Pending!;
        Assert.True(controller.CloseAsync().IsCompleted);
        Assert.IsType<SessionState.Idle>(controller.State);
        Assert.Null(controller.Login.Pending);
        controller.Login.Answer(prompt, new("demo", "demo"), remember: true);
        _ui.Settle();
        Assert.IsType<SessionState.Idle>(controller.State);
        Assert.Empty(_sessions);
        Assert.Null(_secrets.Load(_profile.Id));
    }

    [Fact]
    public void AQuestionAskedAfterClosingIsCancelled()
    {
        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        Credentials? answer = new("", "");
        var isAnswered = false;
        var controller = Make(async (_, credentials, _, _) =>
        {
            started.SetResult();
            await gate.Task;
            answer = await credentials(new(_profile.Endpoint, 1), CancellationToken.None);
            isAnswered = true;
            throw new ConnectionFailedException(FailureKind.Cancelled);
        });
        controller.Connect();
        _ui.Until("začátek", () => started.Task.IsCompleted);
        _ = controller.CloseAsync();
        gate.SetResult();
        _ui.Until("odpověď", () => Volatile.Read(ref isAnswered));
        Assert.Null(answer);
        Assert.Null(controller.Login.Pending);
    }

    [Fact]
    public void ALateSessionOfAClosedAttemptIsDisposed()
    {
        var gate = new TaskCompletionSource<IDesktopSession>();
        // Konektor, který zrušení ignoruje.
        var controller = Make((_, _, _, _) => gate.Task);
        controller.Connect();
        _ui.Settle(20);
        _ = controller.CloseAsync();
        var late = new FakeSession();
        gate.SetResult(late);
        _ui.Until("úklid", () => late.IsDisposed);
        Assert.Null(controller.Session);
        Assert.IsType<SessionState.Idle>(controller.State);
    }

    [Fact]
    public void AStaleAttemptCannotDisturbANewOne()
    {
        var gates = new List<TaskCompletionSource<IDesktopSession>>();
        var controller = Make((_, _, progress, _) =>
        {
            var gate = new TaskCompletionSource<IDesktopSession>();
            lock (gates) gates.Add(gate);
            return gate.Task;
        });
        controller.Connect();
        _ui.Until("první", () => { lock (gates) return gates.Count == 1; });
        _ = controller.CloseAsync();
        controller.Connect();
        _ui.Until("druhý", () => { lock (gates) return gates.Count == 2; });
        gates[0].SetException(new ConnectionFailedException(FailureKind.Unreachable));
        _ui.Settle();
        Assert.IsType<SessionState.Connecting>(controller.State);
        gates[1].SetResult(new FakeSession());
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
    }

    [Fact]
    public void ClosingCancelsTheWaitForReconnecting()
    {
        var controller = Connected();
        Last.End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        _ = controller.CloseAsync();
        _ui.Until("časovač pryč", () => _time.TimerCount == 0);
        _time.Advance(1000);
        _ui.Settle();
        Assert.Equal(1, _attempts);
        Assert.IsType<SessionState.Idle>(controller.State);
    }

    [Theory]
    [InlineData("Connecting")]
    [InlineData("ReachingHost")]
    [InlineData("Connected")]
    [InlineData("Reconnecting 1")]
    public void ClosingFromACallbackIsSafe(string when)
    {
        Remember();
        var controller = Make();
        controller.StateChanged += _ => { if (_states[^1] == when) Assert.True(TestUi.Block(controller.CloseAsync())); };
        var layouts = 0;
        controller.LayoutChanged += _ => layouts++;
        controller.Connect();
        if (when.StartsWith("Reconnecting"))
        {
            _ui.Until("připojení", () => controller.State is SessionState.Connected);
            Last.End.SetResult(new(EndKind.ConnectionLost));
            _ui.Until("zavřeno", () => _states.Contains(when));
        }
        else _ui.Until("zavřeno", () => _states.Contains(when));
        _ui.Settle();
        Assert.IsType<SessionState.Idle>(controller.State);
        Assert.False(controller.IsBusy);
        Assert.Null(controller.Session);
        if (when == "Connected")
        {
            Assert.True(Last.IsDisposed);
            Assert.False(Last.HasListeners);
            Assert.Equal(0, layouts);
        }
    }

    [Fact]
    public void WaitingForCloseOnTheUiThreadDoesNotDeadlock()
    {
        var controller = Connected();
        // Úklid jádra potřebuje, aby doběhla obsluha události na jeho vlákně.
        Last.OnDispose = () => Task.Run(() => Last.Damage(new(0, 0, 1, 1)));
        Assert.True(TestUi.Block(controller.CloseAsync()));
        Assert.True(Last.IsDisposed);
    }

    [Fact]
    public void AnErrorWhileDisposingIsNotFatal()
    {
        var controller = Connected();
        Last.OnDispose = () => throw new InvalidOperationException();
        Assert.True(TestUi.Block(controller.CloseAsync()));
    }

    [Fact]
    public void ClosingForgetsTheVerifiedPassword()
    {
        var controller = Connected();
        _ = controller.CloseAsync();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
    }

    // Události

    [Fact]
    public void EventsArriveOnTheUiThreadAndNotAfterClosing()
    {
        var controller = Connected();
        var thread = Environment.CurrentManagedThreadId;
        var damage = new List<DamageRegion>();
        var seen = new List<string>();
        void Note(string what) { Assert.Equal(thread, Environment.CurrentManagedThreadId); seen.Add(what); }
        controller.PictureChanged += region => { Note("obraz"); damage.Add(region); };
        controller.LayoutChanged += layout => Note($"rozložení {layout.Generation}");
        controller.CursorChanged += _ => Note("kurzor");
        controller.Notice += notice => Note(notice.Kind.ToString());

        Assert.True(TestUi.Block(Task.Run(() =>
        {
            for (var i = 0; i < 100; i++) Last.Damage(new(i, 0, 1, 1));
            Last.ChangeLayout(new(3, new(10, 10), [FakeSession.First], [FakeSession.First]));
            Last.ChangeLayout(new(2, new(20, 20), [], []));
            Last.MoveCursor(new(null, false));
            Last.Tell(new(NoticeKind.RemoteScreenLocked));
        })));
        _ui.Until("všechno", () => seen.Count >= 4);
        Assert.Equal(["obraz", "rozložení 3", "kurzor", "RemoteScreenLocked"], seen);
        Assert.Equal(new(0, 0, 100, 1), Assert.Single(damage).Bounds);
        Assert.Equal(3, controller.Layout.Generation);
        Assert.False(controller.Cursor.IsVisible);
        Assert.True(controller.IsRemoteScreenLocked);

        Last.Damage(new(0, 0, 1, 1));
        Last.Tell(new(NoticeKind.Bell));
        _ = controller.CloseAsync();
        _ui.Settle();
        Assert.Equal(4, seen.Count);
    }

    [Fact]
    public void ShowsTheMainDisplayFirstAndRemembersTheChoice()
    {
        var both = new DesktopLayout(1, new(300, 100), [FakeSession.First, FakeSession.Second], [FakeSession.First, FakeSession.Second]);
        _makeSession = () => new() { Layout = both };
        var controller = Connected();
        Assert.Equal([22u], Last.Selections);
        controller.SelectDisplay(null);
        Assert.Equal([22u, null], Last.Selections);
        controller.SelectDisplay(11);
        Assert.Equal(11u, controller.SelectedDisplay);

        Last.End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        _time.Advance(1);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        Assert.Equal([11u], Last.Selections);
        // Vybraný displej zmizel.
        Last.ChangeLayout(both with { Generation = 2, AllDisplays = [FakeSession.Second with { Id = 33 }, FakeSession.Second] });
        _ui.Until("náhrada", () => controller.SelectedDisplay == 33);
    }

    // Vstup

    /// <summary>Vlákno rozhraní může stát; Mac mu mezitím nesmí zaplnit paměť.</summary>
    [Fact]
    public void AFloodFromTheMacIsMergedForTheUi()
    {
        var controller = Connected();
        var session = Last;
        int cursors = 0, notices = 0;
        controller.CursorChanged += _ => cursors++;
        controller.Notice += _ => notices++;
        for (var i = 0; i < 1000; i++)
        {
            session.MoveCursor(new(null, true, new(i, 0)));
            session.Tell(new(NoticeKind.Bell));
            session.Tell(new(i % 2 == 0 ? NoticeKind.RemoteScreenUnlocked : NoticeKind.RemoteScreenLocked));
            session.Tell(new(NoticeKind.Message, "x"));
        }
        _ui.Settle();
        Assert.Equal(1, cursors);
        Assert.Equal(999, controller.Cursor.RemotePosition!.Value.X);
        Assert.True(notices <= 17, $"{notices} sdělení");
        Assert.True(controller.IsRemoteScreenLocked);
    }

    [Fact]
    public void InputNeedsAConnectedAndActiveSession()
    {
        var controller = Connected(text: _ => new("c"));
        var ctrl = new WindowsKeyEvent(0x1D, false, 0xA2, true);
        Assert.False(controller.HandleKey(ctrl).Swallow);
        Assert.Empty(Last.Input);

        controller.SetActive(true, [0xA0]);
        Assert.True(controller.HandleKey(ctrl).Swallow);
        controller.HandleKey(new(0x2E, false, 0x43, true));
        controller.SetActive(false);
        Assert.Equal(
        [
            new KeyInput(0xE1, KeyPhase.Down, null), new KeyInput(0xE3, KeyPhase.Down, null), new KeyInput(0x06, KeyPhase.Down, "c"),
            new KeyInput(0x06, KeyPhase.Up, "c"), new KeyInput(0xE3, KeyPhase.Up, null), new KeyInput(0xE1, KeyPhase.Up, null), "<pustit vše>",
        ], Last.Input);

        var session = Last;
        _ = controller.CloseAsync();
        controller.SetActive(true);
        Assert.False(controller.HandleKey(ctrl).Swallow);
        session.Input.Clear();
        controller.SendPointer(new(1, 1), PointerButtons.Left);
        controller.SendScroll(new(1, 1), new(0, 1, false));
        controller.SendText("x");
        controller.SendShortcut(0xE3, 0x2C);
        Assert.Empty(session.Input);
    }

    [Fact]
    public void AComposedCharacterIsSentAsText()
    {
        var controller = Connected(text: query => query.VirtualKey == 0xBB ? new("´", IsDead: true) : new("é"));
        controller.SetActive(true);
        controller.HandleKey(new(0x0D, false, 0xBB, true));
        controller.HandleKey(new(0x0D, false, 0xBB, false));
        controller.HandleKey(new(0x12, false, 0x45, true));
        controller.HandleKey(new(0x12, false, 0x45, false));
        Assert.Equal(["é"], Last.Input);
    }

    [Fact]
    public void AShortcutIsHeldForAMoment()
    {
        var controller = Connected();
        KeyInput[] press = [new(0xE3, KeyPhase.Down, null), new(0x2C, KeyPhase.Down, null)];
        KeyInput[] release = [new(0x2C, KeyPhase.Up, null), new(0xE3, KeyPhase.Up, null)];
        controller.SendShortcut(0xE3, 0x2C);
        _ui.Settle();
        Assert.Equal(press, Last.Input.OfType<KeyInput>());
        _time.Advance(0.075);
        _ui.Until("uvolnění", () => Last.Input.OfType<KeyInput>().Count() == 4);
        Assert.Equal([.. press, .. release], Last.Input.OfType<KeyInput>());

        // Ztráta fokusu uprostřed ji pustí hned a časovač už podruhé nic neudělá.
        Last.Input.Clear();
        controller.SendShortcut(0xE3, 0x2C);
        controller.ReleaseInput();
        _time.Advance(1);
        _ui.Settle();
        Assert.Equal([.. press, .. release], Last.Input.OfType<KeyInput>());
    }

    [Fact]
    public void AHiddenWindowStaysSuspendedAfterReconnecting()
    {
        var controller = Connected();
        controller.SetSuspended(true);
        Assert.True(Last.IsSuspended);
        Last.End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        _time.Advance(1);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        Assert.True(Last.IsSuspended);
        controller.SetSuspended(false);
        Assert.False(Last.IsSuspended);
    }

    [Fact]
    public void ClipboardFollowsTheProfileAndTheFocus()
    {
        var controller = Connected();
        _clipboard.Copy("odsud");
        controller.SetActive(true);
        Assert.Equal(new("odsud", false), Assert.Single(Last.SentClipboard));
        controller.SetActive(false);
        _clipboard.Copy("bez fokusu");
        _time.Advance(10);
        _ui.Settle();
        Assert.Single(Last.SentClipboard);

        _ = controller.CloseAsync();
        Remember();
        var other = Make(profile: _profile with { SharesClipboard = false });
        other.Connect();
        _ui.Until("připojení", () => other.State is SessionState.Connected);
        other.SetActive(true);
        _clipboard.Copy("nesdílet");
        Last.Copy("odtamtud");
        _time.Advance(10);
        _ui.Settle();
        Assert.Empty(Last.SentClipboard);
        Assert.Equal(0, Last.FetchCount);
        Assert.Equal("nesdílet", _clipboard.Content!.Text);
    }

    [Fact]
    public void EveryStateHasATitle()
    {
        foreach (var kind in Enum.GetValues<FailureKind>()) Assert.NotEqual("Připojení se nezdařilo", kind.Title());
        foreach (var kind in Enum.GetValues<FailureKind>()) Assert.Equal(kind == FailureKind.Cancelled, kind.Advice().Length == 0);
        foreach (var kind in Enum.GetValues<EndKind>()) Assert.NotEqual("Relace skončila", kind.Title());
        foreach (var phase in Enum.GetValues<ConnectionPhase>()) Assert.NotEqual("Připojuji", phase.Title());
        foreach (var phase in Enum.GetValues<ConnectionPhase>()) Assert.NotEmpty(phase.Advice());
    }
}
