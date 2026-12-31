using System.IO;
using System.Windows;
using System.Windows.Threading;
using RemoteApps.Kit;
using RemoteApps.Ssh;
using RemoteApps.Win.Platform;
using RemoteApps.Win.Views;
using Rfb.Core.Desktop;

namespace RemoteApps.Win;

/// <summary>Profily, složky, otevřená připojení a úložiště společné pro celou aplikaci.</summary>
public partial class App : Application
{
    private readonly Dictionary<Guid, ConnectionWindow> _windows = [];
    private readonly List<Task> _closing = [];
    private readonly CredentialStore _secrets = new();
    private readonly KnownServersFile _servers = new(KnownServersFile.DefaultPath);
    private readonly KeyTranslator _keyText = new();
    private WindowsClipboard? _clipboard;
    private bool _isShowingError;

    internal static new App Current => (App)Application.Current;
    internal ProfileStore Profiles { get; private set; } = null!;
    internal FolderStore Folders { get; private set; } = null!;
    internal DpapiSshKeyStore Keys { get; } = new(DpapiSshKeyStore.DefaultDirectory);

    internal Settings Settings
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            value.Save();
        }
    } = Settings.Load();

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
        Theme.Follow(Resources);
        Profiles = new(ProfileStore.DefaultDirectory, _secrets);
        Folders = new(FolderStore.DefaultDirectory);
        _clipboard = new();
        new LibraryWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        KeyboardHook.RemoveCurrent();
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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecretStoreException or NewerProfileException)
        {
            MessageBox.Show(owner, error.Message, "Něco se nepovedlo", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    internal void Delete(Window owner, ConnectionProfile profile)
    {
        if (_windows.TryGetValue(profile.Id, out var window)) window.Close();
        Attempt(owner, () => Profiles.Delete(profile.Id));
    }

    internal bool ForgetPassword(Window owner, ConnectionProfile profile)
    {
        if (_windows.TryGetValue(profile.Id, out var window)) window.Login.Forget();
        return Attempt(owner, () => _secrets.Delete(profile.Id));
    }

    internal bool ForgetServer(Window owner, Endpoint server) => Attempt(owner, () => _servers.Forget(server));

    /// <summary>Volba klávesnice platí pro připojení i příště.</summary>
    internal void Remember(Window owner, Guid id, KeyMapping mapping)
    {
        if (Profiles.Find(id) is { } profile && profile.Keyboard != mapping) Attempt(owner, () => Profiles.Save(profile with { Keyboard = mapping }));
    }

    // Složky

    /// <summary>Smaže jen složku, připojení v ní zůstanou bez složky.</summary>
    internal void Delete(Window owner, Folder folder) => Attempt(owner, () =>
    {
        Folders.Delete(folder.Id);
        // Kdyby se některé nepodařilo uložit, neexistující složka znamená totéž.
        Profiles.Together(() =>
        {
            foreach (var profile in Profiles.Profiles.Where(profile => profile.Folder == folder.Id).ToList()) Profiles.Save(profile with { Folder = null });
        });
    });

    // Export a import

    internal Task<(byte[] File, IReadOnlyList<string> Missing)> ExportAsync(bool includesSecrets, string password) =>
        ExportContent.ExportAsync(Profiles, Folders, _secrets, Keys, includesSecrets, password);

    internal Task<ImportPlan> OpenImportAsync(ExportFile file, string password, CancellationToken cancellation) =>
        ImportPlan.OpenAsync(file, password, SshKeyFiles.Check, Profiles, Folders, _secrets, Keys, cancellation);

    // Klíče SSH

    internal IReadOnlyList<ConnectionProfile> ProfilesUsing(SshKeyInfo key) => [.. Profiles.Profiles.Where(profile => profile.ImportedKey == key.Id)];

    /// <summary>Smaže klíč z počítače. Připojení, která ho používala, se vrátí k heslu.</summary>
    internal bool DeleteKey(Window owner, SshKeyInfo key) => Attempt(owner, () =>
    {
        Keys.Delete(key.Id);
        // Otevřený terminál si heslo ke klíči pamatuje pro obnovení spojení.
        foreach (var window in _windows.Values.Where(window => window.Profile.ImportedKey == key.Id)) window.Login.ForgetPassphrase();
        foreach (var profile in ProfilesUsing(key)) Profiles.Save(profile with { SshLogin = new SshLoginMethod.Password() });
    });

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

    /// <summary>Otevře okno připojení, nebo ukáže to, které už pro profil je.</summary>
    internal void Open(ConnectionProfile profile)
    {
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
        if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
        window.Activate();
        window.Connect();
    }

    private DispatcherSynchronizationContext Ui => new(Dispatcher);

    internal SessionController CreateSession(ConnectionProfile profile)
    {
        var controller = new SessionController(profile, new((request, progress, cancellation) => CoreConnector.ConnectAsync(request, _servers, progress, cancellation), _secrets, Ui)
        {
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
        var controller = new TerminalController(profile, new(SshTerminalConnector.Create(_servers, Keys), _secrets, Ui) { Keys = Keys });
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
