using System;
using System.Collections.Generic;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Boot
{
    /// <summary>
    /// Streaming, zero-allocation-per-event boot timeline reducer.
    /// Complexity: O(1) amortized per event; O(M + W) fixed pre-allocated memory
    /// where M = 11 fixed milestones and W = bounded event history ring buffer capacity.
    /// Never competes with L1 InstanceLifecycleStateMachine; strictly reduces observed runtime boot evidence.
    /// </summary>
    public sealed class BootTimelineReducer
    {
        public const int MilestoneCount = 11;
        public const int DefaultHistoryCapacity = 128;

        private readonly object _lock = new();
        private readonly int _historyCapacity;
        private readonly BootTimelineEvent[] _historyRing;

        // Pre-allocated O(M) milestone tracking slots — zero per-event heap allocation
        private readonly bool[] _observed = new bool[MilestoneCount];
        private readonly long[] _firstTs = new long[MilestoneCount];
        private readonly long[] _lastTs = new long[MilestoneCount];
        private readonly long[] _obsCount = new long[MilestoneCount];
        private readonly long[] _outOfOrderCount = new long[MilestoneCount];
        private readonly string?[] _sources = new string?[MilestoneCount];

        private long _sessionId;
        private BootMode _mode;
        private long _sessionStartMs;
        private bool _sessionActive;
        private bool _sessionTerminated;
        private bool _adbConnectedObserved;
        private long _maxAcceptedTsMs;
        private bool _hasAcceptedTs;

        private BootFailureClassification _failure = BootFailureClassification.None;
        private string? _terminationReason;

        private int _ringHead;
        private int _ringCount;
        private long _historyEvictions;

        private long _totalEventsProcessed;
        private long _duplicateEvents;
        private long _outOfOrderEvents;
        private long _rejectedOldSessionEvents;
        private long _rejectedInvalidTimestampEvents;

        public long CurrentSessionId { get { lock (_lock) return _sessionId; } }
        public int HistoryCapacity => _historyCapacity;

        public BootTimelineReducer(int historyCapacity = DefaultHistoryCapacity)
        {
            if (historyCapacity is < 8 or > 4096)
                throw new ArgumentOutOfRangeException(nameof(historyCapacity), "HistoryCapacity must be in [8..4096].");

            _historyCapacity = historyCapacity;
            _historyRing = new BootTimelineEvent[historyCapacity];
        }

        /// <summary>
        /// Starts a brand-new isolated boot session, clearing all prior runtime milestones and BootCompleted state.
        /// </summary>
        public void StartSession(long sessionId, BootMode mode, long sessionStartMonotonicMs)
        {
            if (sessionId <= 0)
                throw new ArgumentOutOfRangeException(nameof(sessionId), "SessionId must be > 0.");
            if (sessionStartMonotonicMs < 0)
                throw new ArgumentOutOfRangeException(nameof(sessionStartMonotonicMs), "Monotonic start timestamp cannot be negative.");

            lock (_lock)
            {
                Array.Clear(_observed);
                Array.Clear(_firstTs);
                Array.Clear(_lastTs);
                Array.Clear(_obsCount);
                Array.Clear(_outOfOrderCount);
                Array.Clear(_sources);
                Array.Clear(_historyRing);

                _sessionId = sessionId;
                _mode = mode;
                _sessionStartMs = sessionStartMonotonicMs;
                _sessionActive = true;
                _sessionTerminated = false;
                _adbConnectedObserved = false;
                _maxAcceptedTsMs = sessionStartMonotonicMs;
                _hasAcceptedTs = false;
                _failure = BootFailureClassification.None;
                _terminationReason = null;

                _ringHead = 0;
                _ringCount = 0;
                _historyEvictions = 0;
                _totalEventsProcessed = 0;
                _duplicateEvents = 0;
                _outOfOrderEvents = 0;
                _rejectedOldSessionEvents = 0;
                _rejectedInvalidTimestampEvents = 0;
            }
        }

        /// <summary>
        /// Ingests one boot event in O(1) time and 0 B managed heap allocation.
        /// Enforces session isolation, monotonic timestamp bounds, duplicate handling, out-of-order tracking,
        /// and strict separation of ADB transport readiness from Android boot completion.
        /// </summary>
        public BootEventIngestOutcome IngestEvent(in BootTimelineEvent ev)
        {
            lock (_lock)
            {
                _totalEventsProcessed++;

                if (!_sessionActive || ev.SessionId != _sessionId)
                {
                    _rejectedOldSessionEvents++;
                    return BootEventIngestOutcome.RejectedOldSession;
                }

                if (ev.MonotonicTimestampMs < 0 || ev.MonotonicTimestampMs < _sessionStartMs)
                {
                    _rejectedInvalidTimestampEvents++;
                    return BootEventIngestOutcome.RejectedInvalidTimestamp;
                }

                if (_sessionTerminated)
                {
                    return BootEventIngestOutcome.RejectedAfterTermination;
                }

                AppendToRingUnlocked(in ev);

                // Unexpected process exit terminates session with ProcessUnexpectedExit
                if (ev.IsProcessExit)
                {
                    _sessionTerminated = true;
                    _failure = BootFailureClassification.ProcessUnexpectedExit;
                    _terminationReason = $"Emulator process exited unexpectedly (exitCode={ev.ExitCode?.ToString() ?? "unknown"}).";
                    return BootEventIngestOutcome.Accepted;
                }

                // ADB connected alone MUST NEVER mark AndroidBootCompletion!
                if (ev.IsAdbTransportReadyOnly)
                {
                    bool adbOutOfOrder = _hasAcceptedTs && ev.MonotonicTimestampMs < _maxAcceptedTsMs;
                    if (!_hasAcceptedTs || ev.MonotonicTimestampMs > _maxAcceptedTsMs)
                    {
                        _maxAcceptedTsMs = ev.MonotonicTimestampMs;
                        _hasAcceptedTs = true;
                    }
                    bool alreadyAdb = _adbConnectedObserved;
                    _adbConnectedObserved = true;
                    if (alreadyAdb)
                    {
                        _duplicateEvents++;
                        return BootEventIngestOutcome.Duplicate;
                    }
                    if (adbOutOfOrder)
                    {
                        _outOfOrderEvents++;
                        return BootEventIngestOutcome.OutOfOrderAccepted;
                    }
                    return BootEventIngestOutcome.Accepted;
                }

                int idx = (int)ev.Milestone;
                if ((uint)idx >= MilestoneCount)
                {
                    _rejectedInvalidTimestampEvents++;
                    return BootEventIngestOutcome.RejectedInvalidTimestamp;
                }

                bool isOutOfOrder = _hasAcceptedTs && ev.MonotonicTimestampMs < _maxAcceptedTsMs;
                if (!_hasAcceptedTs || ev.MonotonicTimestampMs > _maxAcceptedTsMs)
                {
                    _maxAcceptedTsMs = ev.MonotonicTimestampMs;
                    _hasAcceptedTs = true;
                }

                if (_observed[idx])
                {
                    _duplicateEvents++;
                    _obsCount[idx]++;
                    if (ev.MonotonicTimestampMs < _firstTs[idx])
                        _firstTs[idx] = ev.MonotonicTimestampMs;
                    if (ev.MonotonicTimestampMs > _lastTs[idx])
                        _lastTs[idx] = ev.MonotonicTimestampMs;
                    if (isOutOfOrder)
                    {
                        _outOfOrderEvents++;
                        _outOfOrderCount[idx]++;
                    }
                    return BootEventIngestOutcome.Duplicate;
                }

                _observed[idx] = true;
                _firstTs[idx] = ev.MonotonicTimestampMs;
                _lastTs[idx] = ev.MonotonicTimestampMs;
                _obsCount[idx] = 1;
                _sources[idx] = ev.Source;

                if (isOutOfOrder)
                {
                    _outOfOrderEvents++;
                    _outOfOrderCount[idx]++;
                    return BootEventIngestOutcome.OutOfOrderAccepted;
                }

                return BootEventIngestOutcome.Accepted;
            }
        }

        public void RecordTimeout(long currentMonotonicMs, long budgetMs)
        {
            lock (_lock)
            {
                if (!_sessionActive || _sessionTerminated) return;
                _sessionTerminated = true;
                _failure = BootFailureClassification.Timeout;
                long elapsed = Math.Max(0, currentMonotonicMs - _sessionStartMs);
                _terminationReason = $"Boot timed out after {elapsed} ms (budget={budgetMs} ms); timeout is distinct from crash.";
            }
        }

        public void RecordCancellation(string reason = "User cancelled boot operation.")
        {
            lock (_lock)
            {
                if (!_sessionActive || _sessionTerminated) return;
                _sessionTerminated = true;
                _failure = BootFailureClassification.Cancelled;
                _terminationReason = reason;
            }
        }

        public BootTimelineSummary GetSnapshot()
        {
            lock (_lock)
            {
                var milestones = new BootMilestoneRecord[MilestoneCount];
                int observedCount = 0;
                long? prevTs = null;

                for (int i = 0; i < MilestoneCount; i++)
                {
                    if (_observed[i])
                    {
                        observedCount++;
                        long first = _firstTs[i];
                        long? delta = prevTs.HasValue ? first - prevTs.Value : first - _sessionStartMs;
                        milestones[i] = new BootMilestoneRecord(
                            (BootMilestoneId)i,
                            Observed: true,
                            FirstTimestampMs: first,
                            LastTimestampMs: _lastTs[i],
                            DurationFromSessionStartMs: first - _sessionStartMs,
                            DeltaFromPreviousMilestoneMs: delta,
                            ObservationCount: _obsCount[i],
                            OutOfOrderCount: _outOfOrderCount[i],
                            Source: _sources[i]);
                        prevTs = first;
                    }
                    else
                    {
                        milestones[i] = new BootMilestoneRecord(
                            (BootMilestoneId)i, false, null, null, null, null, 0, 0, null);
                    }
                }

                var recent = new BootTimelineEvent[_ringCount];
                int start = _ringCount == _historyCapacity ? _ringHead : 0;
                for (int i = 0; i < _ringCount; i++)
                    recent[i] = _historyRing[(start + i) % _historyCapacity];

                // Independent status derivation (never infer milestone completion without evidence)
                var procReady = !_sessionActive
                    ? BootVerificationStatus.NotTested
                    : _failure == BootFailureClassification.ProcessUnexpectedExit
                        ? BootVerificationStatus.Failed
                        : _observed[(int)BootMilestoneId.EmulatorProcessStarted]
                            ? BootVerificationStatus.Passed
                            : BootVerificationStatus.Unknown;

                var fwReady = !_sessionActive
                    ? BootVerificationStatus.NotTested
                    : _observed[(int)BootMilestoneId.FrameworkReadiness]
                        ? BootVerificationStatus.Passed
                        : _sessionTerminated
                            ? BootVerificationStatus.Failed
                            : BootVerificationStatus.Unknown;

                bool allCoreObserved = _observed[(int)BootMilestoneId.AndroidBootCompletion] &&
                                       _observed[(int)BootMilestoneId.FrameworkReadiness] &&
                                       _observed[(int)BootMilestoneId.EmulatorProcessStarted];

                BootFailureClassification effectiveFailure = _failure;
                BootVerificationStatus bootCompleted;
                if (!_sessionActive)
                {
                    bootCompleted = BootVerificationStatus.NotTested;
                }
                else if (_failure != BootFailureClassification.None)
                {
                    bootCompleted = BootVerificationStatus.Failed;
                }
                else if (allCoreObserved)
                {
                    bootCompleted = BootVerificationStatus.Passed;
                }
                else if (_observed[(int)BootMilestoneId.AndroidBootCompletion])
                {
                    // BootCompletion signal arrived while required upstream milestones were never observed!
                    bootCompleted = BootVerificationStatus.Degraded;
                    effectiveFailure = BootFailureClassification.IncompleteBoot;
                }
                else
                {
                    bootCompleted = BootVerificationStatus.Unknown;
                }

                long? totalDuration = bootCompleted == BootVerificationStatus.Passed
                    ? _firstTs[(int)BootMilestoneId.AndroidBootCompletion] - _sessionStartMs
                    : null;

                string summary = !_sessionActive
                    ? "No active boot session."
                    : _terminationReason ??
                      (bootCompleted == BootVerificationStatus.Passed
                          ? $"Android boot completed cleanly in {totalDuration} ms ({observedCount}/{MilestoneCount} milestones)."
                          : $"Boot in progress/incomplete ({observedCount}/{MilestoneCount} milestones, ADB={_adbConnectedObserved}, BootCompleted={bootCompleted}).");

                return new BootTimelineSummary(
                    SessionId: _sessionId,
                    Mode: _mode,
                    ProcessReadiness: procReady,
                    FrameworkReadiness: fwReady,
                    BootCompletion: bootCompleted,
                    FailureClassification: effectiveFailure,
                    AdbConnectedObserved: _adbConnectedObserved,
                    TotalBootDurationMs: totalDuration,
                    ObservedMilestoneCount: observedCount,
                    TotalEventsProcessed: _totalEventsProcessed,
                    DuplicateEvents: _duplicateEvents,
                    OutOfOrderEvents: _outOfOrderEvents,
                    RejectedOldSessionEvents: _rejectedOldSessionEvents,
                    RejectedInvalidTimestampEvents: _rejectedInvalidTimestampEvents,
                    HistoryCapacity: _historyCapacity,
                    HistoryCount: _ringCount,
                    HistoryEvictions: _historyEvictions,
                    Milestones: milestones,
                    RecentEvents: recent,
                    Summary: summary);
            }
        }

        private void AppendToRingUnlocked(in BootTimelineEvent ev)
        {
            if (_ringCount == _historyCapacity)
                _historyEvictions++;
            else
                _ringCount++;

            _historyRing[_ringHead] = ev;
            _ringHead = (_ringHead + 1) % _historyCapacity;
        }
    }
}

