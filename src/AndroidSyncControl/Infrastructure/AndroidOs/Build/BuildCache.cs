using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AndroidSyncControl.Infrastructure.Host.Storage;

namespace AndroidSyncControl.Infrastructure.AndroidOs
{
    /// <summary>
    /// Content-addressed build cache &amp; deterministic output integrity manager.
    /// Covers sources, resources, manifest, AIDL, compiler options, toolchain versions,
    /// platform android.jar size, and public signing alias (never stores private keys/passwords).
    /// </summary>
    internal static class BuildCache
    {
        public const string CacheManifestFileName = "build-cache.manifest.json";
        public const string QaKeystoreAlias = "androidsynccontrol_qa_dev";

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
        };

        public static string ComputeContentAddressedHash(string rootDir, IReadOnlyList<string> sortedInputPaths)
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (string path in sortedInputPaths)
            {
                string rel = Path.GetRelativePath(rootDir, path).Replace('\\', '/');
                string fileSha = SnapshotIntegrityManager.ComputeFileSha256(path);
                long size = new FileInfo(path).Length;
                byte[] line = Encoding.UTF8.GetBytes($"{rel}|{size}|{fileSha}\n");
                hasher.AppendData(line);
            }
            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        public static string BuildHardenedToolchainSignature(
            AndroidBuildToolchainInventory tc,
            string packageName,
            int jvmHeapMb,
            int minSdk)
        {
            long platformJarLen = !string.IsNullOrWhiteSpace(tc.AndroidPlatformJar.ExecutablePath) &&
                                  File.Exists(tc.AndroidPlatformJar.ExecutablePath)
                ? new FileInfo(tc.AndroidPlatformJar.ExecutablePath).Length
                : 0;

            return $"pkg={packageName}|javac={tc.JdkJavac.Version ?? "?"}|src=11|tgt=11|minSdk={minSdk}|api={tc.SelectedPlatformApi ?? "?"}({platformJarLen}B)|bt={tc.SelectedBuildToolsVersion ?? "none"}|xmx={jvmHeapMb}|sign={QaKeystoreAlias}:v1v2";
        }

        public static bool TryValidateIncrementalCache(
            string manifestPath,
            string fixtureOutDir,
            string currentInputHash,
            string currentToolchainSig,
            out BuildCacheManifest? manifest,
            out bool staleDetected)
        {
            manifest = null;
            staleDetected = false;
            if (!File.Exists(manifestPath))
                return false;

            try
            {
                var loaded = JsonSerializer.Deserialize<BuildCacheManifest>(File.ReadAllText(manifestPath), JsonOpts);
                if (loaded is null || loaded.Outputs is null || loaded.Outputs.Count == 0)
                {
                    staleDetected = true;
                    return false;
                }

                if (!string.Equals(loaded.InputContentHash, currentInputHash, StringComparison.Ordinal) ||
                    !string.Equals(loaded.ToolchainSignature, currentToolchainSig, StringComparison.Ordinal))
                {
                    staleDetected = true;
                    return false;
                }

                foreach (var o in loaded.Outputs)
                {
                    string fullOut = Path.Combine(fixtureOutDir, o.RelativePath);
                    if (!File.Exists(fullOut) || new FileInfo(fullOut).Length != o.SizeBytes)
                    {
                        staleDetected = true;
                        return false;
                    }
                    string actualSha = SnapshotIntegrityManager.ComputeFileSha256(fullOut);
                    if (!string.Equals(actualSha, o.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        staleDetected = true;
                        return false;
                    }
                }

                manifest = loaded;
                return true;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                staleDetected = true;
                return false;
            }
        }

        public static void WriteManifestAtomic(string manifestPath, BuildCacheManifest manifest)
        {
            SnapshotIntegrityManager.WriteAllTextAtomic(manifestPath, JsonSerializer.Serialize(manifest, JsonOpts));
        }

        public static long CleanupDirectory(string outputWorkDir)
        {
            if (string.IsNullOrWhiteSpace(outputWorkDir) || !Directory.Exists(outputWorkDir))
                return 0;

            long freed = 0;
            foreach (string f in Directory.EnumerateFiles(outputWorkDir, "*", SearchOption.AllDirectories))
            {
                try { freed += new FileInfo(f).Length; } catch (IOException) { }
            }
            Directory.Delete(outputWorkDir, recursive: true);
            return freed;
        }
    }
}

