using System;
using System.Collections.Generic;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Art
{
    /// <summary>
    /// L5.2 — Pure ART &amp; DEX compatibility evaluator.
    /// Maps DEX format versions to minimum Android API levels and cross-checks toolchain/system-image
    /// readiness without inferring compilation mode from artifact names or self-declared config.
    /// </summary>
    public static class ArtCompatibilityEvaluator
    {
        public static int GetMinimumApiForDexVersion(string? dexVersion) => dexVersion switch
        {
            "035" => 1,
            "037" => 24,
            "038" => 26,
            "039" => 28,
            "040" => 34,
            "041" => 35,
            _ => 0,
        };

        public static ArtCompatibilityReport Evaluate(
            DexMetadataReport? dex,
            AndroidBuildToolchainInventory? toolchain,
            InstalledSystemImage? systemImage = null,
            ArtEvidenceOrigin origin = ArtEvidenceOrigin.StaticMetadata)
        {
            var findings = new List<string>();
            bool hasToolchain = toolchain is not null && toolchain.CanPackageAndSignApk;
            if (!hasToolchain)
                findings.Add("Java/DEX build toolchain (javac/d8/apksigner) is incomplete or unavailable.");

            int? sysApi = systemImage is not null && int.TryParse(systemImage.ApiLevel, out int parsedApi)
                ? parsedApi
                : null;

            if (dex is null)
            {
                return new ArtCompatibilityReport(
                    Status: DexVerificationStatus.NotTested,
                    DexVersion: null,
                    MinSupportedApi: 0,
                    SystemImageApiLevel: sysApi,
                    IsDexVersionSupportedByApi: false,
                    HasBuildToolchainSupport: hasToolchain,
                    RuntimeLoadVerified: false,
                    EvidenceOrigin: origin,
                    Findings: findings.AsReadOnly(),
                    EvaluatedAtUtc: DateTimeOffset.UtcNow);
            }

            if (dex.Status != DexVerificationStatus.Valid)
            {
                findings.Add($"DEX metadata verification did not pass (status={dex.Status}).");
                return new ArtCompatibilityReport(
                    Status: dex.Status,
                    DexVersion: dex.DexVersion,
                    MinSupportedApi: 0,
                    SystemImageApiLevel: sysApi,
                    IsDexVersionSupportedByApi: false,
                    HasBuildToolchainSupport: hasToolchain,
                    RuntimeLoadVerified: false,
                    EvidenceOrigin: origin,
                    Findings: findings.AsReadOnly(),
                    EvaluatedAtUtc: DateTimeOffset.UtcNow);
            }

            int minApi = GetMinimumApiForDexVersion(dex.DexVersion);
            bool apiSupported = minApi > 0 && (!sysApi.HasValue || sysApi.Value >= minApi);

            if (minApi == 0)
            {
                findings.Add($"Unknown minimum API mapping for DEX version '{dex.DexVersion}'.");
            }
            else if (sysApi.HasValue && sysApi.Value < minApi)
            {
                findings.Add($"DEX version '{dex.DexVersion}' requires Android API >= {minApi}, but system image is API {sysApi.Value}.");
            }

            DexVerificationStatus status = apiSupported
                ? DexVerificationStatus.Valid
                : DexVerificationStatus.Unsupported;

            return new ArtCompatibilityReport(
                Status: status,
                DexVersion: dex.DexVersion,
                MinSupportedApi: minApi,
                SystemImageApiLevel: sysApi,
                IsDexVersionSupportedByApi: apiSupported,
                HasBuildToolchainSupport: hasToolchain,
                RuntimeLoadVerified: false,
                EvidenceOrigin: origin,
                Findings: findings.AsReadOnly(),
                EvaluatedAtUtc: DateTimeOffset.UtcNow);
        }
    }
}

