using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using RemoteApps.Kit;
using RemoteApps.Rdp;
using RemoteApps.Ssh;
using RemoteApps.Win.Platform;
using RemoteApps.Win.Views;
using Rfb.Core.Desktop;

namespace RemoteApps.Win;

/// <summary>Knihovna připojení, otevřená připojení a úložiště společné pro celou aplikaci.</summary>
public partial class App : Application
{
    private readonly Dictionary<Guid, ConnectionWindow> _windows = [];
    /// <summary>Okna se soubory. Připojení může mít otevřený terminál i je.</summary>
    private readonly Dictionary<Guid, FilesWindow> _files = [];
    private readonly List<Task> _closing = [];
    private readonly CredentialStore _secrets = new();
    private readonly KnownServersFile _servers = new(KnownServersFile.DefaultPath);
    private readonly KeyTranslator _keyText = new();
    private WindowsClipboard? _clipboard;
    private bool _isShowingError;
    private SingleInstance? _instance;
    private LockScreen? _lockScreen;
    /// <summary>Soubor z druhého spuštění, který se zatím nedá otevřít.</summary>
    private string? _waitingFile;
    private readonly DispatcherTimer _fileTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    /// <summary>Čas sestavení, nebo „z vývoje“.</summary>
    internal static string Version { get; } = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    internal static new App Current => (App)Application.Current;
    internal Library Library { get; private set; } = null!;
    internal ProfileStore Profiles => Library.Profiles;
    internal FolderStore Folders => Library.Folders;
    internal LoginStore Logins => Library.Logins;
    internal DpapiSshKeyStore Keys { get; } = new(DpapiSshKeyStore.DefaultDirectory);

    internal Settings Settings
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            IsSettingsSaved = value.Save();
        }
    } = Settings.Load();
    private string? _settingsProblem = Settings.Problem.Text();
    /// <summary>Poslední změna nastavení se zapsala na disk.</summary>
    internal bool IsSettingsSaved { get; private set; } = true;

    internal AppLock Lock { get; private set; } = null!;
    internal Updates Updates { get; private set; } = null!;

    /// <summary>Některé připojení začalo nebo skončilo.</summary>
    internal event Action? SessionsChanged;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, failure) =>
        {
            failure.Handled = true;
            Report(failure.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, failure) =>
        {
            KeyboardHook.RemoveCurrent();
            if (failure.ExceptionObject is Exception error) ErrorLog.Write(error);
        };
        TaskScheduler.UnobservedTaskException += (_, failure) =>
        {
            ErrorLog.Write(failure.Exception);
            failure.SetObserved();
        };
        var file = OpenRequest.FindFile(e.Args);
        // Dřív než se sáhne na data.
        _instance = SingleInstance.Start(file);
        if (_instance is null)
        {
            Shutdown();
            return;
        }
        Theme.Follow(Resources);
        Library = new(Library.DefaultDirectory, _secrets, Keys);
        _clipboard = new();
        Lock = new(new Uptime(), new WindowsHello(), Settings.Lock());
        _lockScreen = new(this, Lock);
        Updates = new(this);
        Activated += (_, _) => Updates.CheckAutomatically();
        _fileTimer.Tick += (_, _) => OpenWaitingFile();
        if (Lock.IsLocked) _lockScreen.Cover(); else ShowLibrary();
        WaitFor(file);
        _instance.Listen(OnAnotherStart);
    }

    /// <summary>Windows se vypínají nebo odhlašují a okna už se nemají na nic ptát.</summary>
    internal bool IsEnding { get; private set; }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsEnding = true;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        KeyboardHook.RemoveCurrent();
        _instance?.Dispose();
        // Druhá strana se má o konci dozvědět, ale zaseknutá síť nesmí držet zavřenou aplikaci.
        Task.WaitAll([.. _closing], TimeSpan.FromSeconds(2));
        _clipboard?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Neočekávaná chyba. Relace běží dál, pokud to jde.</summary>
    private void Report(Exception error)
    {
        KeyboardHook.RemoveCurrent();
        ErrorLog.Write(error);
        // Chyba v kreslení by se jinak hlásila s každým snímkem.
        if (_isShowingError) return;
        _isShowingError = true;
        MessageBox.Show($"V aplikaci nastala neočekávaná chyba. Když se bude opakovat, spusť ji znovu.\n\nPodrobnosti bez citlivých údajů jsou v souboru\n{ErrorLog.Path}", "RemoteApps", MessageBoxButton.OK, MessageBoxImage.Error);
        _isShowingError = false;
        // Chyba při startu, kdy ještě není co ukázat. Relaci vrátí klávesnici aktivace okna po zavření hlášení.
        if (Windows.Count == 0) Shutdown(1);
    }

    // Okna a druhé spuštění

    internal bool HasWindows => Windows.OfType<Window>().Any(window => window is LibraryWindow or ConnectionWindow);

    /// <summary>Ukáže seznam připojení; když ho uživatel zavřel a nechal jen relace, otevře nový.</summary>
    internal LibraryWindow ShowLibrary()
    {
        var window = Windows.OfType<LibraryWindow>().FirstOrDefault() ?? new();
        window.Show();
        return window;
    }

    /// <summary>Řekne jednou po spuštění, že nastavení, a s ním možná zámek, neplatí. V zamčené aplikaci seznam ještě není, takže to
    /// počká na odemčení.</summary>
    internal void TellAboutSettings(Window owner)
    {
        if (_settingsProblem is not { } problem) return;
        _settingsProblem = null;
        MessageBox.Show(owner, problem, "Nastavení se nenačetlo", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static nint Handle(Window window) => new WindowInteropHelper(window).Handle;

    /// <summary>Uživatel spustil program znovu, nebo otevřel soubor. Zamčená aplikace ukáže jen zámek.</summary>
    private void OnAnotherStart(string? file)
    {
        if (Lock.IsLocked) _lockScreen!.BringForward(); else OwnWindows.BringForward(Handle(ShowLibrary()));
        WaitFor(file);
    }

    private void WaitFor(string? file)
    {
        if (file is null) return;
        _waitingFile = file;
        _fileTimer.Start();
    }

    /// <summary>Soubor počká na odemčení i na zavření rozepsaného okna. Nad dialogem by se další okno otevřít nedalo.</summary>
    private void OpenWaitingFile()
    {
        if (_waitingFile is not { } file) _fileTimer.Stop();
        else if (!Lock.IsLocked && ShowLibrary() is var library && Native.IsWindowEnabled(Handle(library)))
        {
            _waitingFile = null;
            _fileTimer.Stop();
            library.Import(file);
        }
    }

    // Zámek

    internal Task<OwnerCheck> ChangeLockAsync(LockOptions options) => _lockScreen!.ChangeAsync(options);

    /// <summary>Kolik práce by skončilo s aplikací: otevřené relace a okna, která přenášejí soubory.</summary>
    internal int RunningSessions => _windows.Values.Count(window => window.IsBusy) + _files.Values.Count(window => window.IsTransferring);

    /// <summary>V okně se soubory tohohle připojení se ještě něco přenáší.</summary>
    internal bool IsTransferring(Guid id) => _files.GetValueOrDefault(id)?.IsTransferring == true;

    /// <summary>Okna všech připojení, tedy všechno, co si pamatuje přihlášení.</summary>
    private IEnumerable<ConnectionWindow> ConnectionWindows => [.. _windows.Values, .. _files.Values];

    // Profily

    internal ConnectionProfile? Find(Guid id) => Profiles.Find(id);

    /// <summary>Provede změnu na disku nebo ve Správci přihlašovacích údajů a případnou chybu ukáže.</summary>
    internal static bool Attempt(Window owner, Action work)
    {
        try
        {
            work();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecretStoreException or NewerProfileException or FolderPlacementException)
        {
            MessageBox.Show(owner, error.Message, "Něco se nepovedlo", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    internal void Delete(Window owner, ConnectionProfile profile)
    {
        // Na běžící přenosy se ptalo už potvrzení smazání.
        foreach (var window in ConnectionWindows.Where(window => window.Profile.Id == profile.Id)) window.CloseWithoutAsking();
        if (Attempt(owner, () => Profiles.Delete(profile.Id))) Settings = Settings.WithSharedFolder(profile, null);
    }

    internal bool ForgetPassword(Window owner, ConnectionProfile profile)
    {
        foreach (var window in ConnectionWindows.Where(window => window.Profile.Id == profile.Id)) window.Login.Forget();
        return Attempt(owner, () => _secrets.Delete(profile.Id));
    }

    internal bool ForgetServer(Window owner, Endpoint server) => Attempt(owner, () => _servers.Forget(server));

    /// <summary>Volba klávesnice platí pro připojení i příště.</summary>
    internal void Remember(Window owner, Guid id, KeyMapping mapping)
    {
        if (Profiles.Find(id) is { } profile && profile.Keyboard != mapping) Attempt(owner, () => Profiles.Save(profile with { Keyboard = mapping }));
    }

    // Složky

    /// <summary>Smaže jen složku, její obsah se přesune do nadřazené nebo zůstane bez složky.</summary>
    internal void Delete(Window owner, Folder folder) => Attempt(owner, () => Library.Delete(folder));

    // Přístupové údaje

    /// <summary>Uloží přístupové údaje z okna, kde je vidět i heslo.</summary>
    /// <param name="password">Null nechá uložené heslo, prázdné ho smaže.</param>
    internal bool Save(Window owner, SharedLogin login, string? password)
    {
        var username = Logins.Find(login.Id)?.Username;
        if (!Attempt(owner, () => Logins.Save(login, password))) return false;
        if (password is not null || login.Username != username) ForgetInSessions(login);
        return true;
    }

    /// <summary>Smaže přístupové údaje i s heslem. Připojením zůstane účet a na heslo se zeptají.</summary>
    internal bool Delete(Window owner, SharedLogin login)
    {
        ForgetInSessions(login);
        return Attempt(owner, () => Library.Delete(login));
    }

    /// <summary>Otevřená relace běží dál, ale znovu se starým heslem nepřipojí.</summary>
    private void ForgetInSessions(SharedLogin login)
    {
        foreach (var window in ConnectionWindows.Where(window => window.Profile.Login == login.Id)) window.Login.Forget();
    }

    // Export a import

    internal Task<(byte[] File, IReadOnlyList<string> Missing)> ExportAsync(bool includesSecrets, string password) =>
        ExportContent.ExportAsync(Library, includesSecrets, password);

    internal Task<ImportPlan> OpenImportAsync(ExportFile file, string password, CancellationToken cancellation) =>
        ImportPlan.OpenAsync(file, password, SshKeyFiles.Check, Library, cancellation);

    // Klíče SSH

    /// <summary>Smaže klíč z počítače. Připojení, údaje a tunely, které ho používaly, se vrátí k heslu.</summary>
    internal bool DeleteKey(Window owner, SshKeyInfo key)
    {
        // Otevřený terminál si heslo ke klíči pamatuje pro obnovení spojení.
        foreach (var window in ConnectionWindows.Where(window => Logins.Resolve(window.Profile).ImportedKey == key.Id)) window.Login.ForgetPassphrase();
        return Attempt(owner, () => Library.Delete(key));
    }

    // Schránka

    /// <summary>False, když schránku právě drží jiný program.</summary>
    internal bool TryCopy(string text) => _clipboard!.TryWrite(new(text, IsConfidential: false));

    /// <param name="text">Null, když ve schránce text není.</param>
    internal bool TryPaste(out string? text)
    {
        var isRead = _clipboard!.TryRead(out var content);
        text = content?.Text;
        return isRead;
    }

    internal const string ClipboardIsBusy = "Schránku právě používá jiný program. Zkus to znovu.";

    // Připojení

    internal bool IsConnected(Guid id) => _windows.TryGetValue(id, out var window) && window.IsBusy;

    /// <summary>Otevře okno připojení, nebo ukáže to, které už pro profil je. Odkaz žádné nemá, ten otevře prohlížeč.</summary>
    /// <param name="profile">Uložené připojení, nebo rychlé, které v seznamu není.</param>
    internal void Open(ConnectionProfile profile)
    {
        if (Lock.IsLocked) return;
        if (profile.Kind == ProfileKind.Web)
        {
            if (WebLink.Parse(profile.Url) is not { } link || !Browser.Open(link))
                MessageBox.Show($"Odkaz se nepodařilo otevřít v prohlížeči:\n{profile.Url}", profile.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Import mohl změnit druh připojení a okno umí jen ten svůj. Běžící relaci ale nezavře.
        if (!_windows.TryGetValue(profile.Id, out var window) || window.Profile.Kind != profile.Kind && !window.IsBusy)
        {
            var old = window;
            ConnectionWindow opened = profile.Kind == ProfileKind.Ssh ? new TerminalWindow(profile) : new SessionWindow(profile);
            _windows[profile.Id] = window = opened;
            opened.Closed += (_, _) =>
            {
                if (_windows.GetValueOrDefault(profile.Id) == opened) _windows.Remove(profile.Id);
                SessionsChanged?.Invoke();
            };
            opened.Show();
            // Až po otevření nového: zavřením posledního okna by skončila aplikace.
            old?.Close();
        }
        ShowAndConnect(window);
    }

    /// <summary>Otevře soubory na serveru SSH, nebo ukáže okno, ve kterém už jsou.</summary>
    internal void OpenFiles(ConnectionProfile profile)
    {
        if (Lock.IsLocked || profile.Kind != ProfileKind.Ssh) return;
        if (!_files.TryGetValue(profile.Id, out var window))
        {
            _files[profile.Id] = window = new(profile);
            window.Closed += (_, _) => _files.Remove(profile.Id);
            window.Show();
        }
        ShowAndConnect(window);
    }

    private static void ShowAndConnect(ConnectionWindow window)
    {
        if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
        window.Activate();
        window.Connect();
    }

    private DispatcherSynchronizationContext Ui => new(Dispatcher);

    /// <summary>Co není v seznamu, je rychlé připojení, takže po něm nesmí zůstat heslo.</summary>
    private bool IsTemporary(ConnectionProfile profile) => Profiles.Find(profile.Id) is null;

    /// <summary>Čte se při každém připojování znovu, takže změna platí od příštího.</summary>
    private RdpPreferences Preferences(ConnectionProfile profile) => new(Settings.DesktopPicture, SharedFolder.Of(profile, Settings.SharedFolders)?.Path);

    internal SessionController CreateSession(ConnectionProfile profile)
    {
        var decoder = new DecoderWatch();
        var controller = new SessionController(profile, new(async (request, progress, cancellation) =>
        {
            var session = await CoreConnector.ConnectAsync(request, _servers, decoder.Adjust(Preferences(request.Profile)), progress, cancellation).ConfigureAwait(false);
            decoder.Watch(session);
            return session;
        }, _secrets, Ui)
        {
            Logins = Logins,
            IsTemporary = IsTemporary(profile),
            Clipboard = _clipboard,
            KeyText = _keyText.Translate,
            KeyboardLayout = KeyboardState.Layout,
            Locks = KeyboardState.Locks,
        });
        controller.StateChanged += _ => SessionsChanged?.Invoke();
        return controller;
    }

    internal TerminalController CreateTerminal(ConnectionProfile profile)
    {
        var controller = new TerminalController(profile, new(SshTerminalConnector.Create(_servers, Keys), _secrets, Ui) { Keys = Keys, Logins = Logins, IsTemporary = IsTemporary(profile) });
        controller.StateChanged += _ => SessionsChanged?.Invoke();
        return controller;
    }

    /// <summary>Přihlášení z otevřeného terminálu se zopakuje bez ptaní.</summary>
    /// <param name="previous">Dosavadní připojení téhož okna, ze kterého se převezmou nedokončené přenosy.</param>
    internal FilesController CreateFiles(ConnectionProfile profile, FilesController? previous) => new(profile, new(SshFileConnector.Create(_servers, Keys), _secrets, Ui)
    {
        Keys = Keys, Logins = Logins, IsTemporary = IsTemporary(profile), SignedIn = _windows.GetValueOrDefault(profile.Id)?.Login, Previous = previous, MarkDownloaded = DownloadMark.Write,
    });

    /// <summary>Rozepsaná mrtvá klávesa nesmí přejít do jiného okna.</summary>
    internal void ResetKeys() => _keyText.Reset();

    internal void Close(IRemoteConnection connection)
    {
        _closing.RemoveAll(task => task.IsCompleted);
        _closing.Add(connection.CloseAsync());
    }
}
