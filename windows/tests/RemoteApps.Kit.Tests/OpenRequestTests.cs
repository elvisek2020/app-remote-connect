using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;

namespace RemoteApps.Kit.Tests;

public sealed class OpenRequestTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remotekit-{Guid.NewGuid():N}");
    private readonly string _file;

    public OpenRequestTests()
    {
        Directory.CreateDirectory(_directory);
        _file = Path.Combine(_directory, "Připojení z domova.remoteapps");
        File.WriteAllText(_file, "");
        File.WriteAllText(Path.Combine(_directory, "program.exe"), "");
        Directory.CreateDirectory(Path.Combine(_directory, "složka.remoteapps"));
    }

    public void Dispose() => Directory.Delete(_directory, true);

    private static bool Decodes(byte[] message, string? expected) => OpenRequest.TryDecode(message, out var file) && file == expected;
    private static bool Refuses(byte[] message) => !OpenRequest.TryDecode(message, out var file) && file is null;

    [Fact]
    public void HandsOverAFileOrJustAWish()
    {
        Assert.True(Decodes(OpenRequest.Encode(_file), _file));
        Assert.True(Decodes(OpenRequest.Encode(null), null));
    }

    [Fact]
    public void RefusesEverythingElse()
    {
        foreach (var path in new[]
        {
            Path.Combine(_directory, "chybí.remoteapps"), Path.Combine(_directory, "program.exe"), Path.Combine(_directory, "složka.remoteapps"),
            "Připojení z domova.remoteapps", _file + "\0", _file + "\n", @"\\.\pipe\x.remoteapps", @"\\?\C:\x.remoteapps", "https://example.com/x.remoteapps",
        }) Assert.True(Refuses(Encoding.UTF8.GetBytes(path)), path);
        Assert.True(Refuses([.. OpenRequest.Encode(_file), 0xFF]));
        Assert.True(Refuses(new byte[OpenRequest.LargestMessage + 1]));
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>Roura mezi dvěma spuštěními.</summary>
    private static async Task<(NamedPipeServerStream First, NamedPipeClientStream Second)> PipeAsync()
    {
        var name = $"ra-{Guid.NewGuid():N}";
        var first = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var second = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(first.WaitForConnectionAsync(), second.ConnectAsync());
        return (first, second);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task TheSecondStartLearnsThatItWasHeard(bool hasFile)
    {
        var (first, second) = await PipeAsync();
        await using (first)
        {
            List<string?> received = [];
            var receiving = OpenRequest.ReceiveAsync(first, received.Add, Limit, default);
            await using (second) await OpenRequest.SendAsync(second, hasFile ? _file : null, default).WaitAsync(Limit);
            await receiving.WaitAsync(Limit);
            Assert.Equal([hasFile ? _file : null], received);
        }
    }

    /// <summary>První kopie spojení přijala, ale stojí. Druhá to musí poznat a nesmí na ni čekat navždy.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public async Task AFrozenFirstStartIsNotMistakenForAnAnswer(bool hasFile)
    {
        var (first, second) = await PipeAsync();
        await using (first) await using (second)
        {
            using var limit = new CancellationTokenSource(200);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenRequest.SendAsync(second, hasFile ? _file : null, limit.Token).WaitAsync(Limit));
        }
    }

    /// <summary>První kopie zrovna skončila: předat se má zkusit znovu.</summary>
    [Fact]
    public async Task AClosedPipeIsNotAnAnswer()
    {
        var (first, second) = await PipeAsync();
        await using (second)
        {
            await first.DisposeAsync();
            await Assert.ThrowsAnyAsync<IOException>(() => OpenRequest.SendAsync(second, null, default).WaitAsync(Limit));
        }
    }

    [Theory, InlineData(-1), InlineData(OpenRequest.LargestMessage + 1), InlineData(int.MaxValue)]
    public async Task AMessageOfAnImpossibleLengthIsRefused(int length)
    {
        var (first, second) = await PipeAsync();
        await using (first) await using (second)
        {
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, length);
            await second.WriteAsync(header);
            await OpenRequest.ReceiveAsync(first, _ => Assert.Fail("Zpráva se neměla přijmout."), Limit, default).WaitAsync(Limit);
        }
    }

    [Fact]
    public void FindsTheFirstFileAmongArguments()
    {
        Assert.Null(OpenRequest.FindFile([]));
        Assert.Null(OpenRequest.FindFile(["", "--neco", Path.Combine(_directory, "program.exe")]));
        Assert.Equal(_file, OpenRequest.FindFile(["--neco", Path.Combine(_directory, ".", "Připojení z domova.remoteapps"), Path.Combine(_directory, "jiný.remoteapps")]));
        // Relativní cesta se doplní hned, druhý program může běžet z jiné složky.
        Assert.Equal(_file, OpenRequest.FindFile([Path.GetRelativePath(Environment.CurrentDirectory, _file)]));
    }
}
