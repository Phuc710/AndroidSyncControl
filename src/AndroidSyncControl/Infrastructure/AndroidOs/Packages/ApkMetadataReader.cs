using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs.Packages
{
    /// <summary>
    /// Strictly read-only, streaming metadata reader for .apk, .xapk, and .apks archives.
    /// Reads ZIP central directory entries and bounded manifests without loading full APKs into RAM.
    /// Reuses official aapt2/apksigner via AndroidBuildToolchainService and L1 RunProcessAsync when available.
    /// Never modifies, patches, or re-signs any APK.
    /// </summary>
    public sealed class ApkMetadataReader
    {
        private const int MaxBoundedManifestBytes = 64 * 1024;
        private const int MaxCertBlockBytes = 256 * 1024;

        private static readonly Regex PkgRegex = new(@"package:\s*name='(?<pkg>[^']+)'(?:\s+versionCode='(?<vc>\d*)')?(?:\s+versionName='(?<vn>[^']*)')?", RegexOptions.Compiled);
        private static readonly Regex MinSdkRegex = new(@"sdkVersion:'(?<v>\d+)'", RegexOptions.Compiled);
        private static readonly Regex TargetSdkRegex = new(@"targetSdkVersion:'(?<v>\d+)'", RegexOptions.Compiled);
        private static readonly Regex NativeCodeRegex = new(@"native-code:(?<abis>[^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex CertSha256Regex = new(@"certificate SHA-256 digest:\s*(?<hex>[0-9a-fA-F]{64})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> _processRunner;

        public ApkMetadataReader(
            Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>>? processRunnerOverride = null)
        {
            _processRunner = processRunnerOverride ?? HypervisorCapabilityService.RunProcessAsync;
        }

        public async Task<ApkMetadataRecord> ReadAsync(
            string filePath,
            AndroidBuildToolchainInventory? toolchain,
            bool computeFileSha256,
            bool verifyWithApksigner,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            string fullPath = Path.GetFullPath(filePath);
            string fileName = Path.GetFileName(fullPath);

            if (!File.Exists(fullPath))
                return BuildFailedRecord(fullPath, fileName, 0, DateTimeOffset.MinValue, ApkArchiveFormat.Unknown, ApkIntegrityStatus.MissingFile, "APK file does not exist.");

            var fi = new FileInfo(fullPath);
            if (fi.Length == 0)
                return BuildFailedRecord(fullPath, fileName, 0, fi.LastWriteTimeUtc, ApkArchiveFormat.InvalidOrCorrupted, ApkIntegrityStatus.CorruptedArchive, "APK file is empty (0 bytes).");

            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            string? sha256 = computeFileSha256 ? await Task.Run(() => SnapshotIntegrityManager.ComputeFileSha256(fullPath), ct).ConfigureAwait(false) : null;

            try
            {
                using var archive = ZipFile.OpenRead(fullPath);
                if (archive.Entries.Count == 0)
                    return BuildFailedRecord(fullPath, fileName, fi.Length, fi.LastWriteTimeUtc, ApkArchiveFormat.InvalidOrCorrupted, ApkIntegrityStatus.CorruptedArchive, "Archive contains zero ZIP entries.", sha256);

                return ext switch
                {
                    ".xapk" => ReadXapkBundle(archive, fullPath, fileName, fi, sha256),
                    ".apks" => ReadApksSplitBundle(archive, fullPath, fileName, fi, sha256),
                    _ => await ReadSingleApkAsync(archive, fullPath, fileName, fi, toolchain, verifyWithApksigner, sha256, ct).ConfigureAwait(false),
                };
            }
            catch (InvalidDataException ex)
            {
                return BuildFailedRecord(fullPath, fileName, fi.Length, fi.LastWriteTimeUtc, ApkArchiveFormat.InvalidOrCorrupted, ApkIntegrityStatus.CorruptedArchive, $"Corrupted ZIP/APK container: {ex.Message}", sha256);
            }
            catch (IOException ex)
            {
                return BuildFailedRecord(fullPath, fileName, fi.Length, fi.LastWriteTimeUtc, ApkArchiveFormat.InvalidOrCorrupted, ApkIntegrityStatus.CorruptedArchive, $"I/O error opening archive: {ex.Message}", sha256);
            }
        }

        private async Task<ApkMetadataRecord> ReadSingleApkAsync(
            ZipArchive archive,
            string fullPath,
            string fileName,
            FileInfo fi,
            AndroidBuildToolchainInventory? toolchain,
            bool verifyWithApksigner,
            string? fileSha256,
            CancellationToken ct)
        {
            var warnings = new List<string>();
            var errors = new List<string>();

            bool hasManifest = archive.GetEntry("AndroidManifest.xml") is not null;
            if (!hasManifest)
                return BuildFailedRecord(fullPath, fileName, fi.Length, fi.LastWriteTimeUtc, ApkArchiveFormat.InvalidOrCorrupted, ApkIntegrityStatus.InvalidFormat, "ZIP archive missing AndroidManifest.xml (not a valid Android APK).", fileSha256);

            // Discover native ABIs directly from lib/<abi>/* central directory (0 file extraction!)
            var abis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ZipArchiveEntry? certEntry = null;
            bool hasSignatureFiles = false;
            foreach (var entry in archive.Entries)
            {
                string n = entry.FullName;
                if (n.StartsWith("lib/", StringComparison.OrdinalIgnoreCase))
                {
                    int nextSlash = n.IndexOf('/', 4);
                    if (nextSlash > 4)
                        abis.Add(n[4..nextSlash]);
                }
                else if (n.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase))
                {
                    if (n.EndsWith(".RSA", StringComparison.OrdinalIgnoreCase) ||
                        n.EndsWith(".DSA", StringComparison.OrdinalIgnoreCase) ||
                        n.EndsWith(".EC", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSignatureFiles = true;
                        certEntry ??= entry;
                    }
                    else if (n.EndsWith(".SF", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSignatureFiles = true;
                    }
                }
            }

            string? pkg = null, versionName = null;
            long? versionCode = null;
            int? minSdk = null, targetSdk = null;

            // Use official aapt2 dump badging when available for exact manifest metadata
            if (toolchain?.ResourceCompilerAapt2.State == CapabilityState.Available &&
                !string.IsNullOrWhiteSpace(toolchain.ResourceCompilerAapt2.ExecutablePath))
            {
                var res = await _processRunner(
                    toolchain.ResourceCompilerAapt2.ExecutablePath,
                    $"dump badging \"{fullPath}\"",
                    TimeSpan.FromSeconds(15),
                    ct).ConfigureAwait(false);

                if (res.Status == ProcessExecutionStatus.Success && res.ExitCode == 0)
                {
                    ParseAapt2Badging(res.Stdout, ref pkg, ref versionName, ref versionCode, ref minSdk, ref targetSdk, abis);
                }
                else
                {
                    warnings.Add($"aapt2 dump badging failed (exit={res.ExitCode}); fell back to ZIP central-directory inspection.");
                }
            }
            else
            {
                warnings.Add("aapt2 unavailable; manifest package/SDK attributes inferred as Unknown without external tool.");
            }

            // Signing certificate fingerprint (official apksigner if requested, else bounded META-INF inspection)
            var signing = await InspectSigningAsync(fullPath, certEntry, hasSignatureFiles, toolchain, verifyWithApksigner, ct).ConfigureAwait(false);
            var scope = ClassifyOwnership(pkg);

            return new ApkMetadataRecord(
                FilePath: fullPath,
                FileName: fileName,
                FileSizeBytes: fi.Length,
                LastWriteTimeUtc: fi.LastWriteTimeUtc,
                ArchiveFormat: ApkArchiveFormat.SingleApk,
                IntegrityStatus: ApkIntegrityStatus.ValidArchive,
                PackageName: pkg,
                VersionName: versionName,
                VersionCode: versionCode,
                MinSdkVersion: minSdk,
                TargetSdkVersion: targetSdk,
                SupportedAbis: abis.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly(),
                SplitEntries: Array.Empty<string>(),
                SplitStatus: ApkSplitDependencyStatus.Standalone,
                MissingSplitDependencies: Array.Empty<string>(),
                Signing: signing,
                FileSha256: fileSha256,
                OwnershipScope: scope,
                Warnings: warnings.AsReadOnly(),
                Errors: errors.AsReadOnly());
        }

        private static ApkMetadataRecord ReadXapkBundle(
            ZipArchive archive,
            string fullPath,
            string fileName,
            FileInfo fi,
            string? fileSha256)
        {
            var warnings = new List<string>();
            var errors = new List<string>();
            var splits = archive.Entries
                .Where(e => e.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.FullName)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var manifestEntry = archive.GetEntry("manifest.json");
            if (manifestEntry is null)
                return BuildFailedRecord(fullPath, fileName, fi.Length, fi.LastWriteTimeUtc, ApkArchiveFormat.XapkBundle, ApkIntegrityStatus.InvalidFormat, "XAPK archive missing manifest.json.", fileSha256);

            string? pkg = null, versionName = null;
            long? versionCode = null;
            int? minSdk = null, targetSdk = null;
            var missingSplits = new List<string>();
            var abis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                string json = ReadBoundedEntryText(manifestEntry, MaxBoundedManifestBytes);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                pkg = TryGetJsonString(root, "package_name");
                versionName = TryGetJsonString(root, "version_name");
                versionCode = TryGetJsonLong(root, "version_code");
                minSdk = TryGetJsonInt(root, "min_sdk_version");
                targetSdk = TryGetJsonInt(root, "target_sdk_version");

                if (root.TryGetProperty("split_apks", out var splitArr) && splitArr.ValueKind == JsonValueKind.Array)
                {
                    var presentSet = new HashSet<string>(splits, StringComparer.OrdinalIgnoreCase);
                    foreach (var item in splitArr.EnumerateArray())
                    {
                        string? splitFile = TryGetJsonString(item, "file");
                        if (!string.IsNullOrWhiteSpace(splitFile) && !presentSet.Contains(splitFile))
                            missingSplits.Add(splitFile);
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return BuildFailedRecord(fullPath, fileName, fi.Length, fi.LastWriteTimeUtc, ApkArchiveFormat.XapkBundle, ApkIntegrityStatus.CorruptedArchive, $"Invalid XAPK manifest.json: {ex.Message}", fileSha256);
            }

            ExtractAbisFromSplitNames(splits, abis);
            bool hasBase = splits.Any(IsBaseApkEntry);
            var splitStatus = !hasBase
                ? ApkSplitDependencyStatus.MissingBaseApk
                : missingSplits.Count > 0
                    ? ApkSplitDependencyStatus.MissingDeclaredSplit
                    : ApkSplitDependencyStatus.CompleteSplitSet;

            if (!hasBase) errors.Add("XAPK bundle missing base APK entry.");
            if (missingSplits.Count > 0) errors.Add($"XAPK bundle missing {missingSplits.Count} declared split(s): {string.Join(", ", missingSplits)}.");
            warnings.Add("Bundle signing certificate resides inside inner split APKs; full inner signing verification deferred in metadata-first mode.");

            return new ApkMetadataRecord(
                fullPath, fileName, fi.Length, fi.LastWriteTimeUtc,
                ApkArchiveFormat.XapkBundle, ApkIntegrityStatus.ValidArchive,
                pkg, versionName, versionCode, minSdk, targetSdk,
                abis.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly(),
                splits.AsReadOnly(), splitStatus, missingSplits.AsReadOnly(),
                new ApkSigningSummary(false, false, null, "InnerSplitBundle", "Deferred in read-only bundle metadata scan."),
                fileSha256, ClassifyOwnership(pkg), warnings.AsReadOnly(), errors.AsReadOnly());
        }

        private static ApkMetadataRecord ReadApksSplitBundle(
            ZipArchive archive,
            string fullPath,
            string fileName,
            FileInfo fi,
            string? fileSha256)
        {
            var warnings = new List<string>();
            var errors = new List<string>();
            var splits = archive.Entries
                .Where(e => e.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.FullName)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (splits.Count == 0)
                return BuildFailedRecord(fullPath, fileName, fi.Length, fi.LastWriteTimeUtc, ApkArchiveFormat.ApksSplitBundle, ApkIntegrityStatus.InvalidFormat, "APKS bundle contains zero .apk split entries.", fileSha256);

            var abis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExtractAbisFromSplitNames(splits, abis);

            // Detect base APK (base.apk, base-*.apk, or <package.name>.apk)
            string? pkg = null;
            string? baseEntry = splits.FirstOrDefault(IsBaseApkEntry);
            if (baseEntry is null)
            {
                baseEntry = splits.FirstOrDefault(s => !s.StartsWith("split_", StringComparison.OrdinalIgnoreCase) &&
                                                       !s.StartsWith("config.", StringComparison.OrdinalIgnoreCase));
                if (baseEntry is not null && baseEntry.Count(c => c == '.') >= 2)
                    pkg = Path.GetFileNameWithoutExtension(baseEntry);
            }

            bool hasBase = baseEntry is not null;
            var splitStatus = hasBase ? ApkSplitDependencyStatus.CompleteSplitSet : ApkSplitDependencyStatus.MissingBaseApk;
            if (!hasBase) errors.Add("APKS split bundle missing base APK entry.");
            if (pkg is null) warnings.Add("APKS bundle lacks manifest.json; package/SDK metadata requires inner base APK extraction.");

            return new ApkMetadataRecord(
                fullPath, fileName, fi.Length, fi.LastWriteTimeUtc,
                ApkArchiveFormat.ApksSplitBundle, ApkIntegrityStatus.ValidArchive,
                pkg, null, null, null, null,
                abis.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly(),
                splits.AsReadOnly(), splitStatus, Array.Empty<string>(),
                new ApkSigningSummary(false, false, null, "InnerSplitBundle", "Deferred in read-only bundle metadata scan."),
                fileSha256, ClassifyOwnership(pkg), warnings.AsReadOnly(), errors.AsReadOnly());
        }

        private async Task<ApkSigningSummary> InspectSigningAsync(
            string fullPath,
            ZipArchiveEntry? certEntry,
            bool hasSignatureFiles,
            AndroidBuildToolchainInventory? toolchain,
            bool verifyWithApksigner,
            CancellationToken ct)
        {
            if (verifyWithApksigner &&
                toolchain?.ApkSigner.State == CapabilityState.Available &&
                !string.IsNullOrWhiteSpace(toolchain.ApkSigner.ExecutablePath))
            {
                string target = toolchain.ApkSigner.ExecutablePath;
                string exe = target.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(toolchain.JdkJava?.ExecutablePath)
                    ? toolchain.JdkJava.ExecutablePath
                    : target;
                string args = ReferenceEquals(exe, target)
                    ? $"verify --print-certs \"{fullPath}\""
                    : $"-Xmx256m -jar \"{target}\" verify --print-certs \"{fullPath}\"";

                var ver = await _processRunner(exe, args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                if (ver.Status == ProcessExecutionStatus.Success && ver.ExitCode == 0)
                {
                    var m = CertSha256Regex.Match(ver.Stdout);
                    string? sha = m.Success ? m.Groups["hex"].Value.ToLowerInvariant() : null;
                    return new ApkSigningSummary(true, true, sha, "ApkSignerVerified", null);
                }
                return new ApkSigningSummary(hasSignatureFiles, false, null, "ApkSignerFailed", $"apksigner verify failed (exit={ver.ExitCode}).");
            }

            if (certEntry is not null && certEntry.Length is > 0 and <= MaxCertBlockBytes)
            {
                string? certSha = TryExtractCertSha256FromEntry(certEntry);
                return new ApkSigningSummary(true, false, certSha, "V1MetaInfCert", certSha is not null ? null : "Signature block present; certificate fingerprint requires apksigner.");
            }

            return new ApkSigningSummary(hasSignatureFiles, false, null, hasSignatureFiles ? "SignatureFilesPresent" : "UnsignedOrV2Only",
                hasSignatureFiles ? null : "No META-INF v1 signature files (APK may use v2/v3-only signing or be unsigned).");
        }

        private static string? TryExtractCertSha256FromEntry(ZipArchiveEntry entry)
        {
            try
            {
                using var ms = new MemoryStream((int)entry.Length);
                using var s = entry.Open();
                s.CopyTo(ms);
                byte[] raw = ms.ToArray();
                using var cert = new X509Certificate2(raw);
                return Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256)).ToLowerInvariant();
            }
            catch
            {
                return null;
            }
        }

        private static void ParseAapt2Badging(
            string output,
            ref string? pkg, ref string? versionName, ref long? versionCode,
            ref int? minSdk, ref int? targetSdk, HashSet<string> abis)
        {
            var pm = PkgRegex.Match(output);
            if (pm.Success)
            {
                pkg = pm.Groups["pkg"].Value;
                if (long.TryParse(pm.Groups["vc"].Value, out long vc)) versionCode = vc;
                if (!string.IsNullOrWhiteSpace(pm.Groups["vn"].Value)) versionName = pm.Groups["vn"].Value;
            }
            var mm = MinSdkRegex.Match(output);
            if (mm.Success && int.TryParse(mm.Groups["v"].Value, out int ms)) minSdk = ms;
            var tm = TargetSdkRegex.Match(output);
            if (tm.Success && int.TryParse(tm.Groups["v"].Value, out int ts)) targetSdk = ts;

            var nm = NativeCodeRegex.Match(output);
            if (nm.Success)
            {
                foreach (string tok in nm.Groups["abis"].Value.Split('\'', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (tok.Length > 0 && !tok.Contains(' ')) abis.Add(tok);
                }
            }
        }

        private static void ExtractAbisFromSplitNames(IEnumerable<string> splits, HashSet<string> abis)
        {
            foreach (string s in splits)
            {
                if (s.Contains("arm64_v8a", StringComparison.OrdinalIgnoreCase) || s.Contains("arm64-v8a", StringComparison.OrdinalIgnoreCase)) abis.Add("arm64-v8a");
                if (s.Contains("armeabi_v7a", StringComparison.OrdinalIgnoreCase) || s.Contains("armeabi-v7a", StringComparison.OrdinalIgnoreCase)) abis.Add("armeabi-v7a");
                if (s.Contains("x86_64", StringComparison.OrdinalIgnoreCase)) abis.Add("x86_64");
                else if (s.Contains(".x86.", StringComparison.OrdinalIgnoreCase) || s.Contains("config.x86", StringComparison.OrdinalIgnoreCase)) abis.Add("x86");
            }
        }

        private static bool IsBaseApkEntry(string entryName)
        {
            string name = Path.GetFileName(entryName);
            return string.Equals(name, "base.apk", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("base-", StringComparison.OrdinalIgnoreCase);
        }

        private static ApkOwnershipScope ClassifyOwnership(string? pkg)
            => string.IsNullOrWhiteSpace(pkg)
                ? ApkOwnershipScope.Unknown
                : pkg.StartsWith(AndroidBuildToolchainService.AuthorizedFixturePackagePrefix, StringComparison.Ordinal)
                    ? ApkOwnershipScope.ProjectOwnedQa
                    : ApkOwnershipScope.ThirdPartyOrExternal;

        private static string ReadBoundedEntryText(ZipArchiveEntry entry, int maxBytes)
        {
            using var s = entry.Open();
            using var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            int total = 0, read;
            while (total < maxBytes && (read = s.Read(buf, 0, Math.Min(buf.Length, maxBytes - total))) > 0)
            {
                ms.Write(buf, 0, read);
                total += read;
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static string? TryGetJsonString(JsonElement el, string prop)
            => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static long? TryGetJsonLong(JsonElement el, string prop)
        {
            if (!el.TryGetProperty(prop, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long s)) return s;
            return null;
        }

        private static int? TryGetJsonInt(JsonElement el, string prop)
            => TryGetJsonLong(el, prop) is long n && n is >= int.MinValue and <= int.MaxValue ? (int)n : null;

        private static ApkMetadataRecord BuildFailedRecord(
            string path, string name, long len, DateTimeOffset mtime,
            ApkArchiveFormat fmt, ApkIntegrityStatus status, string err, string? sha = null)
            => new(path, name, len, mtime, fmt, status, null, null, null, null, null,
                Array.Empty<string>(), Array.Empty<string>(), ApkSplitDependencyStatus.Standalone, Array.Empty<string>(),
                new ApkSigningSummary(false, false, null, "Unavailable", err),
                sha, ApkOwnershipScope.Unknown, Array.Empty<string>(), new[] { err });
    }
}

