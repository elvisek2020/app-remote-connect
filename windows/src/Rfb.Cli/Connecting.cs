using System.Diagnostics;
using Rfb.Core.Desktop;
using Rfb.Core.Session;

namespace Rfb.Cli;

/// <summary>Příkazy, které se připojují k Macu.</summary>
internal static class Connecting
{
    /// <summary>Kdy nastal který krok připojení.</summary>
    private sealed class Timeline : IProgress<ConnectionPhase>
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly Dictionary<ConnectionPhase, double> _times = [];

        public void Report(ConnectionPhase value) => _times[value] = _watch.Elapsed.TotalMilliseconds;
        public double Now => _watch.Elapsed.TotalMilliseconds;
        public double Reaching => _times[ConnectionPhase.Negotiating] - _times[ConnectionPhase.ReachingHost];
        public double LoggingIn => _times[ConnectionPhase.PreparingDisplays] - _times[ConnectionPhase.Authenticating];
        public double FirstPicture(double ready) => ready - _times[ConnectionPhase.PreparingDisplays];
        /// <summary>Bez čekání na uživatele u hesla.</summary>
        public double Whole(double ready) => Reaching + ready - _times[ConnectionPhase.Authenticating];
    }

    private static string? _password;

    /// <summary>Heslo zkouší jen jednou, aby opakované špatné přihlášení účet nezamklo.</summary>
    private static CredentialProvider Ask(string user) => (request, _) =>
    {
        if (request.PreviousFailure is { } failure)
        {
            Console.Error.WriteLine(failure);
            return ValueTask.FromResult<Credentials?>(null);
        }
        _password ??= Environment.GetEnvironmentVariable("RFB_PASSWORD") ?? ReadPassword($"Heslo pro {user} na {request.Server}: ");
        return ValueTask.FromResult<Credentials?>(new(user, _password));
    };

    private static string ReadPassword(string prompt)
    {
        if (Console.IsInputRedirected) throw new UsageException("Heslo není odkud přečíst. Spusť program v terminálu, nebo nastav RFB_PASSWORD.");
        Console.Error.Write(prompt);
        var password = "";
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace) password = password.Length > 0 ? password[..^1] : password;
            else if (!char.IsControl(key.KeyChar)) password += key.KeyChar;
        }
        Console.Error.WriteLine();
        return password;
    }

    private static async Task<(IDesktopSession Session, Timeline Times, double Ready)> OpenAsync(Arguments arguments, CancellationToken cancellation)
    {
        var (server, user) = (arguments.Server, arguments.Text("user"));
        var times = new Timeline();
        var session = await MacSession.ConnectAsync(token => TcpConnector.ConnectAsync(server, token), server, new() { WantsClipboard = false },
            Ask(user), times, new() { StartsInFullQuality = arguments.Has("full") }, cancellation);
        return (session, times, times.Now);
    }

    public static async Task<int> ShotAsync(Arguments arguments, CancellationToken cancellation)
    {
        var output = Path.GetFullPath(arguments.Text("out", "mac.png"));
        var seconds = arguments.Number("seconds", 2);
        var (session, times, ready) = await OpenAsync(arguments, cancellation);
        await using (session)
        {
            var updates = 0;
            session.PictureChanged += _ => Interlocked.Increment(ref updates);
            session.Notice += notice => Console.WriteLine($"Sdělení:       {notice.Kind} {notice.Text}");
            Console.WriteLine($"Mac:           {session.Info.RemoteName}, {session.Info.SecurityDescription}");
            foreach (var display in session.Layout.AllDisplays)
                Console.WriteLine($"{display.Name}:     {display.Frame.Width} × {display.Frame.Height} na {display.Frame.X}, {display.Frame.Y}, měřítko {display.Scale}{(display.IsMain ? ", hlavní" : "")}");
            Console.WriteLine($"Spojení:       {times.Reaching:F0} ms");
            Console.WriteLine($"Přihlášení:    {times.LoggingIn:F0} ms");
            Console.WriteLine($"První obraz:   {times.FirstPicture(ready):F0} ms po přihlášení");
            await Task.WhenAny(session.Completion, Task.Delay(TimeSpan.FromSeconds(seconds), cancellation));
            cancellation.ThrowIfCancellationRequested();
            Console.WriteLine($"Změny obrazu:  {updates} za {seconds} s");

            byte[] png = [];
            var watch = Stopwatch.StartNew();
            session.ReadPicture((pixels, stride, size) => png = Png.Encode(pixels, stride, size));
            await File.WriteAllBytesAsync(output, png, cancellation);
            Console.WriteLine($"Uloženo:       {output} ({session.Layout.Size.Width} × {session.Layout.Size.Height}, {png.Length / 1024} kB, {watch.ElapsedMilliseconds} ms)");
            if (!session.Completion.IsCompleted) return 0;
            var end = await session.Completion;
            Console.Error.WriteLine($"Relace mezitím skončila: {end.Kind} {end.Detail}");
            return 1;
        }
    }

    public static async Task<int> LoginsAsync(Arguments arguments, CancellationToken cancellation)
    {
        var count = Math.Max(1, (int)arguments.Number("count", 10));
        List<double> reaching = [], logins = [], pictures = [], whole = [];
        for (var index = 0; index < count; index++)
        {
            var (session, times, ready) = await OpenAsync(arguments, cancellation);
            await session.DisposeAsync();
            reaching.Add(times.Reaching);
            logins.Add(times.LoggingIn);
            pictures.Add(times.FirstPicture(ready));
            whole.Add(times.Whole(ready));
        }
        Console.WriteLine($"Přihlášení:    {count} z {count} v pořádku");
        foreach (var (name, values) in new[] { ("Spojení", reaching), ("Přihlášení", logins), ("První obraz", pictures), ("Celkem", whole) })
        {
            values.Sort();
            Console.WriteLine($"{name + ":",-14} medián {values[count / 2],7:F1} ms   maximum {values[^1],7:F1} ms");
        }
        return 0;
    }
}
