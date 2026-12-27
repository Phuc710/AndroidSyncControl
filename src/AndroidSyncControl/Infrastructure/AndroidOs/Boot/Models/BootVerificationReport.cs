using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Boot
{
    public enum BootDependencyNodeId
    {
        SystemImageBaseline = 0,
        KernelAndRamdisk = 1,
        InitConfiguration = 2,
        FilesystemAndSelinuxPrep = 3,
        BootReadinessContract = 4,
    }

    public sealed record BootAdaptiveTimeoutPolicy
    {
        public long MinTimeoutMs { get; init; } = 15_000;
        public long MaxTimeoutMs { get; init; } = 300_000;
        public long DefaultColdBootTimeoutMs { get; init; } = 90_000;
        public long DefaultSnapshotTimeoutMs { get; init; } = 30_000;
        public long DefaultRestartTimeoutMs { get; init; } = 60_000;
        public int MinSamplesForAdaptive { get; init; } = 5;
        public double EwmaAlpha { get; init; } = 0.25;
        public double P95SafetyMultiplier { get; init; } = 1.35;
        public double DegradationRatioThreshold { get; init; } = 1.40;
        public int MaxHistoryPerMode { get; init; } = 64;

        public void Validate()
        {
            if (MinTimeoutMs < 1_000)
                throw new ArgumentOutOfRangeException(nameof(MinTimeoutMs), "MinTimeoutMs must be >= 1000.");
            if (MaxTimeoutMs < MinTimeoutMs)
                throw new ArgumentOutOfRangeException(nameof(MaxTimeoutMs), "MaxTimeoutMs must be >= MinTimeoutMs.");
            ValidateDefault(DefaultColdBootTimeoutMs, nameof(DefaultColdBootTimeoutMs));
            ValidateDefault(DefaultSnapshotTimeoutMs, nameof(DefaultSnapshotTimeoutMs));
            ValidateDefault(DefaultRestartTimeoutMs, nameof(DefaultRestartTimeoutMs));
            if (MinSamplesForAdaptive < 3 || MinSamplesForAdaptive > MaxHistoryPerMode)
                throw new ArgumentOutOfRangeException(nameof(MinSamplesForAdaptive));
            if (EwmaAlpha is <= 0.0 or > 1.0)
                throw new ArgumentOutOfRangeException(nameof(EwmaAlpha));
            if (P95SafetyMultiplier is < 1.0 or > 5.0)
                throw new ArgumentOutOfRangeException(nameof(P95SafetyMultiplier));
            if (DegradationRatioThreshold is < 1.05 or > 5.0)
                throw new ArgumentOutOfRangeException(nameof(DegradationRatioThreshold));
            if (MaxHistoryPerMode is < 4 or > 512)
                throw new ArgumentOutOfRangeException(nameof(MaxHistoryPerMode));
        }

        public long GetDefaultTimeoutMs(BootMode mode) => mode switch
        {
            BootMode.SnapshotRestore => DefaultSnapshotTimeoutMs,
            BootMode.Restart => DefaultRestartTimeoutMs,
            _ => DefaultColdBootTimeoutMs,
        };

        private void ValidateDefault(long value, string paramName)
        {
            if (value < MinTimeoutMs || value > MaxTimeoutMs)
                throw new ArgumentOutOfRangeException(paramName, $"{paramName} must be within [{MinTimeoutMs}, {MaxTimeoutMs}].");
        }
    }

    public sealed record BootPerformanceStatistics(
        BootMode Mode,
        int SampleCount,
        double? MedianMs,
        double? P95Ms,
        double? EwmaMs,
        double? VarianceMs2,
        double? LatestDurationMs,
        bool AdaptiveTimeoutActive,
        long RecommendedTimeoutMs,
        bool PerformanceDegradationDetected,
        string Explanation);

    public sealed record BootDependencyNodeResult(
        BootDependencyNodeId NodeId,
        BootVerificationStatus Status,
        IReadOnlyList<BootDependencyNodeId> Dependencies,
        bool ReusedFromCache,
        string Explanation);

    public sealed record BootTimelineSummary(
        long SessionId,
        BootMode Mode,
        BootVerificationStatus ProcessReadiness,
        BootVerificationStatus FrameworkReadiness,
        BootVerificationStatus BootCompletion,
        BootFailureClassification FailureClassification,
        bool AdbConnectedObserved,
        long? TotalBootDurationMs,
        int ObservedMilestoneCount,
        long TotalEventsProcessed,
        long DuplicateEvents,
        long OutOfOrderEvents,
        long RejectedOldSessionEvents,
        long RejectedInvalidTimestampEvents,
        int HistoryCapacity,
        int HistoryCount,
        long HistoryEvictions,
        IReadOnlyList<BootMilestoneRecord> Milestones,
        IReadOnlyList<BootTimelineEvent> RecentEvents,
        string Summary);

    public sealed record BootVerificationReport(
        string SystemImagePath,
        BootVerificationStatus StaticCompatibility,
        BootVerificationStatus RuntimeEvidence,
        BootVerificationStatus ProcessReadiness,
        BootVerificationStatus FrameworkReadiness,
        BootVerificationStatus BootCompletion,
        BootFailureClassification FailureClassification,
        ImageProvenanceStatus ImageProvenance,
        bool IsApprovedCleanBaseline,
        ParsedInitConfig InitConfig,
        IReadOnlyList<BootDependencyNodeResult> DependencyNodes,
        IReadOnlyList<BootDependencyNodeId> RecomputedNodes,
        IReadOnlyList<BootDependencyNodeId> ReusedNodes,
        BootTimelineSummary? Timeline,
        BootPerformanceStatistics PerformanceStats,
        MemoryPressureLevel HostPressureLevel,
        bool BackgroundWorkDeferred,
        bool IntegrityVerifiedByHash,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);
}

