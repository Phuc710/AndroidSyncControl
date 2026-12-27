using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.AndroidOs.Packages;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.NativeRuntime.Jni
{
    /// <summary>
    /// L5.3 — JNI &amp; Native Library Lifecycle Verification Orchestrator.
    /// Reuses <see cref="NativeBuildVerificationService"/>, <see cref="NativeToolchainDiscoveryService"/>,
    /// <see cref="AndroidBuildToolchainService"/>, and <see cref="AndroidSdkDiscoveryService"/>.
    /// </summary>
    public sealed class JniVerificationService : IDisposable
    {
        private readonly NativeToolchainDiscoveryService _nativeToolchain;
        private readonly NativeBuildVerificationService _nativeBuilder;
        private readonly AndroidBuildToolchainService _javaBuilder;
        private readonly AndroidSdkDiscoveryService _sdkDiscovery;
        private readonly HostInfrastructureController _hostController;
        private readonly TimeSpan _cacheTtl;
        private readonly SemaphoreSlim _gate = new(1, 1);

        private JniVerificationReport? _cached;
        private string? _cachedKey;
        private Task<JniVerificationReport>? _inFlight;
        private string? _inFlightKey;
        private bool _disposed;

        public JniVerificationService(
            NativeToolchainDiscoveryService nativeToolchain,
            NativeBuildVerificationService nativeBuilder,
            AndroidBuildToolchainService javaBuilder,
            AndroidSdkDiscoveryService sdkDiscovery,
            HostInfrastructureController hostController,
            TimeSpan? cacheTtl = null)
        {
            _nativeToolchain = nativeToolchain ?? throw new ArgumentNullException(nameof(nativeToolchain));
            _nativeBuilder = nativeBuilder ?? throw new ArgumentNullException(nameof(nativeBuilder));
            _javaBuilder = javaBuilder ?? throw new ArgumentNullException(nameof(javaBuilder));
            _sdkDiscovery = sdkDiscovery ?? throw new ArgumentNullException(nameof(sdkDiscovery));
            _hostController = hostController ?? throw new ArgumentNullException(nameof(hostController));
            _cacheTtl = cacheTtl ?? TimeSpan.FromMinutes(2);
        }

        public async Task<JniVerificationReport> VerifyJniBridgeAsync(
            string nativeFixtureDir,
            string javaFixtureDir,
            string outputWorkDir,
            JniContractDefinition? contract = null,
            string targetAbi = "x86_64",
            int targetApiLevel = 21,
            bool forceRebuild = false,
            bool cleanupAfterVerify = false,
            HostHardwareSnapshot? hostSnapshotOverride = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            var effectiveContract = contract ?? JniContractEvaluator.CreateDefaultQaBridgeContract();
            string fullNative = Path.GetFullPath(nativeFixtureDir);
            string fullJava = Path.GetFullPath(javaFixtureDir);
            string fullOut = Path.GetFullPath(outputWorkDir);
            string key = $"{fullNative}|{fullJava}|{fullOut}|{targetAbi}|{targetApiLevel}|{effectiveContract.ContractName}|{effectiveContract.ContractAbiVersion}";

            Task<JniVerificationReport> task;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!forceRebuild &&
                    !cleanupAfterVerify &&
                    _cached is not null &&
                    string.Equals(_cachedKey, key, StringComparison.OrdinalIgnoreCase) &&
                    (DateTimeOffset.UtcNow - _cached.VerifiedAtUtc) < _cacheTtl &&
                    !IsAnySourceNewer(_cached.VerifiedAtUtc, fullNative, fullJava))
                {
                    return _cached with { CacheHit = true };
                }

                if (_inFlight is not null && !_inFlight.IsCompleted && string.Equals(_inFlightKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    task = _inFlight;
                }
                else
                {
                    task = VerifyInternalAsync(
                        fullNative, fullJava, fullOut, effectiveContract, targetAbi, targetApiLevel,
                        forceRebuild, cleanupAfterVerify, hostSnapshotOverride, key, ct);
                    _inFlight = task;
                    _inFlightKey = key;
                }
            }
            finally
            {
                _gate.Release();
            }

            return await task.ConfigureAwait(false);
        }

        public void InvalidateCache()
        {
            if (_disposed) return;
            _gate.Wait();
            try
            {
                _cached = null;
                _cachedKey = null;
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<JniVerificationReport> VerifyInternalAsync(
            string fullNative,
            string fullJava,
            string fullOut,
            JniContractDefinition contract,
            string targetAbi,
            int targetApiLevel,
            bool forceRebuild,
            bool cleanupAfterVerify,
            HostHardwareSnapshot? hostSnapshotOverride,
            string cacheKey,
            CancellationToken ct)
        {
            var diags = new List<string>();
            var hwSnap = hostSnapshotOverride ?? _hostController.GetStatusSnapshot().Hardware;
            var admission = AndroidBuildToolchainService.EvaluateBuildResourceAdmission(hwSnap);

            var expectedBaseline = JniContractEvaluator.CreateDefaultQaBridgeContract();
            var contractEval = JniContractEvaluator.Evaluate(contract, expectedBaseline);

            if (admission.Decision == BuildAdmissionDecision.Rejected)
            {
                diags.Add(admission.Reason);
                var notBuilt = new NativeLibraryLifecycleReport(
                    NativeLibraryLifecycleState.NotBuilt, contract.LibraryName, null, targetAbi,
                    null, 0, null, null, false, false, false, new[] { admission.Reason });

                return new JniVerificationReport(
                    false, contractEval, notBuilt, null, null, false, false,
                    admission, false, "NOT MEASURED", diags.AsReadOnly(), DateTimeOffset.UtcNow);
            }

            if (contractEval.Status != JniContractStatus.Valid)
            {
                diags.AddRange(contractEval.Findings);
                var failedLifecycle = new NativeLibraryLifecycleReport(
                    NativeLibraryLifecycleState.Failed, contract.LibraryName, null, targetAbi,
                    null, 0, null, null, false, false, false, contractEval.Findings);

                return new JniVerificationReport(
                    false, contractEval, failedLifecycle, null, null, false, false,
                    admission, false, "NOT MEASURED", diags.AsReadOnly(), DateTimeOffset.UtcNow);
            }

            var sdkCaps = await _sdkDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var nativeTc = await _nativeToolchain.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var targetImg = sdkCaps.InstalledSystemImages.FirstOrDefault(i => i.IsHostArchitectureCompatible)
                            ?? sdkCaps.InstalledSystemImages.FirstOrDefault();

            var nativeBuild = await _nativeBuilder.BuildAndVerifyFixtureAsync(
                contract.LibraryName,
                fullNative,
                fullOut,
                targetAbi,
                targetApiLevel,
                targetImg,
                forceRebuild: forceRebuild,
                cleanupAfterVerify: false,
                ct: ct).ConfigureAwait(false);

            string? jniStageDir = null;
            if (nativeBuild.Succeeded && !string.IsNullOrWhiteSpace(nativeBuild.OutputSharedLibraryPath) && File.Exists(nativeBuild.OutputSharedLibraryPath))
            {
                jniStageDir = Path.Combine(fullOut, "_jni_stage");
                string abiDir = Path.Combine(jniStageDir, targetAbi);
                Directory.CreateDirectory(abiDir);
                string stagedSo = Path.Combine(abiDir, Path.GetFileName(nativeBuild.OutputSharedLibraryPath));
                File.Copy(nativeBuild.OutputSharedLibraryPath, stagedSo, overwrite: true);
            }

            // Force APK repackage if native library was newly rebuilt so APK embeds updated .so
            bool forceApkRebuild = forceRebuild || (nativeBuild.Succeeded && !nativeBuild.CacheHit);
            var javaBuild = await _javaBuilder.BuildProjectFixtureAsync(
                fullJava,
                fullOut,
                forceRebuild: forceApkRebuild,
                hostSnapshotOverride: hwSnap,
                ct: ct,
                extraJniLibsDir: jniStageDir).ConfigureAwait(false);

            bool packaged = false;
            if (javaBuild.CompilationStatus is BuildStageStatus.Succeeded or BuildStageStatus.Cached &&
                javaBuild.PackagingStatus is BuildStageStatus.Succeeded or BuildStageStatus.Cached &&
                !string.IsNullOrWhiteSpace(nativeBuild.ArtifactSha256))
            {
                string? apkPath = ResolveBuiltApkPath(javaBuild, fullOut);
                string expectedEntry = $"lib/{targetAbi}/lib{contract.LibraryName.ToLowerInvariant()}.so";
                packaged = await VerifyPackagedNativeInApkAsync(apkPath, expectedEntry, targetAbi, nativeBuild.ArtifactSha256, diags, ct).ConfigureAwait(false);
            }

            var lifecycle = NativeLibraryLifecycleVerifier.VerifyArtifact(
                contract.LibraryName,
                nativeBuild.OutputSharedLibraryPath,
                targetAbi,
                targetApiLevel,
                nativeTc,
                targetImg,
                packagedInApk: packaged);

            if (cleanupAfterVerify && Directory.Exists(fullOut))
                Directory.Delete(fullOut, recursive: true);

            bool ok = contractEval.Status == JniContractStatus.Valid &&
                      nativeBuild.Succeeded &&
                      packaged &&
                      lifecycle.LifecycleState is NativeLibraryLifecycleState.AbiCompatible or NativeLibraryLifecycleState.Packaged;

            var report = new JniVerificationReport(
                Succeeded: ok,
                ContractEvaluation: contractEval,
                LibraryLifecycle: lifecycle,
                NativeBuildReport: nativeBuild,
                FixtureBuildReport: javaBuild,
                CacheHit: nativeBuild.CacheHit && javaBuild.IncrementalCacheHit,
                StaleCacheInvalidated: nativeBuild.StaleCacheInvalidated || javaBuild.StaleCacheDetected,
                AdmissionPlan: admission,
                LiveJniRuntimeVerified: false, // Guest not running
                JniRuntimeMetricsStatus: "NOT MEASURED",
                Diagnostics: diags.Concat(lifecycle.Diagnostics).Concat(javaBuild.Errors).ToList().AsReadOnly(),
                VerifiedAtUtc: DateTimeOffset.UtcNow);

            if (!cleanupAfterVerify)
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    _cached = report;
                    _cachedKey = cacheKey;
                }
                finally
                {
                    _gate.Release();
                }
            }

            return report;
        }

        private static string? ResolveBuiltApkPath(FixtureBuildReport javaBuild, string fullOut)
        {
            var apkDigest = javaBuild.VerifiedOutputs.FirstOrDefault(o =>
                o.RelativePath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase));
            if (apkDigest is null) return null;

            string candidate = Path.Combine(fullOut, javaBuild.FixtureName, apkDigest.RelativePath);
            if (File.Exists(candidate)) return candidate;

            string alt = Path.Combine(fullOut, apkDigest.RelativePath);
            return File.Exists(alt) ? alt : null;
        }

        private static async Task<bool> VerifyPackagedNativeInApkAsync(
            string? apkPath,
            string expectedEntryPath,
            string targetAbi,
            string expectedSoSha256,
            List<string> diags,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
            {
                diags.Add("Packaged APK file not found for JNI native verification.");
                return false;
            }

            try
            {
                // Reuse L4 ApkMetadataReader (canonical reader used by ApkInventoryService)
                var apkMeta = await new ApkMetadataReader().ReadAsync(apkPath, toolchain: null, computeFileSha256: false, verifyWithApksigner: false, ct: ct).ConfigureAwait(false);
                if (!apkMeta.SupportedAbis.Contains(targetAbi, StringComparer.OrdinalIgnoreCase))
                {
                    diags.Add($"APK ABI metadata [{string.Join(",", apkMeta.SupportedAbis)}] does not contain '{targetAbi}'.");
                    return false;
                }

                using var zip = ZipFile.OpenRead(apkPath);
                var entry = zip.GetEntry(expectedEntryPath);
                if (entry is null)
                {
                    diags.Add($"Expected native library '{expectedEntryPath}' not found inside APK '{Path.GetFileName(apkPath)}'.");
                    return false;
                }

                using var stream = entry.Open();
                string actualSha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                if (!string.Equals(actualSha, expectedSoSha256, StringComparison.OrdinalIgnoreCase))
                {
                    diags.Add($"Packaged native '{expectedEntryPath}' SHA-256 mismatch ({actualSha} != {expectedSoSha256}).");
                    return false;
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                diags.Add($"Failed to inspect packaged APK '{apkPath}': {ex.Message}");
                return false;
            }
        }

        private static bool IsAnySourceNewer(DateTimeOffset thresholdUtc, string nativeDir, string javaDir)
        {
            if (!Directory.Exists(nativeDir) || !Directory.Exists(javaDir)) return true;
            foreach (string f in Directory.EnumerateFiles(nativeDir, "*.*", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(javaDir, "*.java", SearchOption.AllDirectories)))
            {
                if (File.GetLastWriteTimeUtc(f) > thresholdUtc.UtcDateTime)
                    return true;
            }
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _gate.Dispose();
        }
    }
}

