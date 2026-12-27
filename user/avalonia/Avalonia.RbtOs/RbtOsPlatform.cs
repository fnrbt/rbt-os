using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.Threading;

namespace Avalonia.RbtOs;

/// <summary>
/// Options controlling how <see cref="RbtOsPlatform"/> initializes the native
/// <c>Surface/1</c> + unified <c>OsChan</c> backend.
/// </summary>
public sealed class RbtOsPlatformOptions
{
    public IRbtOsSurfaceTransport? Transport { get; set; }
    public IRbtOsFontProvider? FontProvider { get; set; }
    public int Width { get; set; } = 960;
    public int Height { get; set; } = 640;
    public double Scaling { get; set; } = 1.0;
    public int TargetFps { get; set; } = 60;
}

/// <summary>
/// Active runtime handle for the initialized rbt-os Avalonia platform.
/// </summary>
public sealed class RbtOsPlatformRuntime
{
    public required IRbtOsSurfaceTransport Transport { get; init; }
    public required RbtOsPlatformThreading Threading { get; init; }
    public required RbtOsRenderTimer RenderTimer { get; init; }
    public required RbtOsWindowingPlatform WindowingPlatform { get; init; }
    public required RbtOsFontManagerImpl FontManager { get; init; }
    public required RbtOsPlatformSettings PlatformSettings { get; init; }
    public required Compositor Compositor { get; init; }

    public RbtOsTopLevelImpl? PrimaryWindow => WindowingPlatform.PrimaryWindow;

    /// <summary>
    /// Runs a single deterministic frame pump: drains evdev input, pumps dispatcher signals/timers,
    /// triggers the render timer tick, and flushes pending jobs.
    /// </summary>
    public void PumpFrame()
    {
        PrimaryWindow?.DrainInput();
        Threading.PumpPending();
        Dispatcher.UIThread.RunJobs();
        RenderTimer.TriggerTick();
        Threading.PumpPending();
        Dispatcher.UIThread.RunJobs();
    }
}

/// <summary>
/// Minimal <see cref="IPlatformSettings"/> for rbt-os (no GTK/DBus/XSettings).
/// </summary>
public sealed class RbtOsPlatformSettings : IPlatformSettings
{
    private PlatformThemeVariant _themeVariant = PlatformThemeVariant.Light;
    private readonly PlatformHotkeyConfiguration _hotkeys = new(KeyModifiers.Control);

    public event EventHandler<PlatformColorValues>? ColorValuesChanged;

    public TimeSpan HoldWaitDuration => TimeSpan.FromMilliseconds(500);
    public PlatformHotkeyConfiguration HotkeyConfiguration => _hotkeys;

    public Size GetTapSize(PointerType type) => new(4, 4);
    public Size GetDoubleTapSize(PointerType type) => new(6, 6);
    public TimeSpan GetDoubleTapTime(PointerType type) => TimeSpan.FromMilliseconds(400);

    public PlatformColorValues GetColorValues() => new()
    {
        ThemeVariant = _themeVariant,
        ContrastPreference = ColorContrastPreference.NoPreference,
        AccentColor1 = Media.Color.FromRgb(0, 120, 212)
    };

    public void SetThemeVariant(PlatformThemeVariant variant)
    {
        if (_themeVariant == variant)
            return;
        _themeVariant = variant;
        ColorValuesChanged?.Invoke(this, GetColorValues());
    }
}

/// <summary>
/// No-op icon loader avoiding libgdiplus / X11 dependencies.
/// </summary>
public sealed class RbtOsIconLoader : IPlatformIconLoader
{
    public static readonly RbtOsIconLoader Instance = new();

    private RbtOsIconLoader() { }

    public IWindowIconImpl LoadIcon(string fileName) => new EmptyIcon();
    public IWindowIconImpl LoadIcon(Stream stream) => new EmptyIcon();
    public IWindowIconImpl LoadIcon(IBitmapImpl bitmap) => new EmptyIcon();

    private sealed class EmptyIcon : IWindowIconImpl
    {
        public void Save(Stream outputStream) { }
    }
}

/// <summary>
/// Static entry point and <see cref="AppBuilder"/> extension for running Avalonia 12.1.3
/// natively on rbt-os <c>Surface/1</c> + unified <c>OsChan</c> with zero X11, zero Wayland,
/// and zero Fontconfig.
/// </summary>
public static class RbtOsPlatform
{
    public static RbtOsPlatformRuntime? Current { get; private set; }
    public static IRbtOsFontProvider? DefaultFontProvider { get; set; }

    public static AppBuilder UseRbtOs(this AppBuilder builder, RbtOsPlatformOptions? options = null)
    {
        var opts = options ?? new RbtOsPlatformOptions();
        return builder
            .UseStandardRuntimePlatformSubsystem()
            .UseWindowingSubsystem(() => Initialize(opts), "RbtOs")
            .UseSkia()
            .UseHarfBuzz()
            .AfterPlatformServicesSetup(_ => InstallZeroFontconfigFonts(opts.FontProvider ?? DefaultFontProvider))
            .With(new FontManagerOptions
            {
                DefaultFamilyName = RbtOsFontManagerImpl.DefaultFamily,
                FontFallbacks = new[]
                {
                    new FontFallback { FontFamily = new Media.FontFamily(RbtOsFontManagerImpl.DefaultFamily) }
                }
            })
            .With(new SkiaOptions
            {
                UseOpacitySaveLayer = true
            });
    }

    private static void Initialize(RbtOsPlatformOptions opts)
    {
        var transport = opts.Transport ?? new NativeRbtOsSurfaceTransport();
        if (!transport.Initialize(opts.Width, opts.Height))
        {
            throw new InvalidOperationException(
                "Failed to initialize rbt-os Surface/1 transport (RBT_SYS_SURFACE_MAP / RBT_SYS_CHAN_POLL).");
        }

        var threading = new RbtOsPlatformThreading(transport);
        Dispatcher.InitializeUIThreadDispatcher(threading);

        // Ensure Skia software renderer is registered before creating Compositor.
        if (AvaloniaLocator.Current.GetService<IPlatformRenderInterface>() == null)
        {
            SkiaPlatform.Initialize(new SkiaOptions { UseOpacitySaveLayer = true });
        }

        var skiaFontManager = InstallZeroFontconfigFonts(opts.FontProvider ?? DefaultFontProvider);

        var renderTimer = new RbtOsRenderTimer(transport, opts.TargetFps);
        var renderLoop = RenderLoop.FromTimer(renderTimer);
        var settings = new RbtOsPlatformSettings();
        var keyboard = new KeyboardDevice();

        AvaloniaLocator.CurrentMutable
            .Bind<IRenderTimer>().ToConstant(renderTimer)
            .Bind<IRenderLoop>().ToConstant(renderLoop)
            .Bind<ICursorFactory>().ToConstant(RbtOsCursorFactory.Instance)
            .Bind<IPlatformSettings>().ToConstant(settings)
            .Bind<IPlatformIconLoader>().ToConstant(RbtOsIconLoader.Instance)
            .Bind<IKeyboardDevice>().ToConstant(keyboard)
            .Bind<PlatformHotkeyConfiguration>().ToConstant(settings.HotkeyConfiguration);

        var compositor = new Compositor(null, useUiThreadForSynchronousCommits: true);
        var windowing = new RbtOsWindowingPlatform(transport, () => compositor, opts.Scaling);

        AvaloniaLocator.CurrentMutable
            .Bind<IWindowingPlatform>().ToConstant(windowing);

        Current = new RbtOsPlatformRuntime
        {
            Transport = transport,
            Threading = threading,
            RenderTimer = renderTimer,
            WindowingPlatform = windowing,
            FontManager = skiaFontManager,
            PlatformSettings = settings,
            Compositor = compositor
        };
    }

    private static RbtOsFontManagerImpl InstallZeroFontconfigFonts(IRbtOsFontProvider? fontProvider)
    {
        var existing = AvaloniaLocator.Current.GetService<IFontManagerImpl>();
        if (existing is RbtOsFontManagerImpl already)
            return already;

        if (existing == null)
        {
            SkiaPlatform.Initialize(new SkiaOptions { UseOpacitySaveLayer = true });
            existing = AvaloniaLocator.Current.GetService<IFontManagerImpl>()
                ?? throw new InvalidOperationException("Avalonia.Skia did not register an IFontManagerImpl.");
        }

        var rbtFonts = new RbtOsFontManagerImpl(existing, fontProvider);
        AvaloniaLocator.CurrentMutable
            .Bind<IFontManagerImpl>().ToConstant(rbtFonts);
        return rbtFonts;
    }

    /// <summary>
    /// Runs the standard rbt-os event loop for a classic desktop lifetime window until closed.
    /// </summary>
    public static int RunMainLoop(CancellationToken cancellationToken = default)
    {
        var runtime = Current ?? throw new InvalidOperationException("RbtOsPlatform is not initialized.");
        using var cancellation = cancellationToken.Register(runtime.Transport.Wake);
        const int inputBatch = 128;
        while (!cancellationToken.IsCancellationRequested && runtime.PrimaryWindow is not { IsClosed: true })
        {
            var moreInput = runtime.PrimaryWindow?.DrainInput(inputBatch) == inputBatch;
            runtime.Threading.PumpPending();
            if (runtime.RenderTimer.DelayMs <= 0)
                runtime.RenderTimer.TriggerTick();

            if (runtime.PrimaryWindow is { IsClosed: true } || cancellationToken.IsCancellationRequested)
                break;
            // A full batch may leave messages in the shim even when OsChan is empty.
            if (!moreInput && !runtime.Threading.WaitForWork(runtime.RenderTimer.DelayMs))
                break;
        }

        return 0;
    }
}
