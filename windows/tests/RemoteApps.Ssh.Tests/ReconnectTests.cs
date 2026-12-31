using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh.Tests;

/// <summary>Konektor spolu s relací z RemoteApps.Kit: obnovení spojení a hesla, stejné scénáře jako v aplikaci pro Apple.</summary>
[Collection(LiveCollection.Name)]
public sealed class ReconnectTests(Xunit.Abstractions.ITestOutputHelper log)
{
    /// <summary>Vlákno rozhraní, které běží, jen když test čeká.</summary>
    private sealed class Ui : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _queue = [];

        /// <summary>Na jak dlouho nejdéle okno zamrzlo.</summary>
        public TimeSpan Longest { get; private set; }

        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add(() => callback(state));

        public void Until(string what, Func<bool> condition)
        {
            var deadline = Environment.TickCount64 + 15000;
            while (!condition())
            {
                if (_queue.TryTake(out var action, 5))
                {
                    var clock = Stopwatch.StartNew();
                    action();
                    if (clock.Elapsed > Longest) Longest = clock.Elapsed;
                }
                Assert.True(Environment.TickCount64 < deadline, $"nedočkal jsem se: {what}");
            }
        }
    }

    private readonly Ui _ui = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly InMemoryKnownServers _servers = new();
    private readonly InMemorySshKeyStore _keys = new();
    private readonly List<SessionPrompt> _asked = [];
    private readonly List<SessionNotice> _notices = [];
    private readonly StringBuilder _screen = new();
    private string? _password = Live.Password;
    private string? _passphrase;

    private TerminalController Make(ConnectionProfile profile)
    {
        var controller = new TerminalController(profile, new(SshTerminalConnector.Create(_servers, _keys), _secrets, _ui)
        {
            Keys = _keys, ReconnectDelays = [.. new[] { 20, 50, 100 }.Select(delay => TimeSpan.FromMilliseconds(delay))],
        });
        controller.Attach(data =>
        {
            _screen.Append(Encoding.UTF8.GetString(data.Span));
            controller.Acknowledge(data.Length);
        });
        controller.Notice += _notices.Add;
        controller.Login.PendingChanged += () =>
        {
            if (controller.Login.Pending is not { } prompt) return;
            _asked.Add(prompt);
            // Odpověď až po návratu z události, jako od uživatele.
            _ui.Post(_ =>
            {
                switch (prompt)
                {
                    case SessionPrompt.Trust trust: controller.Login.Answer(trust, TrustAnswer.Remember); break;
                    case SessionPrompt.Login login: controller.Login.Answer(login, _password is null ? null : new(login.Username, _password), remember: true); break;
                    case SessionPrompt.Passphrase passphrase: controller.Login.Answer(passphrase, _passphrase); break;
                }
            }, null);
        };
        return controller;
    }

    private void Connect(TerminalController controller)
    {
        controller.Connect();
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Prepare(controller);
    }

    private void Prepare(TerminalController controller)
    {
        Type(controller, "PS1= PS2=; bind 'set enable-bracketed-paste off'; stty -echo; echo re''ady\n");
        Through("ready\r\n");
    }

    private static void Type(TerminalController controller, string text) => controller.Send(Encoding.UTF8.GetBytes(text));

    private string Through(string end)
    {
        _ui.Until(end, () => _screen.ToString().Contains(end));
        var text = _screen.ToString();
        var index = text.IndexOf(end, StringComparison.Ordinal);
        _screen.Remove(0, index + end.Length);
        return text[..index];
    }

    private void Close(TerminalController controller) => Assert.True(controller.CloseAsync().Wait(5000));

    /// <summary>Zabije proces, který spojení na serveru obsluhuje: terminál se nerozloučí.</summary>
    private void Drop(TerminalController controller)
    {
        Type(controller, "kill -9 $PPID\n");
        Through("přerušilo");
    }

    [LiveFact]
    public void PasswordIsSavedAndUsedAgain()
    {
        var controller = Make(Live.Profile());
        Connect(controller);
        Assert.Equal($"127.0.0.1:{Live.Port}", _secrets.Load(controller.Profile.Id)!.Server);
        controller.Resize(new(120, 40));
        Type(controller, "stty size; echo e''nd\n");
        Assert.Equal("40 120\r\n", Through("end\r\n"));
        Type(controller, "exit\n");
        _ui.Until("konec", () => controller.State is SessionState.Ended { Reason.Kind: EndKind.RemoteClosed });
        Assert.Equal(2, _asked.Count);
        Connect(controller);
        Assert.Equal(2, _asked.Count);
        Close(controller);
        Assert.IsType<SessionState.Idle>(controller.State);
    }

    /// <summary>Otevření klíče s nejvyšším povoleným počtem kol trvá vteřiny, ale okno mezitím musí žít.</summary>
    [LiveFact]
    public void TheMostExpensiveKeyDoesNotFreezeTheWindow()
    {
        var key = SshKeyFiles.Parse(KeyFactory.MakeWithRounds(SshKeyFile.MostBcryptRounds)).Unlock("Klíč", "heslo", savePassphrase: true);
        _keys.Save(key);
        Live.Authorize(key.Info.AuthorizedKeysLine());
        var controller = Make(Live.Profile() with { SshLogin = new SshLoginMethod.ImportedKey(key.Info.Id) });
        var clock = Stopwatch.StartNew();
        controller.Connect();
        var start = clock.Elapsed;
        _ui.Until("připojení", () => controller.State is SessionState.Connected);
        Assert.IsType<SessionPrompt.Trust>(Assert.Single(_asked));
        var longest = start > _ui.Longest ? start : _ui.Longest;
        log.WriteLine($"připojení {clock.Elapsed.TotalSeconds:0.00} s, okno stálo nejvýš {longest.TotalMilliseconds:0} ms");
        Assert.True(longest < clock.Elapsed / 4, $"okno stálo {longest} z {clock.Elapsed}");
        Close(controller);
    }

    [LiveFact]
    public void ALostConnectionIsRestoredWithoutAsking()
    {
        var controller = Make(Live.Profile());
        Connect(controller);
        var asked = _asked.Count;
        Drop(controller);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        Prepare(controller);
        Type(controller, "echo zpět; echo e''nd\n");
        Assert.Equal("zpět\r\n", Through("end\r\n"));
        Assert.Equal(asked, _asked.Count);
        Close(controller);
    }

    [LiveFact]
    public void AServerThatAlwaysDropsIsGivenUp()
    {
        var controller = Make(Live.Profile("flaky", Live.RudePort));
        controller.Connect();
        _ui.Until("konec", () => controller.State is SessionState.Ended);
        Assert.Equal(EndKind.ConnectionLost, Assert.IsType<SessionState.Ended>(controller.State).Reason.Kind);
        Assert.Equal(3, _screen.ToString().Split("přerušilo").Length - 1);
    }

    /// <summary>Heslo se na serveru změnilo, zatímco spojení běželo. Obnovení ho smí zkusit jednou a dost.</summary>
    [LiveFact]
    public void AChangedPasswordIsTriedOnceAndReconnectingStops()
    {
        Live.InContainer("sh", "-c", $"echo 'prisny:{Live.Password}' | chpasswd");
        var controller = Make(Live.Profile("prisny"));
        Connect(controller);
        var asked = _asked.Count;
        Live.InContainer("sh", "-c", "echo 'prisny:uplnejine' | chpasswd");
        try
        {
            Drop(controller);
            _ui.Until("konec", () => controller.State is SessionState.Failed);
            Assert.Equal(FailureKind.AuthenticationFailed, Assert.IsType<SessionState.Failed>(controller.State).Kind);
            Assert.Equal(asked, _asked.Count);
        }
        finally { Live.InContainer("sh", "-c", $"echo 'prisny:{Live.Password}' | chpasswd"); }
        Close(controller);
    }

    [LiveTheory, InlineData("tester"), InlineData("oboje")]
    public void AnUnsavedPassphraseSurvivesADropButNotClosing(string user)
    {
        var key = KeyFactory.Import(KeyFactory.Encrypted, saves: false);
        _keys.Save(key);
        Live.Authorize(key.Info.AuthorizedKeysLine());
        _passphrase = KeyFactory.Czech;
        var controller = Make(Live.Profile(user) with { SshLogin = new SshLoginMethod.ImportedKey(key.Info.Id) });
        Connect(controller);
        Assert.Single(_asked.OfType<SessionPrompt.Passphrase>());
        var asked = _asked.Count;
        Drop(controller);
        _ui.Until("obnovení", () => controller.State is SessionState.Connected);
        Assert.Equal(asked, _asked.Count);
        // Po zavření už heslo ke klíči v paměti není.
        Close(controller);
        Connect(controller);
        Assert.Equal(2, _asked.OfType<SessionPrompt.Passphrase>().Count());
        Close(controller);
    }

    [LiveFact]
    public void ASavedPassphraseIsNotAskedFor()
    {
        var key = KeyFactory.Import(KeyFactory.Encrypted);
        _keys.Save(key);
        Live.Authorize(key.Info.AuthorizedKeysLine());
        var controller = Make(Live.Profile() with { SshLogin = new SshLoginMethod.ImportedKey(key.Info.Id) });
        Connect(controller);
        Assert.IsType<SessionPrompt.Trust>(Assert.Single(_asked));
        Assert.Empty(_notices);
        Close(controller);
    }

    [LiveFact]
    public void ADeletedKeyIsNotUsedToReconnect()
    {
        var key = KeyFactory.Import(KeyFactory.Plain);
        _keys.Save(key);
        Live.Authorize(key.Info.AuthorizedKeysLine());
        var controller = Make(Live.Profile() with { SshLogin = new SshLoginMethod.ImportedKey(key.Info.Id) });
        Connect(controller);
        _keys.Delete(key.Info.Id);
        Drop(controller);
        _ui.Until("odmítnutí", () => controller.State is SessionState.Failed);
        Assert.Equal(FailureKind.AuthenticationFailed, Assert.IsType<SessionState.Failed>(controller.State).Kind);
        Close(controller);
    }

    /// <summary>Jiný počítač na stejné adrese po výpadku: ani otázka, ani heslo.</summary>
    [LiveFact]
    public void ReconnectingToAnotherServerStops()
    {
        var special = Live.Profile(port: Live.SpecialPort);
        TerminalController controller;
        using (new Live.SpecialServer("HostKey=/etc/ssh/ssh_host_ed25519_key"))
        {
            controller = Make(special);
            Connect(controller);
        }
        using (new Live.SpecialServer("HostKey=/etc/ssh/ssh_host_rsa_key"))
        {
            var asked = _asked.Count;
            Live.InContainer("pkill", "-9", "-f", "[s]shd-session: tester");
            _ui.Until("odmítnutí", () => controller.State is SessionState.Failed);
            Assert.Equal(FailureKind.HostKeyRejected, Assert.IsType<SessionState.Failed>(controller.State).Kind);
            Assert.Equal(asked, _asked.Count);
        }
        Close(controller);
    }
}
