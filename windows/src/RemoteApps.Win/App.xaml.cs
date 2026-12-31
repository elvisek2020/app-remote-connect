using System.IO;
using System.Windows;
using System.Windows.Threading;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;
using RemoteApps.Win.Views;

namespace RemoteApps.Win;

/// <summary>Profily, otevřené relace a úložiště společné pro celou aplikaci.</summary>
public partial class App : Application
{
    internal static readonly ConnectionProfile Demo = new()
    {
        Id = new("00000000-0000-0000-0000-00000000DE00"), Kind = ProfileKind.Demo, Name = "Ukázkový Mac", Host = "demo",
    };

    private readonly Dictionary<Guid, SessionWindow> _sessions = [];
    private readonly List<Task> _closing = [];
    private readonly CredentialStore _secrets = new();
    private readonly KeyTranslator _keys = new();
    private WindowsClipboard? _clipboard;
    private bool _isShowingError;

    internal static new App Current => (App)Application.Current;
    internal ProfileStore Profiles { get; private set; } = null!;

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
        Profiles = new(ProfileStore.DefaultDirectory, _secrets);
        _clipboard = new();
        new LibraryWindow().Show();
        // Rovnou do ukázky, pro kontrolu obrazu bez sítě.
        if (e.Args.Contains("-demo")) Open(Demo);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        KeyboardHook.RemoveCurrent();
        // Mac se má o konci dozvědět, ale zaseknutá síť nesmí držet zavřenou aplikaci.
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

    internal ConnectionProfile? Find(Guid id) => id == Demo.Id ? Demo : Profiles.Find(id);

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
        if (_sessions.TryGetValue(profile.Id, out var session)) session.Close();
        Attempt(owner, () => Profiles.Delete(profile.Id));
    }

    internal bool ForgetPassword(Window owner, ConnectionProfile profile)
    {
        if (_sessions.TryGetValue(profile.Id, out var session)) session.ForgetPassword();
        return Attempt(owner, () => _secrets.Delete(profile.Id));
    }

    /// <summary>Volba klávesnice platí pro připojení i příště. Ukázka se neukládá.</summary>
    internal void Remember(Window owner, Guid id, KeyMapping mapping)
    {
        if (Profiles.Find(id) is { } profile && profile.Keyboard != mapping) Attempt(owner, () => Profiles.Save(profile with { Keyboard = mapping }));
    }

    // Relace

    internal bool IsConnected(Guid id) => _sessions.TryGetValue(id, out var session) && session.IsBusy;

    /// <summary>Otevře okno relace, nebo ukáže to, které už pro profil je.</summary>
    internal void Open(ConnectionProfile profile)
    {
        if (!_sessions.TryGetValue(profile.Id, out var window))
        {
            window = new(profile);
            _sessions[profile.Id] = window;
            window.Closed += (_, _) =>
            {
                _sessions.Remove(profile.Id);
                SessionsChanged?.Invoke();
            };
            window.Show();
        }
        if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
        window.Activate();
        window.Connect();
    }

    internal SessionController CreateSession(ConnectionProfile profile)
    {
        var controller = new SessionController(profile, new(CoreConnector.ConnectAsync, _secrets, new DispatcherSynchronizationContext(Dispatcher))
        {
            Clipboard = _clipboard,
            KeyText = _keys.Translate,
        });
        controller.StateChanged += _ => SessionsChanged?.Invoke();
        return controller;
    }

    /// <summary>Rozepsaná mrtvá klávesa nesmí přejít do jiného okna.</summary>
    internal void ResetKeys() => _keys.Reset();

    internal void Close(SessionController controller)
    {
        _closing.RemoveAll(task => task.IsCompleted);
        _closing.Add(controller.CloseAsync());
    }
}
