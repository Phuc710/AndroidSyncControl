using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemServices
{
    public enum SystemServiceNodeId
    {
        BinderIpcFoundation = 0,
        PackageManagerService = 1,
        ActivityManagerLifecycle = 2,
        FrameworkMemoryManagement = 3,
        PermissionIsolationBoundary = 4,
        SystemServicesReadiness = 5,
    }

    public enum SystemServiceStatus
    {
        NotTested = 0,
        Unknown = 1,
        ReadyStatic = 2,
        Degraded = 3,
        Failed = 4,
        Blocked = 5,
    }

    public enum ServiceFailureCategory
    {
        None = 0,
        AnrTimeout = 1,
        UnhandledCrash = 2,
        BinderDeadObject = 3,
        PermissionDenied = 4,
        LmkTerminated = 5,
        PackageVerificationFailed = 6,
        StartupTimeout = 7,
        HostAdmissionBlocked = 8,
        InvalidContract = 9,
    }

    public enum AppLifecycleStage
    {
        Created = 0,
        Started = 1,
        Resumed = 2,
        Paused = 3,
        Stopped = 4,
        TrimMemory = 5,
        Destroyed = 6,
    }

    public readonly record struct ServiceDiagnosticEvent(
        long MonotonicTimestampMs,
        string ServiceOrComponent,
        ServiceFailureCategory FailureCategory,
        AppLifecycleStage? LifecycleStage,
        string Detail,
        int? ExitOrErrorCode = null);

    public sealed record SystemServiceNodeEvaluation(
        SystemServiceNodeId NodeId,
        SystemServiceStatus Status,
        IReadOnlyList<SystemServiceNodeId> Dependencies,
        bool ReusedFromCache,
        string Summary);

    public sealed record PackageManagerCompatibilitySummary(
        int TotalPackagesEvaluated,
        int CompatiblePackages,
        int IncompatiblePackages,
        int ProjectOwnedQaFixtures,
        bool RuntimePmVerified,
        string Summary);

    public sealed record FrameworkMemoryDiagnostics(
        SystemServiceStatus Status,
        MemoryPressureLevel HostPressure,
        AdmissionDecision HostAdmission,
        bool GuestTelemetryAvailable,
        bool LmkdRuntimeVerified,
        string Summary);

    public sealed record AppLifecycleVerificationSummary(
        SystemServiceStatus Status,
        bool ManifestIsolated,
        bool LifecycleCleanupVerified,
        int ObservedLifecycleTransitions,
        AppLifecycleStage? LatestStage,
        string Summary);

    public sealed record SystemServicesReport(
        string SystemImagePath,
        SystemServiceStatus OverallStaticStatus,
        DeviceCapabilityState RuntimeVerificationState,
        ServiceFailureCategory PrimaryFailureCategory,
        BinderIpcCompatibilityReport? BinderReport,
        PackageManagerCompatibilitySummary PackageManagerSummary,
        FrameworkMemoryDiagnostics FrameworkMemory,
        AppLifecycleVerificationSummary LifecycleVerification,
        bool PermissionIsolationEnforced,
        IReadOnlyList<SystemServiceNodeEvaluation> NodeEvaluations,
        IReadOnlyList<SystemServiceNodeId> RecomputedNodes,
        IReadOnlyList<SystemServiceNodeId> ReusedNodes,
        IReadOnlyList<ServiceDiagnosticEvent> BoundedDiagnosticEvents,
        bool BackgroundWorkDeferred,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset VerifiedAtUtc,
        long VerificationDurationMs);
}

