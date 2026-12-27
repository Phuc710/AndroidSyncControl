using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Processes;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Boot
{
    /// <summary>
    /// L4.3 — Thin Canonical Orchestrator for Android Init &amp; Boot Architecture Verification.
    /// Separates static metadata cache, parsed init.rc cache, runtime boot-session reducer,
    /// and historical mode-isolated performance statistics. Reuses L4-002 SystemImageCompatibilityService,
    /// L1 HostInfrastructureController (pressure policy, diagnostic log buffer, lifecycle FSM),
    /// and never caches transient failures or cross-session BootCompleted states.
    /// </summary>
    public sealed class AndroidBootVerificationService : IDisposable
    {
        private const int MaxCachedTargets = 32;

        private sealed class StaticBootCacheBucket
        {
            public readonly Dictionary<BootDependencyNodeId, string> Fingerprints = new();
            public readonly Dictionary<BootDependencyNodeId, BootDependencyNodeResult> Nodes = new();
            public readonly Dictionary<BootDependencyNodeId, List<string>> NodeWarnings = new();
            public readonly Dictionary<BootDependencyNodeId, List<string>> NodeErrors = new();
            public ParsedInitConfig? CachedInitConfig;
            public ImageProvenanceStatus LastProvenance = ImageProvenanceStatus.UnverifiedImage;
            public bool LastCleanBaseline;
            public BootVerificationReport? LastCleanStaticReport;
        }

        private readonly SystemImageCompatibilityService _systemImageValidator;
        private readonly HostInfrastructureController? _hostController;
        private readonly BootTimelineReducer _timelineReducer;
        private readonly BootPerformanceAnalyzer _performanceAnalyzer;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, StaticBootCacheBucket> _staticCache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _staticEvaluationsExecuted;
        private int _staticCacheHits;
        private int _incrementalNodeReuses;
        private int _disposed;

        public BootTimelineReducer Timeline => _timelineReducer;
        public BootPerformanceAnalyzer Performance => _performanceAnalyzer;
        public int StaticEvaluationsExecuted => Volatile.Read(ref _staticEvaluationsExecuted);
        public int StaticCacheHits => Volatile.Read(ref _staticCacheHits);
        public int IncrementalNodeReuses => Volatile.Read(ref _incrementalNodeReuses);
        public int CacheCount => _staticCache.Count;

        public AndroidBootVerificationService(
            SystemImageCompatibilityService systemImageValidator,
            HostInfrastructureController? hostController = null,
            BootAdaptiveTimeoutPolicy? timeoutPolicy = null,
            int timelineHistoryCapacity = BootTimelineReducer.DefaultHistoryCapacity)
        {
            _systemImageValidator = systemImageValidator ?? throw new ArgumentNullException(nameof(systemImageValidator));
            _hostController = hostController;
            _timelineReducer = new BootTimelineReducer(timelineHistoryCapacity);
            _performanceAnalyzer = new BootPerformanceAnalyzer(timeoutPolicy);
        }

        public void InvalidateStaticCache() => _staticCache.Clear();

        /// <summary>
        /// Evaluates static Android boot architecture compatibility for a system image directory
        /// (with optional readable init.rc path and optional SHA-256 content-integrity check).
        /// Adapts cleanly to host MemoryPressureLevel (Normal/Moderate/High/Critical).
        /// </summary>
        public async Task<BootVerificationReport> EvaluateStaticBootReadinessAsync(
            string systemImageDir,
            string? explicitInitRcPath = null,
            BootMode mode = BootMode.ColdBoot,
            bool forceRefresh = false,
            bool verifyContentIntegrityHash = false,
            bool isBackgroundOperation = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(systemImageDir) || systemImageDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid system image directory path.", nameof(systemImageDir));

            string fullDir = Path.GetFullPath(systemImageDir);
            string cacheKey = $"{fullDir}|{explicitInitRcPath ?? ""}";
            var pressure = ObserveHostPressureLevel();

            // Adaptive low-resource deferral for background work under Moderate/High/Critical host pressure
            if (isBackgroundOperation && pressure is MemoryPressureLevel.Moderate or MemoryPressureLevel.High or MemoryPressureLevel.Critical)
            {
                if (_staticCache.TryGetValue(cacheKey, out var cachedBg) && cachedBg.LastCleanStaticReport is not null)
                    return cachedBg.LastCleanStaticReport with { HostPressureLevel = pressure, BackgroundWorkDeferred = true };

                return BuildDeferredReport(fullDir, mode, pressure);
            }

            var currentFps = ComputeNodeFingerprints(fullDir, explicitInitRcPath, verifyContentIntegrityHash);
            if (!forceRefresh &&
                _staticCache.TryGetValue(cacheKey, out var fastBucket) &&
                fastBucket.LastCleanStaticReport is not null &&
                AllFingerprintsMatch(fastBucket.Fingerprints, currentFps))
            {
                Interlocked.Increment(ref _staticCacheHits);
                return AttachLiveTelemetry(fastBucket.LastCleanStaticReport, mode, pressure);
            }

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                currentFps = ComputeNodeFingerprints(fullDir, explicitInitRcPath, verifyContentIntegrityHash);
                if (!forceRefresh &&
                    _staticCache.TryGetValue(cacheKey, out var lockedBucket) &&
                    lockedBucket.LastCleanStaticReport is not null &&
                    AllFingerprintsMatch(lockedBucket.Fingerprints, currentFps))
                {
                    Interlocked.Increment(ref _staticCacheHits);
                    return AttachLiveTelemetry(lockedBucket.LastCleanStaticReport, mode, pressure);
                }

                var sw = Stopwatch.StartNew();
                Interlocked.Increment(ref _staticEvaluationsExecuted);

                if (_staticCache.Count >= MaxCachedTargets && !_staticCache.ContainsKey(cacheKey))
                    _staticCache.Clear();

                var bucket = _staticCache.GetOrAdd(cacheKey, _ => new StaticBootCacheBucket());
                var dirtyNodes = BootDependencyEvaluator.ComputeDirtyNodes(bucket.Fingerprints, currentFps, forceRefresh);

                // Lazily refresh L4-002 system image verification only when image/partition nodes are dirty
                SystemImageCompatibilityReport? sysImgReport = null;
                if (dirtyNodes.Contains(BootDependencyNodeId.SystemImageBaseline) ||
                    dirtyNodes.Contains(BootDependencyNodeId.KernelAndRamdisk) ||
                    dirtyNodes.Contains(BootDependencyNodeId.FilesystemAndSelinuxPrep))
                {
                    sysImgReport = await _systemImageValidator.EvaluateSystemImageAsync(fullDir, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                    bucket.LastProvenance = sysImgReport.ImageProvenance;
                    bucket.LastCleanBaseline = sysImgReport.IsApprovedCleanBaseline;
                }

                ParsedInitConfig initConfig = (dirtyNodes.Contains(BootDependencyNodeId.InitConfiguration) || bucket.CachedInitConfig is null)
                    ? BootEvidenceReader.ReadFromSystemImageOrExplicitPath(fullDir, explicitInitRcPath, verifyContentIntegrityHash)
                    : bucket.CachedInitConfig;

                var nodeResults = new Dictionary<BootDependencyNodeId, BootDependencyNodeResult>(5);
                var recomputed = new List<BootDependencyNodeId>(5);
                var reused = new List<BootDependencyNodeId>(5);
                var allWarnings = new List<string>();
                var allErrors = new List<string>();
                var primaryFailure = BootFailureClassification.None;

                foreach (var nodeId in BootDependencyEvaluator.TopologicalOrder)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!dirtyNodes.Contains(nodeId) && bucket.Nodes.TryGetValue(nodeId, out var cachedNode))
                    {
                        nodeResults[nodeId] = cachedNode with { ReusedFromCache = true };
                        if (bucket.NodeWarnings.TryGetValue(nodeId, out var w)) allWarnings.AddRange(w);
                        if (bucket.NodeErrors.TryGetValue(nodeId, out var e)) allErrors.AddRange(e);
                        reused.Add(nodeId);
                        Interlocked.Increment(ref _incrementalNodeReuses);
                        continue;
                    }

                    recomputed.Add(nodeId);
                    var eval = BootDependencyEvaluator.EvaluateNode(nodeId, sysImgReport, initConfig, nodeResults);
                    nodeResults[nodeId] = eval.Node;
                    allWarnings.AddRange(eval.Warnings);
                    allErrors.AddRange(eval.Errors);
                    if (primaryFailure == BootFailureClassification.None && eval.Failure != BootFailureClassification.None)
                        primaryFailure = eval.Failure;

                    // Do not cache transient I/O parse errors as clean cached entries
                    if (eval.Node.Status != BootVerificationStatus.Failed || initConfig.AccessStatus != InitArtifactAccessStatus.ParseError)
                    {
                        bucket.Fingerprints[nodeId] = currentFps[nodeId];
                        bucket.Nodes[nodeId] = eval.Node;
                        bucket.NodeWarnings[nodeId] = eval.Warnings.ToList();
                        bucket.NodeErrors[nodeId] = eval.Errors.ToList();
                    }
                }

                var overallStatic = nodeResults[BootDependencyNodeId.BootReadinessContract].Status;
                bool hostAdmissionBlocked = IsHostAdmissionRejected();
                if (hostAdmissionBlocked && primaryFailure == BootFailureClassification.None)
                    primaryFailure = BootFailureClassification.AdmissionRejected;

                sw.Stop();
                var baseReport = new BootVerificationReport(
                    SystemImagePath: fullDir,
                    StaticCompatibility: overallStatic,
                    RuntimeEvidence: BootVerificationStatus.NotTested,
                    ProcessReadiness: BootVerificationStatus.NotTested,
                    FrameworkReadiness: BootVerificationStatus.NotTested,
                    BootCompletion: BootVerificationStatus.NotTested,
                    FailureClassification: primaryFailure,
                    ImageProvenance: bucket.LastProvenance,
                    IsApprovedCleanBaseline: bucket.LastCleanBaseline && overallStatic == BootVerificationStatus.Passed,
                    InitConfig: initConfig,
                    DependencyNodes: BootDependencyEvaluator.TopologicalOrder.Select(id => nodeResults[id]).ToList().AsReadOnly(),
                    RecomputedNodes: recomputed.AsReadOnly(),
                    ReusedNodes: reused.AsReadOnly(),
                    Timeline: null,
                    PerformanceStats: _performanceAnalyzer.GetStatistics(mode),
                    HostPressureLevel: pressure,
                    BackgroundWorkDeferred: false,
                    IntegrityVerifiedByHash: verifyContentIntegrityHash,
                    Warnings: allWarnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                    Errors: allErrors.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    VerificationDurationMs: sw.ElapsedMilliseconds);

                // Never cache transient I/O errors as valid clean reports
                if (initConfig.AccessStatus != InitArtifactAccessStatus.ParseError)
                {
                    bucket.CachedInitConfig = initConfig;
                    bucket.LastCleanStaticReport = baseReport with
                    {
                        RecomputedNodes = Array.Empty<BootDependencyNodeId>(),
                        ReusedNodes = BootDependencyEvaluator.TopologicalOrder,
                        DependencyNodes = BootDependencyEvaluator.TopologicalOrder
                            .Select(id => nodeResults[id] with { ReusedFromCache = true }).ToList().AsReadOnly(),
                    };
                }

                LogDiagnosticSummary(baseReport);
                return AttachLiveTelemetry(baseReport, mode, pressure);
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        /// <summary>
        /// Completes the active boot session and records its duration ONLY if boot genuinely succeeded.
        /// </summary>
        public BootTimelineSummary CompleteActiveSessionAndRecordMetrics()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var snap = _timelineReducer.GetSnapshot();
            if (snap.BootCompletion == BootVerificationStatus.Passed && snap.TotalBootDurationMs.HasValue)
            {
                _performanceAnalyzer.TryRecordSuccessfulBoot(snap.Mode, snap.TotalBootDurationMs.Value, snap.BootCompletion, snap.FailureClassification);
            }
            return snap;
        }

        private BootVerificationReport AttachLiveTelemetry(BootVerificationReport report, BootMode mode, MemoryPressureLevel pressure)
        {
            var stats = _performanceAnalyzer.GetStatistics(mode);
            bool hostBlocked = IsHostAdmissionRejected();
            var fsmState = _hostController?.LifecycleFsm.GetSnapshot().State ?? InstanceState.Stopped;

            // Runtime evidence is strictly NotTested when no active session has processed events
            var tl = _timelineReducer.GetSnapshot();
            bool hasRuntimeSession = tl.SessionId > 0 && tl.TotalEventsProcessed > 0;
            if (!hasRuntimeSession)
            {
                return report with
                {
                    RuntimeEvidence = hostBlocked && fsmState == InstanceState.Stopped ? BootVerificationStatus.Blocked : BootVerificationStatus.NotTested,
                    ProcessReadiness = BootVerificationStatus.NotTested,
                    FrameworkReadiness = BootVerificationStatus.NotTested,
                    BootCompletion = BootVerificationStatus.NotTested,
                    FailureClassification = report.FailureClassification != BootFailureClassification.None
                        ? report.FailureClassification
                        : (hostBlocked ? BootFailureClassification.AdmissionRejected : BootFailureClassification.None),
                    Timeline = null,
                    PerformanceStats = stats,
                    HostPressureLevel = pressure,
                };
            }

            return report with
            {
                RuntimeEvidence = tl.BootCompletion == BootVerificationStatus.Passed ? BootVerificationStatus.Passed : tl.BootCompletion,
                ProcessReadiness = tl.ProcessReadiness,
                FrameworkReadiness = tl.FrameworkReadiness,
                BootCompletion = tl.BootCompletion,
                FailureClassification = tl.FailureClassification != BootFailureClassification.None ? tl.FailureClassification : report.FailureClassification,
                Timeline = tl,
                PerformanceStats = stats,
                HostPressureLevel = pressure,
            };
        }

        private static Dictionary<BootDependencyNodeId, string> ComputeNodeFingerprints(
            string dir, string? explicitInitRcPath, bool verifyHash)
        {
            string baseSig = $"{FileSig(Path.Combine(dir, "build.prop"), false)}|{FileSig(Path.Combine(dir, "source.properties"), false)}";
            string kernelSig = $"{FileSig(Path.Combine(dir, "kernel-ranchu"), false)}|{FileSig(Path.Combine(dir, "ramdisk.img"), false)}";
            string initPath = !string.IsNullOrWhiteSpace(explicitInitRcPath) ? explicitInitRcPath : Path.Combine(dir, "init.rc");
            string initSig = FileSig(initPath, verifyHash);
            string fsSig = $"{FileSig(Path.Combine(dir, "system.img"), false)}|{FileSig(Path.Combine(dir, "vendor.img"), false)}|{FileSig(Path.Combine(dir, "VerifiedBootParams.textproto"), false)}";

            return new Dictionary<BootDependencyNodeId, string>(5)
            {
                [BootDependencyNodeId.SystemImageBaseline] = baseSig,
                [BootDependencyNodeId.KernelAndRamdisk] = kernelSig,
                [BootDependencyNodeId.InitConfiguration] = initSig,
                [BootDependencyNodeId.FilesystemAndSelinuxPrep] = fsSig,
                [BootDependencyNodeId.BootReadinessContract] = $"{baseSig}|{kernelSig}|{initSig}|{fsSig}",
            };
        }

        private static bool AllFingerprintsMatch(
            Dictionary<BootDependencyNodeId, string> cached,
            Dictionary<BootDependencyNodeId, string> current)
        {
            if (cached.Count < BootDependencyEvaluator.TopologicalOrder.Count) return false;
            foreach (var id in BootDependencyEvaluator.TopologicalOrder)
            {
                if (!cached.TryGetValue(id, out string? oldFp) || !string.Equals(oldFp, current[id], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static string FileSig(string path, bool includeSha256)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "0:0";
            try
            {
                var fi = new FileInfo(path);
                if (!includeSha256)
                    return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
                return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}:{SnapshotIntegrityManager.ComputeFileSha256(path)}";
            }
            catch (IOException) { return "ioerr"; }
        }

        private MemoryPressureLevel ObserveHostPressureLevel()
            => _hostController?.GetStatusSnapshot().LastResourceAdmission?.MemoryPressure ?? MemoryPressureLevel.Normal;

        private bool IsHostAdmissionRejected()
            => _hostController?.GetStatusSnapshot().LastResourceAdmission?.Admission == AdmissionDecision.Rejected;

        private BootVerificationReport BuildDeferredReport(string fullDir, BootMode mode, MemoryPressureLevel pressure)
            => new(
                fullDir, BootVerificationStatus.NotTested, BootVerificationStatus.NotTested,
                BootVerificationStatus.NotTested, BootVerificationStatus.NotTested, BootVerificationStatus.NotTested,
                pressure == MemoryPressureLevel.Critical ? BootFailureClassification.AdmissionRejected : BootFailureClassification.None,
                ImageProvenanceStatus.UnverifiedImage, false,
                new ParsedInitConfig(null, InitArtifactAccessStatus.UnaccessibleInsidePartition, Array.Empty<string>(), Array.Empty<InitActionRecord>(), Array.Empty<InitServiceRecord>(), Array.Empty<string>(), null),
                Array.Empty<BootDependencyNodeResult>(), Array.Empty<BootDependencyNodeId>(), Array.Empty<BootDependencyNodeId>(),
                null, _performanceAnalyzer.GetStatistics(mode), pressure, true, false,
                new[] { $"Background boot verification deferred under {pressure} host memory pressure." },
                Array.Empty<string>(), DateTimeOffset.UtcNow, 0);

        private void LogDiagnosticSummary(BootVerificationReport rep)
        {
            if (_hostController is null) return;
            var sev = rep.StaticCompatibility == BootVerificationStatus.Failed
                ? DiagnosticSeverity.Error
                : rep.StaticCompatibility == BootVerificationStatus.Degraded
                    ? DiagnosticSeverity.Warning
                    : DiagnosticSeverity.Info;
            _hostController.Diagnostics.TryRecord(
                sev,
                "AndroidBootVerification",
                "EvaluateStaticBootReadiness",
                $"Static={rep.StaticCompatibility}, Runtime={rep.RuntimeEvidence}, Failure={rep.FailureClassification}, Init={rep.InitConfig.AccessStatus}.",
                durationMs: rep.VerificationDurationMs,
                errorCode: rep.StaticCompatibility == BootVerificationStatus.Failed ? "L4_BOOT_STATIC_FAILED" : null,
                errorCategory: "BootArchitecture");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
            _staticCache.Clear();
        }
    }
}
