using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Windows;
using RemoteApps.Kit;

namespace RemoteApps.Win.Platform;

/// <summary>Aplikace běží u přihlášeného uživatele jen jednou: dvě kopie by si navzájem přepisovaly připojení. Druhé spuštění předá
/// soubor té první rourou a skončí.</summary>
internal sealed class SingleInstance : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(6), SlowestMessage = TimeSpan.FromSeconds(3), SlowestAnswer = TimeSpan.FromSeconds(5);

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    /// <summary>Jméno je zvlášť pro každého uživatele i přihlášení: roury jsou společné pro celý počítač.</summary>
    private static string Name
    {
        get
        {
            using var user = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            return $"RemoteApps-{user.User}-{process.SessionId}";
        }
    }

    /// <param name="file">Soubor z parametrů, který se má otevřít.</param>
    /// <returns>Null, když už aplikace běží a o soubor se postará ona, nebo když neodpovídá a uživatel to ví.</returns>
    public static SingleInstance? Start(string? file)
    {
        var name = Name;
        var waiting = Stopwatch.StartNew();
        // Opakuje se: první kopie mohla rouru ještě neotevřít, nebo se zrovna ukončuje.
        do
        {
            if (TryAcquire(name) is { } mutex) return new(mutex);
            var outcome = TryHandOver(name, file);
            if (outcome == Handover.Done) return null;
            if (outcome == Handover.Unanswered) break;
            Thread.Sleep(100);
        }
        while (waiting.Elapsed < Patience);
        MessageBox.Show("RemoteApps už běží, ale neodpovídá. Možná ji někdo spustil jako správce.\n\nZavři ji, případně ji ukonči ve Správci úloh, a zkus to znovu.",
            "RemoteApps", MessageBoxButton.OK, MessageBoxImage.Warning);
        return null;
    }

    /// <summary>Počká, až uživatel běžící aplikaci zavře, a zabere její místo, aby se nespustila, dokud se mění nebo maže program.
    /// Násilím se neukončuje, mohla by mít otevřená připojení.</summary>
    /// <param name="waiting">Volá se, když aplikace běží a je potřeba o zavření požádat.</param>
    /// <exception cref="OperationCanceledException"/>
    public static async Task<SingleInstance> HoldAsync(Action waiting, CancellationToken cancellation)
    {
        for (; ; await Task.Delay(500, cancellation))
        {
            if (TryHold() is { } hold) return hold;
            waiting();
        }
    }

    private static SingleInstance? TryHold()
    {
        if (TryAcquire(Name) is not { } mutex) return null;
        if (!IsFirstVersionRunning()) return new(mutex);
        mutex.Dispose();
        return null;
    }

    /// <summary>Instalovat nebo odinstalovat smí jen jeden proces.</summary>
    /// <returns>Null, když to právě dělá jiný.</returns>
    public static IDisposable? TryHoldInstallation() => TryAcquire($"{Name}-install");

    /// <summary>Verze, která první poznala, že už běží. Starší se musí hledat mezi procesy.</summary>
    private static readonly ReleaseVersion FirstSingle = ReleaseVersion.Parse("20270101.1652")!;

    private static bool IsFirstVersionRunning()
    {
        using var own = Process.GetCurrentProcess();
        var isRunning = false;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    isRunning |= process.SessionId == own.SessionId && process.ProcessName.StartsWith("RemoteApps", StringComparison.OrdinalIgnoreCase)
                        && ReleaseVersion.Parse(process.MainModule?.FileVersionInfo.ProductVersion) is { } version && version.CompareTo(FirstSingle) < 0;
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException) { /* Proces mezitím skončil, nebo patří někomu jinému. */ }
            }
        }
        return isRunning;
    }

    private static Mutex? TryAcquire(string name)
    {
        try
        {
            var mutex = new Mutex(false, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true }, out var isFirst);
            if (isFirst) return mutex;
            mutex.Dispose();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException) { /* Kopie s jinými právy. */ }
        return null;
    }

    private enum Handover
    {
        Done,
        /// <summary>Zatím není komu předávat.</summary>
        NotYet,
        /// <summary>První kopie běží, ale stojí.</summary>
        Unanswered,
    }

    private static Handover TryHandOver(string name, string? file)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            pipe.Connect(500);
            // Do popředí smí okno vytáhnout jen program, který to právo má, a to je teď tenhle.
            if (Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var process)) Native.AllowSetForegroundWindow(process);
            using var limit = new CancellationTokenSource(SlowestAnswer);
            // Stranou: tohle vlákno tu stojí a na pokračování by nikdy nedošlo.
            Task.Run(() => OpenRequest.SendAsync(pipe, file, limit.Token)).GetAwaiter().GetResult();
            return Handover.Done;
        }
        catch (OperationCanceledException) { return Handover.Unanswered; }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException or InvalidOperationException) { return Handover.NotYet; }
    }

    /// <summary>Začne přijímat další spuštění.</summary>
    /// <param name="received">Volá se z vlákna, které tuhle metodu zavolalo.</param>
    public async void Listen(Action<string?> received)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
                await pipe.WaitForConnectionAsync(_stop.Token);
                await OpenRequest.ReceiveAsync(pipe, received, SlowestMessage, _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                // Rouru drží jiný program, nebo odesílatel nedopsal. Bez čekání by se to zkoušelo pořád dokola.
                await Task.Delay(1000);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _mutex.Dispose();
    }
}
