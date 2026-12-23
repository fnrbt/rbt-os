using Avalonia.Platform;
using Avalonia.Threading;

namespace Avalonia.RbtOs;

/// <summary>
/// Single-loop platform threading interface for rbt-os.
/// Works seamlessly both in live event-loop mode and in deterministic test pumping mode.
/// </summary>
public sealed class RbtOsPlatformThreading : IPlatformThreadingInterface
{
    private readonly Thread _loopThread;
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly object _lock = new();
    private readonly List<TimerEntry> _timers = new();
    private volatile bool _signaled;
    private DispatcherPriority _highestPriority = DispatcherPriority.Background;

    public RbtOsPlatformThreading()
    {
        _loopThread = Thread.CurrentThread;
    }

    public bool CurrentThreadIsLoopThread => Thread.CurrentThread == _loopThread;

    public event Action<DispatcherPriority?>? Signaled;

    public void Signal(DispatcherPriority priority)
    {
        lock (_lock)
        {
            if (!_signaled || priority > _highestPriority)
                _highestPriority = priority;
            _signaled = true;
        }
        _wakeEvent.Set();
    }

    public IDisposable StartTimer(DispatcherPriority priority, TimeSpan interval, Action tick)
    {
        var safeInterval = interval <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : interval;
        var entry = new TimerEntry(this, priority, safeInterval, tick);
        lock (_lock)
        {
            _timers.Add(entry);
        }
        _wakeEvent.Set();
        return entry;
    }

    /// <summary>
    /// Processes any pending signals and due timers on the loop thread.
    /// </summary>
    public void PumpPending()
    {
        if (_signaled)
        {
            DispatcherPriority prio;
            lock (_lock)
            {
                _signaled = false;
                prio = _highestPriority;
                _highestPriority = DispatcherPriority.Background;
            }
            Signaled?.Invoke(prio);
        }

        List<Action>? due = null;
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            for (var i = _timers.Count - 1; i >= 0; i--)
            {
                var t = _timers[i];
                if (t.Disposed)
                {
                    _timers.RemoveAt(i);
                    continue;
                }
                if (now >= t.NextDue)
                {
                    due ??= new List<Action>();
                    due.Add(t.Tick);
                    t.NextDue = now + t.Interval;
                }
            }
        }

        if (due != null)
        {
            foreach (var action in due)
                action();
        }
    }

    public void WaitForSignal(int timeoutMs)
    {
        if (!_signaled)
            _wakeEvent.WaitOne(timeoutMs);
    }

    private sealed class TimerEntry : IDisposable
    {
        private readonly RbtOsPlatformThreading _owner;
        public DispatcherPriority Priority { get; }
        public TimeSpan Interval { get; }
        public Action Tick { get; }
        public DateTime NextDue { get; set; }
        public bool Disposed { get; private set; }

        public TimerEntry(RbtOsPlatformThreading owner, DispatcherPriority priority, TimeSpan interval, Action tick)
        {
            _owner = owner;
            Priority = priority;
            Interval = interval;
            Tick = tick;
            NextDue = DateTime.UtcNow + interval;
        }

        public void Dispose()
        {
            Disposed = true;
            lock (_owner._lock)
            {
                _owner._timers.Remove(this);
            }
        }
    }
}
