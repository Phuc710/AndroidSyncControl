using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AndroidSyncControl.Infrastructure.Host.Monitoring;

namespace AndroidSyncControl.Infrastructure.Kernel
{
    public enum StabilityClassification
    {
        InsufficientEvidence = 0,
        WarmUp = 1,
        NormalFluctuation = 2,
        SustainedResourcePressure = 3,
        PossibleResourceGrowth = 4,
        VerifiedFailure = 5,
    }

    /// <summary>
    /// Strict time-series telemetry sample carrying monotonic measurement time, source, scope, unit,
    /// availability, value, validity, and optional counter-reset marker.
    /// </summary>
    public readonly record struct TimeSeriesSample(
        long MonotonicTimestampMs,
        DateTimeOffset WallClockUtc,
        string Source,
        TelemetryScope Scope,
        MemoryMetricUnit Unit,
        MetricAvailability Availability,
        double? Value,
        bool IsValid = true,
        bool IsCounterReset = false);

    public sealed record TimeSeriesAnalyzerPolicy
    {
        public int WindowCapacity { get; init; } = 64;
        public double EmaAlpha { get; init; } = 0.25;
        public int MinSamplesForStability { get; init; } = 8;
        public int WarmUpSampleCount { get; init; } = 4;
        public long MinObservationSpanMs { get; init; } = 3_000;
        public double PressureEnterThreshold { get; init; } = 85.0;
        public double PressureHysteresisMargin { get; init; } = 5.0;
        public int SustainedPressureMinSamples { get; init; } = 5;
        public double GrowthSlopePerSecThreshold { get; init; } = 0.25;
        public double GrowthFloorDeltaThreshold { get; init; } = 5.0;
        public double GcSawtoothDropThreshold { get; init; } = 8.0;
        public bool IsMonotonicCounter { get; init; } = false;

        public void Validate()
        {
            if (WindowCapacity is < 8 or > 512)
                throw new ArgumentOutOfRangeException(nameof(WindowCapacity), "WindowCapacity must be in [8..512].");
            if (EmaAlpha is <= 0.0 or > 1.0)
                throw new ArgumentOutOfRangeException(nameof(EmaAlpha), "EmaAlpha must be in (0, 1].");
            if (MinSamplesForStability < 3 || MinSamplesForStability > WindowCapacity)
                throw new ArgumentOutOfRangeException(nameof(MinSamplesForStability));
            if (SustainedPressureMinSamples < 2)
                throw new ArgumentOutOfRangeException(nameof(SustainedPressureMinSamples));
            if (PressureHysteresisMargin < 0.0)
                throw new ArgumentOutOfRangeException(nameof(PressureHysteresisMargin));
        }
    }

    public sealed record TimeSeriesAnalysisSnapshot(
        string StreamName,
        TelemetryScope Scope,
        MemoryMetricUnit Unit,
        MetricAvailability Availability,
        int WindowCapacity,
        int ValidSampleCount,
        long TotalObservedSamples,
        long InvalidSampleCount,
        long MissingSampleCount,
        long CounterResetCount,
        double? LatestValue,
        double? SlidingMean,
        double? SlidingMin,
        double? SlidingMax,
        double? EmaValue,
        double? TrendSlopePerSecond,
        bool SustainedPressureActive,
        long? PressureOnsetMonotonicMs,
        int ConsecutiveHighSamples,
        int SawtoothDropCount,
        long ObservationSpanMs,
        StabilityClassification Stability,
        string Explanation,
        DateTimeOffset EvaluatedAtUtc);

    public sealed record CorrelatedObservabilityEvent(
        long MonotonicTimestampMs,
        DateTimeOffset WallClockUtc,
        DiagnosticSeverity Severity,
        string Component,
        string EventType,
        TelemetryScope Scope,
        string Message,
        int SuppressedDuplicates = 0);

    public sealed record EventResourceCorrelation(
        string CorrelationSummary,
        long? PressureOnsetMonotonicMs,
        long? TriggerOrSymptomEventMonotonicMs,
        long? TimeDeltaMs,
        string RoleClassification,
        bool CorrelationIsNotCausation,
        CorrelatedObservabilityEvent RelatedEvent);

    public sealed record ObservabilityStabilityReport(
        TimeSeriesAnalysisSnapshot HostMemoryPressureStream,
        TimeSeriesAnalysisSnapshot HostAvailableMemoryStream,
        TimeSeriesAnalysisSnapshot HostCommittedMemoryStream,
        TimeSeriesAnalysisSnapshot GuestMemoryStream,
        TimeSeriesAnalysisSnapshot AppHeapStream,
        IReadOnlyList<EventResourceCorrelation> Correlations,
        long SuppressedDuplicateEventCount,
        bool LiveGuestTelemetryMeasured,
        DateTimeOffset CapturedAtUtc);

    /// <summary>
    /// Fixed-memory, thread-safe, O(1)-update sliding-window time-series engine.
    /// Implements:
    /// - O(1) incremental sliding mean (push + evict)
    /// - O(1) amortized sliding min &amp; max via pre-allocated circular monotonic deques (zero per-sample allocation)
    /// - O(1) Exponential Moving Average (EMA)
    /// - O(1) incremental Ordinary Least Squares (OLS) linear trend slope over monotonic time
    /// - Natural GC sawtooth vs climbing-floor growth discrimination
    /// - Hysteresis-stabilized sustained pressure detector
    /// - Cached immutable snapshot reuse (zero allocation when unchanged).
    /// </summary>
    public sealed class BoundedTimeSeriesWindow
    {
        private readonly object _lock = new();
        private readonly string _streamName;
        private readonly TelemetryScope _scope;
        private readonly MemoryMetricUnit _unit;
        private readonly TimeSeriesAnalyzerPolicy _policy;
        private readonly int _cap;

        // Pre-allocated bounded ring buffers — zero per-sample heap allocations
        private readonly double[] _values;
        private readonly double[] _relTimesSec;
        private readonly long[] _seqIds;

        // Pre-allocated circular monotonic deques for O(1) amortized sliding Min/Max
        private readonly int[] _minIdxDeque;
        private readonly long[] _minSeqDeque;
        private int _minHead, _minTail, _minCount;

        private readonly int[] _maxIdxDeque;
        private readonly long[] _maxSeqDeque;
        private int _maxHead, _maxTail, _maxCount;

        private int _head;
        private int _validCount;
        private long _nextSeqId;
        private long _originMonotonicMs;
        private long _lastMonotonicMs;
        private double _lastValidValue;
        private bool _hasLastValid;

        // O(1) incremental sliding-window sums for mean & OLS slope
        private double _sumY;
        private double _sumT;
        private double _sumTT;
        private double _sumTY;
        private double _ema;
        private bool _hasEma;

        // Counters & hysteresis state
        private long _totalObserved;
        private long _invalidCount;
        private long _missingCount;
        private long _counterResetCount;
        private int _consecutiveHighSamples;
        private bool _inSustainedPressure;
        private long? _pressureOnsetMonotonicMs;
        private int _sawtoothDropsInWindow;
        private bool _hasVerifiedFailureEvent;
        private string? _verifiedFailureReason;

        private long _version;
        private long _cachedSnapshotVersion = -1;
        private TimeSeriesAnalysisSnapshot? _cachedSnapshot;

        public int Capacity => _cap;

        public BoundedTimeSeriesWindow(
            string streamName,
            TelemetryScope scope,
            MemoryMetricUnit unit,
            TimeSeriesAnalyzerPolicy? policy = null)
        {
            _streamName = streamName ?? throw new ArgumentNullException(nameof(streamName));
            _scope = scope;
            _unit = unit;
            _policy = policy ?? new TimeSeriesAnalyzerPolicy();
            _policy.Validate();

            _cap = _policy.WindowCapacity;
            _values = new double[_cap];
            _relTimesSec = new double[_cap];
            _seqIds = new long[_cap];

            _minIdxDeque = new int[_cap];
            _minSeqDeque = new long[_cap];
            _maxIdxDeque = new int[_cap];
            _maxSeqDeque = new long[_cap];
        }

        public void RecordVerifiedFailure(string reason)
        {
            lock (_lock)
            {
                _hasVerifiedFailureEvent = true;
                _verifiedFailureReason = reason;
                _version++;
            }
        }

        public void ClearVerifiedFailure()
        {
            lock (_lock)
            {
                _hasVerifiedFailureEvent = false;
                _verifiedFailureReason = null;
                _version++;
            }
        }

        /// <summary>
        /// Ingests a single sample in O(1) amortized time and 0 B managed heap allocation.
        /// Safely handles missing samples, invalid NaN/Infinity/negative values, and monotonic counter resets.
        /// </summary>
        public void Record(in TimeSeriesSample sample)
        {
            lock (_lock)
            {
                _totalObserved++;
                _version++;

                if (sample.Availability != MetricAvailability.Available || !sample.Value.HasValue)
                {
                    _missingCount++;
                    return;
                }

                double val = sample.Value.Value;
                if (!sample.IsValid || double.IsNaN(val) || double.IsInfinity(val) || val < 0.0 || sample.Unit != _unit || sample.Scope != _scope)
                {
                    _invalidCount++;
                    return;
                }

                // Monotonic timestamp guard (reject regressive timestamps unless explicit reset)
                if (_validCount > 0 && sample.MonotonicTimestampMs < _lastMonotonicMs && !sample.IsCounterReset)
                {
                    _invalidCount++;
                    return;
                }

                // Counter reset detection (explicit flag OR monotonic counter drop)
                bool counterReset = sample.IsCounterReset || (_policy.IsMonotonicCounter && _hasLastValid && val < _lastValidValue);
                if (counterReset)
                {
                    _counterResetCount++;
                    ResetWindowCore();
                }

                if (_validCount == 0)
                    _originMonotonicMs = sample.MonotonicTimestampMs;

                double tSec = (sample.MonotonicTimestampMs - _originMonotonicMs) / 1000.0;
                long seq = _nextSeqId++;

                // Track natural GC sawtooth downward drops before overwriting slot
                if (_hasLastValid && val < _lastValidValue - _policy.GcSawtoothDropThreshold)
                    _sawtoothDropsInWindow = Math.Min(_cap, _sawtoothDropsInWindow + 1);

                // O(1) evict oldest slot if full
                if (_validCount == _cap)
                {
                    double oldY = _values[_head];
                    double oldT = _relTimesSec[_head];
                    _sumY -= oldY;
                    _sumT -= oldT;
                    _sumTT -= oldT * oldT;
                    _sumTY -= oldT * oldY;
                }

                int slot = _head;
                _values[slot] = val;
                _relTimesSec[slot] = tSec;
                _seqIds[slot] = seq;
                _head = (_head + 1) % _cap;
                if (_validCount < _cap) _validCount++;

                // O(1) incremental OLS & mean update
                _sumY += val;
                _sumT += tSec;
                _sumTT += tSec * tSec;
                _sumTY += tSec * val;

                // O(1) EMA update
                _ema = _hasEma ? (_policy.EmaAlpha * val) + ((1.0 - _policy.EmaAlpha) * _ema) : val;
                _hasEma = true;

                // O(1) amortized Monotonic Deques for sliding Min & Max
                long minValidSeq = seq - _cap + 1;
                PushMinDeque(slot, seq, val, minValidSeq);
                PushMaxDeque(slot, seq, val, minValidSeq);

                // Hysteresis & sustained-pressure state machine
                UpdatePressureHysteresis(val, sample.MonotonicTimestampMs);

                _lastValidValue = val;
                _hasLastValid = true;
                _lastMonotonicMs = sample.MonotonicTimestampMs;
            }
        }

        /// <summary>
        /// Returns an immutable analysis snapshot; reuses cached snapshot with 0 B allocation when unchanged.
        /// </summary>
        public TimeSeriesAnalysisSnapshot GetSnapshot()
        {
            lock (_lock)
            {
                if (_cachedSnapshot is not null && _cachedSnapshotVersion == _version)
                    return _cachedSnapshot;

                var now = DateTimeOffset.UtcNow;
                if (_validCount == 0)
                {
                    var empty = new TimeSeriesAnalysisSnapshot(
                        StreamName: _streamName,
                        Scope: _scope,
                        Unit: _unit,
                        Availability: MetricAvailability.Unavailable,
                        WindowCapacity: _cap,
                        ValidSampleCount: 0,
                        TotalObservedSamples: _totalObserved,
                        InvalidSampleCount: _invalidCount,
                        MissingSampleCount: _missingCount,
                        CounterResetCount: _counterResetCount,
                        LatestValue: null,
                        SlidingMean: null,
                        SlidingMin: null,
                        SlidingMax: null,
                        EmaValue: null,
                        TrendSlopePerSecond: null,
                        SustainedPressureActive: false,
                        PressureOnsetMonotonicMs: null,
                        ConsecutiveHighSamples: 0,
                        SawtoothDropCount: 0,
                        ObservationSpanMs: 0,
                        Stability: _hasVerifiedFailureEvent ? StabilityClassification.VerifiedFailure : StabilityClassification.InsufficientEvidence,
                        Explanation: _hasVerifiedFailureEvent
                            ? $"Verified failure recorded: {_verifiedFailureReason}"
                            : $"Insufficient evidence (0 valid samples; {_scope} telemetry NOT MEASURED).",
                        EvaluatedAtUtc: now);
                    _cachedSnapshot = empty;
                    _cachedSnapshotVersion = _version;
                    return empty;
                }

                double mean = _sumY / _validCount;
                double min = _values[_minIdxDeque[_minHead]];
                double max = _values[_maxIdxDeque[_maxHead]];

                // O(1) OLS slope from sliding sums
                double denom = (_validCount * _sumTT) - (_sumT * _sumT);
                double? slopePerSec = denom > 1e-9
                    ? ((_validCount * _sumTY) - (_sumT * _sumY)) / denom
                    : 0.0;

                int oldestSlot = (_validCount == _cap) ? _head : 0;
                long spanMs = (long)Math.Round((_relTimesSec[(_head - 1 + _cap) % _cap] - _relTimesSec[oldestSlot]) * 1000.0);

                var (stability, explanation) = ClassifyStability(slopePerSec ?? 0.0, spanMs, oldestSlot);

                var snap = new TimeSeriesAnalysisSnapshot(
                    StreamName: _streamName,
                    Scope: _scope,
                    Unit: _unit,
                    Availability: MetricAvailability.Available,
                    WindowCapacity: _cap,
                    ValidSampleCount: _validCount,
                    TotalObservedSamples: _totalObserved,
                    InvalidSampleCount: _invalidCount,
                    MissingSampleCount: _missingCount,
                    CounterResetCount: _counterResetCount,
                    LatestValue: Math.Round(_lastValidValue, 3),
                    SlidingMean: Math.Round(mean, 3),
                    SlidingMin: Math.Round(min, 3),
                    SlidingMax: Math.Round(max, 3),
                    EmaValue: Math.Round(_ema, 3),
                    TrendSlopePerSecond: slopePerSec.HasValue ? Math.Round(slopePerSec.Value, 4) : null,
                    SustainedPressureActive: _inSustainedPressure,
                    PressureOnsetMonotonicMs: _pressureOnsetMonotonicMs,
                    ConsecutiveHighSamples: _consecutiveHighSamples,
                    SawtoothDropCount: _sawtoothDropsInWindow,
                    ObservationSpanMs: spanMs,
                    Stability: stability,
                    Explanation: explanation,
                    EvaluatedAtUtc: now);

                _cachedSnapshot = snap;
                _cachedSnapshotVersion = _version;
                return snap;
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                ResetWindowCore();
                _totalObserved = 0;
                _invalidCount = 0;
                _missingCount = 0;
                _counterResetCount = 0;
                _hasVerifiedFailureEvent = false;
                _verifiedFailureReason = null;
                _version++;
                _cachedSnapshot = null;
                _cachedSnapshotVersion = -1;
            }
        }

        private (StabilityClassification, string) ClassifyStability(double slopePerSec, long spanMs, int oldestSlot)
        {
            if (_hasVerifiedFailureEvent)
                return (StabilityClassification.VerifiedFailure, $"Verified failure observed: {_verifiedFailureReason}");

            if (_validCount < _policy.WarmUpSampleCount)
                return (StabilityClassification.InsufficientEvidence,
                    $"Insufficient evidence ({_validCount}/{_policy.MinSamplesForStability} samples; never conclude leak or stability from minimal samples).");

            if (_inSustainedPressure)
                return (StabilityClassification.SustainedResourcePressure,
                    $"Sustained resource pressure confirmed across {_consecutiveHighSamples} consecutive samples (EMA={_ema:F1}, enter={_policy.PressureEnterThreshold:F1}, exit={_policy.PressureEnterThreshold - _policy.PressureHysteresisMargin:F1}).");

            if (_validCount < _policy.MinSamplesForStability || spanMs < _policy.MinObservationSpanMs)
                return (StabilityClassification.WarmUp,
                    $"Warm-up observation phase ({_validCount} samples over {spanMs} ms; awaiting >= {_policy.MinSamplesForStability} samples and >= {_policy.MinObservationSpanMs} ms before trend classification).");

            // Check climbing floor (first half min vs second half min) to separate true growth from natural GC sawtooth
            int half = _validCount / 2;
            double firstHalfMin = double.MaxValue;
            double secondHalfMin = double.MaxValue;
            for (int i = 0; i < _validCount; i++)
            {
                double v = _values[(oldestSlot + i) % _cap];
                if (i < half) { if (v < firstHalfMin) firstHalfMin = v; }
                else { if (v < secondHalfMin) secondHalfMin = v; }
            }

            bool floorRising = (secondHalfMin - firstHalfMin) >= _policy.GrowthFloorDeltaThreshold;
            if (slopePerSec > _policy.GrowthSlopePerSecThreshold && floorRising)
            {
                return (StabilityClassification.PossibleResourceGrowth,
                    $"Possible resource growth detected: positive OLS slope ({slopePerSec:F3}/s) with rising baseline floor ({firstHalfMin:F1} -> {secondHalfMin:F1}) across {_validCount} samples over {spanMs} ms.");
            }

            if (_sawtoothDropsInWindow >= 2 && !floorRising)
            {
                return (StabilityClassification.NormalFluctuation,
                    $"Normal fluctuation (periodic GC/reclaim sawtooth cycles observed with stable baseline floor {firstHalfMin:F1} -> {secondHalfMin:F1}; bounded window only).");
            }

            return (StabilityClassification.NormalFluctuation,
                $"Normal fluctuation within bounded observation window ({_validCount} samples, {spanMs} ms, EMA={_ema:F1}, slope={slopePerSec:F3}/s; does not substitute for long-soak kernel proof).");
        }

        private void UpdatePressureHysteresis(double val, long monotonicMs)
        {
            double enter = _policy.PressureEnterThreshold;
            double exit = Math.Max(0.0, enter - _policy.PressureHysteresisMargin);

            if (val >= enter)
            {
                _consecutiveHighSamples++;
                if (!_inSustainedPressure && _consecutiveHighSamples >= _policy.SustainedPressureMinSamples)
                {
                    _inSustainedPressure = true;
                    _pressureOnsetMonotonicMs ??= monotonicMs;
                }
            }
            else
            {
                _consecutiveHighSamples = 0;
                if (_inSustainedPressure && _ema < exit)
                {
                    _inSustainedPressure = false;
                    _pressureOnsetMonotonicMs = null;
                }
            }
        }

        private void PushMinDeque(int slot, long seq, double val, long minValidSeq)
        {
            while (_minCount > 0 && _minSeqDeque[_minHead] < minValidSeq)
            {
                _minHead = (_minHead + 1) % _cap;
                _minCount--;
            }
            while (_minCount > 0)
            {
                int backPos = (_minTail - 1 + _cap) % _cap;
                if (_values[_minIdxDeque[backPos]] >= val)
                {
                    _minTail = backPos;
                    _minCount--;
                }
                else break;
            }
            _minIdxDeque[_minTail] = slot;
            _minSeqDeque[_minTail] = seq;
            _minTail = (_minTail + 1) % _cap;
            _minCount++;
        }

        private void PushMaxDeque(int slot, long seq, double val, long minValidSeq)
        {
            while (_maxCount > 0 && _maxSeqDeque[_maxHead] < minValidSeq)
            {
                _maxHead = (_maxHead + 1) % _cap;
                _maxCount--;
            }
            while (_maxCount > 0)
            {
                int backPos = (_maxTail - 1 + _cap) % _cap;
                if (_values[_maxIdxDeque[backPos]] <= val)
                {
                    _maxTail = backPos;
                    _maxCount--;
                }
                else break;
            }
            _maxIdxDeque[_maxTail] = slot;
            _maxSeqDeque[_maxTail] = seq;
            _maxTail = (_maxTail + 1) % _cap;
            _maxCount++;
        }

        private void ResetWindowCore()
        {
            _head = 0;
            _validCount = 0;
            _minHead = _minTail = _minCount = 0;
            _maxHead = _maxTail = _maxCount = 0;
            _sumY = _sumT = _sumTT = _sumTY = 0.0;
            _ema = 0.0;
            _hasEma = false;
            _hasLastValid = false;
            _consecutiveHighSamples = 0;
            _inSustainedPressure = false;
            _pressureOnsetMonotonicMs = null;
            _sawtoothDropsInWindow = 0;
            _cachedSnapshotVersion = -1;
        }
    }

    /// <summary>
    /// Bounded event–resource temporal correlator with duplicate log suppression.
    /// Explicitly distinguishes temporal correlation from causal proof (CorrelationIsNotCausation = true).
    /// </summary>
    public sealed class ObservabilityEventCorrelator
    {
        private readonly object _lock = new();
        private readonly CorrelatedObservabilityEvent[] _buffer;
        private readonly Dictionary<string, (long LastMonotonicMs, int Suppressed)> _dedup = new(StringComparer.Ordinal);
        private readonly long _dedupWindowMs;
        private readonly long _correlationWindowMs;
        private int _head;
        private int _count;
        private long _totalSuppressed;

        public long TotalSuppressed { get { lock (_lock) return _totalSuppressed; } }
        public int Count { get { lock (_lock) return _count; } }

        public ObservabilityEventCorrelator(int capacity = 64, long dedupWindowMs = 5_000, long correlationWindowMs = 10_000)
        {
            if (capacity < 4) throw new ArgumentOutOfRangeException(nameof(capacity));
            _buffer = new CorrelatedObservabilityEvent[capacity];
            _dedupWindowMs = Math.Max(0, dedupWindowMs);
            _correlationWindowMs = Math.Max(100, correlationWindowMs);
        }

        public bool TryRecordEvent(
            long monotonicMs,
            DiagnosticSeverity severity,
            string component,
            string eventType,
            TelemetryScope scope,
            string message)
        {
            string key = $"{(int)severity}|{component}|{eventType}|{scope}|{message}";
            lock (_lock)
            {
                int priorSuppressed = 0;
                if (_dedupWindowMs > 0 && _dedup.TryGetValue(key, out var prev))
                {
                    if ((monotonicMs - prev.LastMonotonicMs) < _dedupWindowMs)
                    {
                        _dedup[key] = (prev.LastMonotonicMs, prev.Suppressed + 1);
                        _totalSuppressed++;
                        return false;
                    }
                    priorSuppressed = prev.Suppressed;
                }

                if (_dedup.Count >= _buffer.Length * 2)
                    _dedup.Clear();
                _dedup[key] = (monotonicMs, 0);

                _buffer[_head] = new CorrelatedObservabilityEvent(
                    monotonicMs, DateTimeOffset.UtcNow, severity, component, eventType, scope, message, priorSuppressed);
                _head = (_head + 1) % _buffer.Length;
                if (_count < _buffer.Length) _count++;
                return true;
            }
        }

        public IReadOnlyList<EventResourceCorrelation> CorrelateWithPressure(long? pressureOnsetMs)
        {
            if (!pressureOnsetMs.HasValue)
                return Array.Empty<EventResourceCorrelation>();

            lock (_lock)
            {
                if (_count == 0) return Array.Empty<EventResourceCorrelation>();
                var results = new List<EventResourceCorrelation>();
                int start = (_count == _buffer.Length) ? _head : 0;

                for (int i = 0; i < _count; i++)
                {
                    var ev = _buffer[(start + i) % _buffer.Length];
                    long delta = ev.MonotonicTimestampMs - pressureOnsetMs.Value;
                    if (Math.Abs(delta) <= _correlationWindowMs)
                    {
                        string role = delta >= 0
                            ? "PostPressureSymptomCandidate"
                            : "PrePressurePrecedingEvent";
                        results.Add(new EventResourceCorrelation(
                            CorrelationSummary: $"{ev.Component}/{ev.EventType} occurred {delta:+#;-#;0} ms relative to pressure onset (temporal correlation only; not definitive causation).",
                            PressureOnsetMonotonicMs: pressureOnsetMs,
                            TriggerOrSymptomEventMonotonicMs: ev.MonotonicTimestampMs,
                            TimeDeltaMs: delta,
                            RoleClassification: role,
                            CorrelationIsNotCausation: true,
                            RelatedEvent: ev));
                    }
                }
                return results.AsReadOnly();
            }
        }
    }

    /// <summary>
    /// L3.7 — Canonical Kernel &amp; Host Observability Stability Analyzer.
    /// Zero background threads: strictly fed by existing HostInfrastructureController adaptive monitoring ticks.
    /// Separates Host, Android Guest, and Project-Owned Application streams; never creates fake Guest samples.
    /// </summary>
    public sealed class KernelObservabilityAnalyzer
    {
        public BoundedTimeSeriesWindow HostMemoryPressureStream { get; }
        public BoundedTimeSeriesWindow HostAvailableMemoryStream { get; }
        public BoundedTimeSeriesWindow HostCommittedMemoryStream { get; }
        public BoundedTimeSeriesWindow GuestMemoryStream { get; }
        public BoundedTimeSeriesWindow AppHeapStream { get; }
        public ObservabilityEventCorrelator EventCorrelator { get; }

        public KernelObservabilityAnalyzer(TimeSeriesAnalyzerPolicy? hostPressurePolicy = null)
        {
            HostMemoryPressureStream = new BoundedTimeSeriesWindow(
                "HostMemoryUsedPercent",
                TelemetryScope.Host,
                MemoryMetricUnit.Percent,
                hostPressurePolicy ?? new TimeSeriesAnalyzerPolicy
                {
                    WindowCapacity = 64,
                    PressureEnterThreshold = 85.0,
                    PressureHysteresisMargin = 5.0,
                    GrowthSlopePerSecThreshold = 0.15,
                    GrowthFloorDeltaThreshold = 3.0,
                });

            HostAvailableMemoryStream = new BoundedTimeSeriesWindow(
                "HostAvailableMemoryMb",
                TelemetryScope.Host,
                MemoryMetricUnit.Megabytes,
                new TimeSeriesAnalyzerPolicy { WindowCapacity = 64, PressureEnterThreshold = double.MaxValue });

            HostCommittedMemoryStream = new BoundedTimeSeriesWindow(
                "HostCommittedMemoryMb",
                TelemetryScope.Host,
                MemoryMetricUnit.Megabytes,
                new TimeSeriesAnalyzerPolicy { WindowCapacity = 64, PressureEnterThreshold = double.MaxValue, GrowthSlopePerSecThreshold = 1.0, GrowthFloorDeltaThreshold = 64.0 });

            // Guest & App streams remain empty (Unavailable / InsufficientEvidence) until real Android Guest emits samples
            GuestMemoryStream = new BoundedTimeSeriesWindow(
                "AndroidGuestAvailableMemoryMb",
                TelemetryScope.AndroidGuest,
                MemoryMetricUnit.Megabytes,
                new TimeSeriesAnalyzerPolicy { WindowCapacity = 64, PressureEnterThreshold = double.MaxValue });

            AppHeapStream = new BoundedTimeSeriesWindow(
                "ProjectAppManagedHeapMb",
                TelemetryScope.AndroidApplication,
                MemoryMetricUnit.Megabytes,
                new TimeSeriesAnalyzerPolicy { WindowCapacity = 64, PressureEnterThreshold = 12.0, PressureHysteresisMargin = 2.0, GrowthSlopePerSecThreshold = 0.05, GrowthFloorDeltaThreshold = 1.0 });

            EventCorrelator = new ObservabilityEventCorrelator(capacity: 64);
        }

        public static long GetMonotonicTimestampMs()
            => (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

        /// <summary>
        /// Ingests a real Windows Host telemetry tick in O(1) time without spawning any background worker.
        /// </summary>
        public void IngestHostTelemetrySample(
            long totalPhysMb,
            long availPhysMb,
            long? committedMb,
            DateTimeOffset wallClockUtc,
            long? monotonicMsOverride = null)
        {
            long mono = monotonicMsOverride ?? GetMonotonicTimestampMs();
            bool validPhys = totalPhysMb > 0 && availPhysMb >= 0 && availPhysMb <= totalPhysMb;
            double? usedPct = validPhys ? Math.Clamp((1.0 - (double)availPhysMb / totalPhysMb) * 100.0, 0.0, 100.0) : null;

            HostMemoryPressureStream.Record(new TimeSeriesSample(
                mono, wallClockUtc, "Win32.GlobalMemoryStatusEx", TelemetryScope.Host, MemoryMetricUnit.Percent,
                validPhys ? MetricAvailability.Available : MetricAvailability.Unavailable, usedPct, validPhys));

            HostAvailableMemoryStream.Record(new TimeSeriesSample(
                mono, wallClockUtc, "Win32.GlobalMemoryStatusEx", TelemetryScope.Host, MemoryMetricUnit.Megabytes,
                validPhys ? MetricAvailability.Available : MetricAvailability.Unavailable, validPhys ? availPhysMb : null, validPhys));

            HostCommittedMemoryStream.Record(new TimeSeriesSample(
                mono, wallClockUtc, "Win32.GlobalMemoryStatusEx.PageFileDelta", TelemetryScope.Host, MemoryMetricUnit.Megabytes,
                committedMb.HasValue ? MetricAvailability.Available : MetricAvailability.Unavailable, committedMb, committedMb is null or >= 0));
        }

        public ObservabilityStabilityReport CaptureStabilityReport()
        {
            var hostPct = HostMemoryPressureStream.GetSnapshot();
            var hostAvail = HostAvailableMemoryStream.GetSnapshot();
            var hostCommit = HostCommittedMemoryStream.GetSnapshot();
            var guestMem = GuestMemoryStream.GetSnapshot();
            var appHeap = AppHeapStream.GetSnapshot();
            var correlations = EventCorrelator.CorrelateWithPressure(hostPct.PressureOnsetMonotonicMs);

            return new ObservabilityStabilityReport(
                HostMemoryPressureStream: hostPct,
                HostAvailableMemoryStream: hostAvail,
                HostCommittedMemoryStream: hostCommit,
                GuestMemoryStream: guestMem,
                AppHeapStream: appHeap,
                Correlations: correlations,
                SuppressedDuplicateEventCount: EventCorrelator.TotalSuppressed,
                LiveGuestTelemetryMeasured: guestMem.ValidSampleCount > 0 || appHeap.ValidSampleCount > 0,
                CapturedAtUtc: DateTimeOffset.UtcNow);
        }
    }
}

