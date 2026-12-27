using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemImage
{
    /// <summary>
    /// L4.2 — Canonical System Image &amp; Partition Compatibility Service.
    /// Reuses L2 AndroidSdkDiscoveryService and L3 KernelImageVerificationService,
    /// DeviceDriverCompatibilityService, and GuestFilesystemCompatibilityService (SSOT — zero duplicated probes).
    /// Implements a 4-node DAG with dependency-aware incremental cache invalidation (BFS reverse propagation),
    /// bounded cache capacity, single-flight concurrency, low-memory background deferral, and strict read-only access.
    /// </summary>
    public sealed class SystemImageCompatibilityService : IDisposable
    {
        private const int MaxCachedImages = 32;

        public static readonly IReadOnlyDictionary<SystemImageNodeId, IReadOnlyList<SystemImageNodeId>> DependencyGraph =
            new Dictionary<SystemImageNodeId, IReadOnlyList<SystemImageNodeId>>
            {
                [SystemImageNodeId.OsMetadata] = Array.Empty<SystemImageNodeId>(),
                [SystemImageNodeId.PartitionLayout] = new[] { SystemImageNodeId.OsMetadata },
                [SystemImageNodeId.ArchitectureAndKernelAlignment] = new[] { SystemImageNodeId.OsMetadata },
                [SystemImageNodeId.ProvenanceAndReadiness] = new[]
                {
                    SystemImageNodeId.OsMetadata,
                    SystemImageNodeId.PartitionLayout,
                    SystemImageNodeId.ArchitectureAndKernelAlignment,
                },
            };

        private static readonly SystemImageNodeId[] TopologicalOrder =
        {
            SystemImageNodeId.OsMetadata,
            SystemImageNodeId.PartitionLayout,
            SystemImageNodeId.ArchitectureAndKernelAlignment,
            SystemImageNodeId.ProvenanceAndReadiness,
        };

        private static readonly IReadOnlyDictionary<SystemImageNodeId, IReadOnlyList<SystemImageNodeId>> ReverseDependents = BuildReverseGraph();

        private sealed class CachedNodeEntry
        {
            public required string InputFingerprint { get; init; }
            public required SystemImageNodeEvaluation Evaluation { get; init; }
            public required IReadOnlyList<SystemImageEvidenceItem> Evidence { get; init; }
            public required IReadOnlyList<string> Warnings { get; init; }
            public required IReadOnlyList<string> Errors { get; init; }
            public IReadOnlyList<PartitionDependencyCheck>? PartitionChecks { get; init; }
        }

        private sealed class ImageIncrementalCache
        {
            public readonly Dictionary<SystemImageNodeId, CachedNodeEntry> Nodes = new();
            public AndroidOsBuildMetadata? LastMetadata;
            public ImageProvenanceStatus LastProvenance = ImageProvenanceStatus.UnverifiedImage;
            public SystemImageCompatibilityReport? LastCleanReport;
        }

        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly KernelImageVerificationService _kernelVerifier;
        private readonly DeviceDriverCompatibilityService _driverCompatibility;
        private readonly GuestFilesystemCompatibilityService _filesystemValidator;
        private readonly HostInfrastructureController? _hostController;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, ImageIncrementalCache> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _evaluationsExecuted;
        private int _cacheHits;
        private int _incrementalNodeReuses;
        private int _disposed;

        public int EvaluationsExecuted => Volatile.Read(ref _evaluationsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);
        public int IncrementalNodeReuses => Volatile.Read(ref _incrementalNodeReuses);
        public int CacheCount => _cache.Count;

        public SystemImageCompatibilityService(
            AndroidSdkDiscoveryService sdkDiscovery,
            KernelImageVerificationService kernelVerifier,
            DeviceDriverCompatibilityService driverCompatibility,
            GuestFilesystemCompatibilityService filesystemValidator,
            HostInfrastructureController? hostController = null)
        {
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _kernelVerifier = kernelVerifier ?? throw new ArgumentNullException(nameof(kernelVerifier));
            _driverCompatibility = driverCompatibility ?? throw new ArgumentNullException(nameof(driverCompatibility));
            _filesystemValidator = filesystemValidator ?? throw new ArgumentNullException(nameof(filesystemValidator));
            _hostController = hostController;
        }

        public void InvalidateCache() => _cache.Clear();

        public async Task<SystemImageCompatibilityReport> EvaluateSystemImageAsync(
            string systemImageDir,
            bool forceRefresh = false,
            bool isBackgroundOperation = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(systemImageDir) || systemImageDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid system image directory path.", nameof(systemImageDir));

            string fullDir = Path.GetFullPath(systemImageDir);
            bool lowMemPressure = IsHostUnderMemoryPressure();

            // Low-memory backpressure: defer background scans while preserving any cached report
            if (isBackgroundOperation && lowMemPressure)
            {
                if (_cache.TryGetValue(fullDir, out var existing) && existing.LastCleanReport is not null)
                {
                    return existing.LastCleanReport with
                    {
                        LowMemoryBackpressureActive = true,
                        BackgroundWorkDeferred = true,
                    };
                }

                return new SystemImageCompatibilityReport(
                    SystemImagePath: fullDir,
                    OverallStaticStatus: SystemImageCompatibilityStatus.NotTested,
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    ImageProvenance: ImageProvenanceStatus.UnverifiedImage,
                    IsApprovedCleanBaseline: false,
                    OsMetadata: AndroidBuildPropParser.ParseSystemImageMetadata(string.Empty),
                    PartitionChecks: Array.Empty<PartitionDependencyCheck>(),
                    NodeEvaluations: Array.Empty<SystemImageNodeEvaluation>(),
                    Evidence: Array.Empty<SystemImageEvidenceItem>(),
                    RecomputedNodes: Array.Empty<SystemImageNodeId>(),
                    ReusedNodes: Array.Empty<SystemImageNodeId>(),
                    LowMemoryBackpressureActive: true,
                    BackgroundWorkDeferred: true,
                    Warnings: new[] { "Background system image verification deferred due to active host memory pressure." },
                    Errors: Array.Empty<string>(),
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    VerificationDurationMs: 0);
            }

            // Fast O(1) lock-free cache check when all 4 node fingerprints match
            var fingerprints = ComputeNodeFingerprints(fullDir);
            if (!forceRefresh &&
                _cache.TryGetValue(fullDir, out var fastEntry) &&
                fastEntry.LastCleanReport is not null &&
                AllFingerprintsMatch(fastEntry, fingerprints))
            {
                Interlocked.Increment(ref _cacheHits);
                return fastEntry.LastCleanReport;
            }

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                fingerprints = ComputeNodeFingerprints(fullDir);
                if (!forceRefresh &&
                    _cache.TryGetValue(fullDir, out var lockedEntry) &&
                    lockedEntry.LastCleanReport is not null &&
                    AllFingerprintsMatch(lockedEntry, fingerprints))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return lockedEntry.LastCleanReport;
                }

                var sw = Stopwatch.StartNew();
                Interlocked.Increment(ref _evaluationsExecuted);

                if (_cache.Count >= MaxCachedImages && !_cache.ContainsKey(fullDir))
                    _cache.Clear();

                var cacheBucket = _cache.GetOrAdd(fullDir, _ => new ImageIncrementalCache());
                if (forceRefresh)
                    cacheBucket.Nodes.Clear();

                // 1. Dependency-aware dirty propagation (BFS over ReverseDependents)
                var dirtyNodes = DetermineDirtyNodes(cacheBucket, fingerprints, forceRefresh);

                if (!Directory.Exists(fullDir))
                {
                    sw.Stop();
                    var missingErr = new[] { $"System image directory does not exist: '{fullDir}'." };
                    return new SystemImageCompatibilityReport(
                        SystemImagePath: fullDir,
                        OverallStaticStatus: SystemImageCompatibilityStatus.Incompatible,
                        RuntimeVerificationState: DeviceCapabilityState.NotTested,
                        ImageProvenance: ImageProvenanceStatus.UnverifiedImage,
                        IsApprovedCleanBaseline: false,
                        OsMetadata: AndroidBuildPropParser.ParseSystemImageMetadata(string.Empty),
                        PartitionChecks: Array.Empty<PartitionDependencyCheck>(),
                        NodeEvaluations: Array.Empty<SystemImageNodeEvaluation>(),
                        Evidence: Array.Empty<SystemImageEvidenceItem>(),
                        RecomputedNodes: TopologicalOrder,
                        ReusedNodes: Array.Empty<SystemImageNodeId>(),
                        LowMemoryBackpressureActive: lowMemPressure,
                        BackgroundWorkDeferred: false,
                        Warnings: Array.Empty<string>(),
                        Errors: missingErr,
                        VerifiedAtUtc: DateTimeOffset.UtcNow,
                        VerificationDurationMs: sw.ElapsedMilliseconds);
                }

                // 2. Lazily fetch ONLY the upstream L2/L3 reports needed by dirty nodes
                AndroidOsBuildMetadata meta = (dirtyNodes.Contains(SystemImageNodeId.OsMetadata) || cacheBucket.LastMetadata is null)
                    ? AndroidBuildPropParser.ParseSystemImageMetadata(fullDir)
                    : cacheBucket.LastMetadata;

                bool needKernel = dirtyNodes.Contains(SystemImageNodeId.OsMetadata) ||
                                  dirtyNodes.Contains(SystemImageNodeId.ArchitectureAndKernelAlignment) ||
                                  dirtyNodes.Contains(SystemImageNodeId.ProvenanceAndReadiness);
                bool needDriver = dirtyNodes.Contains(SystemImageNodeId.ArchitectureAndKernelAlignment) ||
                                  dirtyNodes.Contains(SystemImageNodeId.ProvenanceAndReadiness);
                bool needFs = dirtyNodes.Contains(SystemImageNodeId.PartitionLayout);
                bool needSdk = dirtyNodes.Contains(SystemImageNodeId.ArchitectureAndKernelAlignment);

                KernelImageVerificationReport? kernelReport = null;
                DeviceDriverCompatibilityReport? driverReport = null;
                GuestFilesystemCompatibilityReport? fsReport = null;
                VirtualizationEngineCapabilities? sdkCaps = null;

                if (needDriver)
                {
                    driverReport = await _driverCompatibility.EvaluateSystemImageAsync(fullDir, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                    kernelReport = driverReport.KernelReport;
                    cacheBucket.LastProvenance = driverReport.ProvenanceStatus;
                }
                else if (needKernel)
                {
                    kernelReport = await _kernelVerifier.VerifySystemImageKernelAsync(fullDir, KernelVerificationMode.MetadataOnly, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                }

                if (needFs)
                {
                    fsReport = await _filesystemValidator.EvaluateSystemImageAsync(fullDir, VirtualStorageVerificationMode.MetadataOnly, forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                }

                if (needSdk)
                {
                    sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
                }

                // 3. Execute topological DAG pass — recompute dirty nodes, reuse clean nodes
                var nodeEvals = new Dictionary<SystemImageNodeId, SystemImageNodeEvaluation>(4);
                var allEvidence = new List<SystemImageEvidenceItem>(12);
                var allWarnings = new List<string>();
                var allErrors = new List<string>();
                var recomputed = new List<SystemImageNodeId>(4);
                var reused = new List<SystemImageNodeId>(4);
                IReadOnlyList<PartitionDependencyCheck> partitionChecks = Array.Empty<PartitionDependencyCheck>();

                foreach (var nodeId in TopologicalOrder)
                {
                    ct.ThrowIfCancellationRequested();
                    var deps = DependencyGraph[nodeId];

                    if (!dirtyNodes.Contains(nodeId) && cacheBucket.Nodes.TryGetValue(nodeId, out var cachedNode))
                    {
                        var reusedEval = cachedNode.Evaluation with { ReusedFromCache = true };
                        nodeEvals[nodeId] = reusedEval;
                        allEvidence.AddRange(cachedNode.Evidence);
                        allWarnings.AddRange(cachedNode.Warnings);
                        allErrors.AddRange(cachedNode.Errors);
                        if (nodeId == SystemImageNodeId.PartitionLayout && cachedNode.PartitionChecks is not null)
                            partitionChecks = cachedNode.PartitionChecks;
                        reused.Add(nodeId);
                        Interlocked.Increment(ref _incrementalNodeReuses);
                        continue;
                    }

                    recomputed.Add(nodeId);
                    switch (nodeId)
                    {
                        case SystemImageNodeId.OsMetadata:
                        {
                            var r = PartitionCompatibilityEvaluator.EvaluateOsMetadataNode(meta, kernelReport!.Provenance, deps);
                            nodeEvals[nodeId] = r.Node;
                            allEvidence.AddRange(r.Evidence);
                            allWarnings.AddRange(r.Warnings);
                            allErrors.AddRange(r.Errors);
                            cacheBucket.Nodes[nodeId] = new CachedNodeEntry
                            {
                                InputFingerprint = fingerprints[nodeId],
                                Evaluation = r.Node,
                                Evidence = r.Evidence,
                                Warnings = r.Warnings,
                                Errors = r.Errors,
                            };
                            break;
                        }

                        case SystemImageNodeId.PartitionLayout:
                        {
                            var r = PartitionCompatibilityEvaluator.EvaluatePartitionLayoutNode(meta, fsReport!, deps);
                            nodeEvals[nodeId] = r.Node;
                            partitionChecks = r.Checks;
                            allEvidence.AddRange(r.Evidence);
                            allWarnings.AddRange(r.Warnings);
                            allErrors.AddRange(r.Errors);
                            cacheBucket.Nodes[nodeId] = new CachedNodeEntry
                            {
                                InputFingerprint = fingerprints[nodeId],
                                Evaluation = r.Node,
                                Evidence = r.Evidence,
                                Warnings = r.Warnings,
                                Errors = r.Errors,
                                PartitionChecks = r.Checks,
                            };
                            break;
                        }

                        case SystemImageNodeId.ArchitectureAndKernelAlignment:
                        {
                            var r = PartitionCompatibilityEvaluator.EvaluateArchitectureAndKernelNode(meta, kernelReport!, driverReport!, sdkCaps!, deps);
                            nodeEvals[nodeId] = r.Node;
                            allEvidence.AddRange(r.Evidence);
                            allWarnings.AddRange(r.Warnings);
                            allErrors.AddRange(r.Errors);
                            cacheBucket.Nodes[nodeId] = new CachedNodeEntry
                            {
                                InputFingerprint = fingerprints[nodeId],
                                Evaluation = r.Node,
                                Evidence = r.Evidence,
                                Warnings = r.Warnings,
                                Errors = r.Errors,
                            };
                            break;
                        }

                        case SystemImageNodeId.ProvenanceAndReadiness:
                        {
                            var r = PartitionCompatibilityEvaluator.EvaluateProvenanceAndReadinessNode(driverReport!, deps);
                            nodeEvals[nodeId] = r.Node;
                            allEvidence.AddRange(r.Evidence);
                            allWarnings.AddRange(r.Warnings);
                            allErrors.AddRange(r.Errors);
                            cacheBucket.Nodes[nodeId] = new CachedNodeEntry
                            {
                                InputFingerprint = fingerprints[nodeId],
                                Evaluation = r.Node,
                                Evidence = r.Evidence,
                                Warnings = r.Warnings,
                                Errors = r.Errors,
                            };
                            break;
                        }
                    }
                }

                var overallStatus = PartitionCompatibilityEvaluator.AggregateFailClosed(nodeEvals);
                bool cleanBaseline = overallStatus == SystemImageCompatibilityStatus.CompatibleStatic &&
                                     cacheBucket.LastProvenance == ImageProvenanceStatus.VerifiedOfficialImage;

                sw.Stop();
                var report = new SystemImageCompatibilityReport(
                    SystemImagePath: fullDir,
                    OverallStaticStatus: overallStatus,
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    ImageProvenance: cacheBucket.LastProvenance,
                    IsApprovedCleanBaseline: cleanBaseline,
                    OsMetadata: meta,
                    PartitionChecks: partitionChecks,
                    NodeEvaluations: TopologicalOrder.Select(id => nodeEvals[id]).ToList().AsReadOnly(),
                    Evidence: allEvidence.AsReadOnly(),
                    RecomputedNodes: recomputed.AsReadOnly(),
                    ReusedNodes: reused.AsReadOnly(),
                    LowMemoryBackpressureActive: lowMemPressure,
                    BackgroundWorkDeferred: false,
                    Warnings: allWarnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                    Errors: allErrors.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    VerificationDurationMs: sw.ElapsedMilliseconds);

                cacheBucket.LastMetadata = meta;
                cacheBucket.LastCleanReport = report with
                {
                    RecomputedNodes = Array.Empty<SystemImageNodeId>(),
                    ReusedNodes = TopologicalOrder,
                    NodeEvaluations = TopologicalOrder.Select(id => nodeEvals[id] with { ReusedFromCache = true }).ToList().AsReadOnly(),
                };

                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        public async Task<IReadOnlyList<SystemImageCompatibilityReport>> EvaluateAllInstalledSystemImagesAsync(
            bool forceRefresh = false,
            bool isBackgroundOperation = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            if (sdkCaps.InstalledSystemImages.Count == 0)
                return Array.Empty<SystemImageCompatibilityReport>();

            var results = new List<SystemImageCompatibilityReport>(sdkCaps.InstalledSystemImages.Count);
            foreach (var img in sdkCaps.InstalledSystemImages)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(await EvaluateSystemImageAsync(img.InstallPath, forceRefresh, isBackgroundOperation, ct).ConfigureAwait(false));
            }
            return results.AsReadOnly();
        }

        private static Dictionary<SystemImageNodeId, string> ComputeNodeFingerprints(string dir)
        {
            string buildProp = FileSig(Path.Combine(dir, "build.prop"));
            string sourceProps = FileSig(Path.Combine(dir, "source.properties"));
            string advIni = FileSig(Path.Combine(dir, "advancedFeatures.ini"));
            string kernelSig = $"{FileSig(Path.Combine(dir, "kernel-ranchu"))}|{FileSig(Path.Combine(dir, "kernel-ranchu-64"))}";
            string partsSig = $"{FileSig(Path.Combine(dir, "system.img"))}|{FileSig(Path.Combine(dir, "vendor.img"))}|{FileSig(Path.Combine(dir, "ramdisk.img"))}|{FileSig(Path.Combine(dir, "userdata.img"))}|{FileSig(Path.Combine(dir, "encryptionkey.img"))}";
            string provSig = $"{DirectoryEntrySig(dir)}|{FileSig(Path.Combine(dir, "package.xml"))}|{FileSig(Path.Combine(dir, "VerifiedBootParams.textproto"))}";

            return new Dictionary<SystemImageNodeId, string>(4)
            {
                [SystemImageNodeId.OsMetadata] = $"{buildProp}|{sourceProps}|{advIni}",
                [SystemImageNodeId.PartitionLayout] = $"{partsSig}|{advIni}",
                [SystemImageNodeId.ArchitectureAndKernelAlignment] = $"{kernelSig}|{sourceProps}|{buildProp}",
                [SystemImageNodeId.ProvenanceAndReadiness] = provSig,
            };
        }

        private static HashSet<SystemImageNodeId> DetermineDirtyNodes(
            ImageIncrementalCache cacheBucket,
            Dictionary<SystemImageNodeId, string> currentFingerprints,
            bool forceRefresh)
        {
            var dirty = new HashSet<SystemImageNodeId>();
            if (forceRefresh || cacheBucket.Nodes.Count == 0)
            {
                foreach (var n in TopologicalOrder) dirty.Add(n);
                return dirty;
            }

            var queue = new Queue<SystemImageNodeId>();
            foreach (var node in TopologicalOrder)
            {
                if (!cacheBucket.Nodes.TryGetValue(node, out var cached) ||
                    !string.Equals(cached.InputFingerprint, currentFingerprints[node], StringComparison.Ordinal))
                {
                    if (dirty.Add(node))
                        queue.Enqueue(node);
                }
            }

            // BFS reverse propagation: only downstream dependents of changed nodes are invalidated
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                foreach (var dep in ReverseDependents[cur])
                {
                    if (dirty.Add(dep))
                        queue.Enqueue(dep);
                }
            }

            return dirty;
        }

        private static bool AllFingerprintsMatch(ImageIncrementalCache entry, Dictionary<SystemImageNodeId, string> current)
        {
            if (entry.Nodes.Count < TopologicalOrder.Length) return false;
            foreach (var node in TopologicalOrder)
            {
                if (!entry.Nodes.TryGetValue(node, out var cached) ||
                    !string.Equals(cached.InputFingerprint, current[node], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static string FileSig(string path)
        {
            if (!File.Exists(path)) return "0:0";
            try
            {
                var fi = new FileInfo(path);
                return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
            }
            catch (IOException)
            {
                return "err";
            }
        }

        private static long DirectoryEntrySig(string dir)
        {
            if (!Directory.Exists(dir)) return 0;
            unchecked
            {
                long hash = 17;
                foreach (string f in Directory.EnumerateFiles(dir).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    hash = hash * 31 + StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFileName(f));
                return hash;
            }
        }

        private static IReadOnlyDictionary<SystemImageNodeId, IReadOnlyList<SystemImageNodeId>> BuildReverseGraph()
        {
            var rev = TopologicalOrder.ToDictionary(n => n, _ => new List<SystemImageNodeId>());
            foreach (var (node, deps) in DependencyGraph)
            {
                foreach (var dep in deps)
                    rev[dep].Add(node);
            }
            return rev.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<SystemImageNodeId>)kv.Value.AsReadOnly());
        }

        private bool IsHostUnderMemoryPressure()
        {
            if (_hostController is null) return false;
            var snap = _hostController.GetStatusSnapshot();
            if (snap.LastResourceAdmission is null) return false;
            return snap.LastResourceAdmission.Admission == AdmissionDecision.Rejected ||
                   snap.LastResourceAdmission.MemoryPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
        }
    }
}
