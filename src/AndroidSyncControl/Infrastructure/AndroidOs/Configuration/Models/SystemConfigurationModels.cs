using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.Host.Resources;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Configuration
{
    public enum ConfigurationValidationStatus
    {
        Valid = 0,
        Invalid = 1,
        Conflicting = 2,
        Unsupported = 3,
        Unknown = 4,
        NotTested = 5,
        RuntimeBlocked = 6,
    }

    public enum ConfigurationDomain
    {
        Application = 0,
        HostResourcePolicy = 1,
        AndroidSdk = 2,
        AvdOperational = 3,
        SystemImageMetadata = 4,
        QaFixtureAndTool = 5,
        RuntimeObservation = 6,
    }

    /// <summary>
    /// Strict deterministic precedence order: ExplicitOverride > PersistedStore > EnvironmentVariable > Default.
    /// </summary>
    public enum ConfigurationSourceKind
    {
        Default = 0,
        EnvironmentVariable = 1,
        PersistedStore = 2,
        ExplicitOverride = 3,
    }

    public enum ConfigurationNodeId
    {
        SchemaVersion = 0,
        SdkPath = 1,
        SystemImageReference = 2,
        ApiCompatibility = 3,
        CpuBudget = 4,
        RamBudget = 5,
        StorageQuota = 6,
        GraphicsBackend = 7,
        SnapshotCompatibility = 8,
        LifecycleTimeouts = 9,
        DiagnosticsPolicy = 10,
        QaAndDevToolPolicy = 11,
    }

    public readonly record struct ConfigurationSettingInput(
        string Key,
        object? RawValue,
        ConfigurationSourceKind Source,
        ConfigurationDomain OwnerDomain,
        string? SourceLocation = null);

    public sealed record ResolvedConfigurationValue(
        string Key,
        object? TypedValue,
        string ExpectedTypeName,
        ConfigurationSourceKind WinningSource,
        ConfigurationDomain OwnerDomain,
        bool HasConflict,
        IReadOnlyList<string> ConflictingSources);

    public sealed record ConfigurationValidationFinding(
        string RuleCode,
        ConfigurationNodeId Node,
        ConfigurationDomain Domain,
        ConfigurationValidationStatus Status,
        string Message,
        string? Remediation = null);

    public sealed record ConfigurationNodeEvaluation(
        ConfigurationNodeId NodeId,
        ConfigurationValidationStatus Status,
        IReadOnlyList<ConfigurationNodeId> Dependencies,
        bool ReusedFromCache,
        string Summary);

    public sealed record EffectiveConfigurationSnapshot(
        long Generation,
        int SchemaVersion,
        IReadOnlyDictionary<string, ResolvedConfigurationValue> ResolvedSettings,
        IReadOnlyList<ConfigurationValidationFinding> ResolutionConflicts,
        DateTimeOffset ResolvedAtUtc);

    public sealed record ConfigurationCommitResult(
        bool Committed,
        long NewGeneration,
        ConfigurationValidationStatus ValidationStatus,
        string Message,
        IReadOnlyList<ConfigurationValidationFinding> Findings);

    public sealed record SystemConfigurationReport(
        long ConfigurationGeneration,
        ConfigurationValidationStatus OverallStaticStatus,
        ConfigurationValidationStatus RuntimeVerificationStatus,
        EffectiveConfigurationSnapshot EffectiveConfig,
        IReadOnlyList<ConfigurationNodeEvaluation> NodeEvaluations,
        IReadOnlyList<ConfigurationNodeId> RecomputedNodes,
        IReadOnlyList<ConfigurationNodeId> ReusedNodes,
        IReadOnlyList<ConfigurationValidationFinding> Findings,
        MemoryPressureLevel HostPressureLevel,
        bool BackgroundWorkDeferred,
        bool GenerationChangedDuringEvaluation,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);
}

