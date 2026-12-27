using System;
using System.Collections.Generic;
using System.Globalization;
using AndroidSyncControl.Infrastructure.Host;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Configuration
{
    /// <summary>
    /// Pure deterministic schema validator: checks schema version compatibility, required keys,
    /// strict value types, and valid numeric/enum ranges across resolved configuration entries.
    /// Complexity: O(R) over fixed required/typed schema rules.
    /// </summary>
    public static class ConfigurationSchemaValidator
    {
        public const int MinSupportedSchemaVersion = 1;
        public const int MaxSupportedSchemaVersion = 1;

        private static readonly string[] RequiredKeys =
        {
            "schema.version",
            "guest.ram_mb",
            "guest.vcpu",
            "host.reserve_ram_mb",
            "storage.min_free_gb",
            "lifecycle.startup_timeout_ms",
            "diagnostics.ring_capacity",
        };

        private static readonly HashSet<string> SupportedGraphicsBackends = new(StringComparer.OrdinalIgnoreCase)
        {
            "host",
            "angle_indirect",
            "swiftshader_indirect",
            "auto",
        };

        public static IReadOnlyList<ConfigurationValidationFinding> ValidateSchema(
            EffectiveConfigurationSnapshot snapshot,
            HostInfrastructureConfig? canonicalHostConfig = null)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            var findings = new List<ConfigurationValidationFinding>();
            var map = snapshot.ResolvedSettings;

            // 1. Required fields check
            for (int i = 0; i < RequiredKeys.Length; i++)
            {
                string key = RequiredKeys[i];
                if (!map.TryGetValue(key, out var val) || val.TypedValue is null ||
                    (val.TypedValue is string s && string.IsNullOrWhiteSpace(s)))
                {
                    findings.Add(new ConfigurationValidationFinding(
                        "L4_CFG_REQUIRED_MISSING",
                        ConfigurationDependencyIndex.MapKeyToNode(key),
                        ConfigurationDomain.HostResourcePolicy,
                        ConfigurationValidationStatus.Invalid,
                        $"Required configuration key '{key}' is missing or empty.",
                        $"Populate '{key}' in HostInfrastructureConfig."));
                }
            }

            // 2. Schema version compatibility check
            if (map.TryGetValue("schema.version", out var svEntry) && svEntry.TypedValue is not null)
            {
                if (!TryConvertInt(svEntry.TypedValue, out int sv))
                {
                    findings.Add(new ConfigurationValidationFinding(
                        "L4_CFG_TYPE_INVALID",
                        ConfigurationNodeId.SchemaVersion,
                        ConfigurationDomain.HostResourcePolicy,
                        ConfigurationValidationStatus.Invalid,
                        $"Configuration key 'schema.version' has invalid integer type ('{svEntry.TypedValue}')."));
                }
                else if (sv < MinSupportedSchemaVersion || sv > MaxSupportedSchemaVersion)
                {
                    findings.Add(new ConfigurationValidationFinding(
                        "L4_CFG_SCHEMA_UNSUPPORTED",
                        ConfigurationNodeId.SchemaVersion,
                        ConfigurationDomain.HostResourcePolicy,
                        ConfigurationValidationStatus.Unsupported,
                        $"SchemaVersion {sv} is unsupported (supported range: [{MinSupportedSchemaVersion}..{MaxSupportedSchemaVersion}]).",
                        "Migrate configuration to SchemaVersion 1 before applying."));
                }
            }

            // 3. Strict type + range checks on operational numeric settings
            ValidateIntRange(map, "guest.ram_mb", 512, 32_768, ConfigurationNodeId.RamBudget, findings);
            ValidateIntRange(map, "host.reserve_ram_mb", 512, 65_536, ConfigurationNodeId.RamBudget, findings);
            ValidateIntRange(map, "guest.vcpu", 1, 32, ConfigurationNodeId.CpuBudget, findings);
            ValidateIntRange(map, "host.reserved_cores", 1, 32, ConfigurationNodeId.CpuBudget, findings);
            ValidateIntRange(map, "storage.min_free_gb", 1, 4096, ConfigurationNodeId.StorageQuota, findings);
            ValidateIntRange(map, "lifecycle.startup_timeout_ms", 5_000, 600_000, ConfigurationNodeId.LifecycleTimeouts, findings);
            ValidateIntRange(map, "lifecycle.shutdown_timeout_ms", 1_000, 120_000, ConfigurationNodeId.LifecycleTimeouts, findings);
            ValidateIntRange(map, "diagnostics.ring_capacity", 4, 8192, ConfigurationNodeId.DiagnosticsPolicy, findings);
            ValidateIntRange(map, "guest.min_api", 21, 36, ConfigurationNodeId.ApiCompatibility, findings);

            // 4. Graphics backend enum check
            if (map.TryGetValue("graphics.backend", out var gfxEntry) && gfxEntry.TypedValue is not null)
            {
                string? b = gfxEntry.TypedValue as string;
                if (string.IsNullOrWhiteSpace(b) || !SupportedGraphicsBackends.Contains(b))
                {
                    findings.Add(new ConfigurationValidationFinding(
                        "L4_CFG_GRAPHICS_INVALID",
                        ConfigurationNodeId.GraphicsBackend,
                        ConfigurationDomain.HostResourcePolicy,
                        ConfigurationValidationStatus.Unsupported,
                        $"Unsupported graphics backend '{gfxEntry.TypedValue}'. Supported: host, angle_indirect, swiftshader_indirect, auto."));
                }
            }

            // 5. Boolean type checks
            ValidateBoolType(map, "graphics.allow_software_fallback", ConfigurationNodeId.GraphicsBackend, findings);
            ValidateBoolType(map, "snapshot.verify_checksum", ConfigurationNodeId.SnapshotCompatibility, findings);

            // 6. Delegate canonical HostInfrastructureConfig.Validate() when supplied (SSOT)
            if (canonicalHostConfig is not null)
            {
                try
                {
                    canonicalHostConfig.Validate();
                }
                catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
                {
                    findings.Add(new ConfigurationValidationFinding(
                        "L4_CFG_POLICY_INVALID",
                        ConfigurationNodeId.SchemaVersion,
                        ConfigurationDomain.HostResourcePolicy,
                        ConfigurationValidationStatus.Invalid,
                        $"Canonical HostInfrastructureConfig validation failed: {ex.Message}"));
                }
            }

            return findings.AsReadOnly();
        }

        private static void ValidateIntRange(
            IReadOnlyDictionary<string, ResolvedConfigurationValue> map,
            string key,
            int min,
            int max,
            ConfigurationNodeId node,
            List<ConfigurationValidationFinding> findings)
        {
            if (!map.TryGetValue(key, out var entry) || entry.TypedValue is null) return;
            if (!TryConvertInt(entry.TypedValue, out int val))
            {
                findings.Add(new ConfigurationValidationFinding(
                    "L4_CFG_TYPE_INVALID", node, entry.OwnerDomain, ConfigurationValidationStatus.Invalid,
                    $"Configuration key '{key}' expects integer value, got '{entry.TypedValue}' ({entry.TypedValue.GetType().Name})."));
                return;
            }
            if (val < min || val > max)
            {
                findings.Add(new ConfigurationValidationFinding(
                    "L4_CFG_RANGE_INVALID", node, entry.OwnerDomain, ConfigurationValidationStatus.Invalid,
                    $"Configuration key '{key}' value {val} is out of valid range [{min}..{max}]."));
            }
        }

        private static void ValidateBoolType(
            IReadOnlyDictionary<string, ResolvedConfigurationValue> map,
            string key,
            ConfigurationNodeId node,
            List<ConfigurationValidationFinding> findings)
        {
            if (!map.TryGetValue(key, out var entry) || entry.TypedValue is null) return;
            if (entry.TypedValue is bool) return;
            if (entry.TypedValue is string s && bool.TryParse(s, out _)) return;

            findings.Add(new ConfigurationValidationFinding(
                "L4_CFG_TYPE_INVALID", node, entry.OwnerDomain, ConfigurationValidationStatus.Invalid,
                $"Configuration key '{key}' expects boolean value, got '{entry.TypedValue}'."));
        }

        internal static bool TryConvertInt(object? raw, out int value)
        {
            switch (raw)
            {
                case int i: value = i; return true;
                case long l when l is >= int.MinValue and <= int.MaxValue: value = (int)l; return true;
                case short s: value = s; return true;
                case byte b: value = b; return true;
                case string str when int.TryParse(str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed):
                    value = parsed; return true;
                default:
                    value = 0; return false;
            }
        }

        internal static bool TryConvertBool(object? raw, out bool value)
        {
            if (raw is bool b) { value = b; return true; }
            if (raw is string s && bool.TryParse(s.Trim(), out bool p)) { value = p; return true; }
            value = false;
            return false;
        }
    }
}

