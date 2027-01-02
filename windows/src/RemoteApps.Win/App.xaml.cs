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

/// <summary>Knihovna připojení a úložiště společné pro celou aplikaci. Otevřená připojení jsou ve vlastním souboru.</summary>
public partial class App : Application
{
    private readonly List<Task> _closing = [];
    private readonly CredentialStore _secrets = new();
    private readonly KnownServersFile _servers = new(KnownServersFile.DefaultPath);
    private readonly KeyTranslator _keyText = new();
    private WindowsClipboard? _clipboard;
    private bool _isShowingError;
    /// <summary>Stará verze už ví, že tahle po aktualizaci naběhla.</summary>
    private bool _isUp;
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

    private Settings _settings = Settings.Peek();
    private SettingsProblem _settingsProblem;
    internal Settings Settings
    {
        get => _settings;
        set
        {
            if (_settings == value) return;
            _settings = value;
            IsSettingsSaved = value.Save();
        }
    }
    /// <summary>Poslední změna nastavení se zapsala na disk.</summary>
    internal bool IsSettingsSaved { get; private set; } = true;

    /// <summary>Uživatel v nabídce instalace vybral, že se na ni aplikace nemá ptát.</summary>
    private bool _isPortableForGood;

    /// <summary>S jakým pokynem se tenhle proces spustil.</summary>
    internal LaunchArguments Launch { get; private set; } = new(LaunchKind.Normal);

    internal AppLock Lock { get; private set; } = null!;
    internal Updates Updates { get; private set; } = null!;

    /// <summary>Změnil se stav některého otevřeného připojení.</summary>
    internal event Action? SessionsChanged;
    internal void TellSessionsChanged() => SessionsChanged?.Invoke();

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
        Launch = LaunchArguments.Parse(e.Args);
        var file = OpenRequest.FindFile(e.Args);
        // Obojí dřív, než se druhé spuštění předá té kopii, která už běží: jinak by stažená nová verze jen ukázala okno staré.
        if (Launch.Kind == LaunchKind.Uninstall ? Uninstalls() : Installs(file))
        {
            Shutdown();
            return;
        }
        // Dřív než se sáhne na data.
        _instance = SingleInstance.Start(file);
        if (_instance is null)
        {
            // Uživatel mezitím spustil novou verzi sám, takže není co vracet.
            TellUp();
            Shutdown();
            return;
        }
        // Až teď: nabídka instalace mohla být otevřená dlouho a jiná kopie mezitím nastavení změnila, třeba zapnula zámek.
        (_settings, _settingsProblem) = (Settings.Load(), Settings.Problem);
        // Kdo si ji nakonec nainstaloval, toho se má po odinstalaci zase zeptat.
        if (Installation.IsInstalled || _isPortableForGood) Settings = Settings with { RunsWithoutInstall = !Installation.IsInstalled };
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
        Updates.Start();
        // Až je okno vykreslené. Do té doby se ještě může ukázat, že nová verze tady nefunguje.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, TellUp);
    }

    /// <summary>Po aktualizaci ohlásí staré verzi, že tahle naběhla.</summary>
    private void TellUp()
    {
        if (Launch.Signal is not { } signal || _isUp) return;
        _isUp = true;
        Updates.TellUp(signal);
    }

    /// <summary>Nabídne instalaci, když je co nabídnout.</summary>
    /// <returns>True, když tahle kopie běžet nemá: nainstalovala se, otevřela nainstalovanou, nebo uživatel okno zavřel.</returns>
    private bool Installs(string? file)
    {
        // Po aktualizaci čeká stará verze, až tahle naběhne.
        if (Launch.Kind is LaunchKind.AfterUpdate or LaunchKind.UpdateFailed) return false;
        var isRequested = Launch.Kind == LaunchKind.Install;
        if (Installation.Offer(Settings.RunsWithoutInstall, isRequested) == InstallOffer.None) return false;
        var window = new InstallWindow(file, isRequested);
        ShowAlone(window);
        _isPortableForGood = window.IsPortableForGood;
        return !window.IsPortable;
    }

    private bool Uninstalls()
    {
        // Ze složky programu se Windows spouštějí rády a pracovní složka smazat nejde.
        Environment.CurrentDirectory = Environment.SystemDirectory;
        var window = new UninstallWindow();
        ShowAlone(window);
        if (window.Aside is { } aside) Installation.FinishRemoval(aside);
        return true;
    }

    /// <summary>Ukáže okno dřív, než běží aplikace. Jeho zavření ji nesmí ukončit.</summary>
    private void ShowAlone(Window window)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        window.ShowDialog();
        // Okno zavřely Windows, které se vypínají. Aplikace už končí a změnit tohle by byla chyba.
        if (!IsEnding) ShutdownMode = ShutdownMode.OnLastWindowClose;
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
        Updates?.End();
        Installation.End();
        // Obsah končí se svým oknem; tohle je pojistka, aby po aplikaci nezůstaly běžet procesy prohlížeče.
        foreach (var content in Contents(_ => true)) End(content);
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
        // Stará verze čeká a vrátí se sama. Hlášení by ji jen zdrželo.
        if (Launch.Kind == LaunchKind.AfterUpdate && !_isUp) Environment.Exit(1);
        // Chyba v kreslení by se jinak hlásila s každým snímkem.
        if (_isShowingError) return;
        _isShowingError = true;
        MessageBox.Show($"V aplikaci nastala neočekávaná chyba. Když se bude opakovat, spusť ji znovu.\n\nPodrobnosti bez citlivých údajů jsou v souboru\n{ErrorLog.Path}", "RemoteApps", MessageBoxButton.OK, MessageBoxImage.Error);
        _isShowingError = false;
        // Chyba při startu, kdy ještě není co ukázat. Relaci vrátí klávesnici aktivace okna po zavření hlášení.
        if (Windows.Count == 0) Shutdown(1);
    }

    /// <summary>Zavře okna, odpojí relace a uvolní místo nové verzi. Proces běží dál, dokud nezavolá <see cref="Application.Shutdown()"/>.</summary>
    internal void MakeWay()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _fileTimer.Stop();
        _lockScreen!.Stop();
        foreach (var window in Windows.OfType<HostWindow>().ToList()) window.CloseWithoutAsking();
        _instance?.Dispose();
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
        if (_settingsProblem.Text() is not { } problem) return;
        _settingsProblem = SettingsProblem.None;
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
        foreach (var content in Contents(known => known.Id == profile.Id)) Close(content, asks: false);
        if (Attempt(owner, () => Profiles.Delete(profile.Id))) Settings = Settings.WithSharedFolder(profile, null);
    }

    internal bool ForgetPassword(Window owner, ConnectionProfile profile)
    {
        foreach (var content in Contents(known => known.Id == profile.Id)) content.Login.Forget();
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
        foreach (var content in Contents(known => known.Login == login.Id)) content.Login.Forget();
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
        foreach (var content in Contents(known => Logins.Resolve(known).ImportedKey == key.Id)) content.Login.ForgetPassphrase();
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
    /// <param name="previous">Dosavadní připojení téhož obsahu, ze kterého se převezmou nedokončené přenosy.</param>
    internal FilesController CreateFiles(ConnectionProfile profile, FilesController? previous)
    {
        var controller = new FilesController(profile, new(SshFileConnector.Create(_servers, Keys), _secrets, Ui)
        {
            Keys = Keys, Logins = Logins, IsTemporary = IsTemporary(profile), SignedIn = Content(new(profile.Id, TabKind.Session))?.Login, Previous = previous, MarkDownloaded = DownloadMark.Write,
        });
        controller.StateChanged += _ => SessionsChanged?.Invoke();
        return controller;
    }

    /// <summary>Rozepsaná mrtvá klávesa nesmí přejít do jiného okna.</summary>
    internal void ResetKeys() => _keyText.Reset();

    internal void Close(IRemoteConnection connection)
    {
        _closing.RemoveAll(task => task.IsCompleted);
        _closing.Add(connection.CloseAsync());
    }
}
