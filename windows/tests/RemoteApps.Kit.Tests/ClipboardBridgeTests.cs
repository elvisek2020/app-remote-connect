using Rfb.Core.Desktop;

namespace RemoteApps.Kit.Tests;

public sealed class ClipboardBridgeTests
{
    private readonly TestUi _ui = new();
    private readonly ManualTime _time = new();
    private readonly FakeClipboard _local = new();
    private readonly FakeSession _session = new();
    private readonly ClipboardBridge _bridge;

    public ClipboardBridgeTests()
    {
        _local.Copy("z doby před připojením");
        _bridge = new(_local, _session, _ui, _time);
    }

    private void Tick()
    {
        _time.Advance(0.4);
        _ui.Settle(15);
    }

    private void Receive(string text, bool isConfidential = false)
    {
        var expected = _session.FetchCount + 1;
        _session.Copy(text, isConfidential);
        _ui.Until("stažení", () => _session.FetchCount == expected);
        _ui.Settle(15);
    }

    [Fact]
    public void GoesBothWaysOnlyWhileFocused()
    {
        _bridge.SetActive(true);
        Tick();
        Assert.Empty(_session.SentClipboard);
        _local.Copy("odsud");
        Tick();
        Assert.Equal([new("odsud", false)], _session.SentClipboard);
        Receive("odtamtud");
        Assert.Equal(new("odtamtud", false), _local.Content);

        _bridge.SetActive(false);
        _session.Copy("bez fokusu");
        _local.Copy("místní bez fokusu");
        Tick();
        Assert.Equal(1, _session.FetchCount);
        Assert.Single(_session.SentClipboard);
        // Místní kopie je novější než to, co čekalo na druhé straně.
        _bridge.SetActive(true);
        Tick();
        Assert.Equal("místní bez fokusu", _session.SentClipboard[^1].Text);
        Assert.Equal("místní bez fokusu", _local.Content!.Text);
    }

    [Fact]
    public void PendingRemoteTextArrivesWithTheFocus()
    {
        _session.Copy("čekalo");
        _ui.Settle(15);
        Assert.Equal(0, _session.FetchCount);
        _bridge.SetActive(true);
        _ui.Until("příjem", () => _local.Content!.Text == "čekalo");
    }

    [Fact]
    public void OwnWritesDoNotBounceBack()
    {
        _bridge.SetActive(true);
        Receive("a\nb");
        for (var i = 0; i < 5; i++) Tick();
        Assert.Empty(_session.SentClipboard);
        // Správce schránky tentýž text uložil znovu; na Macu by přepsal formátovanou předlohu.
        _local.Copy("a\r\nb");
        Tick();
        Assert.Empty(_session.SentClipboard);
    }

    [Fact]
    public void AnEchoFromTheMacDoesNotOverwriteTheOriginal()
    {
        _bridge.SetActive(true);
        _local.Copy("a\r\nb");
        Tick();
        var count = _local.ChangeCount;
        Receive("a\nb");
        Assert.Equal(count, _local.ChangeCount);
        // Když je tady mezitím něco jiného, tentýž text z Macu se zapíše.
        _local.Copy(null);
        Tick();
        Receive("a\nb");
        Assert.Equal("a\r\nb", _local.Content!.Text);
        Assert.Single(_session.SentClipboard);
    }

    [Fact]
    public void ALocalCopyAfterARemoteChangeIsSentEvenWhenItRepeats()
    {
        _bridge.SetActive(true);
        _local.Copy("A");
        Tick();
        _bridge.SetActive(false);
        _session.Copy("B");
        _ui.Settle(15);
        _local.Copy("A");
        _bridge.SetActive(true);
        Assert.Equal(["A", "A"], _session.SentClipboard.Select(text => text.Text));
    }

    [Fact]
    public void ConvertsLineEndings()
    {
        _bridge.SetActive(true);
        _local.Copy("a\r\nb\rc\nd\r\n");
        Tick();
        Assert.Equal("a\nb\nc\nd\n", _session.SentClipboard[^1].Text);
        Receive("x\ny\r\nz\r");
        Assert.Equal("x\r\ny\r\nz\r\n", _local.Content!.Text);
    }

    [Fact]
    public void ConfidentialTextStaysWhereItIs()
    {
        _bridge.SetActive(true);
        _local.Copy("tajné", isConfidential: true);
        Tick();
        Assert.Empty(_session.SentClipboard);
        Receive("taky tajné", isConfidential: true);
        Assert.Equal("tajné", _local.Content!.Text);
    }

    /// <summary>Snímek obrazovky nebo soubory zkopírované tady jsou novější než text, který čekal na Macu.</summary>
    [Fact]
    public void ALocalImageIsNotOverwrittenByOlderRemoteText()
    {
        _bridge.SetActive(true);
        Receive("starší");
        _bridge.SetActive(false);
        _session.Copy("čeká na Macu");
        _ui.Settle(15);
        _local.Copy(null);
        _bridge.SetActive(true);
        Tick();
        Assert.Null(_local.Content);
        // Mac už „starší“ nemá, takže se tentýž text pošle.
        _local.Copy("starší");
        Tick();
        Assert.Equal("starší", Assert.Single(_session.SentClipboard).Text);
    }

    [Fact]
    public void LimitsTheLength()
    {
        _bridge.SetActive(true);
        var limit = new string('č', ClipboardBridge.MaximumBytes / 2);
        _local.Copy(limit);
        Tick();
        Assert.Single(_session.SentClipboard);
        _local.Copy(limit + "a");
        Tick();
        _local.Copy("");
        Tick();
        _local.Copy(null);
        Tick();
        Assert.Single(_session.SentClipboard);
        Receive(limit + "a");
        Assert.Null(_local.Content);
        Receive("");
        Assert.Null(_local.Content);
        Receive(limit);
        Assert.Equal(limit, _local.Content!.Text);
    }

    [Fact]
    public void ALocalCopyDuringDownloadWins()
    {
        _bridge.SetActive(true);
        var gate = new TaskCompletionSource<ClipboardText?>();
        _session.Fetch = _ => gate.Task;
        _session.Announce();
        _ui.Until("stahování", () => _session.FetchCount == 1);
        _local.Copy("místní");
        gate.SetResult(new("vzdálené", false));
        _ui.Settle(15);
        Assert.Equal("místní", _local.Content!.Text);
        Tick();
        Assert.Equal("místní", Assert.Single(_session.SentClipboard).Text);
    }

    [Fact]
    public void OnlyTheLatestRemoteTextIsWritten()
    {
        _bridge.SetActive(true);
        var gate = new TaskCompletionSource<ClipboardText?>();
        _session.Fetch = _ => gate.Task;
        _session.Announce();
        _ui.Until("stahování", () => _session.FetchCount == 1);
        _session.Copy("nové");
        _ui.Settle(15);
        Assert.Equal(1, _session.FetchCount);
        var count = _local.ChangeCount;
        gate.SetResult(new("staré", false));
        _ui.Until("nové", () => _local.Content!.Text == "nové");
        Assert.Equal(count + 2, _local.ChangeCount);
    }

    [Fact]
    public void LosingFocusDuringDownloadPostponesIt()
    {
        _bridge.SetActive(true);
        var gate = new TaskCompletionSource<ClipboardText?>();
        _session.Fetch = _ => gate.Task;
        _session.Announce();
        _ui.Until("stahování", () => _session.FetchCount == 1);
        _bridge.SetActive(false);
        gate.SetResult(new("vzdálené", false));
        _ui.Settle(15);
        Assert.Equal("z doby před připojením", _local.Content!.Text);
        _bridge.SetActive(true);
        _ui.Until("příjem", () => _local.Content!.Text == "vzdálené");
    }

    [Fact]
    public void ABusyClipboardIsTriedAgain()
    {
        _bridge.SetActive(true);
        _local.Copy("odsud");
        _local.IsBusy = true;
        Tick();
        Assert.Empty(_session.SentClipboard);
        _local.IsBusy = false;
        Tick();
        Assert.Single(_session.SentClipboard);

        _local.IsBusy = true;
        Receive("odtamtud");
        Assert.Equal("odsud", _local.Content!.Text);
        _local.IsBusy = false;
        Tick();
        Assert.Equal("odtamtud", _local.Content!.Text);
    }

    [Fact]
    public void AFailedDownloadIsIgnored()
    {
        _bridge.SetActive(true);
        _session.Fetch = _ => throw new IOException();
        _session.Announce();
        _ui.Until("pokus", () => _session.FetchCount == 1);
        _ui.Settle(15);
        Receive("příště");
        Assert.Equal("příště", _local.Content!.Text);
    }

    [Fact]
    public void NothingHappensAfterStopping()
    {
        _bridge.SetActive(true);
        var gate = new TaskCompletionSource<ClipboardText?>();
        _session.Fetch = _ => gate.Task;
        _session.Announce();
        _ui.Until("stahování", () => _session.FetchCount == 1);
        _bridge.Stop();
        gate.SetResult(new("pozdě", false));
        _local.Copy("po konci");
        _bridge.SetActive(true);
        Tick();
        Assert.Equal("po konci", _local.Content!.Text);
        Assert.Empty(_session.SentClipboard);
        Assert.False(_session.HasListeners);
        Assert.Equal(0, _time.TimerCount);
    }
}
