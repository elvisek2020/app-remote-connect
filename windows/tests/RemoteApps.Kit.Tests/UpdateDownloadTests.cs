using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RemoteApps.Kit.Tests;

public sealed class UpdateDownloadTests : IDisposable
{
    private sealed class FakeGitHub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request, cancellationToken);
    }

    /// <summary>Obsah bez udané délky, který po daném počtu bajtů udělá, co řekne test: skončí, zmlkne nebo spadne.</summary>
    private sealed class OddStream(byte[] data, int until, Func<CancellationToken, Task<int>> then) : MemoryStream(data, 0, until)
    {
        public override bool CanSeek => false;

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.Read(buffer, offset, Math.Min(count, 1000)) is > 0 and var read ? read : await then(cancellationToken);
    }

    private const string Files = "https://github.com/elvisek2020/app-remote-connect/releases/download/v20270103.1205/";
    private const string Storage = "https://release-assets.githubusercontent.com/soubor?podpis=x";

    private readonly string _directory = Directory.CreateTempSubdirectory("remotekit-").FullName;
    private readonly byte[] _program = RandomNumberGenerator.GetBytes(300_000);
    private readonly List<HttpRequestMessage> _requests = [];
    private readonly List<int> _progress = [];
    private readonly Release _release = new(ReleaseVersion.Parse("20270103.1100")!, "v20270103.1205", IsSigned: true);
    private string _signature;
    /// <summary>Co odpoví na stažení programu. Podpis chodí vždycky stejně.</summary>
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer;

    public UpdateDownloadTests()
    {
        _signature = TestSigner.Sign("20270103.1100", _program);
        _answer = (_, _) => Task.FromResult(Ok(new ByteArrayContent(_program)));
    }

    public void Dispose() => Directory.Delete(_directory, true);

    private sealed class Immediately(Action<int> report) : IProgress<int> { public void Report(int value) => report(value); }

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };
    private static HttpResponseMessage Redirect(string address, HttpStatusCode code = HttpStatusCode.Found)
    {
        var answer = new HttpResponseMessage(code);
        answer.Headers.Location = new(address, UriKind.RelativeOrAbsolute);
        return answer;
    }

    private Task<PreparedProgram> Run(CancellationToken cancellation = default, string current = "20270102.0830", double silence = 30) =>
        Create(current, silence).RunAsync(new Immediately(_progress.Add), cancellation);

    private UpdateDownload Create(string current = "20270102.0830", double silence = 30) =>
        new(_release, ReleaseVersion.Parse(current)!, new(Path.Combine(_directory, "RemoteApps.exe")))
        {
            PublicKey = TestSigner.PublicKey,
            Silence = TimeSpan.FromSeconds(silence),
            Handler = new FakeGitHub((request, token) =>
            {
                _requests.Add(request);
                return request.RequestUri!.AbsoluteUri == Files + "RemoteApps-Windows.exe.sig" ? Task.FromResult(Ok(new StringContent(_signature))) : _answer(request, token);
            }),
        };

    private async Task<string> Problem(double silence = 30, string current = "20270102.0830")
    {
        var error = await Assert.ThrowsAsync<UpdateException>(() => Run(silence: silence, current: current));
        Assert.Empty(Directory.GetFileSystemEntries(_directory));
        return error.Message;
    }

    [Fact]
    public async Task DownloadsTheProgramNextToTheOldOne()
    {
        var program = await Run();
        Assert.Equal(_directory, Path.GetDirectoryName(program.Path));
        Assert.Equal([program.Path], new ProgramSwap(Path.Combine(_directory, "RemoteApps.exe")).Leftovers());
        Assert.Equal(_program, File.ReadAllBytes(program.Path));
        Assert.Equal((_program.Length, Convert.ToHexStringLower(SHA256.HashData(_program))), (program.Size, program.Sha256));
        Assert.Equal(_progress.Distinct().Order(), _progress);
        Assert.Equal(100, _progress[^1]);
        Assert.Equal([Files + "RemoteApps-Windows.exe.sig", Files + "RemoteApps-Windows.exe"], _requests.Select(request => request.RequestUri!.AbsoluteUri));
        Assert.All(_requests, request => Assert.Equal(["User-Agent: RemoteApps/20270102.0830"], request.Headers.Select(header => $"{header.Key}: {string.Join(' ', header.Value)}")));
    }

    /// <summary>Kdo si musí program stáhnout v prohlížeči, toho aplikace na stránku pošle, jen když vydání podepsal autor.</summary>
    [Fact]
    public async Task ChecksOnlyTheSignatureForTheBrowser()
    {
        await Create().CheckSignatureAsync();
        Assert.Equal([Files + "RemoteApps-Windows.exe.sig"], _requests.Select(request => request.RequestUri!.AbsoluteUri));
        await Assert.ThrowsAsync<UpdateException>(() => Create(current: "20270103.1100").CheckSignatureAsync());
        _signature = TestSigner.Sign("20270103.1000", _program);
        await Assert.ThrowsAsync<UpdateException>(() => Create().CheckSignatureAsync());
        _signature = "nesmysl";
        await Assert.ThrowsAsync<UpdateException>(() => Create().CheckSignatureAsync());
        Assert.Empty(Directory.GetFileSystemEntries(_directory));
    }

    [Theory]
    [InlineData(Storage)]
    [InlineData("https://objects.githubusercontent.com/a")]
    [InlineData("/jinam")]
    public async Task FollowsGitHubToItsStorage(string address)
    {
        _answer = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith(".exe", StringComparison.Ordinal) ? Redirect(address) : Ok(new ByteArrayContent(_program)));
        Assert.Equal(_program, File.ReadAllBytes((await Run()).Path));
        Assert.Equal(3, _requests.Count);
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/a")]
    [InlineData("http://github.com/a")]
    [InlineData("https://example.com/a")]
    [InlineData("https://githubusercontent.com/a")]
    [InlineData("https://evilgithubusercontent.com/a")]
    [InlineData("https://release-assets.githubusercontent.com.example.com/a")]
    [InlineData("https://raw.github.com/a")]
    [InlineData("https://github.com:8443/a")]
    [InlineData("https://github.com@example.com/a")]
    [InlineData("https://nekdo@github.com/a")]
    [InlineData("//example.com/a")]
    [InlineData("file:///etc/hosts")]
    public async Task GoesNowhereElse(string address)
    {
        _answer = (_, _) => Task.FromResult(Redirect(address));
        Assert.Contains("neznámou adresu", await Problem());
        // Na podvrženou adresu se nesmí ani zeptat.
        Assert.Equal(2, _requests.Count);
    }

    [Fact]
    public async Task GivesUpOnEndlessRedirects()
    {
        _answer = (_, _) => Task.FromResult(Redirect(Storage));
        Assert.Contains("přesměrovává", await Problem());
        Assert.Equal(1 + 1 + 5, _requests.Count);

        _requests.Clear();
        _answer = (_, _) => Task.FromResult(_requests.Count < 7 ? Redirect(Storage) : Ok(new ByteArrayContent(_program)));
        await Run();
        Assert.Equal(7, _requests.Count);
    }

    [Fact]
    public async Task ReportsGitHubErrors()
    {
        _answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Contains("404", await Problem());
        _answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found));
        Assert.Contains("302", await Problem());
        _answer = (_, _) => throw new HttpRequestException();
        Assert.Contains("přerušilo", await Problem());
    }

    /// <summary>S délkou v hlavičce i bez ní.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(200_000)]
    [InlineData(-1)]
    [InlineData(-300_000)]
    public async Task TakesExactlyTheSignedSize(int difference)
    {
        var data = new byte[_program.Length + difference];
        _program.AsSpan(0, Math.Min(data.Length, _program.Length)).CopyTo(data);
        _answer = (_, _) => Task.FromResult(Ok(new StreamContent(new OddStream(data, data.Length, _ => Task.FromResult(0)))));
        Assert.Contains("nesouhlasí", await Problem());
        _answer = (_, _) => Task.FromResult(Ok(new ByteArrayContent(data)));
        Assert.Contains("nesouhlasí", await Problem());
    }

    /// <summary>Server může posílat donekonečna, na disk se ale nesmí dostat víc, než kolik říká podpis.</summary>
    [Fact]
    public async Task NeverWritesMoreThanSigned()
    {
        long largest = 0;
        var endless = new byte[10 * _program.Length];
        _answer = (_, _) => Task.FromResult(Ok(new StreamContent(new OddStream(endless, endless.Length, _ => Task.FromResult(0)))));
        await Assert.ThrowsAsync<UpdateException>(() => new UpdateDownload(_release, ReleaseVersion.Parse("1")!, new(Path.Combine(_directory, "RemoteApps.exe")))
        {
            PublicKey = TestSigner.PublicKey,
            Handler = new FakeGitHub((request, token) => request.RequestUri!.AbsoluteUri.EndsWith(".sig", StringComparison.Ordinal) ? Task.FromResult(Ok(new StringContent(_signature))) : _answer(request, token)),
        }.RunAsync(new Immediately(_ => largest = Math.Max(largest, Directory.GetFiles(_directory).Sum(path => new FileInfo(path).Length)))));
        Assert.InRange(largest, 1, _program.Length);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task RejectsADifferentProgram()
    {
        var other = (byte[])_program.Clone();
        other[^1] ^= 1;
        _answer = (_, _) => Task.FromResult(Ok(new ByteArrayContent(other)));
        Assert.Contains("nesouhlasí", await Problem());
    }

    /// <summary>Bez platného podpisu se program nezačne ani stahovat.</summary>
    [Fact]
    public async Task ChecksTheSignatureFirst()
    {
        async Task Stops(string problem, string current = "20270102.0830")
        {
            _requests.Clear();
            Assert.Contains(problem, await Problem(current: current));
            Assert.Single(_requests);
        }

        var valid = _signature;
        _signature = valid.Replace("20270103.1100", "20270103.1101");
        await Stops("platný podpis");
        _signature = valid + new string('x', 5000);
        await Stops("nesouhlasí");
        _signature = valid;
        await Stops("není novější", current: "20270103.1100");
        await Stops("není novější", current: "20270104.0000");
        // Platně podepsaná, ale jiná, než jakou ohlásilo vydání.
        _signature = TestSigner.Sign("20270101.0000", _program);
        await Stops("podepsaná je 20270101.0000");
        _signature = TestSigner.Sign("20270105.0000", _program);
        await Stops("podepsaná je 20270105.0000");
        _signature = TestSigner.Sign($"remoteapps-windows/1\n20270103.1100\n{long.MaxValue}\n{new string('a', 64)}\n");
        await Stops("není dost místa");
    }

    [Fact]
    public async Task CanBeCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var wasThere = false;
        _answer = (_, _) => Task.FromResult(Ok(new StreamContent(new OddStream(_program, 100_000, async token =>
        {
            wasThere = Directory.GetFiles(_directory).Length == 1;
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancellation.Token));
        Assert.True(wasThere);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ASilentServerIsAnError()
    {
        static async Task<int> Silent(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
        _answer = (_, _) => Task.FromResult(Ok(new StreamContent(new OddStream(_program, 100_000, Silent))));
        Assert.Contains("přerušilo", await Problem(silence: 0.1));
        _answer = async (_, token) => { await Silent(token); return Ok(new ByteArrayContent(_program)); };
        Assert.Contains("přerušilo", await Problem(silence: 0.1));
    }

    /// <summary>Pomalá linka není chyba, počítá se jen ticho.</summary>
    [Fact]
    public async Task ASlowServerIsFine()
    {
        _answer = (_, _) => Task.FromResult(Ok(new StreamContent(new SlowStream(_program))));
        Assert.Equal(_program, File.ReadAllBytes((await Run(silence: 1)).Path));
    }

    private sealed class SlowStream(byte[] data) : MemoryStream(data)
    {
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);
            return base.Read(buffer, offset, Math.Min(count, 30_000));
        }
    }

    [Fact]
    public async Task ABrokenConnectionLeavesNothing()
    {
        _answer = (_, _) => Task.FromResult(Ok(new StreamContent(new OddStream(_program, 100_000, _ => throw new IOException()))));
        Assert.Contains("přerušilo", await Problem());
    }

    [Fact]
    public async Task ExplainsAFolderThatCannotBeWritten()
    {
        var swap = new ProgramSwap(Path.Combine(_directory, "neni", "RemoteApps.exe"));
        var error = await Assert.ThrowsAsync<UpdateException>(() => new UpdateDownload(_release, ReleaseVersion.Parse("1")!, swap)
        {
            PublicKey = TestSigner.PublicKey,
            Handler = new FakeGitHub((request, _) => Task.FromResult(Ok(request.RequestUri!.AbsoluteUri.EndsWith(".sig", StringComparison.Ordinal) ? new StringContent(_signature) : new ByteArrayContent(_program)))),
        }.RunAsync());
        Assert.Contains("nepodařilo zapsat", error.Message);
    }
}
