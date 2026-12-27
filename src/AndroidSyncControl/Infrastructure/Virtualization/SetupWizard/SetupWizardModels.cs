using System;
using System.Collections.Generic;

namespace AndroidSyncControl.Infrastructure.Virtualization.SetupWizard
{
    /// <summary>
    /// Centralized Setup Wizard Menu (Menu 1..8, 0 = Exit).
    /// </summary>
    public enum SetupMenuOption
    {
        Exit = 0,
        SetupAndroidSdk = 1,
        DiscoverAndVerifyAvds = 2,
        CheckVmConfigAndResources = 3,
        BuildAndVerifyQaApks = 4,
        CheckAndroidServicesCompatibility = 5,
        RunFullSystemDiagnostics = 6,
        VerifyStockAvdRuntime = 7,
        ResetSetupCheckpoints = 8,
    }

    public enum ArchitectureLayerId
    {
        L1 = 1,
        L2 = 2,
        L3 = 3,
        L4 = 4,
        L5 = 5,
        L6 = 6,
        L7 = 7,
        L8 = 8,
        L9 = 9,
        L10 = 10,
    }

    public enum LayerVerificationStatus
    {
        Pending = 0,
        VerifiedPass = 1,
        Degraded = 2,
        Blocked = 3,
        Failed = 4,
    }

    public sealed record LayerStatusSummary(
        ArchitectureLayerId Layer,
        string Name,
        string Responsibility,
        LayerVerificationStatus Status,
        string StatusLabel,
        string Summary,
        string DiagnosticsDetail);

    /// <summary>
    /// 9 mandatory steps of TASK-EMU-003 Unified Emulator Setup Wizard.
    /// </summary>
    public enum SetupStepId
    {
        HostEnvironmentInventory = 1,
        ValidAndroidSdkDiscovery = 2,
        SystemImageAndAvdCheck = 3,
        HardwareResourceEvaluation = 4,
        StackVerificationL2ToL5 = 5,
        ReadinessSynthesis = 6,
        BuildQaFixtures = 7,
        GuestRuntimeVerification = 8,
        AcceptanceReport = 9,
    }

    public sealed record SetupMenuDescriptor(
        SetupMenuOption Option,
        int Number,
        string Title,
        string Description,
        bool RequiresConfirmation = false);

    public sealed record SetupCheckpointRecord(
        SetupStepId Step,
        bool Verified,
        string InputSignature,
        string Summary,
        DateTimeOffset VerifiedAtUtc);

    public sealed record SetupCheckpointState
    {
        public int SchemaVersion { get; init; } = 1;
        public string? LastSdkPath { get; init; }
        public string? LastAvdIniPath { get; init; }
        public Dictionary<SetupStepId, SetupCheckpointRecord> VerifiedSteps { get; init; } = new();
        public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

        public void Validate()
        {
            if (SchemaVersion < 1)
                throw new ArgumentOutOfRangeException(nameof(SchemaVersion));
        }
    }

    public sealed record SetupWizardProgress(
        SetupStepId Step,
        int StepIndex,
        int TotalSteps,
        string Message,
        bool IsCachedReuse = false);

    public sealed record SetupStepResult(
        SetupStepId Step,
        string Title,
        bool Success,
        bool ReusedFromCache,
        bool SkippedByGate,
        string Summary,
        string DiagnosticsDetail,
        long DurationMs);

    public sealed record SetupWizardRequest
    {
        public string? TargetSdkPath { get; init; }
        public string? TargetAvdRootIniPath { get; init; }
        public IReadOnlyList<string>? QaFixtureDirectories { get; init; }
        public bool ForceRefresh { get; init; }
        public bool ConfirmDependencyInstall { get; init; }
        public bool AllowGuestLaunch { get; init; }
        public Func<string, CancellationToken, Task<bool>>? DependencyConfirmationCallback { get; init; }
        public Func<HostAdmissionResult, CancellationToken, Task<bool>>? GuestAdmissionConfirmationCallback { get; init; }
    }

    public sealed record SetupWizardReport(
        SetupMenuOption ExecutedOption,
        bool OverallSuccess,
        bool Cancelled,
        bool LowMemoryAdaptiveMode,
        string Headline,
        string AcceptanceSummary,
        IReadOnlyList<SetupStepResult> Steps,
        IReadOnlyList<LayerStatusSummary> Layers,
        UnifiedReadinessReport? DiagnosticsReport,
        HostAdmissionResult? GuestAdmission,
        string DiagnosticsDetail,
        DateTimeOffset CompletedAtUtc,
        long TotalDurationMs);
}

