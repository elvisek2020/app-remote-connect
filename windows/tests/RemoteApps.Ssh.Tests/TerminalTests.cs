using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Ssh.Tests;

/// <summary>Konektor proti skutečnému OpenSSH.</summary>
[Collection(LiveCollection.Name)]
public sealed class TerminalTests(Xunit.Abstractions.ITestOutputHelper log)
{
    private readonly Machine _machine = new();

    [LiveFact]
    public async Task PasswordLoginSizeAndCzechText()
    {
        await using var shell = await _machine.ShellAsync();
        Assert.Equal([ConnectionPhase.ReachingHost, ConnectionPhase.Negotiating, ConnectionPhase.ReachingHost, ConnectionPhase.Negotiating, ConnectionPhase.Authenticating], _machine.Phases);
        Assert.Equal("24 80\r\nxterm-256color\r\n", await shell.RunAsync("stty size; echo $TERM"));
        shell.Session.Resize(new(120, 40));
        Assert.Equal("40 120\r\n", await shell.RunAsync("stty size"));
        Assert.Equal("Příliš žluťoučký kůň\r\n", await shell.RunAsync("echo 'Příliš žluťoučký kůň'"));
        Assert.Contains(" iutf8", await shell.RunAsync("stty -a"));
        shell.Type("exit\n");
        var (text, loss) = await shell.ToEndAsync();
        Assert.Null(loss);
        // Po konci se vstup zahodí a konec zůstává koncem.
        shell.Type("ještě");
        shell.Session.Resize(new(10, 10));
        Assert.Equal(0, await shell.Session.ReadAsync(new byte[10]));

        // Podruhé už bez otázky na server.
        await using var second = await _machine.ShellAsync();
        Assert.Single(_machine.Answers.Of<TrustRequest>());
    }

    [LiveFact]
    public async Task TheSizeIsAskedForWhenTheShellStarts()
    {
        _machine.Answers.Before = (request, _) =>
        {
            if (request is CredentialRequest) _machine.Size = new(132, 43);
            return Task.CompletedTask;
        };
        await using var shell = await _machine.ShellAsync();
        Assert.Equal("43 132\r\n", await shell.RunAsync("stty size"));
    }

    [LiveFact]
    public async Task DeviceKeyLogin()
    {
        Live.Authorize(SshKeyFiles.DeviceKeyLine(_machine.Keys, "test na notebooku"));
        await using var shell = await _machine.ShellAsync(Live.Profile() with { SshLogin = new SshLoginMethod.DeviceKey() });
        Assert.Empty(_machine.Answers.Of<CredentialRequest>());
        Assert.Null(shell.Session.Notice);
    }

    // Totožnost serveru

    [LiveFact]
    public async Task AnUnknownServerNeedsApprovalBeforeAnythingElse()
    {
        _machine.Answers.Trust = _ => TrustAnswer.Refuse;
        Assert.Equal(FailureKind.HostKeyRejected, (await _machine.FailAsync()).Kind);
        var request = Assert.IsType<TrustRequest>(Assert.Single(_machine.Answers.Asked));
        Assert.Equal("ssh-ed25519", request.Algorithm);
        Assert.Null(request.PreviousFingerprint);
        Assert.Equal(Live.InContainer("ssh-keygen", "-lf", "/etc/ssh/ssh_host_ed25519_key.pub").Split(' ')[1], request.Fingerprint);
        Assert.Null(_machine.Servers.Find(request.Server));

        _machine.Answers.Trust = _ => TrustAnswer.Once;
        await using (await _machine.ShellAsync()) { }
        Assert.Null(_machine.Servers.Find(request.Server));

        _machine.Answers.Trust = _ => TrustAnswer.Remember;
        await using (await _machine.ShellAsync()) { }
        Assert.Equal(request.Fingerprint, _machine.Servers.Find(request.Server)!.Fingerprint);
    }

    /// <summary>Rozmyslet si otisk smí uživatel déle, než trvá časový limit výměny klíčů.</summary>
    [LiveFact]
    public async Task ThinkingAboutTheFingerprintDoesNotTimeOut()
    {
        _machine.Timeouts = SshTimeouts.Standard with { Answer = TimeSpan.FromSeconds(1) };
        _machine.Answers.Before = (_, cancellation) => Task.Delay(1500, cancellation);
        await using var shell = await _machine.ShellAsync();
    }

    [LiveFact]
    public async Task AChangedServerKeyBlocksTheConnection()
    {
        var server = Live.Profile().Endpoint;
        _machine.Servers.Remember(server, new("ssh-ed25519", [1], "SHA256:starý"));
        // Ani souhlas změnu neodklikne.
        Assert.Equal(FailureKind.HostKeyRejected, (await _machine.FailAsync()).Kind);
        Assert.Equal("SHA256:starý", Assert.IsType<TrustRequest>(Assert.Single(_machine.Answers.Asked)).PreviousFingerprint);
        Assert.Equal("SHA256:starý", _machine.Servers.Find(server)!.Fingerprint);
    }

    /// <summary>Podvodník, který nemá známý klíč, nabídne klíč jiného druhu. Nesmí vypadat jako nový server.</summary>
    [LiveFact]
    public async Task AnotherKindOfKeyIsAChangeNotAnUnknownServer()
    {
        var special = Live.Profile(port: Live.SpecialPort);
        using (new Live.SpecialServer("HostKey=/etc/ssh/ssh_host_ed25519_key"))
            await using (await _machine.ShellAsync(special)) { }
        using (new Live.SpecialServer("HostKey=/etc/ssh/ssh_host_ecdsa_key"))
            Assert.Equal(FailureKind.HostKeyRejected, (await _machine.FailAsync(special)).Kind);
        var requests = _machine.Answers.Of<TrustRequest>().ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal(("ecdsa-sha2-nistp256", requests[0].Fingerprint), (requests[1].Algorithm, requests[1].PreviousFingerprint));
        Assert.Single(_machine.Answers.Of<CredentialRequest>());
    }

    /// <summary>Server si pamatujeme podle klíče, který už má; nový klíč oblíbenějšího druhu není změna totožnosti.</summary>
    [LiveTheory, InlineData("ecdsa"), InlineData("rsa")]
    public async Task ANewKeyNextToTheKnownOneIsFine(string kind)
    {
        var special = Live.Profile(port: Live.SpecialPort);
        using (new Live.SpecialServer($"HostKey=/etc/ssh/ssh_host_{kind}_key"))
            await using (await _machine.ShellAsync(special)) { }
        using (new Live.SpecialServer("HostKey=/etc/ssh/ssh_host_ed25519_key", $"HostKey=/etc/ssh/ssh_host_{kind}_key"))
            await using (await _machine.ShellAsync(special)) { }
        Assert.Single(_machine.Answers.Of<TrustRequest>());
        Assert.Equal(Live.InContainer("ssh-keygen", "-lf", $"/etc/ssh/ssh_host_{kind}_key.pub").Split(' ')[1], _machine.Servers.Find(special.Endpoint)!.Fingerprint);
    }

    // Algoritmy

    public static TheoryData<string> Offered =>
    [
        .. SshAlgorithms.KeyExchange.Select(name => "KexAlgorithms=" + name), .. SshAlgorithms.Ciphers.Select(name => "Ciphers=" + name),
        .. SshAlgorithms.Macs.Select(name => $"MACs={name} Ciphers=aes256-ctr"), .. SshAlgorithms.HostKeys.Where(name => !name.Contains("384") && !name.Contains("521")).Select(name => "HostKeyAlgorithms=" + name),
    ];

    /// <summary>Všechno, co nabízíme, opravdu funguje.</summary>
    [LiveTheory, MemberData(nameof(Offered))]
    public async Task EveryOfferedAlgorithmWorks(string options)
    {
        using var server = new Live.SpecialServer(options.Split(' '));
        await using var shell = await _machine.ShellAsync(Live.Profile(port: Live.SpecialPort));
        Assert.Equal(20000, (await shell.RunAsync("seq 1 20000")).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [LiveTheory]
    [InlineData("KexAlgorithms=diffie-hellman-group14-sha1"), InlineData("HostKeyAlgorithms=ssh-rsa")]
    [InlineData("Ciphers=aes256-cbc"), InlineData("MACs=hmac-sha1 Ciphers=aes256-ctr")]
    public async Task WeakAlgorithmsAreRefusedWithAnExplanation(string options)
    {
        using var server = new Live.SpecialServer(options.Split(' '));
        var error = await _machine.FailAsync(Live.Profile(port: Live.SpecialPort));
        Assert.Equal(FailureKind.Unreachable, error.Kind);
        Assert.Contains("bezpečném šifrování", error.Detail);
        Assert.Empty(_machine.Answers.Asked);
    }

    // Heslo

    [LiveFact]
    public async Task AWrongPasswordIsAskedForThreeTimesAtMost()
    {
        _machine.Answers.Password = request => $"špatné {request.Attempt}";
        Assert.Equal(FailureKind.AuthenticationFailed, (await _machine.FailAsync()).Kind);
        var requests = _machine.Answers.Of<CredentialRequest>().ToArray();
        Assert.Equal([1, 2, 3], requests.Select(request => request.Attempt));
        Assert.Null(requests[0].PreviousFailure);
        Assert.Equal("Heslo není správné.", requests[2].PreviousFailure);
    }

    [LiveFact]
    public async Task ACorrectedPasswordWorks()
    {
        _machine.Answers.Password = request => request.Attempt == 1 ? "překlep" : Live.Password;
        await using var shell = await _machine.ShellAsync();
        Assert.Equal(2, _machine.Answers.Of<CredentialRequest>().Count());
    }

    [LiveFact]
    public async Task TheSameRejectedPasswordIsNotSentAgain()
    {
        var odd = Live.Profile("pocitadlo", Live.OddPort);
        var wrong = Guid.NewGuid().ToString();
        _machine.Answers.Password = _ => wrong;
        Assert.Equal(FailureKind.AuthenticationFailed, (await _machine.FailAsync(odd)).Kind);
        Assert.Equal(["Heslo není správné.", "Tohle heslo už server odmítl."], _machine.Answers.Of<CredentialRequest>().Skip(1).Select(request => request.PreviousFailure));
        _machine.Answers.Password = _ => "heslo";
        await using var shell = new Shell(await _machine.OpenAsync(odd));
        Assert.Contains($"'{wrong}', 1)", (await shell.ToEndAsync()).Text);
    }

    [LiveFact]
    public async Task CancellingTheQuestionCancelsTheConnection()
    {
        _machine.Answers.Password = _ => null;
        Assert.Equal(FailureKind.Cancelled, (await _machine.FailAsync()).Kind);
    }

    [LiveFact]
    public async Task NoSecretAppearsInErrors()
    {
        _machine.Answers.Password = request => $"tajemství {request.Attempt}";
        Assert.DoesNotContain("tajemství", (await _machine.FailAsync(Live.Profile(port: Live.OddPort))).ToString());
        _machine.Answers.Password = _ => "tajemství";
        Assert.DoesNotContain("tajemství", (await _machine.FailAsync(Live.Profile("dveotazky", Live.OddPort))).ToString());
    }

    // Výstup a vstup

    [LiveFact]
    public async Task LongOutputAndFastTypingStayInOrder()
    {
        await using var shell = await _machine.ShellAsync();
        var lines = (await shell.RunAsync("seq 1 40000")).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Enumerable.Range(1, 40000).Select(number => number.ToString()), lines);
        shell.Type("cat > /tmp/psano\n");
        var text = string.Concat(Enumerable.Range(0, 3000).Select(index => (char)('a' + index % 10)));
        for (var start = 0; start < text.Length; start += 60) shell.Type(text.Substring(start, 60) + "\n");
        shell.Type("\u0004");
        var sums = await shell.RunAsync($"tr -d '\\n' < /tmp/psano | md5sum; printf %s '{text}' | md5sum");
        Assert.Single(sums.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(line => line[..32]).Distinct());
    }

    /// <summary>Víc, než kolik server přijme najednou, a to oběma směry zároveň: `cat` vrací, co dostane.</summary>
    [LiveFact]
    public async Task ALargePasteDoesNotDeadlock()
    {
        await using var shell = await _machine.ShellAsync();
        shell.Type("stty raw -echo; echo go; head -c 12000000 | tee /tmp/vlozeno | cat; stty sane -echo; md5sum < /tmp/vlozeno; echo ho''tovo\n");
        await shell.ThroughAsync("go\n");
        var data = new byte[12_000_000];
        new Random(1).NextBytes(data);
        for (var index = 0; index < data.Length; index++) data[index] = (byte)('a' + data[index] % 26);
        shell.Session.Send(data);
        var output = await shell.ThroughAsync("hotovo", 40);
        Assert.Contains(Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(data)), output);
        Assert.StartsWith(System.Text.Encoding.ASCII.GetString(data, 0, 5_000_000), output);
    }

    [LiveFact]
    public async Task FullScreenProgramsFollowTheWindow()
    {
        await using var shell = await _machine.ShellAsync();
        shell.Session.Resize(new(100, 30));
        shell.Type("vim -u NONE -c 'set laststatus=2 statusline=%{&columns}x%{&lines}'\n");
        await shell.ThroughAsync("100x30");
        shell.Session.Resize(new(60, 20));
        await shell.ThroughAsync("60x20");
        shell.Type(":q!\r");
        await shell.ThroughAsync("\e[?1049l");
    }

    [LiveFact]
    public async Task ASlowReaderHoldsBackTheServerNotTheMemory()
    {
        await using var shell = await _machine.ShellAsync();
        await shell.RunAsync("true");
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        shell.Type("head -c 80000000 /dev/zero | tr '\\0' x | tee >(wc -c > /tmp/pocet) ; sleep 0.5; echo; cat /tmp/pocet; echo ho''tovo\n");
        await Task.Delay(3000);
        var held = GC.GetTotalMemory(true) - before;
        log.WriteLine($"Drží se {held / 1024} KiB.");
        Assert.InRange(held, SshTerminal.Window / 2, 3 * SshTerminal.Window);

        // Spojení přitom žije a zbytek přijde celý.
        var buffer = new byte[64 * 1024];
        long total = 0;
        var clock = Stopwatch.StartNew();
        var tail = "";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        while (!tail.Contains("hotovo"))
        {
            var count = await shell.Session.ReadAsync(buffer, limit.Token);
            Assert.True(count > 0);
            total += buffer.AsSpan(0, count).Count((byte)'x');
            tail = (tail + System.Text.Encoding.ASCII.GetString(buffer, 0, count))[^Math.Min(tail.Length + count, 200)..];
            Assert.True(GC.GetTotalMemory(false) - before < 40_000_000);
        }
        log.WriteLine($"Zbytek z 80 MB přečtený za {clock.Elapsed.TotalSeconds:F1} s.");
        Assert.Equal(80_000_000, total);
        Assert.Contains("80000000", tail);
    }

    [LiveFact]
    public async Task ACancelledReadLosesNothing()
    {
        await using var shell = await _machine.ShellAsync();
        for (var round = 0; round < 20; round++)
        {
            using var cancellation = new CancellationTokenSource();
            var reading = shell.Session.ReadAsync(new byte[100], cancellation.Token).AsTask();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        }
        Assert.Equal("celé\r\n", await shell.RunAsync("echo celé"));
    }

    // Pokračování v tmux

    /// <summary>Počká, až příkaz v kontejneru vypíše, co má.</summary>
    private static async Task Until(string expected, string command)
    {
        var output = "";
        for (var attempt = 0; attempt < 100; attempt++)
        {
            output = Live.InContainer("sh", "-c", $"{command} 2>/dev/null || true").Trim();
            if (output == expected) return;
            await Task.Delay(100);
        }
        Assert.Fail($"Nedočkal jsem se „{expected}“, naposledy „{output}“.");
    }

    private const string Sessions = "su tester -c 'tmux list-sessions -F \"#{session_name} #{session_attached}\"'";

    [LiveFact]
    public async Task TmuxContinuesWhereItStopped()
    {
        var profile = Live.Profile() with { Tmux = "zkouska-1" };
        try
        {
            await using (var first = new Shell(await _machine.OpenAsync(profile)))
            {
                await Until("zkouska-1 1", Sessions);
                Assert.Equal((null, true), (first.Session.Notice, first.Session.IsInTmux));
                first.Type("ZNAK=stejny; echo \"$ZNAK\" > /tmp/prvni\n");
                await Until("stejny", "cat /tmp/prvni");
            }
            await Until("zkouska-1 0", Sessions);
            await using var second = new Shell(await _machine.OpenAsync(profile));
            await Until("zkouska-1 1", Sessions);
            second.Type("echo \"$ZNAK\" > /tmp/druhy\n");
            await Until("stejny", "cat /tmp/druhy");
            // Konec shellu v tmux je řádný konec terminálu.
            second.Type("exit\n");
            Assert.Null((await second.ToEndAsync()).Loss);
        }
        finally { Live.InContainer("sh", "-c", "pkill -u tester tmux; rm -f /tmp/prvni /tmp/druhy; true"); }
    }

    [LiveFact]
    public async Task WithoutTmuxAnOrdinaryTerminalOpens()
    {
        using var server = new Live.SpecialServer("SetEnv=PATH=/nikde");
        await using var shell = new Shell(await _machine.OpenAsync(Live.Profile(port: Live.SpecialPort) with { Tmux = TmuxSession.StandardName }));
        await shell.ThroughAsync("Na serveru není tmux, otevírám běžný terminál.");
        shell.Type("echo ho''tovo\n");
        await shell.ThroughAsync("hotovo");
        shell.Type("exit\n");
        Assert.Null((await shell.ToEndAsync()).Loss);
    }

    // Konec spojení

    [LiveFact]
    public async Task ALostConnectionIsToldApartAfterTheLastOutput()
    {
        await using var shell = await _machine.ShellAsync();
        // Zabije proces, který spojení na serveru obsluhuje: terminál se nerozloučí.
        shell.Type("seq 1 20000; sleep 0.3; kill -9 $PPID\n");
        var (text, loss) = await shell.ToEndAsync();
        Assert.NotNull(loss);
        Assert.Contains("\r\n20000\r\n", text);
    }

    /// <summary>Totéž, když síť spojení resetuje: systém pak umí zahodit i to, co ještě nikdo nepřečetl.</summary>
    [LiveFact]
    public async Task AResetIsALossAfterTheLastOutput()
    {
        await using var network = new Network(Live.Port);
        await using var shell = await _machine.ShellAsync(Live.Profile(port: network.Port));
        shell.Type("seq 1 20000\n");
        await Task.Delay(500);
        network.Reset();
        var (text, loss) = await shell.ToEndAsync();
        Assert.NotNull(loss);
        Assert.EndsWith("\r\n20000\r\n", text);
    }

    /// <summary>Server, který žije, ale neodpovídá. Zkrácený interval; ve skutečnosti se to pozná do 48 vteřin.</summary>
    [LiveFact]
    public async Task ADeadNetworkIsNoticed()
    {
        Assert.InRange(SshTimeouts.Standard.KeepAlive.TotalSeconds * 4, 30, 50);
        await using var network = new Network(Live.Port);
        _machine.Timeouts = SshTimeouts.Standard with { KeepAlive = TimeSpan.FromSeconds(0.5) };
        await using var shell = await _machine.ShellAsync(Live.Profile(port: network.Port));
        // Klidné spojení kontroly přežije.
        await Task.Delay(3000);
        Assert.Equal("žije\r\n", await shell.RunAsync("echo žije"));
        network.IsFrozen = true;
        var clock = Stopwatch.StartNew();
        shell.Type("nikam\n");
        Assert.NotNull((await shell.ToEndAsync()).Loss);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.9, 3);
        clock.Restart();
        await shell.DisposeAsync();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"{clock.Elapsed}");
    }

    /// <summary>I velké vložení na mrtvou síť, kdy odesílání uvázne.</summary>
    [LiveFact]
    public async Task ADeadNetworkIsNoticedWhileSending()
    {
        await using var network = new Network(Live.Port);
        _machine.Timeouts = SshTimeouts.Standard with { KeepAlive = TimeSpan.FromSeconds(0.5) };
        await using var shell = await _machine.ShellAsync(Live.Profile(port: network.Port));
        shell.Type("stty raw; cat > /dev/null\n");
        await Task.Delay(300);
        network.IsFrozen = true;
        shell.Session.Send(new byte[30_000_000]);
        Assert.NotNull((await shell.ToEndAsync(8)).Loss);
    }

    /// <summary>Server kontroluje, že žijeme, a uprostřed výstupu mění klíče.</summary>
    [LiveFact]
    public async Task ServerChecksAndNewKeysDoNotDisturb()
    {
        using var server = new Live.SpecialServer("ClientAliveInterval=1", "ClientAliveCountMax=2", "RekeyLimit=1M");
        await using var shell = await _machine.ShellAsync(Live.Profile(port: Live.SpecialPort));
        await Task.Delay(4500);
        var lines = (await shell.RunAsync("seq 1 600000", 40)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal((600000, "600000"), (lines.Length, lines[^1]));
        Assert.Single(_machine.Answers.Of<TrustRequest>());
    }

    /// <summary>Výměna klíčů, která trvá déle než časový limit. Dřív po ní šel dál výstup, ale klávesnice už nikdy.</summary>
    [LiveFact]
    public async Task ASlowKeyExchangeDoesNotLoseTheKeyboard()
    {
        using var server = new Live.SpecialServer("RekeyLimit=1M");
        await using var network = new Network(Live.SpecialPort);
        _machine.Timeouts = SshTimeouts.Standard with { Answer = TimeSpan.FromSeconds(1) };
        await using var shell = await _machine.ShellAsync(Live.Profile(port: network.Port));
        shell.Type("sleep 1; seq 1 250000; echo ko''nec; read x; echo dostal $x\n");
        await Task.Delay(300);
        network.IsUploadFrozen = true;
        await Task.Delay(1500);
        shell.Type("slovo\n");
        shell.Session.Resize(new(100, 30));
        await Task.Delay(3000);
        network.IsUploadFrozen = false;
        await shell.ThroughAsync("konec\r\n");
        Assert.Equal("", await shell.ThroughAsync("dostal slovo\r\n"));
        Assert.Equal("30 100\r\n", await shell.RunAsync("stty size"));
    }

    // Úklid

    [LiveFact]
    public async Task AHundredQuickConnectionsLeaveNothingBehind()
    {
        // MaxStartups by jinak souběžná přihlášení náhodně odmítal.
        await using (await _machine.ShellAsync()) { }
        var threads = Process.GetCurrentProcess().Threads.Count;
        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, 100), new ParallelOptions { MaxDegreeOfParallelism = 5 }, async (_, _) =>
        {
            await using var shell = await _machine.ShellAsync();
            Assert.Equal("ok\r\n", await shell.RunAsync("echo ok"));
        });
        log.WriteLine($"Sto spojení za {clock.Elapsed.TotalSeconds:F1} s.");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"{clock.Elapsed}");
        await ThreadsReturnTo(threads);
        // Totéž vidí server: žádné spojení nezůstalo.
        Assert.Equal("0", Live.InContainer("sh", "-c", "for i in $(seq 50); do n=$(pgrep -fc '[s]shd-session: tester'); [ $n = 0 ] && break; sleep 0.1; done; echo $n").Trim());
    }

    /// <summary>Vlákna fondu si .NET nechává; spojení ale žádné vlastní vlákno nesmí nechat viset.</summary>
    private static async Task ThreadsReturnTo(int before, int seconds = 25)
    {
        var count = 0;
        for (var wait = 0; wait < seconds * 10; wait++)
        {
            using var process = Process.GetCurrentProcess();
            count = process.Threads.Count - ThreadPool.ThreadCount;
            if (count <= before) return;
            await Task.Delay(100);
        }
        Assert.Fail($"Zůstalo {count} vláken místo {before}.");
    }

    /// <summary>Zrušit jde v každé chvíli a hned, i když server mlčí.</summary>
    [LiveFact]
    public async Task CancellingWorksAtEveryStage()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        using var half = new TcpListener(IPAddress.Loopback, 0);
        half.Start();
        // Spojení se musí držet, jinak ho úklid paměti zavře uprostřed zkoušky.
        List<TcpClient> greeted = [];
        _ = Task.Run(async () =>
        {
            // Pozdraví a pak mlčí.
            while (true)
            {
                greeted.Add(await half.AcceptTcpClientAsync());
                await greeted[^1].GetStream().WriteAsync("SSH-2.0-ticho\r\n"u8.ToArray());
            }
        });
        await using (await _machine.ShellAsync(Live.Profile(port: Live.OddPort) with { Username = "nic" }, false)) { }
        _machine.Answers.Password = _ => "heslo";
        var threads = Process.GetCurrentProcess().Threads.Count;

        async Task Check(string stage, ConnectionProfile profile, int milliseconds, Func<object, CancellationToken, Task>? before = null)
        {
            _machine.Answers.Before = before ?? ((_, _) => Task.CompletedTask);
            using var cancellation = new CancellationTokenSource();
            var connecting = _machine.OpenAsync(profile, cancellation.Token);
            await Task.Delay(milliseconds);
            Assert.False(connecting.IsCompleted, stage);
            var clock = Stopwatch.StartNew();
            cancellation.Cancel();
            var error = await Assert.ThrowsAsync<ConnectionFailedException>(() => connecting);
            Assert.True(error.Kind == FailureKind.Cancelled, $"{stage}: {error}");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(0.5), $"{stage}: {clock.Elapsed}");
        }

        static Task Forever(object request, CancellationToken cancellation) => Task.Delay(-1, cancellation);
        await Check("pozdrav", Live.Profile(port: (ushort)((IPEndPoint)silent.LocalEndpoint).Port), 200);
        await Check("výměna klíčů", Live.Profile(port: (ushort)((IPEndPoint)half.LocalEndpoint).Port), 200);
        await Check("otázka na server", Live.Profile(), 400, (request, cancellation) => Forever(request, cancellation));
        await Check("otázka na heslo", Live.Profile(port: Live.OddPort), 400, Forever);
        await Check("ověření hesla", Live.Profile("mlcipri", Live.OddPort), 600);
        await Check("spuštění terminálu", Live.Profile("mlciterm", Live.OddPort), 800);
        using var early = new CancellationTokenSource();
        early.Cancel();
        Assert.Equal(FailureKind.Cancelled, (await _machine.FailAsync(cancellation: early.Token)).Kind);
        await ThreadsReturnTo(threads);
        GC.KeepAlive(greeted);
    }

    [LiveFact]
    public async Task ClosingDuringOutputIsQuick()
    {
        var shell = await _machine.ShellAsync();
        shell.Type("yes\n");
        await Task.Delay(500);
        var clock = Stopwatch.StartNew();
        await shell.DisposeAsync();
        await shell.DisposeAsync();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"{clock.Elapsed}");
    }

    // Nedostupný server

    [LiveFact]
    public async Task UnreachableServersAreToldApart()
    {
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = (ushort)((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Assert.Equal(FailureKind.Unreachable, (await _machine.FailAsync(Live.Profile(port: port))).Kind);
        Assert.Equal(FailureKind.Unreachable, (await _machine.FailAsync(Live.Profile() with { Host = "neexistuje.invalid" })).Kind);

        _machine.Timeouts = SshTimeouts.Standard with { Connect = TimeSpan.FromSeconds(1), Answer = TimeSpan.FromSeconds(1) };
        using var silent = new TcpListener(IPAddress.Loopback, port);
        silent.Start();
        Assert.Equal(FailureKind.TimedOut, (await _machine.FailAsync(Live.Profile(port: port))).Kind);
        _machine.Answers.Password = _ => "heslo";
        Assert.Equal(FailureKind.TimedOut, (await _machine.FailAsync(Live.Profile("mlcipri", Live.OddPort))).Kind);
        Assert.Equal(FailureKind.TimedOut, (await _machine.FailAsync(Live.Profile("mlciterm", Live.OddPort))).Kind);
    }

    /// <summary>Server, který spojení přijme a hned zavře nebo resetuje, se třeba zrovna spouští.</summary>
    [LiveTheory, InlineData(false), InlineData(true)]
    public async Task AServerThatClosesBeforeTheHandshakeCanBeRetried(bool resets)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                if (resets) client.LingerState = new(true, 0);
            }
        });
        var error = await _machine.FailAsync(Live.Profile(port: (ushort)((IPEndPoint)listener.LocalEndpoint).Port));
        Assert.Equal(FailureKind.Unreachable, error.Kind);
        Assert.NotNull(error.Detail);
    }

    [LiveFact]
    public async Task GarbageInsteadOfAServerIsAnError()
    {
        var random = new Random(3);
        for (var round = 0; round < 30; round++)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var junk = new byte[random.Next(1, 5000)];
            random.NextBytes(junk);
            _ = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                if (round % 2 == 0) await client.GetStream().WriteAsync("SSH-2.0-x\r\n"u8.ToArray());
                // Věrohodná délka paketu, aby se dočetlo až k obsahu.
                if (round % 4 == 0) (junk[0], junk[1], junk[2], junk[3]) = (0, 0, 0, 60);
                await client.GetStream().WriteAsync(junk);
                await Task.Delay(50);
            });
            Assert.Equal(FailureKind.Unreachable, (await _machine.FailAsync(Live.Profile(port: (ushort)((IPEndPoint)listener.LocalEndpoint).Port))).Kind);
        }
        Assert.Empty(_machine.Answers.Asked);
    }
}

/// <summary>Síť mezi aplikací a serverem, která umí oněmět, aniž by se spojení zavřelo.</summary>
internal sealed class Network : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _closed = new();
    private volatile TcpClient? _near;
    public volatile bool IsFrozen;
    /// <summary>K serveru nic neprojde, od něj ano.</summary>
    public volatile bool IsUploadFrozen;

    public Network(ushort target)
    {
        _listener.Start();
        Port = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync(target);
    }

    public ushort Port { get; }

    public void Reset()
    {
        _near!.LingerState = new(true, 0);
        _near.Dispose();
    }

    private async Task AcceptAsync(ushort target)
    {
        while (true)
        {
            var near = _near = await _listener.AcceptTcpClientAsync(_closed.Token);
            var far = new TcpClient();
            await far.ConnectAsync("127.0.0.1", target, _closed.Token);
            _ = CopyAsync(near, far, isUpload: true);
            _ = CopyAsync(far, near, isUpload: false);
        }
    }

    private async Task CopyAsync(TcpClient from, TcpClient to, bool isUpload)
    {
        try
        {
            var buffer = new byte[16 * 1024];
            int count;
            while ((count = await from.GetStream().ReadAsync(buffer, _closed.Token)) > 0)
            {
                while (IsFrozen || (isUpload && IsUploadFrozen)) await Task.Delay(20, _closed.Token);
                await to.GetStream().WriteAsync(buffer.AsMemory(0, count), _closed.Token);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            from.Dispose();
            to.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        _closed.Cancel();
        _listener.Dispose();
        return ValueTask.CompletedTask;
    }
}
