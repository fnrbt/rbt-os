using System.Diagnostics;
using Avalonia.Threading;

namespace Avalonia.RbtOs;

/// <summary>Single-threaded dispatcher using the surface's input wait for all wakeups.</summary>
public sealed class RbtOsPlatformThreading : IDispatcherImpl
{
    private readonly Thread _loopThread = Thread.CurrentThread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly IRbtOsSurfaceTransport _transport;
    private int _signaled;
    private long _due = long.MaxValue;

    public RbtOsPlatformThreading(IRbtOsSurfaceTransport transport) => _transport = transport;

    public bool CurrentThreadIsLoopThread => Thread.CurrentThread == _loopThread;
    public long Now => _clock.ElapsedMilliseconds;
    public event Action? Signaled;
    public event Action? Timer;

    public void Signal()
    {
        if (Interlocked.Exchange(ref _signaled, 1) == 0)
            _transport.Wake();
    }

    // Avalonia aggregates dispatcher timers into one absolute, one-shot deadline.
    public void UpdateTimer(long? dueTimeInMs)
    {
        _due = dueTimeInMs ?? long.MaxValue;
    }

    public void PumpPending()
    {
        if (Interlocked.Exchange(ref _signaled, 0) != 0)
            Signaled?.Invoke();
        if (_due != long.MaxValue && Now >= _due)
        {
            _due = long.MaxValue;
            Timer?.Invoke();
        }
    }

    internal bool WaitForWork(long renderDelayMs)
    {
        var delay = _due == long.MaxValue ? renderDelayMs : Math.Min(renderDelayMs, _due - Now);
        return delay <= 0 || _transport.WaitForWork(delay == long.MaxValue
            ? Timeout.Infinite : (int)Math.Min(delay, int.MaxValue));
    }
}
