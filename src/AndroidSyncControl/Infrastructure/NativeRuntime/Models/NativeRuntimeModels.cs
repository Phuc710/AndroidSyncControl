using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.NativeRuntime
{
    public enum ElfVerificationStatus
    {
        NotTested = 0,
        Unknown = 1,
        Unsupported = 2,
        Invalid = 3,
        Valid = 4,
    }

    public enum ElfClass
    {
        Unknown = 0,
        Elf32 = 1,
        Elf64 = 2,
    }

    public enum ElfByteOrder
    {
        Unknown = 0,
        LittleEndian = 1,
        BigEndian = 2,
    }

    public enum ElfFileType
    {
        Unknown = 0,
        Relocatable = 1,
        Executable = 2,
        SharedObject = 3,
        Core = 4,
    }

    public sealed record ElfMetadataReport(
        ElfVerificationStatus Status,
        string FilePath,
        long FileSizeBytes,
        ElfClass ElfClass,
        ElfByteOrder ByteOrder,
        ElfFileType FileType,
        ushort MachineCode,
        string? MappedAbi,
        uint HeaderVersion,
        ulong EntryPoint,
        ulong ProgramHeaderOffset,
        ushort ProgramHeaderEntrySize,
        ushort ProgramHeaderCount,
        ulong SectionHeaderOffset,
        ushort SectionHeaderEntrySize,
        ushort SectionHeaderCount,
        bool IsValidSharedLibrary,
        IReadOnlyList<string> Diagnostics,
        long ParseDurationMs);

    public sealed record NativeToolchainInventory(
        CapabilityState SdkState,
        string? SdkRootPath,
        string SdkResolutionSource,
        CapabilityState NdkState,
        string? NdkRootPath,
        string? NdkVersion,
        string? NdkReleaseName,
        string? NdkProvenance,
        ToolchainToolStatus ClangCompiler,
        ToolchainToolStatus ClangPlusPlusCompiler,
        ToolchainToolStatus LinkerLld,
        string? SysrootPath,
        ToolchainToolStatus LlvmReadElf,
        ToolchainToolStatus LlvmObjdump,
        ToolchainToolStatus LlvmNm,
        ToolchainToolStatus LlvmStrip,
        ToolchainToolStatus CMake,
        ToolchainToolStatus Ninja,
        ToolchainToolStatus Rustc,
        IReadOnlyList<string> SupportedAbis,
        int MinApiLevel,
        int MaxApiLevel,
        bool CanCompileNativeX86_64,
        IReadOnlyList<string> MissingDependencies,
        IReadOnlyList<string> Diagnostics,
        DateTimeOffset CapturedAtUtc,
        long DiscoveryDurationMs)
    {
        public bool IsNativeToolchainReady =>
            SdkState == CapabilityState.Available &&
            NdkState == CapabilityState.Available &&
            CanCompileNativeX86_64;
    }

    public sealed record NativeAbiCompatibilityReport(
        ElfVerificationStatus Status,
        string DeclaredAbi,
        string? ActualBinaryAbi,
        int TargetApiLevel,
        int NdkMinApi,
        int NdkMaxApi,
        string? SystemImageAbi,
        int? SystemImageApiLevel,
        bool CanCompileForTargetAbi,
        bool IsCompatibleWithSystemImage,
        bool LiveExecutionVerified,
        IReadOnlyList<string> Findings,
        DateTimeOffset EvaluatedAtUtc);

    public sealed record NativeBuildVerificationReport(
        bool Succeeded,
        bool CacheHit,
        bool StaleCacheInvalidated,
        bool Cancelled,
        string FixtureName,
        string TargetAbi,
        int TargetApiLevel,
        string? OutputSharedLibraryPath,
        string? ArtifactSha256,
        long ArtifactSizeBytes,
        ElfMetadataReport? ElfVerification,
        NativeAbiCompatibilityReport? AbiCompatibility,
        BuildResourceAdmissionPlan AdmissionPlan,
        long CompilerPeakWorkingSetBytes,
        long CompileDurationMs,
        long CleanupDurationMs,
        bool CleanupVerified,
        IReadOnlyList<string> Diagnostics,
        string? ErrorMessage);
}

