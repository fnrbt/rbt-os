using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering.Composition;

namespace Avalonia.RbtOs;

/// <summary>
/// Single-window native rbt-os <see cref="IWindowImpl"/> backed directly by
/// <c>Surface/1</c> (<see cref="RbtOsFramebufferSurface"/>) and unified <c>OsChan</c>
/// scalar evdev input (<see cref="RbtOsInputMap"/>).
/// </summary>
public sealed class RbtOsTopLevelImpl : IWindowImpl
{
    private readonly IRbtOsSurfaceTransport _transport;
    private readonly RbtOsFramebufferSurface _fbSurface;
    private readonly Compositor _compositor;
    private readonly MouseDevice _mouse = new();
    private readonly IKeyboardDevice _keyboard;
    private readonly double _scaling;
    private IInputRoot? _inputRoot;
    private RbtOsInputMap? _inputMap;
    private Size _clientSize;
    private WindowState _windowState = WindowState.Normal;
    private bool _closed;

    public RbtOsTopLevelImpl(
        IRbtOsSurfaceTransport transport,
        Compositor compositor,
        double scaling = 1.0)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _compositor = compositor ?? throw new ArgumentNullException(nameof(compositor));
        _scaling = scaling;
        _keyboard = AvaloniaLocator.Current.GetService<IKeyboardDevice>() ?? new KeyboardDevice();

        var info = _transport.Info;
        _clientSize = new Size(info.Width / scaling, info.Height / scaling);
        _fbSurface = new RbtOsFramebufferSurface(_transport, scaling);
        _screens = new RbtOsScreenImpl(new PixelRect(0, 0, (int)info.Width, (int)info.Height), scaling);

        Handle = new PlatformHandle(new IntPtr(unchecked((long)info.FbVa)), "rbt-os-surface");
        Surfaces = new IPlatformRenderSurface[] { _fbSurface };
    }

    public IPlatformHandle Handle { get; }
    public Size ClientSize => _clientSize;
    public Size? FrameSize => _clientSize;
    public double RenderScaling => _scaling;
    public double DesktopScaling => _scaling;
    public IPlatformRenderSurface[] Surfaces { get; }
    public Compositor Compositor => _compositor;
    public PixelPoint Position => PixelPoint.Origin;
    public Size MaxAutoSizeHint => _clientSize;
    public WindowTransparencyLevel TransparencyLevel => WindowTransparencyLevel.None;
    public AcrylicPlatformCompensationLevels AcrylicCompensationLevels => new(1.0, 1.0, 1.0);
    public bool IsClientAreaExtendedToDecorations => false;
    public bool NeedsManagedDecorations => false;
    public PlatformRequestedDrawnDecoration RequestedDrawnDecorations => PlatformRequestedDrawnDecoration.None;
    public PlatformAllowedWindowActions AllowedWindowActions => PlatformAllowedWindowActions.All;
    public bool WindowStateGetterIsUsable => true;
    public Thickness ExtendedMargins => default;
    public Thickness OffScreenMargin => default;
    public WindowState WindowState
    {
        get => _windowState;
        set
        {
            if (_windowState != value)
            {
                _windowState = value;
                WindowStateChanged?.Invoke(value);
            }
        }
    }

    public Action<RawInputEventArgs>? Input { get; set; }
    public Action<Rect>? Paint { get; set; }
    public Action<Size, WindowResizeReason>? Resized { get; set; }
    public Action<double>? ScalingChanged { get; set; }
    public Action<WindowTransparencyLevel>? TransparencyLevelChanged { get; set; }
    public Action? Closed { get; set; }
    public Action? LostFocus { get; set; }
    public Action<PixelPoint>? PositionChanged { get; set; }
    public Action? Deactivated { get; set; }
    public Action? Activated { get; set; }
    public Action<WindowState>? WindowStateChanged { get; set; }
    public Action? GotInputWhenDisabled { get; set; }
    public Func<WindowCloseReason, bool>? Closing { get; set; }
    public Action<bool>? ExtendClientAreaToDecorationsChanged { get; set; }
    public Action? DrawnDecorationsRequestChanged { get; set; }
    public Action<PlatformAllowedWindowActions>? AllowedWindowActionsChanged { get; set; }

    public IInputRoot? InputRoot => _inputRoot;
    public RbtOsInputMap? InputMap => _inputMap;
    public bool IsClosed => _closed;

    public void SetInputRoot(IInputRoot inputRoot)
    {
        _inputRoot = inputRoot;
        _inputMap = new RbtOsInputMap(
            inputRoot,
            onFocusChanged: focused =>
            {
                if (focused)
                    Activated?.Invoke();
                else
                {
                    LostFocus?.Invoke();
                    Deactivated?.Invoke();
                }
            },
            onCloseRequested: RequestClose);
    }

    /// <summary>
    /// Drains all currently queued <c>MSG_INPUT</c> words from the transport
    /// and dispatches them through Avalonia's raw input pipeline.
    /// </summary>
    public int DrainInput() => DrainInput(int.MaxValue);

    internal int DrainInput(int limit)
    {
        var count = 0;
        while (count < limit && !_closed && _transport.PollInput(out var raw))
        {
            DispatchRawInput(raw);
            count++;
        }
        return count;
    }

    public void DispatchRawInput(RbtOsRawInput raw)
    {
        if (_inputMap == null || Input == null)
            return;

        var events = _inputMap.Process(raw, _mouse, _keyboard);
        for (var i = 0; i < events.Count; i++)
        {
            Input(events[i]);
        }
    }

    public void RequestClose()
    {
        if (_closed)
            return;
        if (Closing?.Invoke(WindowCloseReason.WindowClosing) == true)
            return;
        _closed = true;
        Closed?.Invoke();
    }

    public Point PointToClient(PixelPoint point) => new(point.X / _scaling, point.Y / _scaling);
    public PixelPoint PointToScreen(Point point) => new((int)Math.Round(point.X * _scaling), (int)Math.Round(point.Y * _scaling));

    public void SetTitle(string? title) => _transport.SetTitle(title ?? string.Empty);

    public void Show(bool activate, bool isDialog)
    {
        if (activate)
            Activated?.Invoke();
        Paint?.Invoke(new Rect(_clientSize));
    }

    public void Hide() => Deactivated?.Invoke();
    public void Activate() => Activated?.Invoke();
    public void SetCursor(ICursorImpl? cursor) { }
    public IPopupImpl? CreatePopup() => null;
    public void SetTransparencyLevelHint(IReadOnlyList<WindowTransparencyLevel> transparencyLevels) { }
    public void SetFrameThemeVariant(PlatformThemeVariant? themeVariant) { }
    public void SetTopmost(bool value) { }
    public void SetParent(IWindowImpl? parent) { }
    public void SetEnabled(bool enable) { }
    public void SetWindowDecorations(WindowDecorations enabled) { }
    public void SetIcon(IWindowIconImpl? icon) { }
    public void ShowTaskbarIcon(bool value) { }
    public void CanResize(bool value) { }
    public void SetCanMinimize(bool value) { }
    public void SetCanMaximize(bool value) { }
    public void BeginMoveDrag(PointerPressedEventArgs e) { }
    public void BeginResizeDrag(WindowEdge edge, PointerPressedEventArgs e) { }
    public void Move(PixelPoint point) { }
    public void SetMinMaxSize(Size minSize, Size maxSize) { }
    public void SetExtendClientAreaToDecorationsHint(bool extendIntoClientAreaHint) { }
    public void SetExtendClientAreaTitleBarHeightHint(double titleBarHeight) { }
    public void SetShadowExtents(Thickness extents) { }
    public object? TryGetFeature(Type featureType)
    {
        if (featureType == typeof(IScreenImpl))
            return _screens;
        return null;
    }

    private readonly RbtOsScreenImpl _screens;

    public void GetWindowsZOrder(Span<Window> windows, Span<long> zOrder)
    {
        for (var i = 0; i < zOrder.Length; i++)
            zOrder[i] = i;
    }

    public void Resize(Size clientSize, WindowResizeReason reason = WindowResizeReason.Application)
    {
        // Surface/1 size is fixed by the host grant; notify Avalonia of the actual surface size.
        var info = _transport.Info;
        _clientSize = new Size(info.Width / _scaling, info.Height / _scaling);
        Resized?.Invoke(_clientSize, reason);
    }

    public void Dispose()
    {
        if (!_closed)
        {
            _closed = true;
            Closed?.Invoke();
        }
    }

    private sealed class RbtOsScreen : PlatformScreen
    {
        public RbtOsScreen(double scaling, PixelRect bounds, PixelRect workingArea, bool isPrimary)
            : base(new PlatformHandle(IntPtr.Zero, "rbt-os-screen"))
        {
            DisplayName = "rbt-os Surface/1";
            Scaling = scaling;
            Bounds = bounds;
            WorkingArea = workingArea;
            IsPrimary = isPrimary;
        }
    }

    private sealed class RbtOsScreenImpl : IScreenImpl
    {
        private readonly Screen _screen;
        private readonly IReadOnlyList<Screen> _screens;

        public RbtOsScreenImpl(PixelRect bounds, double scaling)
        {
            _screen = new RbtOsScreen(scaling, bounds, bounds, isPrimary: true);
            _screens = new[] { _screen };
        }

        public int ScreenCount => 1;
        public IReadOnlyList<Screen> AllScreens => _screens;
        public Action? Changed { get; set; }

        public Screen? ScreenFromWindow(IWindowBaseImpl window) => _screen;
        public Screen? ScreenFromTopLevel(ITopLevelImpl topLevel) => _screen;
        public Screen? ScreenFromPoint(PixelPoint point) => _screen;
        public Screen? ScreenFromRect(PixelRect rect) => _screen;
        public Task<bool> RequestScreenDetails() => Task.FromResult(true);
    }
}
