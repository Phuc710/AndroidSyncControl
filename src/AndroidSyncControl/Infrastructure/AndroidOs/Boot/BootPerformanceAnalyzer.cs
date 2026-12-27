using System;
using System.Buffers;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Boot
{
    /// <summary>
    /// Mode-isolated (ColdBoot / SnapshotRestore / Restart) historical boot performance analyzer.
    /// Records ONLY completed successful boots, computes Median, P95 (ArrayPool scratch sort), EWMA,
    /// variance, degradation detection, and validated bounded adaptive timeouts.
    /// </summary>
    public sealed class BootPerformanceAnalyzer
    {
        private sealed class ModeWindow
        {
            public readonly double[] Samples;
            public int Head;
            public int Count;
            public double Ewma;
            public bool HasEwma;
            public double Latest;

            public ModeWindow(int capacity) => Samples = new double[capacity];
        }

        private readonly object _lock = new();
        private readonly BootAdaptiveTimeoutPolicy _policy;
        private readonly ModeWindow[] _modes;

        public BootAdaptiveTimeoutPolicy Policy => _policy;

        public BootPerformanceAnalyzer(BootAdaptiveTimeoutPolicy? policy = null)
        {
            _policy = policy ?? new BootAdaptiveTimeoutPolicy();
            _policy.Validate();

            _modes = new[]
            {
                new ModeWindow(_policy.MaxHistoryPerMode), // ColdBoot
                new ModeWindow(_policy.MaxHistoryPerMode), // SnapshotRestore
                new ModeWindow(_policy.MaxHistoryPerMode), // Restart
            };
        }

        /// <summary>
        /// Records a completed successful boot duration for the given boot mode.
        /// Explicitly rejects failed, timed-out, cancelled, or non-positive durations.
        /// </summary>
        public bool TryRecordSuccessfulBoot(BootMode mode, long durationMs, BootVerificationStatus bootCompletion, BootFailureClassification failure)
        {
            if (bootCompletion != BootVerificationStatus.Passed ||
                failure != BootFailureClassification.None ||
                durationMs <= 0)
            {
                return false;
            }

            lock (_lock)
            {
                var w = _modes[(int)mode];
                double val = durationMs;
                w.Samples[w.Head] = val;
                w.Head = (w.Head + 1) % w.Samples.Length;
                if (w.Count < w.Samples.Length) w.Count++;

                w.Latest = val;
                w.Ewma = w.HasEwma
                    ? (_policy.EwmaAlpha * val) + ((1.0 - _policy.EwmaAlpha) * w.Ewma)
                    : val;
                w.HasEwma = true;
                return true;
            }
        }

        public BootPerformanceStatistics GetStatistics(BootMode mode)
        {
            lock (_lock)
            {
                var w = _modes[(int)mode];
                long defaultTimeout = _policy.GetDefaultTimeoutMs(mode);

                if (w.Count == 0)
                {
                    return new BootPerformanceStatistics(
                        Mode: mode,
                        SampleCount: 0,
                        MedianMs: null,
                        P95Ms: null,
                        EwmaMs: null,
                        VarianceMs2: null,
                        LatestDurationMs: null,
                        AdaptiveTimeoutActive: false,
                        RecommendedTimeoutMs: defaultTimeout,
                        PerformanceDegradationDetected: false,
                        Explanation: $"No completed {mode} samples recorded; using static policy timeout ({defaultTimeout} ms).");
                }

                int n = w.Count;
                double[] rented = ArrayPool<double>.Shared.Rent(n);
                try
                {
                    double sum = 0;
                    for (int i = 0; i < n; i++)
                    {
                        double v = w.Samples[i];
                        rented[i] = v;
                        sum += v;
                    }

                    double mean = sum / n;
                    double sqSum = 0;
                    for (int i = 0; i < n; i++)
                    {
                        double diff = rented[i] - mean;
                        sqSum += diff * diff;
                    }
                    double variance = n > 1 ? sqSum / (n - 1) : 0.0;

                    Array.Sort(rented, 0, n);
                    double median = ComputePercentileSorted(rented, n, 0.50);
                    double p95 = ComputePercentileSorted(rented, n, 0.95);

                    bool adaptiveActive = n >= _policy.MinSamplesForAdaptive;
                    long recommended = adaptiveActive
                        ? Math.Clamp((long)Math.Ceiling(p95 * _policy.P95SafetyMultiplier), _policy.MinTimeoutMs, _policy.MaxTimeoutMs)
                        : defaultTimeout;

                    bool degraded = adaptiveActive && median > 0 && (w.Latest / median) >= _policy.DegradationRatioThreshold;

                    string explanation = adaptiveActive
                        ? $"Adaptive {mode} timeout={recommended} ms from {n} samples (Median={median:F0} ms, P95={p95:F0} ms, EWMA={w.Ewma:F0} ms, Degraded={degraded})."
                        : $"Insufficient {mode} samples ({n}/{_policy.MinSamplesForAdaptive}) for adaptive timeout; using static timeout ({defaultTimeout} ms).";

                    return new BootPerformanceStatistics(
                        Mode: mode,
                        SampleCount: n,
                        MedianMs: Math.Round(median, 2),
                        P95Ms: Math.Round(p95, 2),
                        EwmaMs: Math.Round(w.Ewma, 2),
                        VarianceMs2: Math.Round(variance, 2),
                        LatestDurationMs: w.Latest,
                        AdaptiveTimeoutActive: adaptiveActive,
                        RecommendedTimeoutMs: recommended,
                        PerformanceDegradationDetected: degraded,
                        Explanation: explanation);
                }
                finally
                {
                    ArrayPool<double>.Shared.Return(rented);
                }
            }
        }

        private static double ComputePercentileSorted(double[] sorted, int count, double p)
        {
            if (count == 1) return sorted[0];
            double rank = p * (count - 1);
            int lo = (int)Math.Floor(rank);
            int hi = (int)Math.Ceiling(rank);
            if (lo == hi) return sorted[lo];
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
        }
    }
}

