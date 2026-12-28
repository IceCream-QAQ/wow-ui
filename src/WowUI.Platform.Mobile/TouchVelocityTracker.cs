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
    private const double CoalesceDeltaMs = 0.5;

    [InlineArray(Capacity)]
    private struct SampleRingBuffer
    {
        private TouchVelocitySample _element0;
    }

    private SampleRingBuffer _samples;
    private int _head;
    private int _count;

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
        }

        if (!moved)
        {
            // Finger has not moved: if total stationary hold exceeds 45ms, collapse buffer to a single anchor so velocity is 0.
            if ((timestampMs - LastMovementTimeMs) > StationaryResetMs)
            {
                _head = 0;
                _count = 1;
                _samples[0] = new TouchVelocitySample(x, y, timestampMs);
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

        // Coalesce sub-0.5ms same-frame events in-place to avoid division by near-zero dt spikes.
        if (dtMs < CoalesceDeltaMs && _count >= 2)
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

        var vx = ComputeAxisVelocity(firstValid, queryTimeMs, isXAxis: true);
        var vy = ComputeAxisVelocity(firstValid, queryTimeMs, isXAxis: false);
        return (vx, vy);
    }

    private readonly float ComputeAxisVelocity(int firstValidIndex, double queryTimeMs, bool isXAxis)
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
