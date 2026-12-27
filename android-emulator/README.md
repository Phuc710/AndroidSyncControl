# Android Emulator Provisioning Framework

Cross-platform, modular Android Emulator provisioning, lifecycle management, ADB readiness verification, and authorized application QA framework (Windows 10/11, Ubuntu/Linux, macOS Intel & Apple Silicon).

## Architecture

- `src/platform/` — OS, CPU, RAM, disk, GPU, Java, and virtualization detection (WHPX/AEHD, KVM, Hypervisor.Framework).
- `src/preflight/` — Host validation engine, TLS/DNS network checks, and separated resource budgets.
- `src/sdk/` — Headless SDK provisioning, resumable HTTPS download manager, SHA-256 verification, zip-slip-safe extraction, explicit `--accept-licenses`.
- `src/avd/` — Idempotent AVD manager with atomic `config.ini` updates, backup, drift detection, and rollback.
- `src/runtime/` — Adaptive resource scheduler + 14-state emulator FSM (`CREATED` → `ANDROID_READY` → `READY` / `STOPPED`).
- `src/adb/` — Strict `-s <serial>` ADB controller with 10 Android readiness gates.
- `src/applications/` — Authorized APK installer (idempotent version skip) + 8-point app health checker.
- `src/state/` — Atomic `~/.android-emulator-manager/state.json`, `operation.lock`, schema migration, backup & recovery.
- `src/recovery/` — Bounded deterministic recovery manager.
- `src/monitoring/` & `src/reporting/` — Rotating JSONL/text logs with secret redaction + JSON/Markdown diagnostic reports.

## Quick Start

```bash
python scripts/setup-android-emulator.py --doctor
python scripts/setup-android-emulator.py --phase sdk --accept-licenses --dry-run
python scripts/setup-android-emulator.py --phase avd --profile standard --dry-run
python scripts/setup-android-emulator.py --report
```

## Automated Tests

```bash
python -m unittest discover -s tests/unit -v
python -m unittest discover -s tests/integration -v
python -m unittest discover -s tests/e2e -v
```

