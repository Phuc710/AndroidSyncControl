namespace AndroidSyncControl.Infrastructure.AndroidOs.Boot
{
    /// <summary>
    /// Fixed ordered Android boot milestones (M = 11) observed strictly from real runtime evidence.
    /// </summary>
    public enum BootMilestoneId
    {
        EmulatorProcessStarted = 0,
        KernelInitialization = 1,
        FirstStageInit = 2,
        FilesystemInitialization = 3,
        SelinuxInitialization = 4,
        SecondStageInit = 5,
        NativeSystemServices = 6,
        ZygoteInitialization = 7,
        SystemServerInitialization = 8,
        FrameworkReadiness = 9,
        AndroidBootCompletion = 10,
    }

    public enum BootMode
    {
        ColdBoot = 0,
        SnapshotRestore = 1,
        Restart = 2,
    }

    public enum BootVerificationStatus
    {
        NotTested = 0,
        Unknown = 1,
        Passed = 2,
        Degraded = 3,
        Failed = 4,
        Blocked = 5,
    }

    public enum BootFailureClassification
    {
        None = 0,
        Timeout = 1,
        Cancelled = 2,
        ProcessUnexpectedExit = 3,
        MissingRequiredArtifact = 4,
        DependencyInvalid = 5,
        DependencyCycle = 6,
        AdmissionRejected = 7,
        IncompleteBoot = 8,
    }

    public sealed record BootMilestoneRecord(
        BootMilestoneId Milestone,
        bool Observed,
        long? FirstTimestampMs,
        long? LastTimestampMs,
        long? DurationFromSessionStartMs,
        long? DeltaFromPreviousMilestoneMs,
        long ObservationCount,
        long OutOfOrderCount,
        string? Source);
}

