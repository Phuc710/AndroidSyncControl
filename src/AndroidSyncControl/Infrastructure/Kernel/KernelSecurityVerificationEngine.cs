using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.Kernel
{
    public enum SecurityDecisionStatus
    {
        NotTested = 0,
        Unknown = 1,
        Verified = 2,
        Failed = 3,
        Conflicting = 4,
        Blocked = 5,
    }

    public enum SecurityNodeId
    {
        ImageProvenance = 0,
        ArtifactIntegrity = 1,
        KernelSecurityCapability = 2,
        SelinuxPolicyAvailability = 3,
        PermissionIsolation = 4,
        SelinuxRuntimeEnforcement = 5,
    }

    public enum SecurityEvidenceType
    {
        ImageProvenance = 0,
        VerifiedBootMetadata = 1,
        BuildSecurityProperties = 2,
        ArtifactCryptographicHash = 3,
        KernelSecurityCapability = 4,
        SelinuxPolicyAvailability = 5,
        SelinuxRuntimeEnforcement = 6,
        PermissionIsolation = 7,
    }

    public enum EvidenceVerificationMethod
    {
        DeclaredMetadataParse = 0,
        DirectoryProvenanceScan = 1,
        BinaryHeaderInspection = 2,
        CryptographicSha256 = 3,
        StaticContractValidation = 4,
        LiveGuestRuntimeProbe = 5,
    }

    public enum EvidenceTrustLevel
    {
        Untrusted = 0,
        Unverified = 1,
        SelfDeclaredMetadata = 2,
        HostInspectedArtifact = 3,
        CryptographicallyVerified = 4,
        LiveRuntimeVerified = 5,
    }

    public enum EvidenceScope
    {
        StaticHost = 0,
        RuntimeGuest = 1,
    }

    public sealed record SecurityEvidenceRecord(
        string EvidenceId,
        string Source,
        SecurityEvidenceType EvidenceType,
        string ObservedValue,
        EvidenceVerificationMethod VerificationMethod,
        DateTimeOffset TimestampUtc,
        MetricAvailability Availability,
        EvidenceTrustLevel TrustLevel,
        EvidenceScope Scope,
        bool IsStale = false);

    public sealed record SecurityConflict(
        string ConflictCode,
        SecurityNodeId AffectedNode,
        string EvidenceIdA,
        string EvidenceIdB,
        string Description);

    public sealed record SecurityNodeEvaluation(
        SecurityNodeId NodeId,
        SecurityDecisionStatus Status,
        EvidenceTrustLevel HighestTrustLevel,
        IReadOnlyList<SecurityNodeId> Dependencies,
        IReadOnlyList<string> EvidenceIds,
        bool ReusedFromCache,
        bool ShortCircuited,
        string Explanation);

    public sealed record SecurityEvaluationOptions(
        TimeSpan? MaxEvidenceAge = null,
        string? ExpectedKernelSha256 = null,
        string? TargetBinderService = null,
        string? TargetStoragePath = null,
        bool StorageWriteRequested = false,
        bool ComputeCryptographicHash = false,
        bool IsBackgroundOperation = false,
        bool ForceRefresh = false);

    public sealed record KernelSecurityDecisionReport(
        string SystemImagePath,
        SecurityDecisionStatus OverallDecision,
        SecurityDecisionStatus StaticSecurityDecision,
        SecurityDecisionStatus RuntimeSecurityDecision,
        SecurityNodeId? PrimaryRootCauseNode,
        string RootCauseAttribution,
        IReadOnlyList<SecurityNodeEvaluation> NodeEvaluations,
        IReadOnlyList<SecurityEvidenceRecord> Evidence,
        IReadOnlyList<SecurityConflict> Conflicts,
        IReadOnlyList<string> StaleEvidenceIds,
        IReadOnlyList<string> MissingEvidenceIds,
        IReadOnlyList<SecurityNodeId> RecomputedNodes,
        IReadOnlyList<SecurityNodeId> ReusedNodes,
        IReadOnlyList<SecurityNodeId> ShortCircuitedNodes,
        bool LowMemoryBackpressureActive,
        bool BackgroundWorkDeferred,
        DateTimeOffset EvaluatedAtUtc,
        long EvaluationDurationMs);

    /// <summary>
    /// L3.6 — Intelligent, Evidence-Driven Kernel Security Verification Engine.
    /// Evaluates Image Provenance, Artifact Integrity, Verified Boot / Kernel Security Capability,
    /// SELinux Policy Availability, SELinux Runtime Enforcement, and Permission Isolation via an explicit
    /// 6-node Directed Acyclic Graph (DAG) with:
    /// - Trust classification (strictly separating SelfDeclaredMetadata from CryptographicallyVerified &amp; LiveRuntimeVerified)
    /// - Temporal consistency / staleness enforcement
    /// - Multi-source conflict detection (e.g., AVB/build.prop claims stock while disk provenance shows modified ramdisk)
    /// - Fail-closed dominance lattice (never averages scores; never promotes missing/static evidence to Verified)
    /// - Dependency-aware incremental cache invalidation &amp; safe short-circuiting.
    /// Read-only: never alters SELinux policies, never switches to Permissive, never modifies images or hides root.
    /// </summary>
    public sealed class KernelSecurityVerificationEngine : IDisposable
    {
        public static readonly TimeSpan DefaultMaxEvidenceAge = TimeSpan.FromMinutes(5);
        private const int MaxCachedTargets = 32;
        private const int MaxEvidencePerReport = 32;
        private const long MaxMetadataFileBytes = 64 * 1024;

        // Explicit DAG adjacency list: node -> upstream dependencies
        public static readonly IReadOnlyDictionary<SecurityNodeId, IReadOnlyList<SecurityNodeId>> DependencyGraph =
            new Dictionary<SecurityNodeId, IReadOnlyList<SecurityNodeId>>
            {
                [SecurityNodeId.ImageProvenance] = Array.Empty<SecurityNodeId>(),
                [SecurityNodeId.ArtifactIntegrity] = new[] { SecurityNodeId.ImageProvenance },
                [SecurityNodeId.KernelSecurityCapability] = new[] { SecurityNodeId.ImageProvenance, SecurityNodeId.ArtifactIntegrity },
                [SecurityNodeId.SelinuxPolicyAvailability] = new[] { SecurityNodeId.ImageProvenance, SecurityNodeId.ArtifactIntegrity },
                [SecurityNodeId.PermissionIsolation] = new[] { SecurityNodeId.ImageProvenance },
                [SecurityNodeId.SelinuxRuntimeEnforcement] = new[] { SecurityNodeId.KernelSecurityCapability, SecurityNodeId.SelinuxPolicyAvailability },
            };

        // Fixed topological order of DependencyGraph (verified acyclic)
        private static readonly SecurityNodeId[] TopologicalOrder =
        {
            SecurityNodeId.ImageProvenance,
            SecurityNodeId.ArtifactIntegrity,
            SecurityNodeId.KernelSecurityCapability,
            SecurityNodeId.SelinuxPolicyAvailability,
            SecurityNodeId.PermissionIsolation,
            SecurityNodeId.SelinuxRuntimeEnforcement,
        };

        private static readonly IReadOnlyDictionary<SecurityNodeId, IReadOnlyList<SecurityNodeId>> ReverseDependents = BuildReverseGraph();

        private static readonly Regex AvbVersionRegex = new(@"^\s*major_version\s*:\s*(?<v>\d+)", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex AvbParamRegex = new(@"param\s*:\s*""(?<k>[^""=]+)=(?<v>[^""]+)""", RegexOptions.Compiled);

        private sealed class CachedNodeEntry
        {
            public required string InputFingerprint { get; init; }
            public required SecurityNodeEvaluation Evaluation { get; init; }
            public required IReadOnlyList<SecurityEvidenceRecord> ProducedEvidence { get; init; }
        }

        private sealed class TargetIncrementalCache
        {
            public readonly Dictionary<SecurityNodeId, CachedNodeEntry> Nodes = new();
            public KernelSecurityDecisionReport? LastCleanHitReport;
        }

        private readonly SnapshotIntegrityManager _storageManager;
        private readonly KernelImageVerificationService _kernelVerifier;
        private readonly DeviceDriverCompatibilityService _driverCompatibility;
        private readonly GuestFilesystemCompatibilityService _filesystemValidator;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly HostInfrastructureController? _hostController;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, TargetIncrementalCache> _incrementalCache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _evaluationsExecuted;
        private int _incrementalReuses;
        private int _disposed;

        public int EvaluationsExecuted => Volatile.Read(ref _evaluationsExecuted);
        public int IncrementalNodeReuses => Volatile.Read(ref _incrementalReuses);

        public KernelSecurityVerificationEngine(
            SnapshotIntegrityManager storageManager,
            KernelImageVerificationService kernelVerifier,
            DeviceDriverCompatibilityService driverCompatibility,
            GuestFilesystemCompatibilityService filesystemValidator,
            AndroidSdkDiscoveryService sdkDiscovery,
            HostInfrastructureController? hostController = null)
        {
            _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
            _kernelVerifier = kernelVerifier ?? throw new ArgumentNullException(nameof(kernelVerifier));
            _driverCompatibility = driverCompatibility ?? throw new ArgumentNullException(nameof(driverCompatibility));
            _filesystemValidator = filesystemValidator ?? throw new ArgumentNullException(nameof(filesystemValidator));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _hostController = hostController;
        }

        public void InvalidateCache() => _incrementalCache.Clear();

        /// <summary>
        /// Pure, deterministic fail-closed decision algorithm over an arbitrary evidence collection.
        /// Exposed publicly so complex combinations (stale, missing, conflicting, untrusted, unknown runtime)
        /// can be verified directly without side effects.
        /// Complexity: O(|V| + |E| + |Ev|).
        /// </summary>
        public static KernelSecurityDecisionReport EvaluateEvidenceDecision(
            string systemImagePath,
            IReadOnlyList<SecurityEvidenceRecord> rawEvidence,
            TimeSpan? maxEvidenceAge = null,
            DateTimeOffset? evaluationTimeUtc = null,
            IReadOnlyList<SecurityNodeId>? recomputedNodes = null,
            IReadOnlyList<SecurityNodeId>? reusedNodes = null,
            bool lowMemoryBackpressure = false,
            long durationMs = 0)
        {
            var now = evaluationTimeUtc ?? DateTimeOffset.UtcNow;
            var maxAge = maxEvidenceAge ?? DefaultMaxEvidenceAge;

            // Stage 1: Temporal consistency & bounded evidence normalization — O(|Ev|)
            var evidence = new List<SecurityEvidenceRecord>(Math.Min(rawEvidence.Count, MaxEvidencePerReport));
            var staleIds = new List<string>();
            var missingIds = new List<string>();

            foreach (var ev in rawEvidence.Take(MaxEvidencePerReport))
            {
                bool stale = ev.Availability == MetricAvailability.Available &&
                             (now - ev.TimestampUtc) > maxAge;
                var normalized = stale ? ev with { IsStale = true } : ev;
                evidence.Add(normalized);

                if (stale)
                    staleIds.Add(ev.EvidenceId);
                if (ev.Availability != MetricAvailability.Available)
                    missingIds.Add(ev.EvidenceId);
            }

            // Stage 2: Cross-source Conflict Detection — O(|Ev|)
            var conflicts = DetectConflicts(evidence);

            // Stage 3: Topological DAG evaluation with fail-closed propagation & short-circuiting — O(|V| + |E|)
            var nodeResults = new Dictionary<SecurityNodeId, SecurityNodeEvaluation>(TopologicalOrder.Length);
            var shortCircuited = new List<SecurityNodeId>();

            foreach (var nodeId in TopologicalOrder)
            {
                var deps = DependencyGraph[nodeId];
                var blockingDep = deps
                    .Select(d => nodeResults[d])
                    .FirstOrDefault(r => r.Status is SecurityDecisionStatus.Blocked or SecurityDecisionStatus.Failed);

                bool isReused = reusedNodes?.Contains(nodeId) == true;

                bool hasDirectConflict = conflicts.Any(c => c.AffectedNode == nodeId);
                if (blockingDep is not null && nodeId != SecurityNodeId.PermissionIsolation && !hasDirectConflict)
                {
                    shortCircuited.Add(nodeId);
                    nodeResults[nodeId] = new SecurityNodeEvaluation(
                        NodeId: nodeId,
                        Status: SecurityDecisionStatus.Blocked,
                        HighestTrustLevel: EvidenceTrustLevel.Unverified,
                        Dependencies: deps,
                        EvidenceIds: Array.Empty<string>(),
                        ReusedFromCache: false,
                        ShortCircuited: true,
                        Explanation: $"Short-circuited: mandatory upstream dependency '{blockingDep.NodeId}' is {blockingDep.Status} ({blockingDep.Explanation}).");
                    continue;
                }

                nodeResults[nodeId] = EvaluateSingleNodeFromEvidence(nodeId, deps, evidence, conflicts, isReused);
            }

            // Stage 4: Fail-closed aggregation (strict dominance lattice — zero averaging!)
            var staticNodes = new[]
            {
                nodeResults[SecurityNodeId.ImageProvenance],
                nodeResults[SecurityNodeId.ArtifactIntegrity],
                nodeResults[SecurityNodeId.KernelSecurityCapability],
                nodeResults[SecurityNodeId.SelinuxPolicyAvailability],
                nodeResults[SecurityNodeId.PermissionIsolation],
            };
            var runtimeNode = nodeResults[SecurityNodeId.SelinuxRuntimeEnforcement];

            SecurityDecisionStatus staticDecision = AggregateFailClosed(staticNodes, conflicts, requireRuntime: false);
            SecurityDecisionStatus runtimeDecision = runtimeNode.Status;

            // Overall decision strictly combines static + runtime:
            // Explicit non-short-circuited Blocked > Conflicting > Failed / ShortCircuited Blocked > Unknown/Stale > NotTested > Verified
            bool hasExplicitBlocked = TopologicalOrder.Any(id => nodeResults[id].Status == SecurityDecisionStatus.Blocked && !nodeResults[id].ShortCircuited);
            SecurityDecisionStatus overallDecision;
            if (hasExplicitBlocked)
                overallDecision = SecurityDecisionStatus.Blocked;
            else if (conflicts.Count > 0 || staticDecision == SecurityDecisionStatus.Conflicting || runtimeDecision == SecurityDecisionStatus.Conflicting)
                overallDecision = SecurityDecisionStatus.Conflicting;
            else if (staticDecision == SecurityDecisionStatus.Failed || runtimeDecision == SecurityDecisionStatus.Failed)
                overallDecision = SecurityDecisionStatus.Failed;
            else if (staticDecision == SecurityDecisionStatus.Blocked || runtimeDecision == SecurityDecisionStatus.Blocked)
                overallDecision = SecurityDecisionStatus.Blocked;
            else if (staleIds.Count > 0 || staticDecision == SecurityDecisionStatus.Unknown || runtimeDecision == SecurityDecisionStatus.Unknown)
                overallDecision = SecurityDecisionStatus.Unknown;
            else if (runtimeDecision == SecurityDecisionStatus.NotTested || staticDecision == SecurityDecisionStatus.NotTested)
                overallDecision = SecurityDecisionStatus.NotTested;
            else
                overallDecision = SecurityDecisionStatus.Verified;

            // Stage 5: Explainable Root Cause Attribution
            var (rootNode, rootReason) = AttributeRootCause(overallDecision, nodeResults, conflicts, staleIds, missingIds);

            return new KernelSecurityDecisionReport(
                SystemImagePath: systemImagePath,
                OverallDecision: overallDecision,
                StaticSecurityDecision: staticDecision,
                RuntimeSecurityDecision: runtimeDecision,
                PrimaryRootCauseNode: rootNode,
                RootCauseAttribution: rootReason,
                NodeEvaluations: TopologicalOrder.Select(n => nodeResults[n]).ToList().AsReadOnly(),
                Evidence: evidence.AsReadOnly(),
                Conflicts: conflicts.AsReadOnly(),
                StaleEvidenceIds: staleIds.AsReadOnly(),
                MissingEvidenceIds: missingIds.AsReadOnly(),
                RecomputedNodes: (recomputedNodes ?? TopologicalOrder).ToList().AsReadOnly(),
                ReusedNodes: (reusedNodes ?? Array.Empty<SecurityNodeId>()).ToList().AsReadOnly(),
                ShortCircuitedNodes: shortCircuited.AsReadOnly(),
                LowMemoryBackpressureActive: lowMemoryBackpressure,
                BackgroundWorkDeferred: false,
                EvaluatedAtUtc: now,
                EvaluationDurationMs: durationMs);
        }

        /// <summary>
        /// Evaluates security for a real Android system image directory with dependency-aware incremental
        /// caching, single-flight concurrency, cancellation, and low-memory backpressure.
        /// Read-only: never mutates system images, SELinux policy, or Verified Boot artifacts.
        /// </summary>
        public async Task<KernelSecurityDecisionReport> EvaluateSystemImageAsync(
            string systemImageDir,
            SecurityEvaluationOptions? options = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(systemImageDir) || systemImageDir.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new ArgumentException("Invalid system image directory path.", nameof(systemImageDir));

            var opts = options ?? new SecurityEvaluationOptions();
            var sw = Stopwatch.StartNew();
            bool lowMemory = IsHostUnderMemoryPressure();
            var now = DateTimeOffset.UtcNow;

            if (opts.IsBackgroundOperation &&
                lowMemory &&
                _storageManager.Policy.DeferBackgroundStorageOnHighMemoryPressure)
            {
                sw.Stop();
                return new KernelSecurityDecisionReport(
                    SystemImagePath: systemImageDir,
                    OverallDecision: SecurityDecisionStatus.NotTested,
                    StaticSecurityDecision: SecurityDecisionStatus.NotTested,
                    RuntimeSecurityDecision: SecurityDecisionStatus.NotTested,
                    PrimaryRootCauseNode: null,
                    RootCauseAttribution: "Background security verification deferred due to high host memory pressure.",
                    NodeEvaluations: Array.Empty<SecurityNodeEvaluation>(),
                    Evidence: Array.Empty<SecurityEvidenceRecord>(),
                    Conflicts: Array.Empty<SecurityConflict>(),
                    StaleEvidenceIds: Array.Empty<string>(),
                    MissingEvidenceIds: Array.Empty<string>(),
                    RecomputedNodes: Array.Empty<SecurityNodeId>(),
                    ReusedNodes: Array.Empty<SecurityNodeId>(),
                    ShortCircuitedNodes: Array.Empty<SecurityNodeId>(),
                    LowMemoryBackpressureActive: true,
                    BackgroundWorkDeferred: true,
                    EvaluatedAtUtc: now,
                    EvaluationDurationMs: sw.ElapsedMilliseconds);
            }

            string normalizedDir = Path.GetFullPath(systemImageDir);
            var maxAge = opts.MaxEvidenceAge ?? DefaultMaxEvidenceAge;

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                if (_incrementalCache.Count >= MaxCachedTargets && !_incrementalCache.ContainsKey(normalizedDir))
                    _incrementalCache.Clear();

                var targetCache = _incrementalCache.GetOrAdd(normalizedDir, _ => new TargetIncrementalCache());

                // 1. Compute lightweight per-node input fingerprints (O(1) file metadata stats, zero heavy I/O)
                var fingerprints = ComputeNodeFingerprints(normalizedDir, opts);

                // 2. Determine dirty nodes via reverse-DAG BFS propagation — O(|V| + |E|)
                var dirtySet = ComputeDirtyNodes(targetCache, fingerprints, now, maxAge, opts.ForceRefresh);

                // Fast path: zero dirty nodes -> return cached immutable report in O(1) without re-allocating DAG state
                if (dirtySet.Count == 0 && targetCache.LastCleanHitReport is not null)
                {
                    Interlocked.Add(ref _incrementalReuses, TopologicalOrder.Length);
                    return targetCache.LastCleanHitReport;
                }

                var recomputed = new List<SecurityNodeId>();
                var reused = new List<SecurityNodeId>();
                var allEvidence = new List<SecurityEvidenceRecord>(16);

                if (dirtySet.Count > 0)
                    Interlocked.Increment(ref _evaluationsExecuted);

                // 3. Recompute ONLY dirty nodes in topological order; reuse clean nodes directly from cache
                DeviceDriverCompatibilityReport? drvRep = null;
                GuestFilesystemCompatibilityReport? fsRep = null;

                foreach (var nodeId in TopologicalOrder)
                {
                    ct.ThrowIfCancellationRequested();

                    if (!dirtySet.Contains(nodeId) && targetCache.Nodes.TryGetValue(nodeId, out var cachedNode))
                    {
                        reused.Add(nodeId);
                        Interlocked.Increment(ref _incrementalReuses);
                        allEvidence.AddRange(cachedNode.ProducedEvidence);
                        continue;
                    }

                    recomputed.Add(nodeId);
                    var produced = await CollectNodeEvidenceAsync(
                        nodeId,
                        normalizedDir,
                        opts,
                        async () => drvRep ??= await _driverCompatibility.EvaluateSystemImageAsync(normalizedDir, forceRefresh: opts.ForceRefresh, ct: ct).ConfigureAwait(false),
                        async () => fsRep ??= await _filesystemValidator.EvaluateSystemImageAsync(normalizedDir, VirtualStorageVerificationMode.MetadataOnly, forceRefresh: opts.ForceRefresh, ct: ct).ConfigureAwait(false),
                        now,
                        ct).ConfigureAwait(false);

                    allEvidence.AddRange(produced);

                    // Placeholder node evaluation stored alongside produced evidence for incremental reuse
                    targetCache.Nodes[nodeId] = new CachedNodeEntry
                    {
                        InputFingerprint = fingerprints[nodeId],
                        Evaluation = new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, DependencyGraph[nodeId], produced.Select(p => p.EvidenceId).ToArray(), false, false, string.Empty),
                        ProducedEvidence = produced,
                    };
                }

                sw.Stop();
                var report = EvaluateEvidenceDecision(
                    systemImagePath: normalizedDir,
                    rawEvidence: allEvidence,
                    maxEvidenceAge: maxAge,
                    evaluationTimeUtc: now,
                    recomputedNodes: recomputed,
                    reusedNodes: reused,
                    lowMemoryBackpressure: lowMemory,
                    durationMs: sw.ElapsedMilliseconds);

                targetCache.LastCleanHitReport = report with
                {
                    RecomputedNodes = Array.Empty<SecurityNodeId>(),
                    ReusedNodes = TopologicalOrder,
                    EvaluationDurationMs = 0,
                };
                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        public async Task<IReadOnlyList<KernelSecurityDecisionReport>> EvaluateAllInstalledSystemImagesAsync(
            SecurityEvaluationOptions? options = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var list = new List<KernelSecurityDecisionReport>(sdkCaps.InstalledSystemImages.Count);
            foreach (var img in sdkCaps.InstalledSystemImages)
            {
                ct.ThrowIfCancellationRequested();
                list.Add(await EvaluateSystemImageAsync(img.InstallPath, options, ct).ConfigureAwait(false));
            }
            return list.AsReadOnly();
        }

        // ── Dirty Propagation (Reverse DAG BFS) ───────────────────────────────

        private static HashSet<SecurityNodeId> ComputeDirtyNodes(
            TargetIncrementalCache cache,
            Dictionary<SecurityNodeId, string> fingerprints,
            DateTimeOffset now,
            TimeSpan maxAge,
            bool forceRefresh)
        {
            var dirty = new HashSet<SecurityNodeId>();
            if (forceRefresh)
            {
                foreach (var n in TopologicalOrder) dirty.Add(n);
                return dirty;
            }

            var queue = new Queue<SecurityNodeId>();
            foreach (var nodeId in TopologicalOrder)
            {
                if (!cache.Nodes.TryGetValue(nodeId, out var entry) ||
                    !string.Equals(entry.InputFingerprint, fingerprints[nodeId], StringComparison.Ordinal) ||
                    entry.ProducedEvidence.Any(e => e.Availability == MetricAvailability.Available && (now - e.TimestampUtc) > maxAge))
                {
                    if (dirty.Add(nodeId))
                        queue.Enqueue(nodeId);
                }
            }

            // Propagate dirtiness ONLY to transitive downstream dependents in DAG
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var dependent in ReverseDependents[current])
                {
                    if (dirty.Add(dependent))
                        queue.Enqueue(dependent);
                }
            }

            return dirty;
        }

        private static Dictionary<SecurityNodeId, string> ComputeNodeFingerprints(string dir, SecurityEvaluationOptions opts)
        {
            long spTicks = SafeLastWriteTicks(Path.Combine(dir, "source.properties"));
            long pkgTicks = SafeLastWriteTicks(Path.Combine(dir, "package.xml"));
            long dirEntriesHash = SafeDirectoryEntrySignature(dir);
            long kernelTicks = SafeLastWriteTicks(Path.Combine(dir, "kernel-ranchu"));
            long sysTicks = SafeLastWriteTicks(Path.Combine(dir, "system.img"));
            long vbpTicks = SafeLastWriteTicks(Path.Combine(dir, "VerifiedBootParams.textproto"));
            long bpTicks = SafeLastWriteTicks(Path.Combine(dir, "build.prop"));
            long sepolTicks = SafeLastWriteTicks(Path.Combine(dir, "sepolicy"));

            return new Dictionary<SecurityNodeId, string>
            {
                [SecurityNodeId.ImageProvenance] = $"{spTicks}|{pkgTicks}|{dirEntriesHash}",
                [SecurityNodeId.ArtifactIntegrity] = $"{kernelTicks}|{sysTicks}|{opts.ComputeCryptographicHash}|{opts.ExpectedKernelSha256 ?? ""}",
                [SecurityNodeId.KernelSecurityCapability] = $"{vbpTicks}|{bpTicks}|{kernelTicks}",
                [SecurityNodeId.SelinuxPolicyAvailability] = $"{sepolTicks}|{sysTicks}",
                [SecurityNodeId.PermissionIsolation] = $"{opts.TargetBinderService ?? ""}|{opts.TargetStoragePath ?? ""}|{opts.StorageWriteRequested}",
                [SecurityNodeId.SelinuxRuntimeEnforcement] = "GUEST_OFFLINE",
            };
        }

        // ── Evidence Collection per Node (Reusing Canonical L1-L3 Services) ───

        private async Task<IReadOnlyList<SecurityEvidenceRecord>> CollectNodeEvidenceAsync(
            SecurityNodeId nodeId,
            string dir,
            SecurityEvaluationOptions opts,
            Func<Task<DeviceDriverCompatibilityReport>> getDrvAsync,
            Func<Task<GuestFilesystemCompatibilityReport>> getFsAsync,
            DateTimeOffset now,
            CancellationToken ct)
        {
            var list = new List<SecurityEvidenceRecord>(4);

            switch (nodeId)
            {
                case SecurityNodeId.ImageProvenance:
                {
                    if (!Directory.Exists(dir))
                    {
                        list.Add(new SecurityEvidenceRecord(
                            "provenance.directory", "FileSystem", SecurityEvidenceType.ImageProvenance,
                            "MissingDirectory", EvidenceVerificationMethod.DirectoryProvenanceScan,
                            now, MetricAvailability.Unavailable, EvidenceTrustLevel.Untrusted, EvidenceScope.StaticHost));
                        break;
                    }
                    var drv = await getDrvAsync().ConfigureAwait(false);
                    var trust = drv.ProvenanceStatus switch
                    {
                        ImageProvenanceStatus.VerifiedOfficialImage => EvidenceTrustLevel.HostInspectedArtifact,
                        ImageProvenanceStatus.UnverifiedImage => EvidenceTrustLevel.Unverified,
                        _ => EvidenceTrustLevel.Untrusted,
                    };
                    string nonStock = drv.KernelReport.Provenance.NonStockAuxiliaryFiles.Count > 0
                        ? $" (non-stock: {string.Join(", ", drv.KernelReport.Provenance.NonStockAuxiliaryFiles)})"
                        : string.Empty;
                    list.Add(new SecurityEvidenceRecord(
                        "provenance.image_status",
                        "DeviceDriverCompatibilityService",
                        SecurityEvidenceType.ImageProvenance,
                        $"{drv.ProvenanceStatus}{nonStock}",
                        EvidenceVerificationMethod.DirectoryProvenanceScan,
                        now,
                        MetricAvailability.Available,
                        trust,
                        EvidenceScope.StaticHost));
                    break;
                }

                case SecurityNodeId.ArtifactIntegrity:
                {
                    var drv = await getDrvAsync().ConfigureAwait(false);
                    var fs = await getFsAsync().ConfigureAwait(false);

                    bool kernelOk = drv.KernelReport.ArtifactAvailabilityStatus == KernelVerificationStatus.Valid &&
                                    drv.KernelReport.IntegrityVerificationStatus == KernelVerificationStatus.Valid;
                    bool fsOk = fs.OverallStaticStatus != KernelVerificationStatus.Invalid &&
                                fs.OverallStaticStatus != KernelVerificationStatus.Unsupported;

                    list.Add(new SecurityEvidenceRecord(
                        "integrity.binary_headers",
                        "KernelImageVerificationService+GuestFilesystemCompatibilityService",
                        SecurityEvidenceType.ArtifactCryptographicHash,
                        kernelOk && fsOk ? "HeadersValid" : $"HeadersInvalid(kernel={drv.KernelReport.IntegrityVerificationStatus},fs={fs.OverallStaticStatus})",
                        EvidenceVerificationMethod.BinaryHeaderInspection,
                        now,
                        kernelOk || fs.Partitions.Count > 0 ? MetricAvailability.Available : MetricAvailability.Unavailable,
                        kernelOk && fsOk ? EvidenceTrustLevel.HostInspectedArtifact : EvidenceTrustLevel.Untrusted,
                        EvidenceScope.StaticHost));

                    if ((opts.ComputeCryptographicHash || !string.IsNullOrWhiteSpace(opts.ExpectedKernelSha256)) &&
                        !string.IsNullOrWhiteSpace(drv.KernelReport.KernelArtifactPath) &&
                        File.Exists(drv.KernelReport.KernelArtifactPath))
                    {
                        string sha = await _storageManager.ComputeFileSha256Async(drv.KernelReport.KernelArtifactPath, ct).ConfigureAwait(false);
                        string expectedTrim = opts.ExpectedKernelSha256?.Trim() ?? string.Empty;
                        bool hasExpected = expectedTrim.Length > 0;
                        bool match = !hasExpected || string.Equals(sha, expectedTrim, StringComparison.OrdinalIgnoreCase);

                        list.Add(new SecurityEvidenceRecord(
                            "integrity.kernel_sha256",
                            "SnapshotIntegrityManager.ComputeFileSha256Async",
                            SecurityEvidenceType.ArtifactCryptographicHash,
                            match ? $"SHA256Match:{sha[..16]}..." : $"SHA256Mismatch(actual={sha[..16]}...,expected={expectedTrim[..Math.Min(16, expectedTrim.Length)]}...)",
                            EvidenceVerificationMethod.CryptographicSha256,
                            now,
                            MetricAvailability.Available,
                            match ? EvidenceTrustLevel.CryptographicallyVerified : EvidenceTrustLevel.Untrusted,
                            EvidenceScope.StaticHost));
                    }
                    break;
                }

                case SecurityNodeId.KernelSecurityCapability:
                {
                    // Independent AVB 2.0 metadata inspection (SelfDeclaredMetadata — NEVER treated as cryptographic bootloader proof!)
                    string vbpPath = Path.Combine(dir, "VerifiedBootParams.textproto");
                    if (File.Exists(vbpPath) && new FileInfo(vbpPath).Length <= MaxMetadataFileBytes)
                    {
                        string text = File.ReadAllText(vbpPath);
                        var verMatch = AvbVersionRegex.Match(text);
                        var paramsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (Match m in AvbParamRegex.Matches(text))
                            paramsMap[m.Groups["k"].Value] = m.Groups["v"].Value;

                        string? alg = null;
                        string? dig = null;
                        bool validAvbDecl = verMatch.Success &&
                                            paramsMap.TryGetValue("androidboot.vbmeta.hash_alg", out alg) &&
                                            paramsMap.TryGetValue("androidboot.vbmeta.digest", out dig) &&
                                            dig is not null && dig.Length == 64;

                        list.Add(new SecurityEvidenceRecord(
                            "avb.vbmeta_params",
                            "File:VerifiedBootParams.textproto",
                            SecurityEvidenceType.VerifiedBootMetadata,
                            validAvbDecl
                                ? $"AVB_v{verMatch.Groups["v"].Value}:alg={alg}:digest={dig![..12]}..."
                                : "AVB_MetadataMalformed",
                            EvidenceVerificationMethod.DeclaredMetadataParse,
                            now,
                            MetricAvailability.Available,
                            validAvbDecl ? EvidenceTrustLevel.SelfDeclaredMetadata : EvidenceTrustLevel.Untrusted,
                            EvidenceScope.StaticHost));
                    }
                    else
                    {
                        list.Add(new SecurityEvidenceRecord(
                            "avb.vbmeta_params",
                            "File:VerifiedBootParams.textproto",
                            SecurityEvidenceType.VerifiedBootMetadata,
                            "<missing>",
                            EvidenceVerificationMethod.DeclaredMetadataParse,
                            now,
                            MetricAvailability.Unavailable,
                            EvidenceTrustLevel.Unverified,
                            EvidenceScope.StaticHost));
                    }

                    // Independent build.prop security flags inspection
                    string bpPath = Path.Combine(dir, "build.prop");
                    if (File.Exists(bpPath) && new FileInfo(bpPath).Length <= MaxMetadataFileBytes)
                    {
                        var props = AndroidBuildPropParser.ParseKeyValueLines(File.ReadLines(bpPath));
                        props.TryGetValue("ro.build.type", out string? buildType);
                        props.TryGetValue("ro.secure", out string? roSecure);
                        props.TryGetValue("ro.debuggable", out string? roDebuggable);
                        list.Add(new SecurityEvidenceRecord(
                            "buildprop.security_flags",
                            "File:build.prop",
                            SecurityEvidenceType.BuildSecurityProperties,
                            $"type={buildType ?? "?"};ro.secure={roSecure ?? "?"};ro.debuggable={roDebuggable ?? "?"}",
                            EvidenceVerificationMethod.DeclaredMetadataParse,
                            now,
                            MetricAvailability.Available,
                            EvidenceTrustLevel.SelfDeclaredMetadata,
                            EvidenceScope.StaticHost));
                    }
                    break;
                }

                case SecurityNodeId.SelinuxPolicyAvailability:
                {
                    // SELinux policy inside official Android SDK emulator images is packed inside GPT system/vendor super image.
                    // Check for standalone sepolicy file if present; otherwise report Unknown (never assume policy is valid!).
                    string standaloneSepolicy = Path.Combine(dir, "sepolicy");
                    if (File.Exists(standaloneSepolicy) && new FileInfo(standaloneSepolicy).Length > 0)
                    {
                        list.Add(new SecurityEvidenceRecord(
                            "selinux.policy_artifact",
                            "File:sepolicy",
                            SecurityEvidenceType.SelinuxPolicyAvailability,
                            $"StandaloneSepolicyPresent({new FileInfo(standaloneSepolicy).Length}B)",
                            EvidenceVerificationMethod.BinaryHeaderInspection,
                            now,
                            MetricAvailability.Available,
                            EvidenceTrustLevel.HostInspectedArtifact,
                            EvidenceScope.StaticHost));
                    }
                    else
                    {
                        list.Add(new SecurityEvidenceRecord(
                            "selinux.policy_artifact",
                            "SystemImage:UnmountedSuperPartition",
                            SecurityEvidenceType.SelinuxPolicyAvailability,
                            "SealedInUnmountedImage",
                            EvidenceVerificationMethod.DirectoryProvenanceScan,
                            now,
                            MetricAvailability.Unknown,
                            EvidenceTrustLevel.Unverified,
                            EvidenceScope.StaticHost));
                    }
                    break;
                }

                case SecurityNodeId.PermissionIsolation:
                {
                    string targetBinder = string.IsNullOrWhiteSpace(opts.TargetBinderService)
                        ? "com.androidsynccontrol.qa.binder/.AuthorizedBinderService"
                        : opts.TargetBinderService;
                    bool binderAllowed = BinderIpcValidationService.IsAuthorizedTargetService(targetBinder, out string binderReason);
                    list.Add(new SecurityEvidenceRecord(
                        "perm.binder_isolation",
                        "BinderIpcValidationService.IsAuthorizedTargetService",
                        SecurityEvidenceType.PermissionIsolation,
                        binderAllowed ? $"Allowed:{targetBinder}" : $"Denied:{binderReason}",
                        EvidenceVerificationMethod.StaticContractValidation,
                        now,
                        MetricAvailability.Available,
                        binderAllowed ? EvidenceTrustLevel.HostInspectedArtifact : EvidenceTrustLevel.Untrusted,
                        EvidenceScope.StaticHost));

                    if (!string.IsNullOrWhiteSpace(opts.TargetStoragePath))
                    {
                        bool storageAllowed = GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary(
                            opts.TargetStoragePath, dir, _hostController?.DefaultStorageDirectory, opts.StorageWriteRequested, out _, out string storReason);
                        list.Add(new SecurityEvidenceRecord(
                            "perm.storage_isolation",
                            "GuestFilesystemCompatibilityService.ValidateStorageAccessBoundary",
                            SecurityEvidenceType.PermissionIsolation,
                            storageAllowed ? $"Allowed:{opts.TargetStoragePath}" : $"Denied:{storReason}",
                            EvidenceVerificationMethod.StaticContractValidation,
                            now,
                            MetricAvailability.Available,
                            storageAllowed ? EvidenceTrustLevel.HostInspectedArtifact : EvidenceTrustLevel.Untrusted,
                            EvidenceScope.StaticHost));
                    }
                    break;
                }

                case SecurityNodeId.SelinuxRuntimeEnforcement:
                {
                    // Live Android Guest is not running on host-side static pass -> strictly NotTested / Unavailable!
                    list.Add(new SecurityEvidenceRecord(
                        "selinux.runtime_getenforce",
                        "AndroidGuest:getenforce",
                        SecurityEvidenceType.SelinuxRuntimeEnforcement,
                        "<not_executed>",
                        EvidenceVerificationMethod.LiveGuestRuntimeProbe,
                        now,
                        MetricAvailability.Unavailable,
                        EvidenceTrustLevel.Unverified,
                        EvidenceScope.RuntimeGuest));
                    break;
                }
            }

            return list.AsReadOnly();
        }

        // ── Conflict Detection & Node Evaluation Core ─────────────────────────

        private static List<SecurityConflict> DetectConflicts(IReadOnlyList<SecurityEvidenceRecord> evidence)
        {
            var conflicts = new List<SecurityConflict>();

            var prov = evidence.FirstOrDefault(e => e.EvidenceType == SecurityEvidenceType.ImageProvenance && e.Availability == MetricAvailability.Available);
            var avb = evidence.FirstOrDefault(e => e.EvidenceType == SecurityEvidenceType.VerifiedBootMetadata && e.Availability == MetricAvailability.Available);
            var buildProp = evidence.FirstOrDefault(e => e.EvidenceType == SecurityEvidenceType.BuildSecurityProperties && e.Availability == MetricAvailability.Available);
            var hashMismatch = evidence.FirstOrDefault(e => e.EvidenceType == SecurityEvidenceType.ArtifactCryptographicHash && e.ObservedValue.Contains("Mismatch", StringComparison.OrdinalIgnoreCase));
            var selinuxStatic = evidence.FirstOrDefault(e => e.EvidenceType == SecurityEvidenceType.SelinuxPolicyAvailability && e.Availability == MetricAvailability.Available);
            var selinuxRuntime = evidence.FirstOrDefault(e => e.EvidenceType == SecurityEvidenceType.SelinuxRuntimeEnforcement && e.Availability == MetricAvailability.Available);

            // Conflict 1: Self-declared AVB metadata vs non-stock auxiliary files on disk (provenance discrepancy requiring cryptographic check — does NOT prove Verified Boot failed)
            if (avb is not null &&
                avb.ObservedValue.StartsWith("AVB_v", StringComparison.OrdinalIgnoreCase) &&
                prov is not null &&
                prov.ObservedValue.Contains("ModifiedOrUnknownProvenance", StringComparison.OrdinalIgnoreCase))
            {
                conflicts.Add(new SecurityConflict(
                    "CONFLICT_AVB_VS_PROVENANCE",
                    SecurityNodeId.KernelSecurityCapability,
                    avb.EvidenceId,
                    prov.EvidenceId,
                    $"Provenance discrepancy: self-declared AVB metadata ({avb.ObservedValue}) coexists with non-stock auxiliary files ({prov.ObservedValue}). Requires cryptographic verification; auxiliary files alone do not prove Verified Boot failed."));
            }

            // Conflict 2: build.prop declares hardened 'user' (ro.debuggable=0) while non-stock auxiliary files are present on disk
            if (buildProp is not null &&
                buildProp.ObservedValue.Contains("type=user;", StringComparison.OrdinalIgnoreCase) &&
                buildProp.ObservedValue.Contains("ro.debuggable=0", StringComparison.OrdinalIgnoreCase) &&
                prov is not null &&
                prov.ObservedValue.Contains("ModifiedOrUnknownProvenance", StringComparison.OrdinalIgnoreCase))
            {
                conflicts.Add(new SecurityConflict(
                    "CONFLICT_USER_BUILD_VS_MODIFIED_ARTIFACTS",
                    SecurityNodeId.KernelSecurityCapability,
                    buildProp.EvidenceId,
                    prov.EvidenceId,
                    $"Provenance discrepancy: build.prop declares user image ({buildProp.ObservedValue}) while non-stock auxiliary files exist ({prov.ObservedValue}); requires further cryptographic verification."));
            }

            // Conflict 3: AVB metadata present while cryptographic SHA-256 verification failed
            if (avb is not null && avb.ObservedValue.StartsWith("AVB_v", StringComparison.OrdinalIgnoreCase) && hashMismatch is not null)
            {
                conflicts.Add(new SecurityConflict(
                    "CONFLICT_AVB_VS_SHA256_MISMATCH",
                    SecurityNodeId.ArtifactIntegrity,
                    avb.EvidenceId,
                    hashMismatch.EvidenceId,
                    $"Declared AVB parameters ({avb.ObservedValue}) conflict with cryptographic SHA-256 verification failure ({hashMismatch.ObservedValue})."));
            }

            // Conflict 4: SELinux expected Enforcing while runtime reports Permissive/Disabled
            if (selinuxRuntime is not null &&
                (selinuxRuntime.ObservedValue.Contains("Permissive", StringComparison.OrdinalIgnoreCase) ||
                 selinuxRuntime.ObservedValue.Contains("Disabled", StringComparison.OrdinalIgnoreCase)))
            {
                if (selinuxStatic is not null || (buildProp is not null && buildProp.ObservedValue.Contains("ro.secure=1", StringComparison.OrdinalIgnoreCase)))
                {
                    conflicts.Add(new SecurityConflict(
                        "CONFLICT_SELINUX_RUNTIME_NON_ENFORCING",
                        SecurityNodeId.SelinuxRuntimeEnforcement,
                        selinuxStatic?.EvidenceId ?? buildProp!.EvidenceId,
                        selinuxRuntime.EvidenceId,
                        $"SELinux runtime enforcement is '{selinuxRuntime.ObservedValue}', conflicting with expected Enforcing security posture."));
                }
            }

            // Conflict 5: Contradictory duplicate observations for the same EvidenceType
            foreach (var grp in evidence.Where(e => e.Availability == MetricAvailability.Available).GroupBy(e => e.EvidenceType))
            {
                if (grp.Key is SecurityEvidenceType.ArtifactCryptographicHash or SecurityEvidenceType.PermissionIsolation)
                    continue;
                var distinctVals = grp.Select(e => e.ObservedValue).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (distinctVals.Count > 1)
                {
                    var items = grp.ToList();
                    conflicts.Add(new SecurityConflict(
                        $"CONFLICT_DUPLICATE_{grp.Key.ToString().ToUpperInvariant()}",
                        MapEvidenceToNode(grp.Key),
                        items[0].EvidenceId,
                        items[1].EvidenceId,
                        $"Conflicting observations for {grp.Key}: '{items[0].ObservedValue}' vs '{items[1].ObservedValue}'."));
                }
            }

            return conflicts;
        }

        private static SecurityNodeEvaluation EvaluateSingleNodeFromEvidence(
            SecurityNodeId nodeId,
            IReadOnlyList<SecurityNodeId> deps,
            IReadOnlyList<SecurityEvidenceRecord> allEvidence,
            IReadOnlyList<SecurityConflict> conflicts,
            bool isReused)
        {
            var nodeConflicts = conflicts.Where(c => c.AffectedNode == nodeId).ToList();
            var relevant = allEvidence.Where(e => MapEvidenceToNode(e.EvidenceType) == nodeId).ToList();
            var ids = relevant.Select(e => e.EvidenceId).ToArray();
            var maxTrust = relevant.Count > 0 ? relevant.Max(e => e.TrustLevel) : EvidenceTrustLevel.Unverified;

            if (relevant.Count == 0)
            {
                return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false,
                    $"No security evidence supplied for '{nodeId}'.");
            }

            if (relevant.Any(e => e.IsStale))
            {
                return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false,
                    $"Evidence for '{nodeId}' is stale (exceeded freshness window); cannot trust stale security state.");
            }

            if (nodeConflicts.Count > 0)
            {
                return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Conflicting, EvidenceTrustLevel.Untrusted, deps, ids, isReused, false,
                    nodeConflicts[0].Description);
            }

            switch (nodeId)
            {
                case SecurityNodeId.ImageProvenance:
                {
                    var p = relevant[0];
                    if (p.Availability != MetricAvailability.Available || p.ObservedValue.Contains("MissingDirectory", StringComparison.OrdinalIgnoreCase))
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Failed, EvidenceTrustLevel.Untrusted, deps, ids, isReused, false, $"Provenance evidence missing ({p.ObservedValue}).");
                    if (p.ObservedValue.Contains("ModifiedOrUnknownProvenance", StringComparison.OrdinalIgnoreCase))
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, $"Provenance anomaly requiring further verification: {p.ObservedValue} (non-stock auxiliary files alone do not prove Verified Boot failure).");
                    if (p.ObservedValue.Contains("UnverifiedImage", StringComparison.OrdinalIgnoreCase))
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, "Image provenance metadata incomplete (UnverifiedImage).");
                    return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Verified, p.TrustLevel, deps, ids, isReused, false, $"Clean official SDK provenance verified ({p.ObservedValue}).");
                }

                case SecurityNodeId.ArtifactIntegrity:
                {
                    if (relevant.Any(e => e.TrustLevel == EvidenceTrustLevel.Untrusted || e.ObservedValue.Contains("Mismatch", StringComparison.OrdinalIgnoreCase) || e.ObservedValue.Contains("Invalid", StringComparison.OrdinalIgnoreCase)))
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Failed, EvidenceTrustLevel.Untrusted, deps, ids, isReused, false, $"Artifact integrity failed: {string.Join("; ", relevant.Select(r => r.ObservedValue))}.");
                    if (relevant.All(e => e.Availability != MetricAvailability.Available))
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, "Artifact integrity evidence unavailable.");
                    bool hasCrypto = relevant.Any(e => e.TrustLevel == EvidenceTrustLevel.CryptographicallyVerified);
                    return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Verified, maxTrust, deps, ids, isReused, false,
                        hasCrypto ? "Artifact headers and cryptographic SHA-256 verified." : "Static artifact binary headers valid (cryptographic hash not requested).");
                }

                case SecurityNodeId.KernelSecurityCapability:
                {
                    var avb = relevant.FirstOrDefault(e => e.EvidenceType == SecurityEvidenceType.VerifiedBootMetadata);
                    if (avb is null || avb.Availability != MetricAvailability.Available)
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, "AVB VerifiedBootParams.textproto missing; Verified Boot configuration Unknown.");
                    if (avb.TrustLevel == EvidenceTrustLevel.Untrusted)
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Failed, EvidenceTrustLevel.Untrusted, deps, ids, isReused, false, $"Malformed AVB metadata ({avb.ObservedValue}).");
                    // Self-declared metadata MUST NEVER be equated with Verified! Only CryptographicallyVerified / LiveRuntimeVerified can reach Verified.
                    if (avb.TrustLevel < EvidenceTrustLevel.CryptographicallyVerified)
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, avb.TrustLevel, deps, ids, isReused, false,
                            $"AVB metadata declared ({avb.ObservedValue}; Trust={avb.TrustLevel}) — self-declared metadata is NOT equivalent to Verified; requires cryptographic or runtime bootloader verification.");
                    return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Verified, avb.TrustLevel, deps, ids, isReused, false,
                        $"AVB bootloader verification confirmed ({avb.ObservedValue}; Trust={avb.TrustLevel}).");
                }

                case SecurityNodeId.SelinuxPolicyAvailability:
                {
                    var pol = relevant[0];
                    if (pol.Availability == MetricAvailability.Available && pol.TrustLevel >= EvidenceTrustLevel.HostInspectedArtifact)
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Verified, pol.TrustLevel, deps, ids, isReused, false, $"SELinux policy artifact present ({pol.ObservedValue}).");
                    return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false,
                        $"SELinux policy not directly inspectable on host ({pol.ObservedValue}); requires mounted/booted Guest.");
                }

                case SecurityNodeId.PermissionIsolation:
                {
                    var denied = relevant.FirstOrDefault(e => e.TrustLevel == EvidenceTrustLevel.Untrusted || e.ObservedValue.StartsWith("Denied:", StringComparison.OrdinalIgnoreCase));
                    if (denied is not null)
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Blocked, EvidenceTrustLevel.Untrusted, deps, ids, isReused, false, denied.ObservedValue);
                    if (relevant.All(e => e.Availability == MetricAvailability.Available))
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Verified, maxTrust, deps, ids, isReused, false, "All evaluated QA targets comply with project-owned permission isolation.");
                    return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, "Permission isolation evidence incomplete.");
                }

                case SecurityNodeId.SelinuxRuntimeEnforcement:
                {
                    var rt = relevant[0];
                    if (rt.Scope != EvidenceScope.RuntimeGuest)
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.NotTested, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, "Static evidence cannot substitute for live Guest SELinux runtime enforcement.");
                    if (rt.Availability != MetricAvailability.Available)
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.NotTested, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, "Live Android Guest not running; SELinux runtime enforcement (getenforce) is NotTested.");
                    if (string.Equals(rt.ObservedValue, "Enforcing", StringComparison.OrdinalIgnoreCase) && rt.TrustLevel == EvidenceTrustLevel.LiveRuntimeVerified)
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Verified, EvidenceTrustLevel.LiveRuntimeVerified, deps, ids, isReused, false, "SELinux runtime enforcement verified as Enforcing in live Android Guest.");
                    if (rt.ObservedValue.Contains("Permissive", StringComparison.OrdinalIgnoreCase) || rt.ObservedValue.Contains("Disabled", StringComparison.OrdinalIgnoreCase))
                        return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Failed, EvidenceTrustLevel.Untrusted, deps, ids, isReused, false, $"SELinux runtime mode is non-enforcing ({rt.ObservedValue}).");
                    return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, $"Unrecognized SELinux runtime state '{rt.ObservedValue}'.");
                }

                default:
                    return new SecurityNodeEvaluation(nodeId, SecurityDecisionStatus.Unknown, EvidenceTrustLevel.Unverified, deps, ids, isReused, false, "Unknown node.");
            }
        }

        private static SecurityDecisionStatus AggregateFailClosed(
            IEnumerable<SecurityNodeEvaluation> nodes,
            IReadOnlyList<SecurityConflict> conflicts,
            bool requireRuntime)
        {
            var list = nodes.ToList();
            if (list.Any(n => n.Status == SecurityDecisionStatus.Blocked && !n.ShortCircuited)) return SecurityDecisionStatus.Blocked;
            if (conflicts.Count > 0 || list.Any(n => n.Status == SecurityDecisionStatus.Conflicting)) return SecurityDecisionStatus.Conflicting;
            if (list.Any(n => n.Status == SecurityDecisionStatus.Failed)) return SecurityDecisionStatus.Failed;
            if (list.Any(n => n.Status == SecurityDecisionStatus.Blocked)) return SecurityDecisionStatus.Blocked;
            if (list.Any(n => n.Status == SecurityDecisionStatus.Unknown)) return SecurityDecisionStatus.Unknown;
            if (requireRuntime && list.Any(n => n.Status == SecurityDecisionStatus.NotTested)) return SecurityDecisionStatus.NotTested;
            return list.All(n => n.Status == SecurityDecisionStatus.Verified) ? SecurityDecisionStatus.Verified : SecurityDecisionStatus.Unknown;
        }

        private static (SecurityNodeId? Node, string Reason) AttributeRootCause(
            SecurityDecisionStatus overall,
            Dictionary<SecurityNodeId, SecurityNodeEvaluation> nodes,
            IReadOnlyList<SecurityConflict> conflicts,
            IReadOnlyList<string> staleIds,
            IReadOnlyList<string> missingIds)
        {
            if (overall == SecurityDecisionStatus.Verified)
                return (null, "All mandatory static and live runtime security checks verified with fresh, non-conflicting evidence.");

            if (conflicts.Count > 0)
                return (conflicts[0].AffectedNode, $"Conflict [{conflicts[0].ConflictCode}]: {conflicts[0].Description}");

            // Prefer non-short-circuited root node first so attribution points to actual root cause rather than downstream symptom
            foreach (var status in new[] { SecurityDecisionStatus.Blocked, SecurityDecisionStatus.Failed, SecurityDecisionStatus.Conflicting, SecurityDecisionStatus.Unknown, SecurityDecisionStatus.NotTested })
            {
                var root = TopologicalOrder
                    .Select(id => nodes[id])
                    .FirstOrDefault(n => n.Status == status && !n.ShortCircuited);
                if (root is not null)
                {
                    string extra = staleIds.Count > 0 ? $" [Stale={string.Join(",", staleIds)}]" : string.Empty;
                    return (root.NodeId, $"{root.NodeId} ({root.Status}): {root.Explanation}{extra}");
                }
            }

            return (null, $"Overall security decision is {overall} (missing={missingIds.Count}, stale={staleIds.Count}).");
        }

        private static SecurityNodeId MapEvidenceToNode(SecurityEvidenceType type) => type switch
        {
            SecurityEvidenceType.ImageProvenance => SecurityNodeId.ImageProvenance,
            SecurityEvidenceType.ArtifactCryptographicHash => SecurityNodeId.ArtifactIntegrity,
            SecurityEvidenceType.VerifiedBootMetadata or SecurityEvidenceType.BuildSecurityProperties or SecurityEvidenceType.KernelSecurityCapability => SecurityNodeId.KernelSecurityCapability,
            SecurityEvidenceType.SelinuxPolicyAvailability => SecurityNodeId.SelinuxPolicyAvailability,
            SecurityEvidenceType.PermissionIsolation => SecurityNodeId.PermissionIsolation,
            SecurityEvidenceType.SelinuxRuntimeEnforcement => SecurityNodeId.SelinuxRuntimeEnforcement,
            _ => SecurityNodeId.KernelSecurityCapability,
        };

        private static IReadOnlyDictionary<SecurityNodeId, IReadOnlyList<SecurityNodeId>> BuildReverseGraph()
        {
            var rev = TopologicalOrder.ToDictionary(n => n, _ => new List<SecurityNodeId>());
            foreach (var (node, deps) in DependencyGraph)
            {
                foreach (var dep in deps)
                    rev[dep].Add(node);
            }
            return rev.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<SecurityNodeId>)kv.Value.AsReadOnly());
        }

        private static long SafeLastWriteTicks(string path)
            => File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;

        private static long SafeDirectoryEntrySignature(string dir)
        {
            if (!Directory.Exists(dir)) return 0;
            unchecked
            {
                long hash = 17;
                foreach (string f in Directory.EnumerateFiles(dir).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    hash = hash * 31 + StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFileName(f));
                }
                return hash;
            }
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
