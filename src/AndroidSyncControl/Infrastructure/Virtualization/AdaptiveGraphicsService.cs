using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;

namespace AndroidSyncControl.Infrastructure.Virtualization
{
    public enum GraphicsBackendState
    {
        Unknown = 0,
        Unavailable = 1,
        Unsupported = 2,
        SoftwareFallbackOnly = 3,
        Available = 4,
    }

    public sealed record HostGraphicsApiSupport(
        bool DxgiAvailable,
        bool OpenGlAvailable,
        bool VulkanLoaderAvailable);

    /// <summary>
    /// Point-in-time graphics telemetry snapshot.
    /// Every field without a real runtime measurement source MUST remain null with MetricAvailability.Unavailable.
    /// Never fabricates FPS, GPU utilization, or frame time values.
    /// </summary>
    public sealed record GraphicsTelemetrySnapshot(
        MetricAvailability UtilizationAvailability,
        double? GpuUtilizationPercent,
        MetricAvailability DedicatedVramAvailability,
        long? DedicatedVramUsedMb,
        MetricAvailability SharedMemoryAvailability,
        long? SharedMemoryUsedMb,
        MetricAvailability FrameTimeAvailability,
        double? FrameTimeMs,
        int RenderingFailureCount,
        DateTimeOffset CapturedAtUtc);

    public sealed record GraphicsCapabilityReport(
        GraphicsBackendState OverallGraphicsState,
        IReadOnlyList<HostGpuAdapter> Adapters,
        HostGpuAdapter? PrimaryHardwareAdapter,
        bool HasDiscreteGpu,
        bool HasIntegratedGpu,
        bool HasOnlySoftwareAdapters,
        bool DriverAvailable,
        HostGraphicsApiSupport SupportedHostApis,
        IReadOnlyList<string> SupportedEmulatorBackends,
        string RecommendedBackend,
        bool SharedMemoryPressureRisk,
        bool SoftwareFallbackAllowedByPolicy,
        GraphicsTelemetrySnapshot Telemetry,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset CapturedAtUtc,
        long DiscoveryDurationMs);

    public sealed record AvdGraphicsCompatibilityReport(
        string AvdName,
        string? ConfiguredAvdGpuMode,
        string? ConfiguredAvdGpuEnabled,
        GraphicsBackendState ConfiguredBackendState,
        string VerifiedCompatibleBackend,
        bool IsGpuCompatible,
        bool IsHostMemoryAdmissionApproved,
        GraphicsCapabilityReport HostGraphics,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors);

    /// <summary>
    /// L2.5 — Adaptive Graphics Engineering Service.
    /// Reuses L1 HostHardwareDiscovery (DXGI + Registry), AdaptiveResourceScheduler, HostMetricsRingBuffer,
    /// and L2 AndroidSdkDiscoveryService / AvdConfigurationService. Single-flight cached, cancellation-aware,
    /// evaluates graphics compatibility independently of host RAM admission, and never spoofs GPU identity
    /// or fabricates runtime rendering telemetry.
    /// </summary>
    public sealed class AdaptiveGraphicsService : IDisposable
    {
        private static readonly HashSet<string> OfficialEmulatorBackends = new(StringComparer.OrdinalIgnoreCase)
        {
            "auto", "host", "angle_indirect", "swiftshader_indirect", "guest", "off",
        };

        private readonly VirtualizationEnginePolicyConfig _policy;
        private readonly ResourcePolicyConfig _resourcePolicy;
        private readonly AdaptiveResourceScheduler _scheduler;
        private readonly HostInfrastructureController? _hostController;
        private readonly AvdConfigurationService? _avdConfiguration;
        private readonly Func<CancellationToken, Task<HostHardwareSnapshot>>? _hardwareOverride;
        private readonly Func<HostGraphicsApiSupport>? _apiProbeOverride;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile GraphicsCapabilityReport? _cached;
        private int _discoveryCount;
        private int _disposed;

        public int ExecutedDiscoveryCount => Volatile.Read(ref _discoveryCount);

        public AdaptiveGraphicsService(
            VirtualizationEnginePolicyConfig policy,
            ResourcePolicyConfig? resourcePolicy = null,
            HostInfrastructureController? hostController = null,
            AvdConfigurationService? avdConfiguration = null,
            Func<CancellationToken, Task<HostHardwareSnapshot>>? hardwareOverride = null,
            Func<HostGraphicsApiSupport>? apiProbeOverride = null)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _policy.Validate();
            _resourcePolicy = resourcePolicy ?? hostController?.Config.ResourcePolicy ?? new ResourcePolicyConfig();
            _scheduler = new AdaptiveResourceScheduler(_resourcePolicy);
            _hostController = hostController;
            _avdConfiguration = avdConfiguration;
            _hardwareOverride = hardwareOverride;
            _apiProbeOverride = apiProbeOverride;
        }

        public void InvalidateCache() => _cached = null;

        public async Task<GraphicsCapabilityReport> DiscoverCapabilitiesAsync(
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var now = DateTimeOffset.UtcNow;
            var snapshot = _cached;
            if (!forceRefresh && snapshot is not null && (now - snapshot.CapturedAtUtc) < _policy.GraphicsCacheTtl)
                return snapshot;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                now = DateTimeOffset.UtcNow;
                snapshot = _cached;
                if (!forceRefresh && snapshot is not null && (now - snapshot.CapturedAtUtc) < _policy.GraphicsCacheTtl)
                    return snapshot;

                var report = await ExecuteDiscoveryCoreAsync(ct).ConfigureAwait(false);
                _cached = report;
                return report;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Evaluates graphics backend compatibility for a specific AVD without mutating its config.ini.
        /// Explicitly separates GPU compatibility from host RAM admission.
        /// </summary>
        public async Task<AvdGraphicsCompatibilityReport> EvaluateAvdCompatibilityAsync(
            string avdRootIniPath,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (_avdConfiguration is null)
                throw new InvalidOperationException("AvdConfigurationService is required for AVD graphics compatibility evaluation.");

            var gpuTask = DiscoverCapabilitiesAsync(forceRefresh, ct);
            var avdTask = _avdConfiguration.ValidateAvdIniPathAsync(avdRootIniPath, forceRefresh, ct);
            await Task.WhenAll(gpuTask, avdTask).ConfigureAwait(false);

            var gpu = await gpuTask.ConfigureAwait(false);
            var avd = await avdTask.ConfigureAwait(false);

            var warnings = new List<string>(gpu.Warnings);
            var errors = new List<string>(gpu.Errors);

            string? cfgMode = avd.Configuration.GpuMode;
            string? cfgEnabled = avd.Configuration.GpuEnabled;
            string normalizedMode = string.IsNullOrWhiteSpace(cfgMode) ? "auto" : cfgMode.Trim();

            GraphicsBackendState cfgState;
            string verifiedBackend;

            if (string.Equals(cfgEnabled, "no", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedMode, "off", StringComparison.OrdinalIgnoreCase))
            {
                cfgState = _policy.AllowSoftwareGraphicsFallback
                    ? GraphicsBackendState.SoftwareFallbackOnly
                    : GraphicsBackendState.Unsupported;
                verifiedBackend = _resourcePolicy.SoftwareFallbackGpuBackend;
                warnings.Add("AVD configuration disables hardware GPU acceleration (hw.gpu.enabled=no or hw.gpu.mode=off).");
            }
            else if (!OfficialEmulatorBackends.Contains(normalizedMode))
            {
                cfgState = GraphicsBackendState.Unsupported;
                verifiedBackend = gpu.RecommendedBackend;
                errors.Add($"AVD specifies unsupported graphics backend '{normalizedMode}'.");
            }
            else if (string.Equals(normalizedMode, "auto", StringComparison.OrdinalIgnoreCase))
            {
                cfgState = gpu.OverallGraphicsState;
                verifiedBackend = gpu.RecommendedBackend;
            }
            else if (string.Equals(normalizedMode, "swiftshader_indirect", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(normalizedMode, "guest", StringComparison.OrdinalIgnoreCase))
            {
                cfgState = _policy.AllowSoftwareGraphicsFallback
                    ? GraphicsBackendState.SoftwareFallbackOnly
                    : GraphicsBackendState.Unsupported;
                verifiedBackend = normalizedMode;
                if (!_policy.AllowSoftwareGraphicsFallback)
                    errors.Add($"AVD requests software rendering backend '{normalizedMode}', which is disallowed by policy (AllowSoftwareGraphicsFallback=false).");
            }
            else if (gpu.SupportedEmulatorBackends.Contains(normalizedMode, StringComparer.OrdinalIgnoreCase))
            {
                cfgState = GraphicsBackendState.Available;
                verifiedBackend = normalizedMode;
            }
            else
            {
                cfgState = GraphicsBackendState.Unsupported;
                verifiedBackend = gpu.RecommendedBackend;
                errors.Add($"Configured backend '{normalizedMode}' is not supported by detected host GPU/drivers.");
            }

            bool isGpuCompat = cfgState == GraphicsBackendState.Available ||
                               (cfgState == GraphicsBackendState.SoftwareFallbackOnly && _policy.AllowSoftwareGraphicsFallback);
            bool hostRamOk = avd.HostAdmission is null || avd.HostAdmission.Allowed;

            return new AvdGraphicsCompatibilityReport(
                AvdName: avd.AvdName,
                ConfiguredAvdGpuMode: cfgMode,
                ConfiguredAvdGpuEnabled: cfgEnabled,
                ConfiguredBackendState: cfgState,
                VerifiedCompatibleBackend: verifiedBackend,
                IsGpuCompatible: isGpuCompat,
                IsHostMemoryAdmissionApproved: hostRamOk,
                HostGraphics: gpu,
                Warnings: warnings.Distinct(StringComparer.Ordinal).ToList().AsReadOnly(),
                Errors: errors.Distinct(StringComparer.Ordinal).ToList().AsReadOnly());
        }

        private async Task<GraphicsCapabilityReport> ExecuteDiscoveryCoreAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _discoveryCount);
            var sw = Stopwatch.StartNew();
            var warnings = new List<string>();
            var errors = new List<string>();

            // 1. Obtain real GPU adapters from canonical L1 HostHardwareDiscovery (never duplicate GPU probing)
            HostHardwareSnapshot hw;
            if (_hardwareOverride is not null)
            {
                hw = await _hardwareOverride(ct).ConfigureAwait(false);
            }
            else if (_hostController is not null)
            {
                var snap = _hostController.GetStatusSnapshot();
                if (snap.Hardware is not null)
                {
                    hw = snap.Hardware;
                }
                else
                {
                    using var tempDisc = new HostHardwareDiscovery();
                    hw = await tempDisc.DiscoverAsync(forceRefresh: false, ct).ConfigureAwait(false);
                }
            }
            else
            {
                using var tempDisc = new HostHardwareDiscovery();
                hw = await tempDisc.DiscoverAsync(forceRefresh: false, ct).ConfigureAwait(false);
            }

            var adapters = hw.GpuAdapters ?? Array.Empty<HostGpuAdapter>();

            // 2. Verify real host graphics API loader presence (read-only library probe, zero spoofing/hooking)
            var apiSupport = _apiProbeOverride is not null ? _apiProbeOverride() : ProbeHostGraphicsApis();

            // Single-pass hardware adapter classification (zero intermediate LINQ list allocations)
            HostGpuAdapter? bestDiscrete = null;
            HostGpuAdapter? bestIntegrated = null;
            bool hasDiscrete = false;
            bool hasIntegrated = false;
            int hardwareCount = 0;

            for (int i = 0; i < adapters.Count; i++)
            {
                var a = adapters[i];
                if (a.IsSoftwareAdapter) continue;
                if (a.Classification == GpuClass.Discrete)
                {
                    hasDiscrete = true;
                    hardwareCount++;
                    if (bestDiscrete is null || a.AdapterRamBytes > bestDiscrete.AdapterRamBytes)
                        bestDiscrete = a;
                }
                else if (a.Classification == GpuClass.Integrated)
                {
                    hasIntegrated = true;
                    hardwareCount++;
                    if (bestIntegrated is null || a.AdapterRamBytes > bestIntegrated.AdapterRamBytes)
                        bestIntegrated = a;
                }
            }

            bool hasOnlySoftware = adapters.Count > 0 && hardwareCount == 0;
            HostGpuAdapter? primary = bestDiscrete ?? bestIntegrated;

            // Driver availability requires at least one hardware adapter with DXGI verification or non-empty WDDM driver version
            bool driverAvailable = primary is not null &&
                                   (primary.IsDxgiVerified || !string.IsNullOrWhiteSpace(primary.DriverVersion));

            // 3. Reuse L1 AdaptiveResourceScheduler field for canonical backend recommendation (independent of RAM admission)
            var plan = _scheduler.ComputeBudget(hw, activeInstances: 1);
            string recommendedBackend = plan.RecommendedGpuBackend;

            // 4. Determine supported official Android Emulator rendering backends from real hardware + APIs
            var supportedBackends = new List<string>();
            GraphicsBackendState overallState;

            if (adapters.Count == 0)
            {
                overallState = GraphicsBackendState.Unknown;
                errors.Add("No graphics adapters reported by DXGI or Windows Display Class Registry.");
            }
            else if (hasOnlySoftware)
            {
                supportedBackends.Add(_resourcePolicy.SoftwareFallbackGpuBackend);
                if (_policy.AllowSoftwareGraphicsFallback)
                {
                    overallState = GraphicsBackendState.SoftwareFallbackOnly;
                    warnings.Add("Only software/virtual display adapters detected; software fallback allowed by explicit policy.");
                }
                else
                {
                    overallState = GraphicsBackendState.Unsupported;
                    errors.Add("Only software/virtual display adapters detected and AllowSoftwareGraphicsFallback=false.");
                }
            }
            else if (!driverAvailable)
            {
                overallState = GraphicsBackendState.Unavailable;
                errors.Add($"Hardware GPU '{primary!.Name}' detected, but graphics driver verification failed (no DXGI/WDDM driver).");
            }
            else
            {
                overallState = GraphicsBackendState.Available;
                supportedBackends.Add("auto");
                if (apiSupport.OpenGlAvailable || apiSupport.VulkanLoaderAvailable)
                    supportedBackends.Add(_resourcePolicy.PreferredDiscreteGpuBackend); // "host"
                if (apiSupport.DxgiAvailable)
                    supportedBackends.Add(_resourcePolicy.IntegratedGpuBackend); // "angle_indirect"
                supportedBackends.Add(_resourcePolicy.SoftwareFallbackGpuBackend); // "swiftshader_indirect"

                if (!apiSupport.VulkanLoaderAvailable)
                    warnings.Add("Host Vulkan loader (vulkan-1.dll) not detected; OpenGL/ANGLE backends preferred.");
            }

            // 5. Shared-memory pressure risk (Integrated GPU sharing system RAM under High/Critical memory pressure)
            bool sharedMemPressureRisk =
                primary is not null &&
                primary.Classification == GpuClass.Integrated &&
                plan.MemoryPressure is MemoryPressureLevel.High or MemoryPressureLevel.Critical;
            if (sharedMemPressureRisk)
            {
                warnings.Add($"Primary GPU '{primary!.Name}' uses shared system RAM ({primary.SharedSystemMemoryBytes / (1024 * 1024)} MB) while host memory pressure is {plan.MemoryPressure}.");
            }

            // 6. Graphics Telemetry — read-only check from existing L1 HostMetricsRingBuffer (explicit Unavailable when no live source)
            var metricsSummary = _hostController?.Metrics.Summarize();
            var telemetry = new GraphicsTelemetrySnapshot(
                UtilizationAvailability: MetricAvailability.Unavailable,
                GpuUtilizationPercent: null,
                DedicatedVramAvailability: MetricAvailability.Unavailable,
                DedicatedVramUsedMb: null,
                SharedMemoryAvailability: MetricAvailability.Unavailable,
                SharedMemoryUsedMb: null,
                FrameTimeAvailability: metricsSummary?.FrameTimeAvailability ?? MetricAvailability.Unavailable,
                FrameTimeMs: metricsSummary?.P95FrameTimeMs,
                RenderingFailureCount: 0,
                CapturedAtUtc: DateTimeOffset.UtcNow);

            sw.Stop();
            return new GraphicsCapabilityReport(
                OverallGraphicsState: overallState,
                Adapters: adapters,
                PrimaryHardwareAdapter: primary,
                HasDiscreteGpu: hasDiscrete,
                HasIntegratedGpu: hasIntegrated,
                HasOnlySoftwareAdapters: hasOnlySoftware,
                DriverAvailable: driverAvailable,
                SupportedHostApis: apiSupport,
                SupportedEmulatorBackends: supportedBackends.Distinct(StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly(),
                RecommendedBackend: recommendedBackend,
                SharedMemoryPressureRisk: sharedMemPressureRisk,
                SoftwareFallbackAllowedByPolicy: _policy.AllowSoftwareGraphicsFallback,
                Telemetry: telemetry,
                Warnings: warnings.AsReadOnly(),
                Errors: errors.AsReadOnly(),
                CapturedAtUtc: DateTimeOffset.UtcNow,
                DiscoveryDurationMs: sw.ElapsedMilliseconds);
        }

        public static HostGraphicsApiSupport ProbeHostGraphicsApis()
        {
            if (!OperatingSystem.IsWindows())
                return new HostGraphicsApiSupport(false, false, false);

            return new HostGraphicsApiSupport(
                DxgiAvailable: IsNativeLibraryLoadable("dxgi.dll"),
                OpenGlAvailable: IsNativeLibraryLoadable("opengl32.dll"),
                VulkanLoaderAvailable: IsNativeLibraryLoadable("vulkan-1.dll"));
        }

        private static bool IsNativeLibraryLoadable(string libraryName)
        {
            if (NativeLibrary.TryLoad(libraryName, out IntPtr handle))
            {
                NativeLibrary.Free(handle);
                return true;
            }
            return false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _gate.Dispose();
        }
    }
}

