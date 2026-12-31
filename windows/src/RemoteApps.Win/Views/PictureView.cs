using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RemoteApps.Kit;
using RemoteApps.Win.Platform;
using Rfb.Core.Desktop;

namespace RemoteApps.Win.Views;

/// <summary>Obraz vzdáleného počítače, jeho kurzor a vstup z myši.</summary>
public sealed class PictureView : FrameworkElement
{
    /// <summary>O kolik přiblíží jeden zoubek kolečka s Ctrl.</summary>
    private const double ZoomPerNotch = 1.2;

    private readonly Viewport _viewport = new();
    private readonly DamageRegion _damage = new();
    private SessionController? _controller;
    private WriteableBitmap? _bitmap;
    private bool _isRendering;
    private TimeSpan? _lastFrame;
    private PointerButtons _buttons;
    private ViewPoint _pointer;
    /// <summary>Kurzor vyrobený z tvaru z druhé strany a z čeho vznikl; po výměně se musí uvolnit.</summary>
    private Cursor? _remoteCursor;
    private (CursorImage Image, double Scale)? _cursorSource;
    private bool _isLive;

    public PictureView()
    {
        FocusVisualStyle = null;
        ClipToBounds = true;
    }

    /// <summary>Obraz se nevešel do paměti.</summary>
    public event Action? PictureTooLarge;

    public ZoomMode ZoomMode => _viewport.Mode;
    public event Action? ZoomModeChanged;

    /// <summary>Relace je připojená, takže obraz přijímá vstup.</summary>
    public bool IsLive
    {
        get => _isLive;
        set
        {
            _isLive = value;
            Focusable = value;
            if (!value) ForgetButtons();
            UpdateCursor();
        }
    }

    /// <summary>Jestli ukazatel leží úplně nahoře a nic se netáhne.</summary>
    public bool IsPointerAtTop => IsMouseOver && _buttons == PointerButtons.None && _pointer.Y < 2;

    public void Attach(SessionController controller)
    {
        Detach();
        _controller = controller;
        _viewport.Enlarges = controller.Profile.Kind != ProfileKind.Windows;
        controller.LayoutChanged += OnLayoutChanged;
        controller.PictureChanged += OnPictureChanged;
        controller.CursorChanged += OnCursorChanged;
    }

    public void Detach()
    {
        if (_controller is { } old)
        {
            old.LayoutChanged -= OnLayoutChanged;
            old.PictureChanged -= OnPictureChanged;
            old.CursorChanged -= OnCursorChanged;
        }
        _controller = null;
        IsLive = false;
        _damage.Clear();
        StopRendering();
    }

    public void SetZoom(ZoomMode mode)
    {
        _viewport.SetMode(mode);
        Redraw();
        ZoomModeChanged?.Invoke();
    }

    // Obraz

    private void OnLayoutChanged(DesktopLayout layout)
    {
        if (layout.Size.IsEmpty)
        {
            _bitmap = null;
        }
        else if (_bitmap is null || _bitmap.PixelWidth != layout.Size.Width || _bitmap.PixelHeight != layout.Size.Height)
        {
            // Starý obraz pustit dřív, než se vyrobí nový; dva velké vedle sebe se nemusí vejít.
            _bitmap = null;
            try
            {
                _bitmap = new(layout.Size.Width, layout.Size.Height, 96, 96, PixelFormats.Bgr32, null);
            }
            catch (Exception error) when (error is OutOfMemoryException or OverflowException or COMException or ArgumentException)
            {
                ErrorLog.Write(error);
                PictureTooLarge?.Invoke();
            }
        }
        _viewport.ContentSize = layout.Size;
        _damage.Clear();
        _damage.Add(new PixelRect(layout.Size));
        StartRendering();
        Redraw();
    }

    private void OnPictureChanged(DamageRegion damage)
    {
        // Kopíruje se až se snímkem, takže příval změn nezdrží vstup.
        _damage.Add(damage);
        StartRendering();
    }

    private void StartRendering()
    {
        if (_isRendering) return;
        _isRendering = true;
        _lastFrame = null;
        CompositionTarget.Rendering += OnRendering;
    }

    /// <summary>Odběr snímků drží WPF v neustálém překreslování, proto jen když je co dělat.</summary>
    private void StopRendering()
    {
        if (!_isRendering) return;
        _isRendering = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        CopyDamage();
        var time = ((RenderingEventArgs)e).RenderingTime;
        var elapsed = time - (_lastFrame ?? time);
        _lastFrame = time;
        if (!IsAtPannableEdge) StopRendering();
        else if (_viewport.EdgePan(_pointer, elapsed))
        {
            Redraw();
            _controller?.SendPointer(_viewport.ToPointer(_pointer), _buttons);
        }
    }

    private bool IsAtPannableEdge => _isLive && IsMouseOver && _viewport.EdgePanVelocity(_pointer) != default;

    private void CopyDamage()
    {
        if (!_damage.IsEmpty && _bitmap is { } bitmap && _controller?.Session is { } session)
        {
            // Na uvolnění bitmapy se čeká dřív, než se zastaví dekodér v jádře.
            bitmap.Lock();
            try { session.ReadPicture((pixels, stride, size) => Copy(bitmap, _damage, pixels, stride, size)); }
            finally { bitmap.Unlock(); }
        }
        _damage.Clear();
    }

    private static unsafe void Copy(WriteableBitmap bitmap, DamageRegion damage, ReadOnlySpan<byte> pixels, int stride, PixelSize size)
    {
        // Jádro už má jiné rozložení; událost o něm je na cestě a překreslí všechno.
        if (size.Width != bitmap.PixelWidth || size.Height != bitmap.PixelHeight) return;
        var bounds = new PixelRect(size);
        foreach (var rectangle in damage.Rectangles)
        {
            var area = rectangle.Intersection(bounds);
            if (area.IsEmpty) continue;
            var length = area.Width * 4;
            for (var y = area.Y; y < area.MaxY; y++)
            {
                var target = (byte*)bitmap.BackBuffer + (long)y * bitmap.BackBufferStride + area.X * 4;
                pixels.Slice(checked(y * stride + area.X * 4), length).CopyTo(new(target, length));
            }
            bitmap.AddDirtyRect(new(area.X, area.Y, area.Width, area.Height));
        }
    }

    /// <summary>Změnila se poloha nebo měřítko obrazu, ne jeho obsah.</summary>
    private void Redraw()
    {
        // Celé pixely se nesmějí rozmazat, zmenšený obraz naopak bez průměrování drobný text ztratí.
        RenderOptions.SetBitmapScalingMode(this, Math.Abs(_viewport.Magnification - 1) < 0.001 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        InvalidateVisual();
        UpdateCursor();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        // Pozadí je i pod obrazem: bez něj by okraje nepřijímaly myš.
        drawing.DrawRectangle(Brushes.Black, null, new(RenderSize));
        if (_bitmap is null) return;
        var frame = _viewport.DrawFrame;
        drawing.DrawImage(_bitmap, new(frame.X, frame.Y, frame.Width, frame.Height));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _viewport.DeviceScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        _viewport.ViewSize = new(sizeInfo.NewSize.Width, sizeInfo.NewSize.Height);
        Redraw();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _viewport.DeviceScale = newDpi.DpiScaleX;
        Redraw();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    // Kurzor

    private void OnCursorChanged(CursorState state) => UpdateCursor();

    private void UpdateCursor()
    {
        var state = _controller?.Cursor;
        if (!_isLive || state is null || (state.IsVisible && state.Image is null)) SetCursor(Cursors.Arrow, null);
        else if (!state.IsVisible) SetCursor(Cursors.None, null);
        else
        {
            var source = (state.Image!, RemoteCursor.Scale(state.Image!, _viewport.Magnification));
            if (source != _cursorSource) SetCursor(RemoteCursor.Create(source.Item1, source.Item2) ?? Cursors.Arrow, source);
        }
    }

    private void SetCursor(Cursor cursor, (CursorImage, double)? source)
    {
        var old = _remoteCursor;
        _cursorSource = source;
        _remoteCursor = source is null || cursor == Cursors.Arrow || cursor == Cursors.None ? null : cursor;
        Cursor = cursor;
        // Až teď: kurzor, který je zrovna vidět, se uvolnit nesmí.
        old?.Dispose();
    }

    // Myš

    private static PointerButtons Button(MouseButton button) => button switch
    {
        MouseButton.Left => PointerButtons.Left,
        MouseButton.Right => PointerButtons.Right,
        MouseButton.Middle => PointerButtons.Middle,
        _ => PointerButtons.None,
    };

    private void SendPointer(MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        _pointer = new(position.X, position.Y);
        _controller?.SendPointer(_viewport.ToPointer(_pointer), _buttons);
        if (IsAtPannableEdge) StartRendering();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (!_isLive) return;
        Focus();
        e.Handled = true;
        if (Button(e.ChangedButton) is not (var button and not PointerButtons.None)) return;
        _buttons |= button;
        CaptureMouse();
        SendPointer(e);
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        var button = Button(e.ChangedButton);
        if ((_buttons & button) == 0) return;
        e.Handled = true;
        _buttons &= ~button;
        SendPointer(e);
        if (_buttons == PointerButtons.None) ReleaseMouseCapture();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        // Přejezd přes okno v pozadí nemá na druhé straně nic dělat.
        if (_isLive && Window.GetWindow(this)?.IsActive == true) SendPointer(e);
    }

    /// <summary>Uvolnění tlačítka by se sem už nedostalo.</summary>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_buttons == PointerButtons.None) return;
        _buttons = PointerButtons.None;
        _controller?.SendPointer(_viewport.ToPointer(_pointer), _buttons);
    }

    /// <summary>Tlačítka pustila relace sama (ztráta fokusu, odpojení).</summary>
    public void ForgetButtons()
    {
        _buttons = PointerButtons.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    /// <summary>Kolečko: <paramref name="x"/> doprava a <paramref name="y"/> od sebe, v zoubcích.</summary>
    /// <returns>False, když ukazatel nad obrazem není.</returns>
    public bool Scroll(Point screen, double x, double y, bool zooms)
    {
        if (!_isLive || !IsMouseOver) return false;
        var position = PointFromScreen(screen);
        _pointer = new(position.X, position.Y);
        if (!zooms)
        {
            // Kladný posun na Macu ukazuje, co je nahoře a vlevo.
            _controller?.SendScroll(_viewport.ToPointer(_pointer), new(-x, y, IsPrecise: false));
        }
        else if (y != 0)
        {
            _viewport.Zoom(Math.Pow(ZoomPerNotch, y), _pointer);
            Redraw();
            ZoomModeChanged?.Invoke();
        }
        return true;
    }

    /// <summary>Text, který nevznikl po klávesách: panel emoji, vstup rukou.</summary>
    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (!_isLive || string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl)) return;
        _controller?.SendText(e.Text);
        e.Handled = true;
    }
}
