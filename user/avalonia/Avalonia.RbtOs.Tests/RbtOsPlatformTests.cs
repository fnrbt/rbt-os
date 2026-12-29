using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.RbtOs;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaRbtDemo;
using Xunit;

namespace Avalonia.RbtOs.Tests;

public sealed class RbtOsPlatformTests
{
    private static readonly object InitLock = new();
    private static bool s_initialized;
    private static InMemoryRbtOsSurfaceTransport? s_transport;
    private static MainWindow? s_window;
    private static FixtureFontProvider? s_fontProvider;

    private sealed class FixtureFontProvider : IRbtOsFontProvider
    {
        private readonly Dictionary<int, (RbtOsFontFaceInfo Info, byte[] Bytes)> _faces = new();
        public int ReadCalls { get; private set; }
        public int MaxChunkRequested { get; private set; }
        public int OpenCount { get; private set; }
        public int DisposeCount { get; private set; }

        public bool IsAvailable => true;
        public string? LastError => null;

        public FixtureFontProvider()
        {
            AddFixture(3, "Liberation Sans", 400, false, "Avalonia.RbtOs.Tests.Fonts.LiberationSans-Regular.ttf");
            AddFixture(4, "Liberation Sans", 700, false, "Avalonia.RbtOs.Tests.Fonts.LiberationSans-Bold.ttf");
            AddFixture(5, "Liberation Mono", 400, false, "Avalonia.RbtOs.Tests.Fonts.LiberationMono-Regular.ttf");
            AddFixture(6, "Liberation Mono", 700, false, "Avalonia.RbtOs.Tests.Fonts.LiberationMono-Bold.ttf");
        }

        private void AddFixture(int handle, string family, int weight, bool italic, string resourceName)
        {
            var asm = typeof(RbtOsPlatformTests).Assembly;
            using var stream = asm.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Missing test fixture '{resourceName}'.");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            _faces[handle] = (new RbtOsFontFaceInfo(handle, family, weight, italic), ms.ToArray());
        }

        public IReadOnlyList<RbtOsFontFaceInfo> ListFaces() =>
            _faces.Values.OrderBy(f => f.Info.Handle).Select(f => f.Info).ToArray();

        public RbtOsFontFaceInfo? DefaultFace() => _faces[3].Info;

        public RbtOsFontFaceInfo? MatchFace(string spec) =>
            spec.Contains("mono", StringComparison.OrdinalIgnoreCase) ? _faces[5].Info : _faces[3].Info;

        public IRbtOsBlob? OpenFace(int handle)
        {
            if (!_faces.TryGetValue(handle, out var entry))
                return null;
            OpenCount++;
            return new InMemoryRbtOsBlob(
                entry.Bytes,
                "font/ttf",
                onRead: (_, len) =>
                {
                    ReadCalls++;
                    if (len > MaxChunkRequested)
                        MaxChunkRequested = len;
                },
                onDispose: () => DisposeCount++);
        }
    }

    private sealed class UnavailableFontProvider : IRbtOsFontProvider
    {
        public bool IsAvailable => false;
        public string? LastError => "simulated missing Fonts/1 capability";
        public IReadOnlyList<RbtOsFontFaceInfo> ListFaces() => Array.Empty<RbtOsFontFaceInfo>();
        public RbtOsFontFaceInfo? DefaultFace() => null;
        public RbtOsFontFaceInfo? MatchFace(string spec) => null;
        public IRbtOsBlob? OpenFace(int handle) => null;
    }

    internal static (InMemoryRbtOsSurfaceTransport Transport, MainWindow Window, RbtOsPlatformRuntime Runtime) EnsureDemoInitialized()
    {
        lock (InitLock)
        {
            if (!s_initialized)
            {
                s_fontProvider = new FixtureFontProvider();
                RbtOsPlatform.DefaultFontProvider = s_fontProvider;
                s_transport = new InMemoryRbtOsSurfaceTransport(960, 640);
                var builder = Program.BuildAvaloniaApp(s_transport, 960, 640);
                var lifetime = new ClassicDesktopStyleApplicationLifetime();
                builder.SetupWithLifetime(lifetime);

                var app = Assert.IsType<App>(Application.Current);
                s_window = app.DemoWindow!;
                Assert.NotNull(s_window);
                s_initialized = true;
            }
            return (s_transport!, s_window!, RbtOsPlatform.Current!);
        }
    }
    [Fact]
    public void SurfaceInfoAbi_Is32BytesLittleEndian()
    {
        Assert.Equal(32, Marshal.SizeOf<RbtOsSurfaceInfo>());
        Assert.Equal(0, Marshal.OffsetOf<RbtOsSurfaceInfo>(nameof(RbtOsSurfaceInfo.FbVa)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<RbtOsSurfaceInfo>(nameof(RbtOsSurfaceInfo.Width)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<RbtOsSurfaceInfo>(nameof(RbtOsSurfaceInfo.Height)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<RbtOsSurfaceInfo>(nameof(RbtOsSurfaceInfo.Stride)).ToInt32());
        Assert.Equal(20, Marshal.OffsetOf<RbtOsSurfaceInfo>(nameof(RbtOsSurfaceInfo.Format)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<RbtOsSurfaceInfo>(nameof(RbtOsSurfaceInfo.SizeBytes)).ToInt32());
        Assert.Equal(28, Marshal.OffsetOf<RbtOsSurfaceInfo>(nameof(RbtOsSurfaceInfo.Flags)).ToInt32());
    }

    [Fact]
    public void InputMap_MapsKeysShiftTextPointerButtonsWheelFocusClose()
    {
        var (_, _, runtime) = EnsureDemoInitialized();
        var focusEvents = new List<bool>();
        var closeCount = 0;
        var inputRoot = runtime.PrimaryWindow!.InputRoot!;
        var map = new RbtOsInputMap(
            inputRoot,
            onFocusChanged: f => focusEvents.Add(f),
            onCloseRequested: () => closeCount++);
        var mouse = new MouseDevice();
        var keyboard = new KeyboardDevice();

        // Lowercase 'r', 'b', 't'
        var rEvents = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_R, 1), 0), mouse, keyboard);
        Assert.Equal(2, rEvents.Count);
        var rKey = Assert.IsType<RawKeyEventArgs>(rEvents[0]);
        var rText = Assert.IsType<RawTextInputEventArgs>(rEvents[1]);
        Assert.Equal(Key.R, rKey.Key);
        Assert.Equal(RawKeyEventType.KeyDown, rKey.Type);
        Assert.Equal("r", rText.Text);

        var bEvents = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_B, 1), 0), mouse, keyboard);
        Assert.Equal(Key.B, Assert.IsType<RawKeyEventArgs>(bEvents[0]).Key);
        Assert.Equal("b", Assert.IsType<RawTextInputEventArgs>(bEvents[1]).Text);

        var tEvents = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_T, 1), 0), mouse, keyboard);
        Assert.Equal(Key.T, Assert.IsType<RawKeyEventArgs>(tEvents[0]).Key);
        Assert.Equal("t", Assert.IsType<RawTextInputEventArgs>(tEvents[1]).Text);

        // Shift + 'a' -> 'A' and Shift + '1' -> '!'
        _ = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_LEFTSHIFT, 1), 0), mouse, keyboard);
        var shiftA = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_A, 1), 0), mouse, keyboard);
        Assert.Equal("A", Assert.IsType<RawTextInputEventArgs>(shiftA[1]).Text);
        Assert.True((Assert.IsType<RawKeyEventArgs>(shiftA[0]).Modifiers & RawInputModifiers.Shift) != 0);

        var shift1 = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_1, 1), 0), mouse, keyboard);
        Assert.Equal("!", Assert.IsType<RawTextInputEventArgs>(shift1[1]).Text);
        _ = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_LEFTSHIFT, 0), 0), mouse, keyboard);

        // Host-supplied USB HID modifier bitmask (services/graphics/gpu_comp.fs: 0x11=Ctrl, 0x22=Shift)
        var hostShiftG = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_G, 1), 0x02), mouse, keyboard);
        Assert.Equal("G", Assert.IsType<RawTextInputEventArgs>(hostShiftG[1]).Text);
        Assert.True((Assert.IsType<RawKeyEventArgs>(hostShiftG[0]).Modifiers & RawInputModifiers.Shift) != 0);
        Assert.True((Assert.IsType<RawKeyEventArgs>(hostShiftG[0]).Modifiers & RawInputModifiers.Control) == 0);

        var hostRShift4 = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_4, 1), 0x20), mouse, keyboard);
        Assert.Equal("$", Assert.IsType<RawTextInputEventArgs>(hostRShift4[1]).Text);

        // Host-supplied Ctrl mod suppresses text input
        var ctrlC = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_C, 1), RbtOsSurfaceAbi.ModCtrl), mouse, keyboard);
        Assert.Single(ctrlC);
        Assert.True((Assert.IsType<RawKeyEventArgs>(ctrlC[0]).Modifiers & RawInputModifiers.Control) != 0);

        // Pointer + button + wheel (signed 12-bit negative vertical)
        var move = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackPointer(321, 234), 0), mouse, keyboard);
        Assert.Equal(new Point(321, 234), Assert.IsType<RawPointerEventArgs>(move[0]).Position);

        var down = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackButton(RbtOsSurfaceAbi.BtnLeft, 1), 0), mouse, keyboard);
        Assert.Equal(RawPointerEventType.LeftButtonDown, Assert.IsType<RawPointerEventArgs>(down[0]).Type);

        var up = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackButton(RbtOsSurfaceAbi.BtnLeft, 0), 0), mouse, keyboard);
        Assert.Equal(RawPointerEventType.LeftButtonUp, Assert.IsType<RawPointerEventArgs>(up[0]).Type);

        var wheel = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackWheel(-3, 2), 0), mouse, keyboard);
        var wheelEvt = Assert.IsType<RawMouseWheelEventArgs>(wheel[0]);
        Assert.Equal(new Vector(2, -3), wheelEvt.Delta);

        // Focus out clears held modifiers and notifies; close notifies
        _ = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackKey(EvdevKeys.KEY_LEFTCTRL, 1), 0), mouse, keyboard);
        Assert.True((map.CurrentModifiers & RawInputModifiers.Control) != 0);
        _ = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.PackFocus(false), 0), mouse, keyboard);
        Assert.Equal(RawInputModifiers.None, map.CurrentModifiers);
        Assert.Equal(new[] { false }, focusEvents);

        _ = map.Process(new RbtOsRawInput(RbtOsSurfaceAbi.TagClose, 0), mouse, keyboard);
        Assert.Equal(1, closeCount);
    }

    [Fact]
    public void AvaloniaRbtDemo_RendersRealSkiaFrame_HandlesClickAndKeys()
    {
        var (transport, window, runtime) = EnsureDemoInitialized();
        Assert.NotNull(runtime);

        window.Show();
        for (var i = 0; i < 6; i++)
            runtime.PumpFrame();

        // 1. Verify title and MSG_PRESENT dirty rect were reported
        Assert.Contains("Avalonia 12.1.3 on rbt-os", transport.LastTitle);
        Assert.True(transport.PresentCount > 0, "Expected at least one MSG_PRESENT call.");
        var lastRect = transport.PresentHistory[^1];
        Assert.Equal(960, lastRect.Width);
        Assert.Equal(640, lastRect.Height);

        // 2. Assert initial rendered Bgra8888 frame has rich, non-trivial pixel content
        var initialPixels = transport.SnapshotPixels();
        var distinctColors = CountDistinctColors(initialPixels, sampleStridePixels: 11);
        Assert.True(distinctColors >= 20, $"Expected rich Fluent UI frame (>=20 distinct colors), got {distinctColors}.");

        // 3. Click the CounterButton via real evdev pointer + button input
        Assert.Equal(0, window.ClickCount);
        var btnCenter = window.CounterButton.TranslatePoint(
            new Point(window.CounterButton.Bounds.Width / 2, window.CounterButton.Bounds.Height / 2),
            window);
        Assert.True(btnCenter.HasValue, "CounterButton must be laid out in window coordinates.");

        transport.ClearPresentHistory();
        transport.EnqueueClick((int)Math.Round(btnCenter.Value.X), (int)Math.Round(btnCenter.Value.Y));
        for (var i = 0; i < 6; i++)
            runtime.PumpFrame();

        Assert.Equal(1, window.ClickCount);
        Assert.Equal("Clicks: 1", window.CounterText.Text);
        Assert.True(transport.PresentCount > 0, "Expected re-render MSG_PRESENT after button click.");

        var afterClickPixels = transport.SnapshotPixels();
        var diffPixels = CountDiffPixels(initialPixels, afterClickPixels);
        Assert.True(diffPixels > 20, $"Expected visual change after button click, got {diffPixels} changed pixels.");

        // 4. Focus TextBox via evdev click and type 'r', 'b', 't' via evdev keys
        var boxCenter = window.LiveTextBox.TranslatePoint(
            new Point(window.LiveTextBox.Bounds.Width / 2, window.LiveTextBox.Bounds.Height / 2),
            window);
        Assert.True(boxCenter.HasValue, "LiveTextBox must be laid out.");
        transport.EnqueueClick((int)Math.Round(boxCenter.Value.X), (int)Math.Round(boxCenter.Value.Y));
        for (var i = 0; i < 4; i++)
            runtime.PumpFrame();
        Assert.True(window.LiveTextBox.IsFocused, "LiveTextBox should be focused after evdev click.");

        foreach (var code in new[] { EvdevKeys.KEY_R, EvdevKeys.KEY_B, EvdevKeys.KEY_T })
        {
            transport.EnqueueKey(code, 1);
            transport.EnqueueKey(code, 0);
        }
        for (var i = 0; i < 6; i++)
            runtime.PumpFrame();

        Assert.Equal("rbt", window.LiveTextBox.Text);
        Assert.Equal("Echo: rbt", window.LiveEchoText.Text);

        // 5. Switch to Vector Canvas tab and verify rich Skia gradient/bezier rendering
        window.MainTabs.SelectedIndex = 1;
        var beforeVector = transport.SnapshotPixels();
        for (var i = 0; i < 6; i++)
            runtime.PumpFrame();
        var afterVector = transport.SnapshotPixels();
        Assert.True(CountDiffPixels(beforeVector, afterVector) > 50_000, "Expected Vector Canvas tab to repaint substantially.");
        Assert.True(CountDistinctColors(afterVector, sampleStridePixels: 13) >= 40, "Expected rich vector gradient colors.");

        // 6. Verify dark Fluent theme toggle changes rendered frame
        window.MainTabs.SelectedIndex = 0;
        for (var i = 0; i < 4; i++)
            runtime.PumpFrame();
        var beforeDark = transport.SnapshotPixels();
        window.ThemeToggle.IsChecked = true;
        for (var i = 0; i < 6; i++)
            runtime.PumpFrame();
        var afterDark = transport.SnapshotPixels();
        Assert.True(CountDiffPixels(beforeDark, afterDark) > 100_000, "Expected Dark Fluent theme toggle to repaint window.");

        // A timer must restart rendering without input, including a frame
        // requested from inside the previous frame's callback.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var frames = 0;
        void OnFrame(TimeSpan _)
        {
            if (++frames == 2)
                stop.Cancel();
            else
                window.RequestAnimationFrame(OnFrame);
        }

        using var timer = DispatcherTimer.RunOnce(
            () => window.RequestAnimationFrame(OnFrame), TimeSpan.FromMilliseconds(25));
        RbtOsPlatform.RunMainLoop(stop.Token);
        Assert.Equal(2, frames);
    }

    [Fact]
    public void AvaloniaRbtOsAssembly_HasNoEmbeddedTtfResources()
    {
        var resources = typeof(RbtOsFontManagerImpl).Assembly.GetManifestResourceNames();
        Assert.DoesNotContain(resources, r => r.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FontManager_LoadsSystemFontsViaChunkedBlobReads_AndDisposesHandles()
    {
        var (_, _, runtime) = EnsureDemoInitialized();
        var fontManager = runtime.FontManager;
        Assert.True(fontManager.HasFontsCapability);
        Assert.Equal(4, fontManager.LoadedFaceCount);
        Assert.NotNull(s_fontProvider);
        Assert.Equal(4, s_fontProvider!.OpenCount);
        Assert.Equal(4, s_fontProvider.DisposeCount);
        Assert.True(s_fontProvider.ReadCalls > 10, $"Expected chunked Blob/1 reads, got {s_fontProvider.ReadCalls}.");
        Assert.InRange(s_fontProvider.MaxChunkRequested, 1, RbtOsBlobReader.DefaultChunkBytes);
    }

    [Fact]
    public void FontManager_GracefullyHandlesUnavailableFontsCap()
    {
        var (_, _, runtime) = EnsureDemoInitialized();
        var fallback = new RbtOsFontManagerImpl(runtime.FontManager, new UnavailableFontProvider());
        Assert.False(fallback.HasFontsCapability);
        Assert.Equal(0, fallback.LoadedFaceCount);
        Assert.Contains("missing Fonts/1", fallback.FontLoadError);
        Assert.True(fallback.TryCreateGlyphTypeface(
            RbtOsFontManagerImpl.DefaultFamily,
            Avalonia.Media.FontStyle.Normal,
            Avalonia.Media.FontWeight.Normal,
            Avalonia.Media.FontStretch.Normal,
            out var tf));
        Assert.NotNull(tf);
    }

    [Fact]
    public void NativeFontProvider_ReportsUnavailableOnHost_AndParsersHandleWireFormat()
    {
        var native = new NativeRbtOsFontProvider();
        Assert.False(native.IsAvailable);
        Assert.False(string.IsNullOrWhiteSpace(native.LastError));
        Assert.Empty(native.ListFaces());
        Assert.Null(native.OpenFace(3));

        var parsed = RbtOsBlobReader.ParseFontList("3|Liberation Sans|400|0\n4|Liberation Mono|700|1\nbadline\n");
        Assert.Equal(2, parsed.Count);
        Assert.Equal(new RbtOsFontFaceInfo(3, "Liberation Sans", 400, false), parsed[0]);
        Assert.Equal(new RbtOsFontFaceInfo(4, "Liberation Mono", 700, true), parsed[1]);

        var st = RbtOsBlobReader.ParseBlobStat("410820||font/ttf|1");
        Assert.Equal(new RbtOsBlobStat(410820, "", "font/ttf", true), st);
    }

    [Fact]
    public void FontManager_ResolvesMonospaceAndProportionalSystemFonts()
    {
        var (_, _, runtime) = EnsureDemoInitialized();
        var fontManager = runtime.FontManager;

        Assert.Contains(RbtOsFontManagerImpl.DefaultFamily, fontManager.GetInstalledFontFamilyNames());
        Assert.Contains(RbtOsFontManagerImpl.DefaultMonoFamily, fontManager.GetInstalledFontFamilyNames());

        foreach (var monoName in new[] { "Liberation Mono", "DejaVu Sans Mono", "Cascadia Mono", "Consolas", "Courier New", "Lucida Console", "monospace" })
        {
            Assert.True(fontManager.TryCreateGlyphTypeface(monoName, Avalonia.Media.FontStyle.Normal, Avalonia.Media.FontWeight.Normal, Avalonia.Media.FontStretch.Normal, out var tf));
            Assert.Equal("Liberation Mono", tf.FamilyName);
        }

        Assert.True(fontManager.TryCreateGlyphTypeface("Liberation Sans", Avalonia.Media.FontStyle.Normal, Avalonia.Media.FontWeight.Normal, Avalonia.Media.FontStretch.Normal, out var sansTf));
        Assert.Equal("Liberation Sans", sansTf.FamilyName);
    }

    private static int CountDistinctColors(byte[] bgra, int sampleStridePixels)
    {
        var seen = new HashSet<uint>();
        var step = sampleStridePixels * 4;
        for (var i = 0; i + 3 < bgra.Length; i += step)
        {
            seen.Add(BitConverter.ToUInt32(bgra, i));
            if (seen.Count >= 512)
                break;
        }
        return seen.Count;
    }

    private static int CountDiffPixels(byte[] a, byte[] b)
    {
        var diff = 0;
        for (var i = 0; i + 3 < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
                diff++;
        }
        return diff;
    }
}
