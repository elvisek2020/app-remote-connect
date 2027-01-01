using System.Security.Cryptography;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh.Tests;

/// <summary>Soubory přes SFTP proti skutečnému OpenSSH.</summary>
[Collection(LiveCollection.Name)]
public sealed class FilesTests : IDisposable
{
    private const string Folder = "/home/tester/soubory", Outside = "/home/tester/cenné";
    private readonly Machine _machine = new();
    private readonly DirectoryInfo _local = Directory.CreateTempSubdirectory("ra-sftp-");

    public void Dispose() => _local.Delete(recursive: true);

    /// <summary>Připraví na serveru čistou složku a spustí v ní příkazy jako uživatel `tester`.</summary>
    private static void Prepare(string commands = "true") => Shell($"rm -rf {Folder} {Outside}; mkdir {Folder} {Outside}; echo fotky > {Outside}/fotky; cd {Folder}; {commands}");
    private static string Shell(string commands) => Live.InContainer("su", "tester", "-c", commands);

    private async Task<RemoteFiles> OpenAsync(ConnectionProfile? profile = null) => new(await _machine.OpenFilesAsync(profile));
    private static async Task<RemoteItem> ItemAsync(RemoteFiles files, string name) => (await files.ListAsync(Folder)).Items.Single(item => item.Entry.Name == name);
    private static async Task<RemoteFileProblem> ProblemAsync(Func<Task> work) => (await Assert.ThrowsAsync<RemoteFileException>(work)).Problem;
    private static string Names() => Shell($"ls -A {Folder}").ReplaceLineEndings(" ").Trim();

    private string Local(string name, byte[]? content = null)
    {
        var path = Path.Combine(_local.FullName, name);
        if (content is not null) File.WriteAllBytes(path, content);
        return path;
    }

    [LiveFact]
    public async Task ListsWhatIsThere()
    {
        Prepare($"mkdir složka; printf 12345 > soubor; touch -d '2026-05-06 07:08:09 UTC' soubor; chmod 750 soubor; ln -s {Outside} odkaz; ln -s nikam mrtvý; mkfifo roura; touch .skrytý \"$(printf 'a\\nb')\" 'a\\b'");
        await using var files = await OpenAsync();
        Assert.Equal("/home/tester", files.Home);
        var folder = await files.ListAsync(Folder);
        Assert.Equal(new Dictionary<string, RemoteKind>
        {
            ["složka"] = RemoteKind.Folder, ["soubor"] = RemoteKind.File, ["odkaz"] = RemoteKind.Link, ["mrtvý"] = RemoteKind.Link, ["roura"] = RemoteKind.Other,
            [".skrytý"] = RemoteKind.File, ["a\nb"] = RemoteKind.File,
        }, folder.Items.ToDictionary(item => item.Entry.Name, item => item.Kind));
        Assert.Equal((1, false), (folder.Rejected, folder.IsCut));
        Assert.Equal(new RemoteEntry("soubor", RemoteKind.File, 5, new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero), 0b111_101_000), folder.Items.Single(item => item.Title == "soubor").Entry);

        Assert.Equal(RemoteKind.Folder, (await files.FindAsync($"{Folder}/odkaz", followsLinks: true))!.Kind);
        Assert.Equal(RemoteKind.Link, (await files.FindAsync($"{Folder}/odkaz"))!.Kind);
        Assert.Null(await files.FindAsync($"{Folder}/mrtvý", followsLinks: true));
        Assert.Null(await files.FindAsync($"{Folder}/není"));
        Assert.Equal(Outside, await files.ResolveAsync($"{Folder}/složka/../odkaz"));
        Assert.Equal(["fotky"], (await files.ListAsync($"{Folder}/odkaz")).Items.Select(item => item.Title));
    }

    /// <summary>SSH.NET sama cestu napřed přeloží, takže by se místo odkazu smazal nebo přejmenoval soubor, na který vede.</summary>
    [LiveFact]
    public async Task LinksAreTouchedNotTheirTargets()
    {
        Prepare($"ln -s {Outside}/fotky a; ln -s {Outside}/fotky b; mkdir -p plná/vnitřní; touch plná/vnitřní/x; ln -s {Outside} plná/ven");
        await using var files = await OpenAsync();
        await files.DeleteAsync(await ItemAsync(files, "a"), withContents: false);
        await files.RenameAsync(await ItemAsync(files, "b"), "c");
        var full = await ItemAsync(files, "plná");
        Assert.Equal(RemoteFileProblem.NotEmpty, await ProblemAsync(() => files.DeleteAsync(full, withContents: false)));
        await files.DeleteAsync(full, withContents: true);
        Assert.Equal("c", Names());
        Assert.Equal("fotky\n", Shell($"cat {Outside}/fotky"));
    }

    [LiveFact]
    public async Task CreatesAndRenames()
    {
        Prepare("touch a b");
        await using var files = await OpenAsync();
        await files.CreateFolderAsync(Folder, "ž š");
        Assert.Equal(RemoteFileProblem.Exists, await ProblemAsync(() => files.CreateFolderAsync(Folder, "a")));
        var item = await ItemAsync(files, "a");
        Assert.Equal(RemoteFileProblem.Exists, await ProblemAsync(() => files.RenameAsync(item, "b")));
        await files.RenameAsync(item, "c d");
        Assert.Equal(["ž š", "b", "c d"], (await files.ListAsync(Folder)).Items.Select(known => known.Title));
    }

    [LiveFact]
    public async Task TheReasonOfAFailureIsKnown()
    {
        Prepare();
        await using var files = await OpenAsync();
        Assert.Equal(RemoteFileProblem.NotFound, await ProblemAsync(() => files.ListAsync("/není")));
        Assert.Equal(RemoteFileProblem.Denied, await ProblemAsync(() => files.ListAsync("/root")));
        Assert.Equal(RemoteFileProblem.Denied, await ProblemAsync(() => files.UploadAsync(Local("a", [1]), "/etc", "a", replaces: false, _ => { }, default)));
        Assert.Equal(RemoteFileProblem.Denied, await ProblemAsync(() => files.DownloadAsync("/etc/shadow", Local("b"), replaces: false, _ => { }, default)));
        Assert.Equal(["a"], Directory.GetFiles(_local.FullName).Select(Path.GetFileName));
    }

    /// <summary>Víc dat, než se vejde do okna kanálu, tam i zpátky a s průběhem.</summary>
    [LiveFact]
    public async Task ALargeFileSurvivesTheWayThereAndBack()
    {
        Prepare();
        var content = RandomNumberGenerator.GetBytes(20 * 1024 * 1024 + 7);
        await using var files = await OpenAsync();
        List<long> sent = [], received = [];
        await files.UploadAsync(Local("zdroj", content), Folder, "velký", replaces: false, bytes => { lock (sent) sent.Add(bytes); }, default);
        Assert.Equal("velký", Names());
        await files.DownloadAsync($"{Folder}/velký", Local("zpátky"), replaces: false, bytes => { lock (received) received.Add(bytes); }, default);
        Assert.True(content.AsSpan().SequenceEqual(File.ReadAllBytes(Local("zpátky"))));
        Assert.Equal((content.Length, content.Length), (sent.Max(), received.Max()));
        Assert.True(sent.Count > 10 && received.Count > 10);

        await files.UploadAsync(Local("nic", []), Folder, "prázdný", replaces: false, _ => { }, default);
        await files.DownloadAsync($"{Folder}/prázdný", Local("prázdný"), replaces: false, _ => { }, default);
        Assert.Empty(File.ReadAllBytes(Local("prázdný")));
    }

    [LiveFact]
    public async Task ReplacingKeepsThePermissionsAndTheLink()
    {
        Prepare($"echo starý > skript; chmod 751 skript; echo staré > tajné; chmod 600 tajné; ln -s {Outside}/fotky odkaz");
        await using var files = await OpenAsync();
        await files.UploadAsync(Local("zdroj", "nový"u8.ToArray()), Folder, "skript", replaces: true, _ => { }, default);
        await files.UploadAsync(Local("zdroj"), Folder, "odkaz", replaces: true, _ => { }, default);
        await files.UploadAsync(Local("zdroj"), Folder, "tajné", replaces: true, _ => { }, default);
        Assert.Equal("600 nový", $"{Shell($"stat -c %a {Folder}/tajné").Trim()} {Shell($"cat {Folder}/tajné")}");
        Assert.Equal("751 nový", $"{Shell($"stat -c %a {Folder}/skript").Trim()} {Shell($"cat {Folder}/skript")}");
        Assert.Equal("nový", Shell($"test -L {Folder}/odkaz && cat {Outside}/fotky"));
        Assert.Equal("odkaz skript tajné", Names());
        Assert.Equal("fotky", Shell($"ls -A {Outside}").Trim());
    }

    [LiveFact]
    public async Task CancellingStopsQuicklyAndCleansUp()
    {
        Prepare("truncate -s 2G velký");
        await using var files = await OpenAsync();
        using (var cancellation = new CancellationTokenSource())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.DownloadAsync($"{Folder}/velký", Local("velký"), replaces: false, _ => cancellation.Cancel(), cancellation.Token))
                .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(Directory.GetFiles(_local.FullName));
        using (var source = File.Create(Local("zdroj"))) source.SetLength(2L * 1024 * 1024 * 1024);
        using (var cancellation = new CancellationTokenSource())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.UploadAsync(Local("zdroj"), Folder, "nahraný", replaces: false, _ => cancellation.Cancel(), cancellation.Token))
                .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("velký", Names());
        // Spojení slouží dál.
        Assert.Single((await files.ListAsync(Folder)).Items);
    }

    // Spojení

    [LiveFact]
    public async Task LogsInLikeTheTerminal()
    {
        Prepare();
        Live.Authorize(SshKeyFiles.DeviceKeyLine(_machine.Keys, "test"));
        await using (await OpenAsync(Live.Profile() with { SshLogin = new SshLoginMethod.DeviceKey() })) { }
        Assert.Empty(_machine.Answers.Of<CredentialRequest>());
        Assert.Single(_machine.Answers.Of<TrustRequest>());
        // Podruhé už bez otázky na server, a stejně tak v terminálu.
        await using (await OpenAsync()) { }
        await using (await _machine.ShellAsync()) { }
        Assert.Single(_machine.Answers.Of<TrustRequest>());

        _machine.Servers.Remember(Live.Profile().Endpoint, new("ssh-ed25519", [1], "SHA256:starý"));
        Assert.Equal(FailureKind.HostKeyRejected, (await Assert.ThrowsAsync<ConnectionFailedException>(() => _machine.OpenFilesAsync())).Kind);
    }

    [Fact]
    public async Task ATunnelIsNotBypassed()
    {
        var profile = ConnectionProfile.Create(ProfileKind.Ssh) with { Host = "127.0.0.1", Port = 1, Username = "tester", SshTunnel = Guid.NewGuid() };
        Assert.Equal(FailureKind.OtherProtocol, (await Assert.ThrowsAsync<ConnectionFailedException>(() => _machine.OpenFilesAsync(profile))).Kind);
    }

    [LiveFact]
    public async Task AServerWithoutSftpIsExplained()
    {
        var error = await Assert.ThrowsAsync<ConnectionFailedException>(() => _machine.OpenFilesAsync(Live.Profile("bezsouboru", Live.RudePort)));
        Assert.Equal((FailureKind.PermissionDenied, "Server nespustil přenos souborů (SFTP)."), (error.Kind, error.Detail));
    }

    [LiveFact]
    public async Task ALostConnectionIsReported()
    {
        Prepare();
        using var server = new Live.SpecialServer();
        await using var files = await OpenAsync(Live.Profile(port: Live.SpecialPort));
        Live.InContainer("pkill", "-KILL", "-u", "tester", "sshd");
        Assert.Equal(EndKind.ConnectionLost, (await files.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        Assert.Equal(RemoteFileProblem.Lost, await ProblemAsync(() => files.ListAsync(Folder)));
    }

    /// <summary>Server, který přestal odpovídat, ale spojení drží.</summary>
    [LiveFact]
    public async Task ASilentServerIsGivenUp()
    {
        Prepare();
        _machine.Timeouts = SshTimeouts.Standard with { Stall = TimeSpan.FromSeconds(1), KeepAlive = TimeSpan.FromSeconds(0.7) };
        await using var files = await OpenAsync();
        Live.InContainer("pkill", "-STOP", "-u", "tester", "sftp-server");
        try
        {
            Assert.Equal(RemoteFileProblem.TimedOut, await ProblemAsync(() => files.ListAsync(Folder)));
            Assert.Equal(EndKind.ConnectionLost, (await files.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        }
        finally { Live.InContainer("sh", "-c", "pkill -CONT -u tester sftp-server || true"); }
    }

    // Neověřovat server

    /// <summary>Přijme se i změněný klíč, na nic se neptá a schválený klíč zůstane, takže po vypnutí volby zase platí.</summary>
    [LiveFact]
    public async Task AnUncheckedServerMayShowAnyKey()
    {
        var profile = Live.Profile() with { SkipsServerCheck = true };
        await using (await _machine.ShellAsync(profile)) { }
        Assert.Null(_machine.Servers.Find(profile.Endpoint));
        _machine.Servers.Remember(profile.Endpoint, new("ssh-ed25519", [1], "SHA256:starý"));
        await using (await _machine.ShellAsync(profile)) { }
        await using (await OpenAsync(profile)) { }
        Assert.Empty(_machine.Answers.Of<TrustRequest>());
        Assert.Equal("SHA256:starý", _machine.Servers.Find(profile.Endpoint)!.Fingerprint);
        Assert.Equal(FailureKind.HostKeyRejected, (await _machine.FailAsync()).Kind);
    }

    /// <summary>Uprostřed jednoho spojení se ale klíč změnit nesmí ani tak.</summary>
    [LiveFact]
    public async Task AnUncheckedServerKeepsItsKeyDuringTheConnection()
    {
        _machine.Answers.Password = _ => "heslo";
        await using var shell = new Shell(await _machine.OpenAsync(Live.Profile("cizi", Live.OddPort) with { SkipsServerCheck = true }));
        Assert.NotNull((await shell.ToEndAsync()).Loss);
    }
}
