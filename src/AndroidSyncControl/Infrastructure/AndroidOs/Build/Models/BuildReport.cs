using System;
using System.Collections.Generic;

namespace AndroidSyncControl.Infrastructure.AndroidOs
{
    public sealed record BuildArtifactDigest(
        string RelativePath,
        long SizeBytes,
        string Sha256);

    public sealed record BuildCacheManifest(
        int FormatVersion,
        string FixtureName,
        string PackageName,
        string InputContentHash,
        string ToolchainSignature,
        IReadOnlyList<BuildArtifactDigest> Outputs,
        DateTimeOffset BuiltAtUtc,
        bool DevelopmentSignatureVerified = false,
        string? SignerCertificateSha256 = null);

    public sealed record FixtureBuildReport(
        string FixtureName,
        string FixtureRootPath,
        string? DeclaredPackageName,
        bool PackageOwnershipVerified,
        BuildStageStatus CompilationStatus,
        BuildStageStatus PackagingStatus,
        BuildStageStatus InstrumentationStatus,
        bool IncrementalCacheHit,
        bool StaleCacheDetected,
        string InputContentHash,
        string ToolchainSignature,
        bool LowResourceSerialModeActive,
        int JvmMaxHeapMbApplied,
        IReadOnlyList<BuildStageExecutionResult> Stages,
        IReadOnlyList<BuildArtifactDigest> VerifiedOutputs,
        long OutputTotalBytes,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset BuiltAtUtc,
        long TotalDurationMs,
        bool DevelopmentSignatureVerified = false,
        string? SignerCertificateSha256 = null,
        long? SubprocessPeakWorkingSetBytes = null,
        BuildResourceAdmissionPlan? BuildAdmission = null);
}

