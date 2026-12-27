"""Phase 9 — Transactional state, process locking, schema migration, and checkpoint verification."""

from __future__ import annotations

from contextlib import contextmanager
import json
import os
from pathlib import Path
import shutil
import time
from typing import Any, Callable, Dict, Iterator, List, Optional

from utils.fs import atomic_write_json

SCHEMA_VERSION = 1
PHASES = ("preflight", "sdk", "avd", "boot", "apps", "qa")


def default_state_dir() -> Path:
    return Path.home() / ".android-emulator-manager"


class StateLockError(RuntimeError):
    pass


class StateManager:
    """Manages ~/.android-emulator-manager/state.json, config.json, instances.json, operation.lock."""

    def __init__(self, state_dir: Optional[Path] = None) -> None:
        self.state_dir = Path(state_dir) if state_dir else default_state_dir()
        self.state_dir.mkdir(parents=True, exist_ok=True)
        self.state_file = self.state_dir / "state.json"
        self.backup_file = self.state_dir / "state.json.bak"
        self.config_file = self.state_dir / "config.json"
        self.instances_file = self.state_dir / "instances.json"
        self.lock_file = self.state_dir / "operation.lock"

    def _new_state(self, profile: str = "standard", avd_profile: str = "AppQA_API34") -> Dict[str, Any]:
        return {
            "schema_version": SCHEMA_VERSION,
            "host_profile": profile,
            "sdk_location": "",
            "installed_sdk_components": [],
            "avd_profile": avd_profile,
            "avd_configured": False,
            "current_instance_state": "CREATED",
            "completed_phases": [],
            "failed_phases": [],
            "last_checkpoint": None,
            "updated_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "last_error": None,
            "artifacts": {},
        }

    def validate_schema(self, data: Any) -> bool:
        if not isinstance(data, dict):
            return False
        if not isinstance(data.get("schema_version"), int):
            return False
        for key in ("completed_phases", "failed_phases", "installed_sdk_components"):
            if not isinstance(data.get(key), list):
                return False
        return True

    def migrate_if_needed(self, data: Dict[str, Any]) -> Dict[str, Any]:
        ver = data.get("schema_version", 0)
        if ver < SCHEMA_VERSION:
            data.setdefault("artifacts", {})
            data.setdefault("failed_phases", [])
            data["schema_version"] = SCHEMA_VERSION
        return data

    def load(self, profile: str = "standard", avd_profile: str = "AppQA_API34") -> Dict[str, Any]:
        if not self.state_file.exists():
            st = self._new_state(profile, avd_profile)
            self.save(st)
            return st
        try:
            data = json.loads(self.state_file.read_text(encoding="utf-8"))
            if not self.validate_schema(data):
                raise ValueError("Invalid state schema")
            return self.migrate_if_needed(data)
        except Exception as exc:
            corrupt = self.state_dir / f"state.corrupt.{int(time.time())}.json"
            try:
                self.state_file.replace(corrupt)
            except OSError:
                pass
            if self.backup_file.exists():
                try:
                    bak_data = json.loads(self.backup_file.read_text(encoding="utf-8"))
                    if self.validate_schema(bak_data):
                        bak_data["last_error"] = {"code": "CORRUPTED_STATE_RESTORED_FROM_BACKUP", "detail": str(exc)}
                        self.save(bak_data)
                        return bak_data
                except Exception:
                    pass
            fresh = self._new_state(profile, avd_profile)
            fresh["last_error"] = {"code": "CORRUPTED_STATE_RESET", "detail": str(exc)}
            self.save(fresh)
            return fresh

    def save(self, state: Dict[str, Any]) -> None:
        if self.state_file.exists():
            try:
                shutil.copy2(self.state_file, self.backup_file)
            except OSError:
                pass
        state["updated_at"] = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
        atomic_write_json(self.state_file, state)

    def mark_completed(self, state: Dict[str, Any], phase: str, artifacts: Optional[Dict[str, Any]] = None) -> None:
        if phase not in state["completed_phases"]:
            state["completed_phases"].append(phase)
        if phase in state["failed_phases"]:
            state["failed_phases"].remove(phase)
        state["last_checkpoint"] = phase
        state["last_error"] = None
        if artifacts:
            state.setdefault("artifacts", {}).update(artifacts)
        self.save(state)

    def mark_failed(self, state: Dict[str, Any], phase: str, error: Dict[str, Any]) -> None:
        if phase in state["completed_phases"]:
            state["completed_phases"].remove(phase)
        if phase not in state["failed_phases"]:
            state["failed_phases"].append(phase)
        state["last_error"] = error
        self.save(state)

    def verify_checkpoints(
        self,
        state: Dict[str, Any],
        verifiers: Dict[str, Callable[[Dict[str, Any]], bool]],
    ) -> List[str]:
        invalidated: List[str] = []
        for phase in list(state["completed_phases"]):
            fn = verifiers.get(phase)
            if fn is not None and not fn(state):
                idx = PHASES.index(phase) if phase in PHASES else 0
                for p in PHASES[idx:]:
                    if p in state["completed_phases"]:
                        state["completed_phases"].remove(p)
                        invalidated.append(p)
                break
        if invalidated:
            self.save(state)
        return invalidated

    def reset(self, *, confirmed: bool = False) -> Dict[str, Any]:
        if not confirmed:
            raise StateLockError("State reset requires explicit confirmation.")
        st = self._new_state()
        self.save(st)
        return st

    @contextmanager
    def operation_lock(self, timeout_sec: float = 5.0, *, stale_age_sec: float = 3600.0) -> Iterator[None]:
        deadline = time.monotonic() + timeout_sec
        fd: Optional[int] = None
        while True:
            try:
                fd = os.open(str(self.lock_file), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
                os.write(fd, json.dumps({"pid": os.getpid(), "ts": time.time()}).encode("utf-8"))
                break
            except FileExistsError:
                if self._is_stale_lock(stale_age_sec):
                    self.lock_file.unlink(missing_ok=True)
                    continue
                if time.monotonic() >= deadline:
                    raise StateLockError(f"Concurrent operation lock active: {self.lock_file}")
                time.sleep(0.25)
        try:
            yield
        finally:
            if fd is not None:
                os.close(fd)
            self.lock_file.unlink(missing_ok=True)

    def _is_stale_lock(self, stale_age_sec: float) -> bool:
        try:
            data = json.loads(self.lock_file.read_text(encoding="utf-8"))
            if time.time() - float(data.get("ts", 0)) > stale_age_sec:
                return True
        except Exception:
            return True
        return False

