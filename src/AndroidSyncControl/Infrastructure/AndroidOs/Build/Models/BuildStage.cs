using System.Collections.Generic;

namespace AndroidSyncControl.Infrastructure.AndroidOs
{
    public enum BuildStageId
    {
        ManifestValidation = 0,
        AidlGeneration = 1,
        JavaCompilation = 2,
        DexCompilation = 3,
        ApkPackaging = 4,
        DevelopmentSigning = 5,
    }

    public enum BuildStageStatus
    {
        NotTested = 0,
        Skipped = 1,
        Cached = 2,
        Succeeded = 3,
        Failed = 4,
        Blocked = 5,
    }

    public enum BuildAdmissionDecision
    {
        ApprovedParallel = 0,
        ApprovedSerialLowMemory = 1,
        Rejected = 2,
    }

    public sealed record BuildResourceAdmissionPlan(
        BuildAdmissionDecision Decision,
        long HostAvailableMemoryMb,
        long HostBuildReserveMb,
        long EstimatedCompilerNeedMb,
        int RecommendedJvmHeapMb,
        int MaxConcurrentBuilds,
        string Reason);

    public sealed record BuildStageExecutionResult(
        BuildStageId Stage,
        BuildStageStatus Status,
        IReadOnlyList<BuildStageId> Dependencies,
        int? ExitCode,
        long DurationMs,
        string Evidence,
        long? SubprocessPeakWorkingSetBytes = null);
}

