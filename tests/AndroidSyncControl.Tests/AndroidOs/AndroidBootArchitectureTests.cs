using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs.Boot;
using AndroidSyncControl.Infrastructure.AndroidOs.SystemImage;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Storage;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Kernel;
using AndroidSyncControl.Infrastructure.Virtualization;
using Xunit;

namespace AndroidSyncControl.Tests.AndroidOs
{
    /// <summary>
    /// Comprehensive 25-scenario deterministic test matrix for L4-003 Android Init &amp; Boot Architecture.
    /// Uses deterministic monotonic timestamps and project-owned synthetic fixtures.
    /// </summary>
    public sealed class AndroidBootArchitectureTests
    {
        internal static string CreateSyntheticBootImageDir(
            string rootDir,
            bool includeRamdisk = true,
            bool includeVendor = true,
            string? looseInitRcContent = null)
        {
            Directory.CreateDirectory(rootDir);

            File.WriteAllText(Path.Combine(rootDir, "source.properties"),
                "Pkg.Desc=Android SDK System Image\nPkg.Revision=12\nAndroidVersion.ApiLevel=33\nSystemImage.Abi=x86_64\nSystemImage.TagId=google_apis\nAddon.VendorDisplay=Google Inc.\n");
            File.WriteAllText(Path.Combine(rootDir, "package.xml"),
                "<ns2:repository><localPackage path=\"system-images;android-33;google_apis;x86_64\"/></ns2:repository>");
            File.WriteAllText(Path.Combine(rootDir, "VerifiedBootParams.textproto"),
                "major_version: 2\nparam: \"androidboot.vbmeta.hash_alg=sha256\"\nparam: \"androidboot.vbmeta.digest=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\"\n");
            File.WriteAllText(Path.Combine(rootDir, "advancedFeatures.ini"), "DynamicPartition = on\nVirtioInput = on\n");
            File.WriteAllText(Path.Combine(rootDir, "build.prop"),
                "ro.build.version.sdk=33\nro.system.build.version.sdk=33\nro.build.version.release=13\nro.build.type=userdebug\nro.build.tags=dev-keys\nro.product.cpu.abi=x86_64\nro.system.product.cpu.abilist=x86_64\nro.treble.enabled=true\nro.secure=1\nro.debuggable=1\n");

            byte[] bz = new byte[4096];
            bz[0x1FE] = 0x55; bz[0x1FF] = 0xAA;
            bz[0x202] = (byte)'H'; bz[0x203] = (byte)'d'; bz[0x204] = (byte)'r'; bz[0x205] = (byte)'S';
            BinaryPrimitives.WriteUInt16LittleEndian(bz.AsSpan(0x206, 2), 0x020F);
            BinaryPrimitives.WriteUInt16LittleEndian(bz.AsSpan(0x20E, 2), 0x0400);
            BinaryPrimitives.WriteUInt16LittleEndian(bz.AsSpan(0x236, 2), 0x0001);
            Encoding.ASCII.GetBytes("5.15.119-android13-8-00012-gabcdef (android-build@ab)").CopyTo(bz, 0x600);
            File.WriteAllBytes(Path.Combine(rootDir, "kernel-ranchu"), bz);

            byte[] gpt = new byte[4096];
            Encoding.ASCII.GetBytes("EFI PART").CopyTo(gpt, 512);
            File.WriteAllBytes(Path.Combine(rootDir, "system.img"), gpt);
            if (includeVendor) File.WriteAllBytes(Path.Combine(rootDir, "vendor.img"), gpt);

            if (includeRamdisk)
            {
                byte[] lz4 = new byte[512];
                lz4[0] = 0x04; lz4[1] = 0x22; lz4[2] = 0x4D; lz4[3] = 0x18;
                File.WriteAllBytes(Path.Combine(rootDir, "ramdisk.img"), lz4);
            }

            File.WriteAllBytes(Path.Combine(rootDir, "userdata.img"), new byte[4096]);

            if (looseInitRcContent is not null)
                File.WriteAllText(Path.Combine(rootDir, "init.rc"), looseInitRcContent);

            return rootDir;
        }

        internal static (AndroidBootVerificationService Service, IDisposable Cleanup) CreateBootStack(
            string tempRoot,
            HostInfrastructureController? hostCtrl = null,
            BootAdaptiveTimeoutPolicy? policy = null,
            int historyCap = BootTimelineReducer.DefaultHistoryCapacity)
        {
            string sdkDir = Path.Combine(tempRoot, "sdk");
            Directory.CreateDirectory(Path.Combine(sdkDir, "emulator"));
            File.WriteAllText(Path.Combine(sdkDir, "emulator", "emulator.exe"), "stub");
            Directory.CreateDirectory(Path.Combine(sdkDir, "platform-tools"));
            File.WriteAllText(Path.Combine(sdkDir, "platform-tools", "adb.exe"), "stub");

            var storage = new SnapshotIntegrityManager(new StoragePolicyConfig());
            var hv = new HypervisorCapabilityService();
            var sdk = new AndroidSdkDiscoveryService(new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = sdkDir }, hv, hostCtrl);
            var kernel = new KernelImageVerificationService(storage, sdk, hostCtrl);
            var drv = new DeviceDriverCompatibilityService(kernel, sdk, null, hostCtrl);
            var fs = new GuestFilesystemCompatibilityService(storage, drv, sdk, hostCtrl);
            var sysImg = new SystemImageCompatibilityService(sdk, kernel, drv, fs, hostCtrl);
            var boot = new AndroidBootVerificationService(sysImg, hostCtrl, policy, historyCap);

            return (boot, new CompositeDisposable(boot, sysImg, fs, drv, kernel, sdk));
        }

        private sealed class CompositeDisposable : IDisposable
        {
            private readonly IDisposable[] _items;
            public CompositeDisposable(params IDisposable[] items) => _items = items;
            public void Dispose() { foreach (var d in _items) { try { d.Dispose(); } catch { } } }
        }

        private const string ValidSampleInitRc = """
            import /init.environ.rc
            import /system/etc/init/hw/init.usb.rc

            on early-init
                start ueventd

            on boot
                class_start core

            on boot
                class_start main

            on property:sys.boot_completed=1
                bootchart stop

            service ueventd /system/bin/ueventd
                class core
                critical

            service servicemanager /system/bin/servicemanager
                class core
                requires ueventd

            service zygote /system/bin/app_process64
                class main
                requires servicemanager
            """;

        [Fact]
        public async Task Case01_06_07_ValidStaticBootConfig_RepeatedValidTriggers_AndDuplicateTriggerWarning()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_boot_c1_{Guid.NewGuid():N}");
            try
            {
                // Case 1 & 7: Valid static config with repeated valid 'on boot' triggers preserved in declaration order
                string imgDir = CreateSyntheticBootImageDir(Path.Combine(temp, "img_valid"), looseInitRcContent: ValidSampleInitRc);
                var (boot, cleanup) = CreateBootStack(temp);
                using (cleanup)
                {
                    var rep = await boot.EvaluateStaticBootReadinessAsync(imgDir);
                    Assert.Equal(BootVerificationStatus.Passed, rep.StaticCompatibility);
                    Assert.Equal(BootVerificationStatus.NotTested, rep.RuntimeEvidence);
                    Assert.Equal(BootVerificationStatus.NotTested, rep.BootCompletion);
                    Assert.True(rep.IsApprovedCleanBaseline);
                    Assert.Equal(2, rep.InitConfig.Imports.Count);
                    Assert.Equal(4, rep.InitConfig.Actions.Count);
                    Assert.Equal(3, rep.InitConfig.Services.Count);

                    // Repeated valid trigger preserved in declaration order
                    var bootActions = rep.InitConfig.Actions.Where(a => a.TriggerExpression == "boot").ToList();
                    Assert.Equal(2, bootActions.Count);
                    Assert.False(bootActions[0].IsRepeatedTrigger);
                    Assert.True(bootActions[1].IsRepeatedTrigger);
                    Assert.True(bootActions[1].DeclarationOrder > bootActions[0].DeclarationOrder);
                    Assert.Contains(rep.InitConfig.Actions, a => a.TriggerKind == InitTriggerKind.PropertyTrigger);

                    // Case 6: Duplicate identical trigger+command block emits warning
                    string dupInit = ValidSampleInitRc + "\non early-init\n    start ueventd\n";
                    string dupPath = Path.Combine(temp, "dup_init.rc");
                    File.WriteAllText(dupPath, dupInit);
                    var dupRep = await boot.EvaluateStaticBootReadinessAsync(imgDir, explicitInitRcPath: dupPath);
                    Assert.Contains(dupRep.Warnings, w => w.Contains("Duplicate identical trigger block", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task Case02_03_MissingRequiredArtifact_AndUnknownPackedPartitionAccessibility()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_boot_c23_{Guid.NewGuid():N}");
            try
            {
                // Case 2: Missing required ramdisk.img -> Failed / MissingRequiredArtifact
                string missingDir = CreateSyntheticBootImageDir(Path.Combine(temp, "img_noramdisk"), includeRamdisk: false);
                // Case 3: Official packed image without loose init.rc -> UnaccessibleInsidePartition (Unknown, NOT Missing!)
                string packedDir = CreateSyntheticBootImageDir(Path.Combine(temp, "img_packed"), includeRamdisk: true, looseInitRcContent: null);

                var (boot, cleanup) = CreateBootStack(temp);
                using (cleanup)
                {
                    var missRep = await boot.EvaluateStaticBootReadinessAsync(missingDir);
                    Assert.Equal(BootVerificationStatus.Failed, missRep.StaticCompatibility);
                    Assert.Equal(BootFailureClassification.MissingRequiredArtifact, missRep.FailureClassification);

                    // Explicit missing init.rc path -> Missing
                    var missInit = await boot.EvaluateStaticBootReadinessAsync(packedDir, explicitInitRcPath: Path.Combine(temp, "does_not_exist.rc"));
                    Assert.Equal(InitArtifactAccessStatus.Missing, missInit.InitConfig.AccessStatus);
                    Assert.Equal(BootVerificationStatus.Failed, missInit.StaticCompatibility);

                    // Packed official image -> UnaccessibleInsidePartition -> Unknown (NEVER reported as Missing!)
                    var packedRep = await boot.EvaluateStaticBootReadinessAsync(packedDir);
                    Assert.Equal(InitArtifactAccessStatus.UnaccessibleInsidePartition, packedRep.InitConfig.AccessStatus);
                    var initNode = packedRep.DependencyNodes.Single(n => n.NodeId == BootDependencyNodeId.InitConfiguration);
                    Assert.Equal(BootVerificationStatus.Unknown, initNode.Status);
                    Assert.Equal(BootVerificationStatus.Unknown, packedRep.StaticCompatibility);
                    Assert.NotEqual(BootFailureClassification.MissingRequiredArtifact, packedRep.FailureClassification);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task Case04_05_InvalidDependency_AndDependencyCycleDetection()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_boot_c45_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticBootImageDir(Path.Combine(temp, "img_base"));

                // Case 4: Service depends on nonexistent service
                string badDepPath = Path.Combine(temp, "bad_dep.rc");
                File.WriteAllText(badDepPath, "service svc_a /bin/a\n    requires nonexistent_daemon\n");

                // Case 5: Dependency cycle (svc_a -> svc_b -> svc_a)
                string cyclePath = Path.Combine(temp, "cycle.rc");
                File.WriteAllText(cyclePath,
                    "service svc_a /bin/a\n    requires svc_b\nservice svc_b /bin/b\n    requires svc_a\n");

                var (boot, cleanup) = CreateBootStack(temp);
                using (cleanup)
                {
                    var badRep = await boot.EvaluateStaticBootReadinessAsync(imgDir, explicitInitRcPath: badDepPath);
                    Assert.Equal(BootVerificationStatus.Failed, badRep.StaticCompatibility);
                    Assert.Equal(BootFailureClassification.DependencyInvalid, badRep.FailureClassification);

                    var cycRep = await boot.EvaluateStaticBootReadinessAsync(imgDir, explicitInitRcPath: cyclePath);
                    Assert.Equal(BootVerificationStatus.Failed, cycRep.StaticCompatibility);
                    Assert.Equal(BootFailureClassification.DependencyCycle, cycRep.FailureClassification);
                    Assert.Contains(cycRep.Errors, e => e.Contains("cycle", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public void Case08_09_10_11_StreamingTimeline_OutOfOrder_MissingMilestone_AdbNotBootCompleted_UnavailableRuntime()
        {
            var reducer = new BootTimelineReducer(historyCapacity: 64);

            // Case 11: Runtime evidence unavailable before any session starts
            var idleSnap = reducer.GetSnapshot();
            Assert.Equal(BootVerificationStatus.NotTested, idleSnap.ProcessReadiness);
            Assert.Equal(BootVerificationStatus.NotTested, idleSnap.FrameworkReadiness);
            Assert.Equal(BootVerificationStatus.NotTested, idleSnap.BootCompletion);

            // Case 10: ADB transport connected MUST NOT equal AndroidBootCompletion
            reducer.StartSession(sessionId: 1, BootMode.ColdBoot, sessionStartMonotonicMs: 1000);
            Assert.Equal(BootEventIngestOutcome.Accepted, reducer.IngestEvent(new BootTimelineEvent(1, 1050, BootMilestoneId.EmulatorProcessStarted, "proc")));
            Assert.Equal(BootEventIngestOutcome.Accepted, reducer.IngestEvent(new BootTimelineEvent(1, 2500, BootMilestoneId.NativeSystemServices, "adb", IsAdbTransportReadyOnly: true)));
            var adbSnap = reducer.GetSnapshot();
            Assert.True(adbSnap.AdbConnectedObserved);
            Assert.Equal(BootVerificationStatus.Passed, adbSnap.ProcessReadiness);
            Assert.Equal(BootVerificationStatus.Unknown, adbSnap.BootCompletion);

            // Case 8: Out-of-order event accepted, preserving earliest timestamp without re-sorting history
            Assert.Equal(BootEventIngestOutcome.OutOfOrderAccepted, reducer.IngestEvent(new BootTimelineEvent(1, 1200, BootMilestoneId.KernelInitialization, "dmesg")));
            var oooSnap = reducer.GetSnapshot();
            Assert.Equal(1, oooSnap.OutOfOrderEvents);
            Assert.Equal(1200, oooSnap.Milestones[(int)BootMilestoneId.KernelInitialization].FirstTimestampMs);

            // Duplicate milestone event
            Assert.Equal(BootEventIngestOutcome.Duplicate, reducer.IngestEvent(new BootTimelineEvent(1, 1300, BootMilestoneId.KernelInitialization, "dmesg")));
            Assert.Equal(1, reducer.GetSnapshot().DuplicateEvents);

            // Case 9: AndroidBootCompletion arrives with missing FrameworkReadiness -> Degraded / IncompleteBoot!
            Assert.Equal(BootEventIngestOutcome.Accepted, reducer.IngestEvent(new BootTimelineEvent(1, 9000, BootMilestoneId.AndroidBootCompletion, "sysprop")));
            var missingSnap = reducer.GetSnapshot();
            Assert.Equal(BootVerificationStatus.Degraded, missingSnap.BootCompletion);
            Assert.Equal(BootFailureClassification.IncompleteBoot, missingSnap.FailureClassification);
            Assert.Null(missingSnap.TotalBootDurationMs);
        }

        [Fact]
        public void Case12_13_14_15_21_22_Timeout_Cancel_ProcessExit_OldSession_Overflow_InvalidTimestamp()
        {
            var reducer = new BootTimelineReducer(historyCapacity: 16);
            var analyzer = new BootPerformanceAnalyzer();

            // Case 12: Boot timeout is NOT crash and NOT recorded in successful boot stats
            reducer.StartSession(10, BootMode.ColdBoot, 1000);
            reducer.IngestEvent(new BootTimelineEvent(10, 1100, BootMilestoneId.EmulatorProcessStarted, "proc"));
            reducer.RecordTimeout(currentMonotonicMs: 92_000, budgetMs: 90_000);
            var timeoutSnap = reducer.GetSnapshot();
            Assert.Equal(BootFailureClassification.Timeout, timeoutSnap.FailureClassification);
            Assert.NotEqual(BootFailureClassification.ProcessUnexpectedExit, timeoutSnap.FailureClassification);
            Assert.False(analyzer.TryRecordSuccessfulBoot(BootMode.ColdBoot, 91_000, timeoutSnap.BootCompletion, timeoutSnap.FailureClassification));
            Assert.Equal(0, analyzer.GetStatistics(BootMode.ColdBoot).SampleCount);

            // Case 13: Cancellation is NOT crash and NOT recorded in successful boot stats
            reducer.StartSession(11, BootMode.ColdBoot, 2000);
            reducer.RecordCancellation();
            var cancelSnap = reducer.GetSnapshot();
            Assert.Equal(BootFailureClassification.Cancelled, cancelSnap.FailureClassification);
            Assert.False(analyzer.TryRecordSuccessfulBoot(BootMode.ColdBoot, 500, cancelSnap.BootCompletion, cancelSnap.FailureClassification));

            // Case 14: Unexpected process exit -> ProcessUnexpectedExit
            reducer.StartSession(12, BootMode.ColdBoot, 3000);
            reducer.IngestEvent(new BootTimelineEvent(12, 3100, BootMilestoneId.EmulatorProcessStarted, "proc"));
            reducer.IngestEvent(new BootTimelineEvent(12, 4200, BootMilestoneId.EmulatorProcessStarted, "proc", IsProcessExit: true, ExitCode: -1073741819));
            var crashSnap = reducer.GetSnapshot();
            Assert.Equal(BootFailureClassification.ProcessUnexpectedExit, crashSnap.FailureClassification);
            Assert.Equal(BootVerificationStatus.Failed, crashSnap.ProcessReadiness);

            // Case 15 & 22: Session isolation (session 13 succeeds, session 14 starts fresh and rejects old session 13 & invalid timestamps!)
            reducer.StartSession(13, BootMode.ColdBoot, 5000);
            reducer.IngestEvent(new BootTimelineEvent(13, 5100, BootMilestoneId.EmulatorProcessStarted, "proc"));
            reducer.IngestEvent(new BootTimelineEvent(13, 18_000, BootMilestoneId.FrameworkReadiness, "fw"));
            reducer.IngestEvent(new BootTimelineEvent(13, 20_000, BootMilestoneId.AndroidBootCompletion, "sysprop"));
            Assert.Equal(BootVerificationStatus.Passed, reducer.GetSnapshot().BootCompletion);

            reducer.StartSession(14, BootMode.ColdBoot, 30_000);
            // BootCompleted from session 13 MUST NOT leak into session 14!
            Assert.Equal(BootVerificationStatus.Unknown, reducer.GetSnapshot().BootCompletion);
            Assert.Equal(BootEventIngestOutcome.RejectedOldSession, reducer.IngestEvent(new BootTimelineEvent(13, 30_500, BootMilestoneId.AndroidBootCompletion, "stale")));
            Assert.Equal(BootEventIngestOutcome.RejectedInvalidTimestamp, reducer.IngestEvent(new BootTimelineEvent(14, -5, BootMilestoneId.KernelInitialization, "bad")));
            Assert.Equal(BootEventIngestOutcome.RejectedInvalidTimestamp, reducer.IngestEvent(new BootTimelineEvent(14, 29_999, BootMilestoneId.KernelInitialization, "before_start")));
            Assert.Equal(1, reducer.GetSnapshot().RejectedOldSessionEvents);
            Assert.Equal(2, reducer.GetSnapshot().RejectedInvalidTimestampEvents);

            // Case 21: Bounded event history overflow (capacity=16, push 100 valid events -> 16 retained, 84 evicted)
            reducer.StartSession(15, BootMode.ColdBoot, 40_000);
            for (int i = 0; i < 100; i++)
                reducer.IngestEvent(new BootTimelineEvent(15, 40_000 + i, BootMilestoneId.NativeSystemServices, "svc"));
            var ovSnap = reducer.GetSnapshot();
            Assert.Equal(16, ovSnap.HistoryCount);
            Assert.Equal(84, ovSnap.HistoryEvictions);
        }

        [Fact]
        public async Task Case16_17_CacheInvalidation_SameMtimeTamperDetection_AndConcurrentSingleFlight()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_boot_c1617_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticBootImageDir(Path.Combine(temp, "img_cache"), looseInitRcContent: ValidSampleInitRc);
                var (boot, cleanup) = CreateBootStack(temp);
                using (cleanup)
                {
                    // Cold run: all 5 nodes computed
                    var cold = await boot.EvaluateStaticBootReadinessAsync(imgDir);
                    Assert.Equal(5, cold.RecomputedNodes.Count);
                    Assert.Empty(cold.ReusedNodes);
                    Assert.False(cold.IntegrityVerifiedByHash);

                    // Case 17: 24 concurrent evaluations coalesce to single-flight cache hit
                    var tasks = Enumerable.Range(0, 24).Select(_ => boot.EvaluateStaticBootReadinessAsync(imgDir)).ToArray();
                    var warmAll = await Task.WhenAll(tasks);
                    Assert.All(warmAll, r => Assert.Empty(r.RecomputedNodes));
                    Assert.Equal(1, boot.StaticEvaluationsExecuted);
                    Assert.True(boot.StaticCacheHits >= 24);

                    // Case 16A: Modify init.rc -> incremental invalidation recomputes ONLY InitConfiguration & BootReadinessContract, reusing 3 nodes!
                    string initPath = Path.Combine(imgDir, "init.rc");
                    DateTime origMtime = File.GetLastWriteTimeUtc(initPath);
                    File.AppendAllText(initPath, "\n# updated comment\n");
                    File.SetLastWriteTimeUtc(initPath, origMtime.AddSeconds(5));

                    var inc = await boot.EvaluateStaticBootReadinessAsync(imgDir);
                    Assert.Contains(BootDependencyNodeId.InitConfiguration, inc.RecomputedNodes);
                    Assert.Contains(BootDependencyNodeId.BootReadinessContract, inc.RecomputedNodes);
                    Assert.Contains(BootDependencyNodeId.SystemImageBaseline, inc.ReusedNodes);
                    Assert.Contains(BootDependencyNodeId.KernelAndRamdisk, inc.ReusedNodes);
                    Assert.Contains(BootDependencyNodeId.FilesystemAndSelinuxPrep, inc.ReusedNodes);

                    // Case 16B: Tamper init.rc keeping EXACT same byte length AND exact same mtime!
                    // Metadata cache alone hits, whereas verifyContentIntegrityHash: true MUST detect the SHA-256 change!
                    var hashedBefore = await boot.EvaluateStaticBootReadinessAsync(imgDir, verifyContentIntegrityHash: true);
                    Assert.True(hashedBefore.IntegrityVerifiedByHash);
                    string origSha = hashedBefore.InitConfig.ContentSha256!;

                    string text = File.ReadAllText(initPath);
                    DateTime frozenMtime = File.GetLastWriteTimeUtc(initPath);
                    long origLen = new FileInfo(initPath).Length;
                    // Replace "updated comment" -> "TAMPERED_SECRET" (identical byte count!)
                    string tampered = text.Replace("updated comment", "TAMPERED_SECRET", StringComparison.Ordinal);
                    File.WriteAllText(initPath, tampered);
                    File.SetLastWriteTimeUtc(initPath, frozenMtime);
                    Assert.Equal(origLen, new FileInfo(initPath).Length);
                    Assert.Equal(frozenMtime, File.GetLastWriteTimeUtc(initPath));

                    var hashedAfter = await boot.EvaluateStaticBootReadinessAsync(imgDir, verifyContentIntegrityHash: true);
                    Assert.NotEqual(origSha, hashedAfter.InitConfig.ContentSha256);
                    Assert.Contains(BootDependencyNodeId.InitConfiguration, hashedAfter.RecomputedNodes);
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public async Task Case18_19_20_24_Backpressure_CriticalAdmission_RepeatedDispose_AndDiagnosticsIntegration()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"l4_boot_c18_{Guid.NewGuid():N}");
            try
            {
                string imgDir = CreateSyntheticBootImageDir(Path.Combine(temp, "img_p"), looseInitRcContent: ValidSampleInitRc);
                string cfgPath = Path.Combine(temp, "host-cfg.json");
                string storeDir = Path.Combine(temp, "storage");
                Directory.CreateDirectory(storeDir);

                var critSnap = new HostHardwareSnapshot(
                    OsVersion: "Windows 11", CpuArchitecture: "X64", LogicalCores: 8,
                    TotalMemoryBytes: 8L * 1024 * 1024 * 1024, AvailableMemoryBytes: 350L * 1024 * 1024,
                    GpuAdapters: Array.Empty<HostGpuAdapter>(),
                    SystemDrive: new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024, true),
                    CapturedAt: DateTimeOffset.UtcNow,
                    Memory: new HostMemoryInfo(true, 8L * 1024 * 1024 * 1024, 350L * 1024 * 1024, 96),
                    Cpu: new HostCpuInfo("X64", 4, 8, true));

                using (var ctrl = new HostInfrastructureController(
                    cfgPath, storeDir,
                    hardwareProbeOverride: _ => Task.FromResult(critSnap),
                    hypervisorProbeOverride: _ => Task.FromResult(new HypervisorCapabilityReport(HypervisorBackend.None, false, false, false, "None"))))
                {
                    await ctrl.InitializeAsync();

                    // Case 18: Background work deferred under High/Critical memory pressure
                    var bg = await ctrl.BootVerifier.EvaluateStaticBootReadinessAsync(imgDir, isBackgroundOperation: true);
                    Assert.True(bg.BackgroundWorkDeferred);
                    Assert.Equal(MemoryPressureLevel.Critical, bg.HostPressureLevel);

                    // Case 19: Foreground static check succeeds while RuntimeEvidence is Blocked / AdmissionRejected
                    var fg = await ctrl.BootVerifier.EvaluateStaticBootReadinessAsync(imgDir, isBackgroundOperation: false);
                    Assert.Equal(BootVerificationStatus.Passed, fg.StaticCompatibility);
                    Assert.Equal(BootVerificationStatus.Blocked, fg.RuntimeEvidence);
                    Assert.Equal(BootFailureClassification.AdmissionRejected, fg.FailureClassification);

                    // Case 13 (async cancellation)
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        ctrl.BootVerifier.EvaluateStaticBootReadinessAsync(imgDir, ct: cts.Token));

                    // Case 24: RuntimeDiagnosticService integration exposes BootArchitectureReadiness
                    var diag = await ctrl.DiagnosticsEngine.RunDiagnosticsAsync();
                    Assert.NotEqual(ReadinessState.Ready, diag.BootArchitectureReadiness);
                }

                // Case 20: Repeated init/eval/dispose cycles (10x) without leak or error + ObjectDisposedException guard
                for (int i = 0; i < 10; i++)
                {
                    var (boot, cleanup) = CreateBootStack(Path.Combine(temp, $"cycle_{i}"));
                    var r = await boot.EvaluateStaticBootReadinessAsync(imgDir);
                    Assert.Equal(BootVerificationStatus.Passed, r.StaticCompatibility);
                    cleanup.Dispose();
                    await Assert.ThrowsAsync<ObjectDisposedException>(() => boot.EvaluateStaticBootReadinessAsync(imgDir));
                }
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        [Fact]
        public void Case23_25_ModeIsolation_AdaptiveTimeout_AndLarge100kEventStream()
        {
            // Case 23: ColdBoot vs SnapshotRestore strict isolation + MinSamplesForAdaptive + degradation detection
            var policy = new BootAdaptiveTimeoutPolicy
            {
                MinTimeoutMs = 15_000,
                MaxTimeoutMs = 240_000,
                DefaultColdBootTimeoutMs = 90_000,
                DefaultSnapshotTimeoutMs = 30_000,
                MinSamplesForAdaptive = 5,
                P95SafetyMultiplier = 1.35,
                DegradationRatioThreshold = 1.40,
            };
            var perf = new BootPerformanceAnalyzer(policy);

            // Below minimum samples (4 < 5): MUST keep static default timeout
            for (int i = 0; i < 4; i++)
                Assert.True(perf.TryRecordSuccessfulBoot(BootMode.ColdBoot, 25_000 + i * 500, BootVerificationStatus.Passed, BootFailureClassification.None));
            var beforeMin = perf.GetStatistics(BootMode.ColdBoot);
            Assert.False(beforeMin.AdaptiveTimeoutActive);
            Assert.Equal(90_000, beforeMin.RecommendedTimeoutMs);

            // 5th sample activates adaptive timeout & detects regression when latest jumps > 1.40x median
            Assert.True(perf.TryRecordSuccessfulBoot(BootMode.ColdBoot, 45_000, BootVerificationStatus.Passed, BootFailureClassification.None));
            var coldStats = perf.GetStatistics(BootMode.ColdBoot);
            Assert.True(coldStats.AdaptiveTimeoutActive);
            Assert.True(coldStats.PerformanceDegradationDetected);
            Assert.InRange(coldStats.RecommendedTimeoutMs, policy.MinTimeoutMs, policy.MaxTimeoutMs);
            Assert.NotNull(coldStats.MedianMs);
            Assert.NotNull(coldStats.P95Ms);
            Assert.NotNull(coldStats.EwmaMs);
            Assert.True(coldStats.VarianceMs2 > 0);

            // SnapshotRestore stays completely isolated with 0 samples & its own static default (30,000 ms)
            var snapStats = perf.GetStatistics(BootMode.SnapshotRestore);
            Assert.Equal(0, snapStats.SampleCount);
            Assert.False(snapStats.AdaptiveTimeoutActive);
            Assert.Equal(30_000, snapStats.RecommendedTimeoutMs);

            // Case 25: Large 100,000 synthetic event stream — O(1) amortized, bounded history, 0 B per-event heap allocation
            var reducer = new BootTimelineReducer(historyCapacity: 128);
            reducer.StartSession(100, BootMode.ColdBoot, 0);
            reducer.IngestEvent(new BootTimelineEvent(100, 10, BootMilestoneId.EmulatorProcessStarted, "proc"));
            reducer.IngestEvent(new BootTimelineEvent(100, 50, BootMilestoneId.FrameworkReadiness, "fw"));

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100_000; i++)
            {
                var ev = new BootTimelineEvent(100, 100 + i, (BootMilestoneId)(i % 9), "stream");
                reducer.IngestEvent(in ev);
            }
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

            reducer.IngestEvent(new BootTimelineEvent(100, 200_000, BootMilestoneId.AndroidBootCompletion, "sysprop"));
            var finalSnap = reducer.GetSnapshot();
            Assert.Equal(100_003, finalSnap.TotalEventsProcessed);
            Assert.Equal(128, finalSnap.HistoryCount);
            Assert.Equal(100_003 - 128, finalSnap.HistoryEvictions);
            Assert.Equal(BootVerificationStatus.Passed, finalSnap.BootCompletion);
            Assert.Equal(0, allocDelta); // Strict 0 B managed allocation across 100,000 ingested events!
        }
    }
}

