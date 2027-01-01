using System.Net.Sockets;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public sealed class SessionControllerTests : IDisposable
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
    private volatile ConnectRequest? _request;
    private string _password = "demo";
    private Func<int, Exception?> _failure = _ => null;
    private Func<FakeSession> _makeSession = () => new();

    /// <summary>Chová se jako jádro: ptá se, dokud heslo nesedí nebo uživatel otázku nezruší.</summary>
    private async Task<IDesktopSession> Connector(ConnectRequest request, IProgress<ConnectionPhase> progress, CancellationToken cancellation)
    {
        var number = Interlocked.Increment(ref _attempts);
        _request = request;
        progress.Report(ConnectionPhase.ReachingHost);
        if (_failure(number) is { } error) throw error;
        progress.Report(ConnectionPhase.Authenticating);
        for (var attempt = 1; ; attempt++)
        {
            var answer = await request.Prompts.CredentialsAsync(new(request.Profile.Endpoint, attempt, attempt > 1 ? "špatné heslo" : null), cancellation);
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
        controller.Login.Answer(Question(controller)!, new("demo", _password), remember);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        return controller;
    }

    private static SessionPrompt.Login? Question(SessionController controller) => controller.Login.Pending as SessionPrompt.Login;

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
        var first = Question(controller)!;
        Assert.Equal(("demo", 1), (first.Username, first.Request.Attempt));
        controller.Login.Answer(first, new("demo", "špatné"), remember: true);
        _ui.Until("druhá otázka", () => Question(controller)?.Request.Attempt == 2);
        Assert.Null(_secrets.Load(_profile.Id));
        Assert.Equal("špatné heslo", Question(controller)!.Request.PreviousFailure);
        // Opožděná odpověď na první otázku nesmí platit pro druhou.
        controller.Login.Answer(first, new("demo", "demo"), remember: true);
        Assert.NotNull(controller.Login.Pending);
        controller.Login.Answer(Question(controller)!, new("demo", "demo"), remember: true);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal(new("demo", "demo", "mac.local:5900"), _secrets.Load(_profile.Id));
    }

    [Fact]
    public void DoesNotSaveWithoutBeingAskedAndRemovesTheOldOne()
    {
        Remember("staré");
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka po odmítnutí", () => Question(controller)?.Request.Attempt == 2);
        controller.Login.Answer(Question(controller)!, new("demo", "demo"));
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

    /// <summary>Rychlé připojení: heslo neuloží, ani kdyby o to okno požádalo, a po konci relace ho nemá ani v paměti.</summary>
    [Fact]
    public void ATemporaryConnectionLeavesNoPassword()
    {
        // Ani uložené heslo se stejným číslem se k němu nedostane.
        Remember();
        var controller = new SessionController(_profile, new(Connector, _secrets, _ui) { Time = _time, IsTemporary = true });
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        Assert.Equal((1, false), (Question(controller)!.Request.Attempt, Question(controller)!.CanRemember));
        _secrets.Delete(_profile.Id);
        controller.Login.Answer(Question(controller)!, new("demo", "demo"), remember: true);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Null(_secrets.Load(_profile.Id));

        // Výpadek relaci nekončí, takže se obnoví bez ptaní.
        Last.End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("výpadek", () => controller.State is SessionState.Reconnecting);
        _time.Advance(1);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        Last.End.SetResult(new(EndKind.RemoteClosed));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        controller.Connect();
        _ui.Until("nová otázka", () => controller.Login.Pending is not null);
        Assert.Equal(1, Question(controller)!.Request.Attempt);
    }

    /// <summary>Import nebo úprava mohly účet zapsat jinou podobou téhož písmene; uložené heslo k němu patří dál.</summary>
    [Theory, InlineData("žofie", "z\u030Cofie"), InlineData("z\u030Cofie", "žofie")]
    public void TheSavedPasswordFitsBothFormsOfAnAccent(string inProfile, string saved)
    {
        Remember(username: saved);
        var controller = Make(profile: _profile with { Username = inProfile });
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Null(controller.Login.Pending);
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
        Assert.Equal(1, Question(controller)!.Request.Attempt);
    }

    [Fact]
    public void NeverSendsASavedPasswordWhenTheCoreTalksToAnotherServer()
    {
        Remember();
        Credentials? given = new("", "");
        var controller = Make(async (request, _, cancellation) =>
        {
            given = await request.Prompts.CredentialsAsync(new(new("zlý.local", 5900), 1), cancellation);
            throw new ConnectionFailedException(FailureKind.Cancelled);
        });
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer(Question(controller)!, null);
        _ui.Until("konec", () => controller.State is SessionState.Idle);
        Assert.Null(given);
    }

    [Fact]
    public void ARejectedSavedPasswordIsNotTriedAgain()
    {
        Remember("staré");
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka", () => Question(controller)?.Request.Attempt == 2);
        controller.Login.Answer(Question(controller)!, null);
        _ui.Until("zrušení", () => controller.State is SessionState.Idle);
        controller.Connect();
        _ui.Until("rovnou otázka", () => controller.Login.Pending is not null);
        Assert.Equal(1, Question(controller)!.Request.Attempt);
    }

    [Fact]
    public void CancellingThePromptReturnsToIdle()
    {
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer(Question(controller)!, null);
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
        controller.Login.Answer(Question(controller)!, new("demo", "demo"), remember: true);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal("Heslo se nepodařilo uložit. Trezor je zamčený.", Assert.Single(notices).Text());
    }

    private sealed class BrokenSecretStore : ISecretStore
    {
        public SavedCredentials? Load(Guid id, SecretKind kind) => throw new SecretStoreException("Trezor je zamčený.");
        public void Save(Guid id, SavedCredentials credentials, SecretKind kind) => throw new SecretStoreException("Trezor je zamčený.");
        public void Delete(Guid id, SecretKind kind) => throw new SecretStoreException("Trezor je zamčený.");
    }

    // Přístupové údaje

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private (LoginStore Logins, SharedLogin Login) Shared(string? password, string username = "demo")
    {
        var login = new SharedLogin { Name = "Firma", Username = username };
        var logins = new LoginStore(_directory, _secrets);
        logins.Save(login, password);
        return (logins, login);
    }

    private SessionController MakeShared(LoginStore logins, SharedLogin login, ProfileKind kind = ProfileKind.MacScreenSharing, Action<ConnectRequest>? seen = null) => new(
        _profile with { Login = login.Id, Username = "zastaralé", Kind = kind },
        new((request, progress, cancellation) =>
        {
            seen?.Invoke(request);
            return Connector(request, progress, cancellation);
        }, _secrets, _ui) { Time = _time, Logins = logins });

    [Theory, InlineData(ProfileKind.MacScreenSharing), InlineData(ProfileKind.Windows)]
    public void ASharedLoginConnectsWithoutAsking(ProfileKind kind)
    {
        var (logins, login) = Shared("demo");
        // Vlastní heslo připojení se nepoužije ani nezmění.
        Remember("vlastní", username: "zastaralé");
        ConnectRequest? request = null;
        var controller = MakeShared(logins, login, kind, seen => request = seen);
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal("demo", request!.Profile.Username);
        Assert.Equal("vlastní", _secrets.Load(_profile.Id)!.Password);
    }

    [Fact]
    public void ANewSharedPasswordIsSavedToTheLogin()
    {
        var (logins, login) = Shared("staré");
        var controller = MakeShared(logins, login);
        controller.Connect();
        _ui.Until("otázka po odmítnutí", () => Question(controller)?.Request.Attempt == 2);
        var question = Question(controller)!;
        Assert.Equal((login, "demo", false), (question.Shared, question.Username, question.AsksForUsername));
        // Jiný účet se do společných údajů nedostane, ani kdyby ho okno poslalo.
        controller.Login.Answer(question, new("petr", "demo"), remember: true);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal(new("demo", "demo", ""), _secrets.Load(login.Id, SecretKind.Login));
        Assert.Null(_secrets.Load(_profile.Id));
    }

    /// <summary>Jinde to heslo může platit, takže ho odmítnutí jedním počítačem bez souhlasu nesmí smazat.</summary>
    [Fact]
    public void ASharedPasswordSurvivesARefusal()
    {
        var (logins, login) = Shared("jinde platné");
        var controller = MakeShared(logins, login);
        controller.Connect();
        _ui.Until("otázka po odmítnutí", () => Question(controller)?.Request.Attempt == 2);
        controller.Login.Answer(Question(controller)!, new("demo", "demo"));
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal("jinde platné", _secrets.Load(login.Id, SecretKind.Login)!.Password);
        // Pro tuhle relaci platí to, co prošlo.
        Last.End.SetResult(new(EndKind.RemoteClosed));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
    }

    [Fact]
    public void ALoginEditedMeanwhileIsUsedNextTime()
    {
        var (logins, login) = Shared("demo");
        var controller = MakeShared(logins, login);
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        logins.Save(login, "nové");
        _password = "nové";
        Last.End.SetResult(new(EndKind.RemoteClosed));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        controller.Connect();
        _ui.Until("připojení novým heslem", () => controller.State is SessionState.Connected);
        // S jiným účtem se neodešle ani heslo, které je jen v paměti.
        logins.Save(login with { Username = "petr" }, "");
        Last.End.SetResult(new(EndKind.RemoteClosed));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        Assert.Equal(("petr", 1), (Question(controller)!.Username, Question(controller)!.Request.Attempt));
    }

    [Fact]
    public void APasswordForADeletedLoginIsNotSaved()
    {
        var (logins, login) = Shared(null);
        var controller = MakeShared(logins, login);
        List<SessionNotice> notices = [];
        controller.Notice += notices.Add;
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        logins.Delete(login.Id);
        controller.Login.Answer(Question(controller)!, new("demo", "demo"), remember: true);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Null(_secrets.Load(login.Id, SecretKind.Login));
        Assert.Contains("mezitím změnily", Assert.Single(notices).Text());
    }

    /// <summary>Údaje tu nejsou: platí účet připojení a jeho vlastní heslo.</summary>
    [Fact]
    public void AMissingLoginMeansTheOwnAccount()
    {
        Remember();
        var controller = new SessionController(_profile with { Login = Guid.NewGuid() }, new(Connector, _secrets, _ui) { Time = _time, Logins = new(_directory, _secrets) });
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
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

    [Fact]
    public void RefusesProfilesItCannotOpen()
    {
        Assert.Throws<ArgumentException>(() => Make(profile: _profile with { Kind = ProfileKind.Ssh }));
        Assert.Null(Texts.Limitation(_profile with { Kind = ProfileKind.Ssh }));
        // Starý zápis, odkaz na tunel i odkaz na tunel, který neexistuje, a to u každého druhu.
        foreach (var profile in new[] { _profile with { Tunnel = new(Username: "a") }, _profile with { SshTunnel = Guid.NewGuid() }, _profile with { Kind = ProfileKind.Windows, Tunnel = new() } })
        {
            var controller = Make(profile: profile);
            controller.Connect();
            Assert.NotNull(Texts.Limitation(profile));
            Assert.Equal(new SessionState.Failed(FailureKind.OtherProtocol, Texts.Limitation(profile)), controller.State);
        }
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

    private void LoseAndReturn(SessionController controller, int attempt, string? detail = null)
    {
        Last.End.SetResult(new(EndKind.ConnectionLost, detail));
        _ui.Until($"obnovování {attempt}", () => controller.State is SessionState.Reconnecting reconnecting && reconnecting.Attempt == attempt);
        _time.Advance(Delays[attempt - 1]);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
    }

    /// <summary>Spojení se pokaždé povede, ale obraz se hned zase rozbije, třeba v dekodéru. Nesmí to běžet donekonečna.</summary>
    [Fact]
    public void ASessionThatAlwaysBreaksIsGivenUp()
    {
        var controller = Connected();
        for (var attempt = 1; attempt <= Delays.Length; attempt++) LoseAndReturn(controller, attempt, "rozbitý obraz");
        Last.End.SetResult(new(EndKind.ConnectionLost, "rozbitý obraz"));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        Assert.Equal(new SessionState.Ended(new(EndKind.ConnectionLost, "rozbitý obraz")), controller.State);
        Assert.Equal(1 + Delays.Length, _attempts);
    }

    /// <summary>Výpadky po delší době spolu nesouvisejí.</summary>
    [Fact]
    public void AStableSessionStartsCountingAgain()
    {
        var controller = Connected();
        for (var loss = 0; loss < 2 * Delays.Length; loss++)
        {
            _time.Advance(TerminalController.StableAfter.TotalSeconds + 1);
            LoseAndReturn(controller, 1);
        }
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
        _ui.Until("otázka", () => Question(controller) is { Request.Attempt: 1 });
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
        var prompt = Question(controller)!;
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
        var controller = Make(async (request, _, _) =>
        {
            started.SetResult();
            await gate.Task;
            answer = await request.Prompts.CredentialsAsync(new(_profile.Endpoint, 1), CancellationToken.None);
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
        var controller = Make((_, _, _) => gate.Task);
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
        var controller = Make((_, _, _) =>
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

    [Theory]
    [InlineData(ProfileKind.MacScreenSharing)]
    [InlineData(ProfileKind.Windows)]
    [InlineData(ProfileKind.Ssh)]
    public void EveryStateHasATitle(ProfileKind profile)
    {
        List<string> texts = [];
        foreach (var kind in Enum.GetValues<FailureKind>())
        {
            Assert.NotEqual("Připojení se nezdařilo", kind.Title(profile));
            Assert.Equal(kind == FailureKind.Cancelled, kind.Advice(profile).Length == 0);
            texts.AddRange([kind.Title(profile), kind.Advice(profile)]);
        }
        foreach (var kind in Enum.GetValues<EndKind>())
        {
            Assert.NotEqual("Relace skončila", kind.Title(profile));
            texts.AddRange([kind.Title(profile), kind.Advice(profile)]);
        }
        foreach (var phase in Enum.GetValues<ConnectionPhase>())
        {
            Assert.NotEqual("Připojuji", phase.Title(profile));
            Assert.NotEmpty(phase.Advice(profile));
            texts.AddRange([phase.Title(profile), phase.Advice(profile)]);
        }
        // Rady pro Mac nemají u Windows a SSH co dělat; SSH server ale na Macu běžet může.
        if (profile != ProfileKind.MacScreenSharing) Assert.DoesNotContain(texts, text => text.Replace("Na Macu je to Nastavení", "").Contains("Mac") || text.Contains("macOS"));
    }

    // Vzdálené Windows

    private SessionController ConnectedToWindows(LockState? locks = null, DisplayRequest? display = null)
    {
        _makeSession = () => new FakeWindows();
        var controller = new SessionController(new() { Kind = ProfileKind.Windows, Host = "pc", Port = 3389, Username = "demo" }, new(Connector, _secrets, _ui)
        {
            Time = _time, KeyboardLayout = () => 0x405, Locks = () => locks ?? default,
        });
        if (display is { } size) controller.SetDisplay(size);
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer(Question(controller)!, new("demo", "demo"));
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        return controller;
    }

    [Fact]
    public void WindowsDesktopFollowsTheWindow()
    {
        var controller = ConnectedToWindows(display: new(new(1201, 700), 150));
        Assert.Equal(new DisplayRequest(new(1200, 700), 150), _request!.Display);
        Assert.Equal(0x405u, _request.KeyboardLayout);
        var sizes = ((FakeWindows)Last).Sizes;
        _time.Advance(1);
        _ui.Settle();
        Assert.Empty(sizes);

        // Během tažení nic, až po chvíli klidu jednou.
        for (var width = 1000; width <= 1008; width += 2)
        {
            controller.SetDisplay(new(new(width, 700), 150));
            _time.Advance(0.3);
            _ui.Settle(5);
        }
        Assert.Empty(sizes);
        _time.Advance(0.1);
        _ui.Until("změna", () => sizes.Count == 1);
        Assert.Equal(new DisplayRequest(new(1008, 700), 150), sizes[0]);

        // Tam a zpátky, minimalizace a jen lichý pixel navíc nejsou změna.
        controller.SetDisplay(new(new(800, 700), 150));
        controller.SetDisplay(new(new(1009, 700), 150));
        controller.SetDisplay(new(new(0, 0), 150));
        _time.Advance(1);
        _ui.Settle();
        Assert.Single(sizes);
        controller.SetDisplay(new(new(20001, 60), 1000));
        _time.Advance(0.4);
        _ui.Until("meze", () => sizes.Count == 2);
        Assert.Equal(new DisplayRequest(new(8192, 200), 500), sizes[1]);

        // Okno se změnilo za výpadku.
        Last.End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        controller.SetDisplay(new(new(640, 480), 100));
        _time.Advance(1);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        _time.Advance(0.4);
        _ui.Until("nová plocha", () => ((FakeWindows)Last).Sizes.Count == 1);
        Assert.Equal(new DisplayRequest(new(640, 480), 100), ((FakeWindows)Last).Sizes[0]);
    }

    /// <summary>Server, který velikost plochy neumí změnit za běhu, kvůli ní spojení ukončí. Častá změna velikosti okna relaci nesmí
    /// vyčerpat pokusy, ale konec s udaným důvodem je porucha jako každá jiná.</summary>
    [Theory, InlineData(null, 1), InlineData("rozbitý obraz", 2)]
    public void ReconnectingToResizeIsNotAFailure(string? detail, int attempt)
    {
        var controller = ConnectedToWindows(display: new(new(1200, 700), 100));
        LoseAndReturn(controller, 1, "výpadek");
        controller.SetDisplay(new(new(1400, 800), 100));
        _time.Advance(1);
        _ui.Until("změna velikosti", () => ((FakeWindows)Last).Sizes.Count == 1);
        LoseAndReturn(controller, attempt, detail);
    }

    [Fact]
    public void LocksAreSentOnFocusAndAfterEachChange()
    {
        var locks = new LockState(false, true, false);
        var controller = ConnectedToWindows(locks);
        Assert.Empty(Last.Input);
        controller.SetActive(true, [0xA0]);
        // Zámky první, protože Windows při nich pouštějí modifikátory.
        Assert.Equal([locks, new KeyInput(0xE1, KeyPhase.Down, null)], Last.Input);
        Last.Input.Clear();
        Assert.False(controller.HandleKey(new(0x3A, false, 0x14, true)).Swallow);
        Assert.False(controller.HandleKey(new(0x3A, false, 0x14, false)).Swallow);
        _ui.Until("zámky", () => Last.Input.Count == 3);
        Assert.Equal([new KeyInput(0x39, KeyPhase.Down, null), new KeyInput(0x39, KeyPhase.Up, null), locks], Last.Input);

        controller.HandleKey(new(0x3A, false, 0x14, false));
        controller.SetActive(false);
        Last.Input.Clear();
        _ui.Settle();
        Assert.Empty(Last.Input);
    }

    /// <summary>Uvolnění samotného Alt by ve Windows otevřelo nabídku; relace ho musí pustit sama a vědět proč.</summary>
    [Fact]
    public void LosingFocusLetsWindowsReleaseEverythingAtOnce()
    {
        var controller = ConnectedToWindows();
        controller.SetActive(true);
        controller.HandleKey(new(0x38, false, 0xA4, true));
        Last.Input.Clear();
        controller.SetActive(false);
        Assert.Equal(["<pustit vše>"], Last.Input);
        controller.SetActive(true);
        Assert.False(controller.HandleKey(new(0x38, false, 0xA4, false)).Swallow);
    }

    // Důvěra a heslo ke klíči

    private static readonly TrustRequest Unknown = new(new("pc", 3389), KnownServer.RdpCertificate, "SHA256:AB", null);

    /// <summary>Konektor, který položí jednu otázku a řekne, co na ni dostal.</summary>
    private (SessionController Controller, Func<TrustAnswer?> Answer) Trusting(TrustRequest question)
    {
        TrustAnswer? answer = null;
        var controller = Make(async (request, _, cancellation) =>
        {
            var given = await request.Prompts.TrustAsync(question, cancellation);
            answer = given;
            if (given == TrustAnswer.Refuse) throw new ConnectionFailedException(FailureKind.HostKeyRejected);
            return new FakeSession();
        }, new() { Kind = ProfileKind.Windows, Host = "pc", Port = 3389 });
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        return (controller, () => answer);
    }

    [Theory]
    [InlineData(TrustAnswer.Once)]
    [InlineData(TrustAnswer.Remember)]
    public void AnUnknownServerNeedsApproval(TrustAnswer answer)
    {
        var (controller, given) = Trusting(Unknown);
        var prompt = Assert.IsType<SessionPrompt.Trust>(controller.Login.Pending);
        Assert.Equal((Unknown, false), (prompt.Request, prompt.IsChanged));
        controller.Login.Answer(prompt, answer);
        Assert.Null(controller.Login.Pending);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal(answer, given());
    }

    [Theory]
    [InlineData(TrustAnswer.Once)]
    [InlineData(TrustAnswer.Remember)]
    [InlineData(TrustAnswer.Refuse)]
    public void AChangedServerCannotBeAccepted(TrustAnswer answer)
    {
        var (controller, given) = Trusting(Unknown with { PreviousFingerprint = "SHA256:CD" });
        var prompt = Assert.IsType<SessionPrompt.Trust>(controller.Login.Pending);
        Assert.True(prompt.IsChanged);
        controller.Login.Answer(prompt, answer);
        _ui.Until("odmítnutí", () => controller.State is SessionState.Failed);
        Assert.Equal(TrustAnswer.Refuse, given());
        Assert.Equal(new SessionState.Failed(FailureKind.HostKeyRejected), controller.State);
    }

    [Fact]
    public void ClosingRefusesTheServer()
    {
        var (controller, given) = Trusting(Unknown);
        var prompt = (SessionPrompt.Trust)controller.Login.Pending!;
        _ = controller.CloseAsync();
        controller.Login.Answer(prompt, TrustAnswer.Remember);
        _ui.Until("odpověď", () => given() is not null);
        Assert.Equal(TrustAnswer.Refuse, given());
    }

    /// <summary>„Připojit jen teď“ platí i po výpadku, ale jen pro stejný klíč nebo certifikát a jen do odpojení.</summary>
    [Theory]
    [InlineData("SHA256:AB", TrustAnswer.Once, true)]
    [InlineData("SHA256:jiný", TrustAnswer.Once, false)]
    [InlineData("SHA256:AB", TrustAnswer.Remember, false)]
    public void ApprovalForNowSurvivesALostConnection(string later, TrustAnswer answer, bool reconnects)
    {
        var fingerprint = "SHA256:AB";
        var controller = Make(async (request, _, cancellation) =>
            await request.Prompts.TrustAsync(Unknown with { Fingerprint = Volatile.Read(ref fingerprint) }, cancellation) == TrustAnswer.Refuse
                ? throw new ConnectionFailedException(FailureKind.HostKeyRejected)
                : new FakeSession(), new() { Kind = ProfileKind.Windows, Host = "pc", Port = 3389 });
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer((SessionPrompt.Trust)controller.Login.Pending!, answer);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);

        Volatile.Write(ref fingerprint, later);
        ((FakeSession)controller.Session!).End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        _time.Advance(1);
        _ui.Until("výsledek", () => controller.State is SessionState.Connected or SessionState.Failed);
        Assert.Equal(reconnects, controller.State is SessionState.Connected);
        Assert.Null(controller.Login.Pending);
        if (!reconnects) return;

        _ = controller.CloseAsync();
        controller.Connect();
        _ui.Until("otázka po odpojení", () => controller.Login.Pending is SessionPrompt.Trust);
    }

    [Fact]
    public void AnAutomaticAttemptRefusesAnUnknownServer()
    {
        var asks = false;
        var controller = Make(async (request, _, cancellation) =>
        {
            if (Volatile.Read(ref asks) && await request.Prompts.TrustAsync(Unknown, cancellation) == TrustAnswer.Refuse)
                throw new ConnectionFailedException(FailureKind.Unreachable);
            return new FakeSession();
        });
        var prompts = 0;
        controller.Login.PendingChanged += () => prompts++;
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        asks = true;
        ((FakeSession)controller.Session!).End.SetResult(new(EndKind.ConnectionLost));
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        _time.Advance(1);
        _ui.Until("konec", () => controller.State is SessionState.Failed);
        Assert.Equal(new SessionState.Failed(FailureKind.HostKeyRejected), controller.State);
        Assert.Equal(0, prompts);
    }
}
