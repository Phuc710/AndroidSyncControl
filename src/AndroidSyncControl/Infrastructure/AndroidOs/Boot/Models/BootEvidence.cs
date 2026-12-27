using System.Collections.Generic;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Boot
{
    public enum InitArtifactAccessStatus
    {
        Readable = 0,
        UnaccessibleInsidePartition = 1,
        Missing = 2,
        Truncated = 3,
        ParseError = 4,
    }

    public enum InitTriggerKind
    {
        EventTrigger = 0,
        PropertyTrigger = 1,
    }

    public enum BootEventIngestOutcome
    {
        Accepted = 0,
        Duplicate = 1,
        OutOfOrderAccepted = 2,
        RejectedOldSession = 3,
        RejectedInvalidTimestamp = 4,
        RejectedAfterTermination = 5,
    }

    public sealed record InitActionRecord(
        int DeclarationOrder,
        InitTriggerKind TriggerKind,
        string TriggerExpression,
        IReadOnlyList<string> Commands,
        bool IsRepeatedTrigger);

    public sealed record InitServiceRecord(
        int DeclarationOrder,
        string Name,
        string ExecutablePath,
        string? ServiceClass,
        IReadOnlyList<string> DependsOnServices,
        bool OneShot,
        bool Critical);

    public sealed record ParsedInitConfig(
        string? SourcePath,
        InitArtifactAccessStatus AccessStatus,
        IReadOnlyList<string> Imports,
        IReadOnlyList<InitActionRecord> Actions,
        IReadOnlyList<InitServiceRecord> Services,
        IReadOnlyList<string> Warnings,
        string? ContentSha256);

    /// <summary>
    /// Value-type streaming boot event designed for zero heap allocation on the ingestion hot path.
    /// Explicitly separates ADB transport readiness from Android boot completion.
    /// </summary>
    public readonly record struct BootTimelineEvent(
        long SessionId,
        long MonotonicTimestampMs,
        BootMilestoneId Milestone,
        string Source,
        bool IsAdbTransportReadyOnly = false,
        bool IsProcessExit = false,
        int? ExitCode = null);
}

