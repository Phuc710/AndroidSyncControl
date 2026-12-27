using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;

namespace AndroidSyncControl.Infrastructure.Host.Monitoring
{
    public enum MetricAvailability
    {
        Unknown = 0,
        Unavailable = 1,
        Available = 2,
    }

    public enum TelemetryScope
    {
        Host = 0,
        VirtualizationEngine = 1,
        AndroidGuest = 2,
        AndroidApplication = 3,
    }

    public enum MemoryMetricUnit
    {
        Bytes = 0,
        Megabytes = 1,
        Percent = 2,
    }

    /// <summary>
    /// Self-describing memory metric carrying explicit Source, Unit, Timestamp, Availability, and Measurement Scope.
    /// Prevents semantic mixing of Host physical RAM, Guest configured limits, and live Guest/App heaps.
    /// </summary>
    public sealed record ScopedMemoryMetric(
        string Name,
        long? Value,
        MemoryMetricUnit Unit,
        TelemetryScope Scope,
        MetricAvailability Availability,
        string Source,
        DateTimeOffset TimestampUtc,
        string? Note = null)
    {
        public bool TryGetBytes(out long bytes)
        {
            if (Availability != MetricAvailability.Available || !Value.HasValue || Value.Value < 0)
            {
                bytes = 0;
                return false;
            }
            if (Unit == MemoryMetricUnit.Bytes)
            {
                bytes = Value.Value;
                return true;
            }
            if (Unit == MemoryMetricUnit.Megabytes)
            {
                bytes = checked(Value.Value * 1024L * 1024L);
                return true;
            }
            bytes = 0;
            return false;
        }
    }

    public enum DiagnosticSeverity
    {
        Debug = 0,
        Info = 1,
        Warning = 2,
        Error = 3,
        Critical = 4,
    }

    public enum SamplingMode
    {
        Idle = 0,
        Active = 1,
        Pressure = 2,
        Transition = 3,
    }

    /// <summary>
    /// Centralized policy for L1 adaptive metric sampling, bounded buffers, structured diagnostics,
    /// and UI notification coalescing. Zero magic numbers outside this policy.
    /// </summary>
    public sealed record ObservabilityPolicyConfig
    {
        public TimeSpan IdleSamplingInterval { get; init; } = TimeSpan.FromSeconds(5);
        public TimeSpan ActiveSamplingInterval { get; init; } = TimeSpan.FromSeconds(2);
        public TimeSpan PressureSamplingInterval { get; init; } = TimeSpan.FromSeconds(1);
        public TimeSpan TransitionSamplingInterval { get; init; } = TimeSpan.FromMilliseconds(500);
        public TimeSpan MinSamplingInterval { get; init; } = TimeSpan.FromMilliseconds(250);
        public TimeSpan MaxSamplingInterval { get; init; } = TimeSpan.FromSeconds(30);

        public int RingBufferCapacity { get; init; } = 512;
        public int MinSamplesForPercentiles { get; init; } = 5;

        public int MaxDiagnosticLogEntries { get; init; } = 256;
        public TimeSpan DuplicateLogSuppressionWindow { get; init; } = TimeSpan.FromSeconds(10);
        public DiagnosticSeverity MinimumLogSeverity { get; init; } = DiagnosticSeverity.Info;

        public TimeSpan MinUiNotificationInterval { get; init; } = TimeSpan.FromMilliseconds(250);

        public void Validate()
        {
            if (MinSamplingInterval < TimeSpan.FromMilliseconds(50))
                throw new ArgumentOutOfRangeException(nameof(MinSamplingInterval), "MinSamplingInterval must be >= 50ms.");
            if (MaxSamplingInterval < MinSamplingInterval)
                throw new ArgumentOutOfRangeException(nameof(MaxSamplingInterval), "MaxSamplingInterval must be >= MinSamplingInterval.");

            ValidateInterval(IdleSamplingInterval, nameof(IdleSamplingInterval));
            ValidateInterval(ActiveSamplingInterval, nameof(ActiveSamplingInterval));
            ValidateInterval(PressureSamplingInterval, nameof(PressureSamplingInterval));
            ValidateInterval(TransitionSamplingInterval, nameof(TransitionSamplingInterval));

            if (RingBufferCapacity is < 4 or > 8192)
                throw new ArgumentOutOfRangeException(nameof(RingBufferCapacity), "RingBufferCapacity must be between 4 and 8192.");
            if (MinSamplesForPercentiles < 1 || MinSamplesForPercentiles > RingBufferCapacity)
                throw new ArgumentOutOfRangeException(nameof(MinSamplesForPercentiles), "MinSamplesForPercentiles must be between 1 and RingBufferCapacity.");
            if (MaxDiagnosticLogEntries is < 8 or > 4096)
                throw new ArgumentOutOfRangeException(nameof(MaxDiagnosticLogEntries), "MaxDiagnosticLogEntries must be between 8 and 4096.");
            if (DuplicateLogSuppressionWindow < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(DuplicateLogSuppressionWindow), "DuplicateLogSuppressionWindow cannot be negative.");
            if (MinUiNotificationInterval < TimeSpan.Zero || MinUiNotificationInterval > TimeSpan.FromSeconds(10))
                throw new ArgumentOutOfRangeException(nameof(MinUiNotificationInterval), "MinUiNotificationInterval must be between 0 and 10s.");
        }

        public TimeSpan ResolveInterval(SamplingMode mode)
        {
            var raw = mode switch
            {
                SamplingMode.Transition => TransitionSamplingInterval,
                SamplingMode.Pressure => PressureSamplingInterval,
                SamplingMode.Active => ActiveSamplingInterval,
                _ => IdleSamplingInterval,
            };

            if (raw < MinSamplingInterval) return MinSamplingInterval;
            if (raw > MaxSamplingInterval) return MaxSamplingInterval;
            return raw;
        }

        private void ValidateInterval(TimeSpan value, string paramName)
        {
            if (value < MinSamplingInterval || value > MaxSamplingInterval)
                throw new ArgumentOutOfRangeException(paramName, $"{paramName} must be within [{MinSamplingInterval}, {MaxSamplingInterval}].");
        }
    }

    /// <summary>
    /// Point-in-time host metric sample.
    /// Nullable metrics (CpuPercent, FrameTimeMs, GpuVramUsedMb) explicitly represent Unavailable
    /// measurements when no real telemetry source exists — never substituted with fake 0.0 values.
    /// CrashCount is explicitly a per-sample delta (number of crashes observed during this interval).
    /// </summary>
    public sealed record HostMetricSample(
        DateTimeOffset TimestampUtc,
        double? CpuPercent,
        long RamUsedMb,
        long RamAvailableMb,
        double? FrameTimeMs,
        int CrashCount,
        long? GpuVramUsedMb = null,
        long? HostCommittedMb = null);

    public sealed record HostMetricsSummary(
        int SampleCount,
        double? AvgCpuPercent,
        double? P95FrameTimeMs,
        long MinRamAvailableMb,
        int TotalCrashes,
        MetricAvailability CpuAvailability = MetricAvailability.Unavailable,
        MetricAvailability FrameTimeAvailability = MetricAvailability.Unavailable,
        int ValidCpuSampleCount = 0,
        double? MinCpuPercent = null,
        double? MaxCpuPercent = null,
        int ValidFrameSampleCount = 0,
        double? P50FrameTimeMs = null,
        double? P99FrameTimeMs = null,
        double? MinFrameTimeMs = null,
        double? MaxFrameTimeMs = null,
        long MaxRamAvailableMb = 0,
        long AvgRamAvailableMb = 0,
        long CumulativeCrashCount = 0,
        DateTimeOffset MeasurementTimestampUtc = default);

    public sealed record HostDiagnosticEvent(
        DateTimeOffset TimestampUtc,
        DiagnosticSeverity Severity,
        string Component,
        string Operation,
        string? InstanceId,
        long? DurationMs,
        string? ErrorCode,
        string? ErrorCategory,
        string? CorrelationId,
        string Message,
        int SuppressedDuplicateCount = 0);

    /// <summary>
    /// L1.9 — Thread-safe Host Observability Bounded Ring Buffer.
    /// Fixed-memory circular buffer with immutable snapshots, explicit unavailable-metric handling,
    /// delta + cumulative crash accounting, single-pass aggregation, and percentile sample-count gating.
    /// </summary>
    public sealed class HostMetricsRingBuffer
    {
        private readonly object _lock = new();
        private readonly HostMetricSample[] _buffer;
        private readonly int _defaultMinSamplesForPercentiles;
        private int _head;
        private int _count;
        private long _cumulativeCrashCount;
        private long _runningRamAvailSum;
        private double _runningCpuSum;
        private int _runningValidCpuCount;
        private int _runningValidFrameCount;
        private int _runningWindowCrashes;
        private long _version;
        private long _cachedSummaryVersion = -1;
        private int _cachedSummaryMinPct = -1;
        private HostMetricsSummary? _cachedSummary;

        public int Capacity => _buffer.Length;

        public int Count
        {
            get { lock (_lock) return _count; }
        }

        public long CumulativeCrashCount
        {
            get { lock (_lock) return _cumulativeCrashCount; }
        }

        public HostMetricsRingBuffer(int capacity = 512, int minSamplesForPercentiles = 1)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            if (minSamplesForPercentiles < 1) throw new ArgumentOutOfRangeException(nameof(minSamplesForPercentiles));
            _buffer = new HostMetricSample[capacity];
            _defaultMinSamplesForPercentiles = minSamplesForPercentiles;
        }

        public void Record(HostMetricSample sample)
        {
            ArgumentNullException.ThrowIfNull(sample);
            int deltaCrash = Math.Max(0, sample.CrashCount);
            lock (_lock)
            {
                // O(1) incremental eviction of overwritten slot when ring buffer is full
                if (_count == _buffer.Length)
                {
                    var evicted = _buffer[_head];
                    _runningRamAvailSum -= evicted.RamAvailableMb;
                    if (evicted.CpuPercent is double ec && !double.IsNaN(ec))
                    {
                        _runningCpuSum -= ec;
                        _runningValidCpuCount--;
                    }
                    if (evicted.FrameTimeMs is double eft && !double.IsNaN(eft))
                        _runningValidFrameCount--;
                    _runningWindowCrashes -= Math.Max(0, evicted.CrashCount);
                }

                _buffer[_head] = sample;
                _head = (_head + 1) % _buffer.Length;
                if (_count < _buffer.Length) _count++;

                // O(1) incremental addition of new slot
                _runningRamAvailSum += sample.RamAvailableMb;
                if (sample.CpuPercent is double nc && !double.IsNaN(nc))
                {
                    _runningCpuSum += nc;
                    _runningValidCpuCount++;
                }
                if (sample.FrameTimeMs is double nft && !double.IsNaN(nft))
                    _runningValidFrameCount++;
                _runningWindowCrashes += deltaCrash;
                _cumulativeCrashCount += deltaCrash;
                _version++;
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                Array.Clear(_buffer, 0, _buffer.Length);
                _head = 0;
                _count = 0;
                _cumulativeCrashCount = 0;
                _runningRamAvailSum = 0;
                _runningCpuSum = 0;
                _runningValidCpuCount = 0;
                _runningValidFrameCount = 0;
                _runningWindowCrashes = 0;
                _version++;
                _cachedSummary = null;
                _cachedSummaryVersion = -1;
            }
        }

        /// <summary>Returns an immutable point-in-time snapshot ordered oldest-to-newest.</summary>
        public IReadOnlyList<HostMetricSample> Snapshot()
        {
            lock (_lock)
            {
                if (_count == 0) return Array.Empty<HostMetricSample>();
                var copy = new HostMetricSample[_count];
                int start = (_count == _buffer.Length) ? _head : 0;
                for (int i = 0; i < _count; i++)
                {
                    copy[i] = _buffer[(start + i) % _buffer.Length];
                }
                return Array.AsReadOnly(copy);
            }
        }

        public HostMetricsSummary Summarize(int? minSamplesForPercentiles = null)
        {
            int minForPct = minSamplesForPercentiles ?? _defaultMinSamplesForPercentiles;
            if (minForPct < 1) throw new ArgumentOutOfRangeException(nameof(minSamplesForPercentiles));

            lock (_lock)
            {
                if (_cachedSummary is not null && _cachedSummaryVersion == _version && _cachedSummaryMinPct == minForPct)
                    return _cachedSummary;

                long cumulativeCrashes = _cumulativeCrashCount;
                if (_count == 0)
                {
                    var empty = new HostMetricsSummary(
                        SampleCount: 0,
                        AvgCpuPercent: null,
                        P95FrameTimeMs: null,
                        MinRamAvailableMb: 0,
                        TotalCrashes: 0,
                        CpuAvailability: MetricAvailability.Unavailable,
                        FrameTimeAvailability: MetricAvailability.Unavailable,
                        CumulativeCrashCount: cumulativeCrashes,
                        MeasurementTimestampUtc: DateTimeOffset.UtcNow);
                    _cachedSummary = empty;
                    _cachedSummaryVersion = _version;
                    _cachedSummaryMinPct = minForPct;
                    return empty;
                }

                // Single-pass in-place aggregation directly over ring buffer — zero HostMetricSample[] clone allocation
                int start = (_count == _buffer.Length) ? _head : 0;
                int bufLen = _buffer.Length;

                double cpuSum = 0;
                double cpuMin = double.MaxValue;
                double cpuMax = double.MinValue;
                int validCpu = 0;

                long ramMin = long.MaxValue;
                long ramMax = long.MinValue;
                long ramSum = 0;

                int validFrames = 0;
                int windowCrashes = 0;
                DateTimeOffset latestTs = _buffer[start].TimestampUtc;

                for (int i = 0; i < _count; i++)
                {
                    var s = _buffer[(start + i) % bufLen];
                    if (s.TimestampUtc > latestTs) latestTs = s.TimestampUtc;

                    if (s.CpuPercent is double c && !double.IsNaN(c))
                    {
                        cpuSum += c;
                        if (c < cpuMin) cpuMin = c;
                        if (c > cpuMax) cpuMax = c;
                        validCpu++;
                    }

                    if (s.RamAvailableMb < ramMin) ramMin = s.RamAvailableMb;
                    if (s.RamAvailableMb > ramMax) ramMax = s.RamAvailableMb;
                    ramSum += s.RamAvailableMb;

                    if (s.FrameTimeMs is double ft && !double.IsNaN(ft))
                        validFrames++;

                    windowCrashes += Math.Max(0, s.CrashCount);
                }

                double? p50 = null, p95 = null, p99 = null, minFrame = null, maxFrame = null;
                if (validFrames > 0)
                {
                    double[] rented = ArrayPool<double>.Shared.Rent(validFrames);
                    try
                    {
                        int idx = 0;
                        for (int i = 0; i < _count; i++)
                        {
                            if (_buffer[(start + i) % bufLen].FrameTimeMs is double ft && !double.IsNaN(ft))
                                rented[idx++] = ft;
                        }
                        Array.Sort(rented, 0, validFrames);
                        minFrame = rented[0];
                        maxFrame = rented[validFrames - 1];

                        if (validFrames >= minForPct)
                        {
                            p50 = PercentileSorted(rented, validFrames, 0.50);
                            p95 = PercentileSorted(rented, validFrames, 0.95);
                            p99 = PercentileSorted(rented, validFrames, 0.99);
                        }
                    }
                    finally
                    {
                        ArrayPool<double>.Shared.Return(rented);
                    }
                }

                var summary = new HostMetricsSummary(
                    SampleCount: _count,
                    AvgCpuPercent: validCpu > 0 ? Math.Round(cpuSum / validCpu, 2) : null,
                    P95FrameTimeMs: p95,
                    MinRamAvailableMb: ramMin,
                    TotalCrashes: windowCrashes,
                    CpuAvailability: validCpu > 0 ? MetricAvailability.Available : MetricAvailability.Unavailable,
                    FrameTimeAvailability: validFrames > 0 ? MetricAvailability.Available : MetricAvailability.Unavailable,
                    ValidCpuSampleCount: validCpu,
                    MinCpuPercent: validCpu > 0 ? Math.Round(cpuMin, 2) : null,
                    MaxCpuPercent: validCpu > 0 ? Math.Round(cpuMax, 2) : null,
                    ValidFrameSampleCount: validFrames,
                    P50FrameTimeMs: p50,
                    P99FrameTimeMs: p99,
                    MinFrameTimeMs: minFrame,
                    MaxFrameTimeMs: maxFrame,
                    MaxRamAvailableMb: ramMax,
                    AvgRamAvailableMb: ramSum / _count,
                    CumulativeCrashCount: cumulativeCrashes,
                    MeasurementTimestampUtc: latestTs);

                _cachedSummary = summary;
                _cachedSummaryVersion = _version;
                _cachedSummaryMinPct = minForPct;
                return summary;
            }
        }

        /// <summary>
        /// O(1) incremental snapshot of running averages/counts without scanning the ring buffer.
        /// </summary>
        public (int Count, long AvgRamAvailableMb, double? AvgCpuPercent, int WindowCrashes) GetIncrementalAveragesO1()
        {
            lock (_lock)
            {
                if (_count == 0) return (0, 0, null, 0);
                double? avgCpu = _runningValidCpuCount > 0 ? Math.Round(_runningCpuSum / _runningValidCpuCount, 2) : null;
                return (_count, _runningRamAvailSum / _count, avgCpu, _runningWindowCrashes);
            }
        }

        private static double PercentileSorted(double[] sorted, int length, double percentile)
        {
            int idx = Math.Clamp((int)Math.Ceiling(length * percentile) - 1, 0, length - 1);
            return sorted[idx];
        }
    }

    /// <summary>
    /// Bounded, thread-safe structured diagnostic event buffer with log-level filtering
    /// and duplicate error suppression. Never stores credentials, tokens, or private guest data.
    /// </summary>
    public sealed class HostDiagnosticLogBuffer
    {
        private readonly object _lock = new();
        private readonly HostDiagnosticEvent[] _buffer;
        private readonly Dictionary<string, (DateTimeOffset LastSeenUtc, int SuppressedCount)> _dedupWindow = new(StringComparer.Ordinal);
        private readonly TimeSpan _suppressionWindow;
        private readonly DiagnosticSeverity _minSeverity;
        private int _head;
        private int _count;
        private long _totalSuppressed;

        public int Capacity => _buffer.Length;

        public int Count
        {
            get { lock (_lock) return _count; }
        }

        public long TotalSuppressed
        {
            get { lock (_lock) return _totalSuppressed; }
        }

        public HostDiagnosticLogBuffer(ObservabilityPolicyConfig? policy = null)
        {
            var effective = policy ?? new ObservabilityPolicyConfig();
            effective.Validate();
            _buffer = new HostDiagnosticEvent[effective.MaxDiagnosticLogEntries];
            _suppressionWindow = effective.DuplicateLogSuppressionWindow;
            _minSeverity = effective.MinimumLogSeverity;
        }

        public bool TryRecord(
            DiagnosticSeverity severity,
            string component,
            string operation,
            string message,
            string? instanceId = null,
            long? durationMs = null,
            string? errorCode = null,
            string? errorCategory = null,
            string? correlationId = null,
            DateTimeOffset? timestampUtc = null)
        {
            if (severity < _minSeverity)
                return false;

            var now = timestampUtc ?? DateTimeOffset.UtcNow;
            string dedupKey = $"{(int)severity}|{component}|{operation}|{errorCode}|{message}";

            lock (_lock)
            {
                int priorSuppressed = 0;
                if (_suppressionWindow > TimeSpan.Zero && _dedupWindow.TryGetValue(dedupKey, out var prev))
                {
                    if ((now - prev.LastSeenUtc) < _suppressionWindow)
                    {
                        _dedupWindow[dedupKey] = (prev.LastSeenUtc, prev.SuppressedCount + 1);
                        _totalSuppressed++;
                        return false;
                    }
                    priorSuppressed = prev.SuppressedCount;
                }

                // Bound dedup dictionary size to prevent unbounded growth over long uptimes
                if (_dedupWindow.Count >= _buffer.Length * 2)
                    _dedupWindow.Clear();

                _dedupWindow[dedupKey] = (now, 0);

                var evt = new HostDiagnosticEvent(
                    TimestampUtc: now,
                    Severity: severity,
                    Component: component,
                    Operation: operation,
                    InstanceId: instanceId,
                    DurationMs: durationMs,
                    ErrorCode: errorCode,
                    ErrorCategory: errorCategory,
                    CorrelationId: correlationId,
                    Message: message,
                    SuppressedDuplicateCount: priorSuppressed);

                _buffer[_head] = evt;
                _head = (_head + 1) % _buffer.Length;
                if (_count < _buffer.Length) _count++;
                return true;
            }
        }

        public IReadOnlyList<HostDiagnosticEvent> Snapshot(DiagnosticSeverity? minSeverity = null)
        {
            lock (_lock)
            {
                if (_count == 0) return Array.Empty<HostDiagnosticEvent>();
                int start = (_count == _buffer.Length) ? _head : 0;
                if (minSeverity is null)
                {
                    var all = new HostDiagnosticEvent[_count];
                    for (int i = 0; i < _count; i++)
                        all[i] = _buffer[(start + i) % _buffer.Length];
                    return Array.AsReadOnly(all);
                }

                var filtered = new List<HostDiagnosticEvent>(_count);
                for (int i = 0; i < _count; i++)
                {
                    var item = _buffer[(start + i) % _buffer.Length];
                    if (item.Severity >= minSeverity.Value)
                        filtered.Add(item);
                }
                return filtered.AsReadOnly();
            }
        }

        public string ExportSafeJson(DiagnosticSeverity? minSeverity = null)
        {
            var events = Snapshot(minSeverity);
            return JsonSerializer.Serialize(events, new JsonSerializerOptions { WriteIndented = true });
        }

        public void Reset()
        {
            lock (_lock)
            {
                Array.Clear(_buffer, 0, _buffer.Length);
                _dedupWindow.Clear();
                _head = 0;
                _count = 0;
                _totalSuppressed = 0;
            }
        }
    }
}
