using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemImage
{
    /// <summary>
    /// Pure, deterministic evidence-based evaluator for L4-002 System Image &amp; Partition Compatibility.
    /// Reuses L2 SDK capabilities and L3 Kernel/Driver/Filesystem reports without re-reading disk images.
    /// Complexity: O(|V| + |E| + |P|) where |V|=4 DAG nodes and |P|=partition artifacts.
    /// </summary>
    internal static class PartitionCompatibilityEvaluator
    {
        public static (SystemImageNodeEvaluation Node, IReadOnlyList<SystemImageEvidenceItem> Evidence, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors)
            EvaluateOsMetadataNode(
                AndroidOsBuildMetadata meta,
                SystemImageProvenance provenance,
                IReadOnlyList<SystemImageNodeId> deps)
        {
            var evidence = new List<SystemImageEvidenceItem>(4);
            var warnings = new List<string>();
            var errors = new List<string>();

            if (!meta.BuildPropExists)
            {
                errors.Add("Missing build.prop in system image directory; Android OS metadata cannot be verified.");
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-META-BUILDPROP", SystemImageNodeId.OsMetadata, "build.prop", "Missing",
                    EvidenceTrustLevel.Unverified, false, "build.prop not found in system image directory."));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.OsMetadata, SystemImageCompatibilityStatus.Incompatible, deps, false, errors[0]),
                    evidence, warnings, errors);
            }

            if (meta.BuildPropTruncated)
                warnings.Add($"build.prop exceeded bounded {AndroidBuildPropParser.MaxBoundedReadBytes / 1024} KB cap; parsed leading properties safely.");

            if (!meta.SdkApiLevel.HasValue || meta.SdkApiLevel.Value <= 0)
            {
                errors.Add("build.prop missing valid numeric ro.build.version.sdk.");
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-META-API", SystemImageNodeId.OsMetadata, "build.prop", "Missing/Invalid",
                    EvidenceTrustLevel.SelfDeclaredMetadata, false, "ro.build.version.sdk missing or non-numeric."));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.OsMetadata, SystemImageCompatibilityStatus.Incompatible, deps, false, errors[0]),
                    evidence, warnings, errors);
            }

            evidence.Add(new SystemImageEvidenceItem(
                "L4-META-API", SystemImageNodeId.OsMetadata, "build.prop",
                $"API {meta.SdkApiLevel} (Android {meta.ReleaseVersion ?? "?"}, {meta.BuildType ?? "?"}/{meta.BuildTags ?? "?"})",
                EvidenceTrustLevel.SelfDeclaredMetadata, true,
                "Parsed bounded build.prop OS version metadata (SelfDeclaredMetadata; not cryptographic proof)."));

            // Internal build.prop SDK consistency (ro.build.version.sdk vs ro.system.build.version.sdk)
            if (meta.SystemSdkApiLevel.HasValue && meta.SystemSdkApiLevel.Value != meta.SdkApiLevel.Value)
            {
                string msg = $"Internal build.prop API mismatch: ro.build.version.sdk={meta.SdkApiLevel} vs ro.system.build.version.sdk={meta.SystemSdkApiLevel}.";
                errors.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-META-INTERNAL-SDK", SystemImageNodeId.OsMetadata, "build.prop",
                    $"{meta.SdkApiLevel} != {meta.SystemSdkApiLevel}",
                    EvidenceTrustLevel.SelfDeclaredMetadata, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.OsMetadata, SystemImageCompatibilityStatus.Incompatible, deps, false, msg),
                    evidence, warnings, errors);
            }

            // Cross-validate source.properties DeclaredApiLevel against build.prop ro.build.version.sdk
            if (!string.IsNullOrWhiteSpace(provenance.DeclaredApiLevel) &&
                int.TryParse(provenance.DeclaredApiLevel, out int declaredApi))
            {
                bool match = declaredApi == meta.SdkApiLevel.Value;
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-META-SOURCEPROPS-API", SystemImageNodeId.OsMetadata, "source.properties <-> build.prop",
                    $"source.properties={declaredApi}, build.prop={meta.SdkApiLevel}",
                    EvidenceTrustLevel.SelfDeclaredMetadata, match,
                    match ? "Declared SDK API level matches build.prop." : "API mismatch between source.properties and build.prop."));

                if (!match)
                {
                    string msg = $"API level mismatch: source.properties declares API {declaredApi} but build.prop declares API {meta.SdkApiLevel}.";
                    errors.Add(msg);
                    return (
                        new SystemImageNodeEvaluation(SystemImageNodeId.OsMetadata, SystemImageCompatibilityStatus.Incompatible, deps, false, msg),
                        evidence, warnings, errors);
                }
            }
            else if (!provenance.HasSourceProperties)
            {
                warnings.Add("source.properties missing; cross-check against SDK package metadata could not be completed.");
            }

            // Optional VNDK / Board API forward-compatibility check
            if (meta.BoardApiLevel.HasValue && meta.BoardApiLevel.Value > meta.SdkApiLevel.Value)
            {
                string msg = $"Incompatible board API level: ro.board.api_level={meta.BoardApiLevel} exceeds system SDK API {meta.SdkApiLevel}.";
                errors.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-META-BOARDAPI", SystemImageNodeId.OsMetadata, "build.prop",
                    $"board={meta.BoardApiLevel} > sdk={meta.SdkApiLevel}",
                    EvidenceTrustLevel.SelfDeclaredMetadata, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.OsMetadata, SystemImageCompatibilityStatus.Incompatible, deps, false, msg),
                    evidence, warnings, errors);
            }

            if (!string.IsNullOrWhiteSpace(meta.VndkVersion) &&
                int.TryParse(meta.VndkVersion, out int vndkApi) &&
                vndkApi > meta.SdkApiLevel.Value)
            {
                string msg = $"Incompatible VNDK version: ro.vndk.version={vndkApi} exceeds system SDK API {meta.SdkApiLevel}.";
                errors.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-META-VNDK", SystemImageNodeId.OsMetadata, "build.prop",
                    $"vndk={vndkApi} > sdk={meta.SdkApiLevel}",
                    EvidenceTrustLevel.SelfDeclaredMetadata, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.OsMetadata, SystemImageCompatibilityStatus.Incompatible, deps, false, msg),
                    evidence, warnings, errors);
            }

            return (
                new SystemImageNodeEvaluation(
                    SystemImageNodeId.OsMetadata,
                    SystemImageCompatibilityStatus.CompatibleStatic,
                    deps,
                    false,
                    $"OS metadata consistent: Android {meta.ReleaseVersion ?? "?"} (API {meta.SdkApiLevel}, {meta.BuildType ?? "?"}/{meta.BuildTags ?? "?"}, Treble={meta.TrebleEnabled?.ToString() ?? "unspecified"})."),
                evidence, warnings, errors);
        }

        public static (SystemImageNodeEvaluation Node, IReadOnlyList<PartitionDependencyCheck> Checks, IReadOnlyList<SystemImageEvidenceItem> Evidence, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors)
            EvaluatePartitionLayoutNode(
                AndroidOsBuildMetadata meta,
                GuestFilesystemCompatibilityReport fsReport,
                IReadOnlyList<SystemImageNodeId> deps)
        {
            var checks = new List<PartitionDependencyCheck>(fsReport.Partitions.Count);
            var evidence = new List<SystemImageEvidenceItem>(4);
            var warnings = new List<string>();
            var errors = new List<string>();

            // Android 8.0 (API 26+) / Project Treble requires a separate vendor.img partition
            bool vendorRequired = meta.TrebleEnabled == true || (meta.SdkApiLevel.HasValue && meta.SdkApiLevel.Value >= 26);

            bool hasIncompatible = false;
            bool hasUnknown = false;

            foreach (var part in fsReport.Partitions)
            {
                bool required = part.Role switch
                {
                    PartitionRole.System => true,
                    PartitionRole.Ramdisk => true,
                    PartitionRole.Vendor => vendorRequired,
                    _ => false,
                };

                bool formatValid = IsFormatCompatibleForRole(part.Role, part.DetectedFormat);
                bool compatible;
                string detail;

                if (!part.Exists)
                {
                    compatible = !required;
                    detail = required
                        ? $"Required partition '{part.RelativeName}' ({part.Role}) is missing (Treble={meta.TrebleEnabled?.ToString() ?? "?"}, API={meta.SdkApiLevel?.ToString() ?? "?"})."
                        : $"Optional partition '{part.RelativeName}' not present.";
                    if (required)
                    {
                        hasIncompatible = true;
                        errors.Add(detail);
                    }
                }
                else if (part.IntegrityStatus == PartitionIntegrityStatus.IncompatibleArtifact || !formatValid)
                {
                    compatible = false;
                    hasIncompatible = true;
                    detail = $"Partition '{part.RelativeName}' has incompatible binary format '{part.DetectedFormat}' (Integrity={part.IntegrityStatus}).";
                    errors.Add(detail);
                }
                else if (part.IntegrityStatus == PartitionIntegrityStatus.UnknownIntegrity)
                {
                    compatible = false;
                    hasUnknown = true;
                    detail = $"Partition '{part.RelativeName}' format '{part.DetectedFormat}' could not be statically verified.";
                    warnings.Add(detail);
                }
                else
                {
                    compatible = true;
                    detail = $"Partition '{part.RelativeName}' verified statically: {part.DetectedFormat} ({part.LogicalSizeBytes} B logical / {part.PhysicalSizeBytes} B physical).";
                }

                checks.Add(new PartitionDependencyCheck(
                    part.Role,
                    part.RelativeName,
                    required,
                    part.Exists,
                    part.DetectedFormat,
                    part.IntegrityStatus,
                    compatible,
                    detail));
            }

            // Enforce required OS-level partition contracts even when L3.5 omitted an optional partition entry (e.g., vendor.img on Treble/API 26+)
            var requiredRoles = new List<(PartitionRole Role, string FileName)>
            {
                (PartitionRole.System, "system.img"),
                (PartitionRole.Ramdisk, "ramdisk.img"),
            };
            if (vendorRequired)
                requiredRoles.Add((PartitionRole.Vendor, "vendor.img"));

            foreach (var (reqRole, reqFile) in requiredRoles)
            {
                if (!checks.Any(c => c.Role == reqRole))
                {
                    hasIncompatible = true;
                    string detail = $"Required partition '{reqFile}' ({reqRole}) is missing (Treble={meta.TrebleEnabled?.ToString() ?? "?"}, API={meta.SdkApiLevel?.ToString() ?? "?"}).";
                    errors.Add(detail);
                    checks.Add(new PartitionDependencyCheck(
                        reqRole,
                        reqFile,
                        Required: true,
                        Present: false,
                        GuestFilesystemFormat.Unknown,
                        PartitionIntegrityStatus.MissingArtifact,
                        Compatible: false,
                        Evidence: detail));
                }
            }

            // Cross-check DynamicPartition flag alignment with system/vendor GPT or filesystem container format
            if (meta.DynamicPartitionEnabled == true)
            {
                var sysPart = checks.FirstOrDefault(c => c.Role == PartitionRole.System);
                bool sysMatchesDynamic = sysPart is not null && sysPart.Present &&
                    sysPart.DetectedFormat is GuestFilesystemFormat.GptAndroidDynamicDisk
                        or GuestFilesystemFormat.Ext4
                        or GuestFilesystemFormat.Erofs
                        or GuestFilesystemFormat.AndroidSparseContainer;

                evidence.Add(new SystemImageEvidenceItem(
                    "L4-PART-DYNAMIC", SystemImageNodeId.PartitionLayout, "advancedFeatures.ini <-> system.img",
                    $"DynamicPartition=on, system.img={sysPart?.DetectedFormat.ToString() ?? "Missing"}",
                    EvidenceTrustLevel.HostInspectedArtifact, sysMatchesDynamic,
                    sysMatchesDynamic
                        ? "DynamicPartition flag aligns with inspected system.img container format."
                        : "DynamicPartition=on declared, but system.img format is missing or incompatible."));

                if (!sysMatchesDynamic)
                {
                    hasIncompatible = true;
                    errors.Add("DynamicPartition=on declared in advancedFeatures.ini, but system.img container is missing or incompatible.");
                }
            }

            evidence.Add(new SystemImageEvidenceItem(
                "L4-PART-LAYOUT", SystemImageNodeId.PartitionLayout, "GuestFilesystemCompatibilityService (L3.5)",
                $"Partitions={checks.Count(c => c.Present)}/{checks.Count}, RequiredSatisfied={checks.Where(c => c.Required).All(c => c.Compatible)}",
                EvidenceTrustLevel.HostInspectedArtifact, !hasIncompatible && !hasUnknown,
                $"Reused L3.5 binary partition header inspection (Treble vendor required={vendorRequired})."));

            SystemImageCompatibilityStatus status = hasIncompatible
                ? SystemImageCompatibilityStatus.Incompatible
                : hasUnknown
                    ? SystemImageCompatibilityStatus.Unknown
                    : SystemImageCompatibilityStatus.CompatibleStatic;

            string explanation = status == SystemImageCompatibilityStatus.CompatibleStatic
                ? $"All required partitions ({string.Join(", ", checks.Where(c => c.Required).Select(c => c.FileName))}) present with compatible binary headers."
                : errors.FirstOrDefault() ?? warnings.FirstOrDefault() ?? "Partition layout verification incomplete.";

            return (
                new SystemImageNodeEvaluation(SystemImageNodeId.PartitionLayout, status, deps, false, explanation),
                checks, evidence, warnings, errors);
        }

        public static (SystemImageNodeEvaluation Node, IReadOnlyList<SystemImageEvidenceItem> Evidence, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors)
            EvaluateArchitectureAndKernelNode(
                AndroidOsBuildMetadata meta,
                KernelImageVerificationReport kernelReport,
                DeviceDriverCompatibilityReport driverReport,
                VirtualizationEngineCapabilities sdkCaps,
                IReadOnlyList<SystemImageNodeId> deps)
        {
            var evidence = new List<SystemImageEvidenceItem>(4);
            var warnings = new List<string>();
            var errors = new List<string>();

            string? propsAbi = NormalizeAbi(meta.PrimaryAbi);
            string? sourceAbi = NormalizeAbi(kernelReport.Provenance.DeclaredAbi);
            string? kernelArch = NormalizeAbi(kernelReport.HeaderMetadata.DetectedBinaryArchitecture);
            var hostSupported = new HashSet<string>(
                sdkCaps.SupportedGuestAbis.Select(NormalizeAbi).Where(a => a is not null)!,
                StringComparer.OrdinalIgnoreCase);

            // 1. Primary ABI consistency: build.prop vs source.properties
            if (propsAbi is not null && sourceAbi is not null && !string.Equals(propsAbi, sourceAbi, StringComparison.OrdinalIgnoreCase))
            {
                string msg = $"ABI mismatch: build.prop primary ABI '{meta.PrimaryAbi}' does not match source.properties ABI '{kernelReport.Provenance.DeclaredAbi}'.";
                errors.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-ARCH-ABI-MATCH", SystemImageNodeId.ArchitectureAndKernelAlignment, "build.prop <-> source.properties",
                    $"{meta.PrimaryAbi} != {kernelReport.Provenance.DeclaredAbi}",
                    EvidenceTrustLevel.SelfDeclaredMetadata, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.ArchitectureAndKernelAlignment, SystemImageCompatibilityStatus.Incompatible, deps, false, msg),
                    evidence, warnings, errors);
            }

            string? effectiveAbi = propsAbi ?? sourceAbi;

            // 2. Primary ABI vs actual Linux kernel binary header architecture (from L3.1)
            if (effectiveAbi is not null && kernelArch is not null && !string.Equals(effectiveAbi, kernelArch, StringComparison.OrdinalIgnoreCase))
            {
                string msg = $"Architecture mismatch: OS primary ABI '{effectiveAbi}' is incompatible with kernel binary architecture '{kernelReport.HeaderMetadata.DetectedBinaryArchitecture}'.";
                errors.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-ARCH-KERNEL-MATCH", SystemImageNodeId.ArchitectureAndKernelAlignment, "build.prop <-> kernel binary header (L3.1)",
                    $"OS={effectiveAbi} != Kernel={kernelArch}",
                    EvidenceTrustLevel.HostInspectedArtifact, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.ArchitectureAndKernelAlignment, SystemImageCompatibilityStatus.Incompatible, deps, false, msg),
                    evidence, warnings, errors);
            }

            // 3. Kernel artifact / KMI alignment (from L3.1 + L3.2)
            if (kernelReport.ArtifactAvailabilityStatus != KernelVerificationStatus.Valid)
            {
                string msg = $"Kernel artifact unavailable or invalid ({kernelReport.ArtifactAvailabilityStatus}).";
                errors.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-ARCH-KERNEL-ARTIFACT", SystemImageNodeId.ArchitectureAndKernelAlignment, "KernelImageVerificationService (L3.1)",
                    kernelReport.ArtifactAvailabilityStatus.ToString(),
                    EvidenceTrustLevel.HostInspectedArtifact, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.ArchitectureAndKernelAlignment, SystemImageCompatibilityStatus.Incompatible, deps, false, msg),
                    evidence, warnings, errors);
            }

            if (driverReport.KmiCompatibility.Status is KernelVerificationStatus.Invalid or KernelVerificationStatus.Unsupported)
            {
                string msg = $"Kernel KMI incompatibility: {driverReport.KmiCompatibility.Evidence}";
                errors.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-ARCH-KMI", SystemImageNodeId.ArchitectureAndKernelAlignment, "DeviceDriverCompatibilityService (L3.2)",
                    driverReport.KmiCompatibility.Status.ToString(),
                    EvidenceTrustLevel.HostInspectedArtifact, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.ArchitectureAndKernelAlignment, SystemImageCompatibilityStatus.Incompatible, deps, false, msg),
                    evidence, warnings, errors);
            }

            // 4. Host CPU / virtualization architecture support (from L2.1)
            if (effectiveAbi is null)
            {
                string msg = "Guest primary ABI could not be determined from build.prop or source.properties.";
                warnings.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-ARCH-HOST-SUPPORT", SystemImageNodeId.ArchitectureAndKernelAlignment, "build.prop / source.properties",
                    "Unknown", EvidenceTrustLevel.Unverified, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.ArchitectureAndKernelAlignment, SystemImageCompatibilityStatus.Unknown, deps, false, msg),
                    evidence, warnings, errors);
            }

            bool hostSupportsAbi = hostSupported.Count == 0 || hostSupported.Contains(effectiveAbi);
            if (!hostSupportsAbi)
            {
                string msg = $"Guest ABI '{effectiveAbi}' is unsupported on host architecture '{sdkCaps.HostArchitecture}' (supported: {string.Join(", ", sdkCaps.SupportedGuestAbis)}).";
                errors.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-ARCH-HOST-SUPPORT", SystemImageNodeId.ArchitectureAndKernelAlignment, "AndroidSdkDiscoveryService (L2.1)",
                    $"Guest={effectiveAbi}, Host={sdkCaps.HostArchitecture}",
                    EvidenceTrustLevel.HostInspectedArtifact, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.ArchitectureAndKernelAlignment, SystemImageCompatibilityStatus.Unsupported, deps, false, msg),
                    evidence, warnings, errors);
            }

            string bridgeNote = !string.IsNullOrWhiteSpace(meta.NativeBridgeLibrary)
                ? $" (secondary bridged ABIs via {meta.NativeBridgeLibrary}: {string.Join(",", meta.SupportedAbis)})"
                : string.Empty;

            evidence.Add(new SystemImageEvidenceItem(
                "L4-ARCH-ALIGNED", SystemImageNodeId.ArchitectureAndKernelAlignment,
                "build.prop <-> source.properties <-> L3.1 Kernel <-> L2.1 Host",
                $"PrimaryABI={effectiveAbi}, Kernel={kernelArch ?? "unknown"}, KMI={driverReport.KmiCompatibility.ParsedGkiRelease ?? "n/a"}, Host={sdkCaps.HostArchitecture}",
                EvidenceTrustLevel.HostInspectedArtifact, true,
                $"Guest ABI, kernel binary architecture, and host architecture aligned{bridgeNote}."));

            return (
                new SystemImageNodeEvaluation(
                    SystemImageNodeId.ArchitectureAndKernelAlignment,
                    SystemImageCompatibilityStatus.CompatibleStatic,
                    deps,
                    false,
                    $"Architecture aligned: PrimaryABI={effectiveAbi}, Kernel={kernelArch ?? "unverified"}, Host={sdkCaps.HostArchitecture}{bridgeNote}."),
                evidence, warnings, errors);
        }

        public static (SystemImageNodeEvaluation Node, IReadOnlyList<SystemImageEvidenceItem> Evidence, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors)
            EvaluateProvenanceAndReadinessNode(
                DeviceDriverCompatibilityReport driverReport,
                IReadOnlyList<SystemImageNodeId> deps)
        {
            var evidence = new List<SystemImageEvidenceItem>(2);
            var warnings = new List<string>();
            var errors = new List<string>();

            var prov = driverReport.ProvenanceStatus;
            var nonStock = driverReport.KernelReport.Provenance.NonStockAuxiliaryFiles;

            if (prov == ImageProvenanceStatus.ModifiedOrUnknownProvenance)
            {
                string msg = $"Non-stock auxiliary artifact(s) detected ({string.Join(", ", nonStock)}); provenance is ModifiedOrUnknownProvenance and excluded from approved clean QA baseline.";
                warnings.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-PROV-STATUS", SystemImageNodeId.ProvenanceAndReadiness, "DeviceDriverCompatibilityService (L3.2)",
                    $"{prov} ({string.Join(", ", nonStock)})",
                    EvidenceTrustLevel.HostInspectedArtifact, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.ProvenanceAndReadiness, SystemImageCompatibilityStatus.DegradedProvenance, deps, false, msg),
                    evidence, warnings, errors);
            }

            if (prov == ImageProvenanceStatus.UnverifiedImage)
            {
                string msg = "Official SDK provenance metadata (source.properties / package.xml) is incomplete; provenance is UnverifiedImage.";
                warnings.Add(msg);
                evidence.Add(new SystemImageEvidenceItem(
                    "L4-PROV-STATUS", SystemImageNodeId.ProvenanceAndReadiness, "DeviceDriverCompatibilityService (L3.2)",
                    prov.ToString(), EvidenceTrustLevel.Unverified, false, msg));
                return (
                    new SystemImageNodeEvaluation(SystemImageNodeId.ProvenanceAndReadiness, SystemImageCompatibilityStatus.Unknown, deps, false, msg),
                    evidence, warnings, errors);
            }

            // Explicit trust-boundary evidence: AVB metadata presence is SelfDeclaredMetadata, never cryptographic verification
            evidence.Add(new SystemImageEvidenceItem(
                "L4-PROV-STATUS", SystemImageNodeId.ProvenanceAndReadiness, "DeviceDriverCompatibilityService (L3.2)",
                $"{prov}, HasVerifiedBootParams={driverReport.HasVerifiedBootParams}",
                EvidenceTrustLevel.SelfDeclaredMetadata, true,
                "Clean official SDK directory provenance observed (static metadata only; live Guest runtime remains NotTested)."));

            return (
                new SystemImageNodeEvaluation(
                    SystemImageNodeId.ProvenanceAndReadiness,
                    SystemImageCompatibilityStatus.CompatibleStatic,
                    deps,
                    false,
                    $"Clean official SDK image provenance ({prov}); static checks passed while live Guest runtime remains NotTested."),
                evidence, warnings, errors);
        }

        public static SystemImageCompatibilityStatus AggregateFailClosed(
            IReadOnlyDictionary<SystemImageNodeId, SystemImageNodeEvaluation> nodes)
        {
            var vals = nodes.Values;
            if (vals.Any(n => n.Status == SystemImageCompatibilityStatus.Incompatible))
                return SystemImageCompatibilityStatus.Incompatible;
            if (vals.Any(n => n.Status == SystemImageCompatibilityStatus.Unsupported))
                return SystemImageCompatibilityStatus.Unsupported;
            if (vals.Any(n => n.Status == SystemImageCompatibilityStatus.Unknown))
                return SystemImageCompatibilityStatus.Unknown;
            if (vals.Any(n => n.Status == SystemImageCompatibilityStatus.DegradedProvenance))
                return SystemImageCompatibilityStatus.DegradedProvenance;
            if (vals.All(n => n.Status == SystemImageCompatibilityStatus.CompatibleStatic))
                return SystemImageCompatibilityStatus.CompatibleStatic;
            return SystemImageCompatibilityStatus.Unknown;
        }

        internal static string? NormalizeAbi(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim().ToLowerInvariant();
            return s switch
            {
                "x86_64" or "amd64" or "x64" => "x86_64",
                "arm64-v8a" or "arm64" or "aarch64" => "arm64-v8a",
                "x86" or "i386" or "i686" => "x86",
                "armeabi-v7a" or "arm" or "armv7" => "armeabi-v7a",
                _ => s,
            };
        }

        private static bool IsFormatCompatibleForRole(PartitionRole role, GuestFilesystemFormat format) => role switch
        {
            PartitionRole.System => format is GuestFilesystemFormat.GptAndroidDynamicDisk
                or GuestFilesystemFormat.Ext4
                or GuestFilesystemFormat.Ext2OrExt3
                or GuestFilesystemFormat.Erofs
                or GuestFilesystemFormat.F2fs
                or GuestFilesystemFormat.AndroidSparseContainer,
            PartitionRole.Vendor => format is GuestFilesystemFormat.GptAndroidDynamicDisk
                or GuestFilesystemFormat.Ext4
                or GuestFilesystemFormat.Ext2OrExt3
                or GuestFilesystemFormat.Erofs
                or GuestFilesystemFormat.F2fs
                or GuestFilesystemFormat.AndroidSparseContainer,
            PartitionRole.Ramdisk => format == GuestFilesystemFormat.RamdiskArchive,
            PartitionRole.Userdata => format is GuestFilesystemFormat.Ext4
                or GuestFilesystemFormat.F2fs
                or GuestFilesystemFormat.GptAndroidDynamicDisk
                or GuestFilesystemFormat.AndroidSparseContainer
                or GuestFilesystemFormat.UnformattedZeroedTemplate
                or GuestFilesystemFormat.Qcow2Overlay,
            PartitionRole.EncryptionKey => format is GuestFilesystemFormat.GptAndroidDynamicDisk
                or GuestFilesystemFormat.Ext4
                or GuestFilesystemFormat.UnformattedZeroedTemplate,
            _ => format != GuestFilesystemFormat.Unsupported && format != GuestFilesystemFormat.Unknown,
        };
    }
}
