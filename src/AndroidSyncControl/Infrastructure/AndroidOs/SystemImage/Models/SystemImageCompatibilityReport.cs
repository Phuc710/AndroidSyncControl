using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemImage
{
    public enum SystemImageCompatibilityStatus
    {
        NotTested = 0,
        Unknown = 1,
        CompatibleStatic = 2,
        DegradedProvenance = 3,
        Incompatible = 4,
        Unsupported = 5,
    }

    public sealed record SystemImageNodeEvaluation(
        SystemImageNodeId NodeId,
        SystemImageCompatibilityStatus Status,
        IReadOnlyList<SystemImageNodeId> Dependencies,
        bool ReusedFromCache,
        string Explanation);

    public sealed record SystemImageCompatibilityReport(
        string SystemImagePath,
        SystemImageCompatibilityStatus OverallStaticStatus,
        DeviceCapabilityState RuntimeVerificationState,
        ImageProvenanceStatus ImageProvenance,
        bool IsApprovedCleanBaseline,
        AndroidOsBuildMetadata OsMetadata,
        IReadOnlyList<PartitionDependencyCheck> PartitionChecks,
        IReadOnlyList<SystemImageNodeEvaluation> NodeEvaluations,
        IReadOnlyList<SystemImageEvidenceItem> Evidence,
        IReadOnlyList<SystemImageNodeId> RecomputedNodes,
        IReadOnlyList<SystemImageNodeId> ReusedNodes,
        bool LowMemoryBackpressureActive,
        bool BackgroundWorkDeferred,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);
}

