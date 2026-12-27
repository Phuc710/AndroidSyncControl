using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemServices
{
    /// <summary>
    /// L4-005 — Thin Canonical Orchestrator for Android System Services Engineering.
    /// Reuses L3 BinderIpcValidationService, L3 GuestMemoryValidationService, L4-002 SystemImageCompatibilityService,
    /// L4-003B ApkInventoryService, and L1 HostInfrastructureController (SSOT — zero duplicate services, ADB clients,
    /// process runners, or state machines). Never modifies Android security mechanisms or third-party APKs.
    /// </summary>
    public sealed class AndroidSystemServicesService : IDisposable
    {
        private const int MaxCachedTargets = 32;

        private sealed class CacheBucket
        {
            public readonly Dictionary<SystemServiceNodeId, string> Fingerprints = new();
            public readonly Dictionary<SystemServiceNodeId, SystemServiceNodeEvaluation> Nodes = new();
            public readonly Dictionary<SystemServiceNodeId, IReadOnlyList<string>> Warnings = new();
            public readonly Dictionary<SystemServiceNodeId, IReadOnlyList<string>> Errors = new();
            public BinderIpcCompatibilityReport? LastBinder;
            public PackageManagerCompatibilitySummary? LastPm;
            public FrameworkMemoryDiagnostics? LastMem;
            public AppLifecycleVerificationSummary? LastLifecycle;
            public SystemServicesReport? LastCleanReport;
        }

        private readonly BinderIpcValidationService _binderValidator;
        private readonly GuestMemoryValidationService _guestMemoryValidator;
        private readonly SystemImageCompatibilityService _systemImageValidator;
        private readonly ApkInventoryService _apkInventory;
        private readonly HostInfrastructureController? _hostController;
        private readonly FrameworkServiceDiagnostics _diagnostics;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, CacheBucket> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _evaluationsExecuted;
        private int _cacheHits;
        private int _incrementalNodeReuses;
        private int _disposed;

        public FrameworkServiceDiagnostics Diagnostics => _diagnostics;
        public int EvaluationsExecuted => Volatile.Read(ref _evaluationsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);
        public int IncrementalNodeReuses => Volatile.Read(ref _incrementalNodeReuses);

        public AndroidSystemServicesService(
            BinderIpcValidationService binderValidator,
            GuestMemoryValidationService guestMemoryValidator,
            SystemImageCompatibilityService systemImageValidator,
            ApkInventoryService apkInventory,
            HostInfrastructureController? hostController = null,
            int diagnosticRingCapacity = FrameworkServiceDiagnostics.DefaultMaxDiagnosticEvents)
        {
            _binderValidator = binderValidator ?? throw new ArgumentNullException(nameof(binderValidator));
            _guestMemoryValidator = guestMemoryValidator ?? throw new ArgumentNullException(nameof(guestMemoryValidator));
            _systemImageValidator = systemImageValidator ?? throw new ArgumentNullException(nameof(systemImageValidator));
            _apkInventory = apkInventory ?? throw new ArgumentNullException(nameof(apkInventory));
            _hostController = hostController;
            _diagnostics = new FrameworkServiceDiagnostics(diagnosticRingCapacity);
        }

        public void InvalidateCache() => _cache.Clear();

        public async Task<SystemServicesReport> EvaluateAsync(
            string systemImageDir,
            string? fixtureManifestPath = null,
            string? aidlContractPath = null,
            string? targetServiceName = null,
            bool evaluateApkDirectory = false,
            string? apkDirectoryOverride = null,
            bool forceRefresh = false,
            bool isBackgroundOperation = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(systemImageDir) || systemImageDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid system image directory path.", nameof(systemImageDir));

            string fullDir = Path.GetFullPath(systemImageDir);
            string cacheKey = $"{fullDir}|{fixtureManifestPath ?? ""}|{aidlContractPath ?? ""}|{targetServiceName ?? ""}|{evaluateApkDirectory}";
            var pressure = ObserveHostPressureLevel();

            // Adaptive backpressure: defer background evaluations when Host RAM is High/Critical
            if (isBackgroundOperation && pressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical)
            {
                if (_cache.TryGetValue(cacheKey, out var bgBucket) && bgBucket.LastCleanReport is not null)
                    return bgBucket.LastCleanReport with { BackgroundWorkDeferred = true };

                return BuildDeferredReport(fullDir, pressure);
            }

            var currentFps = ComputeNodeFingerprints(fullDir, fixtureManifestPath, aidlContractPath, targetServiceName, pressure);
            if (!forceRefresh &&
                _cache.TryGetValue(cacheKey, out var fastBucket) &&
                fastBucket.LastCleanReport is not null &&
                AllFingerprintsMatch(fastBucket.Fingerprints, currentFps))
            {
                Interlocked.Increment(ref _cacheHits);
                return AttachBoundedDiagnostics(fastBucket.LastCleanReport);
            }

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                currentFps = ComputeNodeFingerprints(fullDir, fixtureManifestPath, aidlContractPath, targetServiceName, pressure);
                if (!forceRefresh &&
                    _cache.TryGetValue(cacheKey, out var lockedBucket) &&
                    lockedBucket.LastCleanReport is not null &&
                    AllFingerprintsMatch(lockedBucket.Fingerprints, currentFps))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return AttachBoundedDiagnostics(lockedBucket.LastCleanReport);
                }

                var sw = Stopwatch.StartNew();
                Interlocked.Increment(ref _evaluationsExecuted);

                if (_cache.Count >= MaxCachedTargets && !_cache.ContainsKey(cacheKey))
                    _cache.Clear();

                var bucket = _cache.GetOrAdd(cacheKey, _ => new CacheBucket());
                var dirty = SystemServicesDependencyEvaluator.ComputeDirtyNodes(bucket.Fingerprints, currentFps, forceRefresh);

                // Lazily refresh ONLY upstream services required by dirty nodes
                BinderIpcCompatibilityReport? binderRep = bucket.LastBinder;
                if (dirty.Contains(SystemServiceNodeId.BinderIpcFoundation) || binderRep is null)
                {
                    binderRep = await _binderValidator.EvaluateSystemImageAsync(fullDir, aidlContractPath, targetServiceName, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                    bucket.LastBinder = binderRep;
                }

                PackageManagerCompatibilitySummary? pmSummary = bucket.LastPm;
                if (dirty.Contains(SystemServiceNodeId.PackageManagerService) || pmSummary is null)
                {
                    pmSummary = await BuildPackageManagerSummaryAsync(fullDir, evaluateApkDirectory, apkDirectoryOverride, forceRefresh, ct).ConfigureAwait(false);
                    bucket.LastPm = pmSummary;
                }

                AppLifecycleVerificationSummary? lifecycleSummary = bucket.LastLifecycle;
                if (dirty.Contains(SystemServiceNodeId.ActivityManagerLifecycle) || lifecycleSummary is null)
                {
                    lifecycleSummary = FrameworkServiceDiagnostics.ValidateProjectFixtureManifest(fixtureManifestPath, _diagnostics.GetLifecycleStats());
                    bucket.LastLifecycle = lifecycleSummary;
                }

                FrameworkMemoryDiagnostics? memDiag = bucket.LastMem;
                if (dirty.Contains(SystemServiceNodeId.FrameworkMemoryManagement) || memDiag is null)
                {
                    memDiag = await BuildFrameworkMemoryDiagnosticsAsync(fullDir, forceRefresh, ct).ConfigureAwait(false);
                    bucket.LastMem = memDiag;
                }

                var nodeResults = new Dictionary<SystemServiceNodeId, SystemServiceNodeEvaluation>(6);
                var recomputed = new List<SystemServiceNodeId>(6);
                var reused = new List<SystemServiceNodeId>(6);
                var allWarnings = new List<string>();
                var allErrors = new List<string>();
                var primaryFailure = ServiceFailureCategory.None;

                foreach (var nodeId in SystemServicesDependencyEvaluator.TopologicalOrder)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!dirty.Contains(nodeId) && bucket.Nodes.TryGetValue(nodeId, out var cachedNode))
                    {
                        nodeResults[nodeId] = cachedNode with { ReusedFromCache = true };
                        if (bucket.Warnings.TryGetValue(nodeId, out var w)) allWarnings.AddRange(w);
                        if (bucket.Errors.TryGetValue(nodeId, out var e)) allErrors.AddRange(e);
                        reused.Add(nodeId);
                        Interlocked.Increment(ref _incrementalNodeReuses);
                        continue;
                    }

                    recomputed.Add(nodeId);
                    var eval = SystemServicesDependencyEvaluator.EvaluateNode(
                        nodeId, binderRep, pmSummary, lifecycleSummary, memDiag, nodeResults, targetServiceName);
                    nodeResults[nodeId] = eval.Node;
                    allWarnings.AddRange(eval.Warnings);
                    allErrors.AddRange(eval.Errors);
                    if (primaryFailure == ServiceFailureCategory.None && eval.Failure != ServiceFailureCategory.None)
                        primaryFailure = eval.Failure;

                    bucket.Fingerprints[nodeId] = currentFps[nodeId];
                    bucket.Nodes[nodeId] = eval.Node;
                    bucket.Warnings[nodeId] = eval.Warnings;
                    bucket.Errors[nodeId] = eval.Errors;
                }

                var overall = nodeResults[SystemServiceNodeId.SystemServicesReadiness].Status;
                bool permIso = nodeResults[SystemServiceNodeId.PermissionIsolationBoundary].Status != SystemServiceStatus.Blocked;

                sw.Stop();
                var report = new SystemServicesReport(
                    SystemImagePath: fullDir,
                    OverallStaticStatus: overall,
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    PrimaryFailureCategory: primaryFailure,
                    BinderReport: binderRep,
                    PackageManagerSummary: pmSummary,
                    FrameworkMemory: memDiag,
                    LifecycleVerification: lifecycleSummary,
                    PermissionIsolationEnforced: permIso,
                    NodeEvaluations: SystemServicesDependencyEvaluator.TopologicalOrder.Select(id => nodeResults[id]).ToList().AsReadOnly(),
                    RecomputedNodes: recomputed.AsReadOnly(),
                    ReusedNodes: reused.AsReadOnly(),
                    BoundedDiagnosticEvents: _diagnostics.GetBoundedEventsSnapshot(),
                    BackgroundWorkDeferred: false,
                    Warnings: allWarnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                    Errors: allErrors.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    VerificationDurationMs: sw.ElapsedMilliseconds);

                bucket.LastCleanReport = report with
                {
                    RecomputedNodes = Array.Empty<SystemServiceNodeId>(),
                    ReusedNodes = SystemServicesDependencyEvaluator.TopologicalOrder,
                    NodeEvaluations = SystemServicesDependencyEvaluator.TopologicalOrder
                        .Select(id => nodeResults[id] with { ReusedFromCache = true }).ToList().AsReadOnly(),
                };

                _hostController?.Diagnostics.TryRecord(
                    overall == SystemServiceStatus.Failed ? DiagnosticSeverity.Error
                        : overall is SystemServiceStatus.Blocked or SystemServiceStatus.Degraded ? DiagnosticSeverity.Warning
                        : DiagnosticSeverity.Info,
                    "SystemServices",
                    "Evaluate",
                    $"Status={overall}, Runtime=NotTested, Failure={primaryFailure}, PermIso={permIso}.",
                    durationMs: report.VerificationDurationMs,
                    errorCategory: "SystemServices");

                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        private async Task<PackageManagerCompatibilitySummary> BuildPackageManagerSummaryAsync(
            string systemImageDir,
            bool evaluateApkDirectory,
            string? apkDirOverride,
            bool forceRefresh,
            CancellationToken ct)
        {
            if (!evaluateApkDirectory)
            {
                return new PackageManagerCompatibilitySummary(0, 0, 0, 0, false,
                    "PackageManager APK directory scan skipped in fast mode (RuntimePM=NotTested).");
            }

            var imgRep = await _systemImageValidator.EvaluateSystemImageAsync(systemImageDir, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
            var apkRep = await _apkInventory.ScanDirectoryAsync(apkDirOverride, imgRep, computeIntegrityHashes: false, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);

            int compat = apkRep.CompatibilityAssessments.Count(a => a.Status is ApkCompatibilityStatus.CompatibleStatic or ApkCompatibilityStatus.CompatibleViaNativeBridge);
            int incompat = apkRep.CompatibilityAssessments.Count - compat;
            int owned = apkRep.Packages.Count(p => p.OwnershipScope == ApkOwnershipScope.ProjectOwnedQa);

            return new PackageManagerCompatibilitySummary(
                apkRep.TotalFilesScanned,
                compat,
                incompat,
                owned,
                RuntimePmVerified: false,
                Summary: $"PackageManager static check: {compat}/{apkRep.TotalFilesScanned} compatible with API {imgRep.OsMetadata.SdkApiLevel} ({owned} project-owned QA).");
        }

        private async Task<FrameworkMemoryDiagnostics> BuildFrameworkMemoryDiagnosticsAsync(
            string systemImageDir,
            bool forceRefresh,
            CancellationToken ct)
        {
            var memRep = await _guestMemoryValidator.EvaluateAsync(systemImageDirOverride: systemImageDir, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
            bool blocked = memRep.Pressure.HostAdmissionDecision == AdmissionDecision.Rejected;
            var status = blocked ? SystemServiceStatus.Blocked : SystemServiceStatus.ReadyStatic;

            return new FrameworkMemoryDiagnostics(
                status,
                memRep.Pressure.HostMemoryPressure,
                memRep.Pressure.HostAdmissionDecision,
                memRep.Accounting.LiveGuestTelemetryAvailable,
                LmkdRuntimeVerified: false,
                Summary: blocked
                    ? $"Framework memory runtime blocked by Host RAM Admission ({memRep.Pressure.HostMemoryPressure})."
                    : $"Framework memory accounting static checks valid (Host={memRep.Pressure.HostMemoryPressure}, LMKD=NotTested).");
        }

        private SystemServicesReport AttachBoundedDiagnostics(SystemServicesReport cached)
        {
            var stats = _diagnostics.GetLifecycleStats();
            return cached with
            {
                BoundedDiagnosticEvents = _diagnostics.GetBoundedEventsSnapshot(),
                LifecycleVerification = cached.LifecycleVerification with
                {
                    ObservedLifecycleTransitions = stats.Count,
                    LatestStage = stats.LatestStage,
                    LifecycleCleanupVerified = stats.HasObserved && stats.LatestStage == AppLifecycleStage.Destroyed,
                },
            };
        }

        private static Dictionary<SystemServiceNodeId, string> ComputeNodeFingerprints(
            string dir, string? manifestPath, string? aidlPath, string? targetSvc, MemoryPressureLevel pressure)
        {
            string imgSig = $"{FileSig(Path.Combine(dir, "build.prop"))}|{FileSig(Path.Combine(dir, "kernel-ranchu"))}";
            string aidlSig = FileSig(aidlPath);
            string manSig = FileSig(manifestPath);
            string permSig = $"{targetSvc ?? ""}|{manSig}|{aidlSig}";

            return new Dictionary<SystemServiceNodeId, string>(6)
            {
                [SystemServiceNodeId.BinderIpcFoundation] = $"{imgSig}|{aidlSig}",
                [SystemServiceNodeId.PackageManagerService] = imgSig,
                [SystemServiceNodeId.ActivityManagerLifecycle] = manSig,
                [SystemServiceNodeId.FrameworkMemoryManagement] = $"{imgSig}|{pressure}",
                [SystemServiceNodeId.PermissionIsolationBoundary] = permSig,
                [SystemServiceNodeId.SystemServicesReadiness] = $"{imgSig}|{aidlSig}|{manSig}|{permSig}|{pressure}",
            };
        }

        private static bool AllFingerprintsMatch(
            Dictionary<SystemServiceNodeId, string> cached,
            Dictionary<SystemServiceNodeId, string> current)
        {
            if (cached.Count < SystemServicesDependencyEvaluator.TopologicalOrder.Count) return false;
            foreach (var n in SystemServicesDependencyEvaluator.TopologicalOrder)
            {
                if (!cached.TryGetValue(n, out string? oldFp) || !string.Equals(oldFp, current[n], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static string FileSig(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "0:0";
            try
            {
                var fi = new FileInfo(path);
                return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
            }
            catch (IOException) { return "ioerr"; }
        }

        private MemoryPressureLevel ObserveHostPressureLevel()
            => _hostController?.GetStatusSnapshot().LastResourceAdmission?.MemoryPressure ?? MemoryPressureLevel.Normal;

        private SystemServicesReport BuildDeferredReport(string dir, MemoryPressureLevel pressure)
            => new(
                dir, SystemServiceStatus.NotTested, DeviceCapabilityState.NotTested, ServiceFailureCategory.None,
                null, new PackageManagerCompatibilitySummary(0, 0, 0, 0, false, "Deferred under host memory pressure."),
                new FrameworkMemoryDiagnostics(SystemServiceStatus.NotTested, pressure, AdmissionDecision.Rejected, false, false, "Deferred."),
                new AppLifecycleVerificationSummary(SystemServiceStatus.NotTested, false, false, 0, null, "Deferred."),
                true, Array.Empty<SystemServiceNodeEvaluation>(), Array.Empty<SystemServiceNodeId>(), Array.Empty<SystemServiceNodeId>(),
                _diagnostics.GetBoundedEventsSnapshot(), true,
                new[] { $"Background System Services evaluation deferred under {pressure} host memory pressure." },
                Array.Empty<string>(), DateTimeOffset.UtcNow, 0);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
            _cache.Clear();
        }
    }
}

