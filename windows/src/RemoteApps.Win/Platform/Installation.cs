using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>
/// Instalace do účtu uživatele, bez práv správce: program ve vlastní složce, zástupce a zápis v seznamu aplikací Windows. Data jsou
/// jinde (<see cref="Library.DefaultDirectory"/>) a instalace na ně nesahá. Volá se z vlákna rozhraní.
/// </summary>
internal static class Installation
{
    private const string Name = "RemoteApps", EntryKey = $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{Name}";

    private static string Folder { get; } = Path.Combine(FolderOf(Environment.SpecialFolder.LocalApplicationData), "Programs", Name);
    /// <summary>Kde je nainstalovaný program, i když tam zatím není.</summary>
    public static string Program { get; } = Path.Combine(Folder, $"{Name}.exe");

    /// <summary>Běží nainstalovaná kopie. Zjišťuje se jednou, protože aktualizace program během běhu vymění.</summary>
    public static bool IsInstalled { get; } = IsSame(Environment.ProcessPath, Program);
    /// <summary>Cesta k běžícímu programu. Mohl se spustit i přes krátké jméno 8.3, zapisovat se má vždycky stejná.</summary>
    public static string Own { get; } = IsInstalled ? Program : Environment.ProcessPath!;

    /// <summary>Null, když nainstalovaný program není nebo je poškozený.</summary>
    public static ReleaseVersion? InstalledVersion
    {
        get
        {
            try { return ReleaseVersion.Parse(FileVersionInfo.GetVersionInfo(Program).ProductVersion); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <inheritdoc cref="InstallChoice.Of"/>
    public static InstallOffer Offer(bool isDeclined, bool isRequested) =>
        InstallChoice.Of(ReleaseVersion.Parse(App.Version), IsInstalled, InstalledVersion, isDeclined, isRequested);

    /// <summary>Uživatel už aplikaci používal a připojení mu zůstanou.</summary>
    public static bool HasData => Directory.Exists(Path.Combine(Library.DefaultDirectory, "Profiles"));

    private static string FolderOf(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    private static string StartMenu => Path.Combine(FolderOf(Environment.SpecialFolder.Programs), $"{Name}.lnk");
    private static string Desktop => Path.Combine(FolderOf(Environment.SpecialFolder.DesktopDirectory), $"{Name}.lnk");

    // Instalace

    private static Task? _replacement;

    /// <summary>Konec procesu. Uprostřed výměny by ve složce nezbyl žádný program.</summary>
    public static void End()
    {
        if (_replacement is { } replacement) Task.WaitAny([replacement], TimeSpan.FromSeconds(15));
    }

    /// <summary>Uživatel spustil tenhle soubor jako správce. Aplikace z něj spuštěná by ta práva zdědila: nedorozuměla by se s běžně
    /// spuštěnou a nešlo by do ní nic přetáhnout.</summary>
    public static bool IsElevated { get; } = ReadElevation();

    private static unsafe bool ReadElevation()
    {
        using var user = WindowsIdentity.GetCurrent();
        uint kind;
        // Ne jen „má práva správce“: s vypnutým Řízením uživatelských účtů je mají všechny programy a jinak spustit nejdou.
        return Native.GetTokenInformation(user.AccessToken, Native.TokenElevationType, &kind, sizeof(uint), out _) && kind == Native.TokenElevationTypeFull;
    }

    /// <summary>Nainstaluje běžící program, nebo jím nahradí starší, a spustí nainstalovanou kopii, pokud není <see cref="IsElevated"/>.</summary>
    /// <param name="file">Soubor s připojeními, který má nainstalovaná kopie otevřít.</param>
    /// <param name="closed">Počká, až uživatel zavře běžící aplikaci, a nedovolí jí se znovu spustit.</param>
    /// <returns>Co se vedle samotné instalace nepovedlo, nebo null.</returns>
    /// <exception cref="UpdateException">Nic se nenainstalovalo a původní verze zůstala.</exception>
    /// <exception cref="OperationCanceledException"/>
    public static async Task<string?> InstallAsync(bool onDesktop, bool opensFiles, string? file, Func<Task<SingleInstance>> closed, CancellationToken cancellation)
    {
        var swap = new ProgramSwap(Program);
        try
        {
            // O zavření požádat hned, ne až po kopírování.
            (await closed()).Dispose();
            var copy = await Task.Run(() => swap.CopyAsync(Environment.ProcessPath!, cancellation), cancellation);
            try
            {
                using var hold = await closed();
                // Než uživatel aplikaci zavřel, mohla se sama aktualizovat.
                if (ReleaseVersion.Parse(App.Version)?.CompareTo(InstalledVersion) < 0) throw new UpdateException("Mezitím se nainstalovala novější verze.");
                _replacement = Task.Run(() => swap.ReplaceAsync(copy), CancellationToken.None);
                await _replacement;
                try
                {
                    WriteShortcut(StartMenu);
                    WriteEntry();
                    if (!IsElevated) Start(Program, file is null ? [] : [file]);
                }
                catch (Exception error) when (IsExpected(error))
                {
                    await UndoAsync(swap);
                    throw new UpdateException($"{Reason(error)} Všechno je zpátky, jak to bylo.");
                }
            }
            finally { copy.Discard(); }
        }
        catch (Exception error)
        {
            RemoveEmptyFolder();
            if (IsExpected(error) && error is not UpdateException) throw new UpdateException(Reason(error));
            throw;
        }

        List<string> problems = [];
        if (onDesktop) Try(() => WriteShortcut(Desktop));
        if (opensFiles) Try(() => FileAssociation.Register(Program));
        // Co ještě drží antivirus, uklidí příští instalace nebo aktualizace.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await swap.CleanUpAsync(limit.Token); }
        catch (OperationCanceledException) { }
        return problems.Count == 0 ? null : string.Join("\n", problems);

        void Try(Action work)
        {
            try { work(); }
            catch (Exception error) when (IsExpected(error)) { problems.Add(Reason(error)); }
        }
    }

    private static async Task UndoAsync(ProgramSwap swap)
    {
        await Task.Run(swap.RollBackAsync);
        try
        {
            // Po starší verzi zápis s jejím číslem, po první instalaci nic.
            if (File.Exists(Program)) WriteEntry();
            else
            {
                File.Delete(StartMenu);
                Registry.CurrentUser.DeleteSubKeyTree(EntryKey, throwOnMissingSubKey: false);
            }
        }
        catch (Exception error) when (IsExpected(error)) { /* Důležitější je chyba, kvůli které se instalace vrací. */ }
    }

    private static void WriteShortcut(string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        try
        {
            Directory.CreateDirectory(folder);
            Shortcut.Write(path, Program, "Vzdálený přístup k Macu, Windows a SSH");
        }
        // Třeba plocha přesměrovaná do složky, která zrovna není dostupná.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new UpdateException($"Do složky {folder} nejde uložit zástupce."); }
    }

    /// <summary>Zapíše nainstalovaný program do seznamu aplikací Windows, po aktualizaci s novou verzí.</summary>
    /// <exception cref="IOException"/>
    /// <exception cref="UnauthorizedAccessException"/>
    /// <exception cref="SecurityException"/>
    public static void WriteEntry()
    {
        using var key = Registry.CurrentUser.CreateSubKey(EntryKey);
        key.SetValue("DisplayName", Name);
        key.SetValue("DisplayVersion", InstalledVersion?.ToString() ?? "");
        key.SetValue("Publisher", "ElvisEK");
        key.SetValue("DisplayIcon", Program);
        key.SetValue("InstallLocation", Folder);
        key.SetValue("UninstallString", $"\"{Program}\" {string.Join(' ', new LaunchArguments(LaunchKind.Uninstall).ToArguments())}");
        key.SetValue("EstimatedSize", (int)(new FileInfo(Program).Length / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("URLInfoAbout", "https://github.com/elvisek2020/app-remote-connect");
    }

    /// <exception cref="UpdateException">Windows program nespustily.</exception>
    public static void Start(string program, IEnumerable<string> arguments) => Launch(program, arguments).Dispose();

    /// <inheritdoc cref="Start"/>
    public static Process Launch(string program, IEnumerable<string> arguments)
    {
        try
        {
            return Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program) })!;
        }
        catch (Win32Exception error)
        {
            throw new UpdateException(error.NativeErrorCode switch
            {
                // ERROR_ACCESS_DISABLED_BY_POLICY a ERROR_SYSTEM_INTEGRITY_*
                1260 or >= 4550 and <= 4560 => "Spustit program z téhle složky zakazuje správa počítače nebo ochrana Windows.",
                // ERROR_VIRUS_INFECTED a ERROR_VIRUS_DELETED
                225 or 226 => "Spuštění zablokoval antivirus.",
                _ => $"Windows program nespustily: {error.Message}",
            });
        }
    }

    // Odinstalace

    /// <summary>Odinstalace má co odebrat.</summary>
    public static bool IsPresent
    {
        get
        {
            try { return File.Exists(Program) || OwnsEntry(); }
            catch (Exception error) when (IsExpected(error)) { return false; }
        }
    }

    /// <summary>Odebere program, zástupce a zápisy ve Windows. Běžící program se smazat nedá: jen se přejmenuje a smaže ho
    /// <see cref="FinishRemoval"/>.</summary>
    /// <returns>Jméno odloženého programu ve složce, nebo null, když žádný nezbyl.</returns>
    /// <exception cref="UpdateException">Program zůstal na místě, takže odinstalace jde zopakovat.</exception>
    public static async Task<string?> RemoveAsync()
    {
        try
        {
            // Dokud program existuje, dá se porovnat i přes krátká jména.
            string[] shortcuts = [.. new[] { StartMenu, Desktop }.Where(LeadsHere)];
            var swap = new ProgramSwap(Program);
            string? aside = null;
            if (File.Exists(Program))
            {
                if (IsInstalled) LoadWholeProgram();
                aside = swap.NewTemporaryPath();
                await MoveAsync(Program, aside);
            }
            try
            {
                foreach (var shortcut in shortcuts) File.Delete(shortcut);
                if (FileAssociation.Of(Program) == FileAssociation.State.On) FileAssociation.Remove();
                if (OwnsEntry()) Registry.CurrentUser.DeleteSubKeyTree(EntryKey, throwOnMissingSubKey: false);
            }
            catch (Exception error) when (IsExpected(error) && aside is not null)
            {
                await MoveAsync(aside, Program);
                throw;
            }
            foreach (var leftover in swap.Leftovers()) ProgramSwap.TryDelete(leftover);
            RemoveEmptyFolder();
            return aside is not null && File.Exists(aside) ? Path.GetFileName(aside) : null;
        }
        catch (Exception error) when (IsExpected(error)) { throw new UpdateException(Reason(error)); }
    }

    /// <summary>Spustí příkazový řádek Windows, který smaže odložený program, jakmile tenhle proces skončí. Volá se těsně před koncem.</summary>
    /// <param name="aside">Jméno z <see cref="RemoveAsync"/>, jsou v něm jen písmena, číslice a tečky.</param>
    public static void FinishRemoval(string aside)
    {
        // Cesta se jménem uživatele v příkazu být nesmí, znaky jako & nebo % by v ní něco znamenaly. Proto se předá jen jako
        // pracovní složka a příkaz zná pouze jména, která si aplikace vymyslela sama. Je to až nadřazená složka, protože pracovní
        // smazat nejde. Složka programu se smaže, jen když je prázdná.
        var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        var file = $@"{Name}\{aside}";
        var command = $"(for /l %i in (1,1,60) do (if exist {file} (del /f /q {file} & if exist {file} \"{ping}\" -n 2 127.0.0.1))) & rd {Name}";
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /s /v:off /c \"{command}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(Folder),
            });
        }
        // Zákaz příkazového řádku: program už nikde není vidět a soubor uklidí příští instalace.
        catch (Win32Exception) { }
    }

    /// <summary>Smaže připojení, hesla, SSH klíče i nastavení. Po neúspěchu jde zopakovat.</summary>
    /// <exception cref="UpdateException"/>
    public static async Task RemoveDataAsync()
    {
        try
        {
            RemovePasswords();
            await RetryAsync(() => { if (Directory.Exists(Library.DefaultDirectory)) Directory.Delete(Library.DefaultDirectory, recursive: true); });
        }
        catch (Exception error) when (IsExpected(error) || error is Win32Exception)
        {
            throw new UpdateException($"Data se nepodařilo smazat všechna, něco z nich zůstalo ve složce {Library.DefaultDirectory} nebo ve Správci přihlašovacích údajů. {Reason(error)}");
        }
    }

    /// <summary>Podle jména, ne podle seznamu připojení: smazat se má i heslo, ke kterému už soubor s připojením chybí.</summary>
    private static unsafe void RemovePasswords()
    {
        uint count;
        Native.Credential** found;
        if (!Native.CredEnumerate($"{Name}/*", 0, &count, &found))
        {
            if (Marshal.GetLastPInvokeError() is not Native.ErrorNotFound and var error) throw new Win32Exception(error);
            return;
        }
        try
        {
            for (var index = 0; index < count; index++)
            {
                var credential = found[index];
                if (credential->Type == Native.CredentialTypeGeneric && !Native.CredDelete(new(credential->TargetName), credential->Type, 0)
                    && Marshal.GetLastPInvokeError() is not Native.ErrorNotFound and var error) throw new Win32Exception(error);
            }
        }
        finally { Native.CredFree(found); }
    }

    private static bool LeadsHere(string shortcut)
    {
        // Zástupce, který nejde přečíst, není od nás.
        try { return File.Exists(shortcut) && IsSame(Shortcut.Target(shortcut), Program); }
        catch (Exception error) when (IsExpected(error)) { return false; }
    }

    private static bool OwnsEntry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(EntryKey);
        return string.Equals(key?.GetValue("InstallLocation") as string, Folder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Jen prázdnou. Cokoli cizího ve složce zůstane i s ní.</summary>
    private static void RemoveEmptyFolder()
    {
        try { Directory.Delete(Folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // Společné

    /// <summary>Načte všechny součásti programu do paměti. Jinak si je .NET čte až při prvním použití ze souboru, který už po
    /// přejmenování není na svém místě, nebo je v něm jiná verze. Volá se před každou výměnou běžícího programu.</summary>
    public static void LoadWholeProgram()
    {
        HashSet<string> known = [];
        Queue<Assembly> waiting = new([Assembly.GetExecutingAssembly()]);
        while (waiting.TryDequeue(out var assembly))
        {
            foreach (var name in assembly.GetReferencedAssemblies())
            {
                if (!known.Add(name.Name!)) continue;
                try { waiting.Enqueue(Assembly.Load(name)); }
                // Některé součásti odkazují na jiné, které v programu nejsou, protože je nepotřebuje.
                catch (Exception error) when (error is IOException or BadImageFormatException) { }
            }
            // Texty chyb v jazyce Windows jsou ve vlastních souborech.
            for (var culture = CultureInfo.CurrentUICulture; culture != CultureInfo.InvariantCulture; culture = culture.Parent)
            {
                try { assembly.GetSatelliteAssembly(culture); }
                catch (Exception error) when (error is IOException or BadImageFormatException) { }
            }
        }
    }

    /// <summary>Jestli dvě cesty vedou k témuž souboru, i přes krátká jména 8.3, přesměrovanou složku nebo odkaz.</summary>
    private static bool IsSame(string? first, string second) => first is not null
        && (string.Equals(first, second, StringComparison.OrdinalIgnoreCase) || RealPath(first) is { } real && string.Equals(real, RealPath(second), StringComparison.OrdinalIgnoreCase));

    private static unsafe string? RealPath(string path)
    {
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new char[32 * 1024];
            fixed (char* text = buffer)
            {
                var length = Native.GetFinalPathNameByHandle(file, text, (uint)buffer.Length, 0);
                return length == 0 || length >= buffer.Length ? null : new(text, 0, (int)length);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static Task MoveAsync(string from, string to) => RetryAsync(() => File.Move(from, to));

    /// <summary>Soubor může chvíli držet antivirus nebo dobíhající proces prohlížeče.</summary>
    private static async Task RetryAsync(Action work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                work();
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 10) { await Task.Delay(500); }
        }
    }

    private static bool IsExpected(Exception error) => error is IOException or UnauthorizedAccessException or SecurityException or UpdateException;

    /// <summary>Texty od .NET jsou anglicky, proto jen tam, kde nic lepšího není.</summary>
    private static string Reason(Exception error) => error switch
    {
        UpdateException => error.Message,
        UnauthorizedAccessException or SecurityException => "Windows to nedovolily, možná to zakazuje správa počítače nebo antivirus.",
        // ERROR_DISK_FULL a ERROR_HANDLE_DISK_FULL
        { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) } => "Na disku není dost místa.",
        { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => "Soubor právě používá jiný program. Zkus to za chvíli.",
        _ => error.Message,
    };
}
