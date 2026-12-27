using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.Kernel
{
    public enum GuestMemoryErrorCategory
    {
        None = 0,
        HostInsufficientMemory = 1,
        InvalidGuestMemoryConfiguration = 2,
        GuestMemoryTelemetryUnavailable = 3,
        ApplicationAllocationFailure = 4,
        RuntimeResourcePressure = 5,
        UnexpectedProcessTermination = 6,
        ConfirmedOutOfMemory = 7,
        IncorrectMetricUnitOrScope = 8,
    }

    public sealed record ProcessTerminationClassification(
        GuestMemoryErrorCategory Category,
        bool IsConfirmedOom,
        int? ExitCode,
        string Evidence,
        string RecommendedAction);

    /// <summary>
    /// Strict 9-bucket Host–Guest Memory Accounting Model.
    /// Every bucket carries Source, Unit, Timestamp, Availability, and TelemetryScope so Host RAM,
    /// Configured Guest RAM, Virtualization Overhead, and Live Guest/App heaps are never conflated.
    /// </summary>
    public sealed record HostGuestMemoryAccountingSnapshot(
        ScopedMemoryMetric HostTotalPhysicalRam,
        ScopedMemoryMetric HostAvailablePhysicalRam,
        ScopedMemoryMetric HostCommittedMemory,
        ScopedMemoryMetric VirtualizationOverhead,
        ScopedMemoryMetric ConfiguredGuestRam,
        ScopedMemoryMetric ActualGuestAvailableMemory,
        ScopedMemoryMetric GuestCachedMemory,
        ScopedMemoryMetric ApplicationManagedHeap,
        ScopedMemoryMetric ApplicationNativeHeap,
        bool LiveGuestTelemetryAvailable,
        DateTimeOffset CapturedAtUtc)
    {
        public IReadOnlyList<ScopedMemoryMetric> AllMetrics => new[]
        {
            HostTotalPhysicalRam,
            HostAvailablePhysicalRam,
            HostCommittedMemory,
            VirtualizationOverhead,
            ConfiguredGuestRam,
            ActualGuestAvailableMemory,
            GuestCachedMemory,
            ApplicationManagedHeap,
            ApplicationNativeHeap,
        };
    }

    public sealed record MemoryPressureBreakdown(
        MemoryPressureLevel HostMemoryPressure,
        AdmissionDecision HostAdmissionDecision,
        MemoryPressureLevel GuestMemoryPressure,
        MemoryPressureLevel ApplicationMemoryPressure,
        bool RuntimeDegradationActive,
        string Rationale);

    public sealed record KernelMemoryCapabilityReport(
        DeviceCapabilityState KernelMemoryManagementState,
        DeviceCapabilityState PageCacheAccountingState,
        DeviceCapabilityState MemoryReclamationState,
        DeviceCapabilityState LmkdRuntimeState,
        string Evidence);

    public sealed record MemoryFixtureValidationResult(
        bool IsValid,
        string? PackageName,
        bool EnforcesBoundedCaps,
        bool ImplementsTrimMemoryCallback,
        bool ImplementsLifecycleCleanup,
        long DeclaredManagedCapBytes,
        long DeclaredNativeCapBytes,
        string Evidence,
        IReadOnlyList<string> Errors);

    public sealed record GuestMemoryCompatibilityReport(
        string? TargetAvdName,
        string? SystemImagePath,
        KernelVerificationStatus OverallStaticStatus,
        DeviceCapabilityState RuntimeVerificationState,
        HostGuestMemoryAccountingSnapshot Accounting,
        MemoryPressureBreakdown Pressure,
        KernelMemoryCapabilityReport KernelMemoryCapability,
        MemoryFixtureValidationResult? FixtureValidation,
        GuestMemoryErrorCategory PrimaryErrorCategory,
        bool LowMemoryBackpressureActive,
        bool BackgroundWorkDeferred,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);

    /// <summary>
    /// L3.4 — Guest Memory &amp; Resource Engineering Validation Service.
    /// Reuses L1 HostHardwareDiscovery, AdaptiveResourceScheduler, HostMetricsRingBuffer, L2 AvdConfigurationService,
    /// and L3.1 KernelImageVerificationService (SSOT — never creates a duplicate Memory Manager or background worker).
    /// Enforces strict separation between Windows Host physical/committed RAM, Configured Guest RAM limits,
    /// and unmeasured live Android Guest/Application memory telemetry.
    /// </summary>
    public sealed class GuestMemoryValidationService : IDisposable
    {
        public const string AuthorizedMemoryFixturePackagePrefix = "com.androidsynccontrol.qa.";
        public const long MaxSafeFixtureAllocationCapBytes = 32L * 1024 * 1024; // 32 MB hard safety ceiling for QA fixtures
        private const int MaxCacheEntries = 64;
        private const long MaxFixtureSourceBytes = 64 * 1024;

        private static readonly Regex JavaPackageRegex = new(@"^\s*package\s+(?<pkg>[a-zA-Z0-9_.]+)\s*;", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex ManagedCapRegex = new(@"MAX_MANAGED_ALLOCATION_BYTES\s*=\s*(?<val>[0-9_*\s]+);", RegexOptions.Compiled);
        private static readonly Regex NativeCapRegex = new(@"MAX_NATIVE_ALLOCATION_BYTES\s*=\s*(?<val>[0-9_*\s]+);", RegexOptions.Compiled);

        private readonly HostInfrastructureController _hostController;
        private readonly AvdConfigurationService _avdConfiguration;
        private readonly KernelImageVerificationService _kernelVerifier;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private readonly ConcurrentDictionary<string, (string VersionKey, GuestMemoryCompatibilityReport Report)> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        private int _evaluationsExecuted;
        private int _cacheHits;
        private int _disposed;

        public int EvaluationsExecuted => Volatile.Read(ref _evaluationsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);

        public GuestMemoryValidationService(
            HostInfrastructureController hostController,
            AvdConfigurationService avdConfiguration,
            KernelImageVerificationService kernelVerifier)
        {
            _hostController = hostController ?? throw new ArgumentNullException(nameof(hostController));
            _avdConfiguration = avdConfiguration ?? throw new ArgumentNullException(nameof(avdConfiguration));
            _kernelVerifier = kernelVerifier ?? throw new ArgumentNullException(nameof(kernelVerifier));
        }

        public void InvalidateCache() => _cache.Clear();

        /// <summary>
        /// Validates unit and scope consistency before any memory arithmetic or reporting.
        /// Rejects mismatched units (e.g., Percent/MB where Bytes required) and cross-scope summation
        /// (e.g., adding Host physical RAM with Configured Guest RAM).
        /// </summary>
        public static bool ValidateMetricUnitAndScopeConsistency(
            ScopedMemoryMetric metric,
            MemoryMetricUnit expectedUnit,
            TelemetryScope expectedScope,
            out string? error)
        {
            ArgumentNullException.ThrowIfNull(metric);

            if (metric.Unit != expectedUnit)
            {
                error = $"Metric '{metric.Name}' has unit '{metric.Unit}' but expected '{expectedUnit}'.";
                return false;
            }
            if (metric.Scope != expectedScope)
            {
                error = $"Metric '{metric.Name}' has scope '{metric.Scope}' but expected '{expectedScope}' (Host/Guest separation violated).";
                return false;
            }
            if (metric.Availability == MetricAvailability.Available && (!metric.Value.HasValue || metric.Value.Value < 0))
            {
                error = $"Metric '{metric.Name}' marked Available but carries invalid value '{metric.Value?.ToString() ?? "null"}'.";
                return false;
            }
            if (metric.Availability != MetricAvailability.Available && metric.Value.HasValue)
            {
                error = $"Metric '{metric.Name}' is {metric.Availability} and must not carry a fabricated numeric value ({metric.Value.Value}).";
                return false;
            }
            if (string.IsNullOrWhiteSpace(metric.Source))
            {
                error = $"Metric '{metric.Name}' is missing its telemetry source.";
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Classifies process termination strictly from observable evidence.
        /// Never assumes every termination or non-zero exit code is an Out-Of-Memory (OOM) kill.
        /// </summary>
        public static ProcessTerminationClassification ClassifyProcessTermination(
            int? exitCode,
            string? kernelOrLogcatEvidence,
            bool lowMemorySignalObserved = false)
        {
            string ev = kernelOrLogcatEvidence ?? string.Empty;
            bool hasExplicitJavaOom = ev.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase);
            bool hasKernelOomEvidence =
                ev.Contains("lowmemorykiller", StringComparison.OrdinalIgnoreCase) ||
                ev.Contains("lmkd", StringComparison.OrdinalIgnoreCase) ||
                ev.Contains("oom-killer", StringComparison.OrdinalIgnoreCase) ||
                ev.Contains("oom_score_adj", StringComparison.OrdinalIgnoreCase) ||
                ev.Contains("Killed process", StringComparison.OrdinalIgnoreCase);

            if (hasExplicitJavaOom)
            {
                return new ProcessTerminationClassification(
                    GuestMemoryErrorCategory.ApplicationAllocationFailure,
                    IsConfirmedOom: true,
                    ExitCode: exitCode,
                    Evidence: $"Observed managed/native allocation failure: {Truncate(ev, 160)}",
                    RecommendedAction: "Reduce bounded test allocation size or inspect ART/native heap release path.");
            }

            if (hasKernelOomEvidence)
            {
                return new ProcessTerminationClassification(
                    GuestMemoryErrorCategory.ConfirmedOutOfMemory,
                    IsConfirmedOom: true,
                    ExitCode: exitCode,
                    Evidence: $"Confirmed kernel/LMKD OOM termination evidence: {Truncate(ev, 160)}",
                    RecommendedAction: "Verify guest RAM budget and ensure test workload stops on ComponentCallbacks2.onTrimMemory.");
            }

            if (exitCode == 137 && lowMemorySignalObserved)
            {
                return new ProcessTerminationClassification(
                    GuestMemoryErrorCategory.ConfirmedOutOfMemory,
                    IsConfirmedOom: true,
                    ExitCode: exitCode,
                    Evidence: "Process exited with SIGKILL (137) corroborated by active low-memory pressure signal.",
                    RecommendedAction: "Collect Guest logcat/dmesg lmkd records and reduce concurrent workload footprint.");
            }

            return new ProcessTerminationClassification(
                GuestMemoryErrorCategory.UnexpectedProcessTermination,
                IsConfirmedOom: false,
                ExitCode: exitCode,
                Evidence: string.IsNullOrWhiteSpace(ev)
                    ? $"Process terminated unexpectedly (exitCode={exitCode?.ToString() ?? "unknown"}) without OOM/LMKD evidence."
                    : $"Process terminated (exitCode={exitCode?.ToString() ?? "unknown"}) without OOM evidence: {Truncate(ev, 160)}",
                RecommendedAction: "Inspect crash logs/exit code; do not misclassify non-OOM termination as OOM.");
        }

        /// <summary>
        /// Read-only bounded validation of the project-owned Android memory QA fixture source.
        /// Verifies authorized package namespace, bounded managed/native caps (<= 32 MB),
        /// ComponentCallbacks2 trim-memory stop handler, and lifecycle cleanup.
        /// </summary>
        public static MemoryFixtureValidationResult ValidateMemoryFixtureSource(string fixtureJavaPath)
        {
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(fixtureJavaPath) ||
                fixtureJavaPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                !File.Exists(fixtureJavaPath))
            {
                return new MemoryFixtureValidationResult(
                    false, null, false, false, false, 0, 0,
                    $"Memory QA fixture source not found: '{fixtureJavaPath}'.",
                    new[] { "Memory QA fixture source file is missing." });
            }

            var fi = new FileInfo(fixtureJavaPath);
            if (fi.Length == 0 || fi.Length > MaxFixtureSourceBytes)
            {
                return new MemoryFixtureValidationResult(
                    false, null, false, false, false, 0, 0,
                    $"Fixture file size ({fi.Length} B) out of safe bounds (1..{MaxFixtureSourceBytes} B).",
                    new[] { "Fixture source file is empty or exceeds size limit." });
            }

            string content = File.ReadAllText(fixtureJavaPath);
            var pkgMatch = JavaPackageRegex.Match(content);
            string? pkg = pkgMatch.Success ? pkgMatch.Groups["pkg"].Value : null;
            bool authorizedNs = !string.IsNullOrWhiteSpace(pkg) &&
                                pkg.StartsWith(AuthorizedMemoryFixturePackagePrefix, StringComparison.Ordinal);
            if (!authorizedNs)
                errors.Add($"Fixture package '{pkg ?? "(none)"}' must reside under '{AuthorizedMemoryFixturePackagePrefix}'.");

            long managedCap = TryEvalSimpleProductBytes(ManagedCapRegex.Match(content));
            long nativeCap = TryEvalSimpleProductBytes(NativeCapRegex.Match(content));
            bool boundedCaps = managedCap is > 0 and <= MaxSafeFixtureAllocationCapBytes &&
                               nativeCap is > 0 and <= MaxSafeFixtureAllocationCapBytes;
            if (!boundedCaps)
                errors.Add($"Fixture allocation caps (managed={managedCap} B, native={nativeCap} B) must be > 0 and <= {MaxSafeFixtureAllocationCapBytes} B.");

            bool hasTrim = content.Contains("onTrimMemory", StringComparison.Ordinal) &&
                           content.Contains("onLowMemory", StringComparison.Ordinal);
            if (!hasTrim)
                errors.Add("Fixture must handle onTrimMemory and onLowMemory for safe emergency stop.");

            bool hasCleanup = content.Contains("releaseAll", StringComparison.Ordinal) &&
                              content.Contains("onDestroy", StringComparison.Ordinal);
            if (!hasCleanup)
                errors.Add("Fixture must implement explicit releaseAll() and lifecycle onDestroy() cleanup.");

            bool valid = errors.Count == 0;
            return new MemoryFixtureValidationResult(
                IsValid: valid,
                PackageName: pkg,
                EnforcesBoundedCaps: boundedCaps,
                ImplementsTrimMemoryCallback: hasTrim,
                ImplementsLifecycleCleanup: hasCleanup,
                DeclaredManagedCapBytes: managedCap,
                DeclaredNativeCapBytes: nativeCap,
                Evidence: valid
                    ? $"Validated bounded memory fixture '{pkg}' (managed cap {managedCap / (1024 * 1024)} MB, native cap {nativeCap / (1024 * 1024)} MB)."
                    : $"Memory fixture validation failed: {string.Join("; ", errors)}",
                Errors: errors.AsReadOnly());
        }

        /// <summary>
        /// Evaluates Host–Guest memory accounting, AVD guest memory configuration validity,
        /// kernel memory metadata compatibility, and memory pressure separation.
        /// Never uses Host RAM figures to fabricate Android Guest telemetry and never lowers safety admission thresholds.
        /// </summary>
        public async Task<GuestMemoryCompatibilityReport> EvaluateAsync(
            string? targetAvdRootIniPath = null,
            string? systemImageDirOverride = null,
            string? memoryFixtureJavaPath = null,
            bool requireFreshHostMemory = false,
            bool isBackgroundOperation = false,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var sw = Stopwatch.StartNew();
            var hostSnap = _hostController.GetStatusSnapshot();
            bool lowMemory = IsHostUnderMemoryPressure(hostSnap);

            if (isBackgroundOperation &&
                lowMemory &&
                _hostController.Config.StoragePolicy.DeferBackgroundStorageOnHighMemoryPressure)
            {
                sw.Stop();
                var now = DateTimeOffset.UtcNow;
                var deferredAccounting = BuildAccountingSnapshot(hostSnap.Hardware, hostSnap.LastResourceAdmission, configuredGuestRamMb: null, now);
                return new GuestMemoryCompatibilityReport(
                    TargetAvdName: null,
                    SystemImagePath: systemImageDirOverride,
                    OverallStaticStatus: KernelVerificationStatus.NotTested,
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    Accounting: deferredAccounting,
                    Pressure: new MemoryPressureBreakdown(
                        HostMemoryPressure: hostSnap.LastResourceAdmission?.MemoryPressure ?? MemoryPressureLevel.Unknown,
                        HostAdmissionDecision: hostSnap.LastResourceAdmission?.Admission ?? AdmissionDecision.Rejected,
                        GuestMemoryPressure: MemoryPressureLevel.Unknown,
                        ApplicationMemoryPressure: MemoryPressureLevel.Unknown,
                        RuntimeDegradationActive: true,
                        Rationale: "Background guest memory validation deferred due to high host memory pressure."),
                    KernelMemoryCapability: new KernelMemoryCapabilityReport(
                        DeviceCapabilityState.NotTested, DeviceCapabilityState.NotTested, DeviceCapabilityState.NotTested, DeviceCapabilityState.NotTested,
                        "Deferred under host memory backpressure."),
                    FixtureValidation: null,
                    PrimaryErrorCategory: GuestMemoryErrorCategory.RuntimeResourcePressure,
                    LowMemoryBackpressureActive: true,
                    BackgroundWorkDeferred: true,
                    Warnings: new[] { "Background Guest memory validation deferred due to high host memory pressure." },
                    Errors: Array.Empty<string>(),
                    VerifiedAtUtc: now,
                    VerificationDurationMs: sw.ElapsedMilliseconds);
            }

            string cacheKey = $"{targetAvdRootIniPath ?? "__HOST__"}|{systemImageDirOverride ?? ""}|{memoryFixtureJavaPath ?? ""}";
            if (!forceRefresh && !requireFreshHostMemory && _cache.TryGetValue(cacheKey, out var fastCached))
            {
                string fastVer = BuildVersionKey(hostSnap, targetAvdRootIniPath, memoryFixtureJavaPath);
                if (string.Equals(fastCached.VersionKey, fastVer, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return fastCached.Report;
                }
            }

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                hostSnap = _hostController.GetStatusSnapshot();
                string versionKey = BuildVersionKey(hostSnap, targetAvdRootIniPath, memoryFixtureJavaPath);
                if (!forceRefresh && !requireFreshHostMemory &&
                    _cache.TryGetValue(cacheKey, out var cached) &&
                    string.Equals(cached.VersionKey, versionKey, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return cached.Report;
                }

                Interlocked.Increment(ref _evaluationsExecuted);
                var report = await ExecuteEvaluationCoreAsync(
                    targetAvdRootIniPath,
                    systemImageDirOverride,
                    memoryFixtureJavaPath,
                    requireFreshHostMemory,
                    forceRefresh,
                    ct).ConfigureAwait(false);

                if (_cache.Count >= MaxCacheEntries)
                    _cache.Clear();
                _cache[cacheKey] = (BuildVersionKey(_hostController.GetStatusSnapshot(), targetAvdRootIniPath, memoryFixtureJavaPath), report);
                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        private async Task<GuestMemoryCompatibilityReport> ExecuteEvaluationCoreAsync(
            string? targetAvdRootIniPath,
            string? systemImageDirOverride,
            string? memoryFixtureJavaPath,
            bool requireFreshHostMemory,
            bool forceRefresh,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            var errors = new List<string>();

            // 1. Optional AVD configuration inspection (configured guest RAM)
            AvdValidationReport? avdReport = null;
            int? configuredGuestRamMb = null;
            string? resolvedSysImg = systemImageDirOverride;

            if (!string.IsNullOrWhiteSpace(targetAvdRootIniPath))
            {
                avdReport = await _avdConfiguration.ValidateAvdIniPathAsync(targetAvdRootIniPath, forceRefresh, ct).ConfigureAwait(false);
                configuredGuestRamMb = avdReport.Configuration.ConfiguredRamMb;
                if (string.IsNullOrWhiteSpace(resolvedSysImg))
                    resolvedSysImg = avdReport.Configuration.ResolvedSystemImagePath;
            }

            // 2. Host admission & fresh/reused dynamic host snapshot via canonical L1 controller (zero bypass of thresholds!)
            var policy = _hostController.Config.ResourcePolicy;
            bool guestConfigInvalid = false;
            if (configuredGuestRamMb.HasValue)
            {
                if (configuredGuestRamMb.Value < policy.MinGuestRamMb || configuredGuestRamMb.Value > policy.MaxGuestRamMb)
                {
                    guestConfigInvalid = true;
                    errors.Add($"Configured guest RAM ({configuredGuestRamMb.Value} MB) is outside safe policy bounds [{policy.MinGuestRamMb}..{policy.MaxGuestRamMb} MB].");
                }
            }
            else if (avdReport is not null)
            {
                guestConfigInvalid = true;
                errors.Add($"AVD '{avdReport.AvdName}' is missing a valid numeric hw.ramSize setting.");
            }

            ResourceAllocationPlan? plan;
            HostHardwareSnapshot? hw;
            if (requireFreshHostMemory || configuredGuestRamMb.HasValue)
            {
                var req = new GuestResourceRequest(
                    RequestedRamMb: guestConfigInvalid ? null : configuredGuestRamMb,
                    RequestedVcpuCores: avdReport?.Configuration.ConfiguredVcpuCores,
                    ActiveInstances: 1);
                var admission = await _hostController.EvaluateAdmissionAsync(
                    _hostController.DefaultStorageDirectory,
                    request: req,
                    requireHypervisor: false,
                    ct: ct,
                    requireFreshMemory: requireFreshHostMemory).ConfigureAwait(false);
                plan = admission.ResourcePlan;
                hw = _hostController.GetStatusSnapshot().Hardware;
            }
            else
            {
                var snap = _hostController.GetStatusSnapshot();
                plan = snap.LastResourceAdmission;
                hw = snap.Hardware;
            }

            // 3. Build strict 9-bucket Host–Guest Memory Accounting Snapshot
            var now = DateTimeOffset.UtcNow;
            var accounting = BuildAccountingSnapshot(hw, plan, configuredGuestRamMb, now);

            // 4. Kernel Memory Capability (strictly from verified L3.1 kernel metadata; never inferred for live Guest)
            KernelMemoryCapabilityReport kernelMemCap;
            KernelVerificationStatus kernelStaticStatus = KernelVerificationStatus.Unknown;
            if (!string.IsNullOrWhiteSpace(resolvedSysImg) && Directory.Exists(resolvedSysImg))
            {
                var kRep = await _kernelVerifier.VerifySystemImageKernelAsync(
                    resolvedSysImg,
                    KernelVerificationMode.MetadataOnly,
                    forceRefresh: forceRefresh,
                    ct: ct).ConfigureAwait(false);

                kernelStaticStatus = kRep.OverallStaticStatus;
                if (kRep.OverallStaticStatus == KernelVerificationStatus.Invalid ||
                    kRep.OverallStaticStatus == KernelVerificationStatus.Unsupported)
                {
                    kernelMemCap = new KernelMemoryCapabilityReport(
                        DeviceCapabilityState.Unavailable,
                        DeviceCapabilityState.NotTested,
                        DeviceCapabilityState.NotTested,
                        DeviceCapabilityState.NotTested,
                        $"Kernel image verification returned {kRep.OverallStaticStatus}; kernel memory capability unavailable.");
                    errors.Add(kernelMemCap.Evidence);
                }
                else if (kRep.OverallStaticStatus == KernelVerificationStatus.Valid &&
                         !string.IsNullOrWhiteSpace(kRep.HeaderMetadata.ExtractedKernelVersion) &&
                         kRep.HeaderMetadata.ExtractedKernelVersion.Contains("android", StringComparison.OrdinalIgnoreCase))
                {
                    kernelMemCap = new KernelMemoryCapabilityReport(
                        KernelMemoryManagementState: DeviceCapabilityState.Configured,
                        PageCacheAccountingState: DeviceCapabilityState.NotTested,
                        MemoryReclamationState: DeviceCapabilityState.NotTested,
                        LmkdRuntimeState: DeviceCapabilityState.NotTested,
                        Evidence: $"Verified official GKI kernel metadata ({kRep.HeaderMetadata.ExtractedKernelVersion}); runtime page cache, reclaim, and LMKD remain NotTested until Guest boots.");
                }
                else
                {
                    kernelMemCap = new KernelMemoryCapabilityReport(
                        DeviceCapabilityState.Unknown,
                        DeviceCapabilityState.NotTested,
                        DeviceCapabilityState.NotTested,
                        DeviceCapabilityState.NotTested,
                        "Kernel version/metadata incomplete; kernel memory management capability remains Unknown.");
                    warnings.Add(kernelMemCap.Evidence);
                }
            }
            else
            {
                kernelMemCap = new KernelMemoryCapabilityReport(
                    DeviceCapabilityState.Unknown,
                    DeviceCapabilityState.NotTested,
                    DeviceCapabilityState.NotTested,
                    DeviceCapabilityState.NotTested,
                    "No system image directory supplied; kernel memory capability is Unknown.");
            }

            // 5. Optional bounded Android Memory QA Fixture validation
            MemoryFixtureValidationResult? fixtureRes = null;
            if (!string.IsNullOrWhiteSpace(memoryFixtureJavaPath))
            {
                fixtureRes = ValidateMemoryFixtureSource(memoryFixtureJavaPath);
                if (!fixtureRes.IsValid)
                    errors.AddRange(fixtureRes.Errors);
            }

            // 6. Host vs Guest vs Application Memory Pressure Separation
            var hostPressure = plan?.MemoryPressure ?? MemoryPressureLevel.Unknown;
            var hostDecision = plan?.Admission ?? AdmissionDecision.Rejected;
            bool lowMemPressure = hostDecision == AdmissionDecision.Rejected ||
                                  hostPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;

            if (hostDecision == AdmissionDecision.Rejected)
                errors.Add(plan?.DecisionReason ?? "Host memory admission rejected due to insufficient available RAM.");
            else if (hostPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical)
                warnings.Add($"Host memory pressure is {hostPressure}; runtime resource degradation risk active.");

            warnings.Add("Live Android Guest memory telemetry (Available/Cached/ManagedHeap/NativeHeap) is Unavailable/NotTested while Guest is not running.");

            var pressureBreakdown = new MemoryPressureBreakdown(
                HostMemoryPressure: hostPressure,
                HostAdmissionDecision: hostDecision,
                GuestMemoryPressure: MemoryPressureLevel.Unknown,       // NEVER fabricated from Host pressure!
                ApplicationMemoryPressure: MemoryPressureLevel.Unknown, // NEVER fabricated from Host pressure!
                RuntimeDegradationActive: hostDecision != AdmissionDecision.Approved || hostPressure >= MemoryPressureLevel.High,
                Rationale: $"Host={hostPressure}/{hostDecision}; Guest=Unknown (NotTested); App=Unknown (NotTested).");

            // 7. Primary Error Classification & Overall Static Status
            GuestMemoryErrorCategory primaryCategory;
            KernelVerificationStatus overallStatic;

            if (guestConfigInvalid)
            {
                primaryCategory = GuestMemoryErrorCategory.InvalidGuestMemoryConfiguration;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (fixtureRes is { IsValid: false })
            {
                primaryCategory = GuestMemoryErrorCategory.ApplicationAllocationFailure;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (hostDecision == AdmissionDecision.Rejected)
            {
                primaryCategory = GuestMemoryErrorCategory.HostInsufficientMemory;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (kernelStaticStatus == KernelVerificationStatus.Unsupported)
            {
                primaryCategory = GuestMemoryErrorCategory.GuestMemoryTelemetryUnavailable;
                overallStatic = KernelVerificationStatus.Unsupported;
            }
            else if (kernelStaticStatus == KernelVerificationStatus.Invalid)
            {
                primaryCategory = GuestMemoryErrorCategory.InvalidGuestMemoryConfiguration;
                overallStatic = KernelVerificationStatus.Invalid;
            }
            else if (hostPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical)
            {
                primaryCategory = GuestMemoryErrorCategory.RuntimeResourcePressure;
                overallStatic = kernelStaticStatus == KernelVerificationStatus.Valid ? KernelVerificationStatus.Valid : KernelVerificationStatus.Unknown;
            }
            else
            {
                primaryCategory = GuestMemoryErrorCategory.GuestMemoryTelemetryUnavailable;
                overallStatic = kernelStaticStatus == KernelVerificationStatus.Valid || string.IsNullOrWhiteSpace(resolvedSysImg)
                    ? KernelVerificationStatus.Valid
                    : KernelVerificationStatus.Unknown;
            }

            sw.Stop();
            return new GuestMemoryCompatibilityReport(
                TargetAvdName: avdReport?.AvdName,
                SystemImagePath: resolvedSysImg,
                OverallStaticStatus: overallStatic,
                RuntimeVerificationState: DeviceCapabilityState.NotTested,
                Accounting: accounting,
                Pressure: pressureBreakdown,
                KernelMemoryCapability: kernelMemCap,
                FixtureValidation: fixtureRes,
                PrimaryErrorCategory: primaryCategory,
                LowMemoryBackpressureActive: lowMemPressure,
                BackgroundWorkDeferred: false,
                Warnings: warnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Errors: errors.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                VerifiedAtUtc: now,
                VerificationDurationMs: sw.ElapsedMilliseconds);
        }

        private static HostGuestMemoryAccountingSnapshot BuildAccountingSnapshot(
            HostHardwareSnapshot? hw,
            ResourceAllocationPlan? plan,
            int? configuredGuestRamMb,
            DateTimeOffset ts)
        {
            var mem = hw?.MemoryInfo;
            bool hostAvail = mem is { IsAvailable: true, TotalPhysicalBytes: > 0 };

            var hostTotal = new ScopedMemoryMetric(
                "HostTotalPhysicalRam",
                hostAvail ? mem!.TotalPhysicalBytes : null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.Host,
                hostAvail ? MetricAvailability.Available : MetricAvailability.Unavailable,
                "Win32.GlobalMemoryStatusEx",
                ts);

            var hostFree = new ScopedMemoryMetric(
                "HostAvailablePhysicalRam",
                hostAvail ? mem!.AvailablePhysicalBytes : null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.Host,
                hostAvail ? MetricAvailability.Available : MetricAvailability.Unavailable,
                "Win32.GlobalMemoryStatusEx",
                ts);

            bool commitAvail = hostAvail && mem!.CommittedBytes.HasValue;
            var hostCommitted = new ScopedMemoryMetric(
                "HostCommittedMemory",
                commitAvail ? mem!.CommittedBytes : null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.Host,
                commitAvail ? MetricAvailability.Available : MetricAvailability.Unavailable,
                "Win32.GlobalMemoryStatusEx.PageFileDelta",
                ts,
                commitAvail && mem!.CommitLimitBytes.HasValue
                    ? $"CommitLimit={mem.CommitLimitBytes.Value / (1024L * 1024L)} MB"
                    : "Host commit counter unavailable");

            bool ovAvail = plan is not null && plan.EstimatedOverheadMb > 0;
            var virtOverhead = new ScopedMemoryMetric(
                "VirtualizationOverhead",
                ovAvail ? plan!.EstimatedOverheadMb * 1024L * 1024L : null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.VirtualizationEngine,
                ovAvail ? MetricAvailability.Available : MetricAvailability.Unavailable,
                "AdaptiveResourceScheduler.EstimateOverhead",
                ts,
                "Estimated host virtualization overhead (not Guest physical consumption).");

            bool cfgAvail = configuredGuestRamMb.HasValue && configuredGuestRamMb.Value > 0;
            var cfgGuestRam = new ScopedMemoryMetric(
                "ConfiguredGuestRam",
                cfgAvail ? configuredGuestRamMb!.Value * 1024L * 1024L : null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.VirtualizationEngine,
                cfgAvail ? MetricAvailability.Available : MetricAvailability.Unavailable,
                "AvdConfiguration.config.ini(hw.ramSize)",
                ts,
                "Configured Guest RAM ceiling ONLY — NOT actual live Guest RAM usage.");

            // Live Android Guest & Application metrics MUST remain null / Unavailable until measured inside live Guest
            var guestAvail = new ScopedMemoryMetric(
                "ActualGuestAvailableMemory",
                null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.AndroidGuest,
                MetricAvailability.Unavailable,
                "AndroidGuest:/proc/meminfo(MemAvailable)",
                ts,
                "NOT MEASURED: Live Android Guest is not running.");

            var guestCached = new ScopedMemoryMetric(
                "GuestCachedMemory",
                null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.AndroidGuest,
                MetricAvailability.Unavailable,
                "AndroidGuest:/proc/meminfo(Cached+Buffers)",
                ts,
                "NOT MEASURED: Live Android Guest is not running.");

            var appManaged = new ScopedMemoryMetric(
                "ApplicationManagedHeap",
                null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.AndroidApplication,
                MetricAvailability.Unavailable,
                "AndroidApp:ART.RuntimeHeap",
                ts,
                "NOT MEASURED: Bounded memory QA fixture has not run inside live Guest.");

            var appNative = new ScopedMemoryMetric(
                "ApplicationNativeHeap",
                null,
                MemoryMetricUnit.Bytes,
                TelemetryScope.AndroidApplication,
                MetricAvailability.Unavailable,
                "AndroidApp:Debug.NativeHeapAllocated",
                ts,
                "NOT MEASURED: Bounded memory QA fixture has not run inside live Guest.");

            return new HostGuestMemoryAccountingSnapshot(
                HostTotalPhysicalRam: hostTotal,
                HostAvailablePhysicalRam: hostFree,
                HostCommittedMemory: hostCommitted,
                VirtualizationOverhead: virtOverhead,
                ConfiguredGuestRam: cfgGuestRam,
                ActualGuestAvailableMemory: guestAvail,
                GuestCachedMemory: guestCached,
                ApplicationManagedHeap: appManaged,
                ApplicationNativeHeap: appNative,
                LiveGuestTelemetryAvailable: false,
                CapturedAtUtc: ts);
        }

        private static long TryEvalSimpleProductBytes(Match match)
        {
            if (!match.Success) return 0;
            string expr = match.Groups["val"].Value.Replace("_", string.Empty).Trim();
            long result = 1;
            foreach (string part in expr.Split('*', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!long.TryParse(part, out long factor) || factor <= 0)
                    return 0;
                result = checked(result * factor);
            }
            return result;
        }

        private static bool IsHostUnderMemoryPressure(HostInfrastructureStatusSnapshot snap)
        {
            if (snap.LastResourceAdmission is null) return false;
            return snap.LastResourceAdmission.Admission == AdmissionDecision.Rejected ||
                   snap.LastResourceAdmission.MemoryPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;
        }

        private static string BuildVersionKey(HostInfrastructureStatusSnapshot snap, string? avdIni, string? fixturePath)
        {
            long avdTicks = !string.IsNullOrWhiteSpace(avdIni) && File.Exists(avdIni) ? File.GetLastWriteTimeUtc(avdIni).Ticks : 0;
            long fixTicks = !string.IsNullOrWhiteSpace(fixturePath) && File.Exists(fixturePath) ? File.GetLastWriteTimeUtc(fixturePath).Ticks : 0;
            long hwAvail = snap.Hardware?.AvailableMemoryBytes ?? -1;
            return $"{hwAvail}|{avdTicks}|{fixTicks}";
        }

        private static string Truncate(string text, int maxLen)
            => text.Length <= maxLen ? text : text[..maxLen] + "...";

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
        }
    }
}

