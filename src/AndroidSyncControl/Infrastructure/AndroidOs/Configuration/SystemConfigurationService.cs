using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.DataClass;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Configuration
{
    /// <summary>
    /// L4.4 — Thin Canonical System Configuration Consistency Orchestrator.
    /// Reuses L1 AtomicConfigStore&lt;HostInfrastructureConfig&gt; (SSOT — zero second config store),
    /// owns generation-aware incremental validation cache (O(V_dirty + E_dirty)),
    /// detects mid-validation generation shifts, enforces validate-before-commit &amp; verified rollback,
    /// and adapts execution under host MemoryPressureLevel.
    /// </summary>
    public sealed class SystemConfigurationService : IDisposable
    {
        private sealed class CachedValidationState
        {
            public long Generation;
            public string ContextSignature = string.Empty;
            public readonly Dictionary<ConfigurationNodeId, string> NodeSignatures = new();
            public readonly Dictionary<ConfigurationNodeId, ConfigurationNodeEvaluation> Nodes = new();
            public readonly Dictionary<ConfigurationNodeId, IReadOnlyList<ConfigurationValidationFinding>> NodeFindings = new();
            public SystemConfigurationReport? LastCleanReport;
        }

        private readonly AtomicConfigStore<HostInfrastructureConfig> _configStore;
        private readonly HostInfrastructureController? _hostController;
        private readonly ConfigurationDependencyIndex _depIndex;
        private readonly Func<string, string?> _envReader;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly object _cacheLock = new();
        private readonly CachedValidationState _cache = new();

        private long _generation;
        private int _evaluationsExecuted;
        private int _cacheHits;
        private int _incrementalNodeReuses;
        private int _disposed;

        public long CurrentGeneration => Interlocked.Read(ref _generation);
        public int EvaluationsExecuted => Volatile.Read(ref _evaluationsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);
        public int IncrementalNodeReuses => Volatile.Read(ref _incrementalNodeReuses);

        public SystemConfigurationService(
            AtomicConfigStore<HostInfrastructureConfig> configStore,
            HostInfrastructureController? hostController = null,
            ConfigurationDependencyIndex? dependencyIndex = null,
            Func<string, string?>? envReaderOverride = null)
        {
            _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
            _hostController = hostController;
            _depIndex = dependencyIndex ?? ConfigurationDependencyIndex.Canonical;
            _envReader = envReaderOverride ?? Environment.GetEnvironmentVariable;
            _generation = Math.Max(1, _configStore.CurrentGeneration);
        }

        /// <summary>
        /// Explicitly advances configuration generation and invalidates cached snapshots atomically.
        /// </summary>
        public long NotifyConfigurationMutated()
        {
            long next = Interlocked.Increment(ref _generation);
            lock (_cacheLock)
                _cache.LastCleanReport = null;
            return next;
        }

        /// <summary>
        /// Validates configuration consistency with generation-aware caching and O(V_dirty + E_dirty)
        /// incremental dirty-node recomputation. Never mistakes valid metadata for live runtime readiness.
        /// </summary>
        public async Task<SystemConfigurationReport> ValidateConfigurationAsync(
            HostInfrastructureConfig? configOverride = null,
            SettingData? appSettings = null,
            IReadOnlyList<ConfigurationSettingInput>? explicitOverrides = null,
            ConfigurationEvaluationContext? context = null,
            bool forceRefresh = false,
            bool isBackgroundOperation = false,
            Action? onMidEvaluationHookForTesting = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var hostSnap = context?.HostSnapshot ?? _hostController?.GetStatusSnapshot();
            var pressure = hostSnap?.LastResourceAdmission?.MemoryPressure ?? MemoryPressureLevel.Normal;
            var effectiveCtx = context ?? new ConfigurationEvaluationContext(HostSnapshot: hostSnap);

            // Adaptive low-resource deferral for background scans under High/Critical pressure
            if (isBackgroundOperation && pressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical)
            {
                lock (_cacheLock)
                {
                    if (_cache.LastCleanReport is not null && _cache.Generation == CurrentGeneration)
                        return _cache.LastCleanReport with { HostPressureLevel = pressure, BackgroundWorkDeferred = true };
                }
            }

            if (!_depIndex.IsAcyclic)
            {
                var cycFinding = new ConfigurationValidationFinding(
                    "L4_CFG_DEPENDENCY_CYCLE",
                    _depIndex.CycleNodes[0],
                    ConfigurationDomain.HostResourcePolicy,
                    ConfigurationValidationStatus.Invalid,
                    $"Configuration validation dependency cycle detected involving: {string.Join(", ", _depIndex.CycleNodes)}.");
                return BuildImmediateErrorReport(CurrentGeneration, pressure, cycFinding);
            }

            var hostCfg = configOverride ?? _hostController?.Config ?? new HostInfrastructureConfig();
            string ctxSig = BuildContextSignature(effectiveCtx, explicitOverrides);
            long observedGen = CurrentGeneration;

            // Fast lock-free O(1) cache hit when generation AND context signature match (zero re-parsing!)
            if (!forceRefresh && explicitOverrides is null && configOverride is null)
            {
                lock (_cacheLock)
                {
                    if (_cache.LastCleanReport is not null &&
                        _cache.Generation == observedGen &&
                        string.Equals(_cache.ContextSignature, ctxSig, StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _cacheHits);
                        return _cache.LastCleanReport;
                    }
                }
            }

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                observedGen = CurrentGeneration;
                if (!forceRefresh && explicitOverrides is null && configOverride is null)
                {
                    lock (_cacheLock)
                    {
                        if (_cache.LastCleanReport is not null &&
                            _cache.Generation == observedGen &&
                            string.Equals(_cache.ContextSignature, ctxSig, StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref _cacheHits);
                            return _cache.LastCleanReport;
                        }
                    }
                }

                var sw = Stopwatch.StartNew();
                Interlocked.Increment(ref _evaluationsExecuted);

                var inputs = EffectiveConfigurationResolver.BuildCanonicalInputs(hostCfg, appSettings, _envReader, explicitOverrides);
                var effective = EffectiveConfigurationResolver.Resolve(observedGen, inputs);
                var schemaFindings = ConfigurationSchemaValidator.ValidateSchema(effective, explicitOverrides is null ? hostCfg : null);

                onMidEvaluationHookForTesting?.Invoke();
                ct.ThrowIfCancellationRequested();

                var currentNodeSigs = BuildNodeSignatures(effective, effectiveCtx);
                HashSet<ConfigurationNodeId> dirtyNodes;
                lock (_cacheLock)
                {
                    dirtyNodes = _depIndex.ComputeDirtyNodes(_cache.NodeSignatures, currentNodeSigs, forceRefresh);
                }

                var evalNodes = new ConfigurationNodeEvaluation[_depIndex.TopologicalOrder.Count];
                var recomputed = new List<ConfigurationNodeId>(_depIndex.TopologicalOrder.Count);
                var reused = new List<ConfigurationNodeId>(_depIndex.TopologicalOrder.Count);
                var allFindings = new List<ConfigurationValidationFinding>(schemaFindings.Count + effective.ResolutionConflicts.Count);

                for (int i = 0; i < _depIndex.TopologicalOrder.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var nodeId = _depIndex.TopologicalOrder[i];
                    var deps = _depIndex.ForwardDependencies[nodeId];

                    if (!dirtyNodes.Contains(nodeId))
                    {
                        ConfigurationNodeEvaluation? cachedNode = null;
                        IReadOnlyList<ConfigurationValidationFinding>? cachedFindings = null;
                        lock (_cacheLock)
                        {
                            _cache.Nodes.TryGetValue(nodeId, out cachedNode);
                            _cache.NodeFindings.TryGetValue(nodeId, out cachedFindings);
                        }
                        if (cachedNode is not null)
                        {
                            evalNodes[i] = cachedNode with { ReusedFromCache = true };
                            if (cachedFindings is not null) allFindings.AddRange(cachedFindings);
                            reused.Add(nodeId);
                            Interlocked.Increment(ref _incrementalNodeReuses);
                            continue;
                        }
                    }

                    recomputed.Add(nodeId);
                    var (nodeEval, nodeFindings) = ConfigurationConsistencyEvaluator.EvaluateNode(
                        nodeId, deps, effective, schemaFindings, effectiveCtx);
                    evalNodes[i] = nodeEval;
                    allFindings.AddRange(nodeFindings);

                    lock (_cacheLock)
                    {
                        _cache.NodeSignatures[nodeId] = currentNodeSigs[nodeId];
                        _cache.Nodes[nodeId] = nodeEval;
                        _cache.NodeFindings[nodeId] = nodeFindings;
                    }
                }

                var overallStatic = ConfigurationConsistencyEvaluator.AggregateStaticStatus(evalNodes);
                var runtimeStatus = DetermineRuntimeVerificationStatus(effectiveCtx);
                bool genChanged = CurrentGeneration != observedGen;

                sw.Stop();
                var report = new SystemConfigurationReport(
                    ConfigurationGeneration: observedGen,
                    OverallStaticStatus: overallStatic,
                    RuntimeVerificationStatus: runtimeStatus,
                    EffectiveConfig: effective,
                    NodeEvaluations: evalNodes,
                    RecomputedNodes: recomputed.AsReadOnly(),
                    ReusedNodes: reused.AsReadOnly(),
                    Findings: allFindings.AsReadOnly(),
                    HostPressureLevel: pressure,
                    BackgroundWorkDeferred: false,
                    GenerationChangedDuringEvaluation: genChanged,
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    VerificationDurationMs: sw.ElapsedMilliseconds);

                // Atomic publication guard: NEVER publish a stale report if generation mutated mid-validation!
                if (!genChanged && explicitOverrides is null && configOverride is null)
                {
                    lock (_cacheLock)
                    {
                        _cache.Generation = observedGen;
                        _cache.ContextSignature = ctxSig;
                        _cache.LastCleanReport = report with
                        {
                            RecomputedNodes = Array.Empty<ConfigurationNodeId>(),
                            ReusedNodes = _depIndex.TopologicalOrder,
                            NodeEvaluations = CloneAsReused(evalNodes),
                        };
                    }
                }

                _hostController?.Diagnostics.TryRecord(
                    overallStatic is ConfigurationValidationStatus.Invalid or ConfigurationValidationStatus.Unsupported
                        ? DiagnosticSeverity.Error
                        : overallStatic == ConfigurationValidationStatus.Conflicting ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info,
                    "SystemConfiguration",
                    "ValidateConfiguration",
                    $"Gen={observedGen}, Static={overallStatic}, Runtime={runtimeStatus}, Recomputed={recomputed.Count}, Reused={reused.Count}.",
                    durationMs: report.VerificationDurationMs,
                    errorCategory: "Configuration");

                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        /// <summary>
        /// Validate-before-commit transaction reusing canonical AtomicConfigStore.
        /// Rejects invalid/unsupported configurations BEFORE touching disk; commits atomically with .bak preservation.
        /// </summary>
        public async Task<ConfigurationCommitResult> TryCommitConfigurationAsync(
            HostInfrastructureConfig candidate,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ArgumentNullException.ThrowIfNull(candidate);
            ct.ThrowIfCancellationRequested();

            var validation = await ValidateConfigurationAsync(configOverride: candidate, forceRefresh: true, ct: ct).ConfigureAwait(false);
            if (validation.OverallStaticStatus is ConfigurationValidationStatus.Invalid
                or ConfigurationValidationStatus.Unsupported
                or ConfigurationValidationStatus.Conflicting)
            {
                return new ConfigurationCommitResult(
                    Committed: false,
                    NewGeneration: CurrentGeneration,
                    ValidationStatus: validation.OverallStaticStatus,
                    Message: $"Commit rejected before disk write ({validation.OverallStaticStatus}): {validation.Findings[0].Message}",
                    Findings: validation.Findings);
            }

            _configStore.Save(candidate);
            long newGen = NotifyConfigurationMutated();
            return new ConfigurationCommitResult(
                Committed: true,
                NewGeneration: newGen,
                ValidationStatus: validation.OverallStaticStatus,
                Message: $"Configuration committed atomically at generation {newGen}.",
                Findings: validation.Findings);
        }

        public ConfigLoadResult<HostInfrastructureConfig> LoadAndRecoverFromStore()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var res = _configStore.LoadWithRecovery();
            if (res.Value is not null)
                NotifyConfigurationMutated();
            return res;
        }

        public bool TryRollbackToVerifiedBackup()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            bool ok = _configStore.TryRollback();
            if (ok) NotifyConfigurationMutated();
            return ok;
        }

        private static ConfigurationValidationStatus DetermineRuntimeVerificationStatus(ConfigurationEvaluationContext ctx)
        {
            if (ctx.HostSnapshot?.LastResourceAdmission?.Admission == AdmissionDecision.Rejected ||
                ctx.HostSnapshot?.LastStorageAdmission is { Decision: not Host.Storage.StorageAdmissionDecision.Approved })
                return ConfigurationValidationStatus.RuntimeBlocked;

            if (ctx.HostSnapshot is null)
                return ConfigurationValidationStatus.Unknown;

            return ConfigurationValidationStatus.NotTested;
        }

        private Dictionary<ConfigurationNodeId, string> BuildNodeSignatures(
            EffectiveConfigurationSnapshot effective,
            ConfigurationEvaluationContext ctx)
        {
            var builders = new Dictionary<ConfigurationNodeId, StringBuilder>(_depIndex.TopologicalOrder.Count);
            for (int i = 0; i < _depIndex.TopologicalOrder.Count; i++)
                builders[_depIndex.TopologicalOrder[i]] = new StringBuilder(64);

            foreach (var kv in effective.ResolvedSettings)
            {
                var node = ConfigurationDependencyIndex.MapKeyToNode(kv.Key);
                if (builders.TryGetValue(node, out var sb))
                    sb.Append(kv.Key).Append('=').Append(kv.Value.TypedValue).Append('|').Append(kv.Value.HasConflict).Append(';');
            }

            // Include runtime context signals on their owning nodes
            if (ctx.HostSnapshot?.LastResourceAdmission is { } adm)
                builders[ConfigurationNodeId.RamBudget].Append("adm=").Append(adm.Admission).Append(':').Append(adm.MemoryPressure);
            if (ctx.HostSnapshot?.LastStorageAdmission is { } stor)
                builders[ConfigurationNodeId.StorageQuota].Append("stor=").Append(stor.Decision);
            if (ctx.SystemImageReport is { } img)
            {
                builders[ConfigurationNodeId.SystemImageReference].Append("img=").Append(img.OverallStaticStatus).Append(':').Append(img.ImageProvenance);
                builders[ConfigurationNodeId.ApiCompatibility].Append("api=").Append(img.OsMetadata.SdkApiLevel);
            }

            var sigs = new Dictionary<ConfigurationNodeId, string>(builders.Count);
            foreach (var kv in builders)
                sigs[kv.Key] = kv.Value.ToString();
            return sigs;
        }

        private static string BuildContextSignature(ConfigurationEvaluationContext ctx, IReadOnlyList<ConfigurationSettingInput>? overrides)
            => $"{ctx.HostSnapshot?.LastResourceAdmission?.Admission}|{ctx.HostSnapshot?.LastStorageAdmission?.Decision}|{ctx.SystemImageReport?.OverallStaticStatus}|{overrides?.Count ?? 0}";

        private static ConfigurationNodeEvaluation[] CloneAsReused(ConfigurationNodeEvaluation[] src)
        {
            var copy = new ConfigurationNodeEvaluation[src.Length];
            for (int i = 0; i < src.Length; i++) copy[i] = src[i] with { ReusedFromCache = true };
            return copy;
        }

        private SystemConfigurationReport BuildImmediateErrorReport(long gen, MemoryPressureLevel pressure, ConfigurationValidationFinding finding)
            => new(gen, finding.Status, ConfigurationValidationStatus.NotTested,
                new EffectiveConfigurationSnapshot(gen, 0, new Dictionary<string, ResolvedConfigurationValue>(), Array.Empty<ConfigurationValidationFinding>(), DateTimeOffset.UtcNow),
                Array.Empty<ConfigurationNodeEvaluation>(), Array.Empty<ConfigurationNodeId>(), Array.Empty<ConfigurationNodeId>(),
                new[] { finding }, pressure, false, false, DateTimeOffset.UtcNow, 0);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
            lock (_cacheLock) { _cache.Nodes.Clear(); _cache.NodeSignatures.Clear(); _cache.NodeFindings.Clear(); _cache.LastCleanReport = null; }
        }
    }
}
