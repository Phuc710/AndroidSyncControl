using System;
using System.Collections.Generic;
using AndroidSyncControl.DataClass;
using AndroidSyncControl.Infrastructure.Host;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Configuration
{
    /// <summary>
    /// Deterministic single-pass configuration precedence resolver.
    /// Precedence: ExplicitOverride (3) > PersistedStore (2) > EnvironmentVariable (1) > Default (0).
    /// Preserves source provenance and flags conflicting authoritative sources without silently discarding them.
    /// Complexity: O(N) single pass with zero LINQ hot-path allocations.
    /// </summary>
    public static class EffectiveConfigurationResolver
    {
        private sealed class CandidateSlot
        {
            public ConfigurationSettingInput Winner;
            public List<string>? Conflicts;
        }

        public static List<ConfigurationSettingInput> BuildCanonicalInputs(
            HostInfrastructureConfig hostConfig,
            SettingData? appSettings = null,
            Func<string, string?>? envReader = null,
            IReadOnlyList<ConfigurationSettingInput>? explicitOverrides = null)
        {
            ArgumentNullException.ThrowIfNull(hostConfig);
            envReader ??= Environment.GetEnvironmentVariable;

            int capacity = 24 + (explicitOverrides?.Count ?? 0);
            var inputs = new List<ConfigurationSettingInput>(capacity)
            {
                // HostInfrastructureConfig canonical persisted store (SSOT)
                new("schema.version", hostConfig.SchemaVersion, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "HostInfrastructureConfig"),
                new("guest.ram_mb", hostConfig.ResourcePolicy.MinGuestRamMb, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ResourcePolicy"),
                new("host.reserve_ram_mb", hostConfig.ResourcePolicy.MinHostReserveMb, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ResourcePolicy"),
                new("guest.vcpu", hostConfig.ResourcePolicy.MinGuestVcpu, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ResourcePolicy"),
                new("host.reserved_cores", hostConfig.ResourcePolicy.MinHostReservedLogicalCores, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ResourcePolicy"),
                new("storage.min_free_gb", hostConfig.StoragePolicy.MinDiskReserveBytes / (1024L * 1024L * 1024L), ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "StoragePolicy"),
                new("snapshot.verify_checksum", true, ConfigurationSourceKind.Default, ConfigurationDomain.AvdOperational, "StoragePolicy"),
                new("graphics.backend", hostConfig.ResourcePolicy.PreferredDiscreteGpuBackend, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ResourcePolicy"),
                new("graphics.allow_software_fallback", hostConfig.VirtualizationPolicy.AllowSoftwareGraphicsFallback, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.AndroidSdk, "VirtualizationPolicy"),
                new("lifecycle.startup_timeout_ms", (long)hostConfig.ProcessPolicy.StartupTimeout.TotalMilliseconds, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ProcessPolicy"),
                new("lifecycle.shutdown_timeout_ms", (long)hostConfig.ProcessPolicy.ShutdownTimeout.TotalMilliseconds, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ProcessPolicy"),
                new("diagnostics.ring_capacity", hostConfig.ObservabilityPolicy.RingBufferCapacity, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ObservabilityPolicy"),
                new("diagnostics.idle_sampling_ms", (long)hostConfig.ObservabilityPolicy.IdleSamplingInterval.TotalMilliseconds, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.HostResourcePolicy, "ObservabilityPolicy"),
                new("qa.authorized_prefix", AndroidBuildToolchainService.AuthorizedFixturePackagePrefix, ConfigurationSourceKind.Default, ConfigurationDomain.QaFixtureAndTool, "AndroidBuildToolchainService"),
                new("tools.proxypin_scope", "AuthorizedQaAndDevOnly", ConfigurationSourceKind.Default, ConfigurationDomain.QaFixtureAndTool, "DevelopmentToolDiscovery"),
                new("guest.min_api", 24, ConfigurationSourceKind.Default, ConfigurationDomain.AvdOperational, "DefaultPolicy"),
            };

            // SDK path sources: Persisted VirtualizationPolicy vs Environment Variables
            if (!string.IsNullOrWhiteSpace(hostConfig.VirtualizationPolicy.ConfiguredSdkPath))
                inputs.Add(new("sdk.path", hostConfig.VirtualizationPolicy.ConfiguredSdkPath, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.AndroidSdk, "VirtualizationPolicy.ConfiguredSdkPath"));

            string? envSdk = envReader("ANDROID_HOME") ?? envReader("ANDROID_SDK_ROOT");
            if (!string.IsNullOrWhiteSpace(envSdk))
                inputs.Add(new("sdk.path", envSdk, ConfigurationSourceKind.EnvironmentVariable, ConfigurationDomain.AndroidSdk, "Env:ANDROID_HOME"));

            if (!string.IsNullOrWhiteSpace(hostConfig.VirtualizationPolicy.ConfiguredAvdHome))
                inputs.Add(new("sdk.avd_home", hostConfig.VirtualizationPolicy.ConfiguredAvdHome, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.AndroidSdk, "VirtualizationPolicy.ConfiguredAvdHome"));

            string? envAvd = envReader("ANDROID_AVD_HOME");
            if (!string.IsNullOrWhiteSpace(envAvd))
                inputs.Add(new("sdk.avd_home", envAvd, ConfigurationSourceKind.EnvironmentVariable, ConfigurationDomain.AndroidSdk, "Env:ANDROID_AVD_HOME"));

            if (appSettings is not null)
            {
                inputs.Add(new("app.gateway_base_port", appSettings.GatewayBasePort, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.Application, "SettingData"));
                inputs.Add(new("app.max_fps", appSettings.MaxFps, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.Application, "SettingData"));
                inputs.Add(new("app.use_gpu", appSettings.UseGpu, ConfigurationSourceKind.PersistedStore, ConfigurationDomain.Application, "SettingData"));
            }

            if (explicitOverrides is not null)
            {
                for (int i = 0; i < explicitOverrides.Count; i++)
                    inputs.Add(explicitOverrides[i]);
            }

            return inputs;
        }

        public static EffectiveConfigurationSnapshot Resolve(
            long generation,
            IReadOnlyList<ConfigurationSettingInput> inputs)
        {
            ArgumentNullException.ThrowIfNull(inputs);
            var slots = new Dictionary<string, CandidateSlot>(inputs.Count, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < inputs.Count; i++)
            {
                var item = inputs[i];
                if (string.IsNullOrWhiteSpace(item.Key)) continue;

                if (!slots.TryGetValue(item.Key, out var slot))
                {
                    slots[item.Key] = new CandidateSlot { Winner = item };
                    continue;
                }

                bool valuesDiffer = !AreValuesEquivalent(slot.Winner.RawValue, item.RawValue);

                // Flag conflict when two non-default sources disagree on the same setting key
                if (valuesDiffer &&
                    slot.Winner.Source != ConfigurationSourceKind.Default &&
                    item.Source != ConfigurationSourceKind.Default)
                {
                    slot.Conflicts ??= new List<string>(2)
                    {
                        $"{slot.Winner.Source}({slot.Winner.SourceLocation ?? "?"})={slot.Winner.RawValue}"
                    };
                    slot.Conflicts.Add($"{item.Source}({item.SourceLocation ?? "?"})={item.RawValue}");
                }

                // Deterministic precedence: higher ConfigurationSourceKind wins (ties keep first registered)
                if (item.Source > slot.Winner.Source)
                {
                    slot.Winner = item;
                }
            }

            var resolved = new Dictionary<string, ResolvedConfigurationValue>(slots.Count, StringComparer.OrdinalIgnoreCase);
            var conflictFindings = new List<ConfigurationValidationFinding>();
            int schemaVersion = 0;

            foreach (var kv in slots)
            {
                var w = kv.Value.Winner;
                bool hasConflict = kv.Value.Conflicts is not null && kv.Value.Conflicts.Count > 1;
                IReadOnlyList<string> conflictList = hasConflict
                    ? kv.Value.Conflicts!.AsReadOnly()
                    : Array.Empty<string>();

                string expectedType = w.RawValue?.GetType().Name ?? "Null";
                resolved[kv.Key] = new ResolvedConfigurationValue(
                    Key: kv.Key,
                    TypedValue: w.RawValue,
                    ExpectedTypeName: expectedType,
                    WinningSource: w.Source,
                    OwnerDomain: w.OwnerDomain,
                    HasConflict: hasConflict,
                    ConflictingSources: conflictList);

                if (string.Equals(kv.Key, "schema.version", StringComparison.OrdinalIgnoreCase) &&
                    ConfigurationSchemaValidator.TryConvertInt(w.RawValue, out int sv))
                {
                    schemaVersion = sv;
                }

                if (hasConflict)
                {
                    conflictFindings.Add(new ConfigurationValidationFinding(
                        RuleCode: "L4_CFG_SOURCE_CONFLICT",
                        Node: ConfigurationDependencyIndex.MapKeyToNode(kv.Key),
                        Domain: w.OwnerDomain,
                        Status: ConfigurationValidationStatus.Conflicting,
                        Message: $"Conflicting sources for '{kv.Key}': {string.Join(" vs ", conflictList)} (resolved winner={w.Source}).",
                        Remediation: "Align environment variables and persisted configuration to a single authoritative value."));
                }
            }

            return new EffectiveConfigurationSnapshot(
                Generation: generation,
                SchemaVersion: schemaVersion,
                ResolvedSettings: resolved,
                ResolutionConflicts: conflictFindings.AsReadOnly(),
                ResolvedAtUtc: DateTimeOffset.UtcNow);
        }

        private static bool AreValuesEquivalent(object? a, object? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null) return false;
            if (a is string sa && b is string sb)
                return string.Equals(sa.Trim(), sb.Trim(), StringComparison.OrdinalIgnoreCase);
            return string.Equals(Convert.ToString(a), Convert.ToString(b), StringComparison.OrdinalIgnoreCase);
        }
    }
}
