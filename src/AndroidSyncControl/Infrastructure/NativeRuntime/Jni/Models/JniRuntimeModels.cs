using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.AndroidOs;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Jni
{
    public enum NativeLibraryLifecycleState
    {
        NotTested = 0,
        NotBuilt = 1,
        Built = 2,
        MetadataVerified = 3,
        AbiCompatible = 4,
        Packaged = 5,
        RuntimeLoadVerified = 6,
        ExecutionVerified = 7,
        Failed = 8,
    }

    public enum JniContractStatus
    {
        NotTested = 0,
        Unknown = 1,
        Unsupported = 2,
        Invalid = 3,
        Valid = 4,
    }

    public sealed record JniMethodDescriptor(
        string JavaClassName,
        string MethodName,
        string JniSignature,
        string NativeSymbolName,
        IReadOnlyList<string> ParameterTypes,
        string ReturnType,
        int MaxArrayElements = 4096,
        bool IsStatic = true,
        bool RequiresBufferOwnership = false);

    public sealed record JniContractDefinition(
        string ContractName,
        string LibraryName,
        int ContractAbiVersion,
        int MaxBufferBytes,
        IReadOnlyList<JniMethodDescriptor> Methods);

    public sealed record JniContractEvaluationReport(
        JniContractStatus Status,
        string ContractName,
        string LibraryName,
        int ValidatedMethodCount,
        IReadOnlyList<string> MissingOrMismatchedMethods,
        IReadOnlyList<string> Findings,
        DateTimeOffset EvaluatedAtUtc);

    public sealed record NativeLibraryLifecycleReport(
        NativeLibraryLifecycleState LifecycleState,
        string LibraryName,
        string? LibraryPath,
        string TargetAbi,
        string? ArtifactSha256,
        long ArtifactSizeBytes,
        ElfMetadataReport? ElfVerification,
        NativeAbiCompatibilityReport? AbiCompatibility,
        bool PackagedInApk,
        bool RuntimeLoadVerified,
        bool ExecutionVerified,
        IReadOnlyList<string> Diagnostics);

    public sealed record JniVerificationReport(
        bool Succeeded,
        JniContractEvaluationReport ContractEvaluation,
        NativeLibraryLifecycleReport LibraryLifecycle,
        NativeBuildVerificationReport? NativeBuildReport,
        FixtureBuildReport? FixtureBuildReport,
        bool CacheHit,
        bool StaleCacheInvalidated,
        BuildResourceAdmissionPlan AdmissionPlan,
        bool LiveJniRuntimeVerified,
        string JniRuntimeMetricsStatus,
        IReadOnlyList<string> Diagnostics,
        DateTimeOffset VerifiedAtUtc);
}

