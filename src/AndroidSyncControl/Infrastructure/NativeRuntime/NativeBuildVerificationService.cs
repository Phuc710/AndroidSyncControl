using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.NativeRuntime
{
    /// <summary>
    /// L5.1 — Project-Owned Native C/C++ QA Fixture Build &amp; Verification Service.
    /// Reuses <see cref="NativeToolchainDiscoveryService"/>, <see cref="AndroidBuildToolchainService.EvaluateBuildResourceAdmission"/>,
    /// <see cref="BuildCache"/> (SSOT content-addressed cache), <see cref="ElfMetadataReader"/>, and
    /// <see cref="NativeAbiCompatibilityEvaluator"/>.
    /// </summary>
    public sealed class NativeBuildVerificationService : IDisposable
    {
        private readonly NativeToolchainDiscoveryService _toolchainDiscovery;
        private readonly HostInfrastructureController _hostController;
        private readonly Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> _processRunner;
        private readonly SemaphoreSlim _buildGate = new(1, 1);
        private bool _disposed;

        public NativeBuildVerificationService(
            NativeToolchainDiscoveryService toolchainDiscovery,
            HostInfrastructureController hostController,
            Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>>? processRunnerOverride = null)
        {
            _toolchainDiscovery = toolchainDiscovery ?? throw new ArgumentNullException(nameof(toolchainDiscovery));
            _hostController = hostController ?? throw new ArgumentNullException(nameof(hostController));
            _processRunner = processRunnerOverride ?? HypervisorCapabilityService.RunProcessAsync;
        }

        public async Task<NativeBuildVerificationReport> BuildAndVerifyFixtureAsync(
            string fixtureName,
            string fixtureSourceDir,
            string outputRootDir,
            string targetAbi = "x86_64",
            int targetApiLevel = 21,
            InstalledSystemImage? targetSystemImage = null,
            bool forceRebuild = false,
            bool cleanupAfterVerify = false,
            TimeSpan? compileTimeout = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var diags = new List<string>();
            var swCompile = new Stopwatch();
            var swCleanup = new Stopwatch();

            var hwSnap = _hostController.GetStatusSnapshot().Hardware;
            var admission = AndroidBuildToolchainService.EvaluateBuildResourceAdmission(hwSnap);
            if (admission.Decision == BuildAdmissionDecision.Rejected)
            {
                return FailedReport(fixtureName, targetAbi, targetApiLevel, admission, false,
                    admission.Reason, diags);
            }

            if (string.IsNullOrWhiteSpace(fixtureSourceDir) || !Directory.Exists(fixtureSourceDir))
            {
                return FailedReport(fixtureName, targetAbi, targetApiLevel, admission, false,
                    $"Native fixture directory not found: '{fixtureSourceDir}'.", diags);
            }

            var toolchain = await _toolchainDiscovery.DiscoverAsync(forceRefresh: false, ct: ct).ConfigureAwait(false);
            var preAbiCheck = NativeAbiCompatibilityEvaluator.Evaluate(targetAbi, targetApiLevel, toolchain, elf: null, targetSystemImage);
            if (!preAbiCheck.CanCompileForTargetAbi)
            {
                return FailedReport(fixtureName, targetAbi, targetApiLevel, admission, false,
                    string.Join(" ", preAbiCheck.Findings), diags, preAbiCheck);
            }

            string? triple = NativeAbiCompatibilityEvaluator.ResolveClangTargetTriple(targetAbi, targetApiLevel);
            if (triple is null || toolchain.ClangPlusPlusCompiler.ExecutablePath is null || toolchain.SysrootPath is null)
            {
                return FailedReport(fixtureName, targetAbi, targetApiLevel, admission, false,
                    $"Unsupported ABI/target triple '{targetAbi}' API {targetApiLevel}.", diags, preAbiCheck);
            }

            List<string> inputFiles = EnumerateSortedNativeInputs(fixtureSourceDir);
            if (inputFiles.Count == 0)
            {
                return FailedReport(fixtureName, targetAbi, targetApiLevel, admission, false,
                    $"No C/C++ source files found in '{fixtureSourceDir}'.", diags);
            }

            string fullOutDir = Path.Combine(Path.GetFullPath(outputRootDir), fixtureName, targetAbi);
            string soFileName = $"lib{fixtureName.ToLowerInvariant()}.so";
            string soPath = Path.Combine(fullOutDir, soFileName);
            string manifestPath = Path.Combine(fullOutDir, BuildCache.CacheManifestFileName);

            await _buildGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(fullOutDir);

                string inputHash = BuildCache.ComputeContentAddressedHash(fixtureSourceDir, inputFiles);
                string toolchainSig = BuildToolchainSignature(toolchain, targetAbi, targetApiLevel, admission.Decision);

                bool staleDetected = false;
                if (!forceRebuild &&
                    BuildCache.TryValidateIncrementalCache(manifestPath, fullOutDir, inputHash, toolchainSig, out var cachedManifest, out staleDetected) &&
                    File.Exists(soPath))
                {
                    var cachedElf = ElfMetadataReader.InspectFile(soPath);
                    var cachedAbi = NativeAbiCompatibilityEvaluator.Evaluate(targetAbi, targetApiLevel, toolchain, cachedElf, targetSystemImage);
                    long cachedSize = new FileInfo(soPath).Length;
                    string cachedSha = SnapshotIntegrityManager.ComputeFileSha256(soPath);

                    bool cleaned = false;
                    if (cleanupAfterVerify)
                        cleaned = CleanupVerifiedDir(fullOutDir, swCleanup);

                    return new NativeBuildVerificationReport(
                        Succeeded: cachedElf.Status == ElfVerificationStatus.Valid && cachedElf.IsValidSharedLibrary,
                        CacheHit: true,
                        StaleCacheInvalidated: false,
                        Cancelled: false,
                        FixtureName: fixtureName,
                        TargetAbi: targetAbi,
                        TargetApiLevel: targetApiLevel,
                        OutputSharedLibraryPath: cleanupAfterVerify ? null : soPath,
                        ArtifactSha256: cachedSha,
                        ArtifactSizeBytes: cachedSize,
                        ElfVerification: cachedElf,
                        AbiCompatibility: cachedAbi,
                        AdmissionPlan: admission,
                        CompilerPeakWorkingSetBytes: 0,
                        CompileDurationMs: 0,
                        CleanupDurationMs: swCleanup.ElapsedMilliseconds,
                        CleanupVerified: cleaned,
                        Diagnostics: diags.AsReadOnly(),
                        ErrorMessage: cachedElf.Status == ElfVerificationStatus.Valid ? null : "Cached ELF validation failed.");
                }

                List<string> cppSources = inputFiles
                    .Where(f => f.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".cc", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".c", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                string includeDir = Path.Combine(fixtureSourceDir, "include");
                string includeArg = Directory.Exists(includeDir) ? $"-I\"{includeDir}\" " : string.Empty;
                string optFlag = admission.Decision == BuildAdmissionDecision.ApprovedSerialLowMemory ? "-O1" : "-O2";
                string joinedSources = string.Join(" ", cppSources.Select(s => $"\"{s}\""));

                string args = $"--target={triple} --sysroot=\"{toolchain.SysrootPath}\" -shared -fPIC -std=c++17 {optFlag} -Wall -Wextra -Werror " +
                              $"{includeArg}{joinedSources} -o \"{soPath}\"";

                swCompile.Start();
                var procRes = await _processRunner(
                    toolchain.ClangPlusPlusCompiler.ExecutablePath,
                    args,
                    compileTimeout ?? TimeSpan.FromSeconds(30),
                    ct).ConfigureAwait(false);
                swCompile.Stop();

                if (procRes.Status == ProcessExecutionStatus.Cancelled)
                {
                    CleanupVerifiedDir(fullOutDir, swCleanup);
                    return FailedReport(fixtureName, targetAbi, targetApiLevel, admission, true,
                        "Native build cancelled.", diags, preAbiCheck, swCleanup.ElapsedMilliseconds);
                }

                if (procRes.Status != ProcessExecutionStatus.Success || !File.Exists(soPath))
                {
                    string err = string.IsNullOrWhiteSpace(procRes.Stderr) ? procRes.Stdout : procRes.Stderr;
                    if (string.IsNullOrWhiteSpace(err))
                        err = $"Native compile failed (status={procRes.Status}, exit={procRes.ExitCode}).";

                    return FailedReport(fixtureName, targetAbi, targetApiLevel, admission, false,
                        err.Trim(), diags, preAbiCheck);
                }

                var elfReport = ElfMetadataReader.InspectFile(soPath);
                var abiReport = NativeAbiCompatibilityEvaluator.Evaluate(targetAbi, targetApiLevel, toolchain, elfReport, targetSystemImage);
                long artifactSize = new FileInfo(soPath).Length;
                string artifactSha = SnapshotIntegrityManager.ComputeFileSha256(soPath);

                bool valid = elfReport.Status == ElfVerificationStatus.Valid &&
                             elfReport.IsValidSharedLibrary &&
                             abiReport.Status is ElfVerificationStatus.Valid or ElfVerificationStatus.Unsupported;

                if (elfReport.Status == ElfVerificationStatus.Valid && elfReport.IsValidSharedLibrary)
                {
                    var manifest = new BuildCacheManifest(
                        FormatVersion: 1,
                        FixtureName: fixtureName,
                        PackageName: fixtureName,
                        InputContentHash: inputHash,
                        ToolchainSignature: toolchainSig,
                        Outputs: new[]
                        {
                            new BuildArtifactDigest(soFileName, artifactSize, artifactSha)
                        },
                        BuiltAtUtc: DateTimeOffset.UtcNow);
                    BuildCache.WriteManifestAtomic(manifestPath, manifest);
                }

                bool cleanupDone = false;
                if (cleanupAfterVerify)
                    cleanupDone = CleanupVerifiedDir(fullOutDir, swCleanup);

                return new NativeBuildVerificationReport(
                    Succeeded: valid,
                    CacheHit: false,
                    StaleCacheInvalidated: staleDetected,
                    Cancelled: false,
                    FixtureName: fixtureName,
                    TargetAbi: targetAbi,
                    TargetApiLevel: targetApiLevel,
                    OutputSharedLibraryPath: cleanupAfterVerify ? null : soPath,
                    ArtifactSha256: artifactSha,
                    ArtifactSizeBytes: artifactSize,
                    ElfVerification: elfReport,
                    AbiCompatibility: abiReport,
                    AdmissionPlan: admission,
                    CompilerPeakWorkingSetBytes: procRes.PeakWorkingSetBytes ?? 0,
                    CompileDurationMs: swCompile.ElapsedMilliseconds,
                    CleanupDurationMs: swCleanup.ElapsedMilliseconds,
                    CleanupVerified: cleanupDone,
                    Diagnostics: diags.AsReadOnly(),
                    ErrorMessage: valid ? null : $"ELF/ABI verification failed: {elfReport.Status}");
            }
            catch (OperationCanceledException)
            {
                CleanupVerifiedDir(fullOutDir, swCleanup);
                return FailedReport(fixtureName, targetAbi, targetApiLevel, admission, true,
                    "Native build cancelled.", diags, preAbiCheck, swCleanup.ElapsedMilliseconds);
            }
            finally
            {
                _buildGate.Release();
            }
        }

        private static List<string> EnumerateSortedNativeInputs(string fixtureSourceDir)
        {
            return Directory.EnumerateFiles(fixtureSourceDir, "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".cc", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".c", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".h", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".hpp", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string BuildToolchainSignature(
            NativeToolchainInventory tc,
            string targetAbi,
            int targetApi,
            BuildAdmissionDecision admission) =>
            $"ndk={tc.NdkVersion ?? "?"}|clang={tc.ClangPlusPlusCompiler.Version ?? "?"}|abi={targetAbi}|api={targetApi}|adm={admission}";

        private static bool CleanupVerifiedDir(string dir, Stopwatch swCleanup)
        {
            swCleanup.Restart();
            BuildCache.CleanupDirectory(dir);
            swCleanup.Stop();
            return !Directory.Exists(dir);
        }

        private static NativeBuildVerificationReport FailedReport(
            string fixtureName,
            string targetAbi,
            int targetApiLevel,
            BuildResourceAdmissionPlan admission,
            bool cancelled,
            string error,
            List<string> diags,
            NativeAbiCompatibilityReport? abi = null,
            long cleanupMs = 0)
        {
            return new NativeBuildVerificationReport(
                Succeeded: false,
                CacheHit: false,
                StaleCacheInvalidated: false,
                Cancelled: cancelled,
                FixtureName: fixtureName,
                TargetAbi: targetAbi,
                TargetApiLevel: targetApiLevel,
                OutputSharedLibraryPath: null,
                ArtifactSha256: null,
                ArtifactSizeBytes: 0,
                ElfVerification: null,
                AbiCompatibility: abi,
                AdmissionPlan: admission,
                CompilerPeakWorkingSetBytes: 0,
                CompileDurationMs: 0,
                CleanupDurationMs: cleanupMs,
                CleanupVerified: cancelled,
                Diagnostics: diags.AsReadOnly(),
                ErrorMessage: error);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _buildGate.Dispose();
        }
    }
}
