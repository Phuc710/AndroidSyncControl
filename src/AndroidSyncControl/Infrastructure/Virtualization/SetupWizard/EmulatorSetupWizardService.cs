using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AndroidSyncControl.Infrastructure.AndroidOs;
using AndroidSyncControl.Infrastructure.Host;
using AndroidSyncControl.Infrastructure.Host.Resources;
using AndroidSyncControl.Infrastructure.Host.Virtualization;

namespace AndroidSyncControl.Infrastructure.Virtualization.SetupWizard
{
    /// <summary>
    /// TASK-EMU-003 — Unified Emulator Setup Wizard (SSOT Orchestrator).
    /// Reuses canonical L1–L5 services from <see cref="HostInfrastructureController"/> without duplicating
    /// discovery, configuration, scheduling, or diagnostics logic. Enforces single-flight execution,
    /// incremental verified checkpoints, 8 GB RAM adaptive mode, and safe cancellation/rollback.
    /// </summary>
    public sealed class EmulatorSetupWizardService : IDisposable
    {
        private static readonly IReadOnlyList<SetupMenuDescriptor> MenuCatalog = new[]
        {
            new SetupMenuDescriptor(SetupMenuOption.SetupAndroidSdk, 1, "Thiết lập môi trường Android SDK", "Phát hiện và xác minh SDK, platform-tools, emulator, system-images.", RequiresConfirmation: true),
            new SetupMenuDescriptor(SetupMenuOption.DiscoverAndVerifyAvds, 2, "Phát hiện và kiểm tra AVD hiện có", "Quét danh sách AVD và đối chiếu system image tương thích."),
            new SetupMenuDescriptor(SetupMenuOption.CheckVmConfigAndResources, 3, "Kiểm tra cấu hình và tài nguyên máy ảo", "Đánh giá CPU, RAM, GPU, Disk và tối ưu cho máy 8 GB RAM."),
            new SetupMenuDescriptor(SetupMenuOption.BuildAndVerifyQaApks, 4, "Build và kiểm chứng APK QA", "Biên dịch và kiểm chứng các fixture APK QA nội bộ."),
            new SetupMenuDescriptor(SetupMenuOption.CheckAndroidServicesCompatibility, 5, "Kiểm tra khả năng tương thích Android Services", "Kiểm tra SystemImage, Binder, SystemServices và Native/HAL."),
            new SetupMenuDescriptor(SetupMenuOption.RunFullSystemDiagnostics, 6, "Chẩn đoán toàn bộ hệ thống", "Tổng hợp chẩn đoán L1–L5 và ma trận 10 Layer."),
            new SetupMenuDescriptor(SetupMenuOption.VerifyStockAvdRuntime, 7, "Kiểm chứng runtime Stock AVD", "Kiểm tra admission control và trạng thái khởi chạy Guest AVD.", RequiresConfirmation: true),
            new SetupMenuDescriptor(SetupMenuOption.ResetSetupCheckpoints, 8, "Reset checkpoint của Setup Wizard", "Xóa trạng thái checkpoint đã lưu để kiểm chứng lại từ đầu."),
            new SetupMenuDescriptor(SetupMenuOption.Exit, 0, "Thoát", "Đóng trình hướng dẫn thiết lập."),
        };

        private readonly HostInfrastructureController _hostController;
        private readonly SetupWizardCheckpointStore _checkpoints;
        private readonly SemaphoreSlim _singleFlightGate = new(1, 1);
        private int _disposed;

        public EmulatorSetupWizardService(
            HostInfrastructureController hostController,
            SetupWizardCheckpointStore? checkpointStore = null)
        {
            _hostController = hostController ?? throw new ArgumentNullException(nameof(hostController));
            _checkpoints = checkpointStore ?? new SetupWizardCheckpointStore();
        }

        public static IReadOnlyList<SetupMenuDescriptor> GetMenuDefinitions() => MenuCatalog;

        public SetupCheckpointState GetCheckpointSnapshot() => _checkpoints.GetSnapshot();

        public async Task<SetupWizardReport> ExecuteMenuOptionAsync(
            SetupMenuOption option,
            SetupWizardRequest? request = null,
            IProgress<SetupWizardProgress>? progress = null,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            request ??= new SetupWizardRequest();

            if (option == SetupMenuOption.Exit)
            {
                var snap = _hostController.GetStatusSnapshot();
                return new SetupWizardReport(
                    option,
                    OverallSuccess: true,
                    Cancelled: false,
                    LowMemoryAdaptiveMode: IsLowMemoryHost(snap),
                    Headline: "Đã thoát trình hướng dẫn thiết lập.",
                    AcceptanceSummary: "Không có thay đổi nào được thực hiện.",
                    Steps: Array.Empty<SetupStepResult>(),
                    Layers: LayerReadinessMapper.BuildLayerMatrix(snap, null),
                    DiagnosticsReport: null,
                    GuestAdmission: null,
                    DiagnosticsDetail: string.Empty,
                    CompletedAtUtc: DateTimeOffset.UtcNow,
                    TotalDurationMs: 0);
            }

            if (option == SetupMenuOption.ResetSetupCheckpoints)
            {
                await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    _checkpoints.Reset();
                    _hostController.SdkDiscovery.InvalidateCache();
                    _hostController.AvdConfiguration.InvalidateCache();
                    _hostController.DiagnosticsEngine.InvalidateCache();

                    var snap = _hostController.GetStatusSnapshot();
                    return new SetupWizardReport(
                        option,
                        OverallSuccess: true,
                        Cancelled: false,
                        LowMemoryAdaptiveMode: IsLowMemoryHost(snap),
                        Headline: "Đã reset checkpoint của Setup Wizard.",
                        AcceptanceSummary: "Toàn bộ checkpoint và bộ nhớ đệm kiểm tra đã được đặt lại an toàn.",
                        Steps: Array.Empty<SetupStepResult>(),
                        Layers: LayerReadinessMapper.BuildLayerMatrix(snap, null),
                        DiagnosticsReport: null,
                        GuestAdmission: null,
                        DiagnosticsDetail: $"CheckpointPath={_checkpoints.StorePath}",
                        CompletedAtUtc: DateTimeOffset.UtcNow,
                        TotalDurationMs: 0);
                }
                finally
                {
                    _singleFlightGate.Release();
                }
            }

            return await ExecuteStepsInternalAsync(option, ResolveStepsForMenu(option), request, progress, ct).ConfigureAwait(false);
        }

        public Task<SetupWizardReport> ExecuteFullWizardFlowAsync(
            SetupWizardRequest? request = null,
            IProgress<SetupWizardProgress>? progress = null,
            CancellationToken ct = default)
        {
            var allSteps = new[]
            {
                SetupStepId.HostEnvironmentInventory,
                SetupStepId.ValidAndroidSdkDiscovery,
                SetupStepId.SystemImageAndAvdCheck,
                SetupStepId.HardwareResourceEvaluation,
                SetupStepId.StackVerificationL2ToL5,
                SetupStepId.ReadinessSynthesis,
                SetupStepId.BuildQaFixtures,
                SetupStepId.GuestRuntimeVerification,
                SetupStepId.AcceptanceReport,
            };

            return ExecuteStepsInternalAsync(SetupMenuOption.RunFullSystemDiagnostics, allSteps, request ?? new SetupWizardRequest(), progress, ct);
        }

        private async Task<SetupWizardReport> ExecuteStepsInternalAsync(
            SetupMenuOption option,
            IReadOnlyList<SetupStepId> stepsToRun,
            SetupWizardRequest request,
            IProgress<SetupWizardProgress>? progress,
            CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            await _singleFlightGate.WaitAsync(ct).ConfigureAwait(false);
            var totalSw = Stopwatch.StartNew();
            var rollbackCheckpoint = _checkpoints.CreateRollbackSnapshot();
            string? previousSdkPath = _hostController.Config.VirtualizationPolicy.ConfiguredSdkPath;
            bool sdkPathMutated = false;

            try
            {
                var stepResults = new List<SetupStepResult>(stepsToRun.Count);
                HostInfrastructureStatusSnapshot? hostSnap = null;
                VirtualizationEngineCapabilities? sdkCaps = null;
                IReadOnlyList<AvdValidationReport>? avdReports = null;
                UnifiedReadinessReport? diagReport = null;
                List<FixtureBuildReport>? qaReports = null;
                HostAdmissionResult? guestAdmission = null;

                for (int i = 0; i < stepsToRun.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    SetupStepId step = stepsToRun[i];
                    var stepSw = Stopwatch.StartNew();
                    string sig = BuildStepSignature(step, request);

                    if (!request.ForceRefresh &&
                        step != SetupStepId.AcceptanceReport &&
                        step != SetupStepId.GuestRuntimeVerification &&
                        _checkpoints.TryGetValidCachedStep(step, sig, out var cachedRec) &&
                        cachedRec is not null)
                    {
                        progress?.Report(new SetupWizardProgress(step, i + 1, stepsToRun.Count, $"Tái sử dụng kết quả đã xác minh: {GetStepTitle(step)}", IsCachedReuse: true));
                        stepResults.Add(new SetupStepResult(
                            step,
                            GetStepTitle(step),
                            Success: true,
                            ReusedFromCache: true,
                            SkippedByGate: false,
                            Summary: cachedRec.Summary,
                            DiagnosticsDetail: $"CachedAt={cachedRec.VerifiedAtUtc:O}; Sig={cachedRec.InputSignature}",
                            DurationMs: stepSw.ElapsedMilliseconds));
                        continue;
                    }

                    progress?.Report(new SetupWizardProgress(step, i + 1, stepsToRun.Count, $"Đang thực hiện: {GetStepTitle(step)}"));

                    switch (step)
                    {
                        case SetupStepId.HostEnvironmentInventory:
                        {
                            hostSnap = await _hostController.InitializeAsync(ct).ConfigureAwait(false);
                            bool ok = hostSnap.InitState != HostInitializationState.Failed;
                            string summary = ok
                                ? $"Host sẵn sàng ({hostSnap.SummaryText})"
                                : $"Lỗi khởi tạo Host ({hostSnap.ConfigError ?? hostSnap.SummaryText})";
                            if (ok) _checkpoints.RecordVerifiedStep(step, sig, summary);
                            stepResults.Add(new SetupStepResult(step, GetStepTitle(step), ok, false, false, summary, hostSnap.SummaryText, stepSw.ElapsedMilliseconds));
                            break;
                        }

                        case SetupStepId.ValidAndroidSdkDiscovery:
                        {
                            if (!string.IsNullOrWhiteSpace(request.TargetSdkPath) &&
                                !string.Equals(request.TargetSdkPath, previousSdkPath, StringComparison.OrdinalIgnoreCase))
                            {
                                bool confirmed = request.ConfirmDependencyInstall;
                                if (!confirmed && request.DependencyConfirmationCallback is not null)
                                    confirmed = await request.DependencyConfirmationCallback($"Cập nhật đường dẫn Android SDK sang '{request.TargetSdkPath}'?", ct).ConfigureAwait(false);

                                if (!confirmed)
                                {
                                    stepResults.Add(new SetupStepResult(step, GetStepTitle(step), false, false, true,
                                        "Chờ xác nhận trước khi thay đổi cấu hình Android SDK.",
                                        "Dependency gate: ConfirmDependencyInstall=false", stepSw.ElapsedMilliseconds));
                                    break;
                                }

                                if (!_hostController.TryUpdateAndroidSdkPath(request.TargetSdkPath, out string? sdkErr))
                                {
                                    stepResults.Add(new SetupStepResult(step, GetStepTitle(step), false, false, false,
                                        sdkErr ?? "Đường dẫn SDK không hợp lệ.", $"TryUpdateAndroidSdkPath failed: {sdkErr}", stepSw.ElapsedMilliseconds));
                                    break;
                                }

                                sdkPathMutated = true;
                            }

                            sdkCaps = await _hostController.SdkDiscovery.DiscoverAsync(forceRefresh: request.ForceRefresh, ct: ct).ConfigureAwait(false);
                            bool sdkOk = sdkCaps.SdkState == CapabilityState.Available;
                            string summary = sdkOk
                                ? $"SDK hợp lệ tại {sdkCaps.SdkRootPath}"
                                : "Không tìm thấy Android SDK hợp lệ.";
                            if (sdkOk) _checkpoints.RecordVerifiedStep(step, sig, summary, sdkPath: sdkCaps.SdkRootPath);
                            stepResults.Add(new SetupStepResult(step, GetStepTitle(step), sdkOk, false, false, summary,
                                $"SdkState={sdkCaps.SdkState}; Tools={sdkCaps.PlatformToolsState}; Emulator={sdkCaps.EmulatorState}; Images={sdkCaps.InstalledSystemImages.Count}",
                                stepSw.ElapsedMilliseconds));
                            break;
                        }

                        case SetupStepId.SystemImageAndAvdCheck:
                        {
                            sdkCaps ??= await _hostController.SdkDiscovery.DiscoverAsync(forceRefresh: request.ForceRefresh, ct: ct).ConfigureAwait(false);
                            avdReports = await _hostController.AvdConfiguration.ValidateAllDiscoveredAvdsAsync(forceRefresh: request.ForceRefresh, ct: ct).ConfigureAwait(false);
                            bool ok = sdkCaps.InstalledSystemImages.Count > 0 || avdReports.Count > 0;
                            int validAvds = avdReports.Count(a => a.OverallStatus == AvdValidationStatus.Valid);
                            string summary = $"Phát hiện {sdkCaps.InstalledSystemImages.Count} system image và {avdReports.Count} AVD ({validAvds} hợp lệ).";
                            if (ok) _checkpoints.RecordVerifiedStep(step, sig, summary, avdIniPath: avdReports.FirstOrDefault()?.AvdRootIniPath);
                            stepResults.Add(new SetupStepResult(step, GetStepTitle(step), ok, false, false, summary,
                                $"Images={sdkCaps.InstalledSystemImages.Count}; Avds={avdReports.Count}; ValidAvds={validAvds}", stepSw.ElapsedMilliseconds));
                            break;
                        }

                        case SetupStepId.HardwareResourceEvaluation:
                        {
                            hostSnap ??= _hostController.GetStatusSnapshot();
                            string storageDir = _hostController.Config.StoragePolicy.StorageRootOverride ?? AppPaths.DataDir;
                            guestAdmission = await _hostController.EvaluateAdmissionAsync(
                                storageDir,
                                request: new GuestResourceRequest(ActiveInstances: 1),
                                requireHypervisor: false,
                                ct: ct).ConfigureAwait(false);

                            bool ok = guestAdmission.Allowed;
                            bool lowMem = IsLowMemoryHost(hostSnap);
                            string summary = ok
                                ? (lowMem
                                    ? "Đủ tài nguyên (đã kích hoạt chế độ tối ưu laptop 8 GB RAM)."
                                    : "CPU, RAM, GPU và Disk đáp ứng yêu cầu ảo hóa.")
                                : $"Tài nguyên chưa đủ: {guestAdmission.Reason}";
                            if (ok) _checkpoints.RecordVerifiedStep(step, sig, summary);
                            stepResults.Add(new SetupStepResult(step, GetStepTitle(step), ok, false, false, summary,
                                $"Allowed={guestAdmission.Allowed}; Reason={guestAdmission.Reason}; LowMem={lowMem}", stepSw.ElapsedMilliseconds));
                            break;
                        }

                        case SetupStepId.StackVerificationL2ToL5:
                        {
                            diagReport = await _hostController.DiagnosticsEngine.RunDiagnosticsAsync(
                                targetAvdRootIniPath: request.TargetAvdRootIniPath,
                                forceRefresh: request.ForceRefresh,
                                ct: ct).ConfigureAwait(false);

                            bool ok = diagReport.OverallReadiness is ReadinessState.Ready or ReadinessState.Degraded;
                            string summary = $"Kiểm chứng L2–L5 hoàn tất: {diagReport.UiSummaryLine}";
                            if (ok) _checkpoints.RecordVerifiedStep(step, sig, summary);
                            stepResults.Add(new SetupStepResult(step, GetStepTitle(step), ok, false, false, summary,
                                $"Overall={diagReport.OverallReadiness}; Findings={diagReport.Findings.Count}; Blocker={diagReport.PrimaryBlocker?.ErrorCode ?? "None"}",
                                stepSw.ElapsedMilliseconds));
                            break;
                        }

                        case SetupStepId.ReadinessSynthesis:
                        {
                            hostSnap ??= _hostController.GetStatusSnapshot();
                            diagReport ??= await _hostController.DiagnosticsEngine.RunDiagnosticsAsync(
                                targetAvdRootIniPath: request.TargetAvdRootIniPath,
                                forceRefresh: false,
                                ct: ct).ConfigureAwait(false);

                            var matrix = LayerReadinessMapper.BuildLayerMatrix(hostSnap, diagReport, qaReports);
                            int verifiedCount = matrix.Count(l => l.Status == LayerVerificationStatus.VerifiedPass);
                            int pendingCount = matrix.Count(l => l.Status == LayerVerificationStatus.Pending);
                            bool ok = diagReport.OverallReadiness is ReadinessState.Ready or ReadinessState.Degraded;
                            string summary = $"Tổng hợp 10 Layer: {verifiedCount} đạt, {pendingCount} PENDING.";
                            if (ok) _checkpoints.RecordVerifiedStep(step, sig, summary);
                            stepResults.Add(new SetupStepResult(step, GetStepTitle(step), ok, false, false, summary,
                                string.Join(" | ", matrix.Select(m => $"{m.Layer}={m.StatusLabel}")), stepSw.ElapsedMilliseconds));
                            break;
                        }

                        case SetupStepId.BuildQaFixtures:
                        {
                            qaReports = await RunQaFixtureBuildsAsync(request, ct).ConfigureAwait(false);
                            if (qaReports.Count == 0)
                            {
                                stepResults.Add(new SetupStepResult(step, GetStepTitle(step), false, false, true,
                                    "Không tìm thấy thư mục QA fixture APK trong workspace.",
                                    "Checked tests/AndroidBinderFixture, AndroidMemoryFixture, AndroidFilesystemFixture", stepSw.ElapsedMilliseconds));
                            }
                            else
                            {
                                int passCount = qaReports.Count(r => r.Success);
                                bool ok = passCount == qaReports.Count;
                                string summary = $"Build QA APK: {passCount}/{qaReports.Count} fixture đạt.";
                                if (ok) _checkpoints.RecordVerifiedStep(step, sig, summary);
                                stepResults.Add(new SetupStepResult(step, GetStepTitle(step), ok, false, false, summary,
                                    string.Join(" | ", qaReports.Select(r => $"{r.FixtureName}:Success={r.Success}")), stepSw.ElapsedMilliseconds));
                            }
                            break;
                        }

                        case SetupStepId.GuestRuntimeVerification:
                        {
                            string storageDir = _hostController.Config.StoragePolicy.StorageRootOverride ?? AppPaths.DataDir;
                            guestAdmission = await _hostController.EvaluateAdmissionAsync(
                                storageDir,
                                request: new GuestResourceRequest(ActiveInstances: 1),
                                requireHypervisor: true,
                                requireFreshMemory: true,
                                ct: ct).ConfigureAwait(false);

                            if (!guestAdmission.Allowed)
                            {
                                stepResults.Add(new SetupStepResult(step, GetStepTitle(step), false, false, true,
                                    $"Guest bị chặn bởi Admission Control: {guestAdmission.Reason}",
                                    $"AdmissionAllowed=false; Reason={guestAdmission.Reason}", stepSw.ElapsedMilliseconds));
                                break;
                            }

                            bool guestConfirmed = request.AllowGuestLaunch;
                            if (!guestConfirmed && request.GuestAdmissionConfirmationCallback is not null)
                                guestConfirmed = await request.GuestAdmissionConfirmationCallback(guestAdmission, ct).ConfigureAwait(false);

                            if (!guestConfirmed)
                            {
                                stepResults.Add(new SetupStepResult(step, GetStepTitle(step), true, false, true,
                                    "Admission Control đạt điều kiện; giữ Guest ở trạng thái chờ xác nhận khởi chạy.",
                                    "AllowGuestLaunch=false (Admission passed, launch gated)", stepSw.ElapsedMilliseconds));
                                break;
                            }

                            var obs = _hostController.DiagnosticsEngine.ObserveRuntimeState();
                            string summary = $"Admission Control đạt; trạng thái runtime hiện tại: {obs}.";
                            _checkpoints.RecordVerifiedStep(step, sig, summary);
                            stepResults.Add(new SetupStepResult(step, GetStepTitle(step), true, false, false, summary,
                                $"AdmissionAllowed=true; RuntimeObservation={obs}", stepSw.ElapsedMilliseconds));
                            break;
                        }

                        case SetupStepId.AcceptanceReport:
                        {
                            hostSnap ??= _hostController.GetStatusSnapshot();
                            diagReport ??= await _hostController.DiagnosticsEngine.RunDiagnosticsAsync(
                                targetAvdRootIniPath: request.TargetAvdRootIniPath,
                                forceRefresh: false,
                                ct: ct).ConfigureAwait(false);

                            bool allCorePassed = stepResults.Where(s => !s.SkippedByGate).All(s => s.Success);
                            string summary = allCorePassed
                                ? "Nghiệm thu Setup Wizard: Hệ thống L1–L5 đạt điều kiện vận hành; L6–L10 giữ trạng thái PENDING."
                                : "Nghiệm thu Setup Wizard: Có bước chưa đạt hoặc đang bị chặn, xem chi tiết chẩn đoán.";
                            stepResults.Add(new SetupStepResult(step, GetStepTitle(step), allCorePassed, false, false, summary,
                                $"Steps={stepResults.Count}; Failed={stepResults.Count(s => !s.Success && !s.SkippedByGate)}", stepSw.ElapsedMilliseconds));
                            break;
                        }
                    }
                }

                hostSnap ??= _hostController.GetStatusSnapshot();
                var layers = LayerReadinessMapper.BuildLayerMatrix(hostSnap, diagReport, qaReports);
                bool overallOk = stepResults.Count > 0 && stepResults.Where(s => !s.SkippedByGate).All(s => s.Success);

                string headline = overallOk
                    ? "Hoàn tất thiết lập & kiểm chứng Emulator (L1–L5)."
                    : "Quy trình thiết lập hoàn tất với cảnh báo hoặc mục bị chặn.";

                string acceptance = BuildAcceptanceText(stepResults, layers);
                string diagDetail = string.Join("\n", stepResults.Select(s => $"[{s.Step}] {s.Title}: {s.DiagnosticsDetail}"));

                return new SetupWizardReport(
                    option,
                    overallOk,
                    Cancelled: false,
                    LowMemoryAdaptiveMode: IsLowMemoryHost(hostSnap),
                    Headline: headline,
                    AcceptanceSummary: acceptance,
                    Steps: stepResults,
                    Layers: layers,
                    DiagnosticsReport: diagReport,
                    GuestAdmission: guestAdmission,
                    DiagnosticsDetail: diagDetail,
                    CompletedAtUtc: DateTimeOffset.UtcNow,
                    TotalDurationMs: totalSw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException)
            {
                _checkpoints.RestoreRollbackSnapshot(rollbackCheckpoint);
                if (sdkPathMutated)
                    _hostController.TryUpdateAndroidSdkPath(previousSdkPath, out _);

                var snap = _hostController.GetStatusSnapshot();
                return new SetupWizardReport(
                    option,
                    OverallSuccess: false,
                    Cancelled: true,
                    LowMemoryAdaptiveMode: IsLowMemoryHost(snap),
                    Headline: "Đã hủy tác vụ thiết lập và khôi phục cấu hình trước đó.",
                    AcceptanceSummary: "Checkpoint và cấu hình SDK hợp lệ trước đó đã được giữ nguyên.",
                    Steps: Array.Empty<SetupStepResult>(),
                    Layers: LayerReadinessMapper.BuildLayerMatrix(snap, null),
                    DiagnosticsReport: null,
                    GuestAdmission: null,
                    DiagnosticsDetail: "OperationCanceledException -> Rollback completed.",
                    CompletedAtUtc: DateTimeOffset.UtcNow,
                    TotalDurationMs: totalSw.ElapsedMilliseconds);
            }
            finally
            {
                _singleFlightGate.Release();
            }
        }

        private async Task<List<FixtureBuildReport>> RunQaFixtureBuildsAsync(SetupWizardRequest request, CancellationToken ct)
        {
            var dirs = request.QaFixtureDirectories ?? DiscoverDefaultQaFixtureDirectories();
            var reports = new List<FixtureBuildReport>();
            if (dirs.Count == 0) return reports;

            string outRoot = Path.Combine(AppPaths.CacheDir, "qa-fixtures-build");
            Directory.CreateDirectory(outRoot);

            foreach (string dir in dirs)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir)) continue;

                string name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string outDir = Path.Combine(outRoot, name);
                var report = await _hostController.BuildToolchain.BuildProjectFixtureAsync(
                    dir,
                    outDir,
                    forceRebuild: request.ForceRefresh,
                    ct: ct).ConfigureAwait(false);
                reports.Add(report);
            }

            return reports;
        }

        private static IReadOnlyList<string> DiscoverDefaultQaFixtureDirectories()
        {
            string? repoRoot = FindRepoRoot();
            if (repoRoot is null) return Array.Empty<string>();

            string[] candidates =
            {
                Path.Combine(repoRoot, "tests", "AndroidBinderFixture"),
                Path.Combine(repoRoot, "tests", "AndroidMemoryFixture"),
                Path.Combine(repoRoot, "tests", "AndroidFilesystemFixture"),
            };

            return candidates.Where(Directory.Exists).ToArray();
        }

        private static string? FindRepoRoot()
        {
            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppPaths.AppDir })
            {
                string? current = start;
                for (int i = 0; i < 6 && current is not null; i++)
                {
                    if (File.Exists(Path.Combine(current, "AndroidSyncControl.sln")))
                        return current;
                    current = Directory.GetParent(current)?.FullName;
                }
            }
            return null;
        }

        private static IReadOnlyList<SetupStepId> ResolveStepsForMenu(SetupMenuOption option) => option switch
        {
            SetupMenuOption.SetupAndroidSdk => new[] { SetupStepId.HostEnvironmentInventory, SetupStepId.ValidAndroidSdkDiscovery },
            SetupMenuOption.DiscoverAndVerifyAvds => new[] { SetupStepId.ValidAndroidSdkDiscovery, SetupStepId.SystemImageAndAvdCheck },
            SetupMenuOption.CheckVmConfigAndResources => new[] { SetupStepId.HostEnvironmentInventory, SetupStepId.SystemImageAndAvdCheck, SetupStepId.HardwareResourceEvaluation },
            SetupMenuOption.BuildAndVerifyQaApks => new[] { SetupStepId.ValidAndroidSdkDiscovery, SetupStepId.BuildQaFixtures },
            SetupMenuOption.CheckAndroidServicesCompatibility => new[] { SetupStepId.StackVerificationL2ToL5, SetupStepId.ReadinessSynthesis },
            SetupMenuOption.RunFullSystemDiagnostics => new[]
            {
                SetupStepId.HostEnvironmentInventory,
                SetupStepId.ValidAndroidSdkDiscovery,
                SetupStepId.SystemImageAndAvdCheck,
                SetupStepId.HardwareResourceEvaluation,
                SetupStepId.StackVerificationL2ToL5,
                SetupStepId.ReadinessSynthesis,
                SetupStepId.AcceptanceReport,
            },
            SetupMenuOption.VerifyStockAvdRuntime => new[]
            {
                SetupStepId.HostEnvironmentInventory,
                SetupStepId.HardwareResourceEvaluation,
                SetupStepId.GuestRuntimeVerification,
            },
            _ => Array.Empty<SetupStepId>(),
        };

        private string BuildStepSignature(SetupStepId step, SetupWizardRequest request)
        {
            string sdk = request.TargetSdkPath ?? _hostController.Config.VirtualizationPolicy.ConfiguredSdkPath ?? string.Empty;
            string avd = request.TargetAvdRootIniPath ?? string.Empty;
            return $"{step}|sdk={sdk}|avd={avd}";
        }

        private static bool IsLowMemoryHost(HostInfrastructureStatusSnapshot? snap)
        {
            if (snap?.Hardware?.MemoryInfo is not { IsAvailable: true } mem) return false;
            return mem.TotalPhysicalBytes > 0 && mem.TotalPhysicalBytes <= 9L * 1024 * 1024 * 1024;
        }

        private static string BuildAcceptanceText(IReadOnlyList<SetupStepResult> steps, IReadOnlyList<LayerStatusSummary> layers)
        {
            int pass = steps.Count(s => s.Success);
            int l1To5Pass = layers.Take(5).Count(l => l.Status == LayerVerificationStatus.VerifiedPass);
            int l6To10Pending = layers.Skip(5).Count(l => l.Status == LayerVerificationStatus.Pending);
            return $"Bước hoàn tất: {pass}/{steps.Count} · Tầng L1–L5 đạt: {l1To5Pass}/5 · Tầng L6–L10 giữ PENDING: {l6To10Pending}/5.";
        }

        private static string GetStepTitle(SetupStepId step) => step switch
        {
            SetupStepId.HostEnvironmentInventory => "Kiểm kê môi trường Host",
            SetupStepId.ValidAndroidSdkDiscovery => "Phát hiện Android SDK hợp lệ",
            SetupStepId.SystemImageAndAvdCheck => "Kiểm tra system image và AVD",
            SetupStepId.HardwareResourceEvaluation => "Đánh giá CPU / RAM / GPU / Disk",
            SetupStepId.StackVerificationL2ToL5 => "Kiểm chứng SDK, Kernel, Framework, HAL",
            SetupStepId.ReadinessSynthesis => "Tổng hợp trạng thái sẵn sàng",
            SetupStepId.BuildQaFixtures => "Build QA fixtures",
            SetupStepId.GuestRuntimeVerification => "Kiểm chứng Guest khi đủ điều kiện",
            SetupStepId.AcceptanceReport => "Báo cáo nghiệm thu",
            _ => step.ToString(),
        };

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _singleFlightGate.Dispose();
        }
    }
}

