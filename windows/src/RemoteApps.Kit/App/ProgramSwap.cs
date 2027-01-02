using System.Security.Cryptography;

namespace RemoteApps.Kit;

/// <summary>Nový program pod dočasným jménem vedle toho, který má nahradit. Vzniká stažením (<see cref="UpdateDownload"/>)
/// nebo kopií (<see cref="ProgramSwap.CopyAsync"/>).</summary>
/// <param name="Path">Celá cesta k dočasnému souboru.</param>
/// <param name="Size">Velikost, kterou soubor musí mít ještě těsně před výměnou.</param>
/// <param name="Sha256">Otisk malými hexadecimálními číslicemi, platí pro něj totéž.</param>
public sealed record PreparedProgram(string Path, long Size, string Sha256)
{
    /// <summary>Smaže soubor, když se výměna nekoná. Co smazat nejde, uklidí později <see cref="ProgramSwap.CleanUpAsync"/>.</summary>
    public void Discard() => ProgramSwap.TryDelete(Path);
}

/// <summary>
/// Vymění program za nový ve stejné složce. Běžící program Windows přepsat nedovolí, ale přejmenovat ano: `X.exe` se odloží jako
/// `X.exe.old` a na jeho místo se přejmenuje nový. Po každém neúspěchu zůstane na místě program, který tam byl předtím.
///
/// Instalace: <see cref="CopyAsync"/>, <see cref="ReplaceAsync"/>, zápis zástupců a registru, při jejich neúspěchu <see cref="RollBackAsync"/>,
/// jinak <see cref="CleanUpAsync"/>. Aktualizace: <see cref="UpdateDownload"/>, <see cref="ReplaceAsync"/>, spuštění nové verze, a když
/// nenaběhne, <see cref="RollBackAsync"/>. Nová verze po náběhu zavolá <see cref="CleanUpAsync"/>.
///
/// Instance si pamatuje, co vyměnila, takže se vrací stejnou, kterou se vyměňovalo. Není pro víc vláken najednou.
/// </summary>
/// <param name="program">Cesta k programu, který se má vyměnit. Nemusí existovat, pak jde o první instalaci.</param>
public sealed class ProgramSwap(string program)
{
    private const string TemporaryEnding = ".tmp";

    /// <summary>Jak dlouho čekat, než soubor pustí antivirus. Dohromady asi 6 sekund.</summary>
    internal IReadOnlyList<TimeSpan> Delays { get; init; } = [.. new[] { 100, 200, 400, 800, 1500, 3000 }.Select(milliseconds => TimeSpan.FromMilliseconds(milliseconds))];
    /// <summary>Stará verze se po aktualizaci ještě chvíli odpojuje a do té doby smazat nejde.</summary>
    internal IReadOnlyList<TimeSpan> CleanUpDelays { get; init; } = [.. Enumerable.Repeat(TimeSpan.FromSeconds(1), 60)];
    /// <summary>Jen testy tu předstírají selhání.</summary>
    internal Action<string, string> Move { get; init; } = File.Move;

    /// <summary>Null, dokud se nic nevyměnilo. Jinak jestli tu předtím nějaký program byl.</summary>
    private bool? _hadPrevious;

    public string Program { get; } = Path.GetFullPath(program);
    /// <summary>Odložená původní verze.</summary>
    public string Previous => Program + ".old";
    private string Folder => Path.GetDirectoryName(Program)!;

    /// <summary>Jestli jde do složky programu zapisovat. Když ne, aktualizaci nemá smysl stahovat. Složka musí existovat.</summary>
    public bool CanWrite()
    {
        try
        {
            using (new FileStream(NewTemporaryPath(), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Jméno pro nový soubor ve složce programu: `X.exe.[32 číslic].tmp`. Podle něj ho pozná <see cref="Leftovers"/>.</summary>
    public string NewTemporaryPath() => $"{Program}.{Guid.NewGuid():N}{TemporaryEnding}";

    /// <summary>Zkopíruje program do složky <see cref="Program"/> pod dočasným jménem, složku případně založí. Kopíruje jen obsah,
    /// takže kopie nemá značku souboru z internetu.</summary>
    /// <param name="source">Smí to být i právě běžící program.</param>
    /// <exception cref="UpdateException">Nic po sobě nenechá, kromě prázdné složky.</exception>
    public async Task<PreparedProgram> CopyAsync(string source, CancellationToken cancellation = default)
    {
        var copy = NewTemporaryPath();
        try
        {
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, useAsync: true);
            Directory.CreateDirectory(Folder);
            RequireSpace(input.Length);
            await using var output = Create(copy);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[256 * 1024];
            long size = 0;
            while (await input.ReadAsync(buffer, cancellation).ConfigureAwait(false) is > 0 and var count)
            {
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                size += count;
            }
            output.Flush(flushToDisk: true);
            return new(copy, size, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch (Exception error)
        {
            TryDelete(copy);
            if (error is IOException or UnauthorizedAccessException) throw Unwritable(error);
            throw;
        }
    }

    /// <summary>Znovu ověří nový soubor a dá ho na místo programu. Původní zůstane jako <see cref="Previous"/>.</summary>
    /// <exception cref="UpdateException">Na místě je dál původní program. Nový soubor zůstal, aby šla výměna zopakovat; když už ji nechceš,
    /// zavolej <see cref="PreparedProgram.Discard"/>. Soubor s jiným obsahem se smaže hned.</exception>
    public async Task ReplaceAsync(PreparedProgram fresh)
    {
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(fresh.Path)), Folder, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Nový program musí být ve stejné složce.", nameof(fresh));
        const string failure = "Novou verzi se nepodařilo dát na místo, nic se nezměnilo. Možná ji právě kontroluje antivirus, zkus to za chvíli znovu.";

        // Otevřený zůstane až do konce výměny: přejmenovat ho jde, ale přepsat ne.
        FileStream? opened = null;
        await RetryAsync(() => opened = new(fresh.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, useAsync: true), failure).ConfigureAwait(false);
        await using var held = opened!;
        if (!await IsIntactAsync(held, fresh).ConfigureAwait(false))
        {
            held.Close();
            fresh.Discard();
            throw new UpdateException("Nový soubor se mezitím změnil, proto se nepoužil. Zkus to znovu.");
        }

        var hadPrevious = File.Exists(Program);
        if (hadPrevious)
        {
            // Z minulé výměny. Smazat nejde, když ta verze ještě běží, přejmenovat ano.
            if (File.Exists(Previous) && !TryDelete(Previous)) await MoveAsync(Previous, NewTemporaryPath(), failure).ConfigureAwait(false);
            await MoveAsync(Program, Previous, failure).ConfigureAwait(false);
        }
        try { await MoveAsync(fresh.Path, Program, failure).ConfigureAwait(false); }
        catch (UpdateException) when (hadPrevious)
        {
            await MoveAsync(Previous, Program, Stranded).ConfigureAwait(false);
            throw;
        }
        _hadPrevious = hadPrevious;
    }

    /// <summary>Vrátí stav před <see cref="ReplaceAsync"/>: původní verzi na místo, po první instalaci nový program smaže.
    /// Jde to i když nový program zmizel (antivirus) nebo ještě běží.</summary>
    /// <exception cref="UpdateException">Původní verzi se vrátit nepodařilo. Na místě pak je nová, nebo věta řekne, co přejmenovat.</exception>
    /// <exception cref="InvalidOperationException">Tahle instance nic nevyměnila.</exception>
    public async Task RollBackAsync()
    {
        if (_hadPrevious is not { } hadPrevious) throw new InvalidOperationException("Není co vracet.");
        // Nová verze po náběhu starou smaže. Bez ní se ta nová nesmí odklidit, nezbylo by nic.
        if (hadPrevious && !File.Exists(Previous)) throw new UpdateException("Původní verze už ve složce není, zůstává nová.");
        var failed = NewTemporaryPath();
        var isAside = File.Exists(Program);
        if (isAside) await MoveAsync(Program, failed, "Původní verzi se nepodařilo vrátit, zůstává nová.").ConfigureAwait(false);
        if (hadPrevious)
        {
            try { await MoveAsync(Previous, Program, Stranded).ConfigureAwait(false); }
            catch (UpdateException) when (isAside)
            {
                await MoveAsync(failed, Program, Stranded).ConfigureAwait(false);
                throw new UpdateException("Původní verzi se nepodařilo vrátit, zůstává nová.");
            }
        }
        TryDelete(failed);
        _hadPrevious = null;
    }

    /// <summary>Odložená verze a dočasné soubory téhle třídy, které teď leží ve složce. Cizích souborů si nevšímá.</summary>
    public IReadOnlyList<string> Leftovers()
    {
        try { return [.. Directory.EnumerateFiles(Folder).Where(IsOurs)]; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Smaže <see cref="Leftovers"/>. Nech to běžet na pozadí, na konec staré verze čeká až minutu. Volej, jen když se
    /// zrovna nic nestahuje a žádný <see cref="PreparedProgram"/> nečeká na výměnu, smazal by se také. Co vznikne až potom, nechá být.</summary>
    /// <returns>True, když nic nezbylo. Jinak se to povede při příštím spuštění.</returns>
    public async Task<bool> CleanUpAsync(CancellationToken cancellation = default)
    {
        var leftovers = Leftovers();
        for (var attempt = 0; ; attempt++)
        {
            // Bez programu na místě je odložená verze jediná, která zbyla.
            if (!File.Exists(Program)) return false;
            leftovers = [.. leftovers.Where(path => !TryDelete(path))];
            if (leftovers.Count == 0) return true;
            if (attempt == CleanUpDelays.Count) return false;
            await Task.Delay(CleanUpDelays[attempt], cancellation).ConfigureAwait(false);
        }
    }

    private bool IsOurs(string path)
    {
        var (name, program) = (Path.GetFileName(path), Path.GetFileName(Program));
        if (!name.StartsWith(program, StringComparison.OrdinalIgnoreCase)) return false;
        var ending = name[program.Length..];
        return ending.Equals(".old", StringComparison.OrdinalIgnoreCase)
            || ending.Length == 1 + 32 + TemporaryEnding.Length && ending[0] == '.' && ending.EndsWith(TemporaryEnding, StringComparison.Ordinal)
                && Guid.TryParseExact(ending.AsSpan(1, 32), "N", out _);
    }

    /// <summary>Nový soubor pro zápis, do kterého nikdo jiný nezapisuje.</summary>
    internal static FileStream Create(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, useAsync: true);

    /// <exception cref="UpdateException">Na disku není dost místa.</exception>
    internal void RequireSpace(long size)
    {
        long free;
        try { free = new DriveInfo(Folder).AvailableFreeSpace; }
        // Síťová složka volné místo neřekne. Zaplněný disk se pozná při zápisu.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return; }
        if (free < size) throw NoSpace(size);
    }

    internal UpdateException Unwritable(Exception error) => error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) or 28
        ? NoSpace() : new($"Do složky {Folder} se nepodařilo zapsat novou verzi. Zkontroluj, že do ní smíš ukládat a že ji neblokuje antivirus.");

    private static UpdateException NoSpace(long size = 0) =>
        new(size == 0 ? "Na disku není dost místa." : $"Na disku není dost místa, nová verze potřebuje {Math.Ceiling(size / 1e6):0} MB.");

    internal static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<bool> IsIntactAsync(FileStream file, PreparedProgram expected)
    {
        try { return file.Length == expected.Size && Convert.ToHexStringLower(await SHA256.HashDataAsync(file).ConfigureAwait(false)) == expected.Sha256; }
        // Co nejde přečíst, nejde ani ověřit.
        catch (IOException) { return false; }
    }

    private string Stranded => $"Původní verzi se nepodařilo vrátit na místo. Ve složce {Folder} přejmenuj {Path.GetFileName(Previous)} na {Path.GetFileName(Program)}.";

    private Task MoveAsync(string from, string to, string failure) => RetryAsync(() => Move(from, to), failure);

    private async Task RetryAsync(Action action, string failure)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (FileNotFoundException) { throw new UpdateException($"{failure} Soubor ze složky zmizel, nejspíš ho odstranil antivirus."); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == Delays.Count) throw new UpdateException(failure);
            }
            await Task.Delay(Delays[attempt]).ConfigureAwait(false);
        }
    }
}
