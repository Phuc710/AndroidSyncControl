"""Phase 10 — Deterministic, bounded failure recovery manager."""

from __future__ import annotations

from dataclasses import asdict, dataclass
from pathlib import Path
import shutil
from typing import Any, Dict, List


@dataclass
class RecoveryAction:
    error_code: str
    action_taken: str
    recovered: bool
    requires_confirmation: bool = False
    recommendation: str = ""

    def to_dict(self) -> Dict[str, Any]:
        return asdict(self)


class RecoveryManager:
    """Applies bounded, deterministic recovery strategies for known failure modes."""

    TRANSIENT_CODES = {
        "DOWNLOAD_HTTP_ERROR",
        "DOWNLOAD_FAILED",
        "CHECKSUM_MISMATCH",
        "ADB_OFFLINE",
        "ADB_TIMEOUT",
        "BOOT_TIMEOUT",
        "EMULATOR_CRASHED",
    }

    def is_retryable(self, error_code: str) -> bool:
        return error_code in self.TRANSIENT_CODES

    def clean_temp_artifacts(self, cache_dir: Path, sdk_root: Optional[Path] = None) -> List[str]:
        cleaned: List[str] = []
        if cache_dir.exists():
            for p in cache_dir.glob("*.part"):
                p.unlink(missing_ok=True)
                cleaned.append(str(p))
        if sdk_root and (sdk_root / ".staging_cmdline").exists():
            shutil.rmtree(sdk_root / ".staging_cmdline", ignore_errors=True)
            cleaned.append(str(sdk_root / ".staging_cmdline"))
        return cleaned

    def recover(
        self,
        error_code: str,
        *,
        cache_dir: Optional[Path] = None,
        sdk_root: Optional[Path] = None,
        state_dir: Optional[Path] = None,
    ) -> RecoveryAction:
        if error_code in ("DOWNLOAD_HTTP_ERROR", "DOWNLOAD_FAILED", "CHECKSUM_MISMATCH", "INVALID_ARCHIVE"):
            cleaned = self.clean_temp_artifacts(cache_dir or Path("."), sdk_root)
            return RecoveryAction(
                error_code,
                f"Cleaned {len(cleaned)} partial/staging artifacts for clean retry.",
                recovered=True,
                recommendation="Re-run '--phase sdk --accept-licenses'.",
            )
        if error_code == "STALE_LOCK" and state_dir:
            lock = state_dir / "operation.lock"
            lock.unlink(missing_ok=True)
            return RecoveryAction(error_code, "Removed stale operation.lock.", recovered=True)
        if error_code in ("INSUFFICIENT_HOST_MEMORY", "INSUFFICIENT_DISK_SPACE", "VIRTUALIZATION_UNAVAILABLE"):
            return RecoveryAction(
                error_code,
                "Non-recoverable automatically; host capacity/virtualization constraint.",
                recovered=False,
                recommendation="Free host RAM/disk or enable virtualization, then re-run '--doctor'.",
            )
        return RecoveryAction(
            error_code,
            "No destructive auto-recovery performed.",
            recovered=self.is_retryable(error_code),
            requires_confirmation=not self.is_retryable(error_code),
            recommendation="Inspect logs and run '--repair' or '--resume'.",
        )

