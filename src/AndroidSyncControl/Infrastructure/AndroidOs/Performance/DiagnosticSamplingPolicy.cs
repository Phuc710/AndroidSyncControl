using System;
using System.Collections.Generic;
using System.Threading;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Performance
{
    public sealed record AdaptiveSamplingDecision(
        MemoryPressureLevel Pressure,
        bool AllowFullTelemetry,
        bool AllowBackgroundSampling,
        int MaxBackgroundConcurrency,
        int RecommendedIntervalMs);

    /// <summary>
    /// Adaptive diagnostic sampling policy + bounded streaming Logcat diagnostics collector.
    /// Enforces severity filtering, duplicate suppression, sensitive-data redaction (reusing L2 RuntimeDiagnosticService),
    /// fixed retention capacity, and strict project-owned QA scope isolation (never collects tokens/accounts/third-party data).
    /// </summary>
    public sealed class DiagnosticSamplingPolicy
    {
        private readonly object _lock = new();
        private readonly LogcatEntry[] _ring;
        private readonly Dictionary<string, (long LastTsMs, int Suppressed)> _dedup = new(StringComparer.Ordinal);
        private readonly DiagnosticSeverity _minSeverity;
        private readonly long _dupSuppressionWindowMs;

        private int _head;
        private int _count;
        private long _totalIngested;
        private long _totalSuppressed;
        private long _totalRejectedUnauthorized;

        public int Capacity => _ring.Length;

        public DiagnosticSamplingPolicy(
            int retentionCapacity = 128,
            DiagnosticSeverity minSeverity = DiagnosticSeverity.Info,
            long dupSuppressionWindowMs = 5_000)
        {
            if (retentionCapacity is < 16 or > 2048)
                throw new ArgumentOutOfRangeException(nameof(retentionCapacity));
            _ring = new LogcatEntry[retentionCapacity];
            _minSeverity = minSeverity;
            _dupSuppressionWindowMs = Math.Max(0, dupSuppressionWindowMs);
        }

        public static AdaptiveSamplingDecision ResolveSamplingDecision(MemoryPressureLevel pressure) => pressure switch
        {
            MemoryPressureLevel.Critical => new AdaptiveSamplingDecision(pressure, false, false, 1, 30_000),
            MemoryPressureLevel.High => new AdaptiveSamplingDecision(pressure, false, false, 1, 15_000),
            MemoryPressureLevel.Moderate => new AdaptiveSamplingDecision(pressure, true, true, 1, 5_000),
            _ => new AdaptiveSamplingDecision(pressure, true, true, 2, 2_000),
        };

        /// <summary>
        /// Streams a single logcat diagnostic entry with severity filtering, project-owned scope enforcement,
        /// duplicate suppression, and sensitive-data redaction.
        /// </summary>
        public bool TryIngestLogcat(
            long monotonicTsMs,
            DiagnosticSeverity severity,
            string tag,
            string packageScope,
            string rawMessage,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (severity < _minSeverity)
                return false;

            // Only collect logs permitted from environment/system tags or project-owned QA fixtures
            bool allowedScope = string.Equals(packageScope, "system_qa", StringComparison.OrdinalIgnoreCase) ||
                                BinderIpcValidationService.IsAuthorizedTargetService(packageScope, out _);
            if (!allowedScope)
            {
                lock (_lock) _totalRejectedUnauthorized++;
                return false;
            }

            string redacted = RuntimeDiagnosticService.RedactSensitiveText(rawMessage ?? string.Empty);
            string dedupKey = $"{(int)severity}|{tag}|{packageScope}|{redacted}";

            lock (_lock)
            {
                int priorSuppressed = 0;
                if (_dupSuppressionWindowMs > 0 && _dedup.TryGetValue(dedupKey, out var prev))
                {
                    if ((monotonicTsMs - prev.LastTsMs) >= 0 && (monotonicTsMs - prev.LastTsMs) < _dupSuppressionWindowMs)
                    {
                        _dedup[dedupKey] = (prev.LastTsMs, prev.Suppressed + 1);
                        _totalSuppressed++;
                        return false;
                    }
                    priorSuppressed = prev.Suppressed;
                }

                if (_dedup.Count >= _ring.Length * 2)
                    _dedup.Clear();

                _dedup[dedupKey] = (monotonicTsMs, 0);
                _totalIngested++;

                _ring[_head] = new LogcatEntry(
                    monotonicTsMs,
                    severity,
                    string.IsNullOrWhiteSpace(tag) ? "AndroidQA" : tag,
                    packageScope,
                    redacted,
                    priorSuppressed);

                _head = (_head + 1) % _ring.Length;
                if (_count < _ring.Length) _count++;
                return true;
            }
        }

        public LogcatStreamSummary GetLogcatSummary()
        {
            lock (_lock)
            {
                var entries = new LogcatEntry[_count];
                int start = _count == _ring.Length ? _head : 0;
                for (int i = 0; i < _count; i++)
                    entries[i] = _ring[(start + i) % _ring.Length];

                return new LogcatStreamSummary(
                    Capacity: _ring.Length,
                    RetainedCount: _count,
                    TotalIngested: _totalIngested,
                    TotalSuppressedDuplicates: _totalSuppressed,
                    TotalRejectedUnauthorized: _totalRejectedUnauthorized,
                    Entries: entries);
            }
        }
    }
}

