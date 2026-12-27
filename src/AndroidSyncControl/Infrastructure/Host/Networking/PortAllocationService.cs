using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace AndroidSyncControl.Infrastructure.Host.Networking
{
    public sealed record PortAllocationPolicy
    {
        public int MinEvenPort { get; init; } = 5554;
        public int MaxEvenPort { get; init; } = 5584;
        public int MaxAllocationRetries { get; init; } = 4;
        public TimeSpan LeaseTtl { get; init; } = TimeSpan.FromHours(12);

        public void Validate()
        {
            if (MinEvenPort < 1024 || MaxEvenPort > 65534 || MaxEvenPort < MinEvenPort)
                throw new ArgumentOutOfRangeException(nameof(MinEvenPort), "Port range must be within [1024, 65534] with Min <= Max.");
            if (MaxAllocationRetries < 1 || MaxAllocationRetries > 16)
                throw new ArgumentOutOfRangeException(nameof(MaxAllocationRetries), "Retries must be in [1, 16].");
            if (LeaseTtl <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(LeaseTtl), "LeaseTtl must be positive.");
        }
    }

    public sealed record EmulatorPortLease(
        string InstanceId,
        int ConsolePort,
        int AdbPort,
        string OwnerToken = "",
        DateTimeOffset AllocatedAtUtc = default,
        DateTimeOffset ExpiresAtUtc = default,
        bool IsConfirmedBound = false,
        string? LastError = null)
    {
        public string AdbSerial => $"emulator-{ConsolePort}";
    }

    /// <summary>
    /// L1.7 — Loopback-only Local Network Resource &amp; Port Lease Manager.
    /// Enforces explicit lease ownership, stale lease cleanup, and bounded retry for TOCTOU port conflicts.
    /// </summary>
    public sealed class PortAllocationService
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, EmulatorPortLease> _leases = new(StringComparer.OrdinalIgnoreCase);
        private readonly PortAllocationPolicy _policy;
        private readonly int _minEvenPort;
        private readonly int _maxEvenPort;

        public PortAllocationPolicy Policy => _policy;

        public PortAllocationService(int minEvenPort = 5554, int maxEvenPort = 5584)
            : this(new PortAllocationPolicy { MinEvenPort = minEvenPort, MaxEvenPort = maxEvenPort })
        {
        }

        public PortAllocationService(PortAllocationPolicy policy)
        {
            ArgumentNullException.ThrowIfNull(policy);
            policy.Validate();
            _policy = policy;
            _minEvenPort = (policy.MinEvenPort % 2 == 0) ? policy.MinEvenPort : policy.MinEvenPort + 1;
            _maxEvenPort = Math.Max(_minEvenPort, (policy.MaxEvenPort % 2 == 0) ? policy.MaxEvenPort : policy.MaxEvenPort - 1);
        }

        public EmulatorPortLease Allocate(string instanceId, string? ownerToken = null)
            => AllocateInternal(instanceId, ownerToken ?? instanceId, excludedConsolePorts: null);

        /// <summary>
        /// Mitigates TOCTOU races between port availability probe and actual consumer bind
        /// using bounded retry with conflict exclusion.
        /// </summary>
        public EmulatorPortLease AllocateWithRetry(
            string instanceId,
            Func<EmulatorPortLease, bool> confirmBindCallback,
            string? ownerToken = null)
        {
            ArgumentNullException.ThrowIfNull(confirmBindCallback);
            string owner = ownerToken ?? instanceId;
            var conflicted = new HashSet<int>();

            for (int attempt = 1; attempt <= _policy.MaxAllocationRetries; attempt++)
            {
                var lease = AllocateInternal(instanceId, owner, conflicted);
                if (confirmBindCallback(lease))
                {
                    lock (_lock)
                    {
                        var confirmed = lease with { IsConfirmedBound = true, LastError = null };
                        _leases[instanceId] = confirmed;
                        return confirmed;
                    }
                }

                // Consumer bind hit a TOCTOU port race — exclude this port pair and retry
                conflicted.Add(lease.ConsolePort);
                Release(instanceId, owner);
            }

            throw new InvalidOperationException(
                $"Failed to confirm loopback port binding for '{instanceId}' after {_policy.MaxAllocationRetries} bounded retries.");
        }

        private EmulatorPortLease AllocateInternal(string instanceId, string ownerToken, HashSet<int>? excludedConsolePorts)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
                throw new ArgumentException("Instance ID is required.", nameof(instanceId));

            lock (_lock)
            {
                var now = DateTimeOffset.UtcNow;
                CleanupStaleLeasesUnlocked(now);

                if (_leases.TryGetValue(instanceId, out var existing))
                {
                    if (!string.Equals(existing.OwnerToken, ownerToken, StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            $"Duplicate lease rejected: instance '{instanceId}' is already owned by another owner.");
                    return existing;
                }

                var usedPorts = new HashSet<int>();
                foreach (var lease in _leases.Values)
                {
                    usedPorts.Add(lease.ConsolePort);
                    usedPorts.Add(lease.AdbPort);
                }

                for (int consolePort = _minEvenPort; consolePort <= _maxEvenPort; consolePort += 2)
                {
                    int adbPort = consolePort + 1;
                    if (usedPorts.Contains(consolePort) || usedPorts.Contains(adbPort))
                        continue;
                    if (excludedConsolePorts is not null && excludedConsolePorts.Contains(consolePort))
                        continue;

                    if (IsLoopbackTcpPortAvailable(consolePort) && IsLoopbackTcpPortAvailable(adbPort))
                    {
                        var lease = new EmulatorPortLease(
                            InstanceId: instanceId,
                            ConsolePort: consolePort,
                            AdbPort: adbPort,
                            OwnerToken: ownerToken,
                            AllocatedAtUtc: now,
                            ExpiresAtUtc: now + _policy.LeaseTtl,
                            IsConfirmedBound: false);
                        _leases[instanceId] = lease;
                        return lease;
                    }
                }

                throw new InvalidOperationException(
                    $"No free loopback port pairs available in range {_minEvenPort}-{_maxEvenPort} for '{instanceId}'.");
            }
        }

        public bool Release(string instanceId, string? ownerToken = null)
        {
            lock (_lock)
            {
                if (!_leases.TryGetValue(instanceId, out var existing))
                    return false;
                if (!string.IsNullOrEmpty(ownerToken) &&
                    !string.Equals(existing.OwnerToken, ownerToken, StringComparison.Ordinal))
                    return false; // Refuse release by non-owner

                return _leases.Remove(instanceId);
            }
        }

        public int CleanupStaleLeases(DateTimeOffset? nowUtc = null)
        {
            lock (_lock)
            {
                return CleanupStaleLeasesUnlocked(nowUtc ?? DateTimeOffset.UtcNow);
            }
        }

        private int CleanupStaleLeasesUnlocked(DateTimeOffset now)
        {
            var expired = new List<string>();
            foreach (var kv in _leases)
            {
                if (kv.Value.ExpiresAtUtc != default && kv.Value.ExpiresAtUtc <= now)
                    expired.Add(kv.Key);
            }
            foreach (var key in expired)
                _leases.Remove(key);
            return expired.Count;
        }

        public IReadOnlyCollection<EmulatorPortLease> GetActiveLeases()
        {
            lock (_lock)
            {
                return new List<EmulatorPortLease>(_leases.Values);
            }
        }

        private static bool IsLoopbackTcpPortAvailable(int port)
        {
            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
            finally
            {
                try { listener?.Stop(); } catch { }
            }
        }
    }
}
