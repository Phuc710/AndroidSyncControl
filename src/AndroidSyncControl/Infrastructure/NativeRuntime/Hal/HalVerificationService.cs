using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Hal
{
    /// <summary>
    /// L5.4 — HAL Interface Verification Orchestrator.
    /// Thin coordinator with bounded cache, single-flight concurrency, cancellation,
    /// and L1 memory-pressure backpressure.
    /// </summary>
    public sealed class HalVerificationService : IDisposable
    {
        public const int MaxCacheEntries = 64;

        private readonly HostInfrastructureController _hostController;
        private readonly BinderIpcValidationService? _binderValidator;
        private readonly TimeSpan _cacheTtl;
        private readonly SemaphoreSlim _gate = new(1, 1);

        private readonly Dictionary<string, HalVerificationReport> _cache = new(StringComparer.Ordinal);
        private readonly Queue<string> _cacheOrder = new();
        private readonly Dictionary<string, Task<HalVerificationReport>> _inFlight = new(StringComparer.Ordinal);
        private bool _disposed;

        public int CachedReportCount
        {
            get
            {
                _gate.Wait();
                try { return _cache.Count; }
                finally { _gate.Release(); }
            }
        }

        public HalVerificationService(
            HostInfrastructureController hostController,
            BinderIpcValidationService? binderValidator = null,
            TimeSpan? cacheTtl = null)
        {
            _hostController = hostController ?? throw new ArgumentNullException(nameof(hostController));
            _binderValidator = binderValidator;
            _cacheTtl = cacheTtl ?? TimeSpan.FromMinutes(2);
        }

        public static IReadOnlyList<HalInterfaceDeclaration> CreateDefaultProjectQaContracts() =>
            new[]
            {
                new HalInterfaceDeclaration(
                    "com.androidsynccontrol.qa.binder.IAuthorizedDiagnosticsBinder",
                    "v1",
                    HalTransportType.Aidl,
                    Array.Empty<string>(),
                    Partition: "system",
                    PartitionReadable: true,
                    Origin: HalEvidenceOrigin.ProjectQaFixture,
                    IsSimulated: false),
                new HalInterfaceDeclaration(
                    "com.androidsynccontrol.qa.hal.IBoundedDeviceContract",
                    "v1",
                    HalTransportType.Aidl,
                    new[] { "com.androidsynccontrol.qa.binder.IAuthorizedDiagnosticsBinder" },
                    Partition: "vendor",
                    PartitionReadable: true,
                    Origin: HalEvidenceOrigin.ProjectQaFixture,
                    IsSimulated: false),
            };

        public async Task<HalVerificationReport> VerifyContractsAsync(
            string cacheKey,
            IReadOnlyList<HalInterfaceDeclaration> declarations,
            HalContractParseResult? parseResult = null,
            SystemImageCompatibilityReport? systemImage = null,
            IReadOnlySet<string>? changedInterfaces = null,
            bool forceRefresh = false,
            bool isBackgroundOperation = false,
            HostHardwareSnapshot? hostSnapshotOverride = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            Task<HalVerificationReport> task;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!forceRefresh &&
                    changedInterfaces is null &&
                    _cache.TryGetValue(cacheKey, out var cached) &&
                    (DateTimeOffset.UtcNow - cached.VerifiedAtUtc) < _cacheTtl)
                {
                    return cached with { CacheHit = true };
                }

                if (_inFlight.TryGetValue(cacheKey, out var existing) && !existing.IsCompleted)
                {
                    task = existing;
                }
                else
                {
                    task = VerifyInternalAsync(
                        cacheKey, declarations, parseResult, systemImage, changedInterfaces,
                        isBackgroundOperation, hostSnapshotOverride, ct);
                    _inFlight[cacheKey] = task;
                }
            }
            finally
            {
                _gate.Release();
            }

            try
            {
                return await task.ConfigureAwait(false);
            }
            finally
            {
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try { _inFlight.Remove(cacheKey); }
                finally { _gate.Release(); }
            }
        }

        public void InvalidateCache()
        {
            if (_disposed) return;
            _gate.Wait();
            try
            {
                _cache.Clear();
                _cacheOrder.Clear();
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<HalVerificationReport> VerifyInternalAsync(
            string cacheKey,
            IReadOnlyList<HalInterfaceDeclaration> declarations,
            HalContractParseResult? parseResult,
            SystemImageCompatibilityReport? systemImage,
            IReadOnlySet<string>? changedInterfaces,
            bool isBackgroundOperation,
            HostHardwareSnapshot? hostSnapshotOverride,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var statusSnap = _hostController.GetStatusSnapshot();
            var hwSnap = hostSnapshotOverride ?? statusSnap.Hardware;
            var admission = AndroidBuildToolchainService.EvaluateBuildResourceAdmission(hwSnap);
            var pressure = statusSnap.LastResourceAdmission?.MemoryPressure ?? MemoryPressureLevel.Normal;

            if (isBackgroundOperation &&
                (admission.Decision == BuildAdmissionDecision.Rejected ||
                 pressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical))
            {
                var emptyCompat = new HalCompatibilityReport(
                    HalCompatibilityStatus.RuntimeBlocked, declarations.Count, 0, 0, 0, 0, 0,
                    new HalDependencyGraphResult(true, false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), 0, 0, 0, 0),
                    false, false,
                    new[] { $"Background HAL validation deferred under host memory pressure ({pressure})." },
                    DateTimeOffset.UtcNow);

                return new HalVerificationReport(
                    false, emptyCompat, false, false, admission, false, "NOT MEASURED",
                    emptyCompat.Findings, DateTimeOffset.UtcNow);
            }

            if (_binderValidator is not null)
                await Task.Yield();

            var compat = HalCompatibilityEvaluator.Evaluate(declarations, parseResult, systemImage, changedInterfaces);
            bool ok = compat.Status == HalCompatibilityStatus.CompatibleStatic;

            var report = new HalVerificationReport(
                Succeeded: ok,
                Compatibility: compat,
                CacheHit: false,
                StaleCacheInvalidated: changedInterfaces is { Count: > 0 },
                AdmissionPlan: admission,
                LiveHalRuntimeVerified: false,
                HalRuntimeMetricsStatus: "NOT MEASURED",
                Diagnostics: compat.Findings,
                VerifiedAtUtc: DateTimeOffset.UtcNow);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_cache.ContainsKey(cacheKey))
                {
                    while (_cache.Count >= MaxCacheEntries && _cacheOrder.Count > 0)
                    {
                        string oldest = _cacheOrder.Dequeue();
                        _cache.Remove(oldest);
                    }
                    _cacheOrder.Enqueue(cacheKey);
                }
                _cache[cacheKey] = report;
            }
            finally
            {
                _gate.Release();
            }

            return report;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _gate.Dispose();
        }
    }
}
