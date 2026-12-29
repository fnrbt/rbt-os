using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Avalonia.RbtOs;

/// <summary>
/// Wire constants and ABI structures matching rbt-os <c>lib/graphics/raw_surface.fs</c>
/// and <c>rbt_pal_surface_info_t</c>.
/// </summary>
public static class RbtOsSurfaceAbi
{
    // Ring-3 capability syscall numbers (rbt-os UserProcess ABI).
    public const long SysSurfaceMap = 0x1023L;
    public const long SysChanCreate = 0x1031L;
    public const long SysChanSend = 0x1032L;
    public const long SysChanRecv = 0x1033L;
    public const long SysChanPoll = 0x1034L;

    // Scalar input ABI high-byte tags (0 = idle, -1 = lost).
    public const int TagMask = unchecked((int)0xFF000000);
    public const int TagKey = 0x01000000;
    public const int TagPointer = 0x02000000;
    public const int TagButton = 0x03000000;
    public const int TagWheel = 0x04000000;
    public const int TagFocus = 0x05000000;
    public const int TagClose = 0x06000000;

    // OsChan (CHN1) message tags (Guest <-> Host).
    public const uint MsgPresent = 1;
    public const uint MsgSetTitle = 2;
    public const uint MsgInput = 10;

    // Surface pixel format discriminator (matches Bgra8888 / DRM_FORMAT_ARGB8888).
    public const uint FormatBgra8888 = 1;

    // Linux evdev mouse button codes (raw_surface.fs accepts 0x110..0x114).
    public const int BtnLeft = 0x110;
    public const int BtnRight = 0x111;
    public const int BtnMiddle = 0x112;
    public const int BtnSide = 0x113;
    public const int BtnExtra = 0x114;

    // Modifier bitmask carried in RawInput.Mods (matches services/graphics/gpu_comp.fs USB HID
    // usage 0xE0..0xE7 bit order: bit 0/4 = Ctrl, 1/5 = Shift, 2/6 = Alt, 3/7 = Meta).
    public const int ModCtrl = 0x11;
    public const int ModShift = 0x22;
    public const int ModAlt = 0x44;
    public const int ModMeta = 0x88;
    public const int ModCapsLock = 1 << 8;

    public static int PackKey(int evdevCode, int value) =>
        TagKey | ((value & 0x3) << 16) | (evdevCode & 0xFFFF);

    public static int PackPointer(int x, int y) =>
        TagPointer | ((Math.Clamp(y, 0, 0xFFF)) << 12) | Math.Clamp(x, 0, 0xFFF);

    public static int PackButton(int evdevCode, int value) =>
        TagButton | ((value & 0x3) << 16) | (evdevCode & 0xFFFF);

    public static int PackWheel(int vertical, int horizontal) =>
        TagWheel | ((Math.Clamp(horizontal, -2048, 2047) & 0xFFF) << 12) | (Math.Clamp(vertical, -2048, 2047) & 0xFFF);

    public static int PackFocus(bool focused) =>
        TagFocus | (focused ? 1 : 0);

    public static int SignExtend12(int value)
    {
        var masked = value & 0xFFF;
        return (masked & 0x800) != 0 ? masked | ~0xFFF : masked;
    }
}

/// <summary>
/// Exact 32-byte little-endian <c>rbt_pal_surface_info_t</c> ABI structure.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct RbtOsSurfaceInfo
{
    public ulong FbVa;
    public uint Width;
    public uint Height;
    public uint Stride;
    public uint Format;
    public uint SizeBytes;
    public uint Flags;
}

/// <summary>
/// Decoded host-to-guest <c>MSG_INPUT</c> (10) payload matching <c>RawSurface.RawInput</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct RbtOsRawInput(int Scalar, int Mods);

/// <summary>
/// Dirty rectangle reported by Guest -> Host <c>MSG_PRESENT</c> (1).
/// </summary>
public readonly record struct RbtOsDirtyRect(int X, int Y, int Width, int Height);

/// <summary>
/// Abstraction over rbt-os native <c>Surface/1</c> + unified <c>OsChan</c>.
/// The default implementation calls <c>rbt_avalonia_shim.c</c>; tests supply
/// <see cref="InMemoryRbtOsSurfaceTransport"/> to render real Avalonia/Skia frames on the host.
/// </summary>
public interface IRbtOsSurfaceTransport : IDisposable
{
    RbtOsSurfaceInfo Info { get; }
    bool Initialize(int requestedWidth, int requestedHeight);
    void Present(int x, int y, int width, int height);
    void SetTitle(string title);
    bool PollInput(out RbtOsRawInput input);
    /// <summary>Wait for input, a retained Wake, or a deadline; false on disconnect.</summary>
    bool WaitForWork(int timeoutMs);
    /// <summary>Release a wait, retaining the notification if the loop hasn't parked yet.</summary>
    void Wake();
}

/// <summary>
/// Default native P/Invoke transport wrapping <c>rbt_avalonia_shim.c</c>
/// (<c>rbt_surface_init</c>, <c>rbt_surface_present</c>, <c>rbt_surface_set_title</c>,
/// <c>rbt_surface_poll_input</c>).
/// </summary>
public sealed class NativeRbtOsSurfaceTransport : IRbtOsSurfaceTransport
{
    private const string ShimLib = "rbt_avalonia_shim";

    [DllImport(ShimLib, EntryPoint = "rbt_surface_init")]
    private static extern int NativeInit(ulong surfaceCap, ulong pipeCap, out RbtOsSurfaceInfo info);

    [DllImport(ShimLib, EntryPoint = "rbt_surface_present")]
    private static extern int NativePresent(int x, int y, int width, int height);

    [DllImport(ShimLib, EntryPoint = "rbt_surface_set_title")]
    private static extern unsafe int NativeSetTitle(byte* utf8, int length);

    [DllImport(ShimLib, EntryPoint = "rbt_surface_poll_input")]
    private static extern int NativePollInput(out int scalar, out int mods);

    [DllImport(ShimLib, EntryPoint = "rbt_surface_wait")]
    private static extern int NativeWait(int timeoutMs);

    [DllImport(ShimLib, EntryPoint = "rbt_surface_wake")]
    private static extern void NativeWake();

    [DllImport(ShimLib, EntryPoint = "rbt_surface_shutdown")]
    private static extern void NativeShutdown();

    private readonly ulong _surfaceCap;
    private readonly ulong _pipeCap;
    private RbtOsSurfaceInfo _info;
    private bool _initialized;

    public NativeRbtOsSurfaceTransport(ulong surfaceCap = 7, ulong pipeCap = 6)
    {
        _surfaceCap = surfaceCap;
        _pipeCap = pipeCap;
    }

    public RbtOsSurfaceInfo Info => _info;

    public bool Initialize(int requestedWidth, int requestedHeight)
    {
        if (_initialized)
            return true;

        var rc = NativeInit(_surfaceCap, _pipeCap, out _info);
        if (rc != 0 || _info.FbVa == 0 || _info.Width == 0 || _info.Height == 0)
            return false;

        _initialized = true;
        return true;
    }

    public void Present(int x, int y, int width, int height)
    {
        if (_initialized)
            _ = NativePresent(x, y, width, height);
    }

    public unsafe void SetTitle(string title)
    {
        if (!_initialized)
            return;

        var bytes = Encoding.UTF8.GetBytes(title ?? string.Empty);
        fixed (byte* ptr = bytes)
        {
            _ = NativeSetTitle(ptr, bytes.Length);
        }
    }

    public bool PollInput(out RbtOsRawInput input)
    {
        if (!_initialized)
        {
            input = default;
            return false;
        }

        var rc = NativePollInput(out var scalar, out var mods);
        if (rc > 0)
        {
            input = new RbtOsRawInput(scalar, mods);
            return true;
        }

        input = default;
        return false;
    }

    public bool WaitForWork(int timeoutMs)
    {
        var rc = NativeWait(timeoutMs);
        if (rc < 0)
            throw new IOException($"Surface input wait failed ({rc}).");
        return rc != 0;
    }

    public void Wake() => NativeWake();

    public void Dispose()
    {
        if (_initialized)
        {
            _initialized = false;
            NativeShutdown();
        }
    }
}

/// <summary>
/// Host-side in-memory <c>Surface/1</c> + <c>OsChan</c> transport backed by a pinned
/// <c>Bgra8888</c> buffer for real headless Avalonia + Skia + HarfBuzz rendering tests.
/// </summary>
public sealed class InMemoryRbtOsSurfaceTransport : IRbtOsSurfaceTransport
{
    private readonly byte[] _pixels;
    private GCHandle _pin;
    private RbtOsSurfaceInfo _info;
    private readonly ConcurrentQueue<RbtOsRawInput> _inputQueue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly List<RbtOsDirtyRect> _presentHistory = new();
    private readonly object _lock = new();
    private bool _disposed;

    public InMemoryRbtOsSurfaceTransport(int width = 960, int height = 640)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Surface dimensions must be positive.");

        var stride = checked(width * 4);
        var sizeBytes = checked(stride * height);
        _pixels = new byte[sizeBytes];
        _pin = GCHandle.Alloc(_pixels, GCHandleType.Pinned);
        _info = new RbtOsSurfaceInfo
        {
            FbVa = (ulong)_pin.AddrOfPinnedObject().ToInt64(),
            Width = (uint)width,
            Height = (uint)height,
            Stride = (uint)stride,
            Format = RbtOsSurfaceAbi.FormatBgra8888,
            SizeBytes = (uint)sizeBytes,
            Flags = 0
        };
    }

    public RbtOsSurfaceInfo Info => _info;
    public byte[] Pixels => _pixels;
    public string LastTitle { get; private set; } = string.Empty;

    public IReadOnlyList<RbtOsDirtyRect> PresentHistory
    {
        get
        {
            lock (_lock)
                return _presentHistory.ToArray();
        }
    }

    public int PresentCount
    {
        get
        {
            lock (_lock)
                return _presentHistory.Count;
        }
    }

    public bool Initialize(int requestedWidth, int requestedHeight) => !_disposed;

    public void Present(int x, int y, int width, int height)
    {
        if (_disposed)
            return;

        lock (_lock)
        {
            _presentHistory.Add(new RbtOsDirtyRect(x, y, width, height));
        }
    }

    public void SetTitle(string title)
    {
        LastTitle = title ?? string.Empty;
    }

    public bool PollInput(out RbtOsRawInput input) => _inputQueue.TryDequeue(out input);

    public bool WaitForWork(int timeoutMs)
    {
        _wake.WaitOne(timeoutMs);
        return true;
    }

    public void Wake() => _wake.Set();

    public void EnqueueInput(int scalar, int mods = 0)
    {
        _inputQueue.Enqueue(new RbtOsRawInput(scalar, mods));
        Wake();
    }

    public void EnqueueKey(int evdevCode, int value, int mods = 0) =>
        EnqueueInput(RbtOsSurfaceAbi.PackKey(evdevCode, value), mods);

    public void EnqueuePointer(int x, int y) =>
        EnqueueInput(RbtOsSurfaceAbi.PackPointer(x, y), 0);

    public void EnqueueButton(int evdevButton, bool pressed, int mods = 0) =>
        EnqueueInput(RbtOsSurfaceAbi.PackButton(evdevButton, pressed ? 1 : 0), mods);

    public void EnqueueClick(int x, int y, int evdevButton = RbtOsSurfaceAbi.BtnLeft)
    {
        EnqueuePointer(x, y);
        EnqueueButton(evdevButton, true);
        EnqueueButton(evdevButton, false);
    }

    public void EnqueueWheel(int vertical, int horizontal = 0) =>
        EnqueueInput(RbtOsSurfaceAbi.PackWheel(vertical, horizontal), 0);

    public void EnqueueFocus(bool focused) =>
        EnqueueInput(RbtOsSurfaceAbi.PackFocus(focused), 0);

    public void EnqueueClose() =>
        EnqueueInput(RbtOsSurfaceAbi.TagClose, 0);

    public byte[] SnapshotPixels()
    {
        var copy = new byte[_pixels.Length];
        Buffer.BlockCopy(_pixels, 0, copy, 0, _pixels.Length);
        return copy;
    }

    public void ClearPresentHistory()
    {
        lock (_lock)
            _presentHistory.Clear();
    }

    public uint GetPixelBgra(int x, int y)
    {
        var offset = y * (int)_info.Stride + x * 4;
        return BitConverter.ToUInt32(_pixels, offset);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _wake.Dispose();
            if (_pin.IsAllocated)
                _pin.Free();
            _info.FbVa = 0;
        }
    }
}
