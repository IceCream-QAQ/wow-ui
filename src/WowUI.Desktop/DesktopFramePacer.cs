using System.Diagnostics;

namespace WowUI.Desktop;

/// <summary>
/// Zero-allocation fixed-interval frame pacer for desktop render loops.
/// Supports VSync (<see cref="WowUIDesktopOptions.VSyncFps"/>), manual positive FPS caps, and
/// uncapped rendering (<see cref="WowUIDesktopOptions.UncappedFps"/>), tracking phase cleanly without
/// cumulative drift or post-idle catch-up bursts.
/// </summary>
public struct DesktopFramePacer
{

    /// <summary>Creates a new pacer configured with <paramref name="targetFps"/> and optional custom tick frequency.</summary>
    public DesktopFramePacer(int targetFps = WowUIDesktopOptions.VSyncFps, long? timestampFrequency = null)
    {
        TimestampFrequency = timestampFrequency is > 0 ? timestampFrequency.Value : Stopwatch.Frequency;
        TargetFps = WowUIDesktopOptions.NormalizeTargetFps(targetFps);
        IntervalTicks = ComputeIntervalTicks(TargetFps, TimestampFrequency);
        NextFrameDueTimestamp = 0;
    }

    /// <summary>Normalized target FPS (<c>0</c> = VSync, <c>&gt; 0</c> = manual FPS cap, <c>-1</c> = uncapped).</summary>
    public int TargetFps { get; private set; }

    /// <summary>True when a positive manual FPS cap is active.</summary>
    public readonly bool HasManualLimit => TargetFps > 0;

    /// <summary>True when uncapped rendering is explicitly selected.</summary>
    public readonly bool IsUncapped => TargetFps < 0;

    /// <summary>True when following display VSync.</summary>
    public readonly bool IsVSync => TargetFps == 0;

    /// <summary>Timer frequency in ticks per second used by this pacer.</summary>
    public readonly long TimestampFrequency { get; }

    /// <summary>Target interval between consecutive frames in ticks, or <c>0</c> when not manually limited.</summary>
    public long IntervalTicks { get; private set; }

    /// <summary>Target interval between consecutive frames in milliseconds, or <c>0</c> when not manually limited.</summary>
    public readonly double TargetFrameIntervalMs => TargetFps > 0 ? 1000.0 / TargetFps : 0.0;

    /// <summary>Next scheduled frame timestamp in ticks, or <c>0</c> if the next frame may render immediately.</summary>
    public long NextFrameDueTimestamp { get; private set; }

    /// <summary>Updates <see cref="TargetFps"/> and resets any pending frame deadline so changes take effect immediately.</summary>
    public void SetTargetFps(int targetFps)
    {
        var normalized = WowUIDesktopOptions.NormalizeTargetFps(targetFps);
        TargetFps = normalized;
        IntervalTicks = ComputeIntervalTicks(normalized, TimestampFrequency);
        NextFrameDueTimestamp = 0;
    }

    /// <summary>Clears the scheduled deadline so the next frame renders immediately.</summary>
    public void Reset() => NextFrameDueTimestamp = 0;

    /// <summary>Returns <see langword="true"/> if a frame is allowed to render at <paramref name="nowTimestamp"/>.</summary>
    public readonly bool IsFrameDue(long nowTimestamp)
        => TargetFps <= 0 || NextFrameDueTimestamp == 0 || nowTimestamp >= NextFrameDueTimestamp;

    /// <summary>Returns remaining ticks until the next frame is due, or <c>0</c> if already due or unlimited.</summary>
    public readonly long GetRemainingTicks(long nowTimestamp)
    {
        if (TargetFps <= 0 || NextFrameDueTimestamp == 0) return 0;
        var remaining = NextFrameDueTimestamp - nowTimestamp;
        return remaining > 0 ? remaining : 0;
    }

    /// <summary>Returns remaining milliseconds until the next frame is due, or <c>0</c> if already due or unlimited.</summary>
    public readonly double GetRemainingMs(long nowTimestamp)
    {
        var remaining = GetRemainingTicks(nowTimestamp);
        return remaining > 0 ? remaining * 1000.0 / TimestampFrequency : 0.0;
    }

    /// <summary>
    /// Records that a frame started rendering at <paramref name="frameStartTimestamp"/> and advances
    /// <see cref="NextFrameDueTimestamp"/> without drift or post-idle catch-up bursts.
    /// </summary>
    public void RecordFrameRendered(long frameStartTimestamp)
    {
        if (TargetFps <= 0)
        {
            NextFrameDueTimestamp = 0;
            return;
        }

        if (NextFrameDueTimestamp == 0)
        {
            NextFrameDueTimestamp = frameStartTimestamp + IntervalTicks;
            return;
        }

        var next = NextFrameDueTimestamp + IntervalTicks;
        if (next <= frameStartTimestamp || frameStartTimestamp - NextFrameDueTimestamp >= IntervalTicks)
        {
            next = frameStartTimestamp + IntervalTicks;
        }
        NextFrameDueTimestamp = next;
    }

    private static long ComputeIntervalTicks(int targetFps, long frequency)
        => targetFps > 0 ? Math.Max(1L, (long)Math.Round(frequency / (double)targetFps)) : 0L;
}
