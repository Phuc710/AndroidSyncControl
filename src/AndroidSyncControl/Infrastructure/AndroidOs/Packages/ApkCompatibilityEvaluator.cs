using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Packages
{
    /// <summary>
    /// Pure, deterministic evaluator checking APK package compatibility against a selected
    /// L4-002 SystemImageCompatibilityReport (SDK API level, native/bridged ABI, and split completeness).
    /// Complexity: O(|ABI|) per APK.
    /// </summary>
    public static class ApkCompatibilityEvaluator
    {
        public static ApkCompatibilityAssessment Evaluate(
            ApkMetadataRecord package,
            SystemImageCompatibilityReport? targetImage)
        {
            ArgumentNullException.ThrowIfNull(package);
            var reasons = new List<string>(3);

            if (package.IntegrityStatus != ApkIntegrityStatus.ValidArchive ||
                package.ArchiveFormat == ApkArchiveFormat.InvalidOrCorrupted)
            {
                reasons.Add(package.Errors.FirstOrDefault() ?? $"Invalid or corrupted package ({package.IntegrityStatus}).");
                return new ApkCompatibilityAssessment(package, ApkCompatibilityStatus.InvalidArtifact, targetImage?.SystemImagePath, targetImage?.OsMetadata.SdkApiLevel, null, false, reasons.AsReadOnly());
            }

            if (package.SplitStatus is ApkSplitDependencyStatus.MissingBaseApk or ApkSplitDependencyStatus.MissingDeclaredSplit)
            {
                reasons.Add(package.Errors.FirstOrDefault() ?? $"Incomplete split APK bundle ({package.SplitStatus}).");
                return new ApkCompatibilityAssessment(package, ApkCompatibilityStatus.MissingSplitDependency, targetImage?.SystemImagePath, targetImage?.OsMetadata.SdkApiLevel, null, false, reasons.AsReadOnly());
            }

            if (targetImage is null || !targetImage.OsMetadata.SdkApiLevel.HasValue)
            {
                reasons.Add("No target Android system image selected; static package compatibility is Unknown.");
                return new ApkCompatibilityAssessment(package, ApkCompatibilityStatus.Unknown, targetImage?.SystemImagePath, null, null, false, reasons.AsReadOnly());
            }

            int imageApi = targetImage.OsMetadata.SdkApiLevel.Value;

            // 1. Minimum SDK compatibility
            if (package.MinSdkVersion.HasValue && package.MinSdkVersion.Value > imageApi)
            {
                reasons.Add($"Package minSdkVersion ({package.MinSdkVersion}) exceeds target system image API ({imageApi}).");
                return new ApkCompatibilityAssessment(package, ApkCompatibilityStatus.IncompatibleApi, targetImage.SystemImagePath, imageApi, null, false, reasons.AsReadOnly());
            }

            // 2. ABI compatibility (pure DEX / ABI-independent vs native primary ABI vs bridged secondary ABI)
            if (package.SupportedAbis.Count == 0)
            {
                reasons.Add($"Architecture-independent (pure DEX) package compatible with API {imageApi}.");
                return new ApkCompatibilityAssessment(package, ApkCompatibilityStatus.CompatibleStatic, targetImage.SystemImagePath, imageApi, "noarch", false, reasons.AsReadOnly());
            }

            string? primaryAbi = targetImage.OsMetadata.PrimaryAbi;
            if (!string.IsNullOrWhiteSpace(primaryAbi) &&
                package.SupportedAbis.Any(a => string.Equals(a, primaryAbi, StringComparison.OrdinalIgnoreCase)))
            {
                reasons.Add($"Native ABI '{primaryAbi}' matches target system image primary ABI.");
                return new ApkCompatibilityAssessment(package, ApkCompatibilityStatus.CompatibleStatic, targetImage.SystemImagePath, imageApi, primaryAbi, false, reasons.AsReadOnly());
            }

            string? bridgedMatch = package.SupportedAbis.FirstOrDefault(a =>
                targetImage.OsMetadata.SupportedAbis.Any(imgAbi => string.Equals(imgAbi, a, StringComparison.OrdinalIgnoreCase)));

            if (!string.IsNullOrWhiteSpace(bridgedMatch) && !string.IsNullOrWhiteSpace(targetImage.OsMetadata.NativeBridgeLibrary))
            {
                reasons.Add($"ABI '{bridgedMatch}' supported on target image via native bridge ({targetImage.OsMetadata.NativeBridgeLibrary}).");
                return new ApkCompatibilityAssessment(package, ApkCompatibilityStatus.CompatibleViaNativeBridge, targetImage.SystemImagePath, imageApi, bridgedMatch, true, reasons.AsReadOnly());
            }

            reasons.Add($"Unsupported ABI: package provides [{string.Join(", ", package.SupportedAbis)}] but target image supports [{string.Join(", ", targetImage.OsMetadata.SupportedAbis)}] (primary={primaryAbi ?? "?"}).");
            return new ApkCompatibilityAssessment(package, ApkCompatibilityStatus.IncompatibleAbi, targetImage.SystemImagePath, imageApi, null, false, reasons.AsReadOnly());
        }
    }
}

