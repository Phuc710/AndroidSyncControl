using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AndroidSyncControl.Infrastructure.AndroidOs.SystemImage
{
    /// <summary>
    /// Canonical read-only parser for Android key=value property files (build.prop, advancedFeatures.ini).
    /// Enforces a strict 64 KB bounded read ceiling to stay low-memory safe and is shared across L3 &amp; L4
    /// (Single Source of Truth — eliminates duplicate property parsers).
    /// </summary>
    public static class AndroidBuildPropParser
    {
        public const int MaxBoundedReadBytes = 64 * 1024;

        private static readonly string[] TrackedPropertyKeys =
        {
            "ro.build.version.sdk",
            "ro.system.build.version.sdk",
            "ro.build.version.release",
            "ro.build.version.security_patch",
            "ro.build.version.min_supported_target_sdk",
            "ro.build.id",
            "ro.build.type",
            "ro.build.tags",
            "ro.build.flavor",
            "ro.system.build.fingerprint",
            "ro.build.fingerprint",
            "ro.product.cpu.abi",
            "ro.system.product.cpu.abilist",
            "ro.product.cpu.abilist",
            "ro.dalvik.vm.native.bridge",
            "ro.treble.enabled",
            "ro.vndk.version",
            "ro.board.api_level",
            "ro.secure",
            "ro.debuggable",
        };

        /// <summary>
        /// Parses standard Android key=value lines, ignoring blank lines and '#' comments.
        /// Reused by both L3 KernelSecurityVerificationEngine and L4 SystemImageCompatibilityService.
        /// </summary>
        public static Dictionary<string, string> ParseKeyValueLines(IEnumerable<string> lines)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (lines is null) return map;

            foreach (string raw in lines)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();
                if (key.Length > 0)
                    map[key] = val;
            }
            return map;
        }

        public static (Dictionary<string, string> Properties, bool Exists, bool Truncated) ReadBoundedPropertiesFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false, false);

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
                bool truncated = fs.Length > MaxBoundedReadBytes;
                int toRead = (int)Math.Min(fs.Length, MaxBoundedReadBytes);
                byte[] buffer = new byte[toRead];
                int offset = 0;
                while (offset < toRead)
                {
                    int n = fs.Read(buffer, offset, toRead - offset);
                    if (n <= 0) break;
                    offset += n;
                }

                string text = Encoding.UTF8.GetString(buffer, 0, offset);
                var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                return (ParseKeyValueLines(lines), true, truncated);
            }
            catch (IOException)
            {
                return (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false, false);
            }
            catch (UnauthorizedAccessException)
            {
                return (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false, false);
            }
        }

        public static AndroidOsBuildMetadata ParseSystemImageMetadata(string systemImageDir)
        {
            string buildPropPath = Path.Combine(systemImageDir, "build.prop");
            var (props, exists, truncated) = ReadBoundedPropertiesFile(buildPropPath);

            string advPath = Path.Combine(systemImageDir, "advancedFeatures.ini");
            var (advProps, advExists, _) = ReadBoundedPropertiesFile(advPath);

            bool? dynamicPartition = null;
            if (advExists && advProps.TryGetValue("DynamicPartition", out string? dpVal))
            {
                dynamicPartition = string.Equals(dpVal, "on", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(dpVal, "true", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(dpVal, "1", StringComparison.Ordinal);
            }

            if (!exists)
            {
                return new AndroidOsBuildMetadata(
                    BuildPropExists: false,
                    BuildPropTruncated: false,
                    SdkApiLevel: null,
                    SystemSdkApiLevel: null,
                    ReleaseVersion: null,
                    SecurityPatch: null,
                    BuildId: null,
                    BuildType: null,
                    BuildTags: null,
                    BuildFlavor: null,
                    Fingerprint: null,
                    PrimaryAbi: null,
                    SupportedAbis: Array.Empty<string>(),
                    NativeBridgeLibrary: null,
                    TrebleEnabled: null,
                    VndkVersion: null,
                    BoardApiLevel: null,
                    MinSupportedTargetSdk: null,
                    RoSecure: null,
                    RoDebuggable: null,
                    DynamicPartitionEnabled: dynamicPartition,
                    SelectedProperties: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            }

            static string? Get(Dictionary<string, string> m, string key)
                => m.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : null;

            static int? GetInt(Dictionary<string, string> m, string key)
                => m.TryGetValue(key, out string? v) && int.TryParse(v, out int n) ? n : null;

            static bool? GetBool(Dictionary<string, string> m, string key)
            {
                if (!m.TryGetValue(key, out string? v) || string.IsNullOrWhiteSpace(v)) return null;
                if (string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || v == "1") return true;
                if (string.Equals(v, "false", StringComparison.OrdinalIgnoreCase) || v == "0") return false;
                return null;
            }

            string? abiListRaw = Get(props, "ro.system.product.cpu.abilist") ?? Get(props, "ro.product.cpu.abilist");
            var supportedAbis = string.IsNullOrWhiteSpace(abiListRaw)
                ? Array.Empty<string>()
                : abiListRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            string? primaryAbi = Get(props, "ro.product.cpu.abi") ?? (supportedAbis.Length > 0 ? supportedAbis[0] : null);
            string? nativeBridge = Get(props, "ro.dalvik.vm.native.bridge");
            if (string.Equals(nativeBridge, "0", StringComparison.Ordinal))
                nativeBridge = null;

            var selected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string k in TrackedPropertyKeys)
            {
                if (props.TryGetValue(k, out string? v))
                    selected[k] = v;
            }

            return new AndroidOsBuildMetadata(
                BuildPropExists: true,
                BuildPropTruncated: truncated,
                SdkApiLevel: GetInt(props, "ro.build.version.sdk") ?? GetInt(props, "ro.system.build.version.sdk"),
                SystemSdkApiLevel: GetInt(props, "ro.system.build.version.sdk"),
                ReleaseVersion: Get(props, "ro.build.version.release") ?? Get(props, "ro.system.build.version.release"),
                SecurityPatch: Get(props, "ro.build.version.security_patch"),
                BuildId: Get(props, "ro.build.id") ?? Get(props, "ro.system.build.id"),
                BuildType: Get(props, "ro.build.type") ?? Get(props, "ro.system.build.type"),
                BuildTags: Get(props, "ro.build.tags") ?? Get(props, "ro.system.build.tags"),
                BuildFlavor: Get(props, "ro.build.flavor"),
                Fingerprint: Get(props, "ro.system.build.fingerprint") ?? Get(props, "ro.build.fingerprint"),
                PrimaryAbi: primaryAbi,
                SupportedAbis: supportedAbis,
                NativeBridgeLibrary: nativeBridge,
                TrebleEnabled: GetBool(props, "ro.treble.enabled"),
                VndkVersion: Get(props, "ro.vndk.version"),
                BoardApiLevel: GetInt(props, "ro.board.api_level"),
                MinSupportedTargetSdk: GetInt(props, "ro.build.version.min_supported_target_sdk"),
                RoSecure: Get(props, "ro.secure"),
                RoDebuggable: Get(props, "ro.debuggable"),
                DynamicPartitionEnabled: dynamicPartition,
                SelectedProperties: selected);
        }
    }
}

