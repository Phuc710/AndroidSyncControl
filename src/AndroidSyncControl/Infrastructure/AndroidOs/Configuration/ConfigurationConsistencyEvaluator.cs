using System;
using System.Collections.Generic;
using System.IO;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Configuration
{
    public sealed record ConfigurationEvaluationContext(
        HostInfrastructureStatusSnapshot? HostSnapshot = null,
        VirtualizationEngineCapabilities? SdkCapabilities = null,
        SystemImageCompatibilityReport? SystemImageReport = null);

    /// <summary>
    /// Pure, deterministic cross-module operational consistency evaluator for each ConfigurationNodeId.
    /// Reuses existing L1-L4 reports without duplicating I/O or probing; keeps static validity
    /// strictly separated from live Guest runtime verification.
    /// Complexity: O(1) per node -> O(V_dirty + E_dirty) per incremental evaluation.
    /// </summary>
    public static class ConfigurationConsistencyEvaluator
    {
        public static (ConfigurationNodeEvaluation Node, IReadOnlyList<ConfigurationValidationFinding> Findings)
            EvaluateNode(
                ConfigurationNodeId nodeId,
                IReadOnlyList<ConfigurationNodeId> deps,
                EffectiveConfigurationSnapshot effective,
                IReadOnlyList<ConfigurationValidationFinding> schemaFindings,
                ConfigurationEvaluationContext ctx)
        {
            var nodeFindings = new List<ConfigurationValidationFinding>(2);
            var map = effective.ResolvedSettings;

            // Collect any schema or source-conflict findings already targeting this node
            for (int i = 0; i < schemaFindings.Count; i++)
            {
                if (schemaFindings[i].Node == nodeId)
                    nodeFindings.Add(schemaFindings[i]);
            }
            for (int i = 0; i < effective.ResolutionConflicts.Count; i++)
            {
                if (effective.ResolutionConflicts[i].Node == nodeId)
                    nodeFindings.Add(effective.ResolutionConflicts[i]);
            }

            switch (nodeId)
            {
                case ConfigurationNodeId.SchemaVersion:
                    break;

                case ConfigurationNodeId.SdkPath:
                {
                    if (map.TryGetValue("sdk.path", out var sdkVal) && sdkVal.TypedValue is string sdkPath && !string.IsNullOrWhiteSpace(sdkPath))
                    {
                        if (!Path.IsPathRooted(sdkPath))
                        {
                            nodeFindings.Add(new ConfigurationValidationFinding(
                                "L4_CFG_SDK_NOT_ROOTED", nodeId, ConfigurationDomain.AndroidSdk, ConfigurationValidationStatus.Invalid,
                                $"Configured SDK path '{sdkPath}' must be an absolute rooted path."));
                        }
                        else if (!Directory.Exists(sdkPath))
                        {
                            nodeFindings.Add(new ConfigurationValidationFinding(
                                "L4_CFG_SDK_MISSING_DIR", nodeId, ConfigurationDomain.AndroidSdk, ConfigurationValidationStatus.Invalid,
                                $"Configured SDK path '{sdkPath}' does not exist on disk."));
                        }
                    }
                    else if (ctx.SdkCapabilities is not null && ctx.SdkCapabilities.SdkState != CapabilityState.Available)
                    {
                        nodeFindings.Add(new ConfigurationValidationFinding(
                            "L4_CFG_SDK_UNAVAILABLE", nodeId, ConfigurationDomain.AndroidSdk, ConfigurationValidationStatus.Unknown,
                            "No Android SDK path configured and auto-discovery reported Unavailable."));
                    }
                    break;
                }

                case ConfigurationNodeId.SystemImageReference:
                {
                    if (ctx.SystemImageReport is not null)
                    {
                        if (ctx.SystemImageReport.OverallStaticStatus is SystemImageCompatibilityStatus.Incompatible or SystemImageCompatibilityStatus.Unsupported)
                        {
                            nodeFindings.Add(new ConfigurationValidationFinding(
                                "L4_CFG_SYSIMG_INCOMPATIBLE", nodeId, ConfigurationDomain.SystemImageMetadata, ConfigurationValidationStatus.Invalid,
                                $"Selected system image failed L4-002 compatibility ({ctx.SystemImageReport.OverallStaticStatus})."));
                        }
                        else if (ctx.SystemImageReport.ImageProvenance == ImageProvenanceStatus.ModifiedOrUnknownProvenance)
                        {
                            nodeFindings.Add(new ConfigurationValidationFinding(
                                "L4_CFG_SYSIMG_PROVENANCE", nodeId, ConfigurationDomain.SystemImageMetadata, ConfigurationValidationStatus.Conflicting,
                                "Selected system image has ModifiedOrUnknownProvenance and is excluded from clean QA baseline."));
                        }
                    }
                    else if (!map.ContainsKey("sysimg.path"))
                    {
                        return (new ConfigurationNodeEvaluation(nodeId, ConfigurationValidationStatus.NotTested, deps, false,
                            "No target system image supplied for static cross-check (NotTested)."), nodeFindings.AsReadOnly());
                    }
                    break;
                }

                case ConfigurationNodeId.ApiCompatibility:
                {
                    int minApi = map.TryGetValue("guest.min_api", out var m) && ConfigurationSchemaValidator.TryConvertInt(m.TypedValue, out int ma) ? ma : 24;
                    int? imgApi = ctx.SystemImageReport?.OsMetadata.SdkApiLevel;
                    if (!imgApi.HasValue && map.TryGetValue("sysimg.api_level", out var sa) && ConfigurationSchemaValidator.TryConvertInt(sa.TypedValue, out int parsedApi))
                        imgApi = parsedApi;

                    if (imgApi.HasValue && imgApi.Value < minApi)
                    {
                        nodeFindings.Add(new ConfigurationValidationFinding(
                            "L4_CFG_API_BELOW_MIN", nodeId, ConfigurationDomain.SystemImageMetadata, ConfigurationValidationStatus.Unsupported,
                            $"System image API ({imgApi}) is below configured minimum guest API ({minApi})."));
                    }
                    break;
                }

                case ConfigurationNodeId.CpuBudget:
                {
                    if (ctx.HostSnapshot?.Hardware is not null &&
                        map.TryGetValue("guest.vcpu", out var vcpuVal) && ConfigurationSchemaValidator.TryConvertInt(vcpuVal.TypedValue, out int vcpu) &&
                        map.TryGetValue("host.reserved_cores", out var resVal) && ConfigurationSchemaValidator.TryConvertInt(resVal.TypedValue, out int resCores))
                    {
                        int logical = ctx.HostSnapshot.Hardware.CpuInfo.LogicalCores;
                        int availableForGuest = Math.Max(1, logical - resCores);
                        if (vcpu > availableForGuest && logical > 0)
                        {
                            nodeFindings.Add(new ConfigurationValidationFinding(
                                "L4_CFG_CPU_OVERCOMMIT", nodeId, ConfigurationDomain.HostResourcePolicy, ConfigurationValidationStatus.Conflicting,
                                $"Configured guest vCPU ({vcpu}) exceeds available logical cores after host reserve ({availableForGuest} of {logical})."));
                        }
                    }
                    break;
                }

                case ConfigurationNodeId.RamBudget:
                {
                    var adm = ctx.HostSnapshot?.LastResourceAdmission;
                    if (adm is not null && adm.Admission == AdmissionDecision.Rejected)
                    {
                        nodeFindings.Add(new ConfigurationValidationFinding(
                            "L4_CFG_RAM_RUNTIME_BLOCKED", nodeId, ConfigurationDomain.RuntimeObservation, ConfigurationValidationStatus.RuntimeBlocked,
                            $"Live host RAM admission rejected: {adm.DecisionReason}"));
                    }
                    break;
                }

                case ConfigurationNodeId.StorageQuota:
                {
                    var stor = ctx.HostSnapshot?.LastStorageAdmission;
                    if (stor is not null && stor.Decision != StorageAdmissionDecision.Approved)
                    {
                        nodeFindings.Add(new ConfigurationValidationFinding(
                            "L4_CFG_STORAGE_BLOCKED", nodeId, ConfigurationDomain.RuntimeObservation, ConfigurationValidationStatus.RuntimeBlocked,
                            $"Storage admission rejected: {stor.Reason}"));
                    }
                    break;
                }

                case ConfigurationNodeId.GraphicsBackend:
                {
                    string? backend = map.TryGetValue("graphics.backend", out var bVal) ? bVal.TypedValue as string : null;
                    bool allowSw = map.TryGetValue("graphics.allow_software_fallback", out var swVal) &&
                                   ConfigurationSchemaValidator.TryConvertBool(swVal.TypedValue, out bool swBool) && swBool;
                    if (string.Equals(backend, "swiftshader_indirect", StringComparison.OrdinalIgnoreCase) && !allowSw)
                    {
                        nodeFindings.Add(new ConfigurationValidationFinding(
                            "L4_CFG_GFX_SW_CONFLICT", nodeId, ConfigurationDomain.HostResourcePolicy, ConfigurationValidationStatus.Conflicting,
                            "graphics.backend='swiftshader_indirect' conflicts with graphics.allow_software_fallback=false."));
                    }
                    break;
                }

                case ConfigurationNodeId.LifecycleTimeouts:
                {
                    if (map.TryGetValue("lifecycle.startup_timeout_ms", out var st) && ConfigurationSchemaValidator.TryConvertInt(st.TypedValue, out int startMs) &&
                        map.TryGetValue("lifecycle.shutdown_timeout_ms", out var sh) && ConfigurationSchemaValidator.TryConvertInt(sh.TypedValue, out int shutMs) &&
                        shutMs >= startMs)
                    {
                        nodeFindings.Add(new ConfigurationValidationFinding(
                            "L4_CFG_TIMEOUT_ORDER", nodeId, ConfigurationDomain.HostResourcePolicy, ConfigurationValidationStatus.Conflicting,
                            $"Shutdown timeout ({shutMs} ms) must be strictly less than startup timeout ({startMs} ms)."));
                    }
                    break;
                }

                case ConfigurationNodeId.QaAndDevToolPolicy:
                {
                    if (map.TryGetValue("qa.authorized_prefix", out var px) && px.TypedValue is string prefix &&
                        !string.Equals(prefix, AndroidBuildToolchainService.AuthorizedFixturePackagePrefix, StringComparison.Ordinal))
                    {
                        nodeFindings.Add(new ConfigurationValidationFinding(
                            "L4_CFG_QA_NAMESPACE_MISMATCH", nodeId, ConfigurationDomain.QaFixtureAndTool, ConfigurationValidationStatus.Invalid,
                            $"Authorized QA fixture namespace '{prefix}' deviates from canonical '{AndroidBuildToolchainService.AuthorizedFixturePackagePrefix}'."));
                    }
                    break;
                }
            }

            var status = AggregateStatuses(nodeFindings);
            string summary = nodeFindings.Count == 0
                ? $"Node '{nodeId}' statically consistent."
                : nodeFindings[0].Message;

            return (new ConfigurationNodeEvaluation(nodeId, status, deps, false, summary), nodeFindings.AsReadOnly());
        }

        public static ConfigurationValidationStatus AggregateStaticStatus(IEnumerable<ConfigurationNodeEvaluation> nodes)
        {
            var worst = ConfigurationValidationStatus.Valid;
            foreach (var n in nodes)
            {
                // Keep RuntimeBlocked separated on RuntimeVerificationStatus; static checks track static failures
                if (n.Status is ConfigurationValidationStatus.RuntimeBlocked or ConfigurationValidationStatus.NotTested)
                    continue;
                worst = PickHigherSeverity(worst, n.Status);
            }
            return worst;
        }

        private static ConfigurationValidationStatus AggregateStatuses(List<ConfigurationValidationFinding> findings)
        {
            var worst = ConfigurationValidationStatus.Valid;
            for (int i = 0; i < findings.Count; i++)
                worst = PickHigherSeverity(worst, findings[i].Status);
            return worst;
        }

        private static ConfigurationValidationStatus PickHigherSeverity(ConfigurationValidationStatus a, ConfigurationValidationStatus b)
            => SeverityRank(b) > SeverityRank(a) ? b : a;

        private static int SeverityRank(ConfigurationValidationStatus s) => s switch
        {
            ConfigurationValidationStatus.Invalid => 6,
            ConfigurationValidationStatus.Unsupported => 5,
            ConfigurationValidationStatus.Conflicting => 4,
            ConfigurationValidationStatus.RuntimeBlocked => 3,
            ConfigurationValidationStatus.Unknown => 2,
            ConfigurationValidationStatus.NotTested => 1,
            _ => 0,
        };
    }
}

