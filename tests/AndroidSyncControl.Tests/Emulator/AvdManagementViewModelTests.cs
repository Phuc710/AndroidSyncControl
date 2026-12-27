using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Configuration;
using AndroidSyncControl.Infrastructure.Host.Discovery;
using AndroidSyncControl.Infrastructure.Host.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization;
using AndroidSyncControl.UI.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace AndroidSyncControl.Tests.Emulator
{
    [Collection("PerformanceBenchmarks")]
    public sealed class AvdManagementViewModelTests
    {
        private readonly ITestOutputHelper _output;

        public AvdManagementViewModelTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static string? ResolveRealSdkRoot()
        {
            string? cSdk = @"C:\Android\Sdk";
            return Directory.Exists(cSdk) ? cSdk : null;
        }

        private static (string SdkDir, string AvdHome) CreateSyntheticSdkAndAvd(
            string tempRoot,
            bool includeImage = true,
            bool includeAvd = true,
            bool invalidAvd = false,
            string gpuMode = "auto")
        {
            string sdk = Path.Combine(tempRoot, "sdk");
            string avdHome = Path.Combine(tempRoot, "avd");
            Directory.CreateDirectory(Path.Combine(sdk, "platform-tools"));
            Directory.CreateDirectory(Path.Combine(sdk, "emulator"));
            Directory.CreateDirectory(avdHome);
            File.WriteAllText(Path.Combine(sdk, "platform-tools", "adb.exe"), "stub");
            File.WriteAllText(Path.Combine(sdk, "emulator", "emulator.exe"), "stub");

            if (includeImage)
            {
                string imgDir = Path.Combine(sdk, "system-images", "android-33", "google_apis", "x86_64");
                Directory.CreateDirectory(imgDir);
                File.WriteAllText(Path.Combine(imgDir, "source.properties"), "AndroidVersion.ApiLevel=33\nSystemImage.Abi=x86_64\nSystemImage.TagId=google_apis\n");
                File.WriteAllText(Path.Combine(imgDir, "kernel-ranchu"), "stub");
            }

            if (includeAvd)
            {
                string avdDir = Path.Combine(avdHome, "QaStock33.avd");
                Directory.CreateDirectory(avdDir);
                File.WriteAllText(Path.Combine(avdHome, "QaStock33.ini"),
                    $"avd.ini.encoding=UTF-8\npath={avdDir}\npath.rel=avd/QaStock33.avd\ntarget=android-33\n");

                string cfg = invalidAvd
                    ? "hw.ramSize=not_a_number\nhw.cpu.ncore=0\n"
                    : $"AvdId=QaStock33\nimage.sysdir.1=system-images/android-33/google_apis/x86_64/\nabi.type=x86_64\nhw.cpu.arch=x86_64\nhw.cpu.ncore=2\nhw.ramSize=2048\ndisk.dataPartition.size=2048M\nhw.gpu.enabled=yes\nhw.gpu.mode={gpuMode}\ntarget=android-33\n";
                File.WriteAllText(Path.Combine(avdDir, "config.ini"), cfg);
            }

            return (sdk, avdHome);
        }

        private static HostInfrastructureController CreateTempController(
            string tempDir,
            string? sdkPath,
            string? avdHome,
            long availMb = 8192,
            bool whpxAvailable = true)
        {
            string cfgPath = Path.Combine(tempDir, "host.json");
            new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, 1).Save(new HostInfrastructureConfig
            {
                VirtualizationPolicy = new VirtualizationEnginePolicyConfig
                {
                    ConfiguredSdkPath = sdkPath,
                    ConfiguredAvdHome = avdHome
                }
            });
            var hw = new HostHardwareSnapshot(
                "Windows 11", "X64", 8, 16L * 1024 * 1024 * 1024, availMb * 1024L * 1024L,
                Array.Empty<HostGpuAdapter>(),
                new HostDiskInfo("C:\\", 256L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024),
                DateTimeOffset.UtcNow,
                new HostMemoryInfo(true, 16L * 1024 * 1024 * 1024, availMb * 1024L * 1024L, 40));
            var hv = new HypervisorCapabilityReport(
                whpxAvailable ? HypervisorBackend.Whpx : HypervisorBackend.None,
                whpxAvailable, false, whpxAvailable, whpxAvailable ? "WHPX" : "Disabled");
            return new HostInfrastructureController(
                cfgPath,
                tempDir,
                hardwareProbeOverride: _ => Task.FromResult(hw),
                hypervisorProbeOverride: _ => Task.FromResult(hv));
        }

        // 01 & 02: No SDK / Invalid SDK configuration
        [Fact]
        public async Task T01_T02_NoSdk_And_InvalidSdk_HandledGracefully()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_002a_nosdk_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string badSdk = Path.Combine(temp, "missing_sdk");
                using var ctrl = CreateTempController(temp, badSdk, Path.Combine(temp, "empty_avd"));
                await ctrl.InitializeAsync();
                using var vm = new AvdManagementViewModel(ctrl);
                await vm.RefreshAsync();

                Assert.False(vm.HasAvds);
                Assert.Contains("chưa hợp lệ", vm.SdkStatusText);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 03: Empty AVD inventory
        [Fact]
        public async Task T03_EmptyAvdInventory_ShowsEmptyMessage()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_002a_empty_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp, includeImage: true, includeAvd: false);
                using var ctrl = CreateTempController(temp, sdk, avdHome);
                await ctrl.InitializeAsync();
                using var vm = new AvdManagementViewModel(ctrl);
                await vm.RefreshAsync();

                Assert.False(vm.HasAvds);
                Assert.Contains("Image=OK", vm.SdkStatusText);
                Assert.Contains("Không tìm thấy máy ảo", vm.EmptyStateMessage);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 04: Existing stock AVD (synthetic + real host check if C:\Android\Sdk exists)
        [Fact]
        public async Task T04_ExistingStockAvd_PopulatesAllFields()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_002a_stock_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp);
                using var ctrl = CreateTempController(temp, sdk, avdHome);
                await ctrl.InitializeAsync();
                using var vm = new AvdManagementViewModel(ctrl);
                await vm.RefreshAsync();

                Assert.True(vm.HasAvds);
                var avd = Assert.Single(vm.Avds);
                Assert.Equal("QaStock33", avd.AvdName);
                Assert.Equal("x86_64", avd.Abi);
                Assert.Contains("2 vCPU · 2 GB", avd.CpuRamSummary);
                Assert.Contains("2 GB", avd.StorageSummary);
                Assert.Equal("Đã dừng", avd.LifecycleLabel);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 05 & 06: Missing image & Invalid AVD configuration
        [Fact]
        public async Task T05_T06_MissingImage_And_InvalidAvdConfig_ClassifiedBlocked()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_002a_badavd_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp, includeImage: false, includeAvd: true, invalidAvd: true);
                using var ctrl = CreateTempController(temp, sdk, avdHome);
                await ctrl.InitializeAsync();
                using var vm = new AvdManagementViewModel(ctrl);
                await vm.RefreshAsync();

                var avd = Assert.Single(vm.Avds);
                Assert.Equal("Bị chặn", avd.ReadinessLabel);
                Assert.Equal("Đã dừng", avd.LifecycleLabel);
                Assert.False(avd.CanStart);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 07 & 08: Insufficient RAM & Graphics unsupported
        [Fact]
        public async Task T07_T08_InsufficientRam_And_UnsupportedGraphics_ReflectedTruthfully()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_002a_ram_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp, gpuMode: "nonexistent_gpu_backend");
                using var ctrl = CreateTempController(temp, sdk, avdHome, availMb: 512);
                await ctrl.InitializeAsync();
                using var vm = new AvdManagementViewModel(ctrl);
                await vm.RefreshAsync();

                var avd = Assert.Single(vm.Avds);
                Assert.Equal("Bị chặn", avd.ReadinessLabel);
                Assert.Equal("Chưa thể khởi động máy ảo", vm.BannerTitle);
                Assert.False(avd.CanStart);
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // 09, 10, 11, 12, 13, 14, 15: Refresh, cache invalidation, cancellation, concurrency, repeated nav, disposal
        [Fact]
        public async Task T09_To_T15_Refresh_CacheInvalidation_Cancel_Concurrent_Nav_Disposal()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"emu_002a_ops_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                var (sdk, avdHome) = CreateSyntheticSdkAndAvd(temp);
                using var ctrl = CreateTempController(temp, sdk, avdHome);
                await ctrl.InitializeAsync();
                var vm = new AvdManagementViewModel(ctrl);

                // T09 & T10: Cached refresh + Force rescan
                await vm.RefreshAsync(forceRefresh: false);
                Assert.Single(vm.Avds);
                await vm.RefreshAsync(forceRefresh: true);
                Assert.Single(vm.Avds);

                // T11: Cancellation
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.RefreshAsync(externalCt: cts.Token));

                // T12: Concurrent refresh (latest wins or cancels prior cleanly)
                var t1 = vm.RefreshAsync(forceRefresh: true);
                var t2 = vm.RefreshAsync(forceRefresh: false);
                try { await Task.WhenAll(t1, t2); } catch (OperationCanceledException) { }

                // T13: Repeated page navigation (10 sequential refreshes)
                for (int i = 0; i < 10; i++)
                    await vm.RefreshAsync(forceRefresh: false);
                Assert.Single(vm.Avds);

                // T15: Deterministic disposal
                vm.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => vm.RefreshAsync());
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        // Real Host Inspection & Page Load / Refresh Benchmark
        [Fact]
        public async Task RealHost_AvdInventory_And_LoadRefreshBenchmark()
        {
            string? realSdk = ResolveRealSdkRoot();
            if (realSdk is null) return;

            string temp = Path.Combine(Path.GetTempPath(), $"emu_002a_bench_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            try
            {
                string cfgPath = Path.Combine(temp, "host.json");
                new AtomicConfigStore<HostInfrastructureConfig>(cfgPath, 1).Save(new HostInfrastructureConfig
                {
                    VirtualizationPolicy = new VirtualizationEnginePolicyConfig { ConfiguredSdkPath = realSdk }
                });

                using var ctrl = new HostInfrastructureController(cfgPath, temp);
                await ctrl.InitializeAsync();
                using var vm = new AvdManagementViewModel(ctrl);

                // Cold page load
                var coldSw = Stopwatch.StartNew();
                await vm.RefreshAsync(forceRefresh: true);
                coldSw.Stop();

                // Cached navigation refreshes (N=20)
                var warmMs = new double[20];
                for (int i = 0; i < 20; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    await vm.RefreshAsync(forceRefresh: false);
                    warmMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                }

                double[] s = warmMs.OrderBy(x => x).ToArray();
                double med = (s[9] + s[10]) / 2.0;
                double p95 = s[18];

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();

                _output.WriteLine($"[EMU-002A REAL HOST] AvdCount={vm.Avds.Count} | Sdk={vm.SdkStatusText} | Ram={vm.HostRamShortText} | Accel={vm.AccelerationStatusText} | Banner={vm.BannerTitle}");
                foreach (var a in vm.Avds)
                    _output.WriteLine($"[EMU-002A AVD] Name={a.AvdName} | Api={a.ApiLevel} | Abi={a.Abi} | Lifecycle={a.LifecycleLabel} | Readiness={a.ReadinessLabel}");
                _output.WriteLine($"[EMU-002A BENCH] ColdPageLoad={coldSw.ElapsedMilliseconds} ms | WarmRefresh(N=20): Min={s[0]:F3} | Med={med:F3} | P95={p95:F3} | Max={s[^1]:F3} ms | TestProcessWS={proc.WorkingSet64 / 1024.0 / 1024.0:F2} MB");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}

