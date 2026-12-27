using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Processes;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;
using AndroidSyncControl.Infrastructure.AndroidOs.Configuration;
using AndroidSyncControl.Infrastructure.AndroidOs.Performance;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemServices;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.NativeRuntime;
using AndroidSyncControl.Infrastructure.NativeRuntime.Art;
using AndroidSyncControl.Infrastructure.NativeRuntime.Hal;
using AndroidSyncControl.Infrastructure.NativeRuntime.Jni;

namespace AndroidSyncControl.Infrastructure.Virtualization
{
    public enum ReadinessState
    {
        NotTested = 0,
        Unknown = 1,
        Unsupported = 2,
        Blocked = 3,
        Degraded = 4,
        Ready = 5,
    }

    public enum RuntimeObservationState
    {
        NotStarted = 0,
        ProcessRunning = 1,
        EngineReady = 2,
        AndroidBootCompleted = 3,
        RuntimeFailed = 4,
        UserCancelled = 5,
    }

    public enum RootCauseCategory
    {
        Unknown = 0,
        SdkInstallation = 1,
        InvalidEnvironmentConfiguration = 2,
        HardwareVirtualization = 3,
        InsufficientMemory = 4,
        StorageCapacity = 5,
        ImageCompatibility = 6,
        GraphicsDriver = 7,
        UnsupportedBackend = 8,
        LifecycleFailure = 9,
        Timeout = 10,
        Cancellation = 11,
        ConflictingProbe = 12,
    }

    public sealed record DiagnosticFinding(
        string ErrorCode,
        RootCauseCategory Category,
        DiagnosticSeverity Severity,
        string Component,
        string Evidence,
        string RecommendedAction);

    public sealed record UnifiedReadinessReport(
        ReadinessState OverallReadiness,
        ReadinessState SdkReadiness,
        ReadinessState SystemImageReadiness,
        ReadinessState AvdConfigurationReadiness,
        ReadinessState HardwareAccelerationReadiness,
        ReadinessState MemoryAdmissionReadiness,
        ReadinessState CpuAdmissionReadiness,
        ReadinessState StorageAdmissionReadiness,
        ReadinessState GraphicsCompatibilityReadiness,
        ReadinessState ConfigurationIntegrityReadiness,
        RuntimeObservationState RuntimeObservation,
        DiagnosticFinding? PrimaryBlocker,
        IReadOnlyList<DiagnosticFinding> Findings,
        bool LowMemoryLightModeActive,
        string UiSummaryLine,
        DateTimeOffset VerifiedAtUtc,
        long DiagnosticDurationMs,
        ReadinessState KernelCompatibilityReadiness = ReadinessState.NotTested,
        ReadinessState DeviceDriverCompatibilityReadiness = ReadinessState.NotTested,
        ReadinessState BinderCompatibilityReadiness = ReadinessState.NotTested,
        ReadinessState GuestMemoryReadiness = ReadinessState.NotTested,
        ReadinessState FilesystemCompatibilityReadiness = ReadinessState.NotTested,
        ReadinessState KernelSecurityReadiness = ReadinessState.NotTested,
        ReadinessState BuildToolchainReadiness = ReadinessState.NotTested,
        ReadinessState SystemImageCompatibilityReadiness = ReadinessState.NotTested,
        ReadinessState BootArchitectureReadiness = ReadinessState.NotTested,
        ReadinessState SystemConfigurationReadiness = ReadinessState.NotTested,
        ReadinessState SystemServicesReadiness = ReadinessState.NotTested,
        ReadinessState FrameworkPerformanceReadiness = ReadinessState.NotTested,
        ReadinessState NativeToolchainReadiness = ReadinessState.NotTested,
        ReadinessState NativeAbiCompatibilityReadiness = ReadinessState.NotTested,
        ReadinessState ArtRuntimeReadiness = ReadinessState.NotTested,
        ReadinessState JniCompatibilityReadiness = ReadinessState.NotTested,
        ReadinessState HalCompatibilityReadiness = ReadinessState.NotTested);

    /// <summary>
    /// L2.6 — Centralized Development Runtime Diagnostic Engine.
    /// Aggregates verified evidence from existing L1 &amp; L2 services into a 9-axis Unified Readiness Model
    /// with structured root-cause classification, single-flight caching, low-memory light mode,
    /// L1 HostDiagnosticLogBuffer integration, and redacted diagnostic export.
    /// </summary>
    public sealed class RuntimeDiagnosticService : IDisposable
    {
        private const int MaxFindingsPerReport = 32;
        private static readonly Regex SecretPattern = new(
            @"(?i)(password|passwd|secret|token|apikey|api_key|authorization)\s*[:=]\s*[^\s,;""']+",
            RegexOptions.Compiled);

        private readonly HostInfrastructureController _hostController;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly AvdConfigurationService _avdConfiguration;
        private readonly HardwareAccelerationVerifier _accelerationVerifier;
        private readonly VirtualStorageService _virtualStorage;
        private readonly AdaptiveGraphicsService _graphicsService;
        private readonly KernelImageVerificationService? _kernelVerifier;
        private readonly DeviceDriverCompatibilityService? _driverCompatibility;
        private readonly BinderIpcValidationService? _binderValidator;
        private readonly GuestMemoryValidationService? _guestMemoryValidator;
        private readonly GuestFilesystemCompatibilityService? _filesystemValidator;
        private readonly KernelSecurityVerificationEngine? _securityEngine;
        private readonly AndroidBuildToolchainService? _buildToolchain;
        private readonly SystemImageCompatibilityService? _systemImageValidator;
        private readonly AndroidBootVerificationService? _bootVerifier;
        private readonly SystemConfigurationService? _systemConfiguration;
        private readonly AndroidSystemServicesService? _systemServices;
        private readonly FrameworkPerformanceService? _frameworkPerformance;
        private readonly NativeToolchainDiscoveryService? _nativeToolchainDiscovery;
        private readonly ArtRuntimeVerificationService? _artRuntimeVerifier;
        private readonly JniVerificationService? _jniVerifier;
        private readonly HalVerificationService? _halVerifier;
        private readonly TimeSpan _cacheTtl;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile UnifiedReadinessReport? _cachedReport;
        private string? _cachedTargetKey;
        private int _executedCount;
        private int _disposed;

        public int ExecutedDiagnosticCount => Volatile.Read(ref _executedCount);

        public RuntimeDiagnosticService(
            HostInfrastructureController hostController,
            AndroidSdkDiscoveryService sdkDiscovery,
            AvdConfigurationService avdConfiguration,
            HardwareAccelerationVerifier accelerationVerifier,
            VirtualStorageService virtualStorage,
            AdaptiveGraphicsService graphicsService,
            TimeSpan? cacheTtl = null,
            KernelImageVerificationService? kernelVerifier = null,
            DeviceDriverCompatibilityService? driverCompatibility = null,
            BinderIpcValidationService? binderValidator = null,
            GuestMemoryValidationService? guestMemoryValidator = null,
            GuestFilesystemCompatibilityService? filesystemValidator = null,
            KernelSecurityVerificationEngine? securityEngine = null,
            AndroidBuildToolchainService? buildToolchain = null,
            SystemImageCompatibilityService? systemImageValidator = null,
            AndroidBootVerificationService? bootVerifier = null,
            SystemConfigurationService? systemConfiguration = null,
            AndroidSystemServicesService? systemServices = null,
            FrameworkPerformanceService? frameworkPerformance = null,
            NativeToolchainDiscoveryService? nativeToolchainDiscovery = null,
            ArtRuntimeVerificationService? artRuntimeVerifier = null,
            JniVerificationService? jniVerifier = null,
            HalVerificationService? halVerifier = null)
        {
            _hostController = hostController ?? throw new ArgumentNullException(nameof(hostController));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _avdConfiguration = avdConfiguration ?? throw new ArgumentNullException(nameof(avdConfiguration));
            _accelerationVerifier = accelerationVerifier ?? throw new ArgumentNullException(nameof(accelerationVerifier));
            _virtualStorage = virtualStorage ?? throw new ArgumentNullException(nameof(virtualStorage));
            _graphicsService = graphicsService ?? throw new ArgumentNullException(nameof(graphicsService));
            _kernelVerifier = kernelVerifier;
            _driverCompatibility = driverCompatibility;
            _binderValidator = binderValidator;
            _guestMemoryValidator = guestMemoryValidator;
            _filesystemValidator = filesystemValidator;
            _securityEngine = securityEngine;
            _buildToolchain = buildToolchain;
            _systemImageValidator = systemImageValidator;
            _bootVerifier = bootVerifier;
            _systemConfiguration = systemConfiguration;
            _systemServices = systemServices;
            _frameworkPerformance = frameworkPerformance;
            _nativeToolchainDiscovery = nativeToolchainDiscovery;
            _artRuntimeVerifier = artRuntimeVerifier;
            _jniVerifier = jniVerifier;
            _halVerifier = halVerifier;
            _cacheTtl = cacheTtl ?? hostController.Config.VirtualizationPolicy.DiscoveryCacheTtl;
        }

        public void InvalidateCache()
        {
            _cachedReport = null;
            _cachedTargetKey = null;
        }

        /// <summary>
        /// Runs evidence-based unified diagnostics across all 9 L1/L2 axes.
        /// Single-flight cached; never re-runs expensive probes when valid cached evidence exists.
        /// </summary>
        public async Task<UnifiedReadinessReport> RunDiagnosticsAsync(
            string? targetAvdRootIniPath = null,
            bool forceRefresh = false,
            TimeSpan? overallTimeout = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            string targetKey = targetAvdRootIniPath ?? "__HOST_ALL__";
            var now = DateTimeOffset.UtcNow;
            var cached = _cachedReport;
            if (!forceRefresh && cached is not null &&
                string.Equals(_cachedTargetKey, targetKey, StringComparison.OrdinalIgnoreCase) &&
                (now - cached.VerifiedAtUtc) < _cacheTtl)
            {
                return cached;
            }

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                now = DateTimeOffset.UtcNow;
                cached = _cachedReport;
                if (!forceRefresh && cached is not null &&
                    string.Equals(_cachedTargetKey, targetKey, StringComparison.OrdinalIgnoreCase) &&
                    (now - cached.VerifiedAtUtc) < _cacheTtl)
                {
                    return cached;
                }

                using var timeoutCts = overallTimeout.HasValue ? new CancellationTokenSource(overallTimeout.Value) : null;
                using var linkedCts = timeoutCts is not null
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token)
                    : null;
                var effectiveCt = linkedCts?.Token ?? ct;

                try
                {
                    var report = await ExecuteDiagnosticsCoreAsync(targetAvdRootIniPath, forceRefresh, effectiveCt).ConfigureAwait(false);
                    _cachedReport = report;
                    _cachedTargetKey = targetKey;
                    return report;
                }
                catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    var finding = new DiagnosticFinding(
                        "L2_DIAG_TIMEOUT",
                        RootCauseCategory.Timeout,
                        DiagnosticSeverity.Error,
                        "RuntimeDiagnostics",
                        $"Diagnostic evaluation timed out after {overallTimeout!.Value.TotalMilliseconds:F0} ms.",
                        "Increase diagnostic timeout or inspect stalled SDK/emulator subprocesses.");
                    LogFinding(finding);
                    return BuildAbortReport(ReadinessState.Unknown, RuntimeObservationState.RuntimeFailed, finding);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Observes actual runtime state strictly from managed lifecycle &amp; process signals.
        /// Never fabricates Android boot completion.
        /// </summary>
        public RuntimeObservationState ObserveRuntimeState(
            bool? bootCompletedVerified = null,
            bool userCancelled = false)
        {
            if (userCancelled) return RuntimeObservationState.UserCancelled;

            var fsm = _hostController.LifecycleFsm.GetSnapshot();
            return fsm.State switch
            {
                InstanceState.Stopped => RuntimeObservationState.NotStarted,
                InstanceState.Initializing => RuntimeObservationState.ProcessRunning,
                InstanceState.Booting => RuntimeObservationState.EngineReady,
                InstanceState.Running => bootCompletedVerified == true
                    ? RuntimeObservationState.AndroidBootCompleted
                    : RuntimeObservationState.EngineReady,
                InstanceState.Stopping => RuntimeObservationState.ProcessRunning,
                InstanceState.Failed or InstanceState.Recovering => RuntimeObservationState.RuntimeFailed,
                _ => RuntimeObservationState.NotStarted,
            };
        }

        /// <summary>
        /// Exports a structured JSON diagnostic bundle with user home paths and sensitive key=value patterns redacted.
        /// </summary>
        public string ExportRedactedDiagnosticJson(UnifiedReadinessReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            string rawJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            return RedactSensitiveText(rawJson);
        }

        public static string RedactSensitiveText(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            string redacted = SecretPattern.Replace(input, "$1=<REDACTED>");
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                redacted = redacted.Replace(userProfile, "<USER_HOME>", StringComparison.OrdinalIgnoreCase);
                string escapedProfile = userProfile.Replace("\\", "\\\\");
                redacted = redacted.Replace(escapedProfile, "<USER_HOME>", StringComparison.OrdinalIgnoreCase);
            }
            return redacted;
        }

        private async Task<UnifiedReadinessReport> ExecuteDiagnosticsCoreAsync(
            string? targetAvdRootIniPath,
            bool forceRefresh,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _executedCount);
            var sw = Stopwatch.StartNew();
            var findings = new List<DiagnosticFinding>();

            // 1. L1 Configuration Integrity & Lifecycle Observation
            var hostSnap = _hostController.GetStatusSnapshot();
            ReadinessState cfgIntegrity = EvaluateConfigIntegrity(hostSnap, findings);
            var runtimeObs = ObserveRuntimeState();
            if (runtimeObs == RuntimeObservationState.RuntimeFailed)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L1_LIFECYCLE_FAILED",
                    RootCauseCategory.LifecycleFailure,
                    DiagnosticSeverity.Error,
                    "InstanceLifecycle",
                    $"Instance FSM in state {hostSnap.Lifecycle.State} (failures={hostSnap.Lifecycle.ConsecutiveFailures}, circuitOpen={hostSnap.Lifecycle.IsCircuitOpen}).",
                    "Inspect previous failure diagnostics and reset circuit breaker after resolving root blocker."));
            }

            // 2. Collect L2 capabilities (reusing single-flight caches in L2.1, L2.3, L2.5)
            var sdkTask = _sdkDiscovery.DiscoverAsync(forceRefresh, ct);
            var accelTask = _accelerationVerifier.VerifyAsync(forceRefresh, ct);
            var gfxTask = _graphicsService.DiscoverCapabilitiesAsync(forceRefresh, ct);

            await Task.WhenAll(sdkTask, accelTask, gfxTask).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var sdkCaps = await sdkTask.ConfigureAwait(false);
            var accelRep = await accelTask.ConfigureAwait(false);
            var gfxRep = await gfxTask.ConfigureAwait(false);

            // 3. Evaluate SDK & System Image Readiness
            ReadinessState sdkReadiness = EvaluateSdkReadiness(sdkCaps, findings);
            ReadinessState imgReadiness = EvaluateSystemImageReadiness(sdkCaps, findings);

            // 4. Evaluate Hardware Acceleration Readiness
            ReadinessState hvReadiness = EvaluateAccelerationReadiness(accelRep, findings);

            // 5. Evaluate Host Memory, CPU & Storage Admission (reusing L1 admission directly)
            bool lowMemoryLightMode =
                hostSnap.LastResourceAdmission?.Admission == AdmissionDecision.Rejected ||
                hostSnap.LastResourceAdmission?.MemoryPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;

            var (memReadiness, cpuReadiness, storageReadiness) = EvaluateHostResourceAdmissions(hostSnap, sdkCaps, findings);

            // 6. Evaluate AVD Configuration, Storage (metadata-only in light mode), Graphics, and L3 Kernel/Driver Compatibility
            ReadinessState avdReadiness = ReadinessState.NotTested;
            ReadinessState gfxReadiness = EvaluateHostGraphicsReadiness(gfxRep, findings);
            ReadinessState kernelReadiness = ReadinessState.NotTested;
            ReadinessState driverReadiness = ReadinessState.NotTested;
            ReadinessState binderReadiness = ReadinessState.NotTested;
            ReadinessState guestMemoryReadiness = ReadinessState.NotTested;
            ReadinessState filesystemReadiness = ReadinessState.NotTested;
            ReadinessState kernelSecurityReadiness = ReadinessState.NotTested;
            ReadinessState buildToolchainReadiness = ReadinessState.NotTested;
            ReadinessState systemImageCompatReadiness = ReadinessState.NotTested;
            ReadinessState bootArchitectureReadiness = ReadinessState.NotTested;
            ReadinessState systemConfigurationReadiness = ReadinessState.NotTested;
            ReadinessState systemServicesReadiness = ReadinessState.NotTested;
            ReadinessState frameworkPerformanceReadiness = ReadinessState.NotTested;
            ReadinessState nativeToolchainReadiness = ReadinessState.NotTested;
            ReadinessState nativeAbiReadiness = ReadinessState.NotTested;
            ReadinessState artRuntimeReadiness = ReadinessState.NotTested;
            ReadinessState jniReadiness = ReadinessState.NotTested;
            ReadinessState halReadiness = ReadinessState.NotTested;

            if (_frameworkPerformance is not null)
            {
                var perfRep = await _frameworkPerformance.EvaluateAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                frameworkPerformanceReadiness = EvaluateFrameworkPerformanceReadiness(perfRep, findings);
            }

            if (_nativeToolchainDiscovery is not null)
            {
                var nativeTc = await _nativeToolchainDiscovery.DiscoverAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                nativeToolchainReadiness = EvaluateNativeToolchainReadiness(nativeTc, findings);

                var targetImg = sdkCaps.InstalledSystemImages.FirstOrDefault(i => i.IsHostArchitectureCompatible)
                                ?? sdkCaps.InstalledSystemImages.FirstOrDefault();
                if (nativeTc.IsNativeToolchainReady && targetImg is not null)
                {
                    int targetApi = int.TryParse(targetImg.ApiLevel, out int parsedApi) ? parsedApi : Math.Max(21, nativeTc.MinApiLevel);
                    int clampedApi = Math.Clamp(targetApi, nativeTc.MinApiLevel, Math.Max(nativeTc.MinApiLevel, nativeTc.MaxApiLevel));
                    var abiRep = NativeAbiCompatibilityEvaluator.Evaluate(targetImg.Abi, clampedApi, nativeTc, elf: null, targetImg);
                    nativeAbiReadiness = abiRep.CanCompileForTargetAbi && abiRep.IsCompatibleWithSystemImage
                        ? ReadinessState.Ready
                        : ReadinessState.Unsupported;
                }
                else if (nativeTc.IsNativeToolchainReady)
                {
                    nativeAbiReadiness = ReadinessState.Degraded;
                }
                else
                {
                    nativeAbiReadiness = ReadinessState.Blocked;
                }
            }

            if (_artRuntimeVerifier is not null)
            {
                var btInv = _buildToolchain is not null
                    ? await _buildToolchain.DiscoverToolchainAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false)
                    : null;
                var targetImg = sdkCaps.InstalledSystemImages.FirstOrDefault(i => i.IsHostArchitectureCompatible)
                                ?? sdkCaps.InstalledSystemImages.FirstOrDefault();
                var artCompat = ArtCompatibilityEvaluator.Evaluate(dex: null, btInv, targetImg);
                artRuntimeReadiness = artCompat.HasBuildToolchainSupport ? ReadinessState.Ready : ReadinessState.Blocked;
            }

            if (_jniVerifier is not null)
            {
                var jniContract = JniContractEvaluator.Evaluate(
                    JniContractEvaluator.CreateDefaultQaBridgeContract(),
                    JniContractEvaluator.CreateDefaultQaBridgeContract());
                jniReadiness = jniContract.Status == JniContractStatus.Valid &&
                               nativeToolchainReadiness == ReadinessState.Ready
                    ? ReadinessState.Ready
                    : ReadinessState.Blocked;
            }

            if (_halVerifier is not null)
            {
                var halRep = await _halVerifier.VerifyContractsAsync(
                    "diag_default_qa",
                    HalVerificationService.CreateDefaultProjectQaContracts(),
                    forceRefresh: forceRefresh,
                    ct: ct).ConfigureAwait(false);
                halReadiness = halRep.Succeeded ? ReadinessState.Ready : ReadinessState.Blocked;
            }

            if (_systemConfiguration is not null)
            {
                var cfgRep = await _systemConfiguration.ValidateConfigurationAsync(
                    context: new ConfigurationEvaluationContext(HostSnapshot: hostSnap, SdkCapabilities: sdkCaps),
                    forceRefresh: forceRefresh,
                    ct: ct).ConfigureAwait(false);
                systemConfigurationReadiness = EvaluateSystemConfigurationReadiness(cfgRep, findings);
            }

            if (_buildToolchain is not null)
            {
                var tcInv = await _buildToolchain.DiscoverToolchainAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                buildToolchainReadiness = EvaluateBuildToolchainReadiness(tcInv, findings);
            }

            if (!string.IsNullOrWhiteSpace(targetAvdRootIniPath))
            {
                var avdRep = await _avdConfiguration.ValidateAvdIniPathAsync(targetAvdRootIniPath, forceRefresh, ct).ConfigureAwait(false);
                var avdGfxRep = await _graphicsService.EvaluateAvdCompatibilityAsync(targetAvdRootIniPath, forceRefresh, ct).ConfigureAwait(false);
                var avdStorRep = await _virtualStorage.InspectAvdStorageAsync(
                    targetAvdRootIniPath,
                    VirtualStorageVerificationMode.MetadataOnly, // light mode: never full-hash in diagnostic hot path
                    forceRefresh: forceRefresh,
                    ct: ct).ConfigureAwait(false);

                avdReadiness = EvaluateAvdSpecificReadiness(avdRep, findings);
                imgReadiness = CombineReadiness(imgReadiness, MapAvdStatus(avdRep.ImageCompatibilityStatus));
                gfxReadiness = EvaluateAvdGraphicsReadiness(avdGfxRep, gfxReadiness, findings);
                storageReadiness = EvaluateAvdStorageReadiness(avdStorRep, storageReadiness, findings);

                if (_kernelVerifier is not null && !string.IsNullOrWhiteSpace(avdRep.Configuration.ResolvedSystemImagePath))
                {
                    var kRep = await _kernelVerifier.VerifySystemImageKernelAsync(
                        avdRep.Configuration.ResolvedSystemImagePath,
                        KernelVerificationMode.MetadataOnly,
                        forceRefresh: forceRefresh,
                        ct: ct).ConfigureAwait(false);
                    kernelReadiness = EvaluateKernelReportReadiness(kRep, findings);
                }

                if (_driverCompatibility is not null && !string.IsNullOrWhiteSpace(avdRep.Configuration.ResolvedSystemImagePath))
                {
                    var drvRep = await _driverCompatibility.EvaluateSystemImageAsync(
                        avdRep.Configuration.ResolvedSystemImagePath,
                        avdRep.Configuration,
                        forceRefresh: forceRefresh,
                        ct: ct).ConfigureAwait(false);
                    driverReadiness = EvaluateDriverReportReadiness(drvRep, findings);
                }

                if (_binderValidator is not null && !string.IsNullOrWhiteSpace(avdRep.Configuration.ResolvedSystemImagePath))
                {
                    var bRep = await _binderValidator.EvaluateSystemImageAsync(
                        avdRep.Configuration.ResolvedSystemImagePath,
                        forceRefresh: forceRefresh,
                        ct: ct).ConfigureAwait(false);
                    binderReadiness = EvaluateBinderReportReadiness(bRep, findings);
                }

                if (_guestMemoryValidator is not null)
                {
                    var gmRep = await _guestMemoryValidator.EvaluateAsync(
                        targetAvdRootIniPath: targetAvdRootIniPath,
                        systemImageDirOverride: avdRep.Configuration.ResolvedSystemImagePath,
                        forceRefresh: forceRefresh,
                        ct: ct).ConfigureAwait(false);
                    guestMemoryReadiness = EvaluateGuestMemoryReadiness(gmRep, findings);
                }

                if (_filesystemValidator is not null && !string.IsNullOrWhiteSpace(avdRep.Configuration.ResolvedSystemImagePath))
                {
                    var fsRep = await _filesystemValidator.EvaluateSystemImageAsync(
                        avdRep.Configuration.ResolvedSystemImagePath,
                        VirtualStorageVerificationMode.MetadataOnly,
                        forceRefresh: forceRefresh,
                        ct: ct).ConfigureAwait(false);
                    filesystemReadiness = EvaluateFilesystemReadiness(fsRep, findings);
                }

                if (_securityEngine is not null && !string.IsNullOrWhiteSpace(avdRep.Configuration.ResolvedSystemImagePath))
                {
                    var secRep = await _securityEngine.EvaluateSystemImageAsync(
                        avdRep.Configuration.ResolvedSystemImagePath,
                        new SecurityEvaluationOptions(ForceRefresh: forceRefresh),
                        ct).ConfigureAwait(false);
                    kernelSecurityReadiness = EvaluateSecurityReadiness(secRep, findings);
                }

                if (_systemImageValidator is not null && !string.IsNullOrWhiteSpace(avdRep.Configuration.ResolvedSystemImagePath))
                {
                    var sysImgRep = await _systemImageValidator.EvaluateSystemImageAsync(
                        avdRep.Configuration.ResolvedSystemImagePath,
                        forceRefresh: forceRefresh,
                        ct: ct).ConfigureAwait(false);
                    systemImageCompatReadiness = EvaluateSystemImageCompatibilityReadiness(sysImgRep, findings);
                }

                if (_bootVerifier is not null && !string.IsNullOrWhiteSpace(avdRep.Configuration.ResolvedSystemImagePath))
                {
                    var bootRep = await _bootVerifier.EvaluateStaticBootReadinessAsync(
                        avdRep.Configuration.ResolvedSystemImagePath,
                        forceRefresh: forceRefresh,
                        ct: ct).ConfigureAwait(false);
                    bootArchitectureReadiness = EvaluateBootArchitectureReadiness(bootRep, findings);
                }

                if (_systemServices is not null && !string.IsNullOrWhiteSpace(avdRep.Configuration.ResolvedSystemImagePath))
                {
                    var svcRep = await _systemServices.EvaluateAsync(
                        avdRep.Configuration.ResolvedSystemImagePath,
                        forceRefresh: forceRefresh,
                        ct: ct).ConfigureAwait(false);
                    systemServicesReadiness = EvaluateSystemServicesReadiness(svcRep, findings);
                }
            }
            else if (sdkCaps.AvailableAvds.Count > 0)
            {
                var allAvds = await _avdConfiguration.ValidateAllDiscoveredAvdsAsync(forceRefresh: false, ct).ConfigureAwait(false);
                avdReadiness = ReadinessState.Ready;
                foreach (var avdRep in allAvds)
                    avdReadiness = CombineReadiness(avdReadiness, EvaluateAvdSpecificReadiness(avdRep, findings));

                if (_kernelVerifier is not null && sdkCaps.InstalledSystemImages.Count > 0)
                {
                    var allKernels = await _kernelVerifier.VerifyAllInstalledSystemImagesAsync(KernelVerificationMode.MetadataOnly, forceRefresh: false, ct).ConfigureAwait(false);
                    kernelReadiness = ReadinessState.Ready;
                    foreach (var kRep in allKernels)
                        kernelReadiness = CombineReadiness(kernelReadiness, EvaluateKernelReportReadiness(kRep, findings));
                }

                if (_driverCompatibility is not null && sdkCaps.InstalledSystemImages.Count > 0)
                {
                    var allDrv = await _driverCompatibility.EvaluateAllInstalledSystemImagesAsync(forceRefresh: false, ct).ConfigureAwait(false);
                    driverReadiness = ReadinessState.Ready;
                    foreach (var dRep in allDrv)
                        driverReadiness = CombineReadiness(driverReadiness, EvaluateDriverReportReadiness(dRep, findings));
                }

                if (_binderValidator is not null && sdkCaps.InstalledSystemImages.Count > 0)
                {
                    var allBinder = await _binderValidator.EvaluateAllInstalledSystemImagesAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
                    binderReadiness = ReadinessState.NotTested;
                    foreach (var bRep in allBinder)
                        binderReadiness = CombineReadiness(binderReadiness, EvaluateBinderReportReadiness(bRep, findings));
                }

                if (_guestMemoryValidator is not null)
                {
                    var gmRep = await _guestMemoryValidator.EvaluateAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
                    guestMemoryReadiness = EvaluateGuestMemoryReadiness(gmRep, findings);
                }

                if (_filesystemValidator is not null && sdkCaps.InstalledSystemImages.Count > 0)
                {
                    var allFs = await _filesystemValidator.EvaluateAllInstalledSystemImagesAsync(VirtualStorageVerificationMode.MetadataOnly, forceRefresh: false, ct: ct).ConfigureAwait(false);
                    filesystemReadiness = ReadinessState.NotTested;
                    foreach (var fsRep in allFs)
                        filesystemReadiness = CombineReadiness(filesystemReadiness, EvaluateFilesystemReadiness(fsRep, findings));
                }

                if (_securityEngine is not null && sdkCaps.InstalledSystemImages.Count > 0)
                {
                    var allSec = await _securityEngine.EvaluateAllInstalledSystemImagesAsync(ct: ct).ConfigureAwait(false);
                    kernelSecurityReadiness = ReadinessState.NotTested;
                    foreach (var sRep in allSec)
                        kernelSecurityReadiness = CombineReadiness(kernelSecurityReadiness, EvaluateSecurityReadiness(sRep, findings));
                }

                if (_systemImageValidator is not null && sdkCaps.InstalledSystemImages.Count > 0)
                {
                    var allSysImg = await _systemImageValidator.EvaluateAllInstalledSystemImagesAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
                    systemImageCompatReadiness = ReadinessState.NotTested;
                    foreach (var siRep in allSysImg)
                        systemImageCompatReadiness = CombineReadiness(systemImageCompatReadiness, EvaluateSystemImageCompatibilityReadiness(siRep, findings));
                }

                if (_bootVerifier is not null && sdkCaps.InstalledSystemImages.Count > 0)
                {
                    bootArchitectureReadiness = ReadinessState.NotTested;
                    foreach (var img in sdkCaps.InstalledSystemImages)
                    {
                        var bootRep = await _bootVerifier.EvaluateStaticBootReadinessAsync(img.InstallPath, forceRefresh: false, ct: ct).ConfigureAwait(false);
                        bootArchitectureReadiness = CombineReadiness(bootArchitectureReadiness, EvaluateBootArchitectureReadiness(bootRep, findings));
                    }
                }

                if (_systemServices is not null && sdkCaps.InstalledSystemImages.Count > 0)
                {
                    systemServicesReadiness = ReadinessState.NotTested;
                    foreach (var img in sdkCaps.InstalledSystemImages)
                    {
                        var svcRep = await _systemServices.EvaluateAsync(img.InstallPath, forceRefresh: false, ct: ct).ConfigureAwait(false);
                        systemServicesReadiness = CombineReadiness(systemServicesReadiness, EvaluateSystemServicesReadiness(svcRep, findings));
                    }
                }
            }

            // 7. Compute Overall Readiness & Primary Blocker (highest severity first)
            var axes = new[]
            {
                cfgIntegrity, sdkReadiness, imgReadiness, avdReadiness, kernelReadiness, driverReadiness, binderReadiness, guestMemoryReadiness, filesystemReadiness, kernelSecurityReadiness, buildToolchainReadiness, systemImageCompatReadiness, bootArchitectureReadiness, systemConfigurationReadiness, systemServicesReadiness, frameworkPerformanceReadiness,
                hvReadiness, memReadiness, cpuReadiness, storageReadiness, gfxReadiness,
            };
            ReadinessState overall = ComputeOverallReadiness(axes);

            // Bound & deduplicate findings by ErrorCode + Component
            var deduped = findings
                .GroupBy(f => $"{f.ErrorCode}|{f.Component}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(f => f.Severity)
                .Take(MaxFindingsPerReport)
                .ToList();

            foreach (var f in deduped)
                LogFinding(f);

            var primaryBlocker = deduped.FirstOrDefault(f => f.Severity >= DiagnosticSeverity.Error)
                              ?? deduped.FirstOrDefault(f => f.Severity == DiagnosticSeverity.Warning);

            sw.Stop();
            var verifiedAt = DateTimeOffset.UtcNow;
            string uiLine = FormatUiSummaryLine(overall, primaryBlocker, verifiedAt);

            return new UnifiedReadinessReport(
                OverallReadiness: overall,
                SdkReadiness: sdkReadiness,
                SystemImageReadiness: imgReadiness,
                AvdConfigurationReadiness: avdReadiness,
                HardwareAccelerationReadiness: hvReadiness,
                MemoryAdmissionReadiness: memReadiness,
                CpuAdmissionReadiness: cpuReadiness,
                StorageAdmissionReadiness: storageReadiness,
                GraphicsCompatibilityReadiness: gfxReadiness,
                ConfigurationIntegrityReadiness: cfgIntegrity,
                RuntimeObservation: runtimeObs,
                PrimaryBlocker: primaryBlocker,
                Findings: deduped.AsReadOnly(),
                LowMemoryLightModeActive: lowMemoryLightMode,
                UiSummaryLine: uiLine,
                VerifiedAtUtc: verifiedAt,
                DiagnosticDurationMs: sw.ElapsedMilliseconds,
                KernelCompatibilityReadiness: kernelReadiness,
                DeviceDriverCompatibilityReadiness: driverReadiness,
                BinderCompatibilityReadiness: binderReadiness,
                GuestMemoryReadiness: guestMemoryReadiness,
                FilesystemCompatibilityReadiness: filesystemReadiness,
                KernelSecurityReadiness: kernelSecurityReadiness,
                BuildToolchainReadiness: buildToolchainReadiness,
                SystemImageCompatibilityReadiness: systemImageCompatReadiness,
                BootArchitectureReadiness: bootArchitectureReadiness,
                SystemConfigurationReadiness: systemConfigurationReadiness,
                SystemServicesReadiness: systemServicesReadiness,
                FrameworkPerformanceReadiness: frameworkPerformanceReadiness,
                NativeToolchainReadiness: nativeToolchainReadiness,
                NativeAbiCompatibilityReadiness: nativeAbiReadiness,
                ArtRuntimeReadiness: artRuntimeReadiness,
                JniCompatibilityReadiness: jniReadiness,
                HalCompatibilityReadiness: halReadiness);
        }

        private static ReadinessState EvaluateConfigIntegrity(HostInfrastructureStatusSnapshot snap, List<DiagnosticFinding> findings)
        {
            if (!string.IsNullOrEmpty(snap.ConfigError) || snap.InitState == HostInitializationState.Failed)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L1_CFG_INVALID",
                    RootCauseCategory.InvalidEnvironmentConfiguration,
                    DiagnosticSeverity.Critical,
                    "ConfigurationStore",
                    snap.ConfigError ?? "L1 host configuration failed validation.",
                    "Inspect host-infrastructure.json or restore from a verified backup."));
                return ReadinessState.Blocked;
            }
            if (snap.ConfigStatus == ConfigRecoveryStatus.RecoveredFromBackup)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L1_CFG_RECOVERED",
                    RootCauseCategory.InvalidEnvironmentConfiguration,
                    DiagnosticSeverity.Warning,
                    "ConfigurationStore",
                    "Primary configuration was recovered from verified .bak backup.",
                    "Review recovered configuration policies."));
                return ReadinessState.Degraded;
            }
            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateSdkReadiness(VirtualizationEngineCapabilities sdk, List<DiagnosticFinding> findings)
        {
            if (sdk.SdkState == CapabilityState.Unavailable)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_SDK_MISSING",
                    sdk.SdkResolutionSource == "Configured" ? RootCauseCategory.InvalidEnvironmentConfiguration : RootCauseCategory.SdkInstallation,
                    DiagnosticSeverity.Error,
                    "AndroidSdkDiscovery",
                    sdk.Diagnostics.FirstOrDefault(d => d.Contains("SDK", StringComparison.OrdinalIgnoreCase))
                        ?? "Android SDK directory could not be located.",
                    "Set VirtualizationPolicy.ConfiguredSdkPath or configure ANDROID_HOME / ANDROID_SDK_ROOT to a valid Android SDK."));
                return ReadinessState.Blocked;
            }

            if (sdk.EmulatorState == CapabilityState.Unknown)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_EMU_PROBE_UNKNOWN",
                    RootCauseCategory.Timeout,
                    DiagnosticSeverity.Error,
                    "AndroidEmulator",
                    sdk.Diagnostics.FirstOrDefault(d => d.Contains("Emulator", StringComparison.OrdinalIgnoreCase))
                        ?? "Emulator version probe did not complete cleanly.",
                    "Verify emulator.exe permissions and retry discovery."));
                return ReadinessState.Unknown;
            }

            if (sdk.EmulatorState != CapabilityState.Available || sdk.PlatformToolsState != CapabilityState.Available)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_SDK_TOOLS_MISSING",
                    RootCauseCategory.SdkInstallation,
                    DiagnosticSeverity.Error,
                    "AndroidSdkDiscovery",
                    $"Emulator={sdk.EmulatorState}, PlatformTools={sdk.PlatformToolsState}.",
                    "Install Android Emulator and Android SDK Platform-Tools via Android Studio SDK Manager."));
                return ReadinessState.Blocked;
            }

            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateSystemImageReadiness(VirtualizationEngineCapabilities sdk, List<DiagnosticFinding> findings)
        {
            if (sdk.ArchitectureState == CapabilityState.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_ARCH_UNSUPPORTED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    "Architecture",
                    $"Host CPU architecture '{sdk.HostArchitecture}' is not supported for hardware-accelerated virtualization.",
                    "Use an x64 or ARM64 host platform."));
                return ReadinessState.Unsupported;
            }

            if (sdk.SystemImagesState == CapabilityState.Unavailable)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_SYSIMG_MISSING",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    "SystemImages",
                    "No Android system images were found under the Android SDK system-images directory.",
                    "Install a compatible x86_64 Android system image via SDK Manager."));
                return ReadinessState.Blocked;
            }

            if (sdk.SystemImagesState == CapabilityState.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_SYSIMG_ABI_MISMATCH",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    "SystemImages",
                    $"Installed system images do not match supported host ABIs ({string.Join(", ", sdk.SupportedGuestAbis)}).",
                    "Install an x86_64 system image matching the host CPU architecture."));
                return ReadinessState.Unsupported;
            }

            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateAccelerationReadiness(HardwareAccelerationReport accel, List<DiagnosticFinding> findings)
        {
            if (accel.EmulatorProbeStatus == ProcessExecutionStatus.Timeout)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_ACCEL_TIMEOUT",
                    RootCauseCategory.Timeout,
                    DiagnosticSeverity.Error,
                    "HardwareAcceleration",
                    $"Official emulator -accel-check timed out after probe timeout.",
                    "Inspect emulator process health and re-run hardware acceleration verification."));
                return ReadinessState.Unknown;
            }

            if (accel.HasConflictingProbeResults)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_ACCEL_CONFLICT",
                    RootCauseCategory.ConflictingProbe,
                    DiagnosticSeverity.Error,
                    "HardwareAcceleration",
                    $"Native L1 probe reported '{accel.DetectedBackend}', while official emulator -accel-check reported '{accel.VerifiedEmulatorBackend}' (exit={accel.EmulatorAccelExitCode}).",
                    "Reconcile Windows Hypervisor Platform / AEHD driver installation and reboot Windows."));
                return ReadinessState.Blocked;
            }

            if (accel.CpuArchitectureState == AccelerationState.Unsupported)
                return ReadinessState.Unsupported;

            if (!accel.IsAccelerationVerified)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_HV_UNAVAILABLE",
                    RootCauseCategory.HardwareVirtualization,
                    DiagnosticSeverity.Error,
                    "HardwareAcceleration",
                    accel.WhpxReadiness.BlockerReason ?? accel.Errors.FirstOrDefault() ?? "No verified hardware hypervisor backend.",
                    accel.WhpxReadiness.OfficialEnablementSteps.FirstOrDefault() ?? "Enable Windows Hypervisor Platform (WHPX) and restart Windows."));
                return ReadinessState.Blocked;
            }

            if (accel.IsLegacyBackend)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_HV_LEGACY_AEHD",
                    RootCauseCategory.HardwareVirtualization,
                    DiagnosticSeverity.Warning,
                    "HardwareAcceleration",
                    $"Active backend is legacy AEHD ({accel.SanitizedEmulatorOutput}); WHPX inactive ({accel.WhpxReadiness.BlockerReason}).",
                    "Enable Windows Hypervisor Platform (WHPX) and reboot Windows before AEHD EOL (2026-12-31)."));
                return ReadinessState.Degraded;
            }

            return ReadinessState.Ready;
        }

        private static (ReadinessState Mem, ReadinessState Cpu, ReadinessState Storage) EvaluateHostResourceAdmissions(
            HostInfrastructureStatusSnapshot snap,
            VirtualizationEngineCapabilities sdkCaps,
            List<DiagnosticFinding> findings)
        {
            var resPlan = sdkCaps.HostAdmission?.ResourcePlan ?? snap.LastResourceAdmission;
            var storRep = sdkCaps.HostAdmission?.StorageReport ?? snap.LastStorageAdmission;

            ReadinessState mem = ReadinessState.Unknown;
            ReadinessState cpu = ReadinessState.Unknown;
            if (resPlan is not null)
            {
                if (resPlan.Admission == AdmissionDecision.Rejected)
                {
                    AddFinding(findings, new DiagnosticFinding(
                        "L1_MEM_REJECTED",
                        RootCauseCategory.InsufficientMemory,
                        DiagnosticSeverity.Error,
                        "ResourceScheduler",
                        resPlan.DecisionReason,
                        "Close memory-intensive host applications to free >= 4 GB RAM before launching AVD."));
                    mem = ReadinessState.Blocked;
                    cpu = ReadinessState.NotTested;
                }
                else if (resPlan.Admission == AdmissionDecision.ApprovedDegraded)
                {
                    mem = resPlan.MemoryPressureWarning ? ReadinessState.Degraded : ReadinessState.Ready;
                    cpu = ReadinessState.Degraded;
                }
                else
                {
                    mem = ReadinessState.Ready;
                    cpu = ReadinessState.Ready;
                }
            }

            ReadinessState storage = ReadinessState.Unknown;
            if (storRep is not null)
            {
                if (storRep.Decision != StorageAdmissionDecision.Approved)
                {
                    AddFinding(findings, new DiagnosticFinding(
                        "L1_STORAGE_REJECTED",
                        RootCauseCategory.StorageCapacity,
                        DiagnosticSeverity.Error,
                        "StorageManager",
                        storRep.Reason,
                        "Free disk space or adjust InstanceDiskQuotaBytes within safe volume reserve."));
                    storage = ReadinessState.Blocked;
                }
                else
                {
                    storage = storRep.Pressure is DiskPressureLevel.High or DiskPressureLevel.Critical
                        ? ReadinessState.Degraded
                        : ReadinessState.Ready;
                }
            }

            return (mem, cpu, storage);
        }

        private static ReadinessState EvaluateHostGraphicsReadiness(GraphicsCapabilityReport gfx, List<DiagnosticFinding> findings)
        {
            switch (gfx.OverallGraphicsState)
            {
                case GraphicsBackendState.Available:
                    if (gfx.SharedMemoryPressureRisk)
                    {
                        AddFinding(findings, new DiagnosticFinding(
                            "L2_GFX_SHARED_MEM_PRESSURE",
                            RootCauseCategory.InsufficientMemory,
                            DiagnosticSeverity.Warning,
                            "AdaptiveGraphics",
                            $"Active integrated GPU '{gfx.PrimaryHardwareAdapter?.Name}' relies on shared system RAM under high memory pressure.",
                            "Free host RAM or assign discrete GPU via Windows Graphics Settings if available."));
                        return ReadinessState.Degraded;
                    }
                    return ReadinessState.Ready;

                case GraphicsBackendState.SoftwareFallbackOnly:
                    return ReadinessState.Degraded;

                case GraphicsBackendState.Unavailable:
                    AddFinding(findings, new DiagnosticFinding(
                        "L2_GFX_DRIVER_UNAVAILABLE",
                        RootCauseCategory.GraphicsDriver,
                        DiagnosticSeverity.Error,
                        "AdaptiveGraphics",
                        gfx.Errors.FirstOrDefault() ?? "Graphics driver verification failed.",
                        "Install or repair Windows WDDM display drivers."));
                    return ReadinessState.Blocked;

                case GraphicsBackendState.Unsupported:
                    AddFinding(findings, new DiagnosticFinding(
                        "L2_GFX_UNSUPPORTED",
                        RootCauseCategory.UnsupportedBackend,
                        DiagnosticSeverity.Error,
                        "AdaptiveGraphics",
                        gfx.Errors.FirstOrDefault() ?? "No supported hardware graphics adapter available.",
                        "Enable hardware GPU adapter or explicitly allow software fallback in VirtualizationPolicy."));
                    return ReadinessState.Unsupported;

                default:
                    return ReadinessState.Unknown;
            }
        }

        private static ReadinessState EvaluateAvdSpecificReadiness(AvdValidationReport avd, List<DiagnosticFinding> findings)
        {
            if (avd.ConfigurationStatus == AvdValidationStatus.Invalid)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_AVD_CONFIG_INVALID",
                    RootCauseCategory.InvalidEnvironmentConfiguration,
                    DiagnosticSeverity.Error,
                    $"AVD:{avd.AvdName}",
                    avd.Errors.FirstOrDefault() ?? "AVD configuration is invalid.",
                    "Repair config.ini or recreate AVD using Android Studio AVD Manager."));
                return ReadinessState.Blocked;
            }
            if (avd.ArchitectureCompatibilityStatus == AvdValidationStatus.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_AVD_ABI_UNSUPPORTED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    $"AVD:{avd.AvdName}",
                    avd.Errors.FirstOrDefault() ?? $"Guest ABI '{avd.Configuration.GuestAbi}' is unsupported on host.",
                    "Use an AVD configured with an ABI matching host architecture."));
                return ReadinessState.Unsupported;
            }
            if (avd.ImageCompatibilityStatus is AvdValidationStatus.Invalid or AvdValidationStatus.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_AVD_IMAGE_MISSING",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    $"AVD:{avd.AvdName}",
                    avd.Errors.FirstOrDefault() ?? "AVD system image is missing or incompatible.",
                    "Install the matching system image referenced by image.sysdir.1."));
                return avd.ImageCompatibilityStatus == AvdValidationStatus.Unsupported ? ReadinessState.Unsupported : ReadinessState.Blocked;
            }
            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateAvdGraphicsReadiness(
            AvdGraphicsCompatibilityReport avdGfx,
            ReadinessState hostGfxState,
            List<DiagnosticFinding> findings)
        {
            if (!avdGfx.IsGpuCompatible)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_AVD_GFX_UNSUPPORTED",
                    RootCauseCategory.UnsupportedBackend,
                    DiagnosticSeverity.Error,
                    $"AVD:{avdGfx.AvdName}/Graphics",
                    avdGfx.Errors.FirstOrDefault() ?? $"AVD graphics mode '{avdGfx.ConfiguredAvdGpuMode}' is unsupported.",
                    $"Set hw.gpu.mode to a supported backend (recommended: '{avdGfx.VerifiedCompatibleBackend}')."));
                return ReadinessState.Unsupported;
            }
            return hostGfxState;
        }

        private static ReadinessState EvaluateAvdStorageReadiness(
            AvdVirtualStorageReport stor,
            ReadinessState hostStorState,
            List<DiagnosticFinding> findings)
        {
            if (stor.Status is VirtualStorageStatus.Corrupted or VirtualStorageStatus.Missing or VirtualStorageStatus.UnsupportedFormat or VirtualStorageStatus.InsufficientSpace)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L2_AVD_STORAGE_ERROR",
                    stor.Status == VirtualStorageStatus.InsufficientSpace ? RootCauseCategory.StorageCapacity : RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    $"AVD:{stor.AvdName}/Storage",
                    stor.Errors.FirstOrDefault() ?? $"AVD virtual storage status: {stor.Status}.",
                    "Verify virtual disk files and free sufficient disk capacity."));
                return stor.Status == VirtualStorageStatus.UnsupportedFormat ? ReadinessState.Unsupported : ReadinessState.Blocked;
            }
            return hostStorState;
        }

        private static ReadinessState EvaluateKernelReportReadiness(
            KernelImageVerificationReport kRep,
            List<DiagnosticFinding> findings)
        {
            string imgLabel = kRep.Provenance.DeclaredApiLevel is not null
                ? $"Kernel:android-{kRep.Provenance.DeclaredApiLevel}"
                : "Kernel";

            if (kRep.ArtifactAvailabilityStatus == KernelVerificationStatus.Invalid)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_KERNEL_MISSING",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    imgLabel,
                    kRep.Errors.FirstOrDefault() ?? "Official kernel artifact missing in system image directory.",
                    "Reinstall the official Android system image via SDK Manager."));
                return ReadinessState.Blocked;
            }

            if (kRep.IntegrityVerificationStatus == KernelVerificationStatus.Invalid)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_KERNEL_INTEGRITY_ERROR",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    imgLabel,
                    kRep.Errors.FirstOrDefault() ?? "Kernel artifact failed header or SHA-256 integrity verification.",
                    "Re-download clean official system image via Android SDK Manager."));
                return ReadinessState.Blocked;
            }

            if (kRep.ArchitectureCompatibilityStatus == KernelVerificationStatus.Unsupported ||
                kRep.EmulatorCompatibilityStatus == KernelVerificationStatus.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_KERNEL_UNSUPPORTED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    imgLabel,
                    kRep.Errors.FirstOrDefault() ?? "Kernel architecture or required emulator version is unsupported.",
                    "Use an x86_64 system image and update Android Emulator to meet source.properties requirements."));
                return ReadinessState.Unsupported;
            }

            if (kRep.OverallStaticStatus == KernelVerificationStatus.Unknown)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_KERNEL_UNKNOWN",
                    RootCauseCategory.Unknown,
                    DiagnosticSeverity.Warning,
                    imgLabel,
                    kRep.Warnings.FirstOrDefault() ?? "Kernel metadata or provenance incomplete.",
                    "Verify official source.properties and emulator version."));
                return ReadinessState.Unknown;
            }

            if (kRep.Provenance.HasNonStockAuxiliaryFiles)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_KERNEL_NONSTOCK_AUX",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Warning,
                    imgLabel,
                    kRep.Warnings.FirstOrDefault(w => w.Contains("Non-stock", StringComparison.OrdinalIgnoreCase))
                        ?? "Non-stock auxiliary files present in system image directory.",
                    "Verify system image provenance if a clean stock Android development image is required."));
                return ReadinessState.Degraded;
            }

            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateDriverReportReadiness(
            DeviceDriverCompatibilityReport dRep,
            List<DiagnosticFinding> findings)
        {
            string label = dRep.KernelReport.Provenance.DeclaredApiLevel is not null
                ? $"Drivers:android-{dRep.KernelReport.Provenance.DeclaredApiLevel}"
                : "Drivers";

            if (dRep.OverallStaticCompatibility == KernelVerificationStatus.Invalid)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_DRV_INCOMPATIBLE",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    label,
                    dRep.Errors.FirstOrDefault() ?? "Device driver compatibility metadata is invalid or missing dependencies.",
                    "Verify system image files (kernel-ranchu, ramdisk.img, system.img, advancedFeatures.ini)."));
                return ReadinessState.Blocked;
            }

            if (dRep.OverallStaticCompatibility == KernelVerificationStatus.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_DRV_UNSUPPORTED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    label,
                    dRep.Errors.FirstOrDefault() ?? "Kernel architecture or GKI KMI version is unsupported for virtual device drivers.",
                    "Use an official system image with matching x86_64 architecture and compatible GKI KMI branch."));
                return ReadinessState.Unsupported;
            }

            if (dRep.OverallStaticCompatibility == KernelVerificationStatus.Unknown)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_DRV_UNKNOWN",
                    RootCauseCategory.Unknown,
                    DiagnosticSeverity.Warning,
                    label,
                    dRep.Warnings.FirstOrDefault() ?? "Driver metadata (advancedFeatures.ini or KMI version) is incomplete.",
                    "Ensure official SDK system image metadata files are present."));
                return ReadinessState.Unknown;
            }

            if (dRep.ProvenanceStatus == ImageProvenanceStatus.ModifiedOrUnknownProvenance)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_DRV_PROVENANCE_MODIFIED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Warning,
                    label,
                    dRep.Warnings.FirstOrDefault(w => w.Contains("ModifiedOrUnknown", StringComparison.OrdinalIgnoreCase))
                        ?? "System image shows signs of modification; excluded from clean QA baseline.",
                    "Use a clean, verified stock Android system image for standard QA acceptance."));
                return ReadinessState.Degraded;
            }

            if (dRep.ProvenanceStatus == ImageProvenanceStatus.UnverifiedImage)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_DRV_PROVENANCE_UNVERIFIED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Warning,
                    label,
                    "System image provenance is unverified (missing source.properties, package.xml, or VerifiedBootParams.textproto).",
                    "Install official system image via Android SDK Manager."));
                return ReadinessState.Degraded;
            }

            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateBinderReportReadiness(
            BinderIpcCompatibilityReport bRep,
            List<DiagnosticFinding> findings)
        {
            if (!bRep.PermissionIsolationEnforced)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_BINDER_PERMISSION_DENIED",
                    RootCauseCategory.InvalidEnvironmentConfiguration,
                    DiagnosticSeverity.Error,
                    "BinderIPC",
                    bRep.Errors.FirstOrDefault() ?? "Unauthorized Binder target service denied.",
                    "Restrict Binder QA tests strictly to project-owned 'com.androidsynccontrol.qa.' namespace."));
                return ReadinessState.Blocked;
            }

            if (bRep.OverallStaticStatus == KernelVerificationStatus.Invalid)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_BINDER_METADATA_UNAVAILABLE",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    "BinderIPC",
                    bRep.Errors.FirstOrDefault() ?? "Required kernel, system image, or AIDL contract metadata is invalid.",
                    "Verify system image artifacts and authorized AIDL contract file."));
                return ReadinessState.Blocked;
            }

            if (bRep.OverallStaticStatus == KernelVerificationStatus.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_BINDER_UNSUPPORTED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    "BinderIPC",
                    bRep.Errors.FirstOrDefault() ?? "System image kernel/ABI is unsupported for Binder IPC verification.",
                    "Use a compatible x86_64 official Android development system image."));
                return ReadinessState.Unsupported;
            }

            if (bRep.ImageProvenance != ImageProvenanceStatus.VerifiedOfficialImage)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_BINDER_PROVENANCE_UNVERIFIED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Warning,
                    "BinderIPC",
                    $"System image provenance is {bRep.ImageProvenance}; Binder QA verification requires a clean stock image.",
                    "Use an unmodified stock Android SDK system image for Binder acceptance."));
                return ReadinessState.Degraded;
            }

            if (bRep.InterfaceCompatibility == DeviceCapabilityState.Unknown)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_BINDER_INTERFACE_UNKNOWN",
                    RootCauseCategory.Unknown,
                    DiagnosticSeverity.Info,
                    "BinderIPC",
                    "Static kernel/userspace Binder metadata present, but AIDL contract path was not supplied and live Guest Binder test is NotTested.",
                    "Supply authorized IAuthorizedDiagnosticsService.aidl and run instrumentation test once Live AVD is unblocked."));
                return ReadinessState.NotTested;
            }

            // Never equate static compatibility with live runtime PASS!
            if (bRep.RuntimeVerificationState != DeviceCapabilityState.RuntimeVerified)
                return ReadinessState.NotTested;

            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateGuestMemoryReadiness(
            GuestMemoryCompatibilityReport gmRep,
            List<DiagnosticFinding> findings)
        {
            if (gmRep.PrimaryErrorCategory == GuestMemoryErrorCategory.InvalidGuestMemoryConfiguration)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_MEM_CONFIG_INVALID",
                    RootCauseCategory.InvalidEnvironmentConfiguration,
                    DiagnosticSeverity.Error,
                    "GuestMemory",
                    gmRep.Errors.FirstOrDefault() ?? "Invalid AVD guest memory configuration.",
                    "Configure hw.ramSize within policy bounds [MinGuestRamMb..MaxGuestRamMb]."));
                return ReadinessState.Blocked;
            }

            if (gmRep.PrimaryErrorCategory == GuestMemoryErrorCategory.HostInsufficientMemory)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_MEM_HOST_INSUFFICIENT",
                    RootCauseCategory.InsufficientMemory,
                    DiagnosticSeverity.Error,
                    "GuestMemory",
                    gmRep.Errors.FirstOrDefault() ?? "Host physical memory insufficient for guest allocation.",
                    "Free host RAM before launching Android Guest; never override admission safety reserve."));
                return ReadinessState.Blocked;
            }

            if (gmRep.OverallStaticStatus == KernelVerificationStatus.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_MEM_KERNEL_UNSUPPORTED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    "GuestMemory",
                    gmRep.Errors.FirstOrDefault() ?? "Kernel image is unsupported for guest memory verification.",
                    "Use a supported official x86_64 Android development image."));
                return ReadinessState.Unsupported;
            }

            if (gmRep.PrimaryErrorCategory == GuestMemoryErrorCategory.RuntimeResourcePressure)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_MEM_PRESSURE_DEGRADED",
                    RootCauseCategory.InsufficientMemory,
                    DiagnosticSeverity.Warning,
                    "GuestMemory",
                    gmRep.Pressure.Rationale,
                    "Monitor host memory pressure and defer non-critical background workloads."));
                return ReadinessState.Degraded;
            }

            if (gmRep.RuntimeVerificationState != DeviceCapabilityState.RuntimeVerified)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_MEM_TELEMETRY_UNAVAILABLE",
                    RootCauseCategory.Unknown,
                    DiagnosticSeverity.Info,
                    "GuestMemory",
                    "Live Android Guest memory telemetry (MemAvailable/Cached/ManagedHeap/NativeHeap) is Unavailable/NotTested.",
                    "Run bounded AndroidMemoryFixture inside an admitted live Android Guest to verify runtime memory behavior."));
                return ReadinessState.NotTested;
            }

            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateFilesystemReadiness(
            GuestFilesystemCompatibilityReport fsRep,
            List<DiagnosticFinding> findings)
        {
            switch (fsRep.PrimaryErrorCategory)
            {
                case FilesystemErrorCategory.MissingPartitionArtifact:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_FS_PARTITION_MISSING",
                        RootCauseCategory.ImageCompatibility,
                        DiagnosticSeverity.Error,
                        "GuestFilesystem",
                        fsRep.Errors.FirstOrDefault() ?? "Required Android partition image artifact is missing.",
                        "Reinstall the official Android SDK system image."));
                    return ReadinessState.Blocked;

                case FilesystemErrorCategory.UnsupportedFilesystemFormat:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_FS_FORMAT_UNSUPPORTED",
                        RootCauseCategory.ImageCompatibility,
                        DiagnosticSeverity.Error,
                        "GuestFilesystem",
                        fsRep.Errors.FirstOrDefault() ?? "Unsupported or corrupted Guest filesystem image format.",
                        "Use an official Android system image with EXT4/EROFS/F2FS/GPT Android partitions."));
                    return ReadinessState.Unsupported;

                case FilesystemErrorCategory.IntegrityMismatch:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_FS_INTEGRITY_MISMATCH",
                        RootCauseCategory.ImageCompatibility,
                        DiagnosticSeverity.Error,
                        "GuestFilesystem",
                        fsRep.Errors.FirstOrDefault() ?? "Partition SHA-256 integrity verification mismatch.",
                        "Re-download a clean verified system image via Android SDK Manager."));
                    return ReadinessState.Blocked;

                case FilesystemErrorCategory.InsufficientStorage:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_FS_STORAGE_INSUFFICIENT",
                        RootCauseCategory.StorageCapacity,
                        DiagnosticSeverity.Error,
                        "GuestFilesystem",
                        fsRep.Errors.FirstOrDefault() ?? "Insufficient host storage capacity for Guest storage operations.",
                        "Free disk space on the Windows volume before starting Android Guest."));
                    return ReadinessState.Blocked;

                case FilesystemErrorCategory.PermissionFailure:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_FS_PERMISSION_DENIED",
                        RootCauseCategory.InvalidEnvironmentConfiguration,
                        DiagnosticSeverity.Error,
                        "GuestFilesystem",
                        fsRep.Errors.FirstOrDefault() ?? "Storage ownership boundary or permission policy violated.",
                        "Restrict QA storage fixtures strictly to app-scoped project storage."));
                    return ReadinessState.Blocked;

                case FilesystemErrorCategory.IoError:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_FS_IO_ERROR",
                        RootCauseCategory.StorageCapacity,
                        DiagnosticSeverity.Error,
                        "GuestFilesystem",
                        fsRep.Errors.FirstOrDefault() ?? "I/O error while inspecting partition artifact.",
                        "Check file locks, permissions, and disk health."));
                    return ReadinessState.Blocked;

                case FilesystemErrorCategory.UnverifiedProvenance:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_FS_PROVENANCE_UNVERIFIED",
                        RootCauseCategory.ImageCompatibility,
                        DiagnosticSeverity.Warning,
                        "GuestFilesystem",
                        $"System image provenance is {fsRep.ImageProvenance}; excluded from clean filesystem QA baseline.",
                        "Use a verified unmodified stock Android SDK image for baseline QA."));
                    return ReadinessState.Degraded;
            }

            if (fsRep.RuntimeVerificationState != DeviceCapabilityState.RuntimeVerified)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L3_FS_RUNTIME_UNAVAILABLE",
                    RootCauseCategory.Unknown,
                    DiagnosticSeverity.Info,
                    "GuestFilesystem",
                    "Static partition headers verified, but live Guest mount state and statvfs space remain NotTested.",
                    "Run bounded AndroidFilesystemFixture inside an admitted live Android Guest to verify runtime storage."));
                return ReadinessState.NotTested;
            }

            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateSecurityReadiness(
            KernelSecurityDecisionReport secRep,
            List<DiagnosticFinding> findings)
        {
            switch (secRep.OverallDecision)
            {
                case SecurityDecisionStatus.Blocked:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_SEC_BLOCKED",
                        RootCauseCategory.InvalidEnvironmentConfiguration,
                        DiagnosticSeverity.Error,
                        "KernelSecurity",
                        secRep.RootCauseAttribution,
                        "Resolve the blocking security boundary or upstream artifact failure before proceeding."));
                    return ReadinessState.Blocked;

                case SecurityDecisionStatus.Conflicting:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_SEC_CONFLICT",
                        RootCauseCategory.ConflictingProbe,
                        DiagnosticSeverity.Error,
                        "KernelSecurity",
                        secRep.RootCauseAttribution,
                        "Reconcile conflicting security evidence (e.g., AVB metadata vs modified ramdisk/provenance) using an unmodified stock SDK image."));
                    return ReadinessState.Blocked;

                case SecurityDecisionStatus.Failed:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_SEC_FAILED",
                        RootCauseCategory.ImageCompatibility,
                        DiagnosticSeverity.Error,
                        "KernelSecurity",
                        secRep.RootCauseAttribution,
                        "Replace untrusted or failed security artifacts with verified official Android SDK images."));
                    return ReadinessState.Blocked;

                case SecurityDecisionStatus.Unknown:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_SEC_UNKNOWN",
                        RootCauseCategory.Unknown,
                        DiagnosticSeverity.Warning,
                        "KernelSecurity",
                        secRep.RootCauseAttribution,
                        "Supply fresh, complete security evidence (SELinux policy / Verified Boot metadata) or run live Guest verification."));
                    return ReadinessState.Unknown;

                case SecurityDecisionStatus.NotTested:
                    AddFinding(findings, new DiagnosticFinding(
                        "L3_SEC_RUNTIME_NOT_TESTED",
                        RootCauseCategory.Unknown,
                        DiagnosticSeverity.Info,
                        "KernelSecurity",
                        secRep.RootCauseAttribution,
                        "Boot an admitted clean stock Android Guest to verify live SELinux enforcement and Verified Boot state."));
                    return ReadinessState.NotTested;

                default:
                    return ReadinessState.Ready;
            }
        }

        private static ReadinessState EvaluateBuildToolchainReadiness(
            AndroidBuildToolchainInventory tc,
            List<DiagnosticFinding> findings)
        {
            if (tc.JdkJavac.State != CapabilityState.Available)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_JDK_MISSING",
                    RootCauseCategory.SdkInstallation,
                    DiagnosticSeverity.Error,
                    "AndroidBuildToolchain",
                    tc.JdkJavac.Diagnostic ?? "Compatible JDK (>= 11) not found.",
                    "Install JDK 17 and configure JAVA_HOME or PATH."));
                return ReadinessState.Blocked;
            }

            if (tc.AndroidPlatformJar.State != CapabilityState.Available)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_PLATFORM_JAR_MISSING",
                    RootCauseCategory.SdkInstallation,
                    DiagnosticSeverity.Error,
                    "AndroidBuildToolchain",
                    tc.AndroidPlatformJar.Diagnostic ?? "Android SDK platform android.jar missing.",
                    tc.RecommendedInstallCommands.FirstOrDefault() ?? "Install an official Android SDK platform via sdkmanager."));
                return ReadinessState.Blocked;
            }

            if (!tc.CanPackageAndSignApk)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_BUILD_TOOLS_MISSING",
                    RootCauseCategory.SdkInstallation,
                    DiagnosticSeverity.Warning,
                    "AndroidBuildToolchain",
                    $"Android SDK Build Tools incomplete ({string.Join(", ", tc.MissingDependencies)}). Java compile works; AIDL/APK packaging blocked.",
                    tc.RecommendedInstallCommands.FirstOrDefault() ?? "After user approval, install Android SDK Build Tools via sdkmanager \"build-tools;34.0.0\"."));
                return ReadinessState.Degraded;
            }

            return ReadinessState.Ready;
        }

        private static ReadinessState EvaluateSystemImageCompatibilityReadiness(
            SystemImageCompatibilityReport rep,
            List<DiagnosticFinding> findings)
        {
            switch (rep.OverallStaticStatus)
            {
                case SystemImageCompatibilityStatus.Unsupported:
                    AddFinding(findings, new DiagnosticFinding(
                        "L4_SYSIMG_ARCH_UNSUPPORTED",
                        RootCauseCategory.ImageCompatibility,
                        DiagnosticSeverity.Error,
                        "SystemImageCompatibility",
                        rep.Errors.FirstOrDefault() ?? "System image guest ABI is unsupported on this host architecture.",
                        "Install an official system image matching the host CPU architecture."));
                    return ReadinessState.Unsupported;

                case SystemImageCompatibilityStatus.Incompatible:
                    AddFinding(findings, new DiagnosticFinding(
                        "L4_SYSIMG_INCOMPATIBLE",
                        RootCauseCategory.ImageCompatibility,
                        DiagnosticSeverity.Error,
                        "SystemImageCompatibility",
                        rep.Errors.FirstOrDefault() ?? "System image metadata or partition layout failed static compatibility verification.",
                        "Reinstall a clean official Android SDK system image via sdkmanager."));
                    return ReadinessState.Blocked;

                case SystemImageCompatibilityStatus.DegradedProvenance:
                    AddFinding(findings, new DiagnosticFinding(
                        "L4_SYSIMG_PROVENANCE_DEGRADED",
                        RootCauseCategory.ImageCompatibility,
                        DiagnosticSeverity.Warning,
                        "SystemImageCompatibility",
                        rep.Warnings.FirstOrDefault() ?? $"System image provenance is {rep.ImageProvenance}; excluded from clean QA baseline.",
                        "Use an unmodified official stock Android SDK system image for clean baseline QA."));
                    return ReadinessState.Degraded;

                case SystemImageCompatibilityStatus.Unknown:
                    AddFinding(findings, new DiagnosticFinding(
                        "L4_SYSIMG_UNKNOWN",
                        RootCauseCategory.Unknown,
                        DiagnosticSeverity.Warning,
                        "SystemImageCompatibility",
                        rep.Warnings.FirstOrDefault() ?? "System image metadata or provenance could not be fully verified.",
                        "Verify official source.properties, package.xml, and build.prop in the system image directory."));
                    return ReadinessState.Unknown;

                case SystemImageCompatibilityStatus.CompatibleStatic:
                    if (rep.RuntimeVerificationState != DeviceCapabilityState.RuntimeVerified)
                    {
                        AddFinding(findings, new DiagnosticFinding(
                            "L4_SYSIMG_RUNTIME_NOT_TESTED",
                            RootCauseCategory.Unknown,
                            DiagnosticSeverity.Info,
                            "SystemImageCompatibility",
                            $"Static OS metadata (API {rep.OsMetadata.SdkApiLevel}) and partition layout verified, but live Guest boot remains NotTested.",
                            "Boot an admitted clean stock Android Guest to verify live OS mount & init state."));
                        return ReadinessState.NotTested;
                    }
                    return ReadinessState.Ready;

                default:
                    return ReadinessState.NotTested;
            }
        }

        private static ReadinessState EvaluateBootArchitectureReadiness(
            BootVerificationReport rep,
            List<DiagnosticFinding> findings)
        {
            if (rep.StaticCompatibility == BootVerificationStatus.Failed)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_BOOT_STATIC_FAILED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    "BootArchitecture",
                    rep.Errors.FirstOrDefault() ?? $"Static boot verification failed ({rep.FailureClassification}).",
                    "Verify official system image artifacts and init dependency graph."));
                return ReadinessState.Blocked;
            }

            if (rep.StaticCompatibility == BootVerificationStatus.Degraded)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_BOOT_PROVENANCE_DEGRADED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Warning,
                    "BootArchitecture",
                    rep.Warnings.FirstOrDefault() ?? $"Boot baseline degraded due to image provenance ({rep.ImageProvenance}).",
                    "Use an unmodified official stock Android SDK image for clean boot verification."));
                return ReadinessState.Degraded;
            }

            if (rep.RuntimeEvidence == BootVerificationStatus.Blocked || rep.FailureClassification == BootFailureClassification.AdmissionRejected)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_BOOT_RUNTIME_BLOCKED",
                    RootCauseCategory.InsufficientMemory,
                    DiagnosticSeverity.Warning,
                    "BootArchitecture",
                    $"Static boot checks={rep.StaticCompatibility}; live Guest boot blocked by host admission.",
                    "Free host RAM and verify WHPX before attempting live Android boot."));
                return ReadinessState.Blocked;
            }

            if (rep.BootCompletion == BootVerificationStatus.Passed)
                return ReadinessState.Ready;

            return rep.StaticCompatibility == BootVerificationStatus.Unknown
                ? ReadinessState.Unknown
                : ReadinessState.NotTested;
        }

        private static ReadinessState EvaluateSystemConfigurationReadiness(
            SystemConfigurationReport rep,
            List<DiagnosticFinding> findings)
        {
            if (rep.OverallStaticStatus == ConfigurationValidationStatus.Unsupported)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_SYS_CFG_UNSUPPORTED",
                    RootCauseCategory.InvalidEnvironmentConfiguration,
                    DiagnosticSeverity.Error,
                    "SystemConfiguration",
                    rep.Findings.FirstOrDefault()?.Message ?? "Unsupported configuration schema or backend.",
                    "Migrate configuration to a supported schema version and backend."));
                return ReadinessState.Unsupported;
            }

            if (rep.OverallStaticStatus == ConfigurationValidationStatus.Invalid)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_SYS_CFG_INVALID",
                    RootCauseCategory.InvalidEnvironmentConfiguration,
                    DiagnosticSeverity.Error,
                    "SystemConfiguration",
                    rep.Findings.FirstOrDefault()?.Message ?? "System configuration validation failed.",
                    "Correct invalid fields in HostInfrastructureConfig before committing."));
                return ReadinessState.Blocked;
            }

            if (rep.OverallStaticStatus == ConfigurationValidationStatus.Conflicting)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_SYS_CFG_CONFLICTING",
                    RootCauseCategory.InvalidEnvironmentConfiguration,
                    DiagnosticSeverity.Warning,
                    "SystemConfiguration",
                    rep.Findings.FirstOrDefault()?.Message ?? "Conflicting configuration sources detected.",
                    "Reconcile environment variables and persisted configuration to a single source."));
                return ReadinessState.Degraded;
            }

            if (rep.RuntimeVerificationStatus == ConfigurationValidationStatus.RuntimeBlocked)
                return ReadinessState.Blocked;

            return rep.OverallStaticStatus == ConfigurationValidationStatus.Unknown
                ? ReadinessState.Unknown
                : ReadinessState.Ready;
        }

        private static ReadinessState EvaluateSystemServicesReadiness(
            SystemServicesReport rep,
            List<DiagnosticFinding> findings)
        {
            if (rep.OverallStaticStatus == SystemServiceStatus.Failed)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_SYSSVC_FAILED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Error,
                    "SystemServices",
                    rep.Errors.FirstOrDefault() ?? $"Android System Services static check failed ({rep.PrimaryFailureCategory}).",
                    "Verify Binder AIDL contract, fixture manifest isolation, and system image integrity."));
                return ReadinessState.Blocked;
            }

            if (rep.OverallStaticStatus == SystemServiceStatus.Blocked)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_SYSSVC_BLOCKED",
                    rep.PrimaryFailureCategory == ServiceFailureCategory.PermissionDenied
                        ? RootCauseCategory.InvalidEnvironmentConfiguration
                        : RootCauseCategory.InsufficientMemory,
                    DiagnosticSeverity.Warning,
                    "SystemServices",
                    rep.Warnings.FirstOrDefault() ?? rep.Errors.FirstOrDefault() ?? $"System Services blocked ({rep.PrimaryFailureCategory}).",
                    "Ensure project-owned QA namespace and sufficient Host RAM before live Guest testing."));
                return ReadinessState.Blocked;
            }

            if (rep.OverallStaticStatus == SystemServiceStatus.Degraded)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_SYSSVC_DEGRADED",
                    RootCauseCategory.ImageCompatibility,
                    DiagnosticSeverity.Warning,
                    "SystemServices",
                    rep.Warnings.FirstOrDefault() ?? "System Services verified with degraded image provenance or warnings.",
                    "Use a clean official stock system image for baseline QA."));
                return ReadinessState.Degraded;
            }

            return rep.RuntimeVerificationState == DeviceCapabilityState.RuntimeVerified
                ? ReadinessState.Ready
                : ReadinessState.NotTested;
        }

        private static ReadinessState EvaluateNativeToolchainReadiness(
            NativeToolchainInventory tc,
            List<DiagnosticFinding> findings)
        {
            if (tc.IsNativeToolchainReady)
                return ReadinessState.Ready;

            AddFinding(findings, new DiagnosticFinding(
                "L5_NATIVE_TOOLCHAIN_UNAVAILABLE",
                RootCauseCategory.SdkInstallation,
                DiagnosticSeverity.Warning,
                "NativeToolchain",
                $"NDK={tc.NdkState} ({tc.NdkVersion ?? "missing"}), Missing=[{string.Join(", ", tc.MissingDependencies)}]",
                "Install official Android NDK via Android SDK Manager."));
            return ReadinessState.Blocked;
        }

        private static ReadinessState EvaluateFrameworkPerformanceReadiness(
            FrameworkPerformanceReport rep,
            List<DiagnosticFinding> findings)
        {
            if (rep.MemorySnapshot.HostAdmission == AdmissionDecision.Rejected)
            {
                AddFinding(findings, new DiagnosticFinding(
                    "L4_PERF_HOST_BLOCKED",
                    RootCauseCategory.InsufficientMemory,
                    DiagnosticSeverity.Warning,
                    "FrameworkPerformance",
                    rep.MemorySnapshot.Summary,
                    "Free host RAM before starting live Android Guest performance profiling."));
                return ReadinessState.Blocked;
            }

            if (rep.RuntimeVerificationState != DeviceCapabilityState.RuntimeVerified)
                return ReadinessState.NotTested;

            return ReadinessState.Ready;
        }

        private static ReadinessState MapAvdStatus(AvdValidationStatus s) => s switch
        {
            AvdValidationStatus.Valid => ReadinessState.Ready,
            AvdValidationStatus.Unsupported => ReadinessState.Unsupported,
            AvdValidationStatus.Invalid or AvdValidationStatus.RuntimeBlocked => ReadinessState.Blocked,
            _ => ReadinessState.Unknown,
        };

        private static ReadinessState CombineReadiness(ReadinessState a, ReadinessState b)
        {
            if (a == ReadinessState.NotTested) return b;
            if (b == ReadinessState.NotTested) return a;
            if (a == ReadinessState.Unsupported || b == ReadinessState.Unsupported) return ReadinessState.Unsupported;
            if (a == ReadinessState.Blocked || b == ReadinessState.Blocked) return ReadinessState.Blocked;
            if (a == ReadinessState.Unknown || b == ReadinessState.Unknown) return ReadinessState.Unknown;
            if (a == ReadinessState.Degraded || b == ReadinessState.Degraded) return ReadinessState.Degraded;
            return ReadinessState.Ready;
        }

        private static ReadinessState ComputeOverallReadiness(ReadinessState[] axes)
        {
            if (axes.Any(a => a == ReadinessState.Unsupported)) return ReadinessState.Unsupported;
            if (axes.Any(a => a == ReadinessState.Blocked)) return ReadinessState.Blocked;
            if (axes.Any(a => a == ReadinessState.Unknown)) return ReadinessState.Unknown;
            if (axes.Any(a => a == ReadinessState.Degraded)) return ReadinessState.Degraded;
            if (axes.All(a => a == ReadinessState.NotTested)) return ReadinessState.NotTested;
            return ReadinessState.Ready;
        }

        private static UnifiedReadinessReport BuildAbortReport(
            ReadinessState state,
            RuntimeObservationState obs,
            DiagnosticFinding finding)
        {
            var now = DateTimeOffset.UtcNow;
            return new UnifiedReadinessReport(
                OverallReadiness: state,
                SdkReadiness: ReadinessState.Unknown,
                SystemImageReadiness: ReadinessState.Unknown,
                AvdConfigurationReadiness: ReadinessState.NotTested,
                HardwareAccelerationReadiness: ReadinessState.Unknown,
                MemoryAdmissionReadiness: ReadinessState.Unknown,
                CpuAdmissionReadiness: ReadinessState.Unknown,
                StorageAdmissionReadiness: ReadinessState.Unknown,
                GraphicsCompatibilityReadiness: ReadinessState.Unknown,
                ConfigurationIntegrityReadiness: ReadinessState.Unknown,
                RuntimeObservation: obs,
                PrimaryBlocker: finding,
                Findings: new[] { finding },
                LowMemoryLightModeActive: false,
                UiSummaryLine: FormatUiSummaryLine(state, finding, now),
                VerifiedAtUtc: now,
                DiagnosticDurationMs: 0);
        }

        private static string FormatUiSummaryLine(ReadinessState overall, DiagnosticFinding? primary, DateTimeOffset verifiedAt)
        {
            string ts = verifiedAt.ToLocalTime().ToString("HH:mm:ss");
            if (primary is null)
                return $"[L2 Diagnostics: {overall}] All checks passed | Verified {ts}";
            return $"[L2 Diagnostics: {overall}] {primary.Component} ({primary.ErrorCode}): {primary.Evidence} | Action: {primary.RecommendedAction} | Verified {ts}";
        }

        private static void AddFinding(List<DiagnosticFinding> list, DiagnosticFinding finding)
        {
            if (list.Count < MaxFindingsPerReport * 2)
                list.Add(finding);
        }

        private void LogFinding(DiagnosticFinding finding)
        {
            _hostController.Diagnostics.TryRecord(
                severity: finding.Severity,
                component: finding.Component,
                operation: "RuntimeDiagnostics",
                message: $"{finding.Evidence} | Action: {finding.RecommendedAction}",
                errorCode: finding.ErrorCode,
                errorCategory: finding.Category.ToString());
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _gate.Dispose();
        }
    }
}

