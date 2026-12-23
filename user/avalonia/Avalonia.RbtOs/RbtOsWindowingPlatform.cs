using Avalonia.Platform;
using Avalonia.Rendering.Composition;

namespace Avalonia.RbtOs;

/// <summary>
/// <see cref="IWindowingPlatform"/> for rbt-os providing native <c>Surface/1</c> windows
/// with zero X11, zero Wayland, and zero Linux window-manager dependencies.
/// </summary>
public sealed class RbtOsWindowingPlatform : IWindowingPlatform
{
    private readonly IRbtOsSurfaceTransport _transport;
    private readonly Func<Compositor> _compositorFactory;
    private readonly double _scaling;
    private readonly List<RbtOsTopLevelImpl> _windows = new();

    public RbtOsWindowingPlatform(
        IRbtOsSurfaceTransport transport,
        Func<Compositor> compositorFactory,
        double scaling = 1.0)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _compositorFactory = compositorFactory ?? throw new ArgumentNullException(nameof(compositorFactory));
        _scaling = scaling;
    }

    public RbtOsTopLevelImpl? PrimaryWindow => _windows.Count > 0 ? _windows[0] : null;
    public IReadOnlyList<RbtOsTopLevelImpl> Windows => _windows;

    public IWindowImpl CreateWindow()
    {
        var win = new RbtOsTopLevelImpl(_transport, _compositorFactory(), _scaling);
        _windows.Add(win);
        return win;
    }

    public IWindowImpl CreateEmbeddableWindow() => CreateWindow();

    public ITopLevelImpl CreateEmbeddableTopLevel() => CreateWindow();

    public ITrayIconImpl? CreateTrayIcon() => null;

    public void GetWindowsZOrder(ReadOnlySpan<IWindowImpl> windows, Span<long> zOrder)
    {
        for (var i = 0; i < zOrder.Length; i++)
            zOrder[i] = i;
    }
}
