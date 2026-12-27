using System;
using System.Collections.Generic;

namespace AndroidSyncControl.Infrastructure.Host.Processes
{
    public enum InstanceState
    {
        Stopped,
        Initializing,
        Booting,
        Running,
        Stopping,
        Failed,
        Recovering,
    }

    public sealed record LifecycleTransition(
        InstanceState From,
        InstanceState To,
        string Reason,
        DateTimeOffset Timestamp);

    public sealed record LifecycleStateSnapshot(
        InstanceState State,
        int ConsecutiveFailures,
        int RecoveryAttempts,
        bool IsCircuitOpen,
        DateTimeOffset? LastTransitionAt);

    /// <summary>
    /// L1.8 — Thread-safe Process Lifecycle Finite State Machine with bounded history,
    /// atomic state snapshots, exponential backoff, and circuit breaker.
    /// </summary>
    public sealed class InstanceLifecycleStateMachine
    {
        private static readonly IReadOnlyDictionary<InstanceState, HashSet<InstanceState>> AllowedTransitions =
            new Dictionary<InstanceState, HashSet<InstanceState>>
            {
                [InstanceState.Stopped]      = new() { InstanceState.Initializing },
                [InstanceState.Initializing] = new() { InstanceState.Booting, InstanceState.Failed, InstanceState.Stopping },
                [InstanceState.Booting]      = new() { InstanceState.Running, InstanceState.Failed, InstanceState.Stopping },
                [InstanceState.Running]      = new() { InstanceState.Stopping, InstanceState.Failed },
                [InstanceState.Stopping]     = new() { InstanceState.Stopped, InstanceState.Failed },
                [InstanceState.Failed]       = new() { InstanceState.Recovering, InstanceState.Stopped },
                [InstanceState.Recovering]   = new() { InstanceState.Initializing, InstanceState.Failed, InstanceState.Stopped },
            };

        private readonly object _sync = new();
        private readonly Queue<LifecycleTransition> _history = new();
        private readonly int _maxConsecutiveFailures;
        private readonly int _maxHistoryCapacity;

        private InstanceState _state = InstanceState.Stopped;
        private int _consecutiveFailures;
        private int _recoveryAttempts;
        private DateTimeOffset? _lastTransitionAt;

        public InstanceState State
        {
            get { lock (_sync) return _state; }
        }

        public int ConsecutiveFailures
        {
            get { lock (_sync) return _consecutiveFailures; }
        }

        public int RecoveryAttempts
        {
            get { lock (_sync) return _recoveryAttempts; }
        }

        public bool IsCircuitOpen
        {
            get { lock (_sync) return _consecutiveFailures >= _maxConsecutiveFailures; }
        }

        /// <summary>Returns an immutable point-in-time copy of transition history (never leaks internal mutable collection).</summary>
        public IReadOnlyList<LifecycleTransition> History
        {
            get { lock (_sync) return _history.ToArray(); }
        }

        public InstanceLifecycleStateMachine(int maxConsecutiveFailures = 3, int maxHistoryCapacity = 128)
        {
            if (maxConsecutiveFailures < 1)
                throw new ArgumentOutOfRangeException(nameof(maxConsecutiveFailures), "Must be >= 1.");
            if (maxHistoryCapacity < 1)
                throw new ArgumentOutOfRangeException(nameof(maxHistoryCapacity), "Must be >= 1.");

            _maxConsecutiveFailures = maxConsecutiveFailures;
            _maxHistoryCapacity = maxHistoryCapacity;
        }

        /// <summary>Returns a consistent atomic snapshot of all FSM counters and state.</summary>
        public LifecycleStateSnapshot GetSnapshot()
        {
            lock (_sync)
            {
                return new LifecycleStateSnapshot(
                    _state,
                    _consecutiveFailures,
                    _recoveryAttempts,
                    _consecutiveFailures >= _maxConsecutiveFailures,
                    _lastTransitionAt);
            }
        }

        public bool TryTransition(InstanceState next, string reason = "")
        {
            lock (_sync)
            {
                if (next == _state) return true;
                if (!AllowedTransitions.TryGetValue(_state, out var allowed) || !allowed.Contains(next))
                    return false;

                if (next == InstanceState.Recovering && _consecutiveFailures >= _maxConsecutiveFailures)
                    return false;

                var now = DateTimeOffset.UtcNow;
                var prev = _state;
                _state = next;
                _lastTransitionAt = now;

                if (_history.Count >= _maxHistoryCapacity)
                    _history.Dequeue();
                _history.Enqueue(new LifecycleTransition(prev, next, reason, now));

                if (next == InstanceState.Failed)
                    _consecutiveFailures++;
                else if (next == InstanceState.Recovering)
                    _recoveryAttempts++;
                else if (next == InstanceState.Running)
                    _consecutiveFailures = 0;

                return true;
            }
        }

        /// <summary>
        /// Atomically transitions from Failed -> Recovering and computes the corresponding backoff delay.
        /// Prevents races between circuit-breaker checks and recovery scheduling.
        /// </summary>
        public bool TryBeginRecovery(out TimeSpan backoffDelay, string reason = "auto-recovery", TimeSpan? baseDelay = null)
        {
            lock (_sync)
            {
                if (_state != InstanceState.Failed || _consecutiveFailures >= _maxConsecutiveFailures)
                {
                    backoffDelay = TimeSpan.Zero;
                    return false;
                }

                backoffDelay = ComputeBackoffUnlocked(_consecutiveFailures, baseDelay);
                var now = DateTimeOffset.UtcNow;
                _state = InstanceState.Recovering;
                _recoveryAttempts++;
                _lastTransitionAt = now;

                if (_history.Count >= _maxHistoryCapacity)
                    _history.Dequeue();
                _history.Enqueue(new LifecycleTransition(InstanceState.Failed, InstanceState.Recovering, reason, now));
                return true;
            }
        }

        public TimeSpan ComputeRecoveryBackoff(TimeSpan? baseDelay = null)
        {
            lock (_sync)
            {
                return ComputeBackoffUnlocked(_consecutiveFailures, baseDelay);
            }
        }

        private static TimeSpan ComputeBackoffUnlocked(int failures, TimeSpan? baseDelay)
        {
            var b = baseDelay ?? TimeSpan.FromSeconds(2);
            int exp = Math.Clamp(failures - 1, 0, 5);
            return TimeSpan.FromMilliseconds(b.TotalMilliseconds * Math.Pow(2, exp));
        }

        public void ResetCircuit()
        {
            lock (_sync)
            {
                _consecutiveFailures = 0;
            }
        }
    }
}
