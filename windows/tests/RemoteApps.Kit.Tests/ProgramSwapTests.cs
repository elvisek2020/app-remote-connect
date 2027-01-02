using System.Security.Cryptography;
using System.Text;

namespace RemoteApps.Kit.Tests;

public sealed class ProgramSwapTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("remotekit-").FullName;
    private readonly string _program;
    /// <summary>Kolikáté přejmenování má selhat, počítáno od nuly.</summary>
    private readonly HashSet<int> _failures = [];
    private int _moves;

    public ProgramSwapTests() => _program = Path.Combine(_directory, "RemoteApps.exe");
    public void Dispose() => Directory.Delete(_directory, true);

    /// <param name="attempts">Kolikrát se každý krok zkusí.</param>
    private ProgramSwap Swap(int attempts = 1)
    {
        var delays = Enumerable.Repeat(TimeSpan.FromMilliseconds(1), attempts - 1).ToList();
        return new(_program)
        {
            Delays = delays,
            CleanUpDelays = delays,
            Move = (from, to) =>
            {
                if (_failures.Contains(_moves++)) throw new UnauthorizedAccessException();
                File.Move(from, to);
            },
        };
    }

    private static PreparedProgram Prepare(ProgramSwap swap, string content)
    {
        var path = swap.NewTemporaryPath();
        File.WriteAllText(path, content);
        return new(path, Encoding.UTF8.GetByteCount(content), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))));
    }

    /// <summary>Obsah složky: program, odložený program a všechno ostatní.</summary>
    private void Has(string? program, string? previous = null, params string[] others)
    {
        string? Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;
        Assert.Equal((program, previous), (Read(_program), Read(_program + ".old")));
        Assert.Equal(others.Order(), Directory.GetFiles(_directory).Where(path => path != _program && path != _program + ".old").Select(File.ReadAllText).Order());
    }

    [Fact]
    public async Task PutsTheNewProgramInPlace()
    {
        File.WriteAllText(_program, "stará");
        var swap = Swap();
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        Has("nová", "stará");
        Assert.Equal([swap.Previous], swap.Leftovers());
        Assert.True(await swap.CleanUpAsync());
        Has("nová");
    }

    [Fact]
    public async Task ReturnsTheOldProgram()
    {
        File.WriteAllText(_program, "stará");
        var swap = Swap();
        await Assert.ThrowsAsync<InvalidOperationException>(swap.RollBackAsync);
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        await swap.RollBackAsync();
        Has("stará");
        await Assert.ThrowsAsync<InvalidOperationException>(swap.RollBackAsync);
        Has("stará");
    }

    /// <summary>Antivirus novou verzi po spuštění odstranil.</summary>
    [Fact]
    public async Task ReturnsTheOldProgramEvenWhenTheNewOneVanished()
    {
        File.WriteAllText(_program, "stará");
        var swap = Swap();
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        File.Delete(_program);
        await swap.RollBackAsync();
        Has("stará");
    }

    /// <summary>Nová verze po náběhu starou uklidila. Vrácení pak nesmí smazat tu jedinou, která zbyla.</summary>
    [Fact]
    public async Task NeverRemovesTheOnlyProgram()
    {
        File.WriteAllText(_program, "stará");
        var swap = Swap();
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        Assert.True(await Swap().CleanUpAsync());
        Assert.Contains("zůstává nová", (await Assert.ThrowsAsync<UpdateException>(swap.RollBackAsync)).Message);
        Has("nová");
    }

    [Fact]
    public async Task InstallsWhereNothingWas()
    {
        var swap = Swap();
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        Has("nová");
        await swap.RollBackAsync();
        Has(null);
    }

    /// <summary>Kroky: 0 odložit starou, 1 dát na místo novou.</summary>
    [Theory, InlineData(0), InlineData(1)]
    public async Task AFailedReplacementChangesNothing(int step)
    {
        File.WriteAllText(_program, "stará");
        _failures.Add(step);
        var swap = Swap();
        var fresh = Prepare(swap, "nová");
        Assert.Contains("nic se nezměnilo", (await Assert.ThrowsAsync<UpdateException>(() => swap.ReplaceAsync(fresh))).Message);
        Has("stará", null, "nová");
        await Assert.ThrowsAsync<InvalidOperationException>(swap.RollBackAsync);
        // Podruhé už to vyjde.
        await swap.ReplaceAsync(fresh);
        Has("nová", "stará");
    }

    /// <summary>Nejde ani vrátit. Uživatel se musí dozvědět, kde program je.</summary>
    [Fact]
    public async Task SaysWhereTheOldProgramIs()
    {
        File.WriteAllText(_program, "stará");
        _failures.UnionWith([1, 2]);
        var swap = Swap();
        var error = await Assert.ThrowsAsync<UpdateException>(() => swap.ReplaceAsync(Prepare(swap, "nová")));
        Assert.Contains("přejmenuj RemoteApps.exe.old na RemoteApps.exe", error.Message);
        Has(null, "stará", "nová");
        // Jediný program, který zbyl, úklid nesmaže.
        Assert.False(await swap.CleanUpAsync());
        Has(null, "stará", "nová");
    }

    [Fact]
    public async Task AFailedInstallationLeavesNothingInPlace()
    {
        _failures.Add(0);
        var swap = Swap();
        var fresh = Prepare(swap, "nová");
        await Assert.ThrowsAsync<UpdateException>(() => swap.ReplaceAsync(fresh));
        Has(null, null, "nová");
        fresh.Discard();
        Has(null);
    }

    /// <summary>Kroky: 2 odložit novou, 3 vrátit starou. Pokaždé nějaký program na místě zůstane.</summary>
    [Theory, InlineData(2), InlineData(3)]
    public async Task AFailedReturnKeepsTheNewProgram(int step)
    {
        File.WriteAllText(_program, "stará");
        _failures.Add(step);
        var swap = Swap();
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        Assert.Contains("zůstává nová", (await Assert.ThrowsAsync<UpdateException>(swap.RollBackAsync)).Message);
        Has("nová", "stará");
        await swap.RollBackAsync();
        Has("stará");
    }

    [Fact]
    public async Task AReturnThatFailsCompletelySaysWhatToDo()
    {
        File.WriteAllText(_program, "stará");
        _failures.UnionWith([3, 4]);
        var swap = Swap();
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        Assert.Contains("přejmenuj", (await Assert.ThrowsAsync<UpdateException>(swap.RollBackAsync)).Message);
        Has(null, "stará", "nová");
    }

    /// <summary>Antivirus soubor drží jen chvíli.</summary>
    [Fact]
    public async Task TriesAgain()
    {
        File.WriteAllText(_program, "stará");
        _failures.UnionWith([0, 1, 3, 4]);
        var swap = Swap(attempts: 3);
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        Has("nová", "stará");
        Assert.Equal(6, _moves);
    }

    [Fact]
    public async Task ChecksTheContentAgain()
    {
        File.WriteAllText(_program, "stará");
        var swap = Swap();
        foreach (var changed in new[] { "novÁ", "nová a delší", "" })
        {
            var fresh = Prepare(swap, "nová");
            File.WriteAllText(fresh.Path, changed);
            Assert.Contains("změnil", (await Assert.ThrowsAsync<UpdateException>(() => swap.ReplaceAsync(fresh))).Message);
            Has("stará");
        }
        var missing = Prepare(swap, "nová");
        missing.Discard();
        Assert.Contains("antivirus", (await Assert.ThrowsAsync<UpdateException>(() => swap.ReplaceAsync(missing))).Message);
        Has("stará");
        Assert.Equal(0, _moves);
    }

    [Fact]
    public async Task ReplacesOnlyWithinItsFolder()
    {
        var elsewhere = Path.Combine(_directory, "jinde");
        Directory.CreateDirectory(elsewhere);
        await Assert.ThrowsAsync<ArgumentException>(() => Swap().ReplaceAsync(Prepare(new(Path.Combine(elsewhere, "RemoteApps.exe")), "nová")));
    }

    [Fact]
    public async Task ReplacesALeftoverFromLastTime()
    {
        File.WriteAllText(_program, "stará");
        File.WriteAllText(_program + ".old", "nejstarší");
        var swap = Swap();
        await swap.ReplaceAsync(Prepare(swap, "nová"));
        Has("nová", "stará");
    }

    [Fact]
    public async Task CleansOnlyItsOwnFiles()
    {
        File.WriteAllText(_program, "program");
        string[] foreign = ["RemoteApps.exe.tmp", "RemoteApps.exe.pokus.tmp", "RemoteApps.exe.older", "RemoteApps.old", "Jiny.exe.old",
            $"Jiny.exe.{Guid.NewGuid():N}.tmp", $"RemoteApps.exe.{Guid.NewGuid():D}.tmp", $"RemoteApps.exe.{Guid.NewGuid():N}.txt"];
        foreach (var name in foreign) File.WriteAllText(Path.Combine(_directory, name), name);
        var swap = Swap();
        Prepare(swap, "osiřelá");
        File.WriteAllText(swap.Previous, "stará");
        Assert.Equal(2, swap.Leftovers().Count);
        Assert.True(await swap.CleanUpAsync());
        Has("program", null, foreign);
        Assert.Empty(new ProgramSwap(Path.Combine(_directory, "neni", "RemoteApps.exe")).Leftovers());
    }

    [Fact]
    public async Task CopiesTheProgram()
    {
        var content = RandomNumberGenerator.GetBytes(700_000);
        var source = Path.Combine(_directory, "RemoteApps-Windows.exe");
        File.WriteAllBytes(source, content);
        var target = new ProgramSwap(Path.Combine(_directory, "Programs", "RemoteApps", "RemoteApps.exe"));
        var copy = await target.CopyAsync(source);
        Assert.Equal((content.Length, Convert.ToHexStringLower(SHA256.HashData(content))), (copy.Size, copy.Sha256));
        await target.ReplaceAsync(copy);
        Assert.Equal(content, File.ReadAllBytes(target.Program));
        Assert.Empty(target.Leftovers());
        Assert.Equal(content, File.ReadAllBytes(source));
    }

    [Fact]
    public async Task AFailedCopyLeavesNothing()
    {
        var swap = Swap();
        await Assert.ThrowsAsync<UpdateException>(() => swap.CopyAsync(Path.Combine(_directory, "neni.exe")));
        var source = Path.Combine(_directory, "zdroj.exe");
        File.WriteAllText(source, "zdroj");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => swap.CopyAsync(source, new(canceled: true)));
        Has(null, null, "zdroj");
        // Na místě složky je soubor.
        Assert.Contains("nepodařilo zapsat", (await Assert.ThrowsAsync<UpdateException>(() => new ProgramSwap(Path.Combine(source, "RemoteApps.exe")).CopyAsync(source))).Message);
    }

    [Fact]
    public void KnowsWhereItCanWrite()
    {
        Assert.True(Swap().CanWrite());
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.False(new ProgramSwap(Path.Combine(_directory, "neni", "RemoteApps.exe")).CanWrite());
    }
}
