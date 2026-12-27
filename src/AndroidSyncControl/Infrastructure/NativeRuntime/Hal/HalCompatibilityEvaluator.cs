using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Hal
{
    /// <summary>
    /// L5.4 — Deterministic static HAL interface compatibility evaluator.
    /// Separates declaration validity, version compatibility, dependency completeness,
    /// image metadata compatibility, and runtime availability/verification.
    /// </summary>
    public static class HalCompatibilityEvaluator
    {
        private static readonly Regex InterfaceNameRegex = new(
            @"^[a-zA-Z_][a-zA-Z0-9_]*(\.[a-zA-Z_][a-zA-Z0-9_]*)+$",
            RegexOptions.Compiled);

        private static readonly Regex VersionRegex = new(
            @"^(?:v?\d+(?:\.\d+)*|V\d+)$",
            RegexOptions.Compiled);

        public static HalCompatibilityReport Evaluate(
            IReadOnlyList<HalInterfaceDeclaration> declarations,
            HalContractParseResult? parseResult = null,
            SystemImageCompatibilityReport? systemImage = null,
            IReadOnlySet<string>? changedInterfaces = null)
        {
            var findings = new List<string>();
            if (declarations is null || declarations.Count == 0)
            {
                return new HalCompatibilityReport(
                    HalCompatibilityStatus.NotTested, 0, 0, 0, 0, 0, 0,
                    new HalDependencyGraphResult(true, false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), 0, 0, 0, 0),
                    RuntimeAvailable: false,
                    RuntimeContractVerified: false,
                    new[] { "No HAL interface declarations provided." },
                    DateTimeOffset.UtcNow);
            }

            int compat = 0, unsup = 0, conflict = 0, incompat = 0, unknown = 0;

            if (parseResult is not null)
            {
                if (parseResult.ConflictingInterfaces.Count > 0)
                {
                    conflict += parseResult.ConflictingInterfaces.Count;
                    findings.Add($"Conflicting HAL declarations: {string.Join(", ", parseResult.ConflictingInterfaces)}.");
                }
                if (parseResult.DuplicateInterfaces.Count > 0)
                    findings.Add($"Duplicate HAL declarations: {string.Join(", ", parseResult.DuplicateInterfaces)}.");
            }

            int? sysApi = systemImage?.OsMetadata.SdkApiLevel ?? systemImage?.OsMetadata.SystemSdkApiLevel;

            foreach (var d in declarations)
            {
                if (!d.PartitionReadable)
                {
                    unknown++;
                    findings.Add($"Partition '{d.Partition}' unreadable for '{d.InterfaceName}'; status=Unknown.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(d.InterfaceName) || !InterfaceNameRegex.IsMatch(d.InterfaceName))
                {
                    incompat++;
                    findings.Add($"Invalid HAL interface name '{d.InterfaceName}'.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(d.Version) || !VersionRegex.IsMatch(d.Version))
                {
                    unsup++;
                    findings.Add($"Unsupported or malformed version '{d.Version}' on '{d.InterfaceName}'.");
                    continue;
                }

                if (d.Transport == HalTransportType.Unknown)
                {
                    unsup++;
                    findings.Add($"Unsupported HAL transport type for '{d.InterfaceName}'.");
                    continue;
                }

                if (d.TargetApiLevel.HasValue && sysApi.HasValue && d.TargetApiLevel.Value > sysApi.Value)
                {
                    incompat++;
                    findings.Add($"HAL '{d.InterfaceName}' requires API {d.TargetApiLevel.Value} > system image API {sysApi.Value}.");
                    continue;
                }

                compat++;
            }

            var depResult = HalDependencyEvaluator.Evaluate(declarations, changedInterfaces);
            if (!depResult.IsAcyclic)
            {
                incompat++;
                findings.Add($"HAL dependency cycle detected: {string.Join(", ", depResult.CycleMembers)}.");
            }
            if (depResult.HasMissingDependencies)
            {
                incompat++;
                findings.Add($"Missing HAL dependencies: {string.Join(", ", depResult.MissingDependencies)}.");
            }

            HalCompatibilityStatus overall;
            if (conflict > 0) overall = HalCompatibilityStatus.Conflicting;
            else if (incompat > 0) overall = HalCompatibilityStatus.Incompatible;
            else if (unsup > 0) overall = HalCompatibilityStatus.Unsupported;
            else if (unknown > 0 && compat == 0) overall = HalCompatibilityStatus.Unknown;
            else if (compat > 0) overall = HalCompatibilityStatus.CompatibleStatic;
            else overall = HalCompatibilityStatus.Unknown;

            return new HalCompatibilityReport(
                Status: overall,
                TotalInterfaces: declarations.Count,
                CompatibleStaticCount: compat,
                UnsupportedCount: unsup,
                ConflictingCount: conflict,
                IncompatibleCount: incompat,
                UnknownCount: unknown,
                DependencyResult: depResult,
                RuntimeAvailable: false,         // Host static check never claims runtime HAL availability
                RuntimeContractVerified: false,  // Never promote CompatibleStatic to RuntimeVerified
                Findings: findings.AsReadOnly(),
                EvaluatedAtUtc: DateTimeOffset.UtcNow);
        }
    }
}
