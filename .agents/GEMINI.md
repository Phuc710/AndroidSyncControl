# AndroidSyncControl — Project Context (GEMINI.md)

## Project Goal
High-performance Android Screen Mirroring & Multi-Device ADB Control Suite on Windows (.NET 8.0 WPF, x64).
Supports all Android devices (Android 5.0+ to 14+) with **Zero Hardcoding** — all device properties, network interfaces, and video encoder profiles are queried dynamically at runtime.

## Tech Stack
- **Application Platform:** C# .NET 8.0 WPF (`net8.0-windows`, Architecture: x64)
- **Toolchain Runtime:**
  - ADB: `tools/android/adb/adb.exe` (Canonical Daemon v1.0.41)
  - scrcpy: `tools/android/scrcpy/scrcpy.exe` (v3.1, SDL2 HWND embedding via Win32 `SetParent`)
- **Testing:** xUnit (`tests/AndroidSyncControl.Tests`)

## Core Invariants
1. **Zero Hardcoding (KR-06):** Never hardcode device models, serials, or paths. Query dynamically at runtime.
2. **Centralized Toolchain (KR-01):** All ADB commands and scrcpy processes must resolve binaries through `AndroidToolchain.cs` pointing to `tools/android/` (or `Runtime/` in packaged builds).
3. **Adaptive Video Codec (KR-05):** `ScrcpyProfile` attempts hardware encoding first and falls back to `OMX.google.h264.encoder` on early crash.
4. **Win32 Process Cleanup (KR-02):** Cleanly terminate all child `scrcpy.exe` processes and streams on disconnect or application exit.
