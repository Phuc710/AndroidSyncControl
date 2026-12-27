"""Phase 5 — Emulator Runtime Engine with 14-state FSM and ownership tracking."""

from __future__ import annotations

from dataclasses import dataclass
from enum import Enum
from pathlib import Path
import subprocess
import time
from typing import Callable, Dict, List, Optional, Set

from adb.controller import AdbController
from runtime.scheduler import AdaptiveScheduler, ScheduleResult


class RuntimeState(str, Enum):
    CREATED = "CREATED"
    PROVISIONING = "PROVISIONING"
    CONFIGURED = "CONFIGURED"
    STARTING = "STARTING"
    BOOTING = "BOOTING"
    ADB_CONNECTED = "ADB_CONNECTED"
    ANDROID_READY = "ANDROID_READY"
    INSTALLING_APPS = "INSTALLING_APPS"
    READY = "READY"
    DEGRADED = "DEGRADED"
    STOPPING = "STOPPING"
    STOPPED = "STOPPED"
    FAILED = "FAILED"
    RECOVERING = "RECOVERING"


ALLOWED_TRANSITIONS: Dict[RuntimeState, Set[RuntimeState]] = {
    RuntimeState.CREATED: {RuntimeState.PROVISIONING, RuntimeState.CONFIGURED, RuntimeState.FAILED},
    RuntimeState.PROVISIONING: {RuntimeState.CONFIGURED, RuntimeState.FAILED},
    RuntimeState.CONFIGURED: {RuntimeState.STARTING, RuntimeState.FAILED},
    RuntimeState.STARTING: {RuntimeState.BOOTING, RuntimeState.STOPPING, RuntimeState.FAILED},
    RuntimeState.BOOTING: {RuntimeState.ADB_CONNECTED, RuntimeState.STOPPING, RuntimeState.FAILED},
    RuntimeState.ADB_CONNECTED: {RuntimeState.ANDROID_READY, RuntimeState.DEGRADED, RuntimeState.STOPPING, RuntimeState.FAILED},
    RuntimeState.ANDROID_READY: {RuntimeState.INSTALLING_APPS, RuntimeState.READY, RuntimeState.DEGRADED, RuntimeState.STOPPING, RuntimeState.FAILED},
    RuntimeState.INSTALLING_APPS: {RuntimeState.READY, RuntimeState.DEGRADED, RuntimeState.STOPPING, RuntimeState.FAILED},
    RuntimeState.READY: {RuntimeState.DEGRADED, RuntimeState.STOPPING, RuntimeState.FAILED},
    RuntimeState.DEGRADED: {RuntimeState.READY, RuntimeState.RECOVERING, RuntimeState.STOPPING, RuntimeState.FAILED},
    RuntimeState.STOPPING: {RuntimeState.STOPPED, RuntimeState.FAILED},
    RuntimeState.STOPPED: {RuntimeState.STARTING, RuntimeState.CONFIGURED},
    RuntimeState.FAILED: {RuntimeState.RECOVERING, RuntimeState.STOPPED},
    RuntimeState.RECOVERING: {RuntimeState.CONFIGURED, RuntimeState.STARTING, RuntimeState.STOPPED, RuntimeState.FAILED},
}


class RuntimeErrorState(RuntimeError):
    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code


@dataclass
class ManagedInstance:
    instance_id: str
    avd_name: str
    console_port: int
    adb_serial: str
    log_path: Path
    state: RuntimeState = RuntimeState.CREATED
    pid: Optional[int] = None
    owned: bool = True
    headless: bool = True


class RuntimeEngine:
    """Manages emulator process lifecycle, FSM transitions, and owned cleanup."""

    def __init__(
        self,
        emulator_exe: Path,
        adb: AdbController,
        scheduler: AdaptiveScheduler,
        *,
        popen_fn: Optional[Callable[..., subprocess.Popen]] = None,
        sleep_fn: Callable[[float], None] = time.sleep,
    ) -> None:
        self.emulator_exe = Path(emulator_exe)
        self.adb = adb
        self.scheduler = scheduler
        self._popen = popen_fn or subprocess.Popen
        self._sleep = sleep_fn
        self._procs: Dict[str, subprocess.Popen] = {}
        self._log_fhs: Dict[str, object] = {}

    def transition(self, inst: ManagedInstance, target: RuntimeState) -> None:
        allowed = ALLOWED_TRANSITIONS.get(inst.state, set())
        if target not in allowed:
            raise RuntimeErrorState(
                "INVALID_STATE_TRANSITION",
                f"Transition {inst.state.value} -> {target.value} is forbidden.",
            )
        inst.state = target

    def is_alive(self, inst: ManagedInstance) -> bool:
        p = self._procs.get(inst.instance_id)
        return p is not None and p.poll() is None

    def build_command(
        self,
        inst: ManagedInstance,
        grant: ScheduleResult,
        *,
        gpu_mode: str = "auto",
        cold_boot: bool = False,
    ) -> List[str]:
        cmd = [
            str(self.emulator_exe),
            "-avd",
            inst.avd_name,
            "-port",
            str(grant.console_port),
            "-memory",
            str(grant.granted_guest_ram_mb),
            "-cores",
            str(grant.granted_vcpu),
            "-gpu",
            "swiftshader_indirect" if inst.headless and gpu_mode == "auto" else ("host" if not inst.headless and gpu_mode == "auto" else gpu_mode),
            "-no-boot-anim",
            "-no-metrics",
        ]
        if inst.headless:
            cmd.extend(["-no-window", "-no-audio"])
        if cold_boot:
            cmd.append("-no-snapshot-load")
        return cmd

    def _close_log(self, instance_id: str) -> None:
        fh = self._log_fhs.pop(instance_id, None)
        if fh is not None:
            try:
                fh.close()  # type: ignore[attr-defined]
            except OSError:
                pass

    def start(
        self,
        inst: ManagedInstance,
        grant: ScheduleResult,
        *,
        expected_api: int = 34,
        expected_abi: str = "x86_64",
        gpu_mode: str = "auto",
        cold_boot: bool = False,
        boot_timeout_sec: int = 180,
    ) -> ManagedInstance:
        if grant.status != "GRANTED" or grant.console_port is None:
            raise RuntimeErrorState("RESOURCE_REJECTED", f"Cannot start {inst.instance_id}: {grant.reason}")

        if inst.instance_id in self._procs and self.is_alive(inst):
            raise RuntimeErrorState("DUPLICATE_LAUNCH", f"Instance {inst.instance_id} already running.")

        if inst.state == RuntimeState.CREATED:
            self.transition(inst, RuntimeState.CONFIGURED)
        self.transition(inst, RuntimeState.STARTING)

        cmd = self.build_command(inst, grant, gpu_mode=gpu_mode, cold_boot=cold_boot)
        inst.log_path.parent.mkdir(parents=True, exist_ok=True)
        log_fh = inst.log_path.open("w", encoding="utf-8")
        try:
            proc = self._popen(cmd, stdout=log_fh, stderr=subprocess.STDOUT)
        except OSError as exc:
            log_fh.close()
            self.transition(inst, RuntimeState.FAILED)
            self.scheduler.release(inst.instance_id)
            raise RuntimeErrorState("SPAWN_FAILED", str(exc))

        inst.pid = proc.pid
        inst.owned = True
        self._procs[inst.instance_id] = proc
        self._log_fhs[inst.instance_id] = log_fh
        self.transition(inst, RuntimeState.BOOTING)

        deadline = time.monotonic() + boot_timeout_sec
        adb_connected = False
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                self._close_log(inst.instance_id)
                self.transition(inst, RuntimeState.FAILED)
                self.scheduler.release(inst.instance_id)
                raise RuntimeErrorState("EMULATOR_CRASHED", f"Exited with code {proc.returncode}")

            if not adb_connected and self.adb.device_state(inst.adb_serial) == "device":
                self.transition(inst, RuntimeState.ADB_CONNECTED)
                adb_connected = True

            if adb_connected:
                gates = self.adb.verify_readiness_gates(
                    inst.adb_serial,
                    process_alive=self.is_alive(inst),
                    expected_api=expected_api,
                    expected_abi=expected_abi,
                )
                if gates["passed"]:
                    self.transition(inst, RuntimeState.ANDROID_READY)
                    return inst
            self._sleep(0.5)

        self.stop(inst, grace_sec=10)
        inst.state = RuntimeState.FAILED
        raise RuntimeErrorState("BOOT_TIMEOUT", f"Timed out after {boot_timeout_sec}s")

    def stop(self, inst: ManagedInstance, *, grace_sec: int = 20) -> None:
        if not inst.owned:
            raise RuntimeErrorState("UNOWNED_PROCESS", "Refusing to stop an unowned emulator process.")
        if inst.state in (RuntimeState.STOPPED, RuntimeState.CREATED):
            self.scheduler.release(inst.instance_id)
            return

        if inst.state != RuntimeState.STOPPING:
            if RuntimeState.STOPPING in ALLOWED_TRANSITIONS.get(inst.state, set()):
                self.transition(inst, RuntimeState.STOPPING)

        try:
            self.adb.run_scoped(inst.adb_serial, ["emu", "kill"], timeout=10)
        except Exception:
            pass

        proc = self._procs.get(inst.instance_id)
        if proc is not None:
            deadline = time.monotonic() + grace_sec
            while proc.poll() is None and time.monotonic() < deadline:
                self._sleep(0.5)
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()

        self._procs.pop(inst.instance_id, None)
        self._close_log(inst.instance_id)
        self.scheduler.release(inst.instance_id)
        inst.state = RuntimeState.STOPPED

    def cleanup_owned(self, instances: List[ManagedInstance]) -> None:
        for inst in instances:
            if inst.owned and self.is_alive(inst):
                self.stop(inst)

