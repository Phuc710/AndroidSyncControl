using System;
using System.Collections.Generic;
using System.Threading;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Art
{
    /// <summary>
    /// L5.2 — Bounded, session-scoped ART runtime metrics aggregator.
    /// Uses a fixed-capacity ring buffer with O(1) incremental aggregation, event deduplication,
    /// invalid-sample rejection, and explicit session isolation (never reuses stale session evidence).
    /// </summary>
    public sealed class ArtPerformanceAnalyzer
    {
        private readonly object _lock = new();
        private readonly int _capacity;
        private readonly ArtObservationSample[] _ring;
        private readonly HashSet<string> _dedupKeys = new(StringComparer.Ordinal);
        private readonly Queue<string> _dedupOrder = new();

        private string _sessionId;
        private int _head;
        private int _count;
        private int _dedupCount;
        private int _invalidCount;
        private double _sumColdMs;
        private double _sumWarmMs;
        private double _peakThroughput;
        private long _totalAllocBytes;
        private int _totalGcCount;
        private double _totalGcPauseMs;
        private long _peakAppMemBytes;
        private int _failureCount;
        private ArtCompilationMode _lastObservedMode = ArtCompilationMode.Unknown;
        private ArtEvidenceOrigin _lastOrigin = ArtEvidenceOrigin.StaticMetadata;

        public ArtPerformanceAnalyzer(int windowCapacity = 128, string? initialSessionId = null)
        {
            if (windowCapacity <= 0 || windowCapacity > 4096)
                throw new ArgumentOutOfRangeException(nameof(windowCapacity), "windowCapacity must be in [1..4096].");

            _capacity = windowCapacity;
            _ring = new ArtObservationSample[windowCapacity];
            _sessionId = string.IsNullOrWhiteSpace(initialSessionId) ? Guid.NewGuid().ToString("N") : initialSessionId;
        }

        public string CurrentSessionId
        {
            get { lock (_lock) return _sessionId; }
        }

        public void Reset(string? newSessionId = null)
        {
            lock (_lock)
            {
                Array.Clear(_ring, 0, _ring.Length);
                _dedupKeys.Clear();
                _dedupOrder.Clear();
                _sessionId = string.IsNullOrWhiteSpace(newSessionId) ? Guid.NewGuid().ToString("N") : newSessionId;
                _head = 0;
                _count = 0;
                _dedupCount = 0;
                _invalidCount = 0;
                _sumColdMs = 0;
                _sumWarmMs = 0;
                _peakThroughput = 0;
                _totalAllocBytes = 0;
                _totalGcCount = 0;
                _totalGcPauseMs = 0;
                _peakAppMemBytes = 0;
                _failureCount = 0;
                _lastObservedMode = ArtCompilationMode.Unknown;
                _lastOrigin = ArtEvidenceOrigin.StaticMetadata;
            }
        }

        public bool TryIngestSample(ArtObservationSample sample)
        {
            if (!IsValidSample(sample))
            {
                lock (_lock) { _invalidCount++; }
                return false;
            }

            lock (_lock)
            {
                if (!string.Equals(sample.SessionId, _sessionId, StringComparison.Ordinal))
                {
                    _invalidCount++;
                    return false;
                }

                string dedupKey = $"{sample.SessionId}|{sample.ScenarioName}|{sample.TimestampUtc.UtcTicks}";
                if (_dedupKeys.Contains(dedupKey))
                {
                    _dedupCount++;
                    return false;
                }

                // Evict oldest when ring is full (O(1) bounded memory)
                if (_count == _capacity)
                {
                    var evicted = _ring[_head];
                    _sumColdMs -= evicted.ColdDurationMs;
                    _sumWarmMs -= evicted.WarmDurationMs;
                    _totalAllocBytes -= evicted.AllocatedBytes;
                    _totalGcCount -= evicted.GcCount;
                    _totalGcPauseMs -= evicted.GcPauseMs;
                    if (evicted.Failed) _failureCount--;

                    if (_dedupOrder.Count > 0)
                        _dedupKeys.Remove(_dedupOrder.Dequeue());
                }
                else
                {
                    _count++;
                }

                _ring[_head] = sample;
                _head = (_head + 1) % _capacity;
                _dedupKeys.Add(dedupKey);
                _dedupOrder.Enqueue(dedupKey);

                _sumColdMs += sample.ColdDurationMs;
                _sumWarmMs += sample.WarmDurationMs;
                _totalAllocBytes += sample.AllocatedBytes;
                _totalGcCount += sample.GcCount;
                _totalGcPauseMs += sample.GcPauseMs;
                if (sample.PeakAppMemoryBytes > _peakAppMemBytes)
                    _peakAppMemBytes = sample.PeakAppMemoryBytes;
                if (sample.Failed)
                    _failureCount++;

                double denomSec = Math.Max(sample.WarmDurationMs, sample.ColdDurationMs) / 1000.0;
                if (denomSec > 0 && sample.MethodInvocations > 0)
                {
                    double tput = sample.MethodInvocations / denomSec;
                    if (tput > _peakThroughput) _peakThroughput = tput;
                }

                if (sample.ObservedCompilationMode != ArtCompilationMode.Unknown)
                    _lastObservedMode = sample.ObservedCompilationMode;
                _lastOrigin = sample.EvidenceOrigin;

                return true;
            }
        }

        public ArtPerformanceSnapshot GetSnapshot()
        {
            lock (_lock)
            {
                return new ArtPerformanceSnapshot(
                    SampleCount: _count,
                    DeduplicatedCount: _dedupCount,
                    InvalidSampleCount: _invalidCount,
                    WindowCapacity: _capacity,
                    AverageColdMs: _count > 0 ? _sumColdMs / _count : 0,
                    AverageWarmMs: _count > 0 ? _sumWarmMs / _count : 0,
                    PeakThroughputMethodsPerSec: _peakThroughput,
                    TotalAllocatedBytes: _totalAllocBytes,
                    TotalGcCount: _totalGcCount,
                    TotalGcPauseMs: _totalGcPauseMs,
                    PeakAppMemoryBytes: _peakAppMemBytes,
                    FailureCount: _failureCount,
                    ObservedCompilationMode: _lastObservedMode,
                    EvidenceOrigin: _lastOrigin,
                    SessionId: _sessionId,
                    CapturedAtUtc: DateTimeOffset.UtcNow);
            }
        }

        private static bool IsValidSample(ArtObservationSample s)
        {
            if (string.IsNullOrWhiteSpace(s.SessionId) || string.IsNullOrWhiteSpace(s.ScenarioName))
                return false;
            if (double.IsNaN(s.ColdDurationMs) || double.IsInfinity(s.ColdDurationMs) || s.ColdDurationMs < 0)
                return false;
            if (double.IsNaN(s.WarmDurationMs) || double.IsInfinity(s.WarmDurationMs) || s.WarmDurationMs < 0)
                return false;
            if (double.IsNaN(s.GcPauseMs) || double.IsInfinity(s.GcPauseMs) || s.GcPauseMs < 0)
                return false;
            if (s.MethodInvocations < 0 || s.AllocatedBytes < 0 || s.GcCount < 0 || s.PeakAppMemoryBytes < 0)
                return false;
            return true;
        }
    }
}

