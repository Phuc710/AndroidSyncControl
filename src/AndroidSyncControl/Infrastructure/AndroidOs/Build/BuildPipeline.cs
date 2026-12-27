using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;

namespace AndroidSyncControl.Infrastructure.AndroidOs
{
    /// <summary>
    /// Executes the official 6-stage Android Build DAG for project-owned QA fixtures:
    /// ManifestValidation -> AidlGeneration -> JavaCompilation -> DexCompilation -> ApkPackaging -> DevelopmentSigning.
    /// </summary>
    internal sealed class BuildPipeline
    {
        private const int DefaultMinSdkVersion = 24;
        private static readonly Regex CertSha256Regex = new(
            @"certificate SHA-256 digest:\s*(?<hex>[0-9a-fA-F]{64})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> _processRunner;

        public BuildPipeline(Func<string, string, TimeSpan, CancellationToken, Task<ProcessExecutionResult>> processRunner)
        {
            _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        }

        public async Task<FixtureBuildReport> ExecuteAsync(
            string fixtureName,
            string fullFixtureDir,
            string fullOutDir,
            AndroidBuildToolchainInventory toolchain,
            BuildResourceAdmissionPlan buildAdmission,
            bool forceRebuild,
            TimeSpan timeout,
            Stopwatch sw,
            CancellationToken ct,
            string? extraJniLibsDir = null)
        {
            var graph = AndroidBuildToolchainService.BuildDependencyGraph;
            var warnings = new List<string>();
            var errors = new List<string>();
            var stages = new List<BuildStageExecutionResult>(6);
            bool serialLowMem = buildAdmission.Decision == BuildAdmissionDecision.ApprovedSerialLowMemory;
            int jvmHeapMb = buildAdmission.RecommendedJvmHeapMb;

            // Stage 1: Manifest & Package Ownership Validation
            var stMan = Stopwatch.StartNew();
            string manifestPath = Path.Combine(fullFixtureDir, "AndroidManifest.xml");
            if (!Directory.Exists(fullFixtureDir) || !File.Exists(manifestPath))
            {
                stMan.Stop();
                errors.Add($"Missing AndroidManifest.xml in fixture directory '{fullFixtureDir}'.");
                stages.Add(new BuildStageExecutionResult(BuildStageId.ManifestValidation, BuildStageStatus.Failed, graph[BuildStageId.ManifestValidation], null, stMan.ElapsedMilliseconds, errors[^1]));
                return BuildAbortReport(fixtureName, fullFixtureDir, null, false, BuildStageStatus.Failed, BuildStageStatus.NotTested, serialLowMem, jvmHeapMb, stages, warnings, errors, sw.ElapsedMilliseconds, buildAdmission);
            }

            string? declaredPackage = ParseManifestPackageName(manifestPath, out string? manifestErr);
            bool ownedPackage = !string.IsNullOrWhiteSpace(declaredPackage) &&
                                declaredPackage.StartsWith(AndroidBuildToolchainService.AuthorizedFixturePackagePrefix, StringComparison.Ordinal);
            stMan.Stop();
            if (!ownedPackage)
            {
                string reason = manifestErr ?? $"Package '{declaredPackage ?? "(none)"}' violates project-owned namespace '{AndroidBuildToolchainService.AuthorizedFixturePackagePrefix}'; third-party packaging is prohibited.";
                errors.Add(reason);
                stages.Add(new BuildStageExecutionResult(BuildStageId.ManifestValidation, BuildStageStatus.Blocked, graph[BuildStageId.ManifestValidation], null, stMan.ElapsedMilliseconds, reason));
                return BuildAbortReport(fixtureName, fullFixtureDir, declaredPackage, false, BuildStageStatus.Blocked, BuildStageStatus.Blocked, serialLowMem, jvmHeapMb, stages, warnings, errors, sw.ElapsedMilliseconds, buildAdmission);
            }

            stages.Add(new BuildStageExecutionResult(BuildStageId.ManifestValidation, BuildStageStatus.Succeeded, graph[BuildStageId.ManifestValidation], 0, stMan.ElapsedMilliseconds, $"Verified project-owned manifest package '{declaredPackage}'."));

            // Deterministic discovery of ALL fixture inputs: manifest, AIDL, Java, AND res/*
            var aidlFiles = Directory.EnumerateFiles(fullFixtureDir, "*.aidl", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            var javaFiles = Directory.EnumerateFiles(fullFixtureDir, "*.java", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            string resDir = Path.Combine(fullFixtureDir, "res");
            var resourceFiles = Directory.Exists(resDir)
                ? Directory.EnumerateFiles(resDir, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();

            if (javaFiles.Count == 0)
            {
                errors.Add($"Fixture '{fixtureName}' contains zero .java source files.");
                stages.Add(new BuildStageExecutionResult(BuildStageId.JavaCompilation, BuildStageStatus.Failed, graph[BuildStageId.JavaCompilation], null, 0, errors[^1]));
                return BuildAbortReport(fixtureName, fullFixtureDir, declaredPackage, true, BuildStageStatus.Failed, BuildStageStatus.NotTested, serialLowMem, jvmHeapMb, stages, warnings, errors, sw.ElapsedMilliseconds, buildAdmission);
            }

            // Hardened 9-factor Content-Addressed Input Hash & Toolchain Signature
            var allInputs = new List<string>(1 + aidlFiles.Count + javaFiles.Count + resourceFiles.Count) { manifestPath };
            allInputs.AddRange(aidlFiles);
            allInputs.AddRange(javaFiles);
            allInputs.AddRange(resourceFiles);

            string inputContentHash = BuildCache.ComputeContentAddressedHash(fullFixtureDir, allInputs);
            string toolchainSig = BuildCache.BuildHardenedToolchainSignature(toolchain, declaredPackage!, jvmHeapMb, DefaultMinSdkVersion);

            string fixtureOutDir = Path.Combine(fullOutDir, fixtureName);
            string classesDir = Path.Combine(fixtureOutDir, "classes");
            string genSrcDir = Path.Combine(fixtureOutDir, "gen");
            string cacheManifestPath = Path.Combine(fixtureOutDir, BuildCache.CacheManifestFileName);

            bool staleCacheDetected = false;
            bool wasStale = false;
            if (!forceRebuild && BuildCache.TryValidateIncrementalCache(cacheManifestPath, fixtureOutDir, inputContentHash, toolchainSig, out var cachedManifest, out wasStale))
            {
                return BuildCacheHitReport(
                    fixtureName, fullFixtureDir, declaredPackage!, inputContentHash, toolchainSig,
                    serialLowMem, jvmHeapMb, aidlFiles.Count, cachedManifest!, stages, warnings, errors, buildAdmission, sw);
            }
            else
            {
                staleCacheDetected = wasStale;
            }

            RecreateDirectoryClean(classesDir);
            RecreateDirectoryClean(genSrcDir);

            long peakSubprocessWs = 0;
            void TrackPeak(long? ws) { if (ws.HasValue && ws.Value > peakSubprocessWs) peakSubprocessWs = ws.Value; }

            // Stage 2: AIDL Generation
            var generatedJavaFiles = new List<string>();
            if (aidlFiles.Count == 0)
            {
                stages.Add(new BuildStageExecutionResult(BuildStageId.AidlGeneration, BuildStageStatus.Skipped, graph[BuildStageId.AidlGeneration], 0, 0, "No .aidl contracts in fixture."));
            }
            else if (!toolchain.CanCompileAidl || string.IsNullOrWhiteSpace(toolchain.AidlCompiler.ExecutablePath))
            {
                string msg = "AIDL compiler (aidl.exe) missing; install official Android SDK Build Tools.";
                errors.Add(msg);
                stages.Add(new BuildStageExecutionResult(BuildStageId.AidlGeneration, BuildStageStatus.Blocked, graph[BuildStageId.AidlGeneration], null, 0, msg));
                stages.Add(new BuildStageExecutionResult(BuildStageId.JavaCompilation, BuildStageStatus.Blocked, graph[BuildStageId.JavaCompilation], null, 0, "Blocked by upstream AidlGeneration."));
                stages.Add(new BuildStageExecutionResult(BuildStageId.DexCompilation, BuildStageStatus.Blocked, graph[BuildStageId.DexCompilation], null, 0, "Blocked by upstream JavaCompilation."));
                stages.Add(new BuildStageExecutionResult(BuildStageId.ApkPackaging, BuildStageStatus.Blocked, graph[BuildStageId.ApkPackaging], null, 0, "Blocked by upstream DexCompilation."));
                stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Blocked, graph[BuildStageId.DevelopmentSigning], null, 0, "Blocked by upstream ApkPackaging."));
                sw.Stop();
                return new FixtureBuildReport(
                    fixtureName, fullFixtureDir, declaredPackage, true,
                    BuildStageStatus.Blocked, BuildStageStatus.Blocked, BuildStageStatus.NotTested,
                    false, staleCacheDetected, inputContentHash, toolchainSig, serialLowMem, jvmHeapMb,
                    stages.AsReadOnly(), Array.Empty<BuildArtifactDigest>(), 0, warnings.AsReadOnly(), errors.AsReadOnly(),
                    DateTimeOffset.UtcNow, sw.ElapsedMilliseconds, BuildAdmission: buildAdmission);
            }
            else
            {
                var stAidl = Stopwatch.StartNew();
                long? stagePeak = null;
                string aidlRoot = Path.Combine(fullFixtureDir, "aidl");
                string includeRoot = Directory.Exists(aidlRoot) ? aidlRoot : fullFixtureDir;
                foreach (string aidl in aidlFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    string args = $"--lang=java -I\"{includeRoot}\" -o\"{genSrcDir}\" \"{aidl}\"";
                    var res = await _processRunner(toolchain.AidlCompiler.ExecutablePath, args, timeout, ct).ConfigureAwait(false);
                    TrackPeak(res.PeakWorkingSetBytes);
                    if (res.PeakWorkingSetBytes.HasValue) stagePeak = Math.Max(stagePeak ?? 0, res.PeakWorkingSetBytes.Value);
                    if (res.Status != ProcessExecutionStatus.Success || res.ExitCode != 0)
                    {
                        stAidl.Stop();
                        errors.Add($"aidl.exe failed on '{Path.GetFileName(aidl)}' (status={res.Status}, exit={res.ExitCode}): {res.Stderr.Trim()}");
                        stages.Add(new BuildStageExecutionResult(BuildStageId.AidlGeneration, BuildStageStatus.Failed, graph[BuildStageId.AidlGeneration], res.ExitCode, stAidl.ElapsedMilliseconds, errors[^1], stagePeak));
                        return BuildAbortReport(fixtureName, fullFixtureDir, declaredPackage, true, BuildStageStatus.Failed, BuildStageStatus.Blocked, serialLowMem, jvmHeapMb, stages, warnings, errors, sw.ElapsedMilliseconds, buildAdmission);
                    }
                }
                generatedJavaFiles.AddRange(Directory.EnumerateFiles(genSrcDir, "*.java", SearchOption.AllDirectories));
                stAidl.Stop();
                stages.Add(new BuildStageExecutionResult(BuildStageId.AidlGeneration, BuildStageStatus.Succeeded, graph[BuildStageId.AidlGeneration], 0, stAidl.ElapsedMilliseconds, $"Generated {generatedJavaFiles.Count} AIDL Java stub(s) via official aidl.exe.", stagePeak));
            }

            // Stage 3: Java Compilation against official android.jar
            if (!toolchain.CanCompileJavaAgainstAndroidJar ||
                string.IsNullOrWhiteSpace(toolchain.JdkJavac.ExecutablePath) ||
                string.IsNullOrWhiteSpace(toolchain.AndroidPlatformJar.ExecutablePath))
            {
                string msg = $"Cannot compile Java sources: JDK={toolchain.JdkJavac.State}, AndroidPlatformJar={toolchain.AndroidPlatformJar.State}.";
                errors.Add(msg);
                stages.Add(new BuildStageExecutionResult(BuildStageId.JavaCompilation, BuildStageStatus.Blocked, graph[BuildStageId.JavaCompilation], null, 0, msg));
                return BuildAbortReport(fixtureName, fullFixtureDir, declaredPackage, true, BuildStageStatus.Blocked, BuildStageStatus.Blocked, serialLowMem, jvmHeapMb, stages, warnings, errors, sw.ElapsedMilliseconds, buildAdmission);
            }

            var stJavac = Stopwatch.StartNew();
            var compileInputs = javaFiles.Concat(generatedJavaFiles).ToList();
            string quotedSources = string.Join(" ", compileInputs.Select(f => $"\"{f}\""));
            string javacArgs = $"-J-Xmx{jvmHeapMb}m -source 11 -target 11 -Xlint:-options -cp \"{toolchain.AndroidPlatformJar.ExecutablePath}\" -d \"{classesDir}\" {quotedSources}";
            var javacRes = await _processRunner(toolchain.JdkJavac.ExecutablePath, javacArgs, timeout, ct).ConfigureAwait(false);
            stJavac.Stop();
            TrackPeak(javacRes.PeakWorkingSetBytes);

            if (javacRes.Status != ProcessExecutionStatus.Success || javacRes.ExitCode != 0)
            {
                string errDetail = string.IsNullOrWhiteSpace(javacRes.Stderr) ? javacRes.Stdout.Trim() : javacRes.Stderr.Trim();
                errors.Add($"javac compilation failed (status={javacRes.Status}, exit={javacRes.ExitCode}): {errDetail}");
                stages.Add(new BuildStageExecutionResult(BuildStageId.JavaCompilation, BuildStageStatus.Failed, graph[BuildStageId.JavaCompilation], javacRes.ExitCode, stJavac.ElapsedMilliseconds, errors[^1], javacRes.PeakWorkingSetBytes));
                return BuildAbortReport(fixtureName, fullFixtureDir, declaredPackage, true, BuildStageStatus.Failed, BuildStageStatus.Blocked, serialLowMem, jvmHeapMb, stages, warnings, errors, sw.ElapsedMilliseconds, buildAdmission);
            }

            var classFiles = Directory.EnumerateFiles(classesDir, "*.class", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (classFiles.Count == 0)
            {
                errors.Add("javac exited 0 but produced zero .class artifacts.");
                stages.Add(new BuildStageExecutionResult(BuildStageId.JavaCompilation, BuildStageStatus.Failed, graph[BuildStageId.JavaCompilation], 0, stJavac.ElapsedMilliseconds, errors[^1], javacRes.PeakWorkingSetBytes));
                return BuildAbortReport(fixtureName, fullFixtureDir, declaredPackage, true, BuildStageStatus.Failed, BuildStageStatus.Blocked, serialLowMem, jvmHeapMb, stages, warnings, errors, sw.ElapsedMilliseconds, buildAdmission);
            }

            stages.Add(new BuildStageExecutionResult(BuildStageId.JavaCompilation, BuildStageStatus.Succeeded, graph[BuildStageId.JavaCompilation], 0, stJavac.ElapsedMilliseconds, $"Compiled {compileInputs.Count} source(s) -> {classFiles.Count} .class artifact(s) against android-{toolchain.SelectedPlatformApi}.", javacRes.PeakWorkingSetBytes));

            // Stages 4, 5, 6: Official D8 -> AAPT2 + ZipAlign -> Keytool + ApkSigner Sign & Verify
            BuildStageStatus packagingStatus;
            bool sigVerified = false;
            string? signerCertSha256 = null;

            if (!toolchain.CanPackageAndSignApk)
            {
                string pkgBlock = $"APK packaging blocked: missing official dependencies [{string.Join(", ", toolchain.MissingDependencies)}].";
                warnings.Add(pkgBlock);
                stages.Add(new BuildStageExecutionResult(BuildStageId.DexCompilation, BuildStageStatus.Blocked, graph[BuildStageId.DexCompilation], null, 0, pkgBlock));
                stages.Add(new BuildStageExecutionResult(BuildStageId.ApkPackaging, BuildStageStatus.Blocked, graph[BuildStageId.ApkPackaging], null, 0, pkgBlock));
                stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Blocked, graph[BuildStageId.DevelopmentSigning], null, 0, pkgBlock));
                packagingStatus = BuildStageStatus.Blocked;
            }
            else
            {
                var pkgRes = await RunApkPackagingStagesAsync(
                    toolchain, manifestPath, resDir, classesDir, fixtureOutDir, fullOutDir, fixtureName, jvmHeapMb, timeout, stages, errors, TrackPeak, ct, extraJniLibsDir).ConfigureAwait(false);
                packagingStatus = pkgRes.Status;
                sigVerified = pkgRes.SignatureVerified;
                signerCertSha256 = pkgRes.SignerCertSha256;
            }

            // Collect verified output digests and persist atomic cache manifest
            var outputDigests = CollectOutputDigests(fixtureOutDir, fixtureName, classFiles);
            var newCacheManifest = new BuildCacheManifest(
                FormatVersion: 2,
                FixtureName: fixtureName,
                PackageName: declaredPackage!,
                InputContentHash: inputContentHash,
                ToolchainSignature: toolchainSig,
                Outputs: outputDigests.AsReadOnly(),
                BuiltAtUtc: DateTimeOffset.UtcNow,
                DevelopmentSignatureVerified: sigVerified,
                SignerCertificateSha256: signerCertSha256);
            BuildCache.WriteManifestAtomic(cacheManifestPath, newCacheManifest);

            sw.Stop();
            return new FixtureBuildReport(
                FixtureName: fixtureName,
                FixtureRootPath: fullFixtureDir,
                DeclaredPackageName: declaredPackage,
                PackageOwnershipVerified: true,
                CompilationStatus: BuildStageStatus.Succeeded,
                PackagingStatus: packagingStatus,
                InstrumentationStatus: BuildStageStatus.NotTested,
                IncrementalCacheHit: false,
                StaleCacheDetected: staleCacheDetected,
                InputContentHash: inputContentHash,
                ToolchainSignature: toolchainSig,
                LowResourceSerialModeActive: serialLowMem,
                JvmMaxHeapMbApplied: jvmHeapMb,
                Stages: stages.AsReadOnly(),
                VerifiedOutputs: outputDigests.AsReadOnly(),
                OutputTotalBytes: outputDigests.Sum(o => o.SizeBytes),
                Warnings: warnings.AsReadOnly(),
                Errors: errors.AsReadOnly(),
                BuiltAtUtc: DateTimeOffset.UtcNow,
                TotalDurationMs: sw.ElapsedMilliseconds,
                DevelopmentSignatureVerified: sigVerified,
                SignerCertificateSha256: signerCertSha256,
                SubprocessPeakWorkingSetBytes: peakSubprocessWs > 0 ? peakSubprocessWs : null,
                BuildAdmission: buildAdmission);
        }

        private async Task<(BuildStageStatus Status, bool SignatureVerified, string? SignerCertSha256)> RunApkPackagingStagesAsync(
            AndroidBuildToolchainInventory tc,
            string manifestPath,
            string resDir,
            string classesDir,
            string fixtureOutDir,
            string sharedWorkDir,
            string fixtureName,
            int jvmHeapMb,
            TimeSpan timeout,
            List<BuildStageExecutionResult> stages,
            List<string> errors,
            Action<long?> trackPeak,
            CancellationToken ct,
            string? extraJniLibsDir = null)
        {
            var graph = AndroidBuildToolchainService.BuildDependencyGraph;
            string dexDir = Path.Combine(fixtureOutDir, "dex");
            RecreateDirectoryClean(dexDir);
            var classFiles = Directory.EnumerateFiles(classesDir, "*.class", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Stage 4: Official D8 DEX compilation
            var stD8 = Stopwatch.StartNew();
            string d8Target = tc.DexCompilerD8.ExecutablePath!;
            string d8Exe;
            string d8Args;
            if (d8Target.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(tc.JdkJava?.ExecutablePath))
            {
                d8Exe = tc.JdkJava.ExecutablePath;
                d8Args = $"-Xmx{jvmHeapMb}m -cp \"{d8Target}\" com.android.tools.r8.D8 --min-api {DefaultMinSdkVersion} --lib \"{tc.AndroidPlatformJar.ExecutablePath}\" --output \"{dexDir}\" {string.Join(" ", classFiles.Select(c => $"\"{c}\""))}";
            }
            else
            {
                d8Exe = d8Target;
                d8Args = $"--min-api {DefaultMinSdkVersion} --lib \"{tc.AndroidPlatformJar.ExecutablePath}\" --output \"{dexDir}\" {string.Join(" ", classFiles.Select(c => $"\"{c}\""))}";
            }

            var d8Res = await _processRunner(d8Exe, d8Args, timeout, ct).ConfigureAwait(false);
            stD8.Stop();
            trackPeak(d8Res.PeakWorkingSetBytes);
            string dexPath = Path.Combine(dexDir, "classes.dex");

            if (d8Res.Status != ProcessExecutionStatus.Success || d8Res.ExitCode != 0 || !File.Exists(dexPath))
            {
                string err = !File.Exists(dexPath) && d8Res.ExitCode == 0
                    ? "d8 exited 0 but classes.dex was not generated."
                    : $"d8 DEX compilation failed (exit={d8Res.ExitCode}): {d8Res.Stderr.Trim()}";
                errors.Add(err);
                stages.Add(new BuildStageExecutionResult(BuildStageId.DexCompilation, BuildStageStatus.Failed, graph[BuildStageId.DexCompilation], d8Res.ExitCode, stD8.ElapsedMilliseconds, err, d8Res.PeakWorkingSetBytes));
                stages.Add(new BuildStageExecutionResult(BuildStageId.ApkPackaging, BuildStageStatus.Blocked, graph[BuildStageId.ApkPackaging], null, 0, "Blocked by DexCompilation failure."));
                stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Blocked, graph[BuildStageId.DevelopmentSigning], null, 0, "Blocked by ApkPackaging."));
                return (BuildStageStatus.Failed, false, null);
            }
            stages.Add(new BuildStageExecutionResult(BuildStageId.DexCompilation, BuildStageStatus.Succeeded, graph[BuildStageId.DexCompilation], 0, stD8.ElapsedMilliseconds, $"Generated classes.dex ({new FileInfo(dexPath).Length} B) via official d8.", d8Res.PeakWorkingSetBytes));

            // Stage 5: Official AAPT2 Link (+ optional res compile) + Deterministic DEX Merge + ZipAlign
            var stAapt = Stopwatch.StartNew();
            long? pkgPeak = null;
            string resFlatArg = string.Empty;
            if (Directory.Exists(resDir) && Directory.EnumerateFiles(resDir, "*", SearchOption.AllDirectories).Any())
            {
                string resFlatZip = Path.Combine(fixtureOutDir, "compiled-res.zip");
                var compRes = await _processRunner(tc.ResourceCompilerAapt2.ExecutablePath!, $"compile --dir \"{resDir}\" -o \"{resFlatZip}\"", timeout, ct).ConfigureAwait(false);
                trackPeak(compRes.PeakWorkingSetBytes);
                if (compRes.PeakWorkingSetBytes.HasValue) pkgPeak = Math.Max(pkgPeak ?? 0, compRes.PeakWorkingSetBytes.Value);
                if (compRes.Status != ProcessExecutionStatus.Success || compRes.ExitCode != 0)
                {
                    stAapt.Stop();
                    errors.Add($"aapt2 compile failed (exit={compRes.ExitCode}): {compRes.Stderr.Trim()}");
                    stages.Add(new BuildStageExecutionResult(BuildStageId.ApkPackaging, BuildStageStatus.Failed, graph[BuildStageId.ApkPackaging], compRes.ExitCode, stAapt.ElapsedMilliseconds, errors[^1], pkgPeak));
                    stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Blocked, graph[BuildStageId.DevelopmentSigning], null, 0, "Blocked by ApkPackaging failure."));
                    return (BuildStageStatus.Failed, false, null);
                }
                resFlatArg = $"\"{resFlatZip}\"";
            }

            string unalignedApk = Path.Combine(fixtureOutDir, $"{fixtureName}-unaligned.apk");
            string alignedApk = Path.Combine(fixtureOutDir, $"{fixtureName}-aligned.apk");
            string targetApi = tc.SelectedPlatformApi ?? "34";
            string aaptArgs = $"link -I \"{tc.AndroidPlatformJar.ExecutablePath}\" --manifest \"{manifestPath}\" --min-sdk-version {DefaultMinSdkVersion} --target-sdk-version {targetApi} -o \"{unalignedApk}\" {resFlatArg}".Trim();
            var aaptRes = await _processRunner(tc.ResourceCompilerAapt2.ExecutablePath!, aaptArgs, timeout, ct).ConfigureAwait(false);
            trackPeak(aaptRes.PeakWorkingSetBytes);
            if (aaptRes.PeakWorkingSetBytes.HasValue) pkgPeak = Math.Max(pkgPeak ?? 0, aaptRes.PeakWorkingSetBytes.Value);

            if (aaptRes.Status != ProcessExecutionStatus.Success || aaptRes.ExitCode != 0 || !File.Exists(unalignedApk))
            {
                stAapt.Stop();
                errors.Add($"aapt2 link failed (exit={aaptRes.ExitCode}): {aaptRes.Stderr.Trim()}");
                stages.Add(new BuildStageExecutionResult(BuildStageId.ApkPackaging, BuildStageStatus.Failed, graph[BuildStageId.ApkPackaging], aaptRes.ExitCode, stAapt.ElapsedMilliseconds, errors[^1], pkgPeak));
                stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Blocked, graph[BuildStageId.DevelopmentSigning], null, 0, "Blocked by ApkPackaging failure."));
                return (BuildStageStatus.Failed, false, null);
            }

            bool isRealZip = TryMergeDexIntoApkZip(unalignedApk, dexDir, extraJniLibsDir);
            string apkForSigning = unalignedApk;
            if (isRealZip && tc.ZipAlign?.State == CapabilityState.Available && !string.IsNullOrWhiteSpace(tc.ZipAlign.ExecutablePath))
            {
                var zaRes = await _processRunner(tc.ZipAlign.ExecutablePath, $"-f -p 4 \"{unalignedApk}\" \"{alignedApk}\"", timeout, ct).ConfigureAwait(false);
                trackPeak(zaRes.PeakWorkingSetBytes);
                if (zaRes.PeakWorkingSetBytes.HasValue) pkgPeak = Math.Max(pkgPeak ?? 0, zaRes.PeakWorkingSetBytes.Value);
                if (zaRes.Status != ProcessExecutionStatus.Success || zaRes.ExitCode != 0 || !File.Exists(alignedApk))
                {
                    stAapt.Stop();
                    errors.Add($"zipalign failed (exit={zaRes.ExitCode}): {zaRes.Stderr.Trim()}");
                    stages.Add(new BuildStageExecutionResult(BuildStageId.ApkPackaging, BuildStageStatus.Failed, graph[BuildStageId.ApkPackaging], zaRes.ExitCode, stAapt.ElapsedMilliseconds, errors[^1], pkgPeak));
                    stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Blocked, graph[BuildStageId.DevelopmentSigning], null, 0, "Blocked by zipalign failure."));
                    return (BuildStageStatus.Failed, false, null);
                }
                apkForSigning = alignedApk;
            }
            stAapt.Stop();
            stages.Add(new BuildStageExecutionResult(BuildStageId.ApkPackaging, BuildStageStatus.Succeeded, graph[BuildStageId.ApkPackaging], 0, stAapt.ElapsedMilliseconds, $"Packaged & aligned {Path.GetFileName(apkForSigning)} ({new FileInfo(apkForSigning).Length} B) via aapt2 + zipalign.", pkgPeak));

            // Stage 6: Development Keystore (keytool) + Official APK Sign & Verify (apksigner)
            var stSign = Stopwatch.StartNew();
            long? signPeak = null;
            string ksDir = Path.Combine(sharedWorkDir, ".keystore");
            Directory.CreateDirectory(ksDir);
            string ksPath = Path.Combine(ksDir, "qa-dev-debug.p12");
            const string devPass = "android_qa_ephemeral_dev";

            if (!File.Exists(ksPath))
            {
                string ktArgs = $"-genkeypair -noprompt -keystore \"{ksPath}\" -storetype PKCS12 -alias {BuildCache.QaKeystoreAlias} -keyalg RSA -keysize 2048 -validity 365 -dname \"CN=AndroidSyncControl QA, O=Development, C=US\" -storepass {devPass} -keypass {devPass}";
                var ktRes = await _processRunner(tc.Keytool.ExecutablePath!, ktArgs, timeout, ct).ConfigureAwait(false);
                trackPeak(ktRes.PeakWorkingSetBytes);
                if (ktRes.PeakWorkingSetBytes.HasValue) signPeak = Math.Max(signPeak ?? 0, ktRes.PeakWorkingSetBytes.Value);
                if (ktRes.Status != ProcessExecutionStatus.Success || ktRes.ExitCode != 0)
                {
                    stSign.Stop();
                    errors.Add($"keytool failed generating development keystore (exit={ktRes.ExitCode}).");
                    stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Failed, graph[BuildStageId.DevelopmentSigning], ktRes.ExitCode, stSign.ElapsedMilliseconds, errors[^1], signPeak));
                    return (BuildStageStatus.Failed, false, null);
                }
            }

            string signedApk = Path.Combine(fixtureOutDir, $"{fixtureName}-debug-signed.apk");
            string signerTarget = tc.ApkSigner.ExecutablePath!;
            string signExe;
            string signArgs;
            string verifyArgs;
            if (signerTarget.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(tc.JdkJava?.ExecutablePath))
            {
                signExe = tc.JdkJava.ExecutablePath;
                signArgs = $"-Xmx{jvmHeapMb}m -jar \"{signerTarget}\" sign --ks \"{ksPath}\" --ks-type PKCS12 --ks-key-alias {BuildCache.QaKeystoreAlias} --ks-pass pass:{devPass} --key-pass pass:{devPass} --v1-signing-enabled true --v2-signing-enabled true --out \"{signedApk}\" \"{apkForSigning}\"";
                verifyArgs = $"-Xmx{jvmHeapMb}m -jar \"{signerTarget}\" verify --print-certs --verbose \"{signedApk}\"";
            }
            else
            {
                signExe = signerTarget;
                signArgs = $"sign --ks \"{ksPath}\" --ks-key-alias {BuildCache.QaKeystoreAlias} --ks-pass pass:{devPass} --key-pass pass:{devPass} --out \"{signedApk}\" \"{apkForSigning}\"";
                verifyArgs = $"verify --print-certs --verbose \"{signedApk}\"";
            }

            var signRes = await _processRunner(signExe, signArgs, timeout, ct).ConfigureAwait(false);
            trackPeak(signRes.PeakWorkingSetBytes);
            if (signRes.PeakWorkingSetBytes.HasValue) signPeak = Math.Max(signPeak ?? 0, signRes.PeakWorkingSetBytes.Value);

            if (signRes.Status != ProcessExecutionStatus.Success || signRes.ExitCode != 0 || !File.Exists(signedApk))
            {
                stSign.Stop();
                errors.Add($"apksigner sign failed (exit={signRes.ExitCode}): {signRes.Stderr.Trim()}");
                stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Failed, graph[BuildStageId.DevelopmentSigning], signRes.ExitCode, stSign.ElapsedMilliseconds, errors[^1], signPeak));
                return (BuildStageStatus.Failed, false, null);
            }

            var verRes = await _processRunner(signExe, verifyArgs, timeout, ct).ConfigureAwait(false);
            trackPeak(verRes.PeakWorkingSetBytes);
            if (verRes.PeakWorkingSetBytes.HasValue) signPeak = Math.Max(signPeak ?? 0, verRes.PeakWorkingSetBytes.Value);
            stSign.Stop();

            if (verRes.Status != ProcessExecutionStatus.Success || verRes.ExitCode != 0)
            {
                errors.Add($"apksigner verify failed (exit={verRes.ExitCode}): {verRes.Stderr.Trim()}");
                stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Failed, graph[BuildStageId.DevelopmentSigning], verRes.ExitCode, stSign.ElapsedMilliseconds, errors[^1], signPeak));
                return (BuildStageStatus.Failed, false, null);
            }

            var certMatch = CertSha256Regex.Match(verRes.Stdout);
            string? certSha = certMatch.Success ? certMatch.Groups["hex"].Value.ToLowerInvariant() : null;
            stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, BuildStageStatus.Succeeded, graph[BuildStageId.DevelopmentSigning], 0, stSign.ElapsedMilliseconds,
                $"Signed & verified {Path.GetFileName(signedApk)} ({new FileInfo(signedApk).Length} B) via official apksigner (cert={certSha?[..16] ?? "verified"}...).", signPeak));
            return (BuildStageStatus.Succeeded, true, certSha);
        }

        private static List<BuildArtifactDigest> CollectOutputDigests(string fixtureOutDir, string fixtureName, List<string> classFiles)
        {
            var digests = new List<BuildArtifactDigest>(classFiles.Count + 2);
            foreach (string cf in classFiles)
            {
                string rel = Path.GetRelativePath(fixtureOutDir, cf);
                digests.Add(new BuildArtifactDigest(rel, new FileInfo(cf).Length, SnapshotIntegrityManager.ComputeFileSha256(cf)));
            }
            string dexFile = Path.Combine(fixtureOutDir, "dex", "classes.dex");
            if (File.Exists(dexFile))
            {
                digests.Add(new BuildArtifactDigest(Path.GetRelativePath(fixtureOutDir, dexFile), new FileInfo(dexFile).Length, SnapshotIntegrityManager.ComputeFileSha256(dexFile)));
            }
            string signedApkPath = Path.Combine(fixtureOutDir, $"{fixtureName}-debug-signed.apk");
            if (File.Exists(signedApkPath))
            {
                digests.Add(new BuildArtifactDigest(Path.GetRelativePath(fixtureOutDir, signedApkPath), new FileInfo(signedApkPath).Length, SnapshotIntegrityManager.ComputeFileSha256(signedApkPath)));
            }
            return digests;
        }

        private static FixtureBuildReport BuildCacheHitReport(
            string fixtureName, string fullFixtureDir, string declaredPackage,
            string inputContentHash, string toolchainSig,
            bool serialLowMem, int jvmHeapMb, int aidlCount,
            BuildCacheManifest cachedManifest,
            List<BuildStageExecutionResult> stages, List<string> warnings, List<string> errors,
            BuildResourceAdmissionPlan buildAdmission, Stopwatch sw)
        {
            var graph = AndroidBuildToolchainService.BuildDependencyGraph;
            var cachedOutputs = cachedManifest.Outputs;
            long totalBytes = cachedOutputs.Sum(o => o.SizeBytes);
            bool hasApk = cachedOutputs.Any(o => o.RelativePath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase));

            stages.Add(new BuildStageExecutionResult(BuildStageId.AidlGeneration, aidlCount == 0 ? BuildStageStatus.Skipped : BuildStageStatus.Cached, graph[BuildStageId.AidlGeneration], 0, 0, "Content-addressed cache hit."));
            stages.Add(new BuildStageExecutionResult(BuildStageId.JavaCompilation, BuildStageStatus.Cached, graph[BuildStageId.JavaCompilation], 0, 0, $"Content-addressed cache hit ({cachedOutputs.Count} verified outputs)."));
            stages.Add(new BuildStageExecutionResult(BuildStageId.DexCompilation, hasApk ? BuildStageStatus.Cached : BuildStageStatus.Blocked, graph[BuildStageId.DexCompilation], null, 0, hasApk ? "Cached." : "Build Tools unavailable."));
            stages.Add(new BuildStageExecutionResult(BuildStageId.ApkPackaging, hasApk ? BuildStageStatus.Cached : BuildStageStatus.Blocked, graph[BuildStageId.ApkPackaging], null, 0, hasApk ? "Cached." : "Build Tools unavailable."));
            stages.Add(new BuildStageExecutionResult(BuildStageId.DevelopmentSigning, hasApk ? BuildStageStatus.Cached : BuildStageStatus.Blocked, graph[BuildStageId.DevelopmentSigning], null, 0, hasApk ? "Cached verified development APK." : "Build Tools unavailable."));

            sw.Stop();
            return new FixtureBuildReport(
                FixtureName: fixtureName,
                FixtureRootPath: fullFixtureDir,
                DeclaredPackageName: declaredPackage,
                PackageOwnershipVerified: true,
                CompilationStatus: BuildStageStatus.Cached,
                PackagingStatus: hasApk ? BuildStageStatus.Cached : BuildStageStatus.Blocked,
                InstrumentationStatus: BuildStageStatus.NotTested,
                IncrementalCacheHit: true,
                StaleCacheDetected: false,
                InputContentHash: inputContentHash,
                ToolchainSignature: toolchainSig,
                LowResourceSerialModeActive: serialLowMem,
                JvmMaxHeapMbApplied: jvmHeapMb,
                Stages: stages.AsReadOnly(),
                VerifiedOutputs: cachedOutputs,
                OutputTotalBytes: totalBytes,
                Warnings: warnings.AsReadOnly(),
                Errors: errors.AsReadOnly(),
                BuiltAtUtc: DateTimeOffset.UtcNow,
                TotalDurationMs: sw.ElapsedMilliseconds,
                DevelopmentSignatureVerified: cachedManifest.DevelopmentSignatureVerified,
                SignerCertificateSha256: cachedManifest.SignerCertificateSha256,
                SubprocessPeakWorkingSetBytes: 0,
                BuildAdmission: buildAdmission);
        }

        private static bool TryMergeDexIntoApkZip(string apkPath, string dexDir, string? extraJniLibsDir = null)
        {
            try
            {
                using var archive = ZipFile.Open(apkPath, ZipArchiveMode.Update);
                foreach (string dexFile in Directory.EnumerateFiles(dexDir, "classes*.dex").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string entryName = Path.GetFileName(dexFile);
                    archive.GetEntry(entryName)?.Delete();
                    var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var dst = entry.Open();
                    using var src = File.OpenRead(dexFile);
                    src.CopyTo(dst);
                }

                if (!string.IsNullOrWhiteSpace(extraJniLibsDir) && Directory.Exists(extraJniLibsDir))
                {
                    foreach (string soFile in Directory.EnumerateFiles(extraJniLibsDir, "*.so", SearchOption.AllDirectories)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        string rel = Path.GetRelativePath(extraJniLibsDir, soFile).Replace('\\', '/');
                        string entryName = $"lib/{rel}";
                        archive.GetEntry(entryName)?.Delete();
                        var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
                        entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
                        using var dst = entry.Open();
                        using var src = File.OpenRead(soFile);
                        src.CopyTo(dst);
                    }
                }
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        private static string? ParseManifestPackageName(string manifestPath, out string? error)
        {
            try
            {
                var doc = XDocument.Load(manifestPath);
                string? pkg = doc.Root?.Attribute("package")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(pkg))
                {
                    error = "AndroidManifest.xml missing 'package' attribute on <manifest>.";
                    return null;
                }
                error = null;
                return pkg;
            }
            catch (Exception ex)
            {
                error = $"Failed to parse AndroidManifest.xml: {ex.Message}";
                return null;
            }
        }

        private static void RecreateDirectoryClean(string dir)
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);
        }

        internal static FixtureBuildReport BuildAbortReport(
            string name, string root, string? pkg, bool owned,
            BuildStageStatus comp, BuildStageStatus pkgSt, bool lowRes, int xmx,
            List<BuildStageExecutionResult> stages, List<string> warnings, List<string> errors, long ms,
            BuildResourceAdmissionPlan? admission)
            => new(name, root, pkg, owned, comp, pkgSt, BuildStageStatus.NotTested, false, false, string.Empty, string.Empty,
                lowRes, xmx, stages.AsReadOnly(), Array.Empty<BuildArtifactDigest>(), 0, warnings.AsReadOnly(), errors.AsReadOnly(),
                DateTimeOffset.UtcNow, ms, BuildAdmission: admission);
    }
}
