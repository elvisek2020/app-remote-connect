using System.Globalization;
using System.Text;
using Rfb.Cli;
using Rfb.Core.Desktop;

const string Usage = """
    rfb-cli: zkoušení jádra pro Sdílení obrazovky

      shot <počítač[:port]> --user JMÉNO [--out soubor.png] [--seconds N] [--full]
          Připojí se, N sekund (výchozí 2) sleduje změny a uloží obraz. S --full bezeztrátově.
      logins <počítač[:port]> --user JMÉNO [--count N]
          N přihlášení za sebou (výchozí 10); vypíše medián a maximum.
      bench
          Rychlost dekódování umělých snímků 5K.
      fuzz [--minutes N] [--seed N]
          Poškozené zprávy od Macu proti parseru, dekodéru, přihlášení a relaci.

    Heslo se čte z klávesnice nebo z proměnné RFB_PASSWORD, nikdy z příkazové řádky.
    """;

Console.OutputEncoding = Encoding.UTF8;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("cs-CZ");
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, press) => { press.Cancel = true; cancel.Cancel(); };

try
{
    var arguments = new Arguments(args);
    switch (arguments.Command)
    {
        case "shot": return await Connecting.ShotAsync(arguments, cancel.Token);
        case "logins": return await Connecting.LoginsAsync(arguments, cancel.Token);
        case "bench": return Bench.Run();
        case "fuzz": return await Fuzz.RunAsync(arguments.Number("minutes", 1), (int)arguments.Number("seed", Environment.TickCount), cancel.Token);
        default:
            Console.WriteLine(Usage);
            return arguments.Command is "" or "help" or "--help" ? 0 : 2;
    }
}
catch (UsageException error)
{
    Console.Error.WriteLine($"{error.Message}\n\n{Usage}");
    return 2;
}
catch (ConnectionFailedException failure)
{
    Console.Error.WriteLine($"Připojení se nepovedlo: {failure.Kind}{(failure.Detail is { Length: > 0 } detail ? $" ({detail})" : "")}");
    return 1;
}

namespace Rfb.Cli
{
    internal sealed class UsageException(string message) : Exception(message);

    internal sealed class Arguments
    {
        private static readonly string[] Switches = ["full"];
        private readonly Dictionary<string, string> _options = [];
        private readonly List<string> _values = [];

        public Arguments(string[] args)
        {
            for (var index = 0; index < args.Length; index++)
            {
                if (index == 0 || !args[index].StartsWith("--", StringComparison.Ordinal)) _values.Add(args[index]);
                else if (args[index][2..] is var name && Switches.Contains(name)) _options[name] = "";
                else _options[name] = index + 1 < args.Length ? args[++index] : throw new UsageException($"Za --{name} chybí hodnota.");
            }
            if (_options.Keys.FirstOrDefault(name => name.StartsWith("pass", StringComparison.OrdinalIgnoreCase)) is not null)
                throw new UsageException("Heslo na příkazovou řádku nepatří: viděl by ho každý program na počítači.");
        }

        public string Command => _values.Count > 0 ? _values[0] : "";
        public bool Has(string name) => _options.ContainsKey(name);
        public string Text(string name, string? fallback = null) => _options.GetValueOrDefault(name) ?? fallback ?? throw new UsageException($"Chybí --{name}.");

        public double Number(string name, double fallback) =>
            !_options.TryGetValue(name, out var text) ? fallback
            : double.TryParse(text, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value
            : throw new UsageException($"--{name} musí být nezáporné číslo.");

        public Endpoint Server
        {
            get
            {
                var text = _values.Count == 2 ? _values[1] : throw new UsageException("Chybí adresa počítače.");
                // Adresa IPv6 má dvojteček víc a port jen v hranaté závorce.
                var colon = text.StartsWith('[') ? text.IndexOf("]:", StringComparison.Ordinal) + 1 : text.Count(c => c == ':') == 1 ? text.IndexOf(':') : 0;
                if (colon <= 0) return new(text.Trim('[', ']'), 5900);
                return ushort.TryParse(text[(colon + 1)..], out var port) ? new(text[..colon].Trim('[', ']'), port) : throw new UsageException("Port není číslo.");
            }
        }
    }
}
