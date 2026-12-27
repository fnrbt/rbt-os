using System.Diagnostics;
using Avalonia.Rendering;

namespace Avalonia.RbtOs;

/// <summary>Avalonia's render loop installs Tick while it needs frames and clears it at rest.</summary>
public sealed class RbtOsRenderTimer : IRenderTimer
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly TimeSpan _interval;
    private readonly IRbtOsSurfaceTransport _transport;
    private Action<TimeSpan>? _tick;
    private TimeSpan _nextFrame;

    public RbtOsRenderTimer(IRbtOsSurfaceTransport transport, int targetFps)
    {
        _transport = transport;
        _interval = TimeSpan.FromSeconds(1.0 / Math.Clamp(targetFps, 1, 1000));
    }

    public bool RunsInBackground => false;

    public Action<TimeSpan>? Tick
    {
        get => Volatile.Read(ref _tick);
        set
        {
            // Wakeup can originate on another thread, even as the UI enters its wait.
            Volatile.Write(ref _tick, value);
            if (value != null)
                _transport.Wake();
        }
    }

    internal long DelayMs => Tick == null ? long.MaxValue :
        (long)Math.Ceiling((_nextFrame - _clock.Elapsed).TotalMilliseconds);

    public void TriggerTick()
    {
        if (Tick is not { } tick)
            return;
        var now = _clock.Elapsed;
        _nextFrame = now + _interval;
        tick(now);
    }
}
