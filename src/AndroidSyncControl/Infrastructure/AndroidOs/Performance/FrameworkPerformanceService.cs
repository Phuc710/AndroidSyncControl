using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Performance
{
    /// <summary>
    /// L4-006 — Thin Canonical Orchestrator for Deep Android Framework Resource Optimization.
    /// Reuses L1 HostInfrastructureController/AdaptiveResourceScheduler, L2 AdaptiveGraphicsService,
    /// L3 GuestMemoryValidationService, and L4 DiagnosticSamplingPolicy / FrameTimingAnalyzer.
    /// Never uses GC.Collect(), never fabricates live GPU/FPS/Battery telemetry, and never relaxes admission control.
    /// </summary>
    public sealed class FrameworkPerformanceService : IDisposable
    {
        private readonly FrameworkResourcePolicy _policy;
        private readonly HostInfrastructureController? _hostController;
        private readonly GuestMemoryValidationService? _guestMemoryValidator;
        private readonly AdaptiveGraphicsService? _graphicsService;
        private readonly MemoryPressureEvaluator _memoryEvaluator;
        private readonly FrameTimingAnalyzer _frameAnalyzer;
        private readonly DiagnosticSamplingPolicy _samplingPolicy;

        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private long _version;
        private volatile FrameworkPerformanceReport? _cachedReport;
        private string? _cachedKey;
        private int _evaluationsExecuted;
        private int _cacheHits;
        private int _disposed;

        public FrameworkResourcePolicy Policy => _policy;
        public FrameTimingAnalyzer FrameAnalyzer => _frameAnalyzer;
        public DiagnosticSamplingPolicy SamplingPolicy => _samplingPolicy;
        public MemoryPressureEvaluator MemoryEvaluator => _memoryEvaluator;
        public int EvaluationsExecuted => Volatile.Read(ref _evaluationsExecuted);
        public int CacheHits => Volatile.Read(ref _cacheHits);

        public FrameworkPerformanceService(
            HostInfrastructureController? hostController = null,
            GuestMemoryValidationService? guestMemoryValidator = null,
            AdaptiveGraphicsService? graphicsService = null,
            FrameworkResourcePolicy? policy = null)
        {
            _policy = policy ?? new FrameworkResourcePolicy();
            _policy.Validate();

            _hostController = hostController;
            _guestMemoryValidator = guestMemoryValidator;
            _graphicsService = graphicsService;

            _memoryEvaluator = hostController is not null
                ? new MemoryPressureEvaluator(hostController.ResourceScheduler)
                : new MemoryPressureEvaluator(
                    null,
                    _policy.MemoryHysteresisMarginPercent);
            _frameAnalyzer = new FrameTimingAnalyzer(
                _policy.FrameWindowCapacity,
                _policy.FrameEwmaAlpha,
                _policy.TargetFrameBudgetMs);
            _samplingPolicy = new DiagnosticSamplingPolicy(
                _policy.MaxLogcatRetentionEntries,
                _policy.MinLogcatSeverity);
        }

        public void InvalidateCache()
        {
            Interlocked.Increment(ref _version);
            _cachedReport = null;
            _cachedKey = null;
        }

        /// <summary>
        /// Creates a strictly labeled Simulated battery QA contract (for L7 QA fixtures).
        /// Never substituted for observed runtime battery telemetry.
        /// </summary>
        public static BatteryTelemetryContract CreateSimulatedBatteryQaScenario(BatteryQaScenario scenario) => scenario switch
        {
            BatteryQaScenario.Charging => new(BatteryTelemetryProvenance.Simulated, scenario, 78, 31.5, true, false, "Simulated QA battery scenario: Charging (78%, 31.5C)."),
            BatteryQaScenario.Discharging => new(BatteryTelemetryProvenance.Simulated, scenario, 64, 33.0, false, false, "Simulated QA battery scenario: Discharging (64%, 33.0C)."),
            BatteryQaScenario.LowBattery => new(BatteryTelemetryProvenance.Simulated, scenario, 12, 30.2, false, false, "Simulated QA battery scenario: LowBattery (12%, 30.2C)."),
            BatteryQaScenario.TemperatureWarning => new(BatteryTelemetryProvenance.Simulated, scenario, 55, 43.8, true, false, "Simulated QA battery scenario: TemperatureWarning (43.8C)."),
            BatteryQaScenario.BatterySaver => new(BatteryTelemetryProvenance.Simulated, scenario, 18, 31.0, false, true, "Simulated QA battery scenario: BatterySaverActive (18%)."),
            _ => new(BatteryTelemetryProvenance.Unavailable, null, null, null, null, null, "Battery telemetry Unavailable."),
        };

        public async Task<FrameworkPerformanceReport> EvaluateAsync(
            float? userAnimationScaleOverride = null,
            BatteryTelemetryContract? batteryInput = null,
            bool forceRefresh = false,
            bool isBackgroundOperation = false,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            float animScale = userAnimationScaleOverride ?? _policy.DefaultAnimationScale;
            if (animScale is < 0.0f or > 2.0f)
                throw new ArgumentOutOfRangeException(nameof(userAnimationScaleOverride), "Animation scale must be in [0.0..2.0].");

            var hostSnap = _hostController?.GetStatusSnapshot();
            var pressure = hostSnap?.LastResourceAdmission?.MemoryPressure ?? _memoryEvaluator.CurrentPressure;
            var samplingDecision = DiagnosticSamplingPolicy.ResolveSamplingDecision(pressure);

            if (isBackgroundOperation && !samplingDecision.AllowBackgroundSampling)
            {
                var bgCached = _cachedReport;
                if (bgCached is not null)
                {
                    return bgCached with
                    {
                        BackgroundWorkDeferred = true,
                        FrameTiming = _frameAnalyzer.GetSnapshot(),
                        LogcatDiagnostics = _samplingPolicy.GetLogcatSummary(),
                    };
                }
            }

            string key = $"{Interlocked.Read(ref _version)}|{animScale:F2}|{pressure}|{batteryInput?.Provenance}|{batteryInput?.Scenario}";
            var fast = _cachedReport;
            if (!forceRefresh && fast is not null && string.Equals(_cachedKey, key, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _cacheHits);
                return fast with
                {
                    FrameTiming = _frameAnalyzer.GetSnapshot(),
                    LogcatDiagnostics = _samplingPolicy.GetLogcatSummary(),
                };
            }

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                ct.ThrowIfCancellationRequested();

                var locked = _cachedReport;
                if (!forceRefresh && locked is not null && string.Equals(_cachedKey, key, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return locked with
                    {
                        FrameTiming = _frameAnalyzer.GetSnapshot(),
                        LogcatDiagnostics = _samplingPolicy.GetLogcatSummary(),
                    };
                }

                var sw = Stopwatch.StartNew();
                Interlocked.Increment(ref _evaluationsExecuted);
                var warnings = new List<string>();

                // 1. Reuse L3 GuestMemoryValidationService
                GuestMemoryCompatibilityReport? guestMemRep = null;
                if (_guestMemoryValidator is not null)
                    guestMemRep = await _guestMemoryValidator.EvaluateAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                var memSnap = _memoryEvaluator.BuildMemorySnapshot(hostSnap, guestMemRep);
                var effectiveDecision = DiagnosticSamplingPolicy.ResolveSamplingDecision(memSnap.EffectivePressure);

                // 2. Reuse L2 AdaptiveGraphicsService for Portrait UI & Animation 0.5x Policy
                GraphicsCapabilityReport? gfxRep = null;
                if (_graphicsService is not null)
                    gfxRep = await _graphicsService.DiscoverCapabilitiesAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                var displayPlan = BuildPortraitDisplayPolicy(animScale, gfxRep, warnings);

                // 3. CPU Resource Assessment (zero SoC spoofing)
                var cpuAssessment = BuildCpuAssessment(hostSnap, effectiveDecision);

                // 4. Battery Foundation (Unavailable unless real/explicitly Simulated L7 QA scenario)
                var battery = batteryInput ?? new BatteryTelemetryContract(
                    BatteryTelemetryProvenance.Unavailable, null, null, null, null, null,
                    "Live Android Guest battery telemetry Unavailable (NotTested).");

                sw.Stop();
                var report = new FrameworkPerformanceReport(
                    Version: Interlocked.Read(ref _version),
                    RuntimeVerificationState: DeviceCapabilityState.NotTested,
                    MemorySnapshot: memSnap,
                    DisplayPolicy: displayPlan,
                    CpuAssessment: cpuAssessment,
                    FrameTiming: _frameAnalyzer.GetSnapshot(),
                    BatteryFoundation: battery,
                    LogcatDiagnostics: _samplingPolicy.GetLogcatSummary(),
                    MaxAllowedBackgroundConcurrency: effectiveDecision.MaxBackgroundConcurrency,
                    BackgroundTelemetryEnabled: effectiveDecision.AllowBackgroundSampling,
                    BackgroundWorkDeferred: !effectiveDecision.AllowBackgroundSampling,
                    Warnings: warnings.AsReadOnly(),
                    EvaluatedAtUtc: DateTimeOffset.UtcNow,
                    EvaluationDurationMs: sw.ElapsedMilliseconds);

                _cachedReport = report;
                _cachedKey = key;

                _hostController?.Diagnostics.TryRecord(
                    DiagnosticSeverity.Info,
                    "FrameworkPerformance",
                    "Evaluate",
                    $"Pressure={memSnap.EffectivePressure}, AnimScale={animScale}x, GfxApproved={displayPlan.HardwareGraphicsApproved}, Runtime=NotTested.",
                    durationMs: report.EvaluationDurationMs,
                    errorCategory: "Performance");

                return report;
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        private PortraitDisplayPolicyPlan BuildPortraitDisplayPolicy(
            float animScale,
            GraphicsCapabilityReport? gfxRep,
            List<string> warnings)
        {
            GraphicsBackendState gfxState = gfxRep?.OverallGraphicsState ?? GraphicsBackendState.Unknown;
            string backend = gfxRep?.RecommendedBackend ?? "unverified";
            bool hwApproved = gfxState == GraphicsBackendState.Available;

            if (!hwApproved)
                warnings.Add($"Hardware graphics backend not applied (state={gfxState}); awaiting verified host graphics capability.");

            return new PortraitDisplayPolicyPlan(
                IsPortraitOrientation: true,
                WidthPx: _policy.DefaultPortraitWidthPx,
                HeightPx: _policy.DefaultPortraitHeightPx,
                DensityDpi: _policy.DefaultDisplayDensityDpi,
                AnimationScale: animScale,
                TargetFps: _policy.DefaultTargetFps,
                RequestedGraphicsBackend: backend,
                VerifiedGraphicsState: gfxState,
                HardwareGraphicsApproved: hwApproved,
                Summary: $"Portrait {_policy.DefaultPortraitWidthPx}x{_policy.DefaultPortraitHeightPx}@{_policy.DefaultDisplayDensityDpi}dpi, Anim={animScale:F1}x, FPS={_policy.DefaultTargetFps}, Backend={backend} ({gfxState}).");
        }

        private static CpuResourceAssessment BuildCpuAssessment(
            HostInfrastructureStatusSnapshot? hostSnap,
            AdaptiveSamplingDecision decision)
        {
            int phys = hostSnap?.Hardware?.CpuInfo.PhysicalCores ?? 0;
            int log = hostSnap?.Hardware?.CpuInfo.LogicalCores ?? 0;
            int vcpu = hostSnap?.LastResourceAdmission?.GuestVcpuCores ?? 0;
            var cpuAvail = hostSnap?.Metrics.CpuAvailability ?? MetricAvailability.Unavailable;
            double? cpuPct = hostSnap?.Metrics.AvgCpuPercent;
            bool contention = cpuPct.HasValue && cpuPct.Value >= 80.0;
            string bgImpact = decision.AllowBackgroundSampling
                ? $"Normal/Moderate background cap={decision.MaxBackgroundConcurrency}"
                : "Background telemetry throttled/deferred under High/Critical pressure";

            return new CpuResourceAssessment(
                phys, log, vcpu, cpuAvail, cpuPct, contention, bgImpact,
                $"HostCPU={phys}P/{log}L, GuestVCPU={vcpu}, Util={cpuPct?.ToString("F1") ?? "Unavailable"}, Contention={contention}.");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
            _cachedReport = null;
        }
    }
}
