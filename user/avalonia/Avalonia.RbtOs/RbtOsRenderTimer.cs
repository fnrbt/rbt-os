using System.Diagnostics;
using Avalonia.Rendering;

namespace Avalonia.RbtOs;

/// <summary>
/// Render timer driven explicitly by the rbt-os platform loop (no background thread contention,
/// deterministic ticks during software framebuffer presentation).
/// </summary>
public sealed class RbtOsRenderTimer : IRenderTimer
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public bool RunsInBackground => false;

    public Action<TimeSpan>? Tick { get; set; }

    public void TriggerTick()
    {
        Tick?.Invoke(_clock.Elapsed);
    }
}
