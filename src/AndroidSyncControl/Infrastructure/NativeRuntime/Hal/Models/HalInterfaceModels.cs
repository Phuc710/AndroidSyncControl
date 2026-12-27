using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.AndroidOs;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Hal
{
    public enum HalTransportType
    {
        Unknown = 0,
        Aidl = 1,
        Hidl = 2,
        Legacy = 3,
    }

    public enum HalCompatibilityStatus
    {
        NotTested = 0,
        Unknown = 1,
        RuntimeBlocked = 2,
        Conflicting = 3,
        Unsupported = 4,
        Incompatible = 5,
        CompatibleStatic = 6,
    }

    public enum HalEvidenceOrigin
    {
        StaticMetadata = 0,
        StockImageMetadata = 1,
        ProjectQaFixture = 2,
        Simulated = 3,
        ObservedGuestRuntime = 4,
    }

    public sealed record HalInterfaceDeclaration(
        string InterfaceName,
        string Version,
        HalTransportType Transport,
        IReadOnlyList<string> Dependencies,
        string Partition = "vendor",
        bool PartitionReadable = true,
        HalEvidenceOrigin Origin = HalEvidenceOrigin.StaticMetadata,
        bool IsSimulated = false,
        int? TargetApiLevel = null);

    public sealed record HalContractParseResult(
        bool Succeeded,
        IReadOnlyList<HalInterfaceDeclaration> Declarations,
        IReadOnlyList<string> DuplicateInterfaces,
        IReadOnlyList<string> ConflictingInterfaces,
        IReadOnlyList<string> Errors);

    public sealed record HalDependencyGraphResult(
        bool IsAcyclic,
        bool HasMissingDependencies,
        IReadOnlyList<string> TopologicalOrder,
        IReadOnlyList<string> CycleMembers,
        IReadOnlyList<string> MissingDependencies,
        int NodeCount,
        int EdgeCount,
        int RecomputedNodeCount,
        int ReusedNodeCount);

    public sealed record HalCompatibilityReport(
        HalCompatibilityStatus Status,
        int TotalInterfaces,
        int CompatibleStaticCount,
        int UnsupportedCount,
        int ConflictingCount,
        int IncompatibleCount,
        int UnknownCount,
        HalDependencyGraphResult DependencyResult,
        bool RuntimeAvailable,
        bool RuntimeContractVerified,
        IReadOnlyList<string> Findings,
        DateTimeOffset EvaluatedAtUtc);

    public sealed record HalVerificationReport(
        bool Succeeded,
        HalCompatibilityReport Compatibility,
        bool CacheHit,
        bool StaleCacheInvalidated,
        BuildResourceAdmissionPlan AdmissionPlan,
        bool LiveHalRuntimeVerified,
        string HalRuntimeMetricsStatus,
        IReadOnlyList<string> Diagnostics,
        DateTimeOffset VerifiedAtUtc);
}

