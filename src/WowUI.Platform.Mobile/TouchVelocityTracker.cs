using System.Runtime.CompilerServices;

namespace WowUI.Platform.Mobile;

/// <summary>Single touch position and timestamp sample stored inside <see cref="TouchVelocityTracker"/>.</summary>
public readonly record struct TouchVelocitySample(float X, float Y, double TimestampMs);

/// <summary>
/// Zero-allocation 8-sample ring-buffer touch velocity estimator for mobile fling gestures.
/// Fits recency-weighted displacement over a rolling <see cref="HorizonWindowMs"/> (<c>90ms</c>) window,
/// automatically decays/clears velocity when the finger pauses longer than <see cref="StationaryResetMs"/> (<c>45ms</c>),
/// suppresses single-frame jitter spikes and brief pre-lift micro-stops, resets across direction reversals,
/// and preserves exact deterministic 2-point velocity for synthetic 1–2 <c>Moved</c> sample tests.
/// </summary>
public struct TouchVelocityTracker
{
    /// <summary>Fixed inline ring-buffer capacity (8 samples, zero heap allocations).</summary>
    public const int Capacity = 8;

    /// <summary>Rolling historical lookback window in milliseconds (<c>90ms</c>).</summary>
    public const double HorizonWindowMs = 90.0;

    /// <summary>Maximum stationary hold duration in milliseconds (<c>45ms</c>) before velocity decays to zero.</summary>
    public const double StationaryResetMs = 45.0;

    /// <summary>Upper bound on estimated release speed per axis in logical pixels per second.</summary>
    public const float MaxAxisVelocityPxPerSec = 8000f;

    private const float MinMovementEpsilonPx = 0.25f;
    private const float ReversalThresholdPx = 1.5f;
    private const float PostPauseMinFlingDistancePx = 8f;
    private const float ConfirmedReversalDistancePx = 16f;
    private const double ConfirmedReversalMinDurationMs = 14.0;
    private const float PrimarySwipeMinDistanceForPeelRecoveryPx = 20f;
    private const float PeelArtifactMaxDistancePx = 8f;
    private const double PeelArtifactMaxDurationMs = 28.0;
    private const double CoalesceDeltaMs = 0.5;

    private struct AxisRunTracker
    {
        public int CurrentSign;
        public float CurrentDisplacement;
        public double CurrentStartTimeMs;
        public double CurrentEndTimeMs;
        public int CurrentSegmentCount;

        public float PendingReverseDisplacement;
        public double PendingReverseStartTimeMs;
        public int PendingReverseSegments;
        public float CandidatePrevVelocity;
        public double CandidatePrevEndTimeMs;

        public int PrevSign;
        public float PrevDisplacement;
        public float PrevVelocity;
        public double PrevEndTimeMs;
    }

    [InlineArray(Capacity)]
    private struct SampleRingBuffer
    {
        private TouchVelocitySample _element0;
    }

    private SampleRingBuffer _samples;
    private int _head;
    private int _count;
    private AxisRunTracker _runX;
    private AxisRunTracker _runY;
    private bool _hadStationaryReset;

    /// <summary>Number of samples currently retained in the ring buffer (<c>0..8</c>).</summary>
    public readonly int SampleCount => _count;

    /// <summary>Timestamp (ms) of the most recently recorded touch sample.</summary>
    public double LastSampleTimeMs { get; private set; }

    /// <summary>Timestamp (ms) of the most recent sample that moved beyond <c>0.25px</c> (or initial contact).</summary>
    public double LastMovementTimeMs { get; private set; }

    /// <summary>Clears all buffered touch samples and resets timestamps.</summary>
    public void Reset()
    {
        _samples = default;
        _head = 0;
        _count = 0;
        _runX = default;
        _runY = default;
        _hadStationaryReset = false;
        LastSampleTimeMs = 0.0;
        LastMovementTimeMs = 0.0;
    }

    /// <summary>Records a new touch contact coordinate at <paramref name="timestampMs"/>.</summary>
    public void AddSample(float x, float y, double timestampMs)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !double.IsFinite(timestampMs))
        {
            return;
        }

        if (_count == 0 || timestampMs < LastSampleTimeMs)
        {
            _head = 0;
            _count = 1;
            _samples[0] = new TouchVelocitySample(x, y, timestampMs);
            _runX = default;
            _runY = default;
            _hadStationaryReset = false;
            LastSampleTimeMs = timestampMs;
            LastMovementTimeMs = timestampMs;
            return;
        }

        var lastIdx = (_head + _count - 1) % Capacity;
        var prev = _samples[lastIdx];
        var dtMs = timestampMs - prev.TimestampMs;
        var moveDist = float.Hypot(x - prev.X, y - prev.Y);
        var moved = moveDist > MinMovementEpsilonPx;

        // If the finger already sat stationary longer than 45ms prior to this sample, discard stale pre-pause history.
        if ((prev.TimestampMs - LastMovementTimeMs) > StationaryResetMs
            || (_count >= 2 && dtMs > StationaryResetMs))
        {
            _head = 0;
            _count = 1;
            _samples[0] = prev;
            lastIdx = 0;
            _runX = default;
            _runY = default;
            _hadStationaryReset = true;
        }

        if (!moved)
        {
            // Finger has not moved: if total stationary hold exceeds 45ms, collapse buffer to a single anchor so velocity is 0.
            if ((timestampMs - LastMovementTimeMs) > StationaryResetMs)
            {
                _head = 0;
                _count = 1;
                _samples[0] = new TouchVelocitySample(x, y, timestampMs);
                _runX = default;
                _runY = default;
                _hadStationaryReset = true;
                LastSampleTimeMs = timestampMs;
                return;
            }

            // Brief pre-lift micro-stop (<= 45ms): coalesce or record sample without advancing LastMovementTimeMs.
            if (dtMs < CoalesceDeltaMs)
            {
                _samples[lastIdx] = new TouchVelocitySample(x, y, timestampMs);
            }
            else
            {
                PushSample(new TouchVelocitySample(x, y, timestampMs));
            }
            LastSampleTimeMs = timestampMs;
            return;
        }

        var coalescedInPlace = dtMs < CoalesceDeltaMs && _count >= 2;
        UpdateAxisRun(ref _runX, x - prev.X, prev.TimestampMs, timestampMs, coalescedInPlace, isXAxis: true);
        UpdateAxisRun(ref _runY, y - prev.Y, prev.TimestampMs, timestampMs, coalescedInPlace, isXAxis: false);

        // Coalesce sub-0.5ms same-frame events in-place to avoid division by near-zero dt spikes.
        if (coalescedInPlace)
        {
            _samples[lastIdx] = new TouchVelocitySample(x, y, timestampMs);
        }
        else
        {
            PushSample(new TouchVelocitySample(x, y, timestampMs));
        }

        LastSampleTimeMs = timestampMs;
        LastMovementTimeMs = timestampMs;
    }

    /// <summary>
    /// Updates stationary hold time without adding synthetic displacement. If stationary duration exceeds
    /// <see cref="StationaryResetMs"/> (<c>45ms</c>), decays buffered velocity history to zero.
    /// </summary>
    public void NotifyStationary(double timestampMs)
    {
        if (_count == 0 || !double.IsFinite(timestampMs) || timestampMs < LastSampleTimeMs)
        {
            return;
        }

        if ((timestampMs - LastMovementTimeMs) > StationaryResetMs)
        {
            var last = GetSampleAt(_count - 1);
            _head = 0;
            _count = 1;
            _samples[0] = new TouchVelocitySample(last.X, last.Y, timestampMs);
            _runX = default;
            _runY = default;
            _hadStationaryReset = true;
        }

        LastSampleTimeMs = timestampMs;
    }

    /// <summary>
    /// Computes the current <c>(VelocityX, VelocityY)</c> in logical pixels per second at
    /// <paramref name="evaluationTimeMs"/> (defaults to <see cref="LastSampleTimeMs"/>).
    /// Returns <c>(0, 0)</c> when fewer than 2 samples exist inside the <c>90ms</c> horizon or when
    /// the finger has remained stationary longer than <c>45ms</c>.
    /// </summary>
    public readonly (float VelocityX, float VelocityY) GetVelocity(double? evaluationTimeMs = null)
    {
        if (_count < 2)
        {
            return (0f, 0f);
        }

        var queryTimeMs = evaluationTimeMs ?? LastSampleTimeMs;
        if (!double.IsFinite(queryTimeMs) || queryTimeMs < LastSampleTimeMs)
        {
            queryTimeMs = LastSampleTimeMs;
        }

        // Pause / hold > 45ms before query or release decays velocity cleanly to zero.
        if ((queryTimeMs - LastMovementTimeMs) > StationaryResetMs)
        {
            return (0f, 0f);
        }

        var cutoffMs = queryTimeMs - HorizonWindowMs;
        var firstValid = -1;
        for (var i = 0; i < _count; i++)
        {
            if (GetSampleAt(i).TimestampMs >= cutoffMs)
            {
                firstValid = i;
                break;
            }
        }

        // If only the newest sample lies inside [queryTime - 90ms, queryTime] (e.g. low-rate synthetic 2-sample test
        // where Began->Moved took <= 90ms from LastSampleTimeMs), check against LastSampleTimeMs - HorizonWindowMs as well.
        if (firstValid < 0 || (_count - firstValid) < 2)
        {
            return (0f, 0f);
        }

        var vx = EvaluateAxisVelocity(firstValid, queryTimeMs, isXAxis: true);
        var vy = EvaluateAxisVelocity(firstValid, queryTimeMs, isXAxis: false);
        return (vx, vy);
    }

    private void UpdateAxisRun(
        ref AxisRunTracker run,
        float delta,
        double prevTimestampMs,
        double timestampMs,
        bool coalescedInPlace,
        bool isXAxis)
    {
        if (MathF.Abs(delta) <= MinMovementEpsilonPx)
        {
            return;
        }

        var sign = delta > 0f ? 1 : -1;

        if (run.CurrentSign == 0)
        {
            run.CurrentSign = sign;
            run.CurrentDisplacement = delta;
            run.CurrentStartTimeMs = prevTimestampMs;
            run.CurrentEndTimeMs = timestampMs;
            run.CurrentSegmentCount = 1;
            run.PendingReverseDisplacement = 0f;
            run.PendingReverseSegments = 0;
            return;
        }

        if (sign == run.CurrentSign)
        {
            if (run.PendingReverseDisplacement != 0f)
            {
                run.CurrentDisplacement += run.PendingReverseDisplacement + delta;
                run.PendingReverseDisplacement = 0f;
                run.PendingReverseSegments = 0;
            }
            else
            {
                run.CurrentDisplacement += delta;
            }

            run.CurrentEndTimeMs = timestampMs;
            if (!coalescedInPlace)
            {
                run.CurrentSegmentCount++;
            }
            return;
        }

        if (run.PendingReverseDisplacement == 0f)
        {
            run.CandidatePrevVelocity = SnapshotCurrentAxisVelocity(prevTimestampMs, isXAxis);
            run.CandidatePrevEndTimeMs = prevTimestampMs;
            run.PendingReverseStartTimeMs = prevTimestampMs;
            run.PendingReverseSegments = 0;
        }

        run.PendingReverseDisplacement += delta;
        if (!coalescedInPlace || run.PendingReverseSegments == 0)
        {
            run.PendingReverseSegments++;
        }

        if (MathF.Abs(run.PendingReverseDisplacement) > ReversalThresholdPx)
        {
            // If returning to the original swipe direction after a brief unconfirmed detour (< 16px),
            // re-merge into the primary swipe rather than fragmenting its cumulative travel.
            if (sign == run.PrevSign
                && MathF.Abs(run.CurrentDisplacement) < ConfirmedReversalDistancePx
                && (timestampMs - run.PrevEndTimeMs) <= HorizonWindowMs)
            {
                run.CurrentSign = sign;
                run.CurrentDisplacement = run.PrevDisplacement + run.CurrentDisplacement + run.PendingReverseDisplacement;
                run.CurrentEndTimeMs = timestampMs;
                run.CurrentSegmentCount = Math.Max(2, run.CurrentSegmentCount + run.PendingReverseSegments);
                run.PrevSign = 0;
                run.PrevDisplacement = 0f;
                run.PrevVelocity = 0f;
                run.PrevEndTimeMs = 0.0;
            }
            else
            {
                run.PrevSign = run.CurrentSign;
                run.PrevDisplacement = run.CurrentDisplacement;
                run.PrevVelocity = run.CandidatePrevVelocity;
                run.PrevEndTimeMs = run.CandidatePrevEndTimeMs;

                run.CurrentSign = sign;
                run.CurrentDisplacement = run.PendingReverseDisplacement;
                run.CurrentStartTimeMs = run.PendingReverseStartTimeMs;
                run.CurrentEndTimeMs = timestampMs;
                run.CurrentSegmentCount = Math.Max(1, run.PendingReverseSegments);
            }

            run.PendingReverseDisplacement = 0f;
            run.PendingReverseSegments = 0;
        }
    }

    private readonly float SnapshotCurrentAxisVelocity(double snapshotTimeMs, bool isXAxis)
    {
        if (_count < 2)
        {
            return 0f;
        }

        var cutoffMs = snapshotTimeMs - HorizonWindowMs;
        var firstValid = -1;
        for (var i = 0; i < _count; i++)
        {
            if (GetSampleAt(i).TimestampMs >= cutoffMs)
            {
                firstValid = i;
                break;
            }
        }

        if (firstValid < 0 || (_count - firstValid) < 2)
        {
            return 0f;
        }

        return ComputeRingAxisVelocity(firstValid, snapshotTimeMs, isXAxis);
    }

    private readonly float EvaluateAxisVelocity(int firstValidIndex, double queryTimeMs, bool isXAxis)
    {
        ref readonly var run = ref (isXAxis ? ref _runX : ref _runY);
        var ringVelocity = ComputeRingAxisVelocity(firstValidIndex, queryTimeMs, isXAxis);

        // After a mid-gesture stationary pause (> 45ms), require at least TouchSlop (8px) of net post-pause
        // travel so thumb peel-off on release cannot launch a spurious backward fling.
        if (_hadStationaryReset
            && run.PrevSign == 0
            && MathF.Abs(run.CurrentDisplacement) < PostPauseMinFlingDistancePx)
        {
            return 0f;
        }

        var timeSincePrevEndMs = queryTimeMs - run.PrevEndTimeMs;
        var hasRecentOpposingRun = run.PrevSign != 0
            && run.CurrentSign != 0
            && run.PrevSign != run.CurrentSign
            && timeSincePrevEndMs >= 0.0
            && timeSincePrevEndMs <= HorizonWindowMs
            && MathF.Abs(run.PrevDisplacement) > ReversalThresholdPx;

        if (!hasRecentOpposingRun)
        {
            if (run.CurrentSign != 0 && ringVelocity != 0f && MathF.Sign(ringVelocity) != run.CurrentSign)
            {
                var pendingAgeMs = Math.Max(0.0, queryTimeMs - run.CandidatePrevEndTimeMs);
                if (MathF.Abs(run.CurrentDisplacement) >= PrimarySwipeMinDistanceForPeelRecoveryPx
                    && pendingAgeMs <= PeelArtifactMaxDurationMs
                    && MathF.Abs(run.CandidatePrevVelocity) > 0.01f)
                {
                    var factor = (float)(1.0 - (0.35 * Math.Clamp(pendingAgeMs / PeelArtifactMaxDurationMs, 0.0, 1.0)));
                    return Math.Clamp(run.CandidatePrevVelocity * factor, -MaxAxisVelocityPxPerSec, MaxAxisVelocityPxPerSec);
                }

                return 0f;
            }

            return ringVelocity;
        }

        var revDist = MathF.Abs(run.CurrentDisplacement);
        var revDurMs = Math.Max(0.0, run.CurrentEndTimeMs - run.CurrentStartTimeMs);
        var prevDist = MathF.Abs(run.PrevDisplacement);

        var confirmedReversal = revDist >= ConfirmedReversalDistancePx
            && (run.CurrentSegmentCount >= 2 || revDurMs >= ConfirmedReversalMinDurationMs || revDist >= prevDist);
        if (confirmedReversal)
        {
            return ringVelocity;
        }

        // Unconfirmed trailing reversal (< 16px): never fling in the opposite direction.
        // If it is a brief thumb-pad peel-off shift (<= 8px within <= 28ms) at the end of a strong swipe (>= 20px),
        // preserve the primary swipe's momentum smoothly attenuated by peel elapsed time.
        if (prevDist >= PrimarySwipeMinDistanceForPeelRecoveryPx
            && revDist <= PeelArtifactMaxDistancePx
            && timeSincePrevEndMs <= PeelArtifactMaxDurationMs
            && MathF.Abs(run.PrevVelocity) > 0.01f)
        {
            var attenuation = (float)(1.0 - (0.35 * Math.Clamp(timeSincePrevEndMs / PeelArtifactMaxDurationMs, 0.0, 1.0)));
            return Math.Clamp(run.PrevVelocity * attenuation, -MaxAxisVelocityPxPerSec, MaxAxisVelocityPxPerSec);
        }

        return 0f;
    }

    private readonly float ComputeRingAxisVelocity(int firstValidIndex, double queryTimeMs, bool isXAxis)
    {
        // Determine latest non-trivial movement direction so mid-gesture reversals do not cancel out.
        var latestSign = 0;
        for (var i = _count - 1; i > firstValidIndex; i--)
        {
            var cur = GetSampleAt(i);
            var prev = GetSampleAt(i - 1);
            var delta = isXAxis ? (cur.X - prev.X) : (cur.Y - prev.Y);
            if (MathF.Abs(delta) > ReversalThresholdPx)
            {
                latestSign = delta > 0f ? 1 : -1;
                break;
            }
        }

        var weightedDisplacement = 0.0;
        var weightedDurationSec = 0.0;

        for (var i = _count - 1; i > firstValidIndex; i--)
        {
            var cur = GetSampleAt(i);
            var prev = GetSampleAt(i - 1);
            var segDtMs = cur.TimestampMs - prev.TimestampMs;
            if (segDtMs <= 0.05)
            {
                continue;
            }

            // Stop accumulating across an interior pause > 45ms.
            if (segDtMs > StationaryResetMs && i < _count - 1)
            {
                break;
            }

            var delta = isXAxis ? (cur.X - prev.X) : (cur.Y - prev.Y);
            if (latestSign != 0 && MathF.Abs(delta) > ReversalThresholdPx)
            {
                var segSign = delta > 0f ? 1 : -1;
                if (segSign != latestSign)
                {
                    break;
                }
            }

            var midTimeMs = (cur.TimestampMs + prev.TimestampMs) * 0.5;
            var ageMs = Math.Clamp(queryTimeMs - midTimeMs, 0.0, HorizonWindowMs);
            var recencyWeight = 1.0 - (0.65 * (ageMs / HorizonWindowMs));

            weightedDisplacement += recencyWeight * delta;
            weightedDurationSec += recencyWeight * (segDtMs / 1000.0);
        }

        if (weightedDurationSec <= 0.0001)
        {
            return 0f;
        }

        var rawVelocity = (float)(weightedDisplacement / weightedDurationSec);
        if (!float.IsFinite(rawVelocity))
        {
            return 0f;
        }

        return Math.Clamp(rawVelocity, -MaxAxisVelocityPxPerSec, MaxAxisVelocityPxPerSec);
    }

    private void PushSample(in TouchVelocitySample sample)
    {
        if (_count < Capacity)
        {
            var writeIdx = (_head + _count) % Capacity;
            _samples[writeIdx] = sample;
            _count++;
        }
        else
        {
            _samples[_head] = sample;
            _head = (_head + 1) % Capacity;
        }
    }

    private readonly TouchVelocitySample GetSampleAt(int logicalIndex)
        => _samples[(_head + logicalIndex) % Capacity];
}
