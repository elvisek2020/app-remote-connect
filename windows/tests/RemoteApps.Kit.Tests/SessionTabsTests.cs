using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public sealed class SessionTabsTests
{
    private readonly SessionTabs _tabs = new();
    private readonly Dictionary<Guid, string> _names = [];
    private int _changes;

    public SessionTabsTests() => _tabs.Changed += () => _changes++;

    private TabId Session(string name)
    {
        if (_names.FirstOrDefault(pair => pair.Value == name).Key is var known && known != Guid.Empty) return new(known, TabKind.Session);
        var id = Guid.NewGuid();
        _names[id] = name;
        return new(id, TabKind.Session);
    }

    private TabId Files(string name) => Session(name) with { Kind = TabKind.Files };
    private string Name(TabId id) => _names[id.Connection] + (id.Kind == TabKind.Files ? "*" : "");

    private TabId Open(string name, TabPlace place = TabPlace.Tab)
    {
        var id = name.EndsWith('*') ? Files(name[..^1]) : Session(name);
        _tabs.Open(id, place);
        return id;
    }

    /// <summary>Záložky, aktivní v závorce; `_` je Přehled. Za svislítkem vlastní okna. Hvězdička jsou soubory.</summary>
    private string Shown
    {
        get
        {
            var tabs = _tabs.Tabs.Select(id => id == _tabs.Active ? $"[{Name(id)}]" : Name(id)).Prepend(_tabs.Active is null ? "[_]" : "_");
            return string.Join(' ', tabs) + (_tabs.Detached.Count > 0 ? " | " + string.Join(' ', _tabs.Detached.Select(Name)) : "");
        }
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(TabStatus.Connected, null, TabStatus.Connected)]
    [InlineData(null, TabStatus.Connected, TabStatus.Connected)]
    [InlineData(null, TabStatus.Ended, TabStatus.Ended)]
    [InlineData(TabStatus.Ended, TabStatus.Connected, TabStatus.Connected)]
    [InlineData(TabStatus.Failed, TabStatus.Asking, TabStatus.Asking)]
    [InlineData(TabStatus.Idle, TabStatus.Reconnecting, TabStatus.Reconnecting)]
    [InlineData(TabStatus.Connected, TabStatus.Asking, TabStatus.Connected)]
    [InlineData(TabStatus.Failed, TabStatus.Ended, TabStatus.Failed)]
    public void StatusOfAConnectionCountsItsFilesToo(TabStatus? session, TabStatus? files, TabStatus? expected) =>
        Assert.Equal(expected, TabStatuses.Of(session, files));

    [Fact]
    public void StartsWithTheOverview()
    {
        Assert.Equal("[_]", Shown);
        _tabs.Step(1);
        _tabs.Step(-1);
        _tabs.Select(null);
        Assert.Empty(_tabs.CloseTabs());
        Assert.Equal(0, _changes);
    }

    [Fact]
    public void NewTabsGoToTheEndAndShow()
    {
        foreach (var name in new[] { "a", "b", "c" }) Open(name);
        Assert.Equal("_ a b [c]", Shown);
        _tabs.Select(Session("a"));
        Open("d");
        Assert.Equal("_ a b c [d]", Shown);
        Assert.Equal(5, _changes);
    }

    [Fact]
    public void OpeningAnOpenOneOnlyShowsIt()
    {
        Open("a");
        Open("b");
        Assert.Equal(TabPlace.Tab, _tabs.Open(Session("a"), TabPlace.Tab));
        Assert.Equal("_ [a] b", Shown);
        // Volba „Ve vlastním okně“ platí až pro nově otevřené.
        Assert.Equal(TabPlace.Tab, _tabs.Open(Session("b"), TabPlace.Window));
        Assert.Equal("_ a [b]", Shown);
    }

    [Fact]
    public void ADetachedOneStaysInItsWindow()
    {
        Open("a");
        Open("w", TabPlace.Window);
        Assert.Equal("_ [a] | w", Shown);
        Assert.Equal(TabPlace.Window, _tabs.Open(Session("w"), TabPlace.Tab));
        Assert.Equal("_ [a] | w", Shown);
        _tabs.Select(Session("w"));
        Assert.Equal("_ [a] | w", Shown);
    }

    [Theory]
    [InlineData("a", "_ [b] c")]
    [InlineData("b", "_ a [c]")]
    [InlineData("c", "_ a [b]")]
    public void ClosingTheShownOneShowsItsNeighbour(string closed, string expected)
    {
        foreach (var name in new[] { "a", "b", "c" }) Open(name);
        _tabs.Select(Session(closed));
        _tabs.Close(Session(closed));
        Assert.Equal(expected, Shown);
    }

    [Fact]
    public void ClosingAHiddenOneKeepsTheShownOne()
    {
        foreach (var name in new[] { "a", "b", "c" }) Open(name);
        _tabs.Close(Session("a"));
        Assert.Equal("_ b [c]", Shown);
        _tabs.Select(null);
        _tabs.Close(Session("b"));
        Assert.Equal("[_] c", Shown);
    }

    [Fact]
    public void AfterTheLastTabComesTheOverview()
    {
        Open("a");
        _tabs.Close(Session("a"));
        Assert.Equal("[_]", Shown);
        // Podruhé už se nic neděje: okno hlásí konec i za relaci, kterou zavřela aplikace.
        var changes = _changes;
        _tabs.Close(Session("a"));
        Assert.Equal(changes, _changes);
    }

    [Fact]
    public void DetachingLeavesTheNeighbourAndComingBackShowsIt()
    {
        foreach (var name in new[] { "a", "b", "c" }) Open(name);
        _tabs.Select(Session("b"));
        Assert.True(_tabs.Detach(Session("b")));
        Assert.Equal("_ a [c] | b", Shown);
        Assert.False(_tabs.Detach(Session("b")));
        Assert.Equal(TabPlace.Window, _tabs.PlaceOf(Session("b")));
        Assert.True(_tabs.Attach(Session("b")));
        Assert.Equal("_ a c [b]", Shown);
        Assert.False(_tabs.Attach(Session("b")));
        Assert.False(_tabs.Attach(Session("x")));
        Assert.Null(_tabs.PlaceOf(Session("x")));
    }

    [Fact]
    public void ClosingAWindowDoesNotTouchTheTabs()
    {
        Open("a");
        Open("w", TabPlace.Window);
        _tabs.Close(Session("w"));
        Assert.Equal("_ [a]", Shown);
    }

    [Fact]
    public void FilesAreNextToTheirTerminal()
    {
        foreach (var name in new[] { "a", "b", "a*" }) Open(name);
        Assert.Equal("_ a [a*] b", Shown);
        // Zavírají se každý zvlášť.
        _tabs.Close(Session("a"));
        Assert.Equal("_ [a*] b", Shown);
        Open("a");
        Assert.Equal("_ a* [a] b", Shown);
        _tabs.Detach(Files("a"));
        _tabs.Select(Session("b"));
        _tabs.Attach(Files("a"));
        Assert.Equal("_ a [a*] b", Shown);
    }

    [Fact]
    public void AClickInTheTreeKeepsTheShownTab()
    {
        var connection = Session("a").Connection;
        Assert.Null(_tabs.TabOf(connection));
        foreach (var name in new[] { "a", "a*", "b" }) Open(name);
        // Z cizí záložky nebo z Přehledu na relaci.
        Assert.Equal(Session("a"), _tabs.TabOf(connection));
        _tabs.Select(null);
        Assert.Equal(Session("a"), _tabs.TabOf(connection));
        // Terminál i soubory téhož připojení zůstanou, když už jsou vidět.
        foreach (var shown in new[] { Files("a"), Session("a") })
        {
            _tabs.Select(shown);
            Assert.Equal(shown, _tabs.TabOf(connection));
        }
        // Co má vlastní okno, mezi záložkami není.
        _tabs.Detach(Session("a"));
        _tabs.Select(null);
        Assert.Equal(Files("a"), _tabs.TabOf(connection));
        _tabs.Detach(Files("a"));
        Assert.Null(_tabs.TabOf(connection));
    }

    [Fact]
    public void ClosingTheMainWindowCountsItsConnections()
    {
        foreach (var name in new[] { "a", "a*", "b*", "c" }) Open(name);
        Open("w", TabPlace.Window);
        Assert.Equal(3, _tabs.CountConnections(_ => true));
        Assert.Equal(2, _tabs.CountConnections(id => id.Kind == TabKind.Files));
        Assert.Equal(0, _tabs.CountConnections(_ => false));
    }

    /// <summary>Dvě rychlá připojení na stejnou adresu jsou dvě relace; uložením do seznamu se číslo nemění, takže ani záložka.</summary>
    [Fact]
    public void QuickConnectionsToOneAddressAreSeparate()
    {
        var (first, second) = (Quick(), Quick());
        _tabs.Open(new(first.Id, TabKind.Session), TabPlace.Tab);
        _tabs.Open(new(second.Id, TabKind.Session), TabPlace.Tab);
        Assert.Equal(2, _tabs.Tabs.Count);
        _tabs.Open(new(first.Id, TabKind.Files), TabPlace.Tab);
        Assert.Equal([first.Id, first.Id, second.Id], _tabs.Tabs.Select(id => id.Connection));

        static ConnectionProfile Quick() => QuickAddress.Parse("jana@server.example").Address!.Profile(ProfileKind.Ssh);
    }

    [Theory]
    [InlineData("a", 2, "_ b c [a]")]
    [InlineData("a", 99, "_ b c [a]")]
    [InlineData("c", 0, "_ [c] a b")]
    [InlineData("c", -5, "_ [c] a b")]
    [InlineData("b", 1, "_ a [b] c")]
    public void DraggingChangesTheOrder(string moved, int index, string expected)
    {
        foreach (var name in new[] { "a", "b", "c" }) Open(name);
        _tabs.Select(Session(moved));
        _tabs.Move(Session(moved), index);
        Assert.Equal(expected, Shown);
    }

    [Fact]
    public void DraggingSomethingElseDoesNothing()
    {
        Open("a");
        Open("w", TabPlace.Window);
        var changes = _changes;
        _tabs.Move(Session("w"), 0);
        _tabs.Move(Session("a"), 0);
        Assert.Equal(changes, _changes);
        Assert.Equal("_ [a] | w", Shown);
    }

    [Fact]
    public void SteppingGoesRoundThroughTheOverview()
    {
        Open("a");
        Open("b");
        List<string> seen = [];
        for (var step = 0; step < 4; step++)
        {
            _tabs.Step(1);
            seen.Add(Shown);
        }
        Assert.Equal(["[_] a b", "_ [a] b", "_ a [b]", "[_] a b"], seen);
        _tabs.Step(-1);
        Assert.Equal("_ a [b]", Shown);
    }

    /// <summary>Kdyby se zavíralo po jedné, sousední relace by se vždycky na chvíli probudila.</summary>
    [Fact]
    public void ClosingTheMainWindowClosesAllTabsAtOnce()
    {
        foreach (var name in new[] { "a", "b" }) Open(name);
        Open("w", TabPlace.Window);
        var changes = _changes;
        Assert.Equal([Session("a"), Session("b")], _tabs.CloseTabs());
        Assert.Equal("[_] | w", Shown);
        Assert.Equal(changes + 1, _changes);
    }

    // Stav na záložce

    private static readonly ConnectionProfile Server = ConnectionProfile.Create(ProfileKind.Ssh) with { Host = "server.example", Username = "jana" };

    private sealed class FakeConnection(SessionState state, LoginBroker? login = null) : IRemoteConnection
    {
        public ConnectionProfile Profile => Server;
        public LoginBroker Login { get; } = login ?? new(Server, new InMemorySecretStore(), new TestUi());
        public SessionState State => state;
        public bool IsBusy => false;
        public event Action<SessionState>? StateChanged { add { } remove { } }
        public event Action<SessionNotice>? Notice { add { } remove { } }
        public void Connect() { }
        public Task CloseAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => default;
    }

    [Fact]
    public void TheTabShowsTheState()
    {
        Assert.Equal(TabStatus.Idle, new FakeConnection(new SessionState.Idle()).Status());
        Assert.Equal(TabStatus.Connecting, new FakeConnection(new SessionState.Connecting(null)).Status());
        Assert.Equal(TabStatus.Connected, new FakeConnection(new SessionState.Connected()).Status());
        Assert.Equal(TabStatus.Reconnecting, new FakeConnection(new SessionState.Reconnecting(2)).Status());
        Assert.Equal(TabStatus.Failed, new FakeConnection(new SessionState.Failed(FailureKind.Unreachable)).Status());
        Assert.Equal(TabStatus.Ended, new FakeConnection(new SessionState.Ended(new(EndKind.RemoteClosed))).Status());
    }

    /// <summary>Stav se neukazuje jen barvou, takže dva různé nesmí mít stejný název.</summary>
    [Fact]
    public void EveryStateHasItsOwnName()
    {
        var titles = Enum.GetValues<TabStatus>().Select(status => status.Title()).ToList();
        Assert.Equal(titles.Count, titles.Distinct().Count());
        Assert.Equal("Připojeno", TabStatus.Connected.Title());
        Assert.Equal("Spojení spadlo, obnovuje se", TabStatus.Reconnecting.Title());
        Assert.Equal("Čeká na tebe", TabStatus.Asking.Title());
    }

    [Fact]
    public async Task AQuestionGoesBeforeTheState()
    {
        var ui = new TestUi();
        var login = new LoginBroker(Server, new InMemorySecretStore(), ui);
        var connection = new FakeConnection(new SessionState.Connecting(null), login);
        var answer = login.BeginAttempt(automatic: false, () => true).CredentialsAsync(new(Server.Endpoint, 1), CancellationToken.None).AsTask();
        ui.Until("otázka", () => login.Pending is not null);
        Assert.Equal(TabStatus.Asking, connection.Status());
        login.Answer((SessionPrompt.Login)login.Pending!, null);
        ui.Until("odpověď", () => answer.IsCompleted);
        Assert.Null(await answer);
        Assert.Equal(TabStatus.Connecting, connection.Status());
    }
}
