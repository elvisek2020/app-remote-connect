using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public sealed class FilesControllerTests
{
    private const string Home = FakeServer.Home, Password = "heslo";
    private readonly TestUi _ui = new();
    private readonly ManualTime _time = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly FakeServer _server = new();
    private readonly List<FakeFiles> _opened = [];
    private readonly ConnectionProfile _profile = ConnectionProfile.Create(ProfileKind.Ssh) with { Host = "nas.local", Username = "jana" };
    private int _questions;

    private async Task LogInAsync(ConnectRequest request, CancellationToken cancellation)
    {
        for (var attempt = 1; ; attempt++)
        {
            var answer = await request.Prompts.CredentialsAsync(new(request.Profile.Endpoint, attempt), cancellation) ?? throw new ConnectionFailedException(FailureKind.Cancelled);
            if (answer == new Credentials("jana", Password)) return;
        }
    }

    private FilesController Make(LoginBroker? signedIn = null, ConnectionProfile? profile = null, FilesController? previous = null) => new(profile ?? _profile, new(async (request, _, cancellation) =>
    {
        await LogInAsync(request, cancellation);
        var files = new FakeFiles(_server);
        lock (_opened) _opened.Add(files);
        return files;
    }, _secrets, _ui.Install()) { SignedIn = signedIn, Previous = previous, Time = _time, ReconnectDelays = [TimeSpan.FromSeconds(1)] });

    private void Connect(IRemoteConnection connection)
    {
        connection.Login.PendingChanged += () =>
        {
            if (connection.Login.Pending is not SessionPrompt.Login login) return;
            _questions++;
            connection.Login.Answer(login, new("jana", Password));
        };
        connection.Connect();
        _ui.Until("připojení", () => connection.State is SessionState.Connected);
    }

    private FilesController Connected()
    {
        var controller = Make();
        Connect(controller);
        UntilListed(controller, Home);
        return controller;
    }

    private void UntilListed(FilesController controller, string path) => _ui.Until($"složka {path}", () => controller is { IsListing: false } && controller.Folder?.Path == path);
    private void Until(Task task) => _ui.Until("práce", () => task.IsCompleted);

    [Fact]
    public void StartsAtHomeAndWalksAround()
    {
        _server.Folder($"{Home}/web").Folder($"{Home}/web/css").Link($"{Home}/odkaz", "/home");
        var controller = Connected();
        Assert.Equal((false, true), (controller.CanGoBack, controller.CanGoUp));
        controller.Open($"{Home}/web/css");
        UntilListed(controller, $"{Home}/web/css");
        controller.Up();
        UntilListed(controller, $"{Home}/web");
        controller.GoTo("../odkaz");
        UntilListed(controller, "/home");
        controller.GoTo("~/web");
        UntilListed(controller, $"{Home}/web");
        foreach (var path in new[] { "/home", $"{Home}/web", $"{Home}/web/css", Home })
        {
            Assert.True(controller.CanGoBack);
            controller.Back();
            UntilListed(controller, path);
        }
        Assert.False(controller.CanGoBack);
        controller.Open("/");
        UntilListed(controller, "/");
        Assert.False(controller.CanGoUp);
    }

    [Fact]
    public void AFolderThatCannotBeOpenedLeavesThePreviousOne()
    {
        var controller = Connected();
        controller.GoTo("/není");
        _ui.Until("chyba", () => controller.Problem is not null);
        Assert.Equal((RemoteFileProblem.NotFound.Text(), Home, false), (controller.Problem, controller.Folder!.Path, controller.CanGoBack));
        controller.Refresh();
        UntilListed(controller, Home);
        Assert.Null(controller.Problem);
    }

    /// <summary>Pomalý výpis staré složky nesmí přepsat novou.</summary>
    [Fact]
    public void OnlyTheLastListingCounts()
    {
        _server.Folder("/pomalá").Folder("/rychlá");
        var controller = Connected();
        var release = new TaskCompletionSource();
        _server.Before = (what, _) => what == "list /pomalá" ? release.Task : Task.CompletedTask;
        controller.Open("/pomalá");
        controller.Open("/rychlá");
        UntilListed(controller, "/rychlá");
        release.SetResult();
        _ui.Settle();
        Assert.Equal("/rychlá", controller.Folder!.Path);
    }

    [Fact]
    public void ChangesShowUpInTheListing()
    {
        _server.File($"{Home}/a").Folder($"{Home}/plná").File($"{Home}/plná/b");
        var controller = Connected();
        IEnumerable<string> Titles() => controller.Folder!.Items.Select(item => item.Title);
        Until(controller.CreateFolderAsync("nová"));
        _ui.Until("nová složka", () => Titles().SequenceEqual(["nová", "plná", "a"]));
        Until(controller.RenameAsync(controller.Folder!.Items[2], "c"));
        _ui.Until("přejmenování", () => Titles().SequenceEqual(["nová", "plná", "c"]));

        // Smazání skončí u plné složky, ale co se povedlo, je vidět.
        var deleting = controller.DeleteAsync(controller.Folder!.Items, withContents: false);
        Until(deleting);
        Assert.Equal(RemoteFileProblem.NotEmpty, Assert.IsType<RemoteFileException>(deleting.Exception!.InnerException).Problem);
        _ui.Until("část smazaná", () => Titles().SequenceEqual(["plná", "c"]));
        Until(controller.DeleteAsync(controller.Folder!.Items, withContents: true));
        _ui.Until("prázdno", () => !Titles().Any());
    }

    [Fact]
    public void AnUploadedFileShowsUp()
    {
        var local = Path.GetTempFileName();
        try
        {
            var controller = Connected();
            controller.Queue.Upload([local], Home);
            _ui.Until("soubor ve výpisu", () => controller.Folder!.Items.Any(item => item.Title == Path.GetFileName(local)));
        }
        finally { File.Delete(local); }
    }

    /// <summary>Po výpadku se spojení obnoví samo, ve stejné složce a bez ptaní.</summary>
    [Fact]
    public void AnOutageKeepsTheFolder()
    {
        _server.Folder("/data");
        var controller = Connected();
        controller.Open("/data");
        UntilListed(controller, "/data");
        _opened[0].Lose();
        _ui.Until("obnovování", () => controller.State is SessionState.Reconnecting);
        Assert.Equal("/data", controller.Folder!.Path);
        _ui.Until("čekání na další pokus", () => _time.TimerCount > 0);
        _time.Advance(1);
        _ui.Until("nové spojení", () => controller.State is SessionState.Connected);
        UntilListed(controller, "/data");
        Assert.Equal((2, 1, true), (_opened.Count, _questions, controller.CanGoBack));
        _ui.Until("úklid", () => _opened[0].IsDisposed);

        // Druhý výpadek hned po prvním už pokus nemá.
        _opened[1].Lose();
        _ui.Until("konec", () => controller.State is SessionState.Ended { Reason.Kind: EndKind.ConnectionLost });
        Assert.Throws<RemoteFileException>(() => controller.IsEmptyAsync(new("/", new("data", RemoteKind.Folder, 0, null, 0))).GetAwaiter().GetResult());
    }

    /// <summary>Připojení se v seznamu mezitím upravilo, takže ho okno vymění. Co ještě čeká, nesmí potichu zmizet.</summary>
    [Theory, InlineData("nas.local", "jana", true), InlineData("nas.local", "petr", false), InlineData("jiny.local", "jana", false)]
    public void WaitingTransfersFollowTheSameAccount(string host, string username, bool isKept)
    {
        var local = Path.GetTempFileName();
        try
        {
            var old = Connected();
            old.CloseAsync();
            old.Queue.Upload([local], Home);
            var waiting = old.Queue.Items[0];
            Assert.Equal(TransferState.Waiting, waiting.State);
            var next = Make(profile: _profile with { Name = "Jinak", Host = host, Username = username }, previous: old);
            Assert.Equal((isKept, isKept ? TransferState.Waiting : TransferState.Cancelled), (next.Queue == old.Queue, waiting.State));
            if (!isKept) return;
            Connect(next);
            _ui.Until("přenos", () => waiting.State == TransferState.Done);
            _ui.Until("soubor ve výpisu", () => next.Folder?.Items.Any(item => item.Title == Path.GetFileName(local)) == true);
        }
        finally { File.Delete(local); }
    }

    /// <summary>Zavření hlavního okna by odpojilo i soubory, které se zrovna nepřenášejí.</summary>
    [Fact]
    public void ConnectedFilesCountWithoutATransfer()
    {
        var local = Path.GetTempFileName();
        try
        {
            Assert.False(Make().IsRunning());
            var controller = Connected();
            Assert.Equal((false, true), (controller.Queue.IsActive, controller.IsRunning()));
            TestUi.Block(controller.CloseAsync());
            Assert.False(controller.IsRunning());
            // Odpojené, ale přenos ještě čeká.
            controller.Queue.Upload([local], Home);
            Assert.Equal((false, true), (controller.IsBusy, controller.IsRunning()));
            controller.Queue.CancelAll();
            Assert.False(controller.IsRunning());
        }
        finally { File.Delete(local); }
    }

    [Fact]
    public void ClosingEndsEverything()
    {
        var controller = Connected();
        Assert.True(TestUi.Block(controller.CloseAsync()));
        Assert.IsType<SessionState.Idle>(controller.State);
        Assert.True(_opened[0].IsDisposed);
        _ui.Settle();
        Assert.Single(_opened);
    }

    // Přihlášení z otevřeného terminálu

    private TerminalController Terminal()
    {
        var terminal = new TerminalController(_profile, new(async (request, _, _, cancellation) =>
        {
            await LogInAsync(request, cancellation);
            return new FakeTerminal();
        }, _secrets, _ui.Install()) { Time = _time });
        Connect(terminal);
        Assert.Equal(1, _questions);
        return terminal;
    }

    /// <summary>Heslo zadané v terminálu se nikam neuložilo, a přesto se na ně okno se soubory neptá.</summary>
    [Fact]
    public void TheLoginOfATerminalIsRepeated()
    {
        var terminal = Terminal();
        Connect(Make(terminal.Login));
        Assert.Equal(1, _questions);
        Assert.Null(_secrets.Load(_profile.Id));
    }

    /// <summary>Připojení mezitím vede jinam nebo k jinému účtu, takže heslo z terminálu pro něj neplatí.</summary>
    [Theory, InlineData("jiny.local", "jana"), InlineData("nas.local", "petr")]
    public void TheLoginOfATerminalIsNotSentElsewhere(string host, string username)
    {
        var terminal = Terminal();
        var controller = Make(terminal.Login, _profile with { Host = host, Username = username });
        controller.Connect();
        _ui.Until("otázka", () => controller.Login.Pending is SessionPrompt.Login { Request.Attempt: 1 });
        controller.CloseAsync();
    }

    [Fact]
    public void OnlySshHasFiles() => Assert.Throws<ArgumentException>(() => Make(profile: _profile with { Kind = ProfileKind.Windows }));
}
