using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.Host.Resources;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Packages
{
    public enum ApkArchiveFormat
    {
        Unknown = 0,
        SingleApk = 1,
        XapkBundle = 2,
        ApksSplitBundle = 3,
        InvalidOrCorrupted = 4,
    }

    public enum ApkOwnershipScope
    {
        Unknown = 0,
        ProjectOwnedQa = 1,
        ThirdPartyOrExternal = 2,
    }

    public enum ApkIntegrityStatus
    {
        ValidArchive = 0,
        CorruptedArchive = 1,
        InvalidFormat = 2,
        MissingFile = 3,
    }

    public enum ApkSplitDependencyStatus
    {
        Standalone = 0,
        CompleteSplitSet = 1,
        MissingBaseApk = 2,
        MissingDeclaredSplit = 3,
    }

    public enum ApkCompatibilityStatus
    {
        Unknown = 0,
        CompatibleStatic = 1,
        CompatibleViaNativeBridge = 2,
        IncompatibleApi = 3,
        IncompatibleAbi = 4,
        MissingSplitDependency = 5,
        InvalidArtifact = 6,
    }

    public sealed record ApkSigningSummary(
        bool HasSignatureBlock,
        bool VerifiedByApksigner,
        string? CertificateSha256,
        string? SigningSchemeSummary,
        string? Diagnostic);

    public sealed record ApkMetadataRecord(
        string FilePath,
        string FileName,
        long FileSizeBytes,
        DateTimeOffset LastWriteTimeUtc,
        ApkArchiveFormat ArchiveFormat,
        ApkIntegrityStatus IntegrityStatus,
        string? PackageName,
        string? VersionName,
        long? VersionCode,
        int? MinSdkVersion,
        int? TargetSdkVersion,
        IReadOnlyList<string> SupportedAbis,
        IReadOnlyList<string> SplitEntries,
        ApkSplitDependencyStatus SplitStatus,
        IReadOnlyList<string> MissingSplitDependencies,
        ApkSigningSummary Signing,
        string? FileSha256,
        ApkOwnershipScope OwnershipScope,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors);

    public sealed record ApkCompatibilityAssessment(
        ApkMetadataRecord Package,
        ApkCompatibilityStatus Status,
        string? TargetSystemImagePath,
        int? TargetSystemImageApi,
        string? MatchedAbi,
        bool UsesNativeBridge,
        IReadOnlyList<string> Reasons);

    public sealed record ApkInventoryReport(
        string SourceDirectory,
        bool DirectoryExists,
        int TotalFilesScanned,
        IReadOnlyList<ApkMetadataRecord> Packages,
        IReadOnlyDictionary<string, IReadOnlyList<ApkMetadataRecord>> PackagesById,
        IReadOnlyList<string> DuplicatePackageIds,
        IReadOnlyList<ApkCompatibilityAssessment> CompatibilityAssessments,
        int CacheHits,
        int IncrementalReinspected,
        bool IntegrityHashesComputed,
        bool BackgroundWorkDeferred,
        MemoryPressureLevel HostPressureLevel,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<string> Errors,
        DateTimeOffset ScannedAtUtc,
        long ScanDurationMs);
}

