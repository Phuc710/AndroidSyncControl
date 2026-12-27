"""Phase 2 — Headless Android SDK provisioning & secure download manager."""

from __future__ import annotations

import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
from typing import Callable, Dict, List, Optional, Tuple
import urllib.error
import urllib.request

from utils.fs import safe_extract_zip, sha256_file


class SdkError(RuntimeError):
    def __init__(self, code: str, message: str, *, retryable: bool = False) -> None:
        super().__init__(message)
        self.code = code
        self.retryable = retryable


class DownloadManager:
    """Resumable, integrity-verified HTTPS downloader with bounded backoff."""

    def __init__(
        self,
        cache_dir: Path,
        *,
        connect_timeout: int = 15,
        read_timeout: int = 120,
        max_attempts: int = 3,
        initial_delay: float = 1.0,
        backoff_factor: float = 2.0,
        sleep_fn: Callable[[float], None] = time.sleep,
    ) -> None:
        self.cache_dir = Path(cache_dir)
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self.connect_timeout = connect_timeout
        self.read_timeout = read_timeout
        self.max_attempts = max_attempts
        self.initial_delay = initial_delay
        self.backoff_factor = backoff_factor
        self._sleep = sleep_fn

    def download(
        self,
        url: str,
        filename: str,
        *,
        expected_sha256: str = "",
        progress_cb: Optional[Callable[[int, Optional[int]], None]] = None,
    ) -> Path:
        if not url.startswith("https://"):
            raise SdkError("UNTRUSTED_DOWNLOAD_URL", f"Only HTTPS URLs are permitted: {url}")

        dest = self.cache_dir / filename
        if dest.exists():
            if not expected_sha256 or sha256_file(dest).lower() == expected_sha256.lower():
                return dest
            dest.unlink(missing_ok=True)

        part = dest.with_suffix(dest.suffix + ".part")
        delay = self.initial_delay

        for attempt in range(1, self.max_attempts + 1):
            try:
                existing = part.stat().st_size if part.exists() else 0
                req = urllib.request.Request(url)
                if existing > 0:
                    req.add_header("Range", f"bytes={existing}-")

                with urllib.request.urlopen(req, timeout=self.read_timeout) as resp:
                    status = getattr(resp, "status", 200)
                    total_hdr = resp.headers.get("Content-Length")
                    total = int(total_hdr) + existing if total_hdr and total_hdr.isdigit() else None
                    mode = "ab" if status == 206 and existing > 0 else "wb"
                    written = existing if mode == "ab" else 0
                    with part.open(mode) as out_fh:
                        while True:
                            chunk = resp.read(256 * 1024)
                            if not chunk:
                                break
                            out_fh.write(chunk)
                            written += len(chunk)
                            if progress_cb:
                                progress_cb(written, total)

                if expected_sha256 and sha256_file(part).lower() != expected_sha256.lower():
                    part.unlink(missing_ok=True)
                    raise SdkError("CHECKSUM_MISMATCH", f"SHA-256 mismatch for {filename}", retryable=True)

                os.replace(part, dest)
                return dest
            except urllib.error.HTTPError as exc:
                retryable = exc.code >= 500 or exc.code in (408, 429)
                if not retryable or attempt >= self.max_attempts:
                    part.unlink(missing_ok=True)
                    raise SdkError("DOWNLOAD_HTTP_ERROR", f"HTTP {exc.code} for {url}", retryable=retryable)
            except (urllib.error.URLError, TimeoutError, OSError, SdkError) as exc:
                if isinstance(exc, SdkError) and not exc.retryable:
                    raise
                if attempt >= self.max_attempts:
                    raise SdkError("DOWNLOAD_FAILED", f"Download failed after {attempt} attempts: {exc}", retryable=True)
            self._sleep(delay)
            delay *= self.backoff_factor

        raise SdkError("DOWNLOAD_FAILED", f"Failed to download {url}")


class SdkProvisioner:
    """Headless Android SDK provisioner."""

    def __init__(
        self,
        sdk_root: Path,
        download_mgr: DownloadManager,
        endpoints: Dict[str, str],
        *,
        run_cmd: Optional[Callable[[List[str], Optional[str], int], Tuple[int, str, str]]] = None,
    ) -> None:
        self.sdk_root = Path(sdk_root)
        self.download_mgr = download_mgr
        self.endpoints = endpoints
        self._run = run_cmd or self._default_run

    @staticmethod
    def _default_run(cmd: List[str], stdin_text: Optional[str], timeout: int) -> Tuple[int, str, str]:
        try:
            proc = subprocess.run(cmd, input=stdin_text, capture_output=True, text=True, timeout=timeout, check=False)
            return proc.returncode, proc.stdout or "", proc.stderr or ""
        except (OSError, subprocess.SubprocessError) as exc:
            return -1, "", str(exc)

    def _is_windows(self) -> bool:
        return sys.platform.startswith("win")

    def sdkmanager_exe(self) -> Optional[Path]:
        ext = ".bat" if self._is_windows() else ""
        for cand in [
            self.sdk_root / "cmdline-tools" / "latest" / "bin" / f"sdkmanager{ext}",
            self.sdk_root / "cmdline-tools" / "bin" / f"sdkmanager{ext}",
        ]:
            if cand.exists():
                return cand
        return None

    def avdmanager_exe(self) -> Optional[Path]:
        sm = self.sdkmanager_exe()
        if not sm:
            return None
        ext = ".bat" if self._is_windows() else ""
        cand = sm.parent / f"avdmanager{ext}"
        return cand if cand.exists() else None

    def adb_exe(self) -> Path:
        ext = ".exe" if self._is_windows() else ""
        return self.sdk_root / "platform-tools" / f"adb{ext}"

    def emulator_exe(self) -> Path:
        ext = ".exe" if self._is_windows() else ""
        return self.sdk_root / "emulator" / f"emulator{ext}"

    def validate_installation(self) -> Dict[str, bool]:
        return {
            "sdkmanager": self.sdkmanager_exe() is not None,
            "avdmanager": self.avdmanager_exe() is not None,
            "adb": self.adb_exe().exists(),
            "emulator": self.emulator_exe().exists(),
        }

    def ensure_cmdline_tools(self, *, expected_sha256: str = "", dry_run: bool = False) -> Optional[Path]:
        existing = self.sdkmanager_exe()
        if existing:
            return existing
        if dry_run:
            return None

        if sys.platform.startswith("win"):
            key = "windows"
        elif sys.platform.startswith("linux"):
            key = "linux"
        else:
            arch = os.uname().machine.lower() if hasattr(os, "uname") else "x86_64"
            key = "darwin_arm64" if arch in ("arm64", "aarch64") else "darwin_x86_64"
        url = self.endpoints[key]
        zip_path = self.download_mgr.download(url, f"cmdline-tools-{key}.zip", expected_sha256=expected_sha256)

        staging = self.sdk_root / ".staging_cmdline"
        if staging.exists():
            shutil.rmtree(staging)
        try:
            safe_extract_zip(zip_path, staging)
            extracted = staging / "cmdline-tools"
            if not extracted.exists():
                raise SdkError("INVALID_ARCHIVE", "Missing 'cmdline-tools' root directory in archive.")
            target = self.sdk_root / "cmdline-tools" / "latest"
            target.parent.mkdir(parents=True, exist_ok=True)
            if target.exists():
                shutil.rmtree(target)
            shutil.move(str(extracted), str(target))
        finally:
            shutil.rmtree(staging, ignore_errors=True)
        return self.sdkmanager_exe()

    def list_installed(self) -> List[str]:
        sm = self.sdkmanager_exe()
        if not sm:
            return []
        rc, out, err = self._run([str(sm), f"--sdk_root={self.sdk_root}", "--list_installed"], None, 60)
        if rc != 0:
            raise SdkError("SDKMANAGER_LIST_FAILED", err or out)
        pkgs: List[str] = []
        for line in out.splitlines():
            s = line.strip()
            if not s or s.startswith("Path") or s.startswith("---"):
                continue
            pkg = s.split("|")[0].strip()
            if pkg:
                pkgs.append(pkg)
        return pkgs

    def accept_licenses(self, *, explicit_consent: bool) -> None:
        if not explicit_consent:
            raise SdkError(
                "LICENSE_ACCEPTANCE_REQUIRED",
                "SDK license acceptance requires explicit '--accept-licenses'.",
            )
        sm = self.sdkmanager_exe()
        if not sm:
            raise SdkError("SDKMANAGER_MISSING", "sdkmanager executable not found.")
        rc, out, err = self._run([str(sm), f"--sdk_root={self.sdk_root}", "--licenses"], "y\n" * 30, 60)
        if rc != 0:
            raise SdkError("LICENSE_ACCEPTANCE_FAILED", err or out)

    def provision(
        self,
        required_packages: List[str],
        *,
        accept_licenses: bool = False,
        dry_run: bool = False,
    ) -> Dict[str, object]:
        if dry_run:
            installed = self.list_installed() if self.sdkmanager_exe() else []
            missing = [p for p in required_packages if p not in installed]
            return {
                "sdk_root": str(self.sdk_root),
                "required": required_packages,
                "installed": installed,
                "missing": missing,
                "dry_run": True,
            }

        self.ensure_cmdline_tools(dry_run=False)
        installed = self.list_installed()
        missing = [p for p in required_packages if p not in installed]
        if missing:
            self.accept_licenses(explicit_consent=accept_licenses)
            sm = self.sdkmanager_exe()
            assert sm is not None
            print(f"[sdk] Installing missing packages: {', '.join(missing)} ...", file=sys.stderr, flush=True)
            if self._run is self._default_run:
                proc = subprocess.run(
                    [str(sm), f"--sdk_root={self.sdk_root}", "--install"] + missing,
                    input="y\n" * 10,
                    text=True,
                    timeout=900,
                    check=False,
                )
                rc, out, err = proc.returncode, "", ""
            else:
                rc, out, err = self._run([str(sm), f"--sdk_root={self.sdk_root}", "--install"] + missing, "y\n" * 10, 900)
            if rc != 0:
                raise SdkError("SDK_INSTALL_FAILED", err or out or f"sdkmanager exited with code {rc}")

        after = self.list_installed()
        still_missing = [p for p in required_packages if p not in after]
        if still_missing:
            raise SdkError("SDK_VERIFICATION_FAILED", f"Missing components after install: {still_missing}")

        return {
            "sdk_root": str(self.sdk_root),
            "required": required_packages,
            "newly_installed": missing,
            "verified": True,
            "executables": self.validate_installation(),
        }

