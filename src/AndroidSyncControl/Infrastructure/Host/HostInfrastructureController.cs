using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Networking;
using AndroidSyncControl.Infrastructure.Host.Processes;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;
using AndroidSyncControl.Infrastructure.AndroidOs.Configuration;
using AndroidSyncControl.Infrastructure.AndroidOs.Diagnostics;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.AndroidOs.Performance;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemServices;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.NativeRuntime;
using AndroidSyncControl.Infrastructure.NativeRuntime.Art;
using AndroidSyncControl.Infrastructure.NativeRuntime.Hal;
using AndroidSyncControl.Infrastructure.NativeRuntime.Jni;
using AndroidSyncControl.Infrastructure.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization.SetupWizard;

namespace AndroidSyncControl.Infrastructure.Host
{
    public enum HostInitializationState
    {
        Uninitialized = 0,
        Initializing = 1,
        Ready = 2,
        Degraded = 3,
        Failed = 4,
        Disposed = 5,
    }

    public enum HostHealthState
    {
        Initializing = 0,
        Healthy = 1,
        Degraded = 2,
        Critical = 3,
        Unavailable = 4,
    }

    public sealed record HostInfrastructureConfig
    {
        public int SchemaVersion { get; init; } = 1;
        public ResourcePolicyConfig ResourcePolicy { get; init; } = new();
        public StoragePolicyConfig StoragePolicy { get; init; } = new();
        public ProcessLifecyclePolicy ProcessPolicy { get; init; } = new();
        public PortAllocationPolicy PortPolicy { get; init; } = new();
        public ObservabilityPolicyConfig ObservabilityPolicy { get; init; } = new();
        public VirtualizationEnginePolicyConfig VirtualizationPolicy { get; init; } = new();

        public void Validate()
        {
            if (SchemaVersion < 1)
                throw new ArgumentOutOfRangeException(nameof(SchemaVersion));
            ResourcePolicy.Validate();
            StoragePolicy.Validate();
            ProcessPolicy.Validate();
            PortPolicy.Validate();
            ObservabilityPolicy.Validate();
            VirtualizationPolicy.Validate();
        }
    }

    public sealed record HostAdmissionResult(
        bool Allowed,
        string Reason,
        ResourceAllocationPlan? ResourcePlan,
        StorageAdmissionReport? StorageReport,
        HypervisorCapabilityReport? HypervisorReport);

    public sealed record HostInfrastructureStatusSnapshot(
        HostInitializationState InitState,
        ConfigRecoveryStatus ConfigStatus,
        string? ConfigError,
        HostHardwareSnapshot? Hardware,
        HypervisorCapabilityReport? Hypervisor,
        ResourceAllocationPlan? LastResourceAdmission,
        StorageAdmissionReport? LastStorageAdmission,
        LifecycleStateSnapshot Lifecycle,
        HostMetricsSummary Metrics,
        long InitializationLatencyMs,
        string? LastAdmissionReason,
        string SummaryText,
        HostHealthState HealthState = HostHealthState.Initializing,
        SamplingMode SamplingMode = SamplingMode.Idle,
        long ConfigGeneration = 0,
        DateTimeOffset CapturedAtUtc = default);

    public sealed record ManagedInstanceHandle(
        string InstanceId,
        Process Process,
        EmulatorPortLease PortLease);

    /// <summary>
    /// L1 Composition Controller — unifies all 9 hardened L1 infrastructure services into a single
    /// deterministic runtime lifecycle for AndroidSyncControl (SSOT, zero duplicate services).
    /// </summary>
    public sealed class HostInfrastructureController : IDisposable
    {
        private readonly string _defaultStorageDir;
        private readonly AtomicConfigStore<HostInfrastructureConfig> _configStore;
        private readonly HostHardwareDiscovery _hardwareDiscovery;
        private readonly HypervisorCapabilityService _hypervisorService;
        private readonly Func<CancellationToken, Task<HostHardwareSnapshot>>? _hardwareProbeOverride;
        private readonly Func<CancellationToken, Task<HypervisorCapabilityReport>>? _hypervisorProbeOverride;

        private readonly SemaphoreSlim _opGate = new(1, 1);
        private readonly object _monitorLock = new();
        private readonly object _notifyLock = new();
        private readonly ConcurrentDictionary<string, ManagedInstanceHandle> _activeInstances = new(StringComparer.OrdinalIgnoreCase);

        private HostInfrastructureConfig _config = new();
        private long _configGeneration;
        private HostMetricsRingBuffer _metrics;
        private HostDiagnosticLogBuffer _diagnostics;
        private readonly KernelObservabilityAnalyzer _observabilityAnalyzer = new();
        private AdaptiveResourceScheduler _scheduler;
        private SnapshotIntegrityManager _storageManager;
        private InstanceLifecycleStateMachine _lifecycleFsm;
        private WindowsJobObjectSupervisor _processSupervisor;
        private PortAllocationService _portAllocator;

        // Demand-driven (lazy) L2–L4 service registry — zero startup footprint until accessed
        private readonly ServiceCompositionRegistry _services;

        private CancellationTokenSource? _monitorCts;
        private Task? _monitorTask;
        private HostHealthState _lastHealthState = HostHealthState.Initializing;
        private string? _lastNotifiedSignature;
        private DateTimeOffset _lastNotificationUtc = DateTimeOffset.MinValue;
        private long _uiNotificationsDelivered;
        private long _uiNotificationsCoalesced;

        private HostInitializationState _initState = HostInitializationState.Uninitialized;
        private ConfigRecoveryStatus _configStatus = ConfigRecoveryStatus.NotFound;
        private string? _configError;
        private HostHardwareSnapshot? _lastHardware;
        private HypervisorCapabilityReport? _lastHypervisor;
        private ResourceAllocationPlan? _lastResourcePlan;
        private StorageAdmissionReport? _lastStorageReport;
        private string? _lastAdmissionReason;
        private long _initLatencyMs;
        private int _disposed;

        public event Action<HostInfrastructureStatusSnapshot>? StatusChanged;

        public HostInfrastructureConfig Config => _config;

        public bool TryUpdateAndroidSdkPath(string? sdkPath, out string? error)
        {
            ThrowIfDisposed();
            error = null;
            string? normalized = string.IsNullOrWhiteSpace(sdkPath) ? null : Path.GetFullPath(sdkPath.Trim());
            if (normalized is not null)
            {
                if (!Directory.Exists(normalized))
                {
                    error = $"Thư mục Android SDK không tồn tại: '{normalized}'.";
                    return false;
                }

                bool hasTools = Directory.Exists(Path.Combine(normalized, "platform-tools")) ||
                                Directory.Exists(Path.Combine(normalized, "emulator")) ||
                                Directory.Exists(Path.Combine(normalized, "platforms")) ||
                                Directory.Exists(Path.Combine(normalized, "system-images"));
                if (!hasTools)
                {
                    error = "Thư mục đã chọn không chứa platform-tools, emulator, platforms hoặc system-images.";
                    return false;
                }
            }

            try
            {
                var nextPolicy = _config.VirtualizationPolicy with { ConfiguredSdkPath = normalized };
                nextPolicy.Validate();
                var nextConfig = _config with { VirtualizationPolicy = nextPolicy };
                _configStore.Save(nextConfig);
                _config = nextConfig;
                Interlocked.Increment(ref _configGeneration);
                if (_services.IsAnyServiceInitialized)
                {
                    _services.SdkDiscovery.InvalidateCache();
                    _services.AvdConfiguration.InvalidateCache();
                    _services.DiagnosticsEngine.InvalidateCache();
                }
                NotifyStatus(GetStatusSnapshot(), isCritical: true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
        public InstanceLifecycleStateMachine LifecycleFsm => _lifecycleFsm;
        public HostMetricsRingBuffer Metrics => _metrics;
        public HostDiagnosticLogBuffer Diagnostics => _diagnostics;
        public KernelObservabilityAnalyzer ObservabilityAnalyzer => _observabilityAnalyzer;
        public PortAllocationService PortAllocator => _portAllocator;
        public SnapshotIntegrityManager StorageManager => _storageManager;
        public WindowsJobObjectSupervisor ProcessSupervisor => _processSupervisor;
        public AdaptiveResourceScheduler ResourceScheduler => _scheduler;
        public AndroidSdkDiscoveryService SdkDiscovery => _services.SdkDiscovery;
        public AvdConfigurationService AvdConfiguration => _services.AvdConfiguration;
        public HardwareAccelerationVerifier AccelerationVerifier => _services.AccelerationVerifier;
        public VirtualStorageService VirtualStorage => _services.VirtualStorage;
        public AdaptiveGraphicsService GraphicsService => _services.GraphicsService;
        public RuntimeDiagnosticService DiagnosticsEngine => _services.DiagnosticsEngine;
        public KernelImageVerificationService KernelVerifier => _services.KernelVerifier;
        public DeviceDriverCompatibilityService DriverCompatibility => _services.DriverCompatibility;
        public BinderIpcValidationService BinderValidator => _services.BinderValidator;
        public GuestMemoryValidationService GuestMemoryValidator => _services.GuestMemoryValidator;
        public GuestFilesystemCompatibilityService FilesystemValidator => _services.FilesystemValidator;
        public KernelSecurityVerificationEngine SecurityEngine => _services.SecurityEngine;
        public AndroidBuildToolchainService BuildToolchain => _services.BuildToolchain;
        public SystemImageCompatibilityService SystemImageValidator => _services.SystemImageValidator;
        public AndroidBootVerificationService BootVerifier => _services.BootVerifier;
        public ApkInventoryService ApkInventory => _services.ApkInventory;
        public DevelopmentToolDiscovery DevelopmentTools => _services.DevelopmentTools;
        public SystemConfigurationService SystemConfiguration => _services.SystemConfiguration;
        public AndroidSystemServicesService SystemServices => _services.SystemServices;
        public FrameworkPerformanceService FrameworkPerformance => _services.FrameworkPerformance;
        public NativeToolchainDiscoveryService NativeToolchainDiscovery => _services.NativeToolchainDiscovery;
        public NativeBuildVerificationService NativeBuildVerifier => _services.NativeBuildVerifier;
        public ArtRuntimeVerificationService ArtRuntimeVerifier => _services.ArtRuntimeVerifier;
        public JniVerificationService JniVerifier => _services.JniVerifier;
        public HalVerificationService HalVerifier => _services.HalVerifier;
        public EmulatorSetupWizardService SetupWizard => _services.SetupWizard;
        public bool IsVirtualizationLayerInitialized => _services.IsAnyServiceInitialized;
        internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        public string DefaultStorageDirectory => _defaultStorageDir;
        public HostInitializationState InitializationState => _initState;
        public HostHealthState HealthState => EvaluateHealthState();
        public SamplingMode CurrentSamplingMode => ResolveCurrentSamplingMode();
        public TimeSpan CurrentSamplingInterval => _config.ObservabilityPolicy.ResolveInterval(ResolveCurrentSamplingMode());
        public bool IsMonitoringActive { get { lock (_monitorLock) return _monitorTask is not null && !_monitorTask.IsCompleted; } }
        public long UiNotificationsDelivered => Interlocked.Read(ref _uiNotificationsDelivered);
        public long UiNotificationsCoalesced => Interlocked.Read(ref _uiNotificationsCoalesced);

        public HostInfrastructureController(
            string configFilePath,
            string defaultStorageDir,
            Func<CancellationToken, Task<HostHardwareSnapshot>>? hardwareProbeOverride = null,
            Func<CancellationToken, Task<HypervisorCapabilityReport>>? hypervisorProbeOverride = null)
        {
            if (string.IsNullOrWhiteSpace(configFilePath))
                throw new ArgumentException("Config file path is required.", nameof(configFilePath));
            if (string.IsNullOrWhiteSpace(defaultStorageDir))
                throw new ArgumentException("Default storage directory is required.", nameof(defaultStorageDir));

            _defaultStorageDir = Path.GetFullPath(defaultStorageDir);
            _configStore = new AtomicConfigStore<HostInfrastructureConfig>(configFilePath, expectedSchemaVersion: 1);
            _hardwareDiscovery = new HostHardwareDiscovery();
            _hypervisorService = new HypervisorCapabilityService();
            _hardwareProbeOverride = hardwareProbeOverride;
            _hypervisorProbeOverride = hypervisorProbeOverride;

            // Default policy-backed services (rebuilt if persisted config overrides policies)
            _metrics = new HostMetricsRingBuffer(
                _config.ObservabilityPolicy.RingBufferCapacity,
                _config.ObservabilityPolicy.MinSamplesForPercentiles);
            _diagnostics = new HostDiagnosticLogBuffer(_config.ObservabilityPolicy);
            _scheduler = new AdaptiveResourceScheduler(_config.ResourcePolicy);
            _storageManager = new SnapshotIntegrityManager(_config.StoragePolicy);
            _lifecycleFsm = new InstanceLifecycleStateMachine(_config.ProcessPolicy.MaxRecoveryRetries);
            _processSupervisor = new WindowsJobObjectSupervisor(_config.ProcessPolicy);
            _portAllocator = new PortAllocationService(_config.PortPolicy);
            _services = new ServiceCompositionRegistry(this, _hypervisorService, _configStore);
        }

        public async Task<HostInfrastructureStatusSnapshot> InitializeAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            await _opGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_initState is HostInitializationState.Ready or HostInitializationState.Degraded)
                    return GetStatusSnapshot();

                _initState = HostInitializationState.Initializing;
                var sw = Stopwatch.StartNew();

                // 1. Load & validate centralized L1 configuration via AtomicConfigStore
                var loadRes = _configStore.LoadWithRecovery();
                _configStatus = loadRes.Status;
                if (loadRes.Status == ConfigRecoveryStatus.NotFound)
                {
                    _config = new HostInfrastructureConfig();
                    _config.Validate();
                    _configStore.Save(_config);
                    _configStatus = ConfigRecoveryStatus.LoadedPrimary;
                    _configError = null;
                }
                else if (loadRes.Value is not null &&
                         loadRes.Status is ConfigRecoveryStatus.LoadedPrimary
                             or ConfigRecoveryStatus.MigratedFromLegacy
                             or ConfigRecoveryStatus.RecoveredFromBackup)
                {
                    try
                    {
                        loadRes.Value.Validate();
                        _config = loadRes.Value;
                        _configError = null;
                        ApplyPolicyServices(_config);
                    }
                    catch (Exception ex)
                    {
                        _configError = $"Invalid L1 configuration: {ex.Message}";
                        _initState = HostInitializationState.Failed;
                        sw.Stop();
                        _initLatencyMs = sw.ElapsedMilliseconds;
                        _diagnostics.TryRecord(DiagnosticSeverity.Error, "HostController", "Initialize",
                            _configError, durationMs: _initLatencyMs, errorCode: "L1_CFG_INVALID", errorCategory: "Configuration");
                        var failSnap = GetStatusSnapshot();
                        NotifyStatus(failSnap, isCritical: true);
                        return failSnap;
                    }
                }
                else
                {
                    _configError = loadRes.Message;
                    _initState = HostInitializationState.Failed;
                    sw.Stop();
                    _initLatencyMs = sw.ElapsedMilliseconds;
                    _diagnostics.TryRecord(DiagnosticSeverity.Error, "HostController", "Initialize",
                        _configError ?? "Configuration load failed.", durationMs: _initLatencyMs, errorCode: "L1_CFG_LOAD_FAILED", errorCategory: "Configuration");
                    var failSnap = GetStatusSnapshot();
                    NotifyStatus(failSnap, isCritical: true);
                    return failSnap;
                }

                if (_configStatus == ConfigRecoveryStatus.RecoveredFromBackup)
                {
                    _diagnostics.TryRecord(DiagnosticSeverity.Warning, "HostController", "ConfigRecovery",
                        "Host configuration recovered from verified backup.", errorCode: "L1_CFG_RECOVERED", errorCategory: "Configuration");
                }

                // 2. Async hardware & hypervisor discovery (off UI thread)
                var hwTask = _hardwareProbeOverride is not null
                    ? _hardwareProbeOverride(ct)
                    : _hardwareDiscovery.DiscoverAsync(forceRefresh: false, ct);
                var hvTask = _hypervisorProbeOverride is not null
                    ? _hypervisorProbeOverride(ct)
                    : _hypervisorService.ProbeAsync(ct);

                await Task.WhenAll(hwTask, hvTask).ConfigureAwait(false);
                _lastHardware = await hwTask.ConfigureAwait(false);
                _lastHypervisor = await hvTask.ConfigureAwait(false);

                // 3. Initial admission evaluation (resource + storage)
                bool hvOk = _lastHypervisor.PreferredBackend != HypervisorBackend.None;
                _lastResourcePlan = _scheduler.ComputeBudget(
                    _lastHardware,
                    new GuestResourceRequest(ActiveInstances: 1, HardwareVirtualizationSupported: hvOk));
                _lastStorageReport = _storageManager.EvaluateStorageAdmission(_defaultStorageDir, additionalRequiredBytes: 0);

                _lastAdmissionReason = BuildAdmissionSummary(_lastResourcePlan, _lastStorageReport, _lastHypervisor, requireHypervisor: true);

                // 4. Record baseline host telemetry into bounded ring buffer (explicit null for unavailable sensors)
                long totalMb = _lastHardware.MemoryInfo.TotalPhysicalBytes / (1024L * 1024L);
                long availMb = _lastHardware.MemoryInfo.AvailablePhysicalBytes / (1024L * 1024L);
                long? committedMb = _lastHardware.MemoryInfo.CommittedBytes.HasValue
                    ? _lastHardware.MemoryInfo.CommittedBytes.Value / (1024L * 1024L)
                    : null;
                var baselineTs = DateTimeOffset.UtcNow;
                _metrics.Record(new HostMetricSample(
                    baselineTs,
                    CpuPercent: null,
                    RamUsedMb: Math.Max(0, totalMb - availMb),
                    RamAvailableMb: availMb,
                    FrameTimeMs: null,
                    CrashCount: 0,
                    HostCommittedMb: committedMb));
                _observabilityAnalyzer.IngestHostTelemetrySample(totalMb, availMb, committedMb, baselineTs);

                sw.Stop();
                _initLatencyMs = sw.ElapsedMilliseconds;

                bool degraded = !hvOk
                    || _lastResourcePlan.Admission != AdmissionDecision.Approved
                    || _lastStorageReport.Decision != StorageAdmissionDecision.Approved
                    || _configStatus == ConfigRecoveryStatus.RecoveredFromBackup;

                _initState = degraded ? HostInitializationState.Degraded : HostInitializationState.Ready;
                _lastHealthState = EvaluateHealthState();
                _diagnostics.TryRecord(
                    degraded ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info,
                    "HostController",
                    "Initialize",
                    $"Host initialized ({_initState}, Health={_lastHealthState}).",
                    durationMs: _initLatencyMs,
                    errorCategory: degraded ? "Readiness" : null);

                var snap = GetStatusSnapshot();
                NotifyStatus(snap, isCritical: true);
                return snap;
            }
            finally
            {
                _opGate.Release();
            }
        }

        public async Task<HostAdmissionResult> EvaluateAdmissionAsync(
            string instanceStorageDir,
            GuestResourceRequest? request = null,
            long additionalStorageBytes = 0,
            bool requireHypervisor = true,
            long? overrideFreeDiskBytesForTesting = null,
            long? overrideTotalDiskBytesForTesting = null,
            CancellationToken ct = default,
            bool requireFreshMemory = false)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (_initState == HostInitializationState.Failed || !string.IsNullOrEmpty(_configError))
                return new HostAdmissionResult(false, _configError ?? "Host configuration is invalid.", null, null, _lastHypervisor);

            // Launch-time admission ALWAYS reads fresh live physical RAM via DiscoverDynamicOnlyAsync
            // (never relies on stale cached RAM or cached diagnostic reports, and never re-probes DXGI!)
            var hw = _hardwareProbeOverride is not null
                ? await _hardwareProbeOverride(ct).ConfigureAwait(false)
                : (requireFreshMemory
                    ? await _hardwareDiscovery.DiscoverDynamicOnlyAsync(ct).ConfigureAwait(false)
                    : await _hardwareDiscovery.DiscoverAsync(forceRefresh: false, ct).ConfigureAwait(false));
            var hv = _lastHypervisor ?? (_hypervisorProbeOverride is not null
                ? await _hypervisorProbeOverride(ct).ConfigureAwait(false)
                : await _hypervisorService.ProbeAsync(ct).ConfigureAwait(false));

            _lastHardware = hw;
            _lastHypervisor = hv;

            bool hvAvailable = hv.PreferredBackend != HypervisorBackend.None;
            var req = (request ?? new GuestResourceRequest(ActiveInstances: Math.Max(1, _activeInstances.Count + 1)))
                with { HardwareVirtualizationSupported = hvAvailable };

            var resPlan = _scheduler.ComputeBudget(hw, req);
            var storageRep = _storageManager.EvaluateStorageAdmission(
                instanceStorageDir,
                additionalStorageBytes,
                overrideFreeDiskBytesForTesting,
                overrideTotalDiskBytesForTesting);

            _lastResourcePlan = resPlan;
            _lastStorageReport = storageRep;

            if (requireHypervisor && !hvAvailable)
            {
                string reason = $"Hypervisor unavailable: {hv.Summary}";
                _lastAdmissionReason = reason;
                _diagnostics.TryRecord(DiagnosticSeverity.Warning, "HostController", "EvaluateAdmission",
                    reason, errorCode: "L1_HV_UNAVAILABLE", errorCategory: "Virtualization");
                NotifyStatusIfSubscribed(isCritical: true);
                return new HostAdmissionResult(false, reason, resPlan, storageRep, hv);
            }

            if (resPlan.Admission == AdmissionDecision.Rejected)
            {
                _lastAdmissionReason = resPlan.DecisionReason;
                _diagnostics.TryRecord(DiagnosticSeverity.Warning, "HostController", "EvaluateAdmission",
                    resPlan.DecisionReason, errorCode: "L1_RES_REJECTED", errorCategory: "Resources");
                NotifyStatusIfSubscribed(isCritical: true);
                return new HostAdmissionResult(false, resPlan.DecisionReason, resPlan, storageRep, hv);
            }

            if (storageRep.Decision != StorageAdmissionDecision.Approved)
            {
                _lastAdmissionReason = storageRep.Reason;
                _diagnostics.TryRecord(DiagnosticSeverity.Warning, "HostController", "EvaluateAdmission",
                    storageRep.Reason, errorCode: "L1_STORAGE_REJECTED", errorCategory: "Storage");
                NotifyStatusIfSubscribed(isCritical: true);
                return new HostAdmissionResult(false, storageRep.Reason, resPlan, storageRep, hv);
            }

            _lastAdmissionReason = "Admission approved.";
            NotifyStatusIfSubscribed(isCritical: false);
            return new HostAdmissionResult(true, "Admission approved.", resPlan, storageRep, hv);
        }

        public async Task<(ManagedInstanceHandle? Handle, HostAdmissionResult Admission)> StartInstanceAsync(
            string instanceId,
            string instanceStorageDir,
            ProcessStartInfo startInfo,
            Func<Process, CancellationToken, Task<bool>> readinessCheck,
            GuestResourceRequest? request = null,
            long additionalStorageBytes = 0,
            bool requireHypervisor = true,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ArgumentNullException.ThrowIfNull(startInfo);
            ArgumentNullException.ThrowIfNull(readinessCheck);

            await _opGate.WaitAsync(ct).ConfigureAwait(false);
            EmulatorPortLease? lease = null;
            try
            {
                if (_activeInstances.ContainsKey(instanceId))
                {
                    var dup = new HostAdmissionResult(false, $"Instance '{instanceId}' is already running.", _lastResourcePlan, _lastStorageReport, _lastHypervisor);
                    return (null, dup);
                }

                // Launch-time admission MUST evaluate fresh live host memory (never stale cache)
                var admission = await EvaluateAdmissionAsync(
                    instanceStorageDir, request, additionalStorageBytes, requireHypervisor, ct: ct, requireFreshMemory: true).ConfigureAwait(false);
                if (!admission.Allowed)
                {
                    RecordFailureMetric();
                    return (null, admission);
                }

                lease = _portAllocator.Allocate(instanceId, ownerToken: instanceId);
                var proc = await _processSupervisor.StartSupervisedAsync(
                    instanceId, startInfo, _lifecycleFsm, readinessCheck, ct).ConfigureAwait(false);

                if (proc is null)
                {
                    _portAllocator.Release(instanceId, ownerToken: instanceId);
                    RecordFailureMetric();
                    var failAdm = admission with { Allowed = false, Reason = _processSupervisor.LastErrorMessage ?? "Supervised startup failed." };
                    _lastAdmissionReason = failAdm.Reason;
                    _diagnostics.TryRecord(DiagnosticSeverity.Error, "HostController", "StartInstance",
                        failAdm.Reason, instanceId: instanceId, errorCode: "L1_PROC_START_FAILED", errorCategory: "Process");
                    NotifyStatus(GetStatusSnapshot(), isCritical: true);
                    return (null, failAdm);
                }

                var handle = new ManagedInstanceHandle(instanceId, proc, lease);
                _activeInstances[instanceId] = handle;
                _diagnostics.TryRecord(DiagnosticSeverity.Info, "HostController", "StartInstance",
                    $"Instance '{instanceId}' started on ports {lease.ConsolePort}/{lease.AdbPort}.", instanceId: instanceId);
                NotifyStatus(GetStatusSnapshot(), isCritical: true);
                return (handle, admission);
            }
            catch
            {
                if (lease is not null)
                    _portAllocator.Release(instanceId, ownerToken: instanceId);
                throw;
            }
            finally
            {
                _opGate.Release();
            }
        }

        public async Task<bool> StopInstanceAsync(string instanceId, CancellationToken ct = default)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            await _opGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_activeInstances.TryRemove(instanceId, out var handle))
                    return false;

                _lifecycleFsm.TryTransition(InstanceState.Stopping, $"Stopping {instanceId}");
                bool stopped = await _processSupervisor.TerminateOwnedProcessAsync(
                    handle.Process, _config.ProcessPolicy.ShutdownTimeout, ct).ConfigureAwait(false);
                handle.Process.Dispose();
                _portAllocator.Release(instanceId, ownerToken: handle.PortLease.OwnerToken);
                _lifecycleFsm.TryTransition(stopped ? InstanceState.Stopped : InstanceState.Failed, $"Stopped {instanceId}");
                _diagnostics.TryRecord(
                    stopped ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
                    "HostController",
                    "StopInstance",
                    stopped ? $"Instance '{instanceId}' stopped cleanly." : $"Instance '{instanceId}' did not exit cleanly.",
                    instanceId: instanceId,
                    errorCode: stopped ? null : "L1_PROC_STOP_INCOMPLETE",
                    errorCategory: stopped ? null : "Process");
                NotifyStatus(GetStatusSnapshot(), isCritical: true);
                return stopped;
            }
            finally
            {
                _opGate.Release();
            }
        }

        /// <summary>
        /// Starts the single canonical adaptive monitoring loop (idempotent; prevents duplicate workers).
        /// Uses asynchronous Task.Delay with adaptive intervals — zero busy-waiting, zero static re-probing.
        /// </summary>
        public bool StartMonitoring()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            lock (_monitorLock)
            {
                if (_monitorTask is not null && !_monitorTask.IsCompleted)
                    return false;

                _monitorCts?.Dispose();
                _monitorCts = new CancellationTokenSource();
                var token = _monitorCts.Token;
                _monitorTask = Task.Run(() => RunAdaptiveMonitoringLoopAsync(token), token);
            }

            _diagnostics.TryRecord(DiagnosticSeverity.Info, "HostController", "StartMonitoring",
                $"Adaptive monitoring started (mode={ResolveCurrentSamplingMode()}, interval={CurrentSamplingInterval.TotalMilliseconds:F0}ms).");
            return true;
        }

        /// <summary>
        /// Gracefully stops the adaptive monitoring loop and awaits completion without hanging.
        /// </summary>
        public async Task StopMonitoringAsync()
        {
            Task? taskToAwait;
            CancellationTokenSource? ctsToCancel;
            lock (_monitorLock)
            {
                ctsToCancel = _monitorCts;
                taskToAwait = _monitorTask;
                _monitorCts = null;
                _monitorTask = null;
            }

            if (ctsToCancel is not null)
            {
                try { ctsToCancel.Cancel(); } catch { }
            }

            if (taskToAwait is not null)
            {
                try { await taskToAwait.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }

            ctsToCancel?.Dispose();
        }

        /// <summary>
        /// Executes a single low-overhead dynamic telemetry collection cycle (dynamic RAM + health evaluation).
        /// Reuses static CPU/GPU capability cache; never spawns subprocesses or blocks the UI thread.
        /// </summary>
        public async Task<HostMetricSample> CollectDynamicTelemetrySampleAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var hw = _hardwareProbeOverride is not null
                ? await _hardwareProbeOverride(ct).ConfigureAwait(false)
                : await _hardwareDiscovery.DiscoverAsync(forceRefresh: false, ct).ConfigureAwait(false);
            _lastHardware = hw;

            bool hvAvailable = _lastHypervisor is not null && _lastHypervisor.PreferredBackend != HypervisorBackend.None;
            var resPlan = _scheduler.ComputeBudget(
                hw,
                new GuestResourceRequest(
                    ActiveInstances: Math.Max(1, _activeInstances.Count),
                    HardwareVirtualizationSupported: hvAvailable));
            _lastResourcePlan = resPlan;

            long totalMb = hw.MemoryInfo.IsAvailable ? hw.MemoryInfo.TotalPhysicalBytes / (1024L * 1024L) : 0;
            long availMb = hw.MemoryInfo.IsAvailable ? hw.MemoryInfo.AvailablePhysicalBytes / (1024L * 1024L) : 0;
            long? committedMb = hw.MemoryInfo.IsAvailable && hw.MemoryInfo.CommittedBytes.HasValue
                ? hw.MemoryInfo.CommittedBytes.Value / (1024L * 1024L)
                : null;

            var tickTs = DateTimeOffset.UtcNow;
            var sample = new HostMetricSample(
                TimestampUtc: tickTs,
                CpuPercent: null, // No real per-tick host CPU sensor bound yet -> explicit Unavailable
                RamUsedMb: Math.Max(0, totalMb - availMb),
                RamAvailableMb: availMb,
                FrameTimeMs: null, // No active Guest compositor frame source -> explicit Unavailable
                CrashCount: 0,
                HostCommittedMb: committedMb);

            _metrics.Record(sample);
            _observabilityAnalyzer.IngestHostTelemetrySample(totalMb, availMb, committedMb, tickTs);

            var newHealth = EvaluateHealthState();
            var prevHealth = _lastHealthState;
            if (newHealth != prevHealth)
            {
                _lastHealthState = newHealth;
                string healthMsg = $"Host health transitioned {prevHealth} -> {newHealth} (MemPressure={resPlan.MemoryPressure}).";
                var sev = newHealth is HostHealthState.Critical or HostHealthState.Unavailable ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning;
                _diagnostics.TryRecord(
                    sev,
                    "HostController",
                    "HealthTransition",
                    healthMsg,
                    errorCategory: "Health");
                _observabilityAnalyzer.EventCorrelator.TryRecordEvent(
                    KernelObservabilityAnalyzer.GetMonotonicTimestampMs(),
                    sev,
                    "HostController",
                    "HealthTransition",
                    TelemetryScope.Host,
                    healthMsg);
                NotifyStatusIfSubscribed(isCritical: newHealth is HostHealthState.Critical or HostHealthState.Unavailable);
            }
            else
            {
                NotifyStatusIfSubscribed(isCritical: false);
            }

            return sample;
        }

        public SamplingMode ResolveCurrentSamplingMode()
        {
            var fsm = _lifecycleFsm.GetSnapshot();
            return ResolveCurrentSamplingModeCore(fsm, EvaluateHealthStateCore(fsm));
        }

        private SamplingMode ResolveCurrentSamplingModeCore(LifecycleStateSnapshot fsm, HostHealthState health)
        {
            if (_initState == HostInitializationState.Initializing
                || fsm.State is InstanceState.Initializing or InstanceState.Booting or InstanceState.Stopping or InstanceState.Recovering)
            {
                return SamplingMode.Transition;
            }

            if (_lastResourcePlan?.MemoryPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical
                || _lastStorageReport?.Pressure is DiskPressureLevel.High or DiskPressureLevel.Critical
                || health == HostHealthState.Critical)
            {
                return SamplingMode.Pressure;
            }

            if (!_activeInstances.IsEmpty || fsm.State == InstanceState.Running)
                return SamplingMode.Active;

            return SamplingMode.Idle;
        }

        public HostHealthState EvaluateHealthState()
            => EvaluateHealthStateCore(_lifecycleFsm.GetSnapshot());

        private HostHealthState EvaluateHealthStateCore(LifecycleStateSnapshot fsm)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return HostHealthState.Unavailable;
            if (_initState is HostInitializationState.Uninitialized or HostInitializationState.Initializing)
                return HostHealthState.Initializing;
            if (_initState == HostInitializationState.Failed || !string.IsNullOrEmpty(_configError))
                return HostHealthState.Unavailable;
            if (_lastHardware is not null && !_lastHardware.MemoryInfo.IsAvailable)
                return HostHealthState.Unavailable;

            if (fsm.IsCircuitOpen
                || _lastResourcePlan?.MemoryPressure == MemoryPressureLevel.Critical
                || _lastStorageReport?.Pressure == DiskPressureLevel.Critical)
            {
                return HostHealthState.Critical;
            }

            bool hvMissing = _lastHypervisor is not null && _lastHypervisor.PreferredBackend == HypervisorBackend.None;
            bool resDegraded = _lastResourcePlan is not null && _lastResourcePlan.Admission != AdmissionDecision.Approved;
            bool storDegraded = _lastStorageReport is not null && _lastStorageReport.Decision != StorageAdmissionDecision.Approved;
            bool cfgRecovered = _configStatus == ConfigRecoveryStatus.RecoveredFromBackup;
            bool fsmFailed = fsm.State == InstanceState.Failed;

            if (hvMissing || resDegraded || storDegraded || cfgRecovered || fsmFailed)
                return HostHealthState.Degraded;

            return HostHealthState.Healthy;
        }

        public HostInfrastructureStatusSnapshot GetStatusSnapshot()
        {
            // Single FSM snapshot + cached RingBuffer summary (eliminates 3 redundant FSM locks & array clones)
            var fsmSnap = _lifecycleFsm.GetSnapshot();
            var metricsSnap = _metrics.Summarize(_config.ObservabilityPolicy.MinSamplesForPercentiles);
            var health = EvaluateHealthStateCore(fsmSnap);
            var mode = ResolveCurrentSamplingModeCore(fsmSnap, health);
            string summary = FormatUiSummary(_initState, health, _configStatus, _configError, _lastHypervisor, _lastResourcePlan, _lastStorageReport, fsmSnap);

            return new HostInfrastructureStatusSnapshot(
                InitState: _initState,
                ConfigStatus: _configStatus,
                ConfigError: _configError,
                Hardware: _lastHardware,
                Hypervisor: _lastHypervisor,
                LastResourceAdmission: _lastResourcePlan,
                LastStorageAdmission: _lastStorageReport,
                Lifecycle: fsmSnap,
                Metrics: metricsSnap,
                InitializationLatencyMs: _initLatencyMs,
                LastAdmissionReason: _lastAdmissionReason,
                SummaryText: summary,
                HealthState: health,
                SamplingMode: mode,
                ConfigGeneration: Interlocked.Read(ref _configGeneration),
                CapturedAtUtc: DateTimeOffset.UtcNow);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _initState = HostInitializationState.Disposed;

            CancellationTokenSource? cts;
            Task? monitorTask;
            lock (_monitorLock)
            {
                cts = _monitorCts;
                monitorTask = _monitorTask;
                _monitorCts = null;
                _monitorTask = null;
            }
            if (cts is not null)
            {
                try { cts.Cancel(); } catch { }
            }
            if (monitorTask is not null)
            {
                try { monitorTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
            }
            cts?.Dispose();

            foreach (var kv in _activeInstances)
            {
                _portAllocator.Release(kv.Key, ownerToken: kv.Value.PortLease.OwnerToken);
                try { kv.Value.Process.Dispose(); } catch { }
            }
            _activeInstances.Clear();

            _processSupervisor.Dispose();
            _services.Dispose();
            _hardwareDiscovery.Dispose();
            _opGate.Dispose();
        }

        private async Task RunAdaptiveMonitoringLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    await CollectDynamicTelemetrySampleAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _diagnostics.TryRecord(DiagnosticSeverity.Warning, "HostController", "MonitoringTick",
                        $"Telemetry collection error: {ex.Message}", errorCode: "L1_MONITOR_TICK_ERR", errorCategory: "Monitoring");
                }

                var delay = _config.ObservabilityPolicy.ResolveInterval(ResolveCurrentSamplingMode());
                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private void ApplyPolicyServices(HostInfrastructureConfig cfg)
        {
            _metrics = new HostMetricsRingBuffer(
                cfg.ObservabilityPolicy.RingBufferCapacity,
                cfg.ObservabilityPolicy.MinSamplesForPercentiles);
            _diagnostics = new HostDiagnosticLogBuffer(cfg.ObservabilityPolicy);
            _scheduler = new AdaptiveResourceScheduler(cfg.ResourcePolicy);
            _storageManager = new SnapshotIntegrityManager(cfg.StoragePolicy);
            _lifecycleFsm = new InstanceLifecycleStateMachine(cfg.ProcessPolicy.MaxRecoveryRetries);
            _portAllocator = new PortAllocationService(cfg.PortPolicy);
            var oldSup = _processSupervisor;
            _processSupervisor = new WindowsJobObjectSupervisor(cfg.ProcessPolicy);
            oldSup.Dispose();
            _services.ResetAndDisposeAll();
        }

        private void RecordFailureMetric()
        {
            long totalMb = (_lastHardware?.MemoryInfo.TotalPhysicalBytes ?? 0) / (1024L * 1024L);
            long availMb = (_lastHardware?.MemoryInfo.AvailablePhysicalBytes ?? 0) / (1024L * 1024L);
            _metrics.Record(new HostMetricSample(
                DateTimeOffset.UtcNow, CpuPercent: null, Math.Max(0, totalMb - availMb), availMb, FrameTimeMs: null, CrashCount: 1));
        }

        private static string BuildAdmissionSummary(
            ResourceAllocationPlan res,
            StorageAdmissionReport stor,
            HypervisorCapabilityReport hv,
            bool requireHypervisor)
        {
            if (requireHypervisor && hv.PreferredBackend == HypervisorBackend.None)
                return $"Hypervisor unavailable ({hv.Summary})";
            if (res.Admission == AdmissionDecision.Rejected)
                return res.DecisionReason;
            if (stor.Decision != StorageAdmissionDecision.Approved)
                return stor.Reason;
            return "Host ready for AVD instance.";
        }

        private static string FormatUiSummary(
            HostInitializationState init,
            HostHealthState health,
            ConfigRecoveryStatus cfgStatus,
            string? cfgErr,
            HypervisorCapabilityReport? hv,
            ResourceAllocationPlan? res,
            StorageAdmissionReport? stor,
            LifecycleStateSnapshot fsm)
        {
            if (!string.IsNullOrEmpty(cfgErr))
                return $"[L1 Host: {init}/{health}] Config Error: {cfgErr}";

            string hvText = hv is null ? "Unknown" : hv.PreferredBackend.ToString();
            string ramText = res is null
                ? "RAM: N/A"
                : $"RAM: {res.AvailablePhysicalMemoryMb}MB free ({res.Admission})";
            string extra = res?.Admission == AdmissionDecision.Rejected
                ? $" | {res.DecisionReason}"
                : (stor is not null && stor.Decision != StorageAdmissionDecision.Approved ? $" | {stor.Reason}" : string.Empty);
            string recText = cfgStatus == ConfigRecoveryStatus.RecoveredFromBackup ? " | Config Recovered(.bak)" : string.Empty;

            return $"[L1 Host: {init}/{health}] HV={hvText} | {ramText} | State={fsm.State}{recText}{extra}";
        }

        private void NotifyStatusIfSubscribed(bool isCritical)
        {
            // Avoid allocating a full HostInfrastructureStatusSnapshot when no UI subscriber is attached
            if (StatusChanged is null) return;
            NotifyStatus(GetStatusSnapshot(), isCritical);
        }

        private void NotifyStatus(HostInfrastructureStatusSnapshot snap, bool isCritical = false)
        {
            var handler = StatusChanged;
            if (handler is null) return;

            string signature = $"{(int)snap.InitState}|{(int)snap.HealthState}|{(int)snap.Lifecycle.State}|{snap.SummaryText}";
            var now = DateTimeOffset.UtcNow;

            bool shouldEmit;
            lock (_notifyLock)
            {
                if (isCritical)
                {
                    shouldEmit = true;
                }
                else
                {
                    bool changed = !string.Equals(signature, _lastNotifiedSignature, StringComparison.Ordinal);
                    bool intervalElapsed = (now - _lastNotificationUtc) >= _config.ObservabilityPolicy.MinUiNotificationInterval;
                    shouldEmit = changed && intervalElapsed;
                }

                if (shouldEmit)
                {
                    _lastNotifiedSignature = signature;
                    _lastNotificationUtc = now;
                }
            }

            if (!shouldEmit)
            {
                Interlocked.Increment(ref _uiNotificationsCoalesced);
                return;
            }

            Interlocked.Increment(ref _uiNotificationsDelivered);
            // Invoke external subscribers strictly outside _notifyLock to avoid deadlock/re-entrancy
            try { handler.Invoke(snap); } catch { /* isolate UI subscriber faults */ }
        }
    }
}

