using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh.Tests;

/// <summary>Přihlášení klíčem ke skutečnému OpenSSH.</summary>
[Collection(LiveCollection.Name)]
public sealed class KeyLoginTests
{
    private readonly Machine _machine = new();

    private SshKeyInfo Add(KeyFactory.Sample sample, bool saves = true)
    {
        var key = KeyFactory.Import(sample, saves: saves);
        _machine.Keys.Save(key);
        return key.Info;
    }

    private static ConnectionProfile With(Guid key, string user = "tester", ushort? port = null) =>
        Live.Profile(user, port) with { SshLogin = new SshLoginMethod.ImportedKey(key) };

    [LiveFact]
    public async Task EveryFormatLogsIn()
    {
        var infos = KeyFactory.Samples.Select(sample => (Sample: sample, Info: Add(sample))).ToArray();
        Live.Authorize([.. infos.Select(entry => entry.Info.AuthorizedKeysLine())]);
        foreach (var (sample, info) in infos)
        {
            _machine.Answers.Passphrase = _ => sample.Passphrase;
            await using var session = await _machine.OpenAsync(With(info.Id));
            Assert.True(session.Notice is null, $"{sample}: {session.Notice}");
            Assert.Equal(sample.Passphrase.Length == 0 ? null : sample.Passphrase, session.UnlockedPassphrase);
        }
        Assert.Empty(_machine.Answers.Of<CredentialRequest>());
    }

    [LiveFact]
    public async Task APassphraseIsAskedForAgainWhenItIsWrong()
    {
        var info = Add(KeyFactory.EncryptedPem, saves: false);
        Live.Authorize(info.AuthorizedKeysLine());
        _machine.Answers.Passphrase = request => request.Attempt == 1 ? "špatně" : "heslo";
        await using var session = await _machine.OpenAsync(With(info.Id));
        Assert.Equal([new("Klíč", 1), new("Klíč", 2)], _machine.Answers.Of<PassphraseRequest>());
        Assert.Equal("heslo", session.UnlockedPassphrase);
    }

    [LiveFact]
    public async Task AfterThreeWrongPassphrasesThePasswordIsLeft()
    {
        var info = Add(KeyFactory.EncryptedPem, saves: false);
        _machine.Answers.Passphrase = _ => "špatně";
        await using var session = await _machine.OpenAsync(With(info.Id));
        Assert.Equal(3, _machine.Answers.Of<PassphraseRequest>().Count());
        Assert.Null(session.UnlockedPassphrase);
        Assert.StartsWith("Klíč Klíč nejde otevřít.", session.Notice);
        Assert.EndsWith("Použilo se heslo.", session.Notice);
    }

    [LiveFact]
    public async Task CancellingThePassphraseDoesNotAskForThePassword()
    {
        var info = Add(KeyFactory.Encrypted, saves: false);
        Assert.Equal(FailureKind.Cancelled, (await _machine.FailAsync(With(info.Id))).Kind);
        Assert.Empty(_machine.Answers.Of<CredentialRequest>());
    }

    /// <summary>Server chce klíč i heslo. Heslo ke klíči se nesmí ztratit jen proto, že za ním přišlo heslo účtu.</summary>
    [LiveFact]
    public async Task AServerMayWantBoth()
    {
        var info = Add(KeyFactory.Encrypted, saves: false);
        Live.Authorize(info.AuthorizedKeysLine());
        _machine.Answers.Passphrase = _ => KeyFactory.Czech;
        await using (var session = await _machine.OpenAsync(With(info.Id, "oboje"))) Assert.Equal(KeyFactory.Czech, session.UnlockedPassphrase);
        Assert.Single(_machine.Answers.Of<CredentialRequest>());
        // Samotné heslo ani cizí klíč nestačí.
        Assert.Equal(FailureKind.AuthenticationFailed, (await _machine.FailAsync(Live.Profile("oboje"))).Kind);
        Assert.Equal(FailureKind.AuthenticationFailed, (await _machine.FailAsync(With(Add(KeyFactory.Plain).Id, "oboje"))).Kind);
    }

    /// <summary>Server po druhém neúspěchu končí. Odmítnutý klíč smí být jen jeden z nich, i když je to RSA.</summary>
    [LiveTheory, InlineData(0), InlineData(9)]
    public async Task ARejectedKeyLeavesRoomForThePassword(int sample)
    {
        await using var session = await _machine.OpenAsync(With(Add(KeyFactory.Samples[sample]).Id, "prisny"));
        Assert.Single(_machine.Answers.Of<CredentialRequest>());
        Assert.Null(session.Notice);
    }

    /// <summary>Totéž se špatným heslem: OpenSSH se rozloučí, ale je to odmítnutí, ne výpadek.</summary>
    [LiveFact]
    public async Task TooManyFailuresAreNotAnOutage()
    {
        _machine.Answers.Password = _ => "špatné";
        Assert.Equal(FailureKind.AuthenticationFailed, (await _machine.FailAsync(With(Add(KeyFactory.Plain).Id, "prisny"))).Kind);
    }

    /// <summary>Server, který klíče RSA nebere, nesmí vést k otázce na heslo ke klíči, který žádné nemá.</summary>
    [LiveFact]
    public async Task AKeyKindTheServerRefusesIsNotAPassphraseProblem()
    {
        await using var session = await _machine.OpenAsync(With(Add(KeyFactory.Rsa).Id, "kdokoli", Live.RudePort));
        Assert.Empty(_machine.Answers.Of<PassphraseRequest>());
        Assert.Single(_machine.Answers.Of<CredentialRequest>());
    }

    [LiveFact]
    public async Task AMissingKeyFallsBackToThePassword()
    {
        await using (var session = await _machine.OpenAsync(With(Guid.NewGuid())))
            Assert.StartsWith("Importovaný klíč už v aplikaci není", session.Notice);
        _machine.Answers.Password = request => $"špatné {request.Attempt}";
        var error = await _machine.FailAsync(With(Guid.NewGuid(), port: Live.OddPort));
        Assert.Equal(FailureKind.AuthenticationFailed, error.Kind);
        Assert.StartsWith("Importovaný klíč už v aplikaci není", error.Detail);
    }

    private sealed class LockedKeys : ISshKeyStore
    {
        private static Exception Locked => new SecretStoreException("Úložiště je zamčené.");
        public IReadOnlyList<SshKeyInfo> List() => throw Locked;
        public StoredSshKey? Load(Guid id) => throw Locked;
        public void Save(StoredSshKey key) => throw Locked;
        public void Delete(Guid id) => throw Locked;
        public byte[]? LoadDeviceKey() => throw Locked;
        public void SaveDeviceKey(byte[] seed) => throw Locked;
    }

    [LiveFact]
    public async Task AnUnreadableDeviceKeyFallsBackToThePassword()
    {
        var connector = SshTerminalConnector.Create(_machine.Servers, new LockedKeys());
        await using var session = await connector(
            new(Live.Profile() with { SshLogin = new SshLoginMethod.DeviceKey() }, _machine.Answers), () => new(80, 24), new Progress<ConnectionPhase>(), default);
        Assert.Equal("Klíč tohoto počítače nejde načíst. Úložiště je zamčené. Použilo se heslo.", session.Notice);
    }
}
