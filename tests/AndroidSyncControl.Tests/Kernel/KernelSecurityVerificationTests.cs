using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Monitoring;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Kernel
{
    /// <summary>
    /// Host-side combinatorial correctness, DAG dependency, conflict detection, incremental caching,
    /// and read-only real image verification tests for L3.6 KernelSecurityVerificationEngine.
    /// Live Guest SELinux getenforce / Verified Boot runtime probes remain BLOCKED / NOT TESTED while Host Admission rejects AVD startup.
    /// </summary>
    public sealed class KernelSecurityVerificationTests
    {
        private readonly ITestOutputHelper _output;

        public KernelSecurityVerificationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static void WriteBzImage(string path, string version)
        {
            byte[] buf = new byte[4096];
            buf[0x1FE] = 0x55; buf[0x1FF] = 0xAA;
            buf[0x202] = (byte)'H'; buf[0x203] = (byte)'d'; buf[0x204] = (byte)'r'; buf[0x205] = (byte)'S';
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x206, 2), 0x020F);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x20E, 2), 0x0100);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x236, 2), 0x0001);
            byte[] vb = Encoding.ASCII.GetBytes(version + "\0");
            Array.Copy(vb, 0, buf, 0x300, Math.Min(vb.Length, 256));
            File.WriteAllBytes(path, buf);
        }

        private static void WriteExt4Header(string path)
        {
            byte[] buf = new byte[4096];
            buf[1080] = 0x53; buf[1081] = 0xEF;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1120, 4), 0x0040u);
            File.WriteAllBytes(path, buf);
        }

        private static void WriteGzipHeader(string path)
        {
            byte[] buf = new byte[1024];
            buf[0] = 0x1F; buf[1] = 0x8B; buf[2] = 0x08;
            File.WriteAllBytes(path, buf);
        }

        private static Task<ProcessExecutionResult> StubRunner(string exe, string args, TimeSpan t, CancellationToken ct)
        {
            if (args.Contains("-version"))
                return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android emulator version 37.3.10.0\n", string.Empty));
            if (args.Contains("-accel-check"))
                return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "accel:\n0\nWHPX usable\n", string.Empty));
            return Task.FromResult(new ProcessExecutionResult(ProcessExecutionStatus.Success, 0, "Android Debug Bridge version 1.0.41\n", string.Empty));
        }

        private static (string SdkDir, string ImgDir) CreateSecurityFixture(
            string root,
            bool withNonStockAux = false,
            bool withStandaloneSepolicy = true,
            string buildType = "userdebug",
            string debuggable = "1")
        {
            string sdkDir = Path.Combine(root, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            string imgDir = Path.Combine(sdkDir, "system-images", "android-33", "google_apis", "x86_64");
            Directory.CreateDirectory(imgDir);
            WriteExt4Header(Path.Combine(imgDir, "system.img"));
            WriteExt4Header(Path.Combine(imgDir, "vendor.img"));
            WriteGzipHeader(Path.Combine(imgDir, "ramdisk.img"));
            WriteBzImage(Path.Combine(imgDir, "kernel-ranchu"), "5.15.119-android13-8-00001-g1234");
            File.WriteAllText(Path.Combine(imgDir, "source.properties"),
                "Pkg.Revision=14\nPkg.Dependencies=emulator#34.2.16\nAndroidVersion.ApiLevel=33\nSystemImage.Abi=x86_64\nSystemImage.TagId=google_apis\nAddon.VendorDisplay=Google Inc.\n");
            File.WriteAllText(Path.Combine(imgDir, "advancedFeatures.ini"),
                "DynamicPartition = on\nVirtioWifi = on\nHostComposition = on\nVirtioSndCard = on\nVirtioInput = on\nVirtioVsockPipe = on\n");
            File.WriteAllText(Path.Combine(imgDir, "package.xml"), "<package/>");
            File.WriteAllText(Path.Combine(imgDir, "VerifiedBootParams.textproto"),
                $"major_version: 2\nparam: \"androidboot.vbmeta.size=6592\"\nparam: \"androidboot.vbmeta.hash_alg=sha256\"\nparam: \"androidboot.vbmeta.digest={new string('a', 64)}\"\n");
            File.WriteAllText(Path.Combine(imgDir, "build.prop"),
                $"ro.build.type={buildType}\nro.secure=1\nro.debuggable={debuggable}\n");

            if (withStandaloneSepolicy)
                File.WriteAllBytes(Path.Combine(imgDir, "sepolicy"), new byte[256]);
            if (withNonStockAux)
                File.WriteAllBytes(Path.Combine(imgDir, "ramdisk.img.stock"), new byte[1024]);

            return (sdkDir, imgDir);
        }

        [Fact]
        public void SecurityDecision_CombinatorialMatrix_MissingStaleConflictingUntrustedRuntimeUnknownAndFullVerified()
        {
            var now = DateTimeOffset.UtcNow;

            static SecurityEvidenceRecord Ev(
                string id,
                SecurityEvidenceType type,
                string val,
                DateTimeOffset ts,
                MetricAvailability avail = MetricAvailability.Available,
                EvidenceTrustLevel trust = EvidenceTrustLevel.HostInspectedArtifact,
                EvidenceScope scope = EvidenceScope.StaticHost,
                EvidenceVerificationMethod method = EvidenceVerificationMethod.BinaryHeaderInspection)
                => new(id, "TestSource", type, val, method, ts, avail, trust, scope);

            List<SecurityEvidenceRecord> BuildCleanBaseline(DateTimeOffset ts, bool liveEnforcing) => new()
            {
                Ev("prov", SecurityEvidenceType.ImageProvenance, "VerifiedOfficialImage", ts),
                Ev("int", SecurityEvidenceType.ArtifactCryptographicHash, "SHA256Match:abcd...", ts, trust: EvidenceTrustLevel.CryptographicallyVerified, method: EvidenceVerificationMethod.CryptographicSha256),
                Ev("avb", SecurityEvidenceType.VerifiedBootMetadata, "AVB_v2:alg=sha256:digest=aaaa...", ts, trust: EvidenceTrustLevel.CryptographicallyVerified, method: EvidenceVerificationMethod.CryptographicSha256),
                Ev("bp", SecurityEvidenceType.BuildSecurityProperties, "type=user;ro.secure=1;ro.debuggable=0", ts, trust: EvidenceTrustLevel.SelfDeclaredMetadata, method: EvidenceVerificationMethod.DeclaredMetadataParse),
                Ev("pol", SecurityEvidenceType.SelinuxPolicyAvailability, "StandaloneSepolicyPresent(256B)", ts),
                Ev("perm", SecurityEvidenceType.PermissionIsolation, "Allowed:com.androidsynccontrol.qa.binder/.AuthorizedBinderService", ts),
                liveEnforcing
                    ? Ev("rt", SecurityEvidenceType.SelinuxRuntimeEnforcement, "Enforcing", ts, MetricAvailability.Available, EvidenceTrustLevel.LiveRuntimeVerified, EvidenceScope.RuntimeGuest, EvidenceVerificationMethod.LiveGuestRuntimeProbe)
                    : Ev("rt", SecurityEvidenceType.SelinuxRuntimeEnforcement, "<not_executed>", ts, MetricAvailability.Unavailable, EvidenceTrustLevel.Unverified, EvidenceScope.RuntimeGuest, EvidenceVerificationMethod.LiveGuestRuntimeProbe),
            };

            // 1. All fresh, trusted static + live Enforcing runtime -> Verified
            var rFull = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", BuildCleanBaseline(now, liveEnforcing: true), evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Verified, rFull.OverallDecision);
            Assert.Equal(SecurityDecisionStatus.Verified, rFull.StaticSecurityDecision);
            Assert.Equal(SecurityDecisionStatus.Verified, rFull.RuntimeSecurityDecision);
            Assert.Empty(rFull.Conflicts);

            // 2. All static Verified, Runtime SELinux NotTested -> Overall MUST be NotTested (static NEVER replaces runtime!)
            var rStaticOnly = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", BuildCleanBaseline(now, liveEnforcing: false), evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Verified, rStaticOnly.StaticSecurityDecision);
            Assert.Equal(SecurityDecisionStatus.NotTested, rStaticOnly.RuntimeSecurityDecision);
            Assert.Equal(SecurityDecisionStatus.NotTested, rStaticOnly.OverallDecision);

            // 3. Missing evidence -> Unknown (never Verified)
            var missingList = BuildCleanBaseline(now, liveEnforcing: true).Where(e => e.EvidenceId != "avb" && e.EvidenceId != "pol").ToList();
            var rMissing = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", missingList, evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Unknown, rMissing.OverallDecision);

            // 4. Stale evidence (> 5 min old) -> Unknown & StaleEvidenceIds populated
            var staleTs = now - TimeSpan.FromMinutes(10);
            var rStale = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", BuildCleanBaseline(staleTs, liveEnforcing: true), maxEvidenceAge: TimeSpan.FromMinutes(5), evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Unknown, rStale.OverallDecision);
            Assert.NotEmpty(rStale.StaleEvidenceIds);

            // 5. Conflicting evidence: AVB v2 + hardened build.prop vs ModifiedOrUnknownProvenance (provenance anomaly — does NOT short-circuit ArtifactIntegrity as Failed, reports Conflicting!)
            var conflictProv = BuildCleanBaseline(now, liveEnforcing: false);
            conflictProv[0] = Ev("prov", SecurityEvidenceType.ImageProvenance, "ModifiedOrUnknownProvenance (non-stock: ramdisk.img.stock)", now, trust: EvidenceTrustLevel.Unverified);
            var rConfProv = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", conflictProv, evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Conflicting, rConfProv.OverallDecision);
            Assert.Contains(rConfProv.Conflicts, c => c.ConflictCode == "CONFLICT_AVB_VS_PROVENANCE");
            Assert.Contains(rConfProv.Conflicts, c => c.ConflictCode == "CONFLICT_USER_BUILD_VS_MODIFIED_ARTIFACTS");
            Assert.Equal(SecurityDecisionStatus.Unknown, rConfProv.NodeEvaluations.Single(n => n.NodeId == SecurityNodeId.ImageProvenance).Status);

            // 5b. SelfDeclaredMetadata AVB MUST NEVER yield Verified!
            var selfDeclOnly = BuildCleanBaseline(now, liveEnforcing: true);
            selfDeclOnly[2] = Ev("avb", SecurityEvidenceType.VerifiedBootMetadata, "AVB_v2:alg=sha256:digest=aaaa...", now, trust: EvidenceTrustLevel.SelfDeclaredMetadata, method: EvidenceVerificationMethod.DeclaredMetadataParse);
            var rSelfDecl = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", selfDeclOnly, evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Unknown, rSelfDecl.NodeEvaluations.Single(n => n.NodeId == SecurityNodeId.KernelSecurityCapability).Status);
            Assert.NotEqual(SecurityDecisionStatus.Verified, rSelfDecl.OverallDecision);

            // 6. Conflicting evidence: SELinux runtime Permissive vs expected Enforcing
            var conflictSelinux = BuildCleanBaseline(now, liveEnforcing: true);
            conflictSelinux[^1] = Ev("rt", SecurityEvidenceType.SelinuxRuntimeEnforcement, "Permissive", now, MetricAvailability.Available, EvidenceTrustLevel.LiveRuntimeVerified, EvidenceScope.RuntimeGuest, EvidenceVerificationMethod.LiveGuestRuntimeProbe);
            var rConfSe = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", conflictSelinux, evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Conflicting, rConfSe.OverallDecision);
            Assert.Contains(rConfSe.Conflicts, c => c.ConflictCode == "CONFLICT_SELINUX_RUNTIME_NON_ENFORCING");

            // 7. Conflicting evidence: AVB declared vs cryptographic SHA-256 mismatch
            var conflictSha = BuildCleanBaseline(now, liveEnforcing: false);
            conflictSha[1] = Ev("int", SecurityEvidenceType.ArtifactCryptographicHash, "SHA256Mismatch(actual=1111...,expected=2222...)", now, trust: EvidenceTrustLevel.Untrusted, method: EvidenceVerificationMethod.CryptographicSha256);
            var rConfSha = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", conflictSha, evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Conflicting, rConfSha.OverallDecision);
            Assert.Contains(rConfSha.Conflicts, c => c.ConflictCode == "CONFLICT_AVB_VS_SHA256_MISMATCH");

            // 8. Pure Artifact Integrity Failure (no AVB conflict) -> Failed + downstream short-circuit + exact root cause attribution
            var pureIntFail = BuildCleanBaseline(now, liveEnforcing: false).Where(e => e.EvidenceId != "avb").ToList();
            pureIntFail[1] = Ev("int", SecurityEvidenceType.ArtifactCryptographicHash, "HeadersInvalid", now, trust: EvidenceTrustLevel.Untrusted);
            var rIntFail = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", pureIntFail, evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Failed, rIntFail.OverallDecision);
            Assert.Equal(SecurityNodeId.ArtifactIntegrity, rIntFail.PrimaryRootCauseNode);
            Assert.Contains(SecurityNodeId.KernelSecurityCapability, rIntFail.ShortCircuitedNodes);
            Assert.Contains(SecurityNodeId.SelinuxPolicyAvailability, rIntFail.ShortCircuitedNodes);

            // 9. Unauthorized permission access -> Blocked (dominates even when all other 5 nodes are Verified — zero averaging!)
            var blockedPerm = BuildCleanBaseline(now, liveEnforcing: true);
            blockedPerm[5] = Ev("perm", SecurityEvidenceType.PermissionIsolation, "Denied: unauthorized third-party target", now, trust: EvidenceTrustLevel.Untrusted);
            var rBlocked = KernelSecurityVerificationEngine.EvaluateEvidenceDecision("img", blockedPerm, evaluationTimeUtc: now);
            Assert.Equal(SecurityDecisionStatus.Blocked, rBlocked.OverallDecision);
            Assert.Equal(SecurityNodeId.PermissionIsolation, rBlocked.PrimaryRootCauseNode);
        }

        [Fact]
        public async Task SecurityEngine_IncrementalDependencyInvalidationHashMismatchAndPermissionIsolation()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_006_inc_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir) = CreateSecurityFixture(tempDir);
                var storageMgr = new SnapshotIntegrityManager();
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                using var sdk = new AndroidSdkDiscoveryService(policy, processRunnerOverride: StubRunner, hostArchitectureOverride: Architecture.X64);
                using var kSvc = new KernelImageVerificationService(storageMgr, sdk);
                using var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk);
                using var fsSvc = new GuestFilesystemCompatibilityService(storageMgr, dSvc, sdk);
                using var sec = new KernelSecurityVerificationEngine(storageMgr, kSvc, dSvc, fsSvc, sdk);

                // 1. Cold run: all 6 nodes computed; SelfDeclaredMetadata AVB MUST remain Unknown (not Verified!)
                var rCold = await sec.EvaluateSystemImageAsync(imgDir);
                Assert.Equal(6, rCold.RecomputedNodes.Count);
                Assert.Empty(rCold.ReusedNodes);
                Assert.Equal(SecurityDecisionStatus.Unknown, rCold.StaticSecurityDecision);
                Assert.Equal(SecurityDecisionStatus.Unknown, rCold.NodeEvaluations.Single(n => n.NodeId == SecurityNodeId.KernelSecurityCapability).Status);
                Assert.Equal(SecurityDecisionStatus.NotTested, rCold.RuntimeSecurityDecision);
                Assert.Equal(SecurityDecisionStatus.Unknown, rCold.OverallDecision);

                // 2. Cached run: 0 recomputed, 6 reused
                var rCached = await sec.EvaluateSystemImageAsync(imgDir);
                Assert.Empty(rCached.RecomputedNodes);
                Assert.Equal(6, rCached.ReusedNodes.Count);

                // 3. Change ONLY PermissionIsolation input -> ONLY 1 node recomputed, 5 reused!
                var rPermDenied = await sec.EvaluateSystemImageAsync(imgDir, new SecurityEvaluationOptions(
                    TargetBinderService: "com.thirdparty.app/.Service"));
                Assert.Single(rPermDenied.RecomputedNodes);
                Assert.Equal(SecurityNodeId.PermissionIsolation, rPermDenied.RecomputedNodes[0]);
                Assert.Equal(5, rPermDenied.ReusedNodes.Count);
                Assert.Equal(SecurityDecisionStatus.Blocked, rPermDenied.OverallDecision);
                Assert.Equal(SecurityNodeId.PermissionIsolation, rPermDenied.PrimaryRootCauseNode);

                // Restore authorized binder target -> again only 1 node recomputed
                var rPermRestored = await sec.EvaluateSystemImageAsync(imgDir);
                Assert.Single(rPermRestored.RecomputedNodes);
                Assert.Equal(5, rPermRestored.ReusedNodes.Count);

                // 4. Touch ONLY VerifiedBootParams.textproto -> ONLY KernelSecurityCapability + downstream SelinuxRuntimeEnforcement recomputed (2 nodes); 4 reused!
                string vbpPath = Path.Combine(imgDir, "VerifiedBootParams.textproto");
                File.SetLastWriteTimeUtc(vbpPath, DateTime.UtcNow.AddSeconds(5));
                var rVbpChanged = await sec.EvaluateSystemImageAsync(imgDir);
                Assert.Equal(2, rVbpChanged.RecomputedNodes.Count);
                Assert.Contains(SecurityNodeId.KernelSecurityCapability, rVbpChanged.RecomputedNodes);
                Assert.Contains(SecurityNodeId.SelinuxRuntimeEnforcement, rVbpChanged.RecomputedNodes);
                Assert.Equal(4, rVbpChanged.ReusedNodes.Count);

                // 5. Cryptographic SHA-256 mismatch against declared AVB -> Conflicting (cryptographic evidence catches tampering!)
                var rHashMismatch = await sec.EvaluateSystemImageAsync(imgDir, new SecurityEvaluationOptions(
                    ExpectedKernelSha256: new string('f', 64)));
                Assert.Equal(SecurityDecisionStatus.Conflicting, rHashMismatch.OverallDecision);
                Assert.Contains(rHashMismatch.Conflicts, c => c.ConflictCode == "CONFLICT_AVB_VS_SHA256_MISMATCH");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task SecurityEngine_ConcurrencyCancellationLowMemoryDeferralAndDiagnostics()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_006_conc_{Guid.NewGuid():N}");
            try
            {
                var (sdkDir, imgDir) = CreateSecurityFixture(tempDir, withNonStockAux: true, buildType: "user", debuggable: "0");
                var policy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir };
                var lowHost = new HostHardwareSnapshot(
                    "Windows 11", "X64", 12,
                    8L * 1024 * 1024 * 1024, 500L * 1024 * 1024,
                    new List<HostGpuAdapter> { new("Test GPU", "31.0", 4096L * 1024 * 1024, true, GpuClass.Discrete, true, IsDxgiVerified: true) },
                    new HostDiskInfo("C:\\", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024),
                    DateTimeOffset.UtcNow,
                    new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 500L * 1024 * 1024, 94),
                    new HostCpuInfo("X64", 6, 12, true));
                var whpx = new HypervisorCapabilityReport(HypervisorBackend.Whpx, true, false, true, "WHPX active", WhpxApiDllPresent: true);

                using var ctrl = new HostInfrastructureController(
                    Path.Combine(tempDir, "host.json"), tempDir,
                    hardwareProbeOverride: _ => Task.FromResult(lowHost),
                    hypervisorProbeOverride: _ => Task.FromResult(whpx));
                await ctrl.InitializeAsync();

                using var sdk = new AndroidSdkDiscoveryService(policy, hostController: ctrl, processRunnerOverride: StubRunner);
                using var kSvc = new KernelImageVerificationService(ctrl.StorageManager, sdk, ctrl);
                using var dSvc = new DeviceDriverCompatibilityService(kSvc, sdk, hostController: ctrl);
                using var fsSvc = new GuestFilesystemCompatibilityService(ctrl.StorageManager, dSvc, sdk, hostController: ctrl);
                using var sec = new KernelSecurityVerificationEngine(ctrl.StorageManager, kSvc, dSvc, fsSvc, sdk, hostController: ctrl);

                // 1. Cancellation
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sec.EvaluateSystemImageAsync(imgDir, ct: cts.Token));
                }

                // 2. Low-memory background deferral
                var deferred = await sec.EvaluateSystemImageAsync(imgDir, new SecurityEvaluationOptions(IsBackgroundOperation: true));
                Assert.True(deferred.BackgroundWorkDeferred);
                Assert.True(deferred.LowMemoryBackpressureActive);
                Assert.Equal(SecurityDecisionStatus.NotTested, deferred.OverallDecision);

                // 3. 24 concurrent evaluations -> single-flight (EvaluationsExecuted == 1)
                var tasks = Enumerable.Range(0, 24).Select(_ => sec.EvaluateSystemImageAsync(imgDir)).ToArray();
                var results = await Task.WhenAll(tasks);
                Assert.Equal(1, sec.EvaluationsExecuted);
                Assert.All(results, r => Assert.Equal(SecurityDecisionStatus.Conflicting, r.OverallDecision));

                // 4. RuntimeDiagnosticService surfaces L3_SEC_CONFLICT -> Blocked
                string avdHome = Path.Combine(tempDir, "avd");
                string avdData = Path.Combine(avdHome, "SecAvd.avd");
                Directory.CreateDirectory(avdData);
                string rootIni = Path.Combine(avdHome, "SecAvd.ini");
                File.WriteAllText(rootIni, $"path={avdData}\ntarget=android-33\n");
                File.WriteAllText(Path.Combine(avdData, "config.ini"), "abi.type=x86_64\nhw.ramSize=2048\nhw.cpu.ncore=2\nimage.sysdir.1=system-images/android-33/google_apis/x86_64/\n");

                var avdSvc = new AvdConfigurationService(sdk, ctrl);
                using var accel = new HardwareAccelerationVerifier(policy, new HypervisorCapabilityService(), sdk, avdSvc, processRunnerOverride: StubRunner, hypervisorProbeOverride: _ => Task.FromResult(whpx));
                using var vStor = new VirtualStorageService(ctrl.StorageManager, sdk, avdSvc, ctrl);
                using var gfx = new AdaptiveGraphicsService(policy, ctrl.Config.ResourcePolicy, ctrl, avdSvc, apiProbeOverride: () => new HostGraphicsApiSupport(true, true, true));
                using var diag = new RuntimeDiagnosticService(ctrl, sdk, avdSvc, accel, vStor, gfx, kernelVerifier: kSvc, driverCompatibility: dSvc, filesystemValidator: fsSvc, securityEngine: sec);

                var diagRep = await diag.RunDiagnosticsAsync(rootIni, forceRefresh: true);
                Assert.Equal(ReadinessState.Blocked, diagRep.KernelSecurityReadiness);
                Assert.Contains(diagRep.Findings, f => f.ErrorCode == "L3_SEC_CONFLICT");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task SecurityEngine_LiveHostRealSystemImagesAndBeforeAfterBenchmark()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"l3_006_live_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                using var ctrl = new HostInfrastructureController(Path.Combine(tempDir, "host-l306.json"), tempDir);
                await ctrl.InitializeAsync();

                // 1. Cold full evaluation across all installed SDK system images
                long tCold0 = Stopwatch.GetTimestamp();
                var reports = await ctrl.SecurityEngine.EvaluateAllInstalledSystemImagesAsync(new SecurityEvaluationOptions(ForceRefresh: true));
                double coldAllMs = Stopwatch.GetElapsedTime(tCold0).TotalMilliseconds;

                if (reports.Count > 0)
                {
                    string targetImg = reports[0].SystemImagePath;

                    // Measure Before (ForceRefresh full 6-node recompute) vs After (Cached 0-node & Incremental 1-node)
                    long tFull0 = Stopwatch.GetTimestamp();
                    var fullRep = await ctrl.SecurityEngine.EvaluateSystemImageAsync(targetImg, new SecurityEvaluationOptions(ForceRefresh: true));
                    double fullSingleMs = Stopwatch.GetElapsedTime(tFull0).TotalMilliseconds;

                    // 100-run cached evaluation + managed allocation
                    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                    long tCache0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < 100; i++)
                        await ctrl.SecurityEngine.EvaluateSystemImageAsync(targetImg);
                    double cachedMs = Stopwatch.GetElapsedTime(tCache0).TotalMilliseconds / 100.0;
                    long avgCachedAllocB = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / 100;

                    // Incremental re-evaluation (1 leaf node changed, 5 nodes reused — 20 iterations)
                    long tInc0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < 20; i++)
                    {
                        string svc = (i % 2 == 0)
                            ? "com.androidsynccontrol.qa.binder/.ServiceA"
                            : "com.androidsynccontrol.qa.binder/.ServiceB";
                        var incRep = await ctrl.SecurityEngine.EvaluateSystemImageAsync(targetImg, new SecurityEvaluationOptions(TargetBinderService: svc));
                        Assert.Single(incRep.RecomputedNodes);
                        Assert.Equal(5, incRep.ReusedNodes.Count);
                    }
                    double incMs = Stopwatch.GetElapsedTime(tInc0).TotalMilliseconds / 20.0;

                    // 24-way concurrent evaluation
                    long tConc0 = Stopwatch.GetTimestamp();
                    var concTasks = Enumerable.Range(0, 24).Select(_ => ctrl.SecurityEngine.EvaluateSystemImageAsync(targetImg)).ToArray();
                    await Task.WhenAll(concTasks);
                    double conc24Ms = Stopwatch.GetElapsedTime(tConc0).TotalMilliseconds;

                    _output.WriteLine($"[L3-006-BENCH] Images={reports.Count} | ColdAllMs={coldAllMs:F2} | FullSingleRecomputeMs={fullSingleMs:F3} | CachedMs={cachedMs:F4} | Incremental1NodeMs={incMs:F4} | AvgCachedAllocB={avgCachedAllocB} | Conc24Ms={conc24Ms:F3}");
                }

                foreach (var r in reports)
                {
                    Assert.NotEqual(SecurityDecisionStatus.Verified, r.RuntimeSecurityDecision);
                    Assert.True(r.RuntimeSecurityDecision is SecurityDecisionStatus.NotTested or SecurityDecisionStatus.Blocked);
                    _output.WriteLine($"[L3-006-LIVE] Path={r.SystemImagePath} | Overall={r.OverallDecision} | Static={r.StaticSecurityDecision} | Runtime={r.RuntimeSecurityDecision} | Conflicts={r.Conflicts.Count} | RootCause={r.RootCauseAttribution}");
                    foreach (var n in r.NodeEvaluations)
                        _output.WriteLine($"[L3-006-LIVE]   Node={n.NodeId} | Status={n.Status} | Trust={n.HighestTrustLevel} | ShortCircuit={n.ShortCircuited} | {n.Explanation}");
                    foreach (var c in r.Conflicts)
                        _output.WriteLine($"[L3-006-LIVE]   CONFLICT [{c.ConflictCode}] ({c.EvidenceIdA} vs {c.EvidenceIdB}): {c.Description}");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
