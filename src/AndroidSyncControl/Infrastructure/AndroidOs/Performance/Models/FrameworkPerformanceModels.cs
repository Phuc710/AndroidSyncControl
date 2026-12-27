using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Performance
{
    public enum BatteryTelemetryProvenance
    {
        Unavailable = 0,
        Observed = 1,
        Simulated = 2,
    }

    public enum BatteryQaScenario
    {
        Charging = 0,
        Discharging = 1,
        LowBattery = 2,
        TemperatureWarning = 3,
        BatterySaver = 4,
    }

    public sealed record FrameworkResourcePolicy
    {
        public int FrameWindowCapacity { get; init; } = 256;
        public double FrameEwmaAlpha { get; init; } = 0.20;
        public double TargetFrameBudgetMs { get; init; } = 16.67; // 60 FPS budget
        public double MemoryHysteresisMarginPercent { get; init; } = 4.0;
        public int MaxLogcatRetentionEntries { get; init; } = 128;
        public DiagnosticSeverity MinLogcatSeverity { get; init; } = DiagnosticSeverity.Info;
        public float DefaultAnimationScale { get; init; } = 0.5f;
        public int DefaultPortraitWidthPx { get; init; } = 1080;
        public int DefaultPortraitHeightPx { get; init; } = 2400;
        public int DefaultDisplayDensityDpi { get; init; } = 420;
        public int DefaultTargetFps { get; init; } = 60;

        public void Validate()
        {
            if (FrameWindowCapacity is < 16 or > 2048)
                throw new ArgumentOutOfRangeException(nameof(FrameWindowCapacity));
            if (FrameEwmaAlpha is <= 0.0 or > 1.0)
                throw new ArgumentOutOfRangeException(nameof(FrameEwmaAlpha));
            if (TargetFrameBudgetMs is < 4.0 or > 100.0)
                throw new ArgumentOutOfRangeException(nameof(TargetFrameBudgetMs));
            if (MemoryHysteresisMarginPercent is < 0.0 or > 20.0)
                throw new ArgumentOutOfRangeException(nameof(MemoryHysteresisMarginPercent));
            if (MaxLogcatRetentionEntries is < 16 or > 2048)
                throw new ArgumentOutOfRangeException(nameof(MaxLogcatRetentionEntries));
            if (DefaultAnimationScale is < 0.0f or > 2.0f)
                throw new ArgumentOutOfRangeException(nameof(DefaultAnimationScale));
            if (DefaultPortraitWidthPx < 320 || DefaultPortraitHeightPx < 480 || DefaultPortraitHeightPx < DefaultPortraitWidthPx)
                throw new ArgumentOutOfRangeException(nameof(DefaultPortraitWidthPx), "Portrait orientation requires Height >= Width.");
            if (DefaultDisplayDensityDpi is < 120 or > 640)
                throw new ArgumentOutOfRangeException(nameof(DefaultDisplayDensityDpi));
            if (DefaultTargetFps is < 15 or > 120)
                throw new ArgumentOutOfRangeException(nameof(DefaultTargetFps));
        }
    }

    public readonly record struct FrameSample(
        long MonotonicTimestampMs,
        double FrameDurationMs,
        bool IsDropped = false,
        bool IsValid = true,
        bool IsCounterReset = false);

    public sealed record FrameTimingSnapshot(
        MetricAvailability Availability,
        int WindowCapacity,
        int ValidSampleCount,
        long TotalObservedSamples,
        long InvalidSampleCount,
        long CounterResetCount,
        long DroppedFrameCount,
        double? MeanFrameTimeMs,
        double? MedianFrameTimeMs,
        double? P95FrameTimeMs,
        double? P99FrameTimeMs,
        double? EwmaFrameTimeMs,
        double? FrameDurationVarianceMs2,
        double? JankRatio,
        string Summary);

    public sealed record PortraitDisplayPolicyPlan(
        bool IsPortraitOrientation,
        int WidthPx,
        int HeightPx,
        int DensityDpi,
        float AnimationScale,
        int TargetFps,
        string RequestedGraphicsBackend,
        GraphicsBackendState VerifiedGraphicsState,
        bool HardwareGraphicsApproved,
        string Summary);

    public sealed record CpuResourceAssessment(
        int HostPhysicalCores,
        int HostLogicalCores,
        int AllocatedGuestVcpu,
        MetricAvailability UtilizationAvailability,
        double? ActualCpuUtilizationPercent,
        bool ContentionDetected,
        string BackgroundWorkloadImpact,
        string Summary);

    public sealed record BatteryTelemetryContract(
        BatteryTelemetryProvenance Provenance,
        BatteryQaScenario? Scenario,
        int? LevelPercent,
        double? TemperatureCelsius,
        bool? IsCharging,
        bool? BatterySaverActive,
        string Summary);

    public sealed record FrameworkMemoryOptimizationSnapshot(
        MemoryPressureLevel EffectivePressure,
        AdmissionDecision HostAdmission,
        long? HostAvailableMb,
        long? ConfiguredGuestRamMb,
        MetricAvailability FrameworkRuntimeMemoryAvailability,
        long? FrameworkMemoryBytes,
        MetricAvailability AppRuntimeMemoryAvailability,
        long? ApplicationMemoryBytes,
        bool BackgroundWorkDeferred,
        string Summary);

    public sealed record LogcatEntry(
        long MonotonicTimestampMs,
        DiagnosticSeverity Severity,
        string Tag,
        string PackageScope,
        string RedactedMessage,
        int SuppressedDuplicateCount);

    public sealed record LogcatStreamSummary(
        int Capacity,
        int RetainedCount,
        long TotalIngested,
        long TotalSuppressedDuplicates,
        long TotalRejectedUnauthorized,
        IReadOnlyList<LogcatEntry> Entries);

    public sealed record FrameworkPerformanceReport(
        long Version,
        DeviceCapabilityState RuntimeVerificationState,
        FrameworkMemoryOptimizationSnapshot MemorySnapshot,
        PortraitDisplayPolicyPlan DisplayPolicy,
        CpuResourceAssessment CpuAssessment,
        FrameTimingSnapshot FrameTiming,
        BatteryTelemetryContract BatteryFoundation,
        LogcatStreamSummary LogcatDiagnostics,
        int MaxAllowedBackgroundConcurrency,
        bool BackgroundTelemetryEnabled,
        bool BackgroundWorkDeferred,
        IReadOnlyList<string> Warnings,
        DateTimeOffset EvaluatedAtUtc,
        long EvaluationDurationMs);
}

