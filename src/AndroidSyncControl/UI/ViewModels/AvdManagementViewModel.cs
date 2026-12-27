using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Processes;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Virtualization;
using AndroidSyncControl.Infrastructure.Virtualization.SetupWizard;

namespace AndroidSyncControl.UI.ViewModels
{
    public sealed class AvdItemViewModel
    {
        public string AvdName { get; init; } = string.Empty;
        public string ApiLevel { get; init; } = "-";
        public string Abi { get; init; } = "-";
        public string SystemImageSource { get; init; } = "Chưa xác minh";
        public string CpuRamSummary { get; init; } = "-";
        public string StorageSummary { get; init; } = "-";
        public string GraphicsSummary { get; init; } = "-";
        public string LifecycleLabel { get; init; } = "Đã dừng";
        public string ReadinessLabel { get; init; } = "Chưa xác minh";
        public string ReadinessBadgeBg { get; init; } = "#F1F5F9";
        public string ReadinessBadgeFg { get; init; } = "#475569";
        public string AdmissionReason { get; init; } = "-";
        public string CompatibilitySummary { get; init; } = "-";
        public string DiagnosticsDetail { get; init; } = string.Empty;
        public bool CanStart => string.Equals(ReadinessLabel, "Sẵn sàng", StringComparison.Ordinal) &&
                                string.Equals(LifecycleLabel, "Đã dừng", StringComparison.Ordinal);
    }

    /// <summary>
    /// EMU-002-UI-CLEAN — MVVM ViewModel for the AVD Manager page.
    /// Separates Lifecycle (Đã dừng / Đang chạy) from Readiness (Sẵn sàng / Bị chặn / Chưa xác minh),
    /// keeps technical codes inside Diagnostics, and reuses canonical L1-L5 services.
    /// </summary>
    public sealed class AvdManagementViewModel : INotifyPropertyChanged, IDisposable
    {
        private readonly HostInfrastructureController _hostController;
        private readonly SemaphoreSlim _refreshGate = new(1, 1);
        private CancellationTokenSource? _activeCts;
        private long _lastAppliedGeneration = -1;
        private DateTimeOffset _lastAppliedTimestamp = DateTimeOffset.MinValue;
        private bool _disposed;

        private bool _isLoading;
        private int _totalAvdCount;
        private int _runningAvdCount;
        private int _readyAvdCount;
        private int _blockedAvdCount;
        private string _bannerTitle = "Đang kiểm tra hệ thống";
        private string _bannerSubtitle = "Đang đọc cấu hình máy ảo và tài nguyên máy chủ...";
        private string _bannerBg = "#FEF2F2";
        private string _bannerBorder = "#FECACA";
        private string _bannerFg = "#991B1B";
        private string _hostRamShortText = "-";
        private string _sdkStatusText = "Đang kiểm tra...";
        private string _selectedStockImageText = "Chưa xác minh";
        private string _storageStatusText = "-";
        private string _accelerationStatusText = "-";
        private string _readinessBlockersText = "Chưa có dữ liệu chẩn đoán.";
        private string _emptyStateMessage = "Chưa có máy ảo nào. Nhấn Làm mới để kiểm tra.";
        private long _lastRefreshMs;
        private AvdItemViewModel? _selectedAvd;
        private string _wizardHeadline = "Trình hướng dẫn thiết lập Emulator (TASK-EMU-003)";
        private string _wizardProgressText = "Sẵn sàng chạy thiết lập hoặc chẩn đoán.";
        private string _wizardDiagnosticsDetail = "Chưa có dữ liệu chẩn đoán Setup Wizard.";
        private bool _isWizardRunning;

        public ObservableCollection<AvdItemViewModel> Avds { get; } = new();
        public ObservableCollection<LayerStatusSummary> LayerStatuses { get; } = new();
        public IReadOnlyList<SetupMenuDescriptor> SetupMenuItems { get; } = EmulatorSetupWizardService.GetMenuDefinitions();

        public bool IsLoading
        {
            get => _isLoading;
            private set { _isLoading = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAvds)); }
        }

        public bool HasAvds => Avds.Count > 0;
        public int TotalAvdCount { get => _totalAvdCount; private set { _totalAvdCount = value; OnPropertyChanged(); } }
        public int RunningAvdCount { get => _runningAvdCount; private set { _runningAvdCount = value; OnPropertyChanged(); } }
        public int ReadyAvdCount { get => _readyAvdCount; private set { _readyAvdCount = value; OnPropertyChanged(); } }
        public int BlockedAvdCount { get => _blockedAvdCount; private set { _blockedAvdCount = value; OnPropertyChanged(); } }

        public string BannerTitle { get => _bannerTitle; private set { _bannerTitle = value; OnPropertyChanged(); } }
        public string BannerSubtitle { get => _bannerSubtitle; private set { _bannerSubtitle = value; OnPropertyChanged(); } }
        public string BannerBg { get => _bannerBg; private set { _bannerBg = value; OnPropertyChanged(); } }
        public string BannerBorder { get => _bannerBorder; private set { _bannerBorder = value; OnPropertyChanged(); } }
        public string BannerFg { get => _bannerFg; private set { _bannerFg = value; OnPropertyChanged(); } }
        public string HostRamShortText { get => _hostRamShortText; private set { _hostRamShortText = value; OnPropertyChanged(); } }

        public string SdkStatusText { get => _sdkStatusText; private set { _sdkStatusText = value; OnPropertyChanged(); } }
        public string SelectedStockImageText { get => _selectedStockImageText; private set { _selectedStockImageText = value; OnPropertyChanged(); } }
        public string StorageStatusText { get => _storageStatusText; private set { _storageStatusText = value; OnPropertyChanged(); } }
        public string AccelerationStatusText { get => _accelerationStatusText; private set { _accelerationStatusText = value; OnPropertyChanged(); } }
        public string ReadinessBlockersText { get => _readinessBlockersText; private set { _readinessBlockersText = value; OnPropertyChanged(); } }
        public string EmptyStateMessage { get => _emptyStateMessage; private set { _emptyStateMessage = value; OnPropertyChanged(); } }
        public long LastRefreshMs { get => _lastRefreshMs; private set { _lastRefreshMs = value; OnPropertyChanged(); } }
        public string WizardHeadline { get => _wizardHeadline; private set { _wizardHeadline = value; OnPropertyChanged(); } }
        public string WizardProgressText { get => _wizardProgressText; private set { _wizardProgressText = value; OnPropertyChanged(); } }
        public string WizardDiagnosticsDetail { get => _wizardDiagnosticsDetail; private set { _wizardDiagnosticsDetail = value; OnPropertyChanged(); } }
        public bool IsWizardRunning { get => _isWizardRunning; private set { _isWizardRunning = value; OnPropertyChanged(); } }

        public AvdItemViewModel? SelectedAvd
        {
            get => _selectedAvd;
            set { _selectedAvd = value; OnPropertyChanged(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public AvdManagementViewModel(HostInfrastructureController hostController)
        {
            _hostController = hostController ?? throw new ArgumentNullException(nameof(hostController));
        }

        public long LastAppliedGeneration => Interlocked.Read(ref _lastAppliedGeneration);

        public bool TryApplySnapshotMetadata(HostInfrastructureStatusSnapshot snap)
        {
            if (snap is null) return false;
            long prevGen = Interlocked.Read(ref _lastAppliedGeneration);
            if (snap.ConfigGeneration < prevGen)
                return false;
            if (snap.ConfigGeneration == prevGen && snap.CapturedAtUtc != default && snap.CapturedAtUtc < _lastAppliedTimestamp)
                return false;

            Interlocked.Exchange(ref _lastAppliedGeneration, snap.ConfigGeneration);
            if (snap.CapturedAtUtc != default)
                _lastAppliedTimestamp = snap.CapturedAtUtc;
            return true;
        }

        public async Task RefreshAsync(bool forceRefresh = false, CancellationToken externalCt = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            externalCt.ThrowIfCancellationRequested();

            CancellationTokenSource cts;
            await _refreshGate.WaitAsync(externalCt).ConfigureAwait(false);
            try
            {
                _activeCts?.Cancel();
                _activeCts?.Dispose();
                _activeCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                cts = _activeCts;
                IsLoading = true;
            }
            finally
            {
                _refreshGate.Release();
            }

            var sw = Stopwatch.StartNew();
            try
            {
                var ct = cts.Token;
                ct.ThrowIfCancellationRequested();

                if (forceRefresh)
                {
                    _hostController.SdkDiscovery.InvalidateCache();
                    _hostController.AvdConfiguration.InvalidateCache();
                    _hostController.DiagnosticsEngine.InvalidateCache();
                }

                var sdkCaps = await _hostController.SdkDiscovery.DiscoverAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                var avdReports = await _hostController.AvdConfiguration.ValidateAllDiscoveredAvdsAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);
                var diag = await _hostController.DiagnosticsEngine.RunDiagnosticsAsync(forceRefresh: forceRefresh, ct: ct).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();

                var statusSnap = _hostController.GetStatusSnapshot();
                TryApplySnapshotMetadata(statusSnap);

                Avds.Clear();
                foreach (var rep in avdReports)
                    Avds.Add(MapAvdReport(rep, statusSnap));

                TotalAvdCount = Avds.Count;
                RunningAvdCount = Avds.Count(a => a.LifecycleLabel == "Đang chạy");
                ReadyAvdCount = Avds.Count(a => a.ReadinessLabel == "Sẵn sàng");
                BlockedAvdCount = Avds.Count(a => a.ReadinessLabel == "Bị chặn");

                UpdateReadinessSummary(sdkCaps, diag, statusSnap);
                UpdateLayerStatuses(LayerReadinessMapper.BuildLayerMatrix(statusSnap, diag));

                SelectedAvd = Avds.FirstOrDefault();
                EmptyStateMessage = Avds.Count == 0
                    ? (sdkCaps.SdkState == CapabilityState.Available
                        ? "Không tìm thấy máy ảo nào trong thư mục AVD."
                        : "Đường dẫn Android SDK chưa hợp lệ. Vui lòng kiểm tra trong Cài đặt.")
                    : string.Empty;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                BannerTitle = "Không thể kiểm tra máy ảo";
                BannerSubtitle = "Đã xảy ra lỗi khi đọc cấu hình. Xem chi tiết trong phần Chẩn đoán hệ thống.";
                ReadinessBlockersText = ex.Message;
                EmptyStateMessage = BannerSubtitle;
            }
            finally
            {
                sw.Stop();
                LastRefreshMs = sw.ElapsedMilliseconds;
                IsLoading = false;
                OnPropertyChanged(nameof(HasAvds));
            }
        }

        private void UpdateReadinessSummary(
            VirtualizationEngineCapabilities sdkCaps,
            UnifiedReadinessReport diag,
            HostInfrastructureStatusSnapshot snap)
        {
            bool sdkOk = sdkCaps.SdkState == CapabilityState.Available;
            bool toolsOk = sdkCaps.PlatformToolsState == CapabilityState.Available && sdkCaps.EmulatorState == CapabilityState.Available;
            bool platOk = sdkCaps.PlatformsState == CapabilityState.Available;
            bool imgOk = sdkCaps.SystemImagesState == CapabilityState.Available;

            SdkStatusText = !sdkOk
                ? "SDK chưa hợp lệ"
                : (toolsOk && platOk && imgOk
                    ? $"Hợp lệ ({sdkCaps.SdkRootPath})"
                    : $"Thiếu thành phần (Tools={(toolsOk ? "OK" : "Thiếu")}, Platform={(platOk ? "OK" : "Thiếu")}, Image={(imgOk ? "OK" : "Thiếu")})");

            var stockImg = sdkCaps.InstalledSystemImages.FirstOrDefault(i => i.IsHostArchitectureCompatible)
                           ?? sdkCaps.InstalledSystemImages.FirstOrDefault();
            SelectedStockImageText = stockImg is not null
                ? $"Android {stockImg.ApiLevel} ({stockImg.Abi})"
                : "Chưa tìm thấy ảnh hệ thống";

            var res = snap.LastResourceAdmission;
            bool ramBlocked = res?.Admission == AdmissionDecision.Rejected;
            if (res is not null)
            {
                long totalRequiredMb = res.TotalRequiredRamMb > 0
                    ? res.TotalRequiredRamMb
                    : res.GuestRamMb + res.EstimatedOverheadMb + res.HostReserveMb;
                HostRamShortText = $"{res.AvailablePhysicalMemoryMb:N0} / {totalRequiredMb:N0} MB";
            }
            else
            {
                HostRamShortText = "-";
            }

            var stor = snap.LastStorageAdmission;
            StorageStatusText = stor is not null
                ? (stor.Decision == Infrastructure.Host.Storage.StorageAdmissionDecision.Approved
                    ? $"Đủ dung lượng ({stor.VolumeFreeBytes / (1024L * 1024 * 1024):N1} GB trống)"
                    : $"Thiếu dung lượng ({stor.VolumeFreeBytes / (1024L * 1024 * 1024):N1} GB trống)")
                : "Chưa kiểm tra";

            var hv = snap.Hypervisor;
            if (hv is not null && (hv.WhpxEnabled || hv.AehdDetected))
            {
                string accelName = hv.WhpxEnabled ? "WHPX" : "AEHD";
                AccelerationStatusText = $"Tăng tốc khả dụng ({accelName})";
            }
            else
            {
                AccelerationStatusText = "Chưa bật tăng tốc phần cứng";
            }

            bool guestRunning = snap.Lifecycle.State == InstanceState.Running;
            if (guestRunning)
            {
                BannerTitle = "Máy ảo đang hoạt động";
                BannerSubtitle = "Hệ thống ảo hóa đang chạy ổn định.";
                BannerBg = "#F0FDF4"; BannerBorder = "#BBF7D0"; BannerFg = "#166534";
            }
            else if (ramBlocked || !sdkOk || BlockedAvdCount > 0)
            {
                BannerTitle = "Chưa thể khởi động máy ảo";
                if (ramBlocked && !sdkOk)
                    BannerSubtitle = "Thiếu RAM khả dụng và đường dẫn SDK chưa hợp lệ.";
                else if (ramBlocked)
                    BannerSubtitle = "Không đủ RAM khả dụng để cấp phát máy ảo an toàn.";
                else if (!sdkOk)
                    BannerSubtitle = "Đường dẫn Android SDK chưa hợp lệ. Kiểm tra lại trong Cài đặt.";
                else
                    BannerSubtitle = "Cấu hình máy ảo có cảnh báo tương thích. Mở Chẩn đoán hệ thống để xem chi tiết.";
                BannerBg = "#FEF2F2"; BannerBorder = "#FECACA"; BannerFg = "#991B1B";
            }
            else
            {
                BannerTitle = "Sẵn sàng khởi chạy máy ảo";
                BannerSubtitle = "Tài nguyên máy chủ và Android SDK đã đáp ứng điều kiện.";
                BannerBg = "#F0FDF4"; BannerBorder = "#BBF7D0"; BannerFg = "#166534";
            }

            var blockers = diag.Findings
                .Select(f => $"[{f.ErrorCode}] {f.Component}: {f.Evidence}")
                .ToList();

            ReadinessBlockersText = blockers.Count > 0
                ? string.Join("\n", blockers)
                : "Không phát hiện lỗi kỹ thuật nào.";
        }

        private static AvdItemViewModel MapAvdReport(AvdValidationReport rep, HostInfrastructureStatusSnapshot snap)
        {
            var cfg = rep.Configuration;
            bool isRunning = snap.Lifecycle.State == InstanceState.Running;
            bool ramBlocked = rep.HostAdmission is not null && !rep.HostAdmission.Allowed;

            string lifecycleLabel = isRunning ? "Đang chạy" : "Đã dừng";

            string readinessLabel;
            string badgeBg;
            string badgeFg;
            if (ramBlocked || rep.OverallStatus is AvdValidationStatus.Invalid or AvdValidationStatus.Unsupported or AvdValidationStatus.RuntimeBlocked)
            {
                readinessLabel = "Bị chặn";
                badgeBg = "#FEE2E2";
                badgeFg = "#B91C1C";
            }
            else if (rep.OverallStatus == AvdValidationStatus.Valid)
            {
                readinessLabel = "Sẵn sàng";
                badgeBg = "#DCFCE7";
                badgeFg = "#15803D";
            }
            else
            {
                readinessLabel = "Chưa xác minh";
                badgeBg = "#F1F5F9";
                badgeFg = "#475569";
            }

            string apiClean = string.IsNullOrWhiteSpace(cfg.TargetApi)
                ? "-"
                : cfg.TargetApi.Replace("android-", string.Empty, StringComparison.OrdinalIgnoreCase);

            string ramText = cfg.ConfiguredRamMb.HasValue
                ? (cfg.ConfiguredRamMb.Value >= 1024 && cfg.ConfiguredRamMb.Value % 1024 == 0
                    ? $"{cfg.ConfiguredRamMb.Value / 1024} GB"
                    : $"{cfg.ConfiguredRamMb.Value:N0} MB")
                : "-";
            string cpuRam = $"{cfg.ConfiguredVcpuCores?.ToString() ?? "?"} vCPU · {ramText}";

            string storage = cfg.DataPartitionSizeMb.HasValue
                ? (cfg.DataPartitionSizeMb.Value >= 1024 && cfg.DataPartitionSizeMb.Value % 1024 == 0
                    ? $"{cfg.DataPartitionSizeMb.Value / 1024} GB"
                    : $"{cfg.DataPartitionSizeMb.Value:N0} MB")
                : "-";

            string gpu = cfg.GpuMode switch
            {
                "auto" => "Tự động",
                "host" => "Phần cứng",
                "swiftshader_indirect" => "Phần mềm",
                null or "" => "Chưa cấu hình",
                _ => cfg.GpuMode
            };

            string shortReason = ramBlocked
                ? "Không đủ RAM"
                : (rep.OverallStatus == AvdValidationStatus.Valid ? "Đạt chuẩn" : "Cần kiểm tra");

            string diag = string.Join(" | ", rep.Errors.Concat(rep.Warnings));
            if (string.IsNullOrWhiteSpace(diag)) diag = "Cấu hình hợp lệ.";

            return new AvdItemViewModel
            {
                AvdName = rep.AvdName,
                ApiLevel = apiClean,
                Abi = cfg.GuestAbi ?? cfg.CpuArch ?? "-",
                SystemImageSource = cfg.ResolvedSystemImagePath ?? cfg.SystemImageRelPath ?? "Chưa tìm thấy ảnh hệ thống",
                CpuRamSummary = cpuRam,
                StorageSummary = storage,
                GraphicsSummary = gpu,
                LifecycleLabel = lifecycleLabel,
                ReadinessLabel = readinessLabel,
                ReadinessBadgeBg = badgeBg,
                ReadinessBadgeFg = badgeFg,
                AdmissionReason = shortReason,
                CompatibilitySummary = shortReason,
                DiagnosticsDetail = diag,
            };
        }

        public async Task<SetupWizardReport> RunSetupMenuAsync(
            SetupMenuOption option,
            SetupWizardRequest? request = null,
            CancellationToken externalCt = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            externalCt.ThrowIfCancellationRequested();

            IsWizardRunning = true;
            WizardProgressText = $"Đang chạy tác vụ {(int)option}...";
            try
            {
                var progress = new Progress<SetupWizardProgress>(p =>
                {
                    WizardProgressText = $"[{p.StepIndex}/{p.TotalSteps}] {p.Message}";
                });

                var report = await _hostController.SetupWizard.ExecuteMenuOptionAsync(option, request, progress, externalCt).ConfigureAwait(false);
                ApplyWizardReport(report);
                return report;
            }
            finally
            {
                IsWizardRunning = false;
            }
        }

        public async Task<SetupWizardReport> RunFullSetupWizardAsync(
            SetupWizardRequest? request = null,
            CancellationToken externalCt = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            externalCt.ThrowIfCancellationRequested();

            IsWizardRunning = true;
            WizardProgressText = "Đang khởi chạy quy trình thiết lập 9 bước...";
            try
            {
                var progress = new Progress<SetupWizardProgress>(p =>
                {
                    WizardProgressText = $"[{p.StepIndex}/{p.TotalSteps}] {p.Message}";
                });

                var report = await _hostController.SetupWizard.ExecuteFullWizardFlowAsync(request, progress, externalCt).ConfigureAwait(false);
                ApplyWizardReport(report);
                return report;
            }
            finally
            {
                IsWizardRunning = false;
            }
        }

        private void ApplyWizardReport(SetupWizardReport report)
        {
            WizardHeadline = report.Headline;
            WizardProgressText = $"{report.AcceptanceSummary} ({report.TotalDurationMs} ms)";
            WizardDiagnosticsDetail = string.IsNullOrWhiteSpace(report.DiagnosticsDetail)
                ? "Không có chi tiết kỹ thuật phát sinh."
                : report.DiagnosticsDetail;
            UpdateLayerStatuses(report.Layers);
        }

        private void UpdateLayerStatuses(System.Collections.Generic.IReadOnlyList<LayerStatusSummary> layers)
        {
            LayerStatuses.Clear();
            foreach (var layer in layers)
                LayerStatuses.Add(layer);
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _activeCts?.Cancel(); } catch { }
            _activeCts?.Dispose();
            _refreshGate.Dispose();
        }
    }
}
