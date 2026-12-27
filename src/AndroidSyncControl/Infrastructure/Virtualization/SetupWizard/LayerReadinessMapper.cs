using System;
using System.Collections.Generic;
using System.Linq;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;

namespace AndroidSyncControl.Infrastructure.Virtualization.SetupWizard
{
    /// <summary>
    /// Maps verified L1–L5 telemetry and diagnostic evidence into the 10-Layer Architecture Status Matrix.
    /// Layers L6–L10 remain strictly <see cref="LayerVerificationStatus.Pending"/> until implemented and verified.
    /// </summary>
    public static class LayerReadinessMapper
    {
        public static IReadOnlyList<LayerStatusSummary> BuildLayerMatrix(
            HostInfrastructureStatusSnapshot? hostSnapshot,
            UnifiedReadinessReport? diag,
            IReadOnlyList<FixtureBuildReport>? qaBuildReports = null)
        {
            var layers = new List<LayerStatusSummary>(10)
            {
                BuildL1(hostSnapshot, diag),
                BuildL2(diag),
                BuildL3(diag),
                BuildL4(diag, qaBuildReports),
                BuildL5(diag),
                CreatePendingLayer(ArchitectureLayerId.L6, "Đồ họa & Kết xuất GPU", "GPU Rendering, Vulkan, OpenGL, FPS"),
                CreatePendingLayer(ArchitectureLayerId.L7, "Phần cứng & Mạng mô phỏng", "Battery, Sensors, Camera, Audio, Network simulation"),
                CreatePendingLayer(ArchitectureLayerId.L8, "Bảo mật & Cô lập dữ liệu", "Security, Permission, Data Isolation"),
                CreatePendingLayer(ArchitectureLayerId.L9, "Quản lý vòng đời & UI", "Instance Lifecycle, Configuration, UI"),
                CreatePendingLayer(ArchitectureLayerId.L10, "Kiểm thử tích hợp & QA cuối", "Integration Testing, Benchmark, Final QA"),
            };

            return layers;
        }

        private static LayerStatusSummary BuildL1(HostInfrastructureStatusSnapshot? snap, UnifiedReadinessReport? diag)
        {
            if (snap is null || snap.InitState == HostInitializationState.Uninitialized)
            {
                return new LayerStatusSummary(
                    ArchitectureLayerId.L1,
                    "Tài nguyên Host (L1)",
                    "CPU, RAM, GPU, Disk, Resource Scheduler",
                    LayerVerificationStatus.Pending,
                    "PENDING",
                    "Chưa kiểm kê tài nguyên Host.",
                    "HostInfrastructureController chưa khởi tạo.");
            }

            bool hasMem = snap.LastResourceAdmission is not null;
            bool memBlocked = snap.LastResourceAdmission?.Admission == AdmissionDecision.Rejected;
            bool diskBlocked = snap.LastStorageAdmission is not null &&
                               snap.LastStorageAdmission.Decision != Host.Storage.StorageAdmissionDecision.Approved;
            bool lowMem = diag?.LowMemoryLightModeActive == true ||
                          (snap.Hardware?.MemoryInfo.TotalPhysicalBytes > 0 &&
                           snap.Hardware.MemoryInfo.TotalPhysicalBytes <= 9L * 1024 * 1024 * 1024);

            var status = snap.InitState == HostInitializationState.Failed
                ? LayerVerificationStatus.Failed
                : (memBlocked || diskBlocked
                    ? LayerVerificationStatus.Blocked
                    : (snap.InitState == HostInitializationState.Degraded || lowMem
                        ? LayerVerificationStatus.Degraded
                        : LayerVerificationStatus.VerifiedPass));

            string ramText = snap.Hardware?.MemoryInfo.IsAvailable == true
                ? $"{snap.Hardware.MemoryInfo.AvailablePhysicalBytes / (1024 * 1024):N0}/{snap.Hardware.MemoryInfo.TotalPhysicalBytes / (1024 * 1024):N0} MB RAM khả dụng"
                : "RAM chưa xác định";

            string summary = status switch
            {
                LayerVerificationStatus.VerifiedPass => $"Đạt chuẩn ({ramText}).",
                LayerVerificationStatus.Degraded => lowMem
                    ? $"Chế độ tối ưu RAM thấp ({ramText})."
                    : $"Hoạt động suy giảm ({ramText}).",
                LayerVerificationStatus.Blocked => $"Bị chặn tài nguyên ({snap.LastAdmissionReason ?? ramText}).",
                _ => snap.SummaryText,
            };

            return new LayerStatusSummary(
                ArchitectureLayerId.L1,
                "Tài nguyên Host (L1)",
                "CPU, RAM, GPU, Disk, Resource Scheduler",
                status,
                FormatStatusLabel(status),
                summary,
                $"Init={snap.InitState}; Health={snap.HealthState}; {snap.SummaryText}");
        }

        private static LayerStatusSummary BuildL2(UnifiedReadinessReport? diag)
        {
            if (diag is null)
                return CreatePendingLayer(ArchitectureLayerId.L2, "Ảo hóa & SDK (L2)", "SDK, AVD, Virtualization, Hypervisor");

            var axes = new[]
            {
                diag.SdkReadiness,
                diag.SystemImageReadiness,
                diag.AvdConfigurationReadiness,
                diag.HardwareAccelerationReadiness,
                diag.GraphicsCompatibilityReadiness,
            };

            var status = AggregateAxes(axes);
            return new LayerStatusSummary(
                ArchitectureLayerId.L2,
                "Ảo hóa & SDK (L2)",
                "SDK, AVD, Virtualization, Hypervisor",
                status,
                FormatStatusLabel(status),
                $"SDK={diag.SdkReadiness}, AVD={diag.AvdConfigurationReadiness}, Accel={diag.HardwareAccelerationReadiness}",
                $"Sdk={diag.SdkReadiness}; SysImg={diag.SystemImageReadiness}; Avd={diag.AvdConfigurationReadiness}; Accel={diag.HardwareAccelerationReadiness}; Gfx={diag.GraphicsCompatibilityReadiness}");
        }

        private static LayerStatusSummary BuildL3(UnifiedReadinessReport? diag)
        {
            if (diag is null)
                return CreatePendingLayer(ArchitectureLayerId.L3, "Kernel & Driver (L3)", "Linux Kernel, Drivers, Binder, Filesystem");

            var axes = new[]
            {
                diag.KernelCompatibilityReadiness,
                diag.DeviceDriverCompatibilityReadiness,
                diag.BinderCompatibilityReadiness,
                diag.GuestMemoryReadiness,
                diag.FilesystemCompatibilityReadiness,
                diag.KernelSecurityReadiness,
            };

            var status = AggregateAxes(axes);
            return new LayerStatusSummary(
                ArchitectureLayerId.L3,
                "Kernel & Driver (L3)",
                "Linux Kernel, Drivers, Binder, Filesystem",
                status,
                FormatStatusLabel(status),
                status == LayerVerificationStatus.Pending
                    ? "Chưa kiểm chứng Kernel/Binder/FS (PENDING)."
                    : $"Kernel={diag.KernelCompatibilityReadiness}, Binder={diag.BinderCompatibilityReadiness}, FS={diag.FilesystemCompatibilityReadiness}",
                $"Kernel={diag.KernelCompatibilityReadiness}; Driver={diag.DeviceDriverCompatibilityReadiness}; Binder={diag.BinderCompatibilityReadiness}; GuestMem={diag.GuestMemoryReadiness}; FS={diag.FilesystemCompatibilityReadiness}; Sec={diag.KernelSecurityReadiness}");
        }

        private static LayerStatusSummary BuildL4(UnifiedReadinessReport? diag, IReadOnlyList<FixtureBuildReport>? qaBuildReports)
        {
            if (diag is null && (qaBuildReports is null || qaBuildReports.Count == 0))
                return CreatePendingLayer(ArchitectureLayerId.L4, "Hệ điều hành Android (L4)", "Android OS, Framework, APK Toolchain");

            var axes = diag is null
                ? Array.Empty<ReadinessState>()
                : new[]
                {
                    diag.BuildToolchainReadiness,
                    diag.SystemImageCompatibilityReadiness,
                    diag.BootArchitectureReadiness,
                    diag.SystemConfigurationReadiness,
                    diag.SystemServicesReadiness,
                    diag.FrameworkPerformanceReadiness,
                };

            var status = axes.Length > 0 ? AggregateAxes(axes) : LayerVerificationStatus.Pending;
            if (qaBuildReports is { Count: > 0 })
            {
                bool anyFailed = qaBuildReports.Any(r => !r.Success);
                if (anyFailed && status is LayerVerificationStatus.Pending or LayerVerificationStatus.VerifiedPass)
                    status = LayerVerificationStatus.Degraded;
                else if (!anyFailed && status == LayerVerificationStatus.Pending)
                    status = LayerVerificationStatus.VerifiedPass;
            }

            string qaSummary = qaBuildReports is { Count: > 0 }
                ? $"; QA APK={qaBuildReports.Count(r => r.Success)}/{qaBuildReports.Count} đạt"
                : string.Empty;

            return new LayerStatusSummary(
                ArchitectureLayerId.L4,
                "Hệ điều hành Android (L4)",
                "Android OS, Framework, APK Toolchain",
                status,
                FormatStatusLabel(status),
                status == LayerVerificationStatus.Pending
                    ? "Chưa kiểm chứng Android OS/Toolchain (PENDING)."
                    : $"Build={diag?.BuildToolchainReadiness}, Services={diag?.SystemServicesReadiness}{qaSummary}",
                diag is null
                    ? $"QaBuilds={qaBuildReports?.Count ?? 0}"
                    : $"Build={diag.BuildToolchainReadiness}; SysImg={diag.SystemImageCompatibilityReadiness}; Boot={diag.BootArchitectureReadiness}; Cfg={diag.SystemConfigurationReadiness}; Svc={diag.SystemServicesReadiness}; Perf={diag.FrameworkPerformanceReadiness}{qaSummary}");
        }

        private static LayerStatusSummary BuildL5(UnifiedReadinessReport? diag)
        {
            if (diag is null)
                return CreatePendingLayer(ArchitectureLayerId.L5, "Native Runtime & HAL (L5)", "ART, DEX, JNI, Native Runtime, HAL");

            var axes = new[]
            {
                diag.NativeToolchainReadiness,
                diag.NativeAbiCompatibilityReadiness,
                diag.ArtRuntimeReadiness,
                diag.JniCompatibilityReadiness,
                diag.HalCompatibilityReadiness,
            };

            var status = AggregateAxes(axes);
            return new LayerStatusSummary(
                ArchitectureLayerId.L5,
                "Native Runtime & HAL (L5)",
                "ART, DEX, JNI, Native Runtime, HAL",
                status,
                FormatStatusLabel(status),
                status == LayerVerificationStatus.Pending
                    ? "Chưa kiểm chứng ART/JNI/HAL (PENDING)."
                    : $"ART={diag.ArtRuntimeReadiness}, JNI={diag.JniCompatibilityReadiness}, HAL={diag.HalCompatibilityReadiness}",
                $"NativeToolchain={diag.NativeToolchainReadiness}; ABI={diag.NativeAbiCompatibilityReadiness}; ART={diag.ArtRuntimeReadiness}; JNI={diag.JniCompatibilityReadiness}; HAL={diag.HalCompatibilityReadiness}");
        }

        private static LayerStatusSummary CreatePendingLayer(ArchitectureLayerId layer, string name, string responsibility) =>
            new(
                layer,
                name,
                responsibility,
                LayerVerificationStatus.Pending,
                "PENDING",
                "Chưa triển khai/kiểm chứng (giữ trạng thái PENDING).",
                $"{layer} chưa được kiểm chứng thực tế; không tự động đánh dấu PASS.");

        private static LayerVerificationStatus AggregateAxes(IReadOnlyList<ReadinessState> axes)
        {
            if (axes.Count == 0 || axes.All(a => a is ReadinessState.NotTested or ReadinessState.Unknown))
                return LayerVerificationStatus.Pending;

            if (axes.Any(a => a is ReadinessState.Blocked or ReadinessState.Unsupported))
                return LayerVerificationStatus.Blocked;

            if (axes.Any(a => a == ReadinessState.Degraded))
                return LayerVerificationStatus.Degraded;

            if (axes.All(a => a == ReadinessState.Ready))
                return LayerVerificationStatus.VerifiedPass;

            // Mix of Ready and NotTested -> Degraded (partial verification, never false PASS)
            return LayerVerificationStatus.Degraded;
        }

        public static string FormatStatusLabel(LayerVerificationStatus status) => status switch
        {
            LayerVerificationStatus.VerifiedPass => "ĐẠT (VERIFIED)",
            LayerVerificationStatus.Degraded => "CẢNH BÁO",
            LayerVerificationStatus.Blocked => "BỊ CHẶN",
            LayerVerificationStatus.Failed => "LỖI",
            _ => "PENDING",
        };
    }
}

