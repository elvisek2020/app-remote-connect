using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RemoteApps.Kit;

namespace RemoteApps.Win.Terminal;

/// <summary>Terminál: xterm.js ve WebView2. Výstup serveru je nedůvěryhodný, takže stránka nečte schránku, nechodí na síť
/// a nic neotvírá; o všem takovém rozhoduje aplikace. Volá se jen z vlákna rozhraní.</summary>
/// <remarks>Obraz je samostatné okno Windows: nic z WPF se přes něj nenakreslí, překryv musí být vedle nebo terminál skrytý.</remarks>
public sealed class TerminalView : Decorator, IDisposable
{
    public const double SmallestTextSize = TerminalMessage.SmallestFont, LargestTextSize = TerminalMessage.LargestFont, StandardTextSize = 14;
    public const string RuntimeDownload = "https://developer.microsoft.com/microsoft-edge/webview2/";

    /// <summary>`.invalid` nikdy neexistuje, takže se nic nedostane na síť, ani kdyby odpověď z aplikace selhala.</summary>
    private const string Origin = "https://terminal.invalid/", Page = Origin + "terminal.html";
    /// <summary>V base64 se ještě vejde pod hranici velkých objektů .NET.</summary>
    private const int Piece = 24 * 1024;
    /// <summary>Kolik nezpracovaného výstupu smí čekat ve stránce; Ctrl+C se pak projeví hned.</summary>
    private const int LargestBacklog = 256 * 1024;
    /// <summary>Skrytý nebo zakrytý terminál by jinak zpracovával výstup jednou za sekundu a brzdil program na serveru.</summary>
    private const string BrowserArguments = "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows";

    private readonly Queue<(string Text, int Length)> _waiting = new();
    private readonly List<DateTime> _crashes = [];
    private WebView2? _browser;
    private Task? _initialization;
    private TaskCompletionSource? _started;
    private string _nonce = "";
    private int _inPage;
    private bool _isRunning, _isDisposed;
    private bool _isDark = true, _isForScreenReader;
    private double _textSize = StandardTextSize;

    /// <summary>Kolik bajtů z <see cref="Write"/> už je zpracovaných; podle toho se čte další výstup serveru.</summary>
    public event Action<int>? Consumed;
    /// <summary>Co uživatel napsal nebo co terminál odpověděl na dotaz programu.</summary>
    public event Action<byte[]>? Input;
    public event Action<TerminalSize>? TerminalSizeChanged;
    /// <summary>Název od programu na serveru, už zkrácený na jeden řádek. Prázdný znamená žádný.</summary>
    public event Action<string>? TitleChanged;
    public event Action? Bell;
    /// <summary>Text do schránky: výběr uživatele, nebo zápis programu na serveru (OSC 52).</summary>
    public event Action<string>? CopyRequested;
    /// <summary>Uživatel chce vložit. Okno přečte schránku a zavolá <see cref="Paste"/>.</summary>
    public event Action? PasteRequested;
    /// <summary>Uživatel klepl s Ctrl na odkaz. Vždy http nebo https.</summary>
    public event Action<Uri>? LinkRequested;
    /// <summary>Uživatel změnil velikost písma, aby si ji okno zapamatovalo.</summary>
    public event Action<double>? TextSizeChanged;
    /// <summary>Ctrl+Alt+Home: klávesnice má přejít na lištu.</summary>
    public event Action? LeaveRequested;
    /// <summary>Terminál nejde zobrazit; text je v <see cref="Problem"/>. Nový pokus spustí <see cref="InitializeAsync"/>.</summary>
    public event Action<string>? Failed;

    /// <summary>Terminál po pádu začíná znovu v novém prvku, ten starý si klávesnici odnesl s sebou.</summary>
    public event Action? Restarted;

    public string? Problem { get; private set; }

    public TerminalSize TerminalSize { get; private set; } = new(80, 24);

    public double TextSize
    {
        get => _textSize;
        set
        {
            _textSize = Math.Clamp(value, SmallestTextSize, LargestTextSize);
            Post("font-size", _textSize);
        }
    }

    /// <summary>Předčítání výstupu programem jako NVDA nebo Předčítání. Zpomaluje, proto jen na přání.</summary>
    public bool ScreenReaderMode
    {
        get => _isForScreenReader;
        set
        {
            _isForScreenReader = value;
            Post("screen-reader", value);
        }
    }

    /// <summary>Skončí, až terminál zná svou velikost, nebo po <see cref="Failed"/>; nic nevyhazuje. Volat až v otevřeném
    /// okně, bez něj WebView2 nezačne. To okno pak smí zaniknout, jen když je to <see cref="Views.HostWindow"/>.</summary>
    public Task InitializeAsync()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        return _initialization ??= StartAsync(notice: null);
    }

    /// <summary>Zobrazí výstup serveru. Před spuštěním terminálu počká ve frontě.</summary>
    public void Write(ReadOnlyMemory<byte> data)
    {
        for (var rest = data.Span; !rest.IsEmpty;)
        {
            var piece = rest[..Math.Min(rest.Length, Piece)];
            _waiting.Enqueue((Convert.ToBase64String(piece), piece.Length));
            rest = rest[piece.Length..];
        }
        Pump();
    }

    /// <summary>Vloží text. Na víc řádků se zeptá, pokud by je program hned spustil jako příkazy.</summary>
    public void Paste(string text)
    {
        if (text.Length is > 0 and <= TerminalMessage.LargestText) Post("paste", new { text, isConfirmed = false });
    }

    /// <summary>Klávesnici Windows má prohlížeč. WPF to neví: podle něj v tu chvíli nemá fokus nic.</summary>
    public bool HasKeyboard => _browser is IKeyboardInputSink browser && browser.HasFocusWithin();

    public void FocusTerminal()
    {
        _browser?.Focus();
        Post("focus");
    }

    public void SetTheme(bool dark)
    {
        _isDark = dark;
        if (_browser is { } browser) browser.DefaultBackgroundColor = Background;
        Post("theme", dark);
    }

    /// <summary>Smaže historii a obrazovku až na řádek s kurzorem.</summary>
    public void Clear() => Post("clear");

    public void Dispose()
    {
        _isDisposed = true;
        _waiting.Clear();
        RemoveBrowser();
    }

    // Spuštění

    private System.Drawing.Color Background => _isDark ? System.Drawing.Color.FromArgb(0x0C, 0x0C, 0x0C) : System.Drawing.Color.White;

    private async Task StartAsync(string? notice)
    {
        Problem = null;
        var browser = new WebView2 { DefaultBackgroundColor = Background, AllowExternalDrop = false };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (_browser, _started) = (browser, started);
        browser.GotFocus += (_, _) => ForgetOtherFocus(browser);
        Child = browser;
        try
        {
            // Volající si úlohu nejdřív uloží; hned vyhozená chyba by ji jinak uložila jako úspěšnou.
            await System.Windows.Threading.Dispatcher.Yield();
            var environment = await CoreWebView2Environment.CreateAsync(null, UserDataFolder, new(BrowserArguments, "cs")
            {
                // Výpis paměti po pádu by mohl nést obsah terminálu; Microsoftu se neposílá.
                IsCustomCrashReportingEnabled = true,
            });
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await browser.EnsureCoreWebView2Async(environment, options);
            if (browser != _browser) return;
            Restrict(browser.CoreWebView2, environment);
            browser.CoreWebView2.WebMessageReceived += (_, message) => OnMessage(browser, message, notice);
            browser.CoreWebView2.ProcessFailed += (_, failure) =>
            {
                if (failure.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    Dispatcher.InvokeAsync(() => Restart(browser));
            };
            browser.CoreWebView2.Navigate(Page);
            await WaitAsync(started.Task);
        }
        catch (Exception) when (browser != _browser) { /* Okno se mezitím zavřelo nebo už běží další pokus. */ }
        catch (Exception error)
        {
            // Druhů chyb je tu moc (COM, chybějící knihovna, práva ke složce) a důsledek mají stejný.
            if (error is not WebView2RuntimeNotFoundException) ErrorLog.Write(error);
            Fail(error is WebView2RuntimeNotFoundException
                ? $"Terminál potřebuje Microsoft Edge WebView2 Runtime a ten v tomhle počítači chybí. Stáhni ho ze stránek Microsoftu, nainstaluj a zkus to znovu:\n{RuntimeDownload}"
                : $"Terminál se nepodařilo zobrazit. Zkus to znovu. Když to nepomůže, aktualizuj Microsoft Edge WebView2 Runtime:\n{RuntimeDownload}");
        }
    }

    /// <summary>Čeká, až terminál nahlásí velikost. Ve skryté záložce s tím smí čekat na svoje zobrazení, takže tam čas neběží.</summary>
    private async Task WaitAsync(Task started)
    {
        for (var seconds = 0; ; seconds = IsVisible ? seconds + 1 : 0)
        {
            try
            {
                await started.WaitAsync(TimeSpan.FromSeconds(1));
                return;
            }
            catch (TimeoutException) when (seconds < 30) { }
        }
    }

    /// <summary>Po klepnutí do terminálu by okno za svůj fokus dál pokládalo třeba řádek stromu a při první příležitosti by mu klávesnici
    /// vrátilo. Prázdný fokus okna klávesnici nepřesune, nastavit ho rovnou na prohlížeč by ji na chvíli vzalo.</summary>
    private static void ForgetOtherFocus(WebView2 browser)
    {
        if (Window.GetWindow(browser) is { } window && FocusManager.GetFocusedElement(window) != browser) FocusManager.SetFocusedElement(window, null);
    }

    private static string UserDataFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteApps", "WebView2");

    private void Restrict(CoreWebView2 core, CoreWebView2Environment environment)
    {
        var settings = core.Settings;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsReputationCheckingRequired = false;
        settings.IsStatusBarEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsZoomControlEnabled = false;

        core.NavigationStarting += (_, navigation) => navigation.Cancel = navigation.Uri != Page || _isRunning;
        core.FrameNavigationStarting += (_, navigation) => navigation.Cancel = true;
        core.NewWindowRequested += (_, window) => window.Handled = true;
        core.ContextMenuRequested += (_, menu) => menu.Handled = true;
        core.LaunchingExternalUriScheme += (_, launch) => launch.Cancel = true;
        core.BasicAuthenticationRequested += (_, login) => login.Cancel = true;
        core.DownloadStarting += (_, download) => (download.Cancel, download.Handled) = (true, true);
        core.PermissionRequested += (_, permission) =>
            (permission.State, permission.SavesInProfile, permission.Handled) = (CoreWebView2PermissionState.Deny, false, true);

        _nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, resource) => resource.Response = Respond(environment, resource.Request.Uri);
    }

    /// <summary>Stránka z prostředků programu; cokoli jiného neexistuje.</summary>
    private CoreWebView2WebResourceResponse Respond(CoreWebView2Environment environment, string address)
    {
        var name = address.StartsWith(Origin, StringComparison.Ordinal) ? address[Origin.Length..] : "";
        var type = Path.GetExtension(name) switch { ".html" => "text/html", ".css" => "text/css", ".js" => "text/javascript", _ => null };
        var content = type is null ? null : Assembly.GetExecutingAssembly().GetManifestResourceStream($"Terminal/{name}");
        if (content is null) return environment.CreateWebResourceResponse(null, 404, "Not Found", "");
        return environment.CreateWebResourceResponse(content, 200, "OK", string.Join("\r\n",
            $"Content-Type: {type}; charset=utf-8",
            $"Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self' 'nonce-{_nonce}'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; require-trusted-types-for 'script'; trusted-types 'none'",
            "Permissions-Policy: clipboard-read=(), clipboard-write=()",
            "Referrer-Policy: no-referrer",
            "X-Content-Type-Options: nosniff",
            "Cache-Control: no-store"));
    }

    // Chyby

    private void Fail(string problem)
    {
        RemoveBrowser();
        _initialization = null;
        Problem = problem;
        ReleaseLost();
        Failed?.Invoke(problem);
    }

    /// <summary>Proces prohlížeče spadl. Relace běží dál, nová stránka jen začne s prázdnou obrazovkou.</summary>
    private void Restart(WebView2 failed)
    {
        if (failed != _browser) return;
        _crashes.RemoveAll(time => DateTime.UtcNow - time > TimeSpan.FromMinutes(1));
        _crashes.Add(DateTime.UtcNow);
        if (_crashes.Count > 3)
        {
            Fail($"Zobrazení terminálu opakovaně spadlo. Zkus to znovu. Když to nepomůže, aktualizuj Microsoft Edge WebView2 Runtime:\n{RuntimeDownload}");
            return;
        }
        RemoveBrowser();
        _initialization = StartAsync("\e[2mZobrazení terminálu spadlo a začíná znovu. Programy na serveru běží dál, obrazovku obvykle překreslí Ctrl+L.\e[0m\r\n");
        ReleaseLost();
        Restarted?.Invoke();
    }

    private void RemoveBrowser()
    {
        var (browser, started) = (_browser, _started);
        (_browser, _started, _isRunning) = (null, null, false);
        Child = null;
        started?.TrySetCanceled();
        browser?.Dispose();
    }

    /// <summary>Výstup, který zmizel se stránkou, už nikdo nepotvrdí; bez toho by čtení ze serveru stálo.</summary>
    private void ReleaseLost()
    {
        var lost = _inPage;
        _inPage = 0;
        if (lost > 0) Consumed?.Invoke(lost);
    }

    // Zprávy

    private void Pump()
    {
        while (_isRunning && _inPage < LargestBacklog && _waiting.TryDequeue(out var piece))
        {
            _inPage += piece.Length;
            Send(core => core.PostWebMessageAsString(piece.Text));
        }
    }

    private void Post(string type, object? value = null)
    {
        if (_isRunning) Send(core => core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type, value })));
    }

    private void Send(Action<CoreWebView2> message)
    {
        try
        {
            if (_browser?.CoreWebView2 is { } core) message(core);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException) { /* Prohlížeč spadl; ohlásí to ProcessFailed. */ }
    }

    private void OnMessage(WebView2 browser, CoreWebView2WebMessageReceivedEventArgs received, string? notice)
    {
        if (browser != _browser || received.Source != Page) return;
        switch (TerminalMessage.Parse(received.WebMessageAsJson))
        {
            case TerminalMessage.Ready when !_isRunning:
                _isRunning = true;
                Post("start", new { nonce = _nonce, isDark = _isDark, fontSize = _textSize, screenReader = _isForScreenReader, notice });
                Pump();
                break;
            case TerminalMessage.Size size:
                TerminalSize = size.Value;
                TerminalSizeChanged?.Invoke(size.Value);
                _started?.TrySetResult();
                break;
            case TerminalMessage.Consumed consumed when consumed.Bytes <= _inPage:
                _inPage -= consumed.Bytes;
                Consumed?.Invoke(consumed.Bytes);
                Pump();
                break;
            case TerminalMessage.Input input: Input?.Invoke(input.Data); break;
            case TerminalMessage.Title title: TitleChanged?.Invoke(title.Text); break;
            case TerminalMessage.Bell: Bell?.Invoke(); break;
            case TerminalMessage.FontSize size:
                _textSize = size.Value;
                TextSizeChanged?.Invoke(size.Value);
                break;
            case TerminalMessage.Copy copy: Defer(() => CopyRequested?.Invoke(copy.Text)); break;
            case TerminalMessage.Paste: Defer(() => PasteRequested?.Invoke()); break;
            case TerminalMessage.ConfirmPaste paste: Defer(() => ConfirmPaste(paste.Text)); break;
            case TerminalMessage.Link link: Defer(() => LinkRequested?.Invoke(link.Target)); break;
            case TerminalMessage.Leave: Defer(() => LeaveRequested?.Invoke()); break;
            case TerminalMessage.Close: Defer(() => Window.GetWindow(this)?.Close()); break;
        }
    }

    /// <summary>Dialog přímo v události WebView2 by ho zablokoval.</summary>
    private void Defer(Action action) => Dispatcher.InvokeAsync(() => { if (!_isDisposed) action(); });

    private void ConfirmPaste(string text)
    {
        const int shown = 5, width = 100;
        var lines = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var preview = lines.Take(shown).Select(line => line.Length > width ? line[..width] + "…" : line);
        var question = $"Program v terminálu nepozná vložený text od psaní, takže každý řádek hned spustí jako příkaz. Vložit? (počet řádků: {lines.Length})\n\n{string.Join('\n', preview)}{(lines.Length > shown ? "\n…" : "")}";
        var answer = Window.GetWindow(this) is { } owner
            ? MessageBox.Show(owner, question, "Vložit do terminálu", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBoxResult.No;
        if (answer == MessageBoxResult.Yes) Post("paste", new { text, isConfirmed = true });
        FocusTerminal();
    }
}
