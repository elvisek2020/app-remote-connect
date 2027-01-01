using System.Text;
using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public sealed class TerminalControllerTests
{
    private readonly TestUi _ui = new();
    private readonly ManualTime _time = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly InMemorySshKeyStore _keys = new();
    private readonly ConnectionProfile _profile = ConnectionProfile.Create(ProfileKind.Ssh) with { Host = "Pi.local", Username = "pi" };
    private readonly List<FakeTerminal> _terminals = [];
    private readonly List<string> _states = [];
    private readonly List<SessionNotice> _notices = [];
    private readonly StringBuilder _screen = new();
    private int _attempts;
    private string _password = "heslo";
    private TerminalSize _askedSize;
    private Func<FakeTerminal> _make = () => new();
    private Func<int, Exception?> _failure = _ => null;
    /// <summary>Co konektor udělá před otázkou na heslo; true znamená, že už heslo nepotřebuje.</summary>
    private Func<ISessionPrompts, CancellationToken, Task<bool>> _before = (_, _) => Task.FromResult(false);

    private async Task<ITerminalSession> Connector(ConnectRequest request, Func<TerminalSize> size, IProgress<ConnectionPhase> progress, CancellationToken cancellation)
    {
        var number = Interlocked.Increment(ref _attempts);
        progress.Report(ConnectionPhase.ReachingHost);
        if (_failure(number) is { } error) throw error;
        if (!await _before(request.Prompts, cancellation))
        {
            for (var attempt = 1; ; attempt++)
            {
                var answer = await request.Prompts.CredentialsAsync(new(request.Profile.Endpoint, attempt, attempt > 1 ? "nesouhlasí" : null), cancellation);
                if (answer is null) throw new ConnectionFailedException(FailureKind.Cancelled);
                if (answer.Password == _password) break;
            }
        }
        _askedSize = size();
        var terminal = _make();
        lock (_terminals) _terminals.Add(terminal);
        return terminal;
    }

    private TerminalController Make(ConnectionProfile? profile = null, double[]? delays = null)
    {
        var controller = new TerminalController(profile ?? _profile, new(Connector, _secrets, _ui)
        {
            Keys = _keys, Time = _time, ReconnectDelays = [.. (delays ?? [1, 2, 4]).Select(TimeSpan.FromSeconds)],
        });
        controller.StateChanged += state => _states.Add(state switch
        {
            SessionState.Connecting connecting => connecting.Phase?.ToString() ?? "Connecting",
            SessionState.Reconnecting reconnecting => $"Reconnecting {reconnecting.Attempt}",
            _ => state.GetType().Name,
        });
        controller.Notice += _notices.Add;
        return controller;
    }

    private void Display(TerminalController controller) => controller.Attach(data =>
    {
        _screen.Append(Encoding.UTF8.GetString(data.Span));
        controller.Acknowledge(data.Length);
    });

    private FakeTerminal Last { get { lock (_terminals) return _terminals[^1]; } }

    private TerminalController Connected(ConnectionProfile? profile = null, double[]? delays = null)
    {
        _secrets.Save(_profile.Id, new("pi", _password, "pi.local:22"));
        var controller = Make(profile, delays);
        Display(controller);
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        return controller;
    }

    private void Drop(TerminalController controller, string next = "Reconnecting")
    {
        var terminal = Last;
        terminal.End(new IOException("výpadek"));
        _ui.Until("výpadek", () => controller.State.GetType().Name == next);
        _ui.Until("úklid", () => terminal.IsDisposed);
    }

    // Přístupové údaje

    [Fact]
    public void ASharedLoginBringsItsAccountKeyAndPassphrase()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");
        try
        {
            var key = Guid.NewGuid();
            _keys.Save(new(new(key, "Klíč", "ssh-ed25519", [1], false), [1], "heslo ke klíči"));
            var login = new SharedLogin { Name = "Servery", Username = "root", ImportedKey = key };
            var logins = new LoginStore(directory, _secrets);
            logins.Save(login, _password);
            ConnectRequest? request = null;
            string? passphrase = null;
            _before = async (prompts, cancellation) => { passphrase = await prompts.PassphraseAsync(new("Klíč", 1), cancellation); return false; };
            var controller = new TerminalController(_profile with { Username = "", Login = login.Id }, new((seen, size, progress, cancellation) =>
            {
                request = seen;
                return Connector(seen, size, progress, cancellation);
            }, _secrets, _ui) { Keys = _keys, Logins = logins, Time = _time });
            controller.Connect();
            _ui.Until("připojení", () => controller.State is SessionState.Connected);
            Assert.Equal(("root", new SshLoginMethod.ImportedKey(key), "heslo ke klíči"), (request!.Profile.Username, request.Profile.SshLogin, passphrase));

            // Bez údajů a bez vlastního účtu není kam se hlásit.
            var lost = new TerminalController(_profile with { Username = "", Login = Guid.NewGuid() }, new(Connector, _secrets, _ui) { Logins = logins });
            lost.Connect();
            Assert.IsType<SessionState.Failed>(lost.State);
        }
        finally { Directory.Delete(directory, true); }
    }

    // Připojení

    [Fact]
    public void PasswordLoginOutputAndInput()
    {
        var controller = Make();
        Display(controller);
        controller.Resize(new(100, 30));
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        var prompt = Assert.IsType<SessionPrompt.Login>(controller.Login.Pending);
        Assert.Equal(("pi", false), (prompt.Username, prompt.AsksForUsername));
        controller.Send("ztratí se"u8.ToArray());
        controller.Login.Answer(prompt, new("pi", "heslo"), remember: true);
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal(["Connecting", "ReachingHost", "Connected"], _states);
        Assert.Equal(new("pi", "heslo", "pi.local:22"), _secrets.Load(_profile.Id));
        Assert.Equal(new(100, 30), _askedSize);

        Last.Print("Příliš žluťoučký kůň");
        _ui.Until("výstup", () => _screen.ToString() == "Příliš žluťoučký kůň");
        controller.Send("ls\r"u8.ToArray());
        controller.Resize(new(120, 40));
        controller.Resize(new(120, 40));
        controller.Resize(new(0, 40));
        controller.Send("x"u8.ToArray());
        Assert.Equal([new TerminalSize(100, 30), "ls\r", new TerminalSize(120, 40), "x"], Last.Input);

        Last.End();
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        Assert.Equal(new SessionState.Ended(new(EndKind.RemoteClosed)), controller.State);
        Assert.EndsWith(TerminalController.ResetSequence, _screen.ToString());
        // Podruhé už bez otázek.
        controller.Connect();
        _ui.Until("druhé připojení", () => controller.State is SessionState.Connected);
        Assert.Null(controller.Login.Pending);
    }

    [Fact]
    public void DisconnectingLeavesTheScreenReadyForTheNextConnection()
    {
        var controller = Connected();
        Last.Print("\e[?1049hvim");
        _ui.Until("výstup", () => _screen.ToString().EndsWith("vim"));
        Assert.True(TestUi.Block(controller.CloseAsync()));
        Assert.EndsWith(TerminalController.ResetSequence, _screen.ToString());
        Assert.IsType<SessionState.Idle>(controller.State);
        controller.Connect();
        _ui.Until("druhé připojení", () => controller.State is SessionState.Connected);
        Assert.Equal(2, _attempts);
    }

    [Fact]
    public void AWindowResizedWhileConnectingIsNotForgotten()
    {
        _secrets.Save(_profile.Id, new("pi", _password, "pi.local:22"));
        var controller = Make();
        _make = () =>
        {
            controller.Resize(new(200, 50));
            return new();
        };
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.Equal(new(80, 24), _askedSize);
        Assert.Equal([new TerminalSize(200, 50)], Last.Input);
    }

    [Fact]
    public void AWrongPasswordAsksAgainAndIsNotSaved()
    {
        var controller = Make();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        controller.Login.Answer((SessionPrompt.Login)controller.Login.Pending!, new("pi", "špatné"), remember: true);
        _ui.Until("druhá otázka", () => controller.Login.Pending is SessionPrompt.Login { Request.Attempt: 2 });
        Assert.Null(_secrets.Load(_profile.Id));
        Assert.True(TestUi.Block(controller.CloseAsync()));
        Assert.IsType<SessionState.Idle>(controller.State);
        Assert.Null(controller.Login.Pending);
    }

    [Fact]
    public void TheNoticeOfTheLoginIsShown()
    {
        _make = () => new() { Notice = "Importovaný klíč už v aplikaci není. Použilo se heslo." };
        Connected();
        Assert.Equal("Importovaný klíč už v aplikaci není. Použilo se heslo.", Assert.Single(_notices).Text());
    }

    [Fact]
    public void RefusesOtherProfiles() => Assert.Throws<ArgumentException>(() => Make(_profile with { Kind = ProfileKind.Windows }));

    // Výstup

    [Fact]
    public void OutputWaitsForADisplay()
    {
        _secrets.Save(_profile.Id, new("pi", _password, "pi.local:22"));
        var controller = Make();
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Last.Print("první ");
        Last.Print("druhý ");
        _ui.Settle();
        Display(controller);
        Assert.Equal("první druhý ", _screen.ToString());
        Last.Print("třetí");
        _ui.Until("třetí", () => _screen.ToString() == "první druhý třetí");
        controller.Detach();
        Last.Print(" čtvrtý");
        _ui.Settle();
        Assert.Equal("první druhý třetí", _screen.ToString());
        Display(controller);
        Assert.Equal("první druhý třetí čtvrtý", _screen.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUnreadDisplayBrakesTheServer(bool isAttached)
    {
        var controller = Connected();
        controller.Detach();
        var received = 0;
        void Attach() => controller.Attach(data => received += data.Length);
        if (isAttached) Attach();
        const int total = 2_000_000;
        Last.Print(new byte[total]);
        _ui.Until("zaplnění", () => Volatile.Read(ref Last.ReadBytes) > TerminalController.MaximumUnacknowledged);
        _ui.Settle();
        var read = Volatile.Read(ref Last.ReadBytes);
        Assert.InRange(read, TerminalController.MaximumUnacknowledged, TerminalController.MaximumUnacknowledged + 64 * 1024);
        if (!isAttached) Attach();
        Assert.Equal(read, received);
        // Potvrzení kousku nestačí, větší část čtení zase rozběhne.
        controller.Acknowledge(1);
        _ui.Settle();
        Assert.Equal(read, Volatile.Read(ref Last.ReadBytes));
        var acknowledged = 1;
        _ui.Until("všechno", () =>
        {
            var next = received - acknowledged;
            acknowledged += next;
            controller.Acknowledge(next);
            return received == total;
        });
    }

    [Fact]
    public void AClosedDisplayDoesNotBrakeForever()
    {
        var controller = Connected();
        controller.Attach(_ => { });
        Last.Print(new byte[1_000_000]);
        _ui.Until("zaplnění", () => Volatile.Read(ref Last.ReadBytes) > TerminalController.MaximumUnacknowledged);
        _ui.Settle();
        Display(controller);
        _ui.Until("zbytek", () => Volatile.Read(ref Last.ReadBytes) == 1_000_000);
    }

    [Fact]
    public void LongOutputStaysInOrder()
    {
        var controller = Connected();
        var expected = string.Concat(Enumerable.Range(0, 20000).Select(number => $"{number}\r\n"));
        foreach (var chunk in expected.Chunk(777)) Last.Print(new string(chunk));
        Last.End();
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        Assert.Equal(expected + TerminalController.ResetSequence, _screen.ToString());
    }

    [Theory]
    [InlineData("vim", "vim")]
    [InlineData(" a\r\nb\u2028c\e ", "abc")]
    [InlineData("\n ", null)]
    [InlineData(null, null)]
    public void TheTitleIsOneShortLine(string? title, string? expected)
    {
        var controller = Connected();
        controller.SetTitle(title);
        Assert.Equal(expected, controller.Title);
        controller.SetTitle(new string('x', 119) + "🐎" + new string('y', 1000));
        Assert.Equal(new string('x', 119), controller.Title);
        var changes = 0;
        controller.TitleChanged += () => changes++;
        Drop(controller);
        Assert.Equal((null, 1), (controller.Title, changes));
    }

    // Obnovení

    [Fact]
    public void ALostConnectionIsRestored()
    {
        var controller = Connected();
        Last.Print("předtím");
        Drop(controller);
        Assert.StartsWith("předtím" + TerminalController.ResetSequence + "\r\n\e[2mSpojení se přerušilo, obnovuji ho.", _screen.ToString());
        controller.Send("ztratí se"u8.ToArray());
        _time.Advance(1);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        Assert.Null(controller.Login.Pending);
        Assert.Equal(2, _terminals.Count);
        Last.Print("zpět");
        _ui.Until("výstup", () => _screen.ToString().EndsWith("zpět"));
        Assert.DoesNotContain("ztratí se", Last.Input);
    }

    /// <summary>V `tmux` programy výpadek přežijí, takže se o jejich konci nepíše. Rozhoduje, co se opravdu otevřelo: server mohl příkaz
    /// odmítnout.</summary>
    [Theory, InlineData(null, false, true), InlineData("prace", true, false), InlineData("prace", false, true)]
    public void OnlyAnOrdinaryTerminalLosesItsPrograms(string? tmux, bool isInTmux, bool isLost)
    {
        _make = () => new() { IsInTmux = isInTmux };
        var controller = Connected(_profile with { Tmux = tmux });
        Drop(controller);
        Assert.Contains("obnovuji ho.", _screen.ToString());
        Assert.Equal(isLost, _screen.ToString().Contains("mimo tmux"));
    }

    [Fact]
    public void AServerThatAlwaysDropsIsGivenUp()
    {
        var controller = Connected();
        foreach (var delay in new[] { 1, 2, 4 })
        {
            Drop(controller);
            _time.Advance(delay);
            _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        }
        Drop(controller, "Ended");
        Assert.Equal(new SessionState.Ended(new(EndKind.ConnectionLost, "výpadek")), controller.State);
        Assert.Equal(3, _screen.ToString().Split("přerušilo").Length - 1);
        Assert.Equal(["Reconnecting 1", "Reconnecting 2", "Reconnecting 3"], _states.Where(state => state.StartsWith("Re") && state.Contains(' ')));
        // Uživatel začíná od začátku.
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Drop(controller);
        Assert.Equal(new SessionState.Reconnecting(1), controller.State);
    }

    [Theory]
    [InlineData(30, 2)]
    [InlineData(30.1, 1)]
    public void AStableConnectionStartsCountingAgain(double seconds, int expected)
    {
        var controller = Connected();
        Drop(controller);
        _time.Advance(1);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        _time.Advance(seconds);
        Drop(controller);
        Assert.Equal(new SessionState.Reconnecting(expected), controller.State);
    }

    [Fact]
    public void FailedAttemptsUseUpTheDelays()
    {
        var controller = Connected();
        _failure = _ => new ConnectionFailedException(FailureKind.Unreachable, "nikdo doma");
        Drop(controller);
        foreach (var (index, delay) in new[] { 1, 2, 4 }.Index())
        {
            _ui.Until("další pokus", () => controller.State == new SessionState.Reconnecting(index + 1));
            _time.Advance(delay);
        }
        _ui.Until("konec", () => controller.State is SessionState.Failed);
        Assert.Equal(new SessionState.Failed(FailureKind.Unreachable, "nikdo doma"), controller.State);
        Assert.Equal(4, _attempts);
    }

    [Fact]
    public void NeverRetriesARejectedPassword()
    {
        var controller = Connected();
        _password = "nové";
        Drop(controller);
        _time.Advance(1);
        _ui.Until("konec", () => controller.State is SessionState.Failed);
        Assert.Equal(new SessionState.Failed(FailureKind.AuthenticationFailed, "nesouhlasí"), controller.State);
        _time.Advance(100);
        _ui.Settle();
        Assert.Equal(2, _attempts);
    }

    [Fact]
    public void ARefusedTerminalIsNotRetried()
    {
        var controller = Connected();
        _failure = _ => new ConnectionFailedException(FailureKind.PermissionDenied);
        Drop(controller);
        _time.Advance(1);
        _ui.Until("konec", () => controller.State is SessionState.Failed { Kind: FailureKind.PermissionDenied });
        Assert.Equal(2, _attempts);
    }

    [Fact]
    public void AnUnknownErrorEndsWithoutLeakingItsText()
    {
        var controller = Connected();
        Last.End(new InvalidOperationException("tajné"));
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        Assert.Equal(new SessionState.Ended(new(EndKind.ProtocolViolation, "InvalidOperationException")), controller.State);
    }

    [Theory]
    [InlineData("běh")]
    [InlineData("název")]
    [InlineData("výstup")]
    [InlineData("stav")]
    public void ClosingIsSafeAtAnyTime(string when)
    {
        var controller = Connected();
        controller.SetTitle("vim");
        void Close() => Assert.True(TestUi.Block(controller.CloseAsync()));
        if (when == "běh") Close();
        if (when == "název") controller.TitleChanged += Close;
        if (when == "výstup") controller.Attach(_ => Close());
        if (when == "stav") controller.StateChanged += state => { if (state is SessionState.Reconnecting) Close(); };
        var terminal = Last;
        terminal.End(new IOException());
        _ui.Until("úklid", () => terminal.IsDisposed);
        _ui.Settle();
        _time.Advance(100);
        _ui.Settle();
        Assert.IsType<SessionState.Idle>(controller.State);
        Assert.False(controller.IsBusy);
        Assert.Equal(1, _attempts);
        Assert.Null(controller.Title);
    }

    // Klíče

    private ConnectionProfile WithKey(string? passphrase)
    {
        var id = Guid.NewGuid();
        _keys.Save(new(new(id, "Klíč", "ssh-ed25519", [1], passphrase is null), [2], passphrase));
        return _profile with { SshLogin = new SshLoginMethod.ImportedKey(id) };
    }

    /// <summary>Konektor s klíčem zašifrovaným heslem „tajné“, který po špatném hesle zkusí ještě heslo k účtu.</summary>
    private List<int> UseEncryptedKey()
    {
        List<int> asked = [];
        _before = async (prompts, cancellation) =>
        {
            for (var attempt = 1; attempt < 4; attempt++)
            {
                lock (asked) asked.Add(attempt);
                if (await prompts.PassphraseAsync(new("Klíč", attempt), cancellation) is not { } passphrase) break;
                if (passphrase != "tajné") continue;
                _make = () => new() { UnlockedPassphrase = passphrase };
                return true;
            }
            _make = () => new();
            return false;
        };
        return asked;
    }

    [Fact]
    public void AStoredPassphraseIsUsedWithoutAsking()
    {
        UseEncryptedKey();
        var controller = Make(WithKey("tajné"));
        controller.Login.PendingChanged += () => Assert.Fail("nemá se ptát");
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
    }

    [Fact]
    public void AnUnsavedPassphraseIsAskedForOnceAndSurvivesADrop()
    {
        var asked = UseEncryptedKey();
        var controller = Make(WithKey(null));
        Display(controller);
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        var prompt = Assert.IsType<SessionPrompt.Passphrase>(controller.Login.Pending);
        Assert.Equal(new("Klíč", 1), prompt.Request);
        controller.Login.Answer(prompt, "špatně");
        _ui.Until("druhá otázka", () => controller.Login.Pending is SessionPrompt.Passphrase { Request.Attempt: 2 });
        controller.Login.Answer((SessionPrompt.Passphrase)controller.Login.Pending!, "tajné");
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Drop(controller);
        _time.Advance(1);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        Assert.Equal([1, 2, 1], asked);

        // Po zavření už heslo ke klíči v paměti není.
        _ = controller.CloseAsync();
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is SessionPrompt.Passphrase { Request.Attempt: 1 });
    }

    /// <summary>Po skončeném rychlém připojení se aplikace na všechno ptá znovu a nikam nic neuloží.</summary>
    [Fact]
    public void ATemporaryTerminalForgetsEverythingAtTheEnd()
    {
        List<TrustAnswer> answers = [];
        _before = async (prompts, cancellation) =>
        {
            answers.Add(await prompts.TrustAsync(new(_profile.Endpoint, "ssh-ed25519", "SHA256:otisk", null), cancellation));
            return false;
        };
        var controller = new TerminalController(_profile, new(Connector, _secrets, _ui) { Time = _time, IsTemporary = true });
        void Login()
        {
            controller.Connect();
            _ui.Until("otisk", () => controller.Login.Pending is SessionPrompt.Trust);
            controller.Login.Answer((SessionPrompt.Trust)controller.Login.Pending!, TrustAnswer.Once);
            _ui.Until("heslo", () => controller.Login.Pending is SessionPrompt.Login { CanRemember: false });
            controller.Login.Answer((SessionPrompt.Login)controller.Login.Pending!, new("pi", _password), remember: true);
            _ui.Until("připojení", () => controller.State is SessionState.Connected);
        }
        Login();
        Assert.Null(_secrets.Load(_profile.Id));
        Last.End();
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        Login();
        Assert.Equal([TrustAnswer.Once, TrustAnswer.Once], answers);
        Assert.Null(_secrets.Load(_profile.Id));
    }

    [Fact]
    public void AForgottenPassphraseIsNotUsedToReconnect()
    {
        UseEncryptedKey();
        var profile = WithKey("tajné");
        var controller = Make(profile);
        Display(controller);
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        _keys.Delete(((SshLoginMethod.ImportedKey)profile.SshLogin).Id);
        controller.Login.ForgetPassphrase();
        Assert.IsType<SessionState.Connected>(controller.State);
        Drop(controller);
        _time.Advance(1);
        _ui.Until("konec", () => controller.State is SessionState.Failed { Kind: FailureKind.AuthenticationFailed });
        Assert.Null(controller.Login.Pending);
    }

    [Fact]
    public void CancellingThePassphraseDoesNotAskForThePassword()
    {
        UseEncryptedKey();
        _secrets.Save(_profile.Id, new("pi", _password, "pi.local:22"));
        var controller = Make(WithKey(null));
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is not null);
        var prompts = 0;
        controller.Login.PendingChanged += () => { if (controller.Login.Pending is not null) prompts++; };
        controller.Login.Answer((SessionPrompt.Passphrase)controller.Login.Pending!, null);
        _ui.Until("klid", () => controller.State is SessionState.Idle);
        Assert.Equal(0, prompts);
        Assert.Empty(_terminals);
        // Příště se zase normálně zeptá.
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is SessionPrompt.Passphrase);
    }

    [Fact]
    public void AChangedServerKeyBlocksTheConnection()
    {
        TrustAnswer? given = null;
        _before = async (prompts, cancellation) =>
        {
            given = await prompts.TrustAsync(new(_profile.Endpoint, "ssh-ed25519", "SHA256:nový", "SHA256:starý"), cancellation);
            throw new ConnectionFailedException(FailureKind.HostKeyRejected);
        };
        var controller = Make();
        controller.Connect();
        _ui.Until("varování", () => controller.Login.Pending is SessionPrompt.Trust { IsChanged: true });
        controller.Login.Answer((SessionPrompt.Trust)controller.Login.Pending!, TrustAnswer.Remember);
        _ui.Until("odmítnutí", () => controller.State is SessionState.Failed { Kind: FailureKind.HostKeyRejected });
        Assert.Equal(TrustAnswer.Refuse, given);
    }
}
