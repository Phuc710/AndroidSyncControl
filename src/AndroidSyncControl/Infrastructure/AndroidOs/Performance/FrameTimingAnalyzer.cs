using System;
using System.Buffers;
using AndroidSyncControl.Infrastructure.Host.Monitoring;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Performance
{
    /// <summary>
    /// Fixed-capacity O(1) streaming frame timing analyzer.
    /// Computes Mean, EWMA, Incremental Variance, Dropped Frames, Jank Ratio, Median, P95, and P99.
    /// Zero heap allocation per ingested frame; uses ArrayPool&lt;double&gt;.Shared only when dirty snapshot percentiles are requested.
    /// Safely handles ring overflow, counter resets, invalid NaN/Infinity/negative samples, and duplicate timestamps.
    /// </summary>
    public sealed class FrameTimingAnalyzer
    {
        private readonly object _lock = new();
        private readonly double[] _durationsRing;
        private readonly bool[] _droppedRing;
        private readonly double _ewmaAlpha;
        private readonly double _jankBudgetMs;

        private int _head;
        private int _validCount;
        private long _totalObserved;
        private long _invalidCount;
        private long _counterResetCount;
        private long _droppedInWindow;
        private long _jankInWindow;
        private double _sumDuration;
        private double _sumSqDuration;
        private double _ewma;
        private bool _hasEwma;
        private long _lastTimestampMs = long.MinValue;

        private long _version;
        private long _cachedSnapshotVersion = -1;
        private FrameTimingSnapshot? _cachedSnapshot;

        public int Capacity => _durationsRing.Length;

        public FrameTimingAnalyzer(int capacity = 256, double ewmaAlpha = 0.20, double jankBudgetMs = 16.67)
        {
            if (capacity is < 16 or > 2048)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            if (ewmaAlpha is <= 0.0 or > 1.0)
                throw new ArgumentOutOfRangeException(nameof(ewmaAlpha));

            _durationsRing = new double[capacity];
            _droppedRing = new bool[capacity];
            _ewmaAlpha = ewmaAlpha;
            _jankBudgetMs = jankBudgetMs;
        }

        /// <summary>
        /// Ingests a single frame timing sample in O(1) time and 0 B managed heap allocation.
        /// Never sorts history on ingestion tick.
        /// </summary>
        public void RecordFrame(in FrameSample sample)
        {
            lock (_lock)
            {
                _totalObserved++;
                _version++;

                if (sample.IsCounterReset)
                {
                    _counterResetCount++;
                    ResetWindowUnlocked();
                    return;
                }

                if (!sample.IsValid ||
                    sample.MonotonicTimestampMs < 0 ||
                    double.IsNaN(sample.FrameDurationMs) ||
                    double.IsInfinity(sample.FrameDurationMs) ||
                    sample.FrameDurationMs <= 0.0 ||
                    sample.FrameDurationMs > 60_000.0)
                {
                    _invalidCount++;
                    return;
                }

                // Duplicate timestamps are accepted safely without corrupting monotonic state
                if (sample.MonotonicTimestampMs > _lastTimestampMs)
                    _lastTimestampMs = sample.MonotonicTimestampMs;

                double val = sample.FrameDurationMs;
                bool isJank = sample.IsDropped || val > _jankBudgetMs;

                if (_validCount == _durationsRing.Length)
                {
                    double evicted = _durationsRing[_head];
                    bool evictedDropped = _droppedRing[_head];
                    _sumDuration -= evicted;
                    _sumSqDuration = Math.Max(0.0, _sumSqDuration - (evicted * evicted));
                    if (evictedDropped) _droppedInWindow--;
                    if (evictedDropped || evicted > _jankBudgetMs) _jankInWindow--;
                }
                else
                {
                    _validCount++;
                }

                _durationsRing[_head] = val;
                _droppedRing[_head] = sample.IsDropped;
                _head = (_head + 1) % _durationsRing.Length;

                _sumDuration += val;
                _sumSqDuration += val * val;
                if (sample.IsDropped) _droppedInWindow++;
                if (isJank) _jankInWindow++;

                _ewma = _hasEwma ? (_ewmaAlpha * val) + ((1.0 - _ewmaAlpha) * _ewma) : val;
                _hasEwma = true;
            }
        }

        public FrameTimingSnapshot GetSnapshot()
        {
            lock (_lock)
            {
                if (_cachedSnapshot is not null && _cachedSnapshotVersion == _version)
                    return _cachedSnapshot;

                if (_validCount == 0)
                {
                    var empty = new FrameTimingSnapshot(
                        MetricAvailability.Unavailable,
                        _durationsRing.Length,
                        0,
                        _totalObserved,
                        _invalidCount,
                        _counterResetCount,
                        0,
                        null, null, null, null, null, null, null,
                        "No valid frame timing samples observed (Unavailable).");
                    _cachedSnapshot = empty;
                    _cachedSnapshotVersion = _version;
                    return empty;
                }

                int n = _validCount;
                double mean = _sumDuration / n;
                double variance = n > 1
                    ? Math.Max(0.0, (_sumSqDuration - (n * mean * mean)) / (n - 1))
                    : 0.0;
                double jankRatio = (double)_jankInWindow / n;

                double[] scratch = ArrayPool<double>.Shared.Rent(n);
                try
                {
                    Array.Copy(_durationsRing, 0, scratch, 0, n);
                    Array.Sort(scratch, 0, n);
                    double median = PercentileSorted(scratch, n, 0.50);
                    double p95 = PercentileSorted(scratch, n, 0.95);
                    double p99 = PercentileSorted(scratch, n, 0.99);

                    var snap = new FrameTimingSnapshot(
                        MetricAvailability.Available,
                        _durationsRing.Length,
                        n,
                        _totalObserved,
                        _invalidCount,
                        _counterResetCount,
                        _droppedInWindow,
                        Math.Round(mean, 3),
                        Math.Round(median, 3),
                        Math.Round(p95, 3),
                        Math.Round(p99, 3),
                        Math.Round(_ewma, 3),
                        Math.Round(variance, 3),
                        Math.Round(jankRatio, 4),
                        $"Frames={n}/{_durationsRing.Length}, Mean={mean:F2}ms, P95={p95:F2}ms, P99={p99:F2}ms, Jank={jankRatio:P1}.");
                    _cachedSnapshot = snap;
                    _cachedSnapshotVersion = _version;
                    return snap;
                }
                finally
                {
                    ArrayPool<double>.Shared.Return(scratch);
                }
            }
        }

        private void ResetWindowUnlocked()
        {
            Array.Clear(_durationsRing);
            Array.Clear(_droppedRing);
            _head = 0;
            _validCount = 0;
            _droppedInWindow = 0;
            _jankInWindow = 0;
            _sumDuration = 0.0;
            _sumSqDuration = 0.0;
            _ewma = 0.0;
            _hasEwma = false;
        }

        private static double PercentileSorted(double[] sorted, int count, double p)
        {
            if (count == 1) return sorted[0];
            double rank = p * (count - 1);
            int lo = (int)Math.Floor(rank);
            int hi = (int)Math.Ceiling(rank);
            return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
        }
    }
}

