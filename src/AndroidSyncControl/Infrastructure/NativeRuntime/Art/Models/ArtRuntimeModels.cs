using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.AndroidOs;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Art
{
    public enum DexVerificationStatus
    {
        NotTested = 0,
        Unknown = 1,
        Unsupported = 2,
        Invalid = 3,
        Valid = 4,
    }

    public enum ArtEvidenceOrigin
    {
        StaticMetadata = 0,
        BuildVerification = 1,
        SyntheticBenchmark = 2,
        ObservedGuestRuntime = 3,
    }

    public enum ArtCompilationMode
    {
        Unknown = 0,
        Interpreter = 1,
        Jit = 2,
        AotSpeedProfile = 3,
        AotEverything = 4,
        Verify = 5,
        Quicken = 6,
    }

    public sealed record DexMetadataReport(
        DexVerificationStatus Status,
        string FilePath,
        long FileSizeBytes,
        string? DexVersion,
        uint DeclaredFileSize,
        uint HeaderSize,
        uint EndianTag,
        bool IsLittleEndian,
        uint StringIdsCount,
        uint TypeIdsCount,
        uint ProtoIdsCount,
        uint FieldIdsCount,
        uint MethodIdsCount,
        uint ClassDefsCount,
        uint DataSize,
        uint DataOffset,
        uint MapOffset,
        bool RuntimeLoadVerified,
        IReadOnlyList<string> Diagnostics,
        long ParseDurationMs);

    public sealed record ArtCompatibilityReport(
        DexVerificationStatus Status,
        string? DexVersion,
        int MinSupportedApi,
        int? SystemImageApiLevel,
        bool IsDexVersionSupportedByApi,
        bool HasBuildToolchainSupport,
        bool RuntimeLoadVerified,
        ArtEvidenceOrigin EvidenceOrigin,
        IReadOnlyList<string> Findings,
        DateTimeOffset EvaluatedAtUtc);

    public sealed record ArtObservationSample(
        string SessionId,
        string ScenarioName,
        DateTimeOffset TimestampUtc,
        double ColdDurationMs,
        double WarmDurationMs,
        long MethodInvocations,
        long AllocatedBytes,
        int GcCount,
        double GcPauseMs,
        long PeakAppMemoryBytes,
        bool Failed,
        ArtCompilationMode ObservedCompilationMode = ArtCompilationMode.Unknown,
        ArtEvidenceOrigin EvidenceOrigin = ArtEvidenceOrigin.ObservedGuestRuntime);

    public sealed record ArtPerformanceSnapshot(
        int SampleCount,
        int DeduplicatedCount,
        int InvalidSampleCount,
        int WindowCapacity,
        double AverageColdMs,
        double AverageWarmMs,
        double PeakThroughputMethodsPerSec,
        long TotalAllocatedBytes,
        int TotalGcCount,
        double TotalGcPauseMs,
        long PeakAppMemoryBytes,
        int FailureCount,
        ArtCompilationMode ObservedCompilationMode,
        ArtEvidenceOrigin EvidenceOrigin,
        string SessionId,
        DateTimeOffset CapturedAtUtc);

    public sealed record ArtVerificationReport(
        bool Succeeded,
        DexMetadataReport? DexVerification,
        ArtCompatibilityReport? Compatibility,
        FixtureBuildReport? FixtureBuildReport,
        ArtPerformanceSnapshot? PerformanceSnapshot,
        bool CacheHit,
        bool StaleCacheInvalidated,
        BuildResourceAdmissionPlan AdmissionPlan,
        bool LiveArtRuntimeVerified,
        string ArtRuntimeMetricsStatus,
        IReadOnlyList<string> Diagnostics,
        DateTimeOffset VerifiedAtUtc);
}

