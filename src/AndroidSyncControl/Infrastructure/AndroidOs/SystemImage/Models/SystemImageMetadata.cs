using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.Kernel;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemImage
{
    public enum SystemImageNodeId
    {
        OsMetadata = 0,
        PartitionLayout = 1,
        ArchitectureAndKernelAlignment = 2,
        ProvenanceAndReadiness = 3,
    }

    public sealed record AndroidOsBuildMetadata(
        bool BuildPropExists,
        bool BuildPropTruncated,
        int? SdkApiLevel,
        int? SystemSdkApiLevel,
        string? ReleaseVersion,
        string? SecurityPatch,
        string? BuildId,
        string? BuildType,
        string? BuildTags,
        string? BuildFlavor,
        string? Fingerprint,
        string? PrimaryAbi,
        IReadOnlyList<string> SupportedAbis,
        string? NativeBridgeLibrary,
        bool? TrebleEnabled,
        string? VndkVersion,
        int? BoardApiLevel,
        int? MinSupportedTargetSdk,
        string? RoSecure,
        string? RoDebuggable,
        bool? DynamicPartitionEnabled,
        IReadOnlyDictionary<string, string> SelectedProperties);

    public sealed record PartitionDependencyCheck(
        PartitionRole Role,
        string FileName,
        bool Required,
        bool Present,
        GuestFilesystemFormat DetectedFormat,
        PartitionIntegrityStatus IntegrityStatus,
        bool Compatible,
        string Evidence);

    public sealed record SystemImageEvidenceItem(
        string EvidenceId,
        SystemImageNodeId Node,
        string Source,
        string ObservedValue,
        EvidenceTrustLevel TrustLevel,
        bool Passed,
        string Detail);
}

