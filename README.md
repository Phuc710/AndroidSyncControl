# AndroidSyncControl

> **High-performance, low-latency Android Screen Mirroring, Telemetry Diagnostics & Multi-Device ADB Control Suite for Windows (.NET 8.0 WPF, x64).**

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20(x64)-0078D6.svg)](#)
[![Framework](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4.svg)](#)
[![ADB](https://img.shields.io/badge/ADB-1.0.41-2EA44F.svg)](#)
[![scrcpy](https://img.shields.io/badge/scrcpy-3.1-F97316.svg)](#)
[![Tests](https://img.shields.io/badge/Tests-41%20Passing-2EA44F.svg)](#)

**AndroidSyncControl** is a native Windows desktop application engineered in **C# / .NET 8.0 WPF** for real-time Android device mirroring, hardware/network telemetry inspection, and multi-device ADB orchestration. Rather than wrapping external windows loosely or relying on brittle polling, it integrates **Win32 HWND reparenting**, an **event-driven ADB finite state machine**, **adaptive video codec fallback**, and a **local TCP proxy gateway** into a single modular architecture.

---

## Preview

| Main Dashboard | Device Connection & Sidebar | Auto-Updater |
| :---: | :---: | :---: |
| ![Main Dashboard](docs/assets/Main.png) | ![Device Connection](docs/assets/reconnect.png) | ![Auto-Updater](docs/assets/update.png) |

---

## Core Engineering Highlights

### 1. Native Win32 HWND Embedding (`ScrcpyHwndHost`)
`scrcpy` renders video via an independent **SDL2** native window. To embed it seamlessly inside the WPF visual tree without `WindowsFormsHost` 200×100 clipping, DPI drift, or airspace repaint artifacts:
- [`ScrcpyHwndHost`](src/AndroidSyncControl/UI/Controls/ScrcpyHwndHost.cs) subclasses `System.Windows.Interop.HwndHost` and creates a Win32 `"static"` child container (`WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS`).
- Strips `WS_CAPTION`, `WS_THICKFRAME`, and `WS_POPUP` from the SDL2 window and reparents it using Win32 P/Invoke (`SetParent`, `SetWindowLong`, `MoveWindow`).
- Reconciles WPF Device-Independent Pixels (DIPs) with physical Win32 client pixels via `GetClientRect` in `OnWindowPositionChanged` for crisp, DPI-aware resizing.

### 2. Event-Driven ADB Connection Supervisor (`DeviceConnectionSupervisor`)
Instead of polling `adb devices` in a timer loop (which wastes CPU and spawns unnecessary processes):
- [`DeviceConnectionSupervisor`](src/AndroidSyncControl/UI/Helpers/DeviceConnectionSupervisor.cs) maintains a **Finite State Machine** (`Initializing → Searching → DeviceDetected → Connecting → Connected → ConnectionLost → Reconnecting`) driven by a persistent `adb track-devices` stream.
- Automatically detects `unauthorized` devices (e.g., broken touchscreens unable to tap the RSA prompt) and offers one-click **USB OTG HID Authorization** via `scrcpy --otg` ([`AndroidToolchain.LaunchOtgAuthorizeAssistant`](src/AndroidSyncControl/UI/Helpers/AndroidToolchain.cs)).

### 3. Single-Daemon Toolchain Isolation & Batch Execution (`AndroidToolchain`, `AdbExecutor`)
A common failure mode in Windows Android tooling is **ADB daemon fragmentation** (*"ADB server version doesn't match"*), caused by the host app and `scrcpy` invoking different `adb.exe` binaries.
- [`AndroidToolchain`](src/AndroidSyncControl/UI/Helpers/AndroidToolchain.cs) resolves a single canonical `adb.exe` and `scrcpy.exe` (`Runtime/` in packaged builds, `tools/android/` in development via hierarchical directory traversal) and injects `ADB=<path>` into child `scrcpy` environments.
- [`AdbExecutor`](src/AndroidSyncControl/Services/Adb/AdbExecutor.cs) enforces strict `CancellationToken` timeouts on async process I/O, sanitizes daemon noise, and provides `RunAdbShellBatchAsync` to chain multiple shell commands in a single ADB roundtrip.

### 4. Adaptive Hardware/Software Video Codec Fallback (`ScrcpyProfile`)
Devices across Android 5.0–14+ vary widely in vendor MediaCodec stability.
- [`ScrcpyProfile`](src/AndroidSyncControl/UI/Helpers/ScrcpyProfile.cs) defaults to zero-buffer hardware H.264 streaming (`1024px`, `6 Mbps`, `60 fps`, `--video-buffer=0`).
- If a device's hardware encoder crashes on startup, it records the serial in a thread-safe `ConcurrentDictionary<string, EncoderPreference>` and automatically falls back to Google's software encoder (`OMX.google.h264.encoder`, `720p`, `3 Mbps`, `30 fps`).

### 5. Local TCP/HTTP Proxy Gateway (`LocalProxyGateway`, `ProxyPoolService`)
Android's global HTTP proxy setting (`settings put global http_proxy`) does not natively handle upstream proxy authentication cleanly across all apps.
- [`LocalProxyGateway`](src/AndroidSyncControl/Services/Proxy/ProxyGatewayService.cs) runs an asynchronous `TcpListener` (`NoDelay = true`) on `127.0.0.1:9000+` that accepts unauthenticated local device traffic and injects `Proxy-Authorization` headers on `CONNECT`/HTTP requests to authenticated upstream proxies.
- [`ProxyPoolService`](src/AndroidSyncControl/Services/Proxy/ProxyPoolService.cs) manages latency probing, device-to-gateway binding, and automatic failover to healthy backup proxies.

### 6. Runtime Hardware & Network Telemetry (`DeviceTelemetryService`, `DeviceNetworkService`)
Zero hardcoded device models, serials, or network interface names:
- [`DeviceTelemetryService`](src/AndroidSyncControl/Services/Device/DeviceTelemetryService.cs) dynamically queries `getprop` (`Brand`, `Model`, `AndroidVersion`, `ApiLevel`, `SocChip`), `dumpsys battery`, and `ip -f inet addr`.
- [`DeviceNetworkService`](src/AndroidSyncControl/Services/Device/DeviceNetworkService.cs) recognizes vendor cellular interfaces (`rmnet*`, `ccmni*`, `pdp_ip*`, `seth*`, `wwan*`, `clat*`), Wi-Fi (`wlan*`), and VPN (`tun*`, `ppp*`, `wg*`), and uses adaptive IP-change polling after Airplane Mode cycling.

### 7. Atomic Out-of-Process Auto-Updater (`AndroidSyncControl.Updater`)
To avoid Windows file-locking conflicts during self-updates:
- [`UpdateEngine`](src/AndroidSyncControl.Updater/UpdateEngine.cs) executes out-of-process, verifies package integrity via SHA-256 against `update-manifest.json`, stages current binaries into `.backup/`, and automatically rolls back if replacement fails.

---

## System Architecture

```text
┌─────────────────────────────────────────────────────────────────────────┐
│                    PRESENTATION LAYER (WPF / XAML)                      │
│  • MainWindow               : Multi-device dashboard & batch operations │
│  • DeviceControlWindow      : Mirroring host, keyboard/clipboard sync   │
│  • DeviceControlSidebar     : Telemetry card, ADB tools & nav controls  │
│  • AdbConsoleDialog         : Interactive ADB shell & command history   │
│  • ProxyDialog / Pool Views : Gateway config, pool health & assignment  │
│  • Themes & Localization    : DynamicResource (Dark/Light) & EN/VI i18n │
└────────────────────────────────────┬────────────────────────────────────┘
                                     │
                                     ▼
┌─────────────────────────────────────────────────────────────────────────┐
│                  SUPERVISOR & DOMAIN SERVICES LAYER                     │
│  • DeviceConnectionSupervisor : Event-driven FSM (adb track-devices)    │
│  • ScrcpyProfile              : Hardware -> Software codec auto-fallback│
│  • DeviceTelemetryService     : Runtime getprop & network inspection    │
│  • DeviceNetworkService       : Proxy & cellular interface management   │
│  • AdbExecutor / Input / Pkg  : Thread-safe ADB process orchestration   │
│  • ProxyPoolService / Gateway : Local TCP proxy bridge & failover       │
│  • ClipboardWatcher           : Win32 WM_CLIPBOARDUPDATE hook           │
└────────────────────────────────────┬────────────────────────────────────┘
                                     │
                                     ▼
┌─────────────────────────────────────────────────────────────────────────┐
│                     TOOLCHAIN RUNTIME (NATIVE BINARIES)                 │
│  • AndroidToolchain      : Single-daemon resolver (ADB env injection)   │
│  • tools/android/adb/    : Canonical ADB Server Daemon (v1.0.41)        │
│  • tools/android/scrcpy/ : Scrcpy v3.1 & FFmpeg/SDL2 native libraries   │
└─────────────────────────────────────────────────────────────────────────┘
```

---

## Repository Structure

```text
AndroidSyncControl/
├── src/
│   ├── AndroidSyncControl/            # .NET 8.0 WPF Desktop Application (x64)
│   │   ├── Infrastructure/            # AppPaths, ApplicationBootstrapper, InstallationMetadata
│   │   ├── Localization/              # EN / VI XAML ResourceDictionaries
│   │   ├── Services/
│   │   │   ├── Adb/                   # AdbExecutor, AdbInputService, AdbMediaService, AdbPackageService
│   │   │   ├── Device/                # DeviceTelemetryService, DeviceNetworkService
│   │   │   ├── Profile/               # ProfileService
│   │   │   └── Proxy/                 # ProxyGatewayService, ProxyPoolService, ProxyItem
│   │   ├── Themes/                    # Dark / Light DynamicResource palettes
│   │   ├── UI/                        # Windows, Dialogs, ScrcpyHwndHost, ViewModels
│   │   └── Update/                    # SHA-256 UpdateService & UpdateManifest
│   └── AndroidSyncControl.Updater/    # Standalone Atomic Updater & Rollback Engine
├── tests/
│   └── AndroidSyncControl.Tests/      # xUnit test suite (41 tests)
├── tools/android/                     # Bundled ADB & scrcpy v3.1 binaries
├── scripts/                           # Build, dev, setup, and release scripts
├── installer/                         # NSIS installer script (setup.nsi)
├── docs/                              # Architecture, user guide, troubleshooting & packaging docs
└── AndroidSyncControl.sln
```

---

## Build, Test & Run

### Prerequisites
- **OS**: Windows 10 / 11 (x64)
- **SDK**: [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Commands
```powershell
# Build Release configuration
.\scripts\build\build.ps1

# Run all unit tests (xUnit)
dotnet test AndroidSyncControl.sln

# Launch application in development mode
.\scripts\dev\run.ps1
```

---

## Documentation
- [User Guide](docs/01-user-guide.md) — UI overview, keyboard shortcuts, and device operations
- [Architecture](docs/02-architecture.md) — Layered design, toolchain resolution, and HWND embedding
- [Troubleshooting](docs/04-troubleshooting.md) — ADB connection, encoder fallback, and network diagnostics
- [Packaging & Auto-Update](docs/08-packaging-and-update.md) — Release pipeline, SHA-256 verification, and NSIS installer
