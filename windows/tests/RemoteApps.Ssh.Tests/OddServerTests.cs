using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh.Tests;

/// <summary>Servery, které se nechovají jako OpenSSH (testing/ssh/rude.py a odd.py).</summary>
[Collection(LiveCollection.Name)]
public sealed class OddServerTests
{
    private readonly Machine _machine = new();

    public OddServerTests() => _machine.Answers.Password = _ => "heslo";

    private static ConnectionProfile Rude(string user) => Live.Profile(user, Live.RudePort);
    private static ConnectionProfile Odd(string user) => Live.Profile(user, Live.OddPort);

    private async Task<(string Text, IOException? Loss)> OutputOf(ConnectionProfile profile)
    {
        await using var shell = new Shell(await _machine.OpenAsync(profile));
        return await shell.ToEndAsync();
    }

    [LiveFact]
    public async Task ErrorOutputIsShownAndTheSessionEnds()
    {
        var (text, loss) = await OutputOf(Rude("stderr"));
        Assert.Null(loss);
        Assert.Contains("ucet je zablokovany", text);
    }

    [LiveFact]
    public async Task AConnectionClosedRightAfterTheShellIsNotALoss()
    {
        for (var round = 0; round < 20; round++)
        {
            var (text, loss) = await OutputOf(Rude("abrupt"));
            Assert.Null(loss);
            Assert.Contains("posledni radek", text);
        }
    }

    [LiveFact]
    public async Task ADropAfterTheShellIsALoss() => Assert.NotNull((await OutputOf(Rude("flaky"))).Loss);

    /// <summary>Výpadek při přihlášení klíčem není odmítnutý klíč: nemá se ptát na heslo a má se zkoušet dál.</summary>
    [LiveFact]
    public async Task ADropDuringKeyLoginIsNotARejection()
    {
        Assert.Equal(FailureKind.Unreachable, (await _machine.FailAsync(Rude("keydrop") with { SshLogin = new SshLoginMethod.DeviceKey() })).Kind);
        Assert.Empty(_machine.Answers.Of<CredentialRequest>());
    }

    [LiveFact]
    public async Task ARefusedTerminalIsToldApartFromADrop()
    {
        Assert.Equal(FailureKind.PermissionDenied, (await _machine.FailAsync(Rude("refuse"))).Kind);
        Assert.Equal(FailureKind.Unreachable, (await _machine.FailAsync(Rude("drop"))).Kind);
        var refused = await _machine.FailAsync(Odd("nechce"));
        Assert.Equal(FailureKind.PermissionDenied, refused.Kind);
        Assert.StartsWith("Server nechce otevřít terminál.", refused.Detail);
    }

    /// <summary>Server, který cizí příkaz nespustí, dá aspoň obyčejný shell.</summary>
    [LiveFact]
    public async Task ARefusedTmuxOpensAnOrdinaryTerminal()
    {
        await using var shell = new Shell(await _machine.OpenAsync(Rude("noexec") with { Tmux = TmuxSession.StandardName }));
        Assert.Equal(("Server nedovolil spustit tmux, otevřel se běžný terminál.", false), (shell.Session.Notice, shell.Session.IsInTmux));
        await shell.ThroughAsync("obycejny terminal");
        shell.Type("funguje\r");
        await shell.ThroughAsync("funguje");
        shell.Type("exit\r");
        Assert.Null((await shell.ToEndAsync()).Loss);
    }

    // Otázky místo hesla

    [LiveFact]
    public async Task ASingleHiddenQuestionGetsThePassword()
    {
        _machine.Answers.Password = request => request.Attempt == 1 ? "překlep" : "heslo";
        await using var shell = new Shell(await _machine.OpenAsync(Odd("otazky")));
        await shell.ThroughAsync("ahoj");
        Assert.Equal(2, _machine.Answers.Of<CredentialRequest>().Count());
    }

    [LiveTheory, InlineData("dveotazky"), InlineData("viditelna")]
    public async Task OtherQuestionsNeverGetThePassword(string user)
    {
        var secret = Guid.NewGuid().ToString();
        _machine.Answers.Password = _ => secret;
        var error = await _machine.FailAsync(Odd(user));
        Assert.Equal(FailureKind.AuthenticationFailed, error.Kind);
        Assert.StartsWith("Server chce při přihlášení víc než heslo", error.Detail);
        _machine.Answers.Password = _ => "heslo";
        Assert.DoesNotContain(secret, (await OutputOf(Odd("pocitadlo"))).Text);
    }

    /// <summary>Kód z telefonu po přijatém hesle: heslo se podruhé neposílá.</summary>
    [LiveFact]
    public async Task ASecondFactorIsNotAnsweredWithThePassword()
    {
        var error = await _machine.FailAsync(Odd("kod"));
        Assert.Equal(FailureKind.AuthenticationFailed, error.Kind);
        Assert.StartsWith("Server chce při přihlášení víc než heslo", error.Detail);
        Assert.Single(_machine.Answers.Of<CredentialRequest>());
    }

    [LiveFact]
    public async Task RealOpenSshAskingThroughPamWorks()
    {
        using var server = new Live.SpecialServer("PasswordAuthentication=no", "KbdInteractiveAuthentication=yes", "UsePAM=yes");
        _machine.Answers.Password = request => request.Attempt == 1 ? "překlep" : Live.Password;
        await using var shell = await _machine.ShellAsync(Live.Profile(port: Live.SpecialPort));
        Assert.Equal("ok\r\n", await shell.RunAsync("echo ok"));
    }

    [LiveFact]
    public async Task AServerWithoutLoginWorks()
    {
        await using var shell = new Shell(await _machine.OpenAsync(Odd("nic")));
        await shell.ThroughAsync("ahoj");
        Assert.Empty(_machine.Answers.Of<CredentialRequest>());
    }

    /// <summary>Kdyby rozloučení místo odmítnutí vypadalo jako výpadek, obnovování by špatné heslo posílalo znovu.</summary>
    [LiveFact]
    public async Task AGoodbyeInsteadOfARefusalIsStillARefusal()
    {
        _machine.Answers.Password = _ => "špatné";
        var error = await _machine.FailAsync(Odd("sbohem"));
        Assert.Equal(FailureKind.AuthenticationFailed, error.Kind);
        Assert.Contains("Too many authentication failures", error.Detail);
        Assert.DoesNotContain('\e', error.Detail!);
    }

    // Zlý server

    [LiveFact]
    public async Task AServerThatIgnoresTheWindowIsCutOff()
    {
        await using var session = await _machine.OpenAsync(Odd("zaplava"));
        await Task.Delay(1500);
        var (text, loss) = await new Shell(session).ToEndAsync();
        Assert.NotNull(loss);
        Assert.InRange(text.Length, 1, SshTerminal.Window);
    }

    [LiveFact]
    public async Task NewKeysMayNotBringAnotherServer()
    {
        await using (var shell = new Shell(await _machine.OpenAsync(Odd("klice")))) await shell.ThroughAsync("po\r\n");
        var (text, loss) = await OutputOf(Odd("cizi"));
        Assert.NotNull(loss);
        Assert.Contains("pred", text);
        Assert.DoesNotContain("po\r\n", text);
        Assert.Single(_machine.Answers.Of<TrustRequest>());
    }
}
