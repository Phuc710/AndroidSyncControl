# Phase 0 — Repository Audit Report

**Date:** 2026-12-22  
**Scope:** Full audit of `ROOT_Shopee` prior to implementing `android-emulator/`.

## 1. Current Architecture & Existing Entry Points
- **C# WPF Desktop Application (`src/AndroidSyncControl/`, `tests/AndroidSyncControl.Tests/`):** Production .NET 8 application for device mirroring and management. **Preserved untouched.**
- **Legacy Monolithic Python Script (`script/setup_shopee_emulator.py`, `setup_shopee_emulator.py`):** 714-line single-file procedural script.
- **Earlier Prototype (`android-emulator-framework/`):** Flat module layout (`src/emulator_framework/`).

## 2. Defects & Risks Identified in Legacy Script (`script/setup_shopee_emulator.py`)
1. **Monolithic Coupling:** All concerns (download, SDK, AVD, ADB, state, CLI) live in one 714-line file with global mutable constants.
2. **Hardcoded Platform Assumptions:** Hardcodes `system-images;android-34;google_apis_playstore;x86_64` (fails on macOS Apple Silicon `arm64`), hardcodes `AVD_RAM_MB = 4096` regardless of host available RAM.
3. **No Resource Admission Control:** Launches 4 GB emulator without checking `Available RAM` vs `Host Reserve`, risking swap thrashing or OOM.
4. **Non-Atomic State & Missing Locking:** `STATE_FILE.write_text(...)` has no temp-file + `os.replace`, no schema version, no `operation.lock`, and no artifact re-verification on resume.
5. **Security & Integrity Gaps:** No SHA-256 verification, no zip-slip path traversal guard on archive extraction, no log redaction, and downloads unverified third-party APKs/patches.
6. **Ambiguous ADB Targeting & Boot Readiness:** Missing strict `-s <serial>` enforcement across all commands and lacks 10-gate Android readiness verification.
7. **Zero Automated Tests:** No unit, integration, negative, or regression tests.

## 3. Target Architecture (`android-emulator/`)
Refactor into 13 single-responsibility packages under `android-emulator/src/`:
`config`, `platform`, `preflight`, `sdk`, `avd`, `runtime`, `adb`, `applications`, `monitoring`, `recovery`, `state`, `reporting`, `utils`, orchestrated by `scripts/setup-android-emulator.py`.

