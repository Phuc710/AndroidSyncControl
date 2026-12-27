# 🏛️ Kiến Trúc Hệ Thống AndroidSyncControl (Architecture)

Tài liệu này mô tả chi tiết kiến trúc kỹ thuật của giải pháp **AndroidSyncControl**, bao gồm cấu trúc thư mục, cơ chế quản lý toolchain ADB/scrcpy, máy trạng thái kết nối và kỹ thuật nhúng cửa sổ scrcpy vào giao diện WPF.

---

## 1. Cấu Trúc Tổng Thể Dự Án

Dự án được tổ chức theo tiêu chuẩn **One Codebase · One Source Root (`src/`) · One Application · 10 Layers · Zero Duplicate Logic**:

```
AndroidSyncControl/
│
├── src/                                # Source Root duy nhất cho Production
│   ├── AndroidSyncControl/             # Ứng dụng Desktop chính (WPF .NET 8, win-x64)
│   │   ├── DataClass/                  # SettingData (lưu nguyên tử qua AtomicConfigStore)
│   │   ├── Infrastructure/             # AppPaths, Bootstrapper, Host (L1), Virtualization (L2), Kernel (L3), AndroidOs (L4)
│   │   ├── Localization/               # Từ điển đa ngôn ngữ (Strings.en.xaml, Strings.vi.xaml)
│   │   ├── Services/                   # Adb/, Device/, Proxy/ (Domain Services chuẩn hóa)
│   │   ├── Themes/                     # Colors.Dark.xaml, Colors.Light.xaml, Controls.xaml
│   │   ├── UI/                         # MainWindow, DeviceControlWindow, DeviceControlSidebar, Dialogs, ViewModels
│   │   └── Update/                     # UpdateManifest & UpdateService
│   └── AndroidSyncControl.Updater/     # Tiến trình Updater độc lập (Out-of-process rollback)
│
├── tests/
│   ├── AndroidSyncControl.Tests/       # Unit, Integration & Performance Regression Suite (xUnit)
│   ├── AndroidBinderFixture/           # QA Binder/AIDL Fixture (com.androidsynccontrol.qa.binder)
│   ├── AndroidMemoryFixture/           # QA Bounded Memory Fixture 16 MB (com.androidsynccontrol.qa.memory)
│   └── AndroidFilesystemFixture/       # QA Bounded Storage Fixture 4 MB (com.androidsynccontrol.qa.storage)
│
├── config/
│   └── settings.example.json           # Cấu hình mẫu chuẩn cho SettingData
│
├── installer/
│   └── setup.nsi                       # Kịch bản đóng gói NSIS Installer 64-bit
│
├── tools/
│   └── android/                        # Thư mục chứa Binary / Dependency runtime tập trung
│       ├── adb/                        # Bản thực thi ADB duy nhất (adb.exe v1.0.41 + dlls)
│       └── scrcpy/                     # Bản thực thi scrcpy (scrcpy.exe v3.1 + server)
│
├── scripts/
│   ├── build/                          # build.ps1, release.ps1, publish.ps1
│   ├── dev/                            # run.ps1
│   ├── setup/                          # setup.ps1
│   └── sync_release.ps1                # Đồng bộ bản build cục bộ không hardcode đường dẫn
│
├── docs/                               # Bộ tài liệu kiến trúc & vận hành
├── third_party/                        # Nguồn tham chiếu độc lập (tách khỏi production build)
├── research/                           # Tài liệu & prototype nghiên cứu cô lập (tách khỏi production build)
├── Directory.Build.props               # Kế thừa phiên bản SemVer thống nhất từ VERSION
├── VERSION                             # File SemVer phiên bản duy nhất
├── run.bat                             # Launcher tự động build Release & khởi chạy
└── AndroidSyncControl.sln              # Solution Visual Studio cấp gốc duy nhất
```

---

## 2. Cơ Chế AndroidToolchain (Single Canonical Resolver)

Thay vì hardcode các đường dẫn tương đối như `"../../platform-tools/adb.exe"` hay `"tools/scrcpy/adb.exe"` (dễ gây lỗi khi di chuyển hoặc chạy từ thư mục build `bin/`), lớp [`AndroidToolchain`](file:///c:/Users/Phucx/Desktop/ROOT_Shopee/src/AndroidSyncControl/UI/Helpers/AndroidToolchain.cs) hoạt động theo nguyên tắc:

1. **Quét ngược cây thư mục (Directory Traversal)**:
   - Lấy thư mục chạy hiện tại (`AppDomain.CurrentDomain.BaseDirectory`).
   - Cắt bỏ dấu gạch chéo cuối (`TrimEnd('\\', '/')`) và duyệt ngược lên các thư mục cha thông qua `DirectoryInfo.Parent`.
   - Tìm kiếm thư mục chuẩn:
     - `tools/android/adb/adb.exe`
     - `tools/android/scrcpy/scrcpy.exe`
2. **Fallback an toàn**:
   - Nếu không tìm thấy ở thư mục cha, kiểm tra ngay tại thư mục chứa file thực thi.
   - Cuối cùng trả về tên tiến trình trần (`"adb.exe"`, `"scrcpy.exe"`) để hệ thống tìm trong biến môi trường `PATH`.
3. **Đồng nhất môi trường scrcpy**:
   - Khi khởi động `scrcpy.exe`, supervisor luôn gán biến môi trường `ADB = AndroidToolchain.AdbPath` vào `ProcessStartInfo.EnvironmentVariables`. Điều này đảm bảo scrcpy và app WPF luôn dùng chung 1 adb server daemon, loại bỏ hoàn toàn lỗi *"ADB server version doesn't match"*.

---

## 3. Máy Trạng Thái Kết Nối (DeviceConnectionSupervisor)

[`DeviceConnectionSupervisor`](file:///c:/Users/Phucx/Desktop/ROOT_Shopee/src/AndroidSyncControl/UI/Helpers/DeviceConnectionSupervisor.cs) chịu trách nhiệm quản lý vòng đời kết nối với thiết bị Android theo mô hình hướng sự kiện:

### Sơ đồ chuyển đổi trạng thái

```
               ┌───────────────┐
               │  INITIALIZING │
               └───────┬───────┘
                       │
                       ▼
               ┌───────────────┐
               │   SEARCHING   │◄─────────────────────────────┐
               └───────┬───────┘                              │
                       │ (adb track-devices: phát hiện máy)   │
                       ▼                                      │
               ┌───────────────┐                              │
               │ DEVICE_FOUND  │                              │
               └───────┬───────┘                              │
                       │                                      │
                       ▼                                      │
               ┌───────────────┐                              │
               │  CONNECTING   │                              │
               └───────┬───────┘                              │
                       │ (Khởi chạy scrcpy thành công)        │
                       ▼                                      │
               ┌───────────────┐                              │
               │   CONNECTED   │                              │
               └───────┬───────┘                              │
                       │                                      │
                       │ (Rút cáp / Mất kết nối / Crash)      │
                       ▼                                      │
               ┌───────────────┐                              │
               │  DEVICE_LOST  │                              │
               └───────┬───────┘                              │
                       │                                      │
                       ▼                                      │
               ┌───────────────┐                              │
               │ RECONNECTING  ├──────────────────────────────┘
               └───────────────┘ (Thử lại với Backoff: 1s -> 2s -> 4s -> max 5s)
```

### Các ưu điểm kỹ thuật:
- **Hướng sự kiện qua `adb track-devices`**: Lắng nghe trực tiếp luồng stream stdout của lệnh `adb track-devices` thay vì dùng vòng lặp `while (true) { adb devices; sleep(1); }`. Tiết kiệm tối đa CPU máy tính.
- **Auto Reconnect & Exponential Backoff**: Khi scrcpy văng hoặc thiết bị chập chờn, supervisor tự động tính toán khoảng thời gian chờ tăng dần (1s, 2s, 4s, tối đa 5s) để thử lại mà không gây nghẽn tiến trình.
- **Không reset giao diện người dùng**: Khi mất kết nối, khung màn hình chuyển sang thông báo *"Reconnecting..."* chứ không phá hủy các thành phần điều khiển bên cạnh.

---

## 4. Kết Xuất Màn Hình D3D11 Nội Tuyến & Quản Trị Cấu Hình SSOT

### 4.1 Kết xuất trực tiếp qua `TqkLibrary.Scrcpy.Wpf` (`DeviceControlWindow`)
Thay vì spawn tiến trình `scrcpy.exe` rời bên ngoài và dùng Win32 `SetParent` (dễ gặp lỗi DPI scaling và airspace clipping), `DeviceControlWindow` kết nối trực tiếp trong tiến trình thông qua `ScrcpyControl` (Direct3D 11):
1. **Đồng bộ ADB chuẩn (`KR-01`)**: Gán `Adb.AdbPath = AndroidToolchain.AdbPath` trước khi khởi tạo phiên để dùng chung duy nhất 1 ADB daemon.
2. **Áp dụng cấu hình từ `SettingData` SSOT**: Đọc `MaxFps`, `MaxSize` và `IsAudio` trực tiếp từ `Singleton.Setting.Setting` (`%LOCALAPPDATA%\AndroidSyncControl\config\setting.json`).
3. **Giải phóng tài nguyên an toàn**: Hủy liên kết `ScrcpyUiView` và `Control` trên UI thread trước khi `Dispose()` phiên nền để tránh truy cập handle đã đóng.

---

## 5. Hợp Nhất Cấu Hình, Logging & Vòng Đời (Single Source of Truth)

Toàn bộ trạng thái động tuân thủ nghiêm ngặt ranh giới `AppPaths` (`%LOCALAPPDATA%\AndroidSyncControl\`):
- **Cấu hình nguyên tử (`AtomicConfigStore<T>`)**: Dùng chung cho cả `host-infrastructure.json` (`HostInfrastructureConfig`) và `setting.json` (`SettingData` qua `AppSettingStore`), kèm tự động di trú một chiều từ file JSON cũ nếu tồn tại.
- **Cấu hình Proxy (`proxies.json`)**: Lưu tập trung tại `AppPaths.ProxiesConfigFile` (tự động di trú từ `%APPDATA%` cũ nếu có).
- **Logging tập trung (`AppPaths.LogsDir`)**: Mọi nhật ký (`app.log`, `crash.log`, `scrcpy.log`) đều ghi vào `%LOCALAPPDATA%\AndroidSyncControl\logs\`, tuyệt đối không ghi vào thư mục cài đặt `Program Files`.
- **Đóng ứng dụng tất định (`ApplicationBootstrapper.Shutdown`)**: Dừng đồng bộ `DeviceConnectionSupervisor`, `ProxyPoolService` và `HostInfrastructureController` khi thoát.

---

## 6. Kiến Trúc Đóng Gói (Release) & Tự Động Cập Nhật (Update)

Chi tiết toàn diện về luồng phát hành và cập nhật được quy định tại [`docs/08-packaging-and-update.md`](file:///c:/Users/Phucx/Desktop/ROOT_Shopee/docs/08-packaging-and-update.md), vận hành dựa trên các nguyên tắc cốt lõi:

1. **Bảo Tồn Dữ Liệu 3 Tầng (3-Tier Isolation Invariant)**:
   - `Program Files`: Binary tĩnh chỉ đọc (`.exe`, `.dll`, `Runtime/adb`, `Runtime/scrcpy`).
   - `%LOCALAPPDATA%\AndroidSyncControl`: Trạng thái động người dùng (`config`, `logs`, `cache`, `updates`).
   - `%LOCALAPPDATA%\AndroidSyncControl\agent-data`: Tri thức bất biến của Agent (`playbooks`, `experiences`, `lessons`, `evaluations`). **Tuyệt đối không bị xóa bởi Installer hoặc Updater.**
2. **Pipeline Release 15 Bước Khép Kín (`release.ps1`)**:
   - Kiểm tra Git -> Đọc SemVer -> Clean & Restore -> Build Release -> Run Tests -> Publish Self-Contained -> Stage Layout -> **Smoke Test Runtime (`--health-check`)** -> Nén ZIP & Tính SHA-256 -> Sinh `update-manifest.json` -> Ký số -> Biên dịch NSIS Installer -> Verify Artifacts.
3. **Tiến Trình Cập Nhật Độc Lập (`AndroidSyncControl.Updater.exe`)**:
   - Tránh xung đột khóa file DLL/EXE trên Windows.
   - Tự động sao lưu phiên bản cũ (`.backup-<timestamp>`), giải nén bản mới, chạy `--health-check` xác thực; nếu có sự cố lập tức **tự động Rollback** về phiên bản an toàn trước đó.
4. **Khởi Động Không Chặn (Non-Blocking Startup)**:
   - UI WPF hiển thị ngay lập tức; việc kiểm tra cập nhật (`UpdateService`) chạy ngầm trong background sau khi app đã nạp xong.

---

## 7. Hạ Tầng Máy Chủ L1 (L1 Host Infrastructure Engineering)

Tầng nền móng **L1** quản lý phần cứng Windows Host, ảo hóa, tài nguyên CPU/RAM/GPU, lưu trữ/snapshot, cổng nội bộ, vòng đời tiến trình, cấu hình nguyên tử và giám sát thích ứng cho môi trường phát triển & QA Android (`AVD_01`).

### 7.1 Danh Sách Module & Đường Dẫn Canonical
Toàn bộ triển khai nằm tập trung trong `src/AndroidSyncControl/Infrastructure/Host/` (SSOT, không có bản sao V2):

| # | Module | File Canonical | Trách Nhiệm Cốt Lõi |
|---|---|---|---|
| L1.1 | Host Hardware Discovery | `Discovery/HostHardwareDiscovery.cs` | Đọc RAM (`GlobalMemoryStatusEx`), CPU topology (`GetLogicalProcessorInformationEx`), GPU 64-bit VRAM (Display Class Registry); tách static cache (5 phút) và dynamic cache (1 giây). |
| L1.2 | Hypervisor Management | `Virtualization/HypervisorCapabilityService.cs` | Kiểm tra WHPX trực tiếp qua `WinHvPlatform.dll!WHvGetCapability`, BIOS VT-x/AMD-V qua `kernel32!IsProcessorFeaturePresent(21)`, AEHD qua Registry; hỗ trợ `RunProcessAsync` chống deadlock pipe. |
| L1.3–1.5 | CPU / RAM / GPU Scheduler | `Resources/AdaptiveResourceScheduler.cs` | Lập ngân sách động, memory admission control, host reserve, hysteresis 4%, CPU contention awareness, chọn GPU backend (`host` / `angle_indirect` / `swiftshader_indirect`). |
| L1.6 | Storage & Snapshot | `Storage/SnapshotIntegrityManager.cs` | Streaming SHA-256 buffer 64 KB, kiểm chứng manifest + artifact (`FastMetadata`/`FullChecksum`), storage admission control theo volume thực tế, dọn dẹp file tạm an toàn. |
| L1.7 | Network Port Allocator | `Networking/PortAllocationService.cs` | Cấp phát cặp cổng loopback (even/odd) theo `OwnerToken`, xử lý race TOCTOU bằng bounded retry và thu hồi stale lease. |
| L1.8 | Process Lifecycle & Job Object | `Processes/InstanceLifecycleStateMachine.cs`, `Processes/WindowsJobObjectSupervisor.cs` | FSM thread-safe + circuit breaker + exponential backoff; giám sát tiến trình qua `SafeJobObjectHandle` (`KILL_ON_JOB_CLOSE`) và xác thực ownership theo `(PID, StartTimeUtc)`. |
| L1.9 | Host Observability | `Monitoring/HostMetricsRingBuffer.cs` | Ring buffer cố định, phân biệt rõ metric `Unavailable` (`null`) thay vì giả `0.0`, tính P50/P95/P99 có ngưỡng số mẫu, và `HostDiagnosticLogBuffer` lọc severity + chống trùng lặp. |
| L1.10 | Atomic Configuration | `Configuration/AtomicConfigStore.cs` | Envelope v2 tích hợp payload + SHA-256 trong 1 giao dịch nguyên tử, hỗ trợ migration từ JSON cũ và khôi phục tự động từ `.bak` đã xác minh. |
| Root | Composition Controller | `HostInfrastructureController.cs` | Điều phối 9 service L1, vòng lặp giám sát thích ứng (`Idle`/`Active`/`Pressure`/`Transition`), đánh giá `HostHealthState` và coalescing sự kiện UI. |

### 7.2 Production Callers & Configuration Policies
- **Production Callers:** `Infrastructure/ApplicationBootstrapper.cs` (khởi tạo & `Shutdown()`), `App.xaml.cs` (`OnExit`), `UI/MainWindow.xaml.cs` (khởi tạo bất đồng bộ không chặn UI + `StartMonitoring()` + coalescing `Dispatcher.InvokeAsync` lên `txtFooterSummary`).
- **Centralized Config (`%LOCALAPPDATA%\AndroidSyncControl\config\host-infrastructure.json`):** hợp nhất 5 policy có `Validate()`: `ResourcePolicyConfig`, `StoragePolicyConfig`, `ProcessLifecyclePolicy`, `PortAllocationPolicy`, và `ObservabilityPolicyConfig`.

### 7.3 Lệnh Build & Kiểm Thử Chuẩn (.NET 8 SDK)
```powershell
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
dotnet build AndroidSyncControl.sln -c Release --no-restore
dotnet test tests\AndroidSyncControl.Tests\AndroidSyncControl.Tests.csproj -c Release --no-build
```

### 7.4 Benchmark Đã Xác Minh (Release Build — AMD Ryzen 5 5625U, 6P/12L, 7.36 GB RAM)
- **Cold Init (`N=10`):** Median `3.05 ms`, P95 `10.64 ms` (giảm từ `3,953.41 ms` trước khi bỏ PowerShell/CIM).
- **Warm Init (`N=10`):** Median `0.81 ms`, P95 `0.93 ms`.
- **Hardware Cache Hit:** `0.09 µs` | **Admission Eval:** `0.098 ms` | **Concurrent Eval Throughput:** `16,053 ops/sec`.
- **Dynamic Telemetry Tick:** `4 µs`, cấp phát `3,036 bytes/cycle` | **Idle CPU Overhead:** `0.222%`.
- **Monitoring Shutdown:** `0.21–0.27 ms` | **Handle/Thread Stability (5 cycles):** `654 -> 654` handles, `38 -> 38` threads.
- **Streaming SHA-256 (32 MB):** `114–161 ms`, managed allocation `< 1 MB`.

### 7.5 Điều Kiện Phần Cứng & Giới Hạn Hiện Tại
- **Yêu cầu chạy Live AVD:** Cần tối thiểu `>= 4 GB` RAM vật lý khả dụng (đáp ứng `MinGuestRamMb + HostReserve + Overhead`) và bật **Windows Hypervisor Platform (WHPX)** (khuyến nghị thay cho AEHD EOL `2026-12-31`).
- **Giới hạn hiện tại:** CPU % và Frame Time trả về `MetricAvailability.Unavailable` (`null`) cho đến khi nối sensor hệ thống & compositor L2 ở Phase 02. Live AVD trên máy dev hiện tại đang `BLOCKED` bởi Admission Control do RAM trống thực tế chỉ còn `~405–503 MB` và WHPX chưa kích hoạt.

---

## 8. Tầng Ảo Hóa L2 (L2 Virtualization Engine Engineering)

Tầng **L2** tích hợp trực tiếp với **Android Emulator chính thức** trên nền hạ tầng L1 theo nguyên tắc **Hardware-Adaptive Virtualization** (khởi tạo lazy theo nhu cầu, backpressure khi thiếu RAM, không giả mạo định danh thiết bị ảo, không tạo service V2).

### 8.1 Danh Sách Module Canonical (`src/AndroidSyncControl/Infrastructure/Virtualization/`)

| # | Module | File Canonical | Trách Nhiệm Cốt Lõi |
|---|---|---|---|
| L2.1 | SDK & Engine Discovery | `AndroidSdkDiscoveryService.cs` | Phát hiện SDK/Emulator/Platform-Tools/System-Images/AVD theo biến môi trường & `VirtualizationEnginePolicyConfig` (zero hardcoding), tái sử dụng L1 `RunProcessAsync`, single-flight cache. |
| L2.2 | Standard AVD Config | `AvdConfigurationService.cs` | Parser INI an toàn (cap 1 MB, bảo toàn 122+ unknown keys & comments), kiểm chứng độc lập Config/Image/ABI/Resources/GPU/Snapshots, cập nhật nguyên tử có kiểm soát ownership + backup `.bak` + rollback. |
| L2.3 | Hardware Acceleration | `HardwareAccelerationVerifier.cs` | Mô hình 5 trục độc lập (`CPU`, `BIOS VT-x/AMD-V`, `WHPX Feature`, `HV Runtime`, `emulator -accel-check`), phát hiện xung đột probe, pre-flight độc lập với RAM admission, sinh hướng dẫn WHPX read-only. |
| L2.4 | Virtual Storage | `VirtualStorageService.cs` | Đọc header đĩa bounded (`stackalloc 1100 B`) nhận diện QCOW2/Ext4/Sparse/Raw/Unsupported, đo dung lượng vật lý qua Win32 `GetCompressedFileSizeW`, khử trùng lặp shared read-only base images, hoãn background scan khi thiếu RAM. |
| L2.5 | Adaptive Graphics | `AdaptiveGraphicsService.cs` | Kế thừa native DXGI (`IDXGIFactory1::EnumAdapters1`) + Registry driver trong `HostHardwareDiscovery`, phát hiện `SharedMemoryPressureRisk`, đánh giá backend AVD độc lập với RAM admission, giữ telemetry chưa đo ở trạng thái `Unavailable`. |
| L2.6 | Runtime Diagnostics | `RuntimeDiagnosticService.cs` | Mô hình sẵn sàng 9 trục (`Ready`/`Degraded`/`Blocked`/`Unsupported`/`Unknown`/`NotTested`), phân loại 13 nhóm root cause dựa trên bằng chứng, ghi vào L1 `HostDiagnosticLogBuffer`, xuất JSON có ẩn `<USER_HOME>` và `<REDACTED>`. |

### 8.2 Production Callers & Centralized Configuration
- **Composition Root:** `HostInfrastructureController` sở hữu toàn bộ 6 dịch vụ L2 theo cơ chế **Demand-Driven Lazy Initialization** (`SdkDiscovery`, `AvdConfiguration`, `AccelerationVerifier`, `VirtualStorage`, `GraphicsService`, `DiagnosticsEngine`) và giải phóng đồng bộ qua `DisposeL2Services()`.
- **UI Caller:** `UI/MainWindow.xaml.cs` chạy chẩn đoán nhẹ bất đồng bộ sau `InitializeAsync(ct)` và hiển thị `PrimaryBlocker` + `RecommendedAction` lên `txtFooterSummary`.
- **Configuration SSOT:** `VirtualizationEnginePolicyConfig` nằm trực tiếp trong `HostInfrastructureConfig` (lưu nguyên tử Envelope v2 qua `AtomicConfigStore`, cùng `ResourcePolicy`, `StoragePolicy`, `ProcessPolicy`, `PortPolicy`, `ObservabilityPolicy`).

### 8.3 Benchmark Đã Xác Minh (Release Build — 112/112 Tests PASS)
- **Fresh Dynamic RAM Refresh (không re-probe DXGI, `N=20`):** Median `0.031 ms`, P95 `0.031 ms` (`StartInstanceAsync` luôn dùng RAM tươi, không dùng diagnostic cache).
- **Dynamic Telemetry Cycle:** `0.0012–0.002 ms/tick`, cấp phát `1,296–1,464 B/cycle` (giảm `57–62%` sau L2-007).
- **RingBuffer `Summarize()` Cached (`N=20`):** `0 B` allocation (`P95 = 0.100 µs`); Post-Record in-place: `320 B` (không clone mảng).
- **Concurrent Admission Throughput (`5 × 800` evals):** Min `16,197` · Median `17,827` · P95/Max `20,057 ops/s`.
- **Native Handle & Soak Stability:** Sau warm-up 10 chu kỳ, handle giữ phẳng **`484 -> 484`** qua 20 chu kỳ init/monitor/dispose liên tiếp (`+0` leak); soak 5 giây giữ phẳng **`487` handles**, **`43` threads**, **`0.284%` Idle CPU**, shutdown **`0.18 ms`**.
- **Cold SDK Discovery / 9-Axis Diagnostics:** `231–262 ms` cold | `0.13–0.24 µs` cache hit (`72 B/call`).

### 8.4 Điều Kiện Vận Hành & Giới Hạn Hiện Tại
- **Yêu cầu chạy Live AVD:** RAM vật lý trống ổn định `>= 4 GB`, bật **Windows Hypervisor Platform (WHPX)** (khởi động lại Windows), và cấu hình `ANDROID_HOME` hoặc `VirtualizationPolicy.ConfiguredSdkPath` trỏ tới Android SDK hợp lệ.
- **Giới hạn hiện tại:** Live AVD boot time, Guest CPU/RAM usage và live rendering FPS chưa có số liệu (`BLOCKED` / `NOT MEASURED`) cho đến khi máy host đáp ứng đủ RAM trống và WHPX.

---

## 9. Tầng Nhân Linux & Trình Điều Khiển L3 (`L3 Linux Kernel Engineering`) & Dependency Governance

Tầng **L3** xây dựng hoàn chỉnh bộ công cụ kiểm chứng tương thích kernel, driver, Binder IPC, kế toán bộ nhớ Host–Guest, filesystem/partition, bảo mật dựa trên bằng chứng (DAG + Fail-Closed) và quan sát chuỗi thời gian $O(1)$ cho ảnh phát triển Android chính thức. Mọi module được sở hữu tập trung bởi `HostInfrastructureController` (khởi tạo lazy theo nhu cầu, zero duplicate worker, hoàn toàn read-only với system images).

### 9.1 Bảy Module Canonical Tầng L3 (`src/AndroidSyncControl/Infrastructure/Kernel/`)

| # | Module | File Canonical | Trách Nhiệm & Thuật Toán Cốt Lõi |
|---|---|---|---|
| L3.1 | Kernel Compatibility | `KernelImageVerificationService.cs` | Đọc header giới hạn 4 KB + seek 256 B (Linux x86 bzImage / ARM64 / ELF / Gzip), trích xuất phiên bản GKI thực tế (`5.15.119-android13-8`, `6.1.23-android14-4`), streaming `ArrayPool` SHA-256. |
| L3.2 | Device Driver Compatibility | `DeviceDriverCompatibilityService.cs` | Đánh giá 7 miền phần cứng ảo (Block, Network, Graphics, Audio, Input, USB Dev, Device Comm), kiểm chứng nhánh KMI GKI, phân tách `VerifiedOfficialImage` / `UnverifiedImage` / `ModifiedOrUnknownProvenance`. |
| L3.3 | Binder IPC Validation | `BinderIpcValidationService.cs` | Mô hình 5 trục Binder, phân tích hợp đồng AIDL dự án sở hữu (loại comment, giới hạn 64 KB), cưỡng chế namespace `com.androidsynccontrol.qa.`, tái sử dụng `tests/AndroidBinderFixture/`. |
| L3.4 | Guest Memory Engineering | `GuestMemoryValidationService.cs` | Kế toán 9 bucket tách biệt tuyệt đối Host (`Total`/`Available`/`Committed`), Engine (`ConfiguredGuestRam`/`Overhead`), Guest (`Unavailable`) và App (`Unavailable`), phân loại OOM chỉ khi có bằng chứng, fixture giới hạn 16 MB tại `tests/AndroidMemoryFixture/`. |
| L3.5 | Filesystem & Storage | `GuestFilesystemCompatibilityService.cs` | Nhận diện định dạng từ binary magic 4,128 B (`EXT4`/`EROFS`/`F2FS`/`GPT EFI PART`/`Android Sparse`/`LZ4 Ramdisk`/`UnformattedZeroedTemplate`), cưỡng chế ranh giới sở hữu, hạch toán 5 vùng lưu trữ, fixture 4 MB tại `tests/AndroidFilesystemFixture/`. |
| L3.6 | Intelligent Security Engine | `KernelSecurityVerificationEngine.cs` | Đồ thị DAG 6 nút (`O(|V|+|E|+|Ev|)`), cập nhật gia tăng qua Reverse-DAG BFS, phát hiện 5 lớp mâu thuẫn, phân cấp độ tin cậy (tuyệt đối không gán `Verified` cho `SelfDeclaredMetadata`), tổng hợp fail-closed không tính trung bình. |
| L3.7 | Kernel Observability | `KernelObservabilityAnalyzer.cs` + `HostMetricsRingBuffer.cs` | Vòng đệm cố định `O(1)` (`0 B/sample`): sliding mean, circular monotonic deques Min/Max, EMA, online OLS slope, hysteresis áp lực kéo dài, phân biệt GC sawtooth vs tăng trưởng đáy, event correlation có `CorrelationIsNotCausation = true`. |

### 9.2 Dependency Governance & Approved Resource Registry

Mọi dependency trong giải pháp tuân thủ nguyên tắc **Reuse First — Official & Verified Sources Only** (tuyệt đối không tích hợp repository không rõ nguồn gốc, modified APK hay công cụ can thiệp ứng dụng bên thứ ba):

| Thành phần / Dependency | Nguồn (Provenance) | Giấy phép | Phiên bản hiện hữu | Vai trò & Đánh giá rủi ro |
|---|---|---|---|---|
| `.NET 8.0 Windows Runtime / WPF` | Microsoft Official (`dotnet` SDK `8.0.428`) | MIT | `net8.0-windows` (x64) | Nền tảng ứng dụng chính; Win32 P/Invoke & DXGI trực tiếp, overhead thấp. |
| `TqkLibrary.AdbDotNet` / `Adb.Runtimes` / `Scrcpy` / `Scrcpy.Wpf` | NuGet (`AndroidSyncControl.csproj`) | MIT / Apache-2.0 | `1.0.36` / `33.0.2.2` / `4.1.6` | Phục vụ tầng UI/Scrcpy D3D11 nội tuyến (`SpicyTaco.AutoGrid` và `TqkLibrary.WpfUi` đã được loại bỏ hoàn toàn trong `TASK-ARCH-001`, triệt tiêu 100% cảnh báo `NU1701`). |
| `xUnit` & `Microsoft.NET.Test.Sdk` | NuGet (`AndroidSyncControl.Tests.csproj`) | Apache-2.0 / MIT | `2.7.0` / `2.5.7` / `17.9.0` | Chỉ nằm trong project test; 0 chi phí runtime production. |
| `Android SDK Platform-Tools` (`adb.exe`) & `Android Emulator` | Google Official Android SDK (`C:\Android\Sdk` & `tools/android/`) | Apache-2.0 / Android SDK | ADB `1.0.41` · Emulator `37.3.10.0` | Công cụ development/ảo hóa chính thức; kiểm tra động qua biến môi trường & config (zero hardcoding). |
| `Android SDK System Images` | Google Official SDK (`android-33` stock; `android-34` có cảnh báo provenance) | Android SDK License | API 33 (`5.15.119`) · API 34 (`6.1.23`) | Chỉ `android-33/google_apis/x86_64` đạt chuẩn Clean Baseline. |
| `Project-Owned QA Fixtures` | Nội bộ dự án (`tests/Android*Fixture/`) | Nội bộ dự án | `com.androidsynccontrol.qa.*` | 3 fixture giới hạn tài nguyên (Binder, Memory 16 MB, Filesystem 4 MB); không đụng ứng dụng bên thứ ba. |
| `JDK 17` (`javac 17.0.12`) + `platforms/android-34/android.jar` + `build-tools/34.0.0` | Oracle JDK / Google Android SDK | GPLv2+CE / Apache-2.0 | JDK `17.0.12` · API 34 · Build Tools `34.0.0` | Biên dịch, tạo AIDL stub, DEX (`d8`), đóng gói (`aapt2` + `zipalign`), ký và xác minh APK (`apksigner`) cho 3 QA fixtures dự án sở hữu. |

---

## 10. Tầng Hệ Điều Hành & System Image L4 (`L4 Android OS Engineering`)

Tầng **L4** triển khai theo chuẩn **Strict SRP · Zero God Class · Dependency-Aware Incremental Processing** dưới thư mục duy nhất `src/AndroidSyncControl/Infrastructure/AndroidOs/`, sở hữu tập trung bởi `HostInfrastructureController` (demand-driven lazy) và tổng hợp vào `RuntimeDiagnosticService`:

### 10.1 Ba Domain Module Tầng L4 (`src/AndroidSyncControl/Infrastructure/AndroidOs/`)

| # | Domain | Thư mục / File Canonical | Trách Nhiệm & Thuật Toán Cốt Lõi |
|---|---|---|---|
| L4.1 / L4.1B | Development Build Toolchain | `Build/` (`AndroidBuildToolchainService.cs`, `ToolchainDiscovery.cs`, `BuildPipeline.cs`, `BuildCache.cs`, `Models/`) | Phát hiện động JDK 17 (`java.home`), `android.jar` và `build-tools 34.0.0`; 6-stage Build DAG chính thức; Adaptive Build Admission tách biệt khỏi AVD RAM; 9-factor Content-Addressed Cache; đo peak subprocess working set bằng Win32 `K32GetProcessMemoryInfo`. |
| L4.2 | System Image & Partition Compatibility | `SystemImage/` (`SystemImageCompatibilityService.cs`, `PartitionCompatibilityEvaluator.cs`, `AndroidBuildPropParser.cs`, `Models/`) | 4-node DAG + BFS reverse invalidation; bounded 64 KB `AndroidBuildPropParser` (SSOT dùng chung với L3 `KernelSecurityVerificationEngine`); kiểm chứng chéo `build.prop` ↔ `source.properties` ↔ L3.1 kernel ↔ L3.5 partition headers ↔ Treble/DynamicPartition; giữ `SelfDeclaredMetadata` tách biệt khỏi xác minh mật mã. |
| L4.3 | Android Init & Boot Architecture | `Boot/` (`AndroidBootVerificationService.cs`, `BootEvidenceReader.cs`, `BootDependencyEvaluator.cs`, `BootTimelineReducer.cs`, `BootPerformanceAnalyzer.cs`, `Models/`) | 5-node static boot DAG + Kahn topological sort & cycle detection ($O(V+E)$); bounded 128 KB streaming `init.rc` parser bảo toàn thứ tự khai báo & trigger lặp (trả `UnaccessibleInsidePartition`/`Unknown` thay vì `Missing` với image đóng gói); streaming `BootTimelineReducer` $O(1)$ amortized (`0 B/event`, 11 milestone, `O(M+W)` bộ nhớ cố định, tách biệt ADB connected vs `AndroidBootCompletion`, cô lập session); `BootPerformanceAnalyzer` tách biệt `ColdBoot`/`SnapshotRestore`/`Restart` với Median/P95/EWMA/Variance và adaptive timeout có ngưỡng mẫu tối thiểu; phân biệt metadata cache với kiểm tra SHA-256 nội dung. |
| L4.3B | APK Management & Dev Network Diagnostics | `Packages/` (`ApkInventoryService.cs`, `ApkMetadataReader.cs`, `ApkCompatibilityEvaluator.cs`, `Models/`) + `Diagnostics/` (`DevelopmentToolDiscovery.cs`, `Models/`) | Đọc metadata `.apk`/`.xapk`/`.apks` chỉ đọc bằng ZIP central directory (không nạp cả APK vào RAM), incremental indexing $O(F)$, tra cứu $O(1)$ theo package ID, kiểm tra tương thích API/ABI/NativeBridge/Split với L4-002; đăng ký `ProxyPin` (`tools/proxypin/`, Apache-2.0) kiểm tra PE header, runtime DLLs, SHA-256 và chỉ cho phép khởi chạy thủ công phục vụ QA/Dev nội bộ. |
| L4.4 | System Configuration Consistency | `Configuration/` (`SystemConfigurationService.cs`, `ConfigurationSchemaValidator.cs`, `ConfigurationConsistencyEvaluator.cs`, `EffectiveConfigurationResolver.cs`, `ConfigurationDependencyIndex.cs`, `Models/`) | Phân giải độ ưu tiên tất định (`ExplicitOverride > PersistedStore > EnvironmentVariable > Default`) kèm phát hiện xung đột nguồn; đồ thị 12 nút tái sử dụng Kahn $O(V+E)$ và BFS reverse invalidation $O(V_{dirty}+E_{dirty})$; tái sử dụng `AtomicConfigStore` (validate-before-commit, verified `.bak` rollback, generation-aware cache chống stale mid-evaluation); tích hợp trục `SystemConfigurationReadiness` vào `RuntimeDiagnosticService`. |
| L4.5 | Android System Services | `SystemServices/` (`AndroidSystemServicesService.cs`, `SystemServicesDependencyEvaluator.cs`, `FrameworkServiceDiagnostics.cs`, `Models/`) | Đồ thị phụ thuộc 6 nút cho Framework System Services (Binder IPC, PackageManager, ActivityManager Lifecycle, FrameworkMemory, Permission Isolation); tái sử dụng L3 `BinderIpcValidationService`, L3 `GuestMemoryValidationService`, L4 `ApkInventoryService` & `SystemImageCompatibilityService`; phân loại lỗi ANR/Crash/DeadObject/LMK/Permission/Timeout; ring chẩn đoán cố định $O(1)$ (`0 B/event`); tích hợp trục `SystemServicesReadiness` vào `RuntimeDiagnosticService`. |
| L4.6 | Framework Resource Optimization | `Performance/` (`FrameworkPerformanceService.cs`, `MemoryPressureEvaluator.cs`, `DiagnosticSamplingPolicy.cs`, `FrameTimingAnalyzer.cs`, `Models/`) | Tối ưu tài nguyên Framework: ủy quyền hysteresis áp lực bộ nhớ về L1 `AdaptiveResourceScheduler` (SSOT, zero duplicate state machine), tách biệt Host/Guest/Framework/App; chính sách hiển thị dọc (`AnimationScale = 0.5x`, kiểm chứng qua L2 `AdaptiveGraphicsService`); `FrameTimingAnalyzer` $O(1)$ (`0 B/frame`); nền tảng pin `Simulated` cho L7; Logcat streaming giới hạn dung lượng, lọc severity, khử trùng lặp và ẩn dữ liệu nhạy cảm. |
| L4.7 | Unified Runtime Integration | `HostInfrastructureController` + `ServiceCompositionRegistry` + `RuntimeDiagnosticService` + L1–L4 SSOT | Tích hợp khép kín toàn bộ pipeline L1–L4; tách `ServiceCompositionRegistry` khỏi `HostInfrastructureController` (giảm ~330 dòng lặp lazy factory); thống nhất SSOT hysteresis về `AdaptiveResourceScheduler`; kiểm chứng 20 kịch bản tích hợp và ổn định soak. |

### 10.2 Tích Hợp, Resource Ownership & L5 Prerequisites
- **Composition Root:** `HostInfrastructureController` ủy quyền khởi tạo lazy và giải phóng đồng bộ toàn bộ 20 dịch vụ L2–L4 cho `ServiceCompositionRegistry` (`Infrastructure/Host/ServiceCompositionRegistry.cs`), giải phóng theo thứ tự ngược trong `Dispose()`.
- **Diagnostics Aggregation:** `RuntimeDiagnosticService` tổng hợp 6 trục L4 (`BuildToolchainReadiness`, `SystemImageCompatibilityReadiness`, `BootArchitectureReadiness`, `SystemConfigurationReadiness`, `SystemServicesReadiness`, `FrameworkPerformanceReadiness`) và ghi vào `HostDiagnosticLogBuffer`.
- **Trạng thái Live Guest & L5 Prerequisites (`C:\Android\Sdk`):**
  - Live Android Guest vẫn ở trạng thái **`BLOCKED / NOT TESTED`** (`TotalRAM=7,532 MB`, `FreeRAM=1,282 MB` < ngân sách `3,636 MB`, `WHPX` chưa bật — hiện đang chạy `AEHD 2.2` legacy).
  - **L5 Prerequisite Inventory (read-only):** `Android SDK` (`AVAILABLE`), `Android NDK 27.2.12479018` (`AVAILABLE`), `Build Tools 34.0.0 / aidl.exe` (`AVAILABLE`), `JDK 17.0.12` (`AVAILABLE`), `SDK CMake` (`MISSING`), `System Clang (PATH)` (`MISSING`), `Rust (rustc)` (`MISSING`), `VINTF tools` (`NOT TESTED / MISSING`).
- **UI Manual Launch:** `MainWindow.xaml` (View Quản Lý Proxy) cung cấp nút khởi chạy thủ công `ProxyPin (Dev QA)` ủy quyền hoàn toàn cho `HostInfrastructureController.DevelopmentTools.TryLaunchToolManualAsync("proxypin")` (không auto-launch, không chứa business logic trong UI).
- **Diagnostics Aggregation:** `RuntimeDiagnosticService` tổng hợp 3 trục L4 (`BuildToolchainReadiness`, `SystemImageCompatibilityReadiness`, `BootArchitectureReadiness`) và ghi vào `HostDiagnosticLogBuffer`.
- **Trạng thái Live Guest:** Các module L4 chỉ thao tác **read-only** trên official system images; Live Android Guest boot và instrumentation vẫn giữ trạng thái `NotTested` / `BLOCKED` cho đến khi Host RAM Admission và WHPX đạt điều kiện vận hành.


---

## 11. Tầng Native Runtime & HAL L5 (`L5 Native Runtime Engineering`)

Tầng **L5** triển khai dưới domain `src/AndroidSyncControl/Infrastructure/NativeRuntime/`, tái sử dụng hoàn toàn L1–L4 (`AndroidSdkDiscoveryService`, `HypervisorCapabilityService.RunProcessAsync`, `AndroidBuildToolchainService.EvaluateBuildResourceAdmission`, `BuildCache`, `SnapshotIntegrityManager`) và tích hợp qua `ServiceCompositionRegistry` + `RuntimeDiagnosticService`.

### 11.1 Modules L5.1 — Native Toolchain, ELF & ABI (`TASK-L5-001`)

| Thành phần | File Canonical | Trách Nhiệm & Đặc Tính Kỹ Thuật |
|---|---|---|
| Models | `Models/NativeRuntimeModels.cs` | Immutable records & enums (`ElfVerificationStatus`, `ElfMetadataReport`, `NativeToolchainInventory`, `NativeAbiCompatibilityReport`, `NativeBuildVerificationReport`). |
| ELF Parser | `ElfMetadataReader.cs` | Read-only bounded 64-byte header inspection (`ELF32`/`ELF64`, Little/Big Endian, `e_type`, `e_machine`, `e_version`), kiểm tra tràn số nguyên (`checked` `ulong`) cho bảng Program/Section Header, $O(1)$ time & memory. |
| NDK Discovery | `NativeToolchainDiscoveryService.cs` | Tái sử dụng `AndroidSdkDiscoveryService`, single-flight + version-aware cache, phát hiện NDK `27.2.12479018` (`r27c`), bundled LLVM Clang `18.0.3`, `ld.lld`, `sysroot`, `llvm-*`, `meta/abis.json`, `meta/platforms.json`, và optional CMake/Ninja/Rust. |
| ABI Evaluator | `NativeAbiCompatibilityEvaluator.cs` | Đối chiếu ELF actual ABI ↔ declared ABI ↔ NDK API range `[21..35]` ↔ Guest system image ABI; tách bạch `CanCompileForTargetAbi` với `IsCompatibleWithSystemImage` và luôn giữ `LiveExecutionVerified = false` nếu chưa chạy trên Guest. |
| Build Verifier | `NativeBuildVerificationService.cs` | Build C/C++ QA fixture (`tests/AndroidNativeQaFixture/`) qua NDK `clang++`, dùng chung `BuildCache` & L1/L4 `EvaluateBuildResourceAdmission`, hỗ trợ cancellation-safe cleanup và xác minh ELF + SHA-256. |

### 11.2 Modules L5.2 — ART Runtime & DEX Execution (`TASK-L5-002`)

| Thành phần | File Canonical | Trách Nhiệm & Đặc Tính Kỹ Thuật |
|---|---|---|
| Models | `Art/Models/ArtRuntimeModels.cs` | Immutable contracts (`DexVerificationStatus`, `ArtEvidenceOrigin`, `ArtCompilationMode`, `DexMetadataReport`, `ArtCompatibilityReport`, `ArtObservationSample`, `ArtPerformanceSnapshot`, `ArtVerificationReport`). |
| DEX Parser | `Art/DexMetadataReader.cs` | Read-only bounded 112-byte DEX header parser (`035`–`041`, Little/Big Endian, `declaredFileSize`, `header_size == 0x70`, overflow-safe section bounds), $O(1)$ hot path, luôn đặt `RuntimeLoadVerified = false`. |
| Evaluator | `Art/ArtCompatibilityEvaluator.cs` | Pure validation mapping DEX version → minimum Android API (`035→1`, `037→24`, `038→26`, `039→28`, `040→34`, `041→35`) và đối chiếu build toolchain / system image API. |
| Analyzer | `Art/ArtPerformanceAnalyzer.cs` | Bounded circular window, incremental aggregation $O(1)$, event deduplication, invalid-sample rejection, và session isolation (`Reset(newSessionId)`). |
| Orchestrator | `Art/ArtRuntimeVerificationService.cs` | Tái sử dụng L4 `AndroidBuildToolchainService` (Java → `d8` → `classes.dex` → APK) cho `AndroidMemoryFixture` + `ArtRuntimeWorkloadProbe.java`, single-flight & generation-aware cache; khi Guest chưa chạy giữ `LiveArtRuntimeVerified = false` và `ArtRuntimeMetricsStatus = "NOT MEASURED"`. |

### 11.3 Modules L5.3 — JNI & Native Library Lifecycle (`TASK-L5-003`)

| Thành phần | File Canonical | Trách Nhiệm & Đặc Tính Kỹ Thuật |
|---|---|---|
| DEX 041 Fix | `Art/DexMetadataReader.cs` | Chỉ hỗ trợ DEX `035`–`040` (header 112 byte); trả `DexVerificationStatus.Unsupported` cho DEX `041` (container header 120 byte theo đặc tả AOSP). |
| Models | `Jni/Models/JniRuntimeModels.cs` | `NativeLibraryLifecycleState` (`NotBuilt` → `Built` → `MetadataVerified` → `AbiCompatible` → `Packaged` → `RuntimeLoadVerified` → `ExecutionVerified`), `JniContractStatus`, `JniVerificationReport`. |
| Contract Evaluator | `Jni/JniContractEvaluator.cs` | Kiểm chứng typed JNI contract (`NativeQaJniBridge`): signature regex, return/param types, `MaxArrayElements <= 65,536`, `MaxBufferBytes <= 16 MB`, buffer ownership flags. |
| Lifecycle Verifier | `Jni/NativeLibraryLifecycleVerifier.cs` | Tái sử dụng `ElfMetadataReader` & `NativeAbiCompatibilityEvaluator` + SHA-256; không đồng nhất kiểm chứng ELF trên host với `RuntimeLoadVerified` hay `ExecutionVerified`. |
| Orchestrator | `Jni/JniVerificationService.cs` | Phối hợp build đồng bộ `AndroidNativeQaFixture` (`native_qa_jni.cpp` qua NDK `<jni.h>`) và `AndroidMemoryFixture` (`NativeQaJniBridge.java` qua L4 pipeline), single-flight + generation-aware cache; giữ `LiveJniRuntimeVerified = false` và `JniRuntimeMetricsStatus = "NOT MEASURED"` khi Guest chưa chạy. |

### 11.4 Modules L5.4 — HAL Interface Architecture (`TASK-L5-004`)

| Thành phần | File Canonical | Trách Nhiệm & Đặc Tính Kỹ Thuật |
|---|---|---|
| JNI Packaging Fix | `BuildPipeline.cs` + `JniVerificationService.cs` + `NativeQaJniBridge.java` | Đóng gói `lib/<abi>/*.so` không nén trước `zipalign -p 4` và `apksigner`; kiểm chứng `.so` thực sự nằm trong APK bằng `ApkMetadataReader` + `ZipArchive` SHA-256; dùng `AtomicLong.getAndSet(0L)` cho `OwnedNativeBuffer.close()`. |
| Models | `Hal/Models/HalInterfaceModels.cs` | `HalTransportType` (`Aidl`/`Hidl`/`Legacy`/`Unknown`), `HalCompatibilityStatus` (`CompatibleStatic`, `Incompatible`, `Unsupported`, `Conflicting`, `Unknown`, `NotTested`, `RuntimeBlocked`). |
| Reader | `Hal/HalContractReader.cs` | Bounded read-only JSON manifest parser (tối đa `2 MB`, `20,000` entries), phát hiện duplicate & conflicting metadata, không nạp hay thực thi binary. |
| Dependency Evaluator | `Hal/HalDependencyEvaluator.cs` | Tái sử dụng `BootDependencyEvaluator.TopologicalSort` ($O(V + E)$), phát hiện missing dependency, cycle, và incremental reverse-dependency invalidation. |
| Compatibility Evaluator | `Hal/HalCompatibilityEvaluator.cs` | Đánh giá 6 trục tĩnh, giữ `RuntimeAvailable = false`, `RuntimeContractVerified = false`, không nâng `CompatibleStatic` thành `RuntimeVerified`. |
| Orchestrator | `Hal/HalVerificationService.cs` | Bounded cache (`<= 64` entries), single-flight, cancellation, L1 memory-pressure backpressure; giữ `LiveHalRuntimeVerified = false` và `HalRuntimeMetricsStatus = "NOT MEASURED"` khi Guest chưa chạy. |
