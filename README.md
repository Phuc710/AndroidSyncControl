# AndroidSyncControl

**Unified Windows (.NET 8 WPF x64) Android Development, Hardware-Adaptive Virtualization, and Multi-Device QA Platform.**

Built on a strict **Bottom-Up Architecture (Host → Virtualization → Kernel → Android OS → Application)** with **One Source Root (`src/`)**, **Single Source of Truth (SSOT)** configuration and lifecycle management, and **Zero Duplicate Logic**.

---

## 1. Architectural Overview (10-Layer Roadmap Alignment)

| Layer | Domain | Canonical Location (`src/AndroidSyncControl/`) | Status |
|---|---|---|---|
| **L1** | Host Infrastructure (Hardware, WHPX/AEHD, CPU/RAM/GPU Scheduler, Snapshots, Ports, Job Objects, RingBuffer, AtomicConfigStore) | `Infrastructure/Host/` | Production Verified |
| **L2** | Virtualization Engine (Official Android SDK/AVD Discovery, Safe INI Parser, 5-Axis Accel, Virtual Storage, DXGI Graphics, 9-Axis Diagnostics) | `Infrastructure/Virtualization/` | Production Verified |
| **L3** | Linux Kernel Engineering (GKI Image Verifier, Driver KMI, Binder AIDL Validator, 9-Bucket Memory, Filesystem Magic, Fail-Closed Security DAG, $O(1)$ Observability) | `Infrastructure/Kernel/` | Production Verified |
| **L4** | Android OS & Build Toolchain Engineering (Official JDK/SDK/AIDL/AAPT2/D8 Build Pipeline & Content-Addressed Incremental Cache) | `Infrastructure/AndroidOs/` | Active Development |
| **L5–L8** | Device Communication, Telemetry, Network/Proxy Gateway & Package/Media Services | `Services/Adb/`, `Services/Device/`, `Services/Proxy/` | Production Verified |
| **L9–L10** | Native WPF Multi-Device Dashboard, In-Process D3D11 Scrcpy Control & Out-of-Process Rollback Updater | `UI/`, `Update/`, `src/AndroidSyncControl.Updater/` | Production Verified |

---

## 2. Repository Layout

```text
ROOT_Shopee/
├── src/                                # Single Production Source Root
│   ├── AndroidSyncControl/             # Main .NET 8 WPF Application (win-x64)
│   │   ├── DataClass/                  # Canonical SettingData model
│   │   ├── Infrastructure/             # AppPaths, Bootstrapper, L1 Host, L2 Virtualization, L3 Kernel, L4 AndroidOs
│   │   ├── Localization/               # DynamicResource i18n dictionaries (Strings.en.xaml, Strings.vi.xaml)
│   │   ├── Services/                   # Modular Adb, Device, and Proxy/Gateway services
│   │   ├── Themes/                     # Dynamic Light/Dark palettes & control styles
│   │   ├── UI/                         # MainWindow, DeviceControlWindow, DeviceControlSidebar, Dialogs, ViewModels
│   │   └── Update/                     # OTA Manifest & UpdateService
│   └── AndroidSyncControl.Updater/     # Independent Out-of-Process Rollback Updater
├── tests/
│   ├── AndroidSyncControl.Tests/       # xUnit Unit, Integration & Performance Regression Suite
│   ├── AndroidBinderFixture/           # Project-owned QA AIDL/Binder fixture (com.androidsynccontrol.qa.binder)
│   ├── AndroidMemoryFixture/           # Project-owned 16 MB bounded memory fixture (com.androidsynccontrol.qa.memory)
│   └── AndroidFilesystemFixture/       # Project-owned 4 MB bounded storage fixture (com.androidsynccontrol.qa.storage)
├── config/
│   └── settings.example.json           # Reference template for SettingData
├── tools/android/                      # Canonical runtime binaries (adb v1.0.41, scrcpy v3.1)
├── scripts/                            # Build, dev, setup, and release automation
├── installer/                          # NSIS 64-bit installer script (setup.nsi)
├── docs/                               # System architecture & operational documentation
├── third_party/                        # Isolated external reference repositories (excluded from production build)
├── research/                           # Isolated research & legacy prototypes (excluded from production build)
├── Directory.Build.props               # Unified SemVer propagation from root VERSION
├── VERSION                             # Single Source of Truth semantic version
├── run.bat                             # 1-Click incremental Release build & launcher
└── AndroidSyncControl.sln              # Unified Visual Studio Solution
```

---

## 3. Single Source of Truth (SSOT) Invariants

1. **3-Tier Data & Configuration Isolation (`AppPaths`)**:
   - **Tier 1 (Read-Only Binaries):** `Program Files\AndroidSyncControl` (or build output) — zero runtime config or log writes.
   - **Tier 2 (User Configuration & Logs):** `%LOCALAPPDATA%\AndroidSyncControl\config\` (`host-infrastructure.json`, `setting.json` via transactional Envelope v2 `AtomicConfigStore<T>`, and `proxies.json`) and `%LOCALAPPDATA%\AndroidSyncControl\logs\` (`app.log`, `crash.log`, `scrcpy.log`).
   - **Tier 3 (Persistent Agent Data):** `%LOCALAPPDATA%\AndroidSyncControl\agent-data\` — never deleted by installer or updater.
2. **Canonical ADB Toolchain (`AndroidToolchain`)**:
   - Resolves `<AppDir>/Runtime/adb/adb.exe` in packaged installs and `tools/android/adb/adb.exe` in development workspaces so `AdbExecutor`, `DeviceConnectionSupervisor`, and `TqkLibrary.Scrcpy` always share a single ADB daemon.
3. **Deterministic Process & Resource Lifecycle (`ApplicationBootstrapper`)**:
   - Coordinates `HostInfrastructureController` (L1–L4), `DeviceConnectionSupervisor` (`adb track-devices`), and `ProxyPoolService` startup and deterministic `Shutdown()`.

---

## 4. Build, Test & Run

```powershell
# 1. Verify local ADB/scrcpy toolchain
.\scripts\setup\setup.ps1

# 2. Build solution (Release x64)
.\scripts\build\build.ps1 -Configuration Release

# 3. Run full xUnit regression test suite
dotnet test tests\AndroidSyncControl.Tests\AndroidSyncControl.Tests.csproj -c Release --no-build

# 4. Launch application (incremental Release build + run)
.\run.bat
```
