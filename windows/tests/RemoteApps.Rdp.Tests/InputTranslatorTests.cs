using RemoteApps.Kit;
using Rfb.Core.Desktop;

namespace RemoteApps.Rdp.Tests;

public class InputTranslatorTests
{
    private const ushort A = 0x04, C = 0x06, Tab = KeyUsage.Tab;
    private readonly InputTranslator _translator = new();

    private IReadOnlyList<RdpInput> Press(ushort usage, KeyPhase phase = KeyPhase.Down) => _translator.Key(new(usage, phase, null));
    private IReadOnlyList<RdpInput> Lift(ushort usage) => Press(usage, KeyPhase.Up);
    private static RdpInput Down(byte code, bool isExtended = false) => new RdpInput.Key(new(code, isExtended), true);
    private static RdpInput Up(byte code, bool isExtended = false) => new RdpInput.Key(new(code, isExtended), false);
    private static RdpInput Unicode(char unit, bool isDown) => new RdpInput.Unicode(unit, isDown);
    private static RdpInput Mouse(ushort flags, ushort x, ushort y, short wheel = 0) => new RdpInput.Mouse(flags, wheel, x, y);

    [Fact]
    public void KeysGoByPosition()
    {
        Assert.Equal([Down(0x1D)], Press(KeyUsage.LeftControl));
        Assert.Equal([Down(0x2E)], Press(C));
        Assert.Equal([Down(0x2E)], Press(C, KeyPhase.Repeat));
        Assert.Equal([], Press(C));
        Assert.Equal([], Press(KeyUsage.LeftControl, KeyPhase.Repeat));
        Assert.Equal([Up(0x2E)], Lift(C));
        Assert.Equal([], Lift(C));
        Assert.Equal([Up(0x1D)], Lift(KeyUsage.LeftControl));
        // Klávesa Windows, AltGr a pravý Ctrl jsou rozšířené.
        Assert.Equal([Down(0x5B, true)], Press(KeyUsage.LeftCommand));
        Assert.Equal([Down(0x38, true)], Press(KeyUsage.RightOption));
        Assert.Equal([Down(0x1D, true)], Press(KeyUsage.RightControl));
        // Neznámé klávesy nic nepošlou, ani při uvolnění.
        Assert.Equal([], Press(0x99));
        Assert.Equal([], Lift(0x99));
        // Opakování klávesy, o které nevíme, není stisk.
        Assert.Equal([], Press(A, KeyPhase.Repeat));
    }

    /// <summary>Pause se posílá celá při stisku a s Ctrl je z ní Break.</summary>
    [Fact]
    public void PauseAndBreakAreSentOnce()
    {
        Assert.Equal([new RdpInput.Pause()], Press(KeyUsage.Pause));
        Assert.Equal([], Press(KeyUsage.Pause, KeyPhase.Repeat));
        Assert.Equal([], Lift(KeyUsage.Pause));
        foreach (var control in new[] { KeyUsage.LeftControl, KeyUsage.RightControl })
        {
            Press(control);
            Assert.Equal([Down(0x46, true), Up(0x46, true)], Press(KeyUsage.Pause));
            Assert.Equal([], Lift(KeyUsage.Pause));
            Lift(control);
        }
        // Po Win+Pause už klávesa Windows nebyla stisknutá sama, takže se nabídka Start neotevře.
        Press(KeyUsage.LeftCommand);
        Press(KeyUsage.Pause);
        Assert.Equal([Up(0x5B, true)], _translator.ReleaseAll());
    }

    /// <summary>Co mapování zná jako klávesu Windows, musí jít na tutéž pozici zpátky.</summary>
    [Fact]
    public void EveryKeyComesBackToItsScanCode()
    {
        List<int> missing = [];
        foreach (var isExtended in new[] { false, true })
        {
            for (ushort code = 1; code < 0x80; code++)
            {
                if (KeyUsage.FromScanCode(code, isExtended) is not { } usage) continue;
                // Háček hlásí Num Lock a pravý Shift jako rozšířené, klávesnice ne. 0x54 je Alt+Print Screen.
                var expected = (code, isExtended) switch
                {
                    (0x45 or 0x36, true) => new Scancode((byte)code),
                    (0x54, false) => new(0x37, true),
                    _ => new((byte)code, isExtended),
                };
                if (Scancode.From(usage) is not { } back) missing.Add(code + (isExtended ? 0x100 : 0));
                else Assert.Equal(expected, back);
            }
        }
        // Pause a Ctrl+Pause.
        Assert.Equal([0x45, 0x146], missing);
    }

    [Fact]
    public void TextIsSentAsCharacters()
    {
        Assert.Equal([Unicode('ř', true), Unicode('ř', false), Down(0x1C), Up(0x1C), Down(0x0F), Up(0x0F)], InputTranslator.Text("ř\r\n\t"));
        Assert.Equal(4, InputTranslator.Text("😀").Count);
        Assert.DoesNotContain("ř", InputTranslator.Text("ř")[0].ToString());
    }

    [Fact]
    public void TwoKeysWithOneCodeAreReleasedOnce()
    {
        Assert.Equal([Down(0x2B)], Press(0x31));
        Assert.Equal([], Press(0x32));
        Assert.Equal([], Lift(0x31));
        Assert.Equal([Up(0x2B)], Lift(0x32));
    }

    [Fact]
    public void ReleaseAllLeavesNothingHeld()
    {
        _translator.Pointer(new(5, 5), PointerButtons.Left | PointerButtons.Middle);
        Press(KeyUsage.LeftControl);
        Press(A);
        Press(KeyUsage.LeftShift);
        Press(Tab);
        Assert.Equal([Mouse(0x1000, 5, 5), Mouse(0x4000, 5, 5), Up(0x0F), Up(0x1E), Up(0x2A), Up(0x1D)], _translator.ReleaseAll());
        Assert.Equal([], _translator.ReleaseAll());
        Assert.Equal([], Lift(A));
    }

    [Fact]
    public void LosingFocusDoesNotOpenMenus()
    {
        foreach (var (usage, code, isExtended) in new (ushort, byte, bool)[] { (KeyUsage.LeftOption, 0x38, false), (KeyUsage.LeftCommand, 0x5B, true) })
        {
            Press(usage);
            Assert.Equal([Down(0x1D), Up(0x1D), Up(code, isExtended)], _translator.ReleaseAll());
            Press(usage);
            Press(Tab);
            Assert.Equal([Up(0x0F), Up(code, isExtended)], _translator.ReleaseAll());
            // Vědomé stisknutí nabídku otevře.
            Assert.Equal([Down(code, isExtended), Up(code, isExtended)], [.. Press(usage), .. Lift(usage)]);
        }
    }

    [Fact]
    public void HeldKeysArePressedAgainAfterSynchronizing()
    {
        Press(KeyUsage.LeftShift);
        Press(A);
        Assert.Equal([Down(0x2A), Down(0x1E)], _translator.PressHeldAgain());
        Assert.Equal([Up(0x1E)], Lift(A));
    }

    [Fact]
    public void Pointer()
    {
        Assert.Equal([Mouse(0x0800, 10, 20), Mouse(0x9000, 10, 20)], _translator.Pointer(new(10.7, 20), PointerButtons.Left));
        Assert.Equal([], _translator.Pointer(new(10.7, 20), PointerButtons.Left));
        Assert.Equal([Mouse(0x1000, 10, 20), Mouse(0xA000, 10, 20)], _translator.Pointer(new(10, 20), PointerButtons.Right));
        // Tlačítka, která tahle verze nezná, se přejdou.
        Assert.Equal([Mouse(0x2000, 10, 20)], _translator.Pointer(new(10, 20), (PointerButtons)8));
        Assert.Equal([Mouse(0x0800, 0, 65535)], _translator.Pointer(new(double.NaN, 1e9), PointerButtons.None));
    }

    [Fact]
    public void Scrolling()
    {
        var origin = new PixelPoint(0, 0);
        _translator.Pointer(origin, PointerButtons.None);
        Assert.Equal([Mouse(0x0200, 0, 0, 120)], _translator.Scroll(origin, new(0, 1, false)));
        Assert.Equal([Mouse(0x0200, 0, 0, -120)], _translator.Scroll(origin, new(0, -1, false)));
        Assert.Equal([Mouse(0x0400, 0, 0, -120)], _translator.Scroll(origin, new(1, 0, false)));
        Assert.Equal([Mouse(0x0200, 0, 0, 240), Mouse(0x0200, 0, 0, 120)], _translator.Scroll(origin, new(0, 3, false)));
        // Malé kroky se sečtou, na dvojnásobném měřítku jich je potřeba dvakrát tolik.
        Assert.Equal([], _translator.Scroll(origin, new(0, 6.25, true)));
        Assert.Equal([Mouse(0x0200, 0, 0, 30)], _translator.Scroll(origin, new(0, 6.25, true)));
        _translator.Scale = 2;
        Assert.Equal([], _translator.Scroll(origin, new(0, 12.5, true)));
        Assert.Equal([Mouse(0x0200, 0, 0, 30)], _translator.Scroll(origin, new(0, 12.5, true)));
        Assert.Equal([], _translator.Scroll(origin, new(double.NaN, 1, false)));
    }
}
