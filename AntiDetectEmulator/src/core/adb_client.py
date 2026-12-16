"""Safe, centralized ADB & AVD console client (KR-01 canonical ADB, SC-12 real state)."""
from __future__ import annotations

import subprocess
from dataclasses import dataclass
from pathlib import Path
from typing import Sequence


@dataclass(frozen=True)
class CommandResult:
    returncode: int
    stdout: str
    stderr: str

    @property
    def ok(self) -> bool:
        return self.returncode == 0


class AdbClient:
    def __init__(self, adb_path: Path | str, timeout_sec: int = 15):
        self.adb_path = Path(adb_path)
        self.timeout_sec = timeout_sec

    def run(self, args: Sequence[str], serial: str | None = None, timeout: int | None = None) -> CommandResult:
        if not self.adb_path.exists():
            return CommandResult(127, "", f"Canonical ADB not found at {self.adb_path}")
        cmd = [str(self.adb_path)]
        if serial:
            cmd += ["-s", serial]
        cmd += list(args)
        try:
            proc = subprocess.run(
                cmd,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=timeout or self.timeout_sec,
            )
            return CommandResult(proc.returncode, proc.stdout.strip(), proc.stderr.strip())
        except subprocess.TimeoutExpired as exc:
            return CommandResult(124, "", f"ADB timeout ({timeout or self.timeout_sec}s): {exc}")

    def list_devices(self) -> list[dict[str, str]]:
        res = self.run(["devices", "-l"])
        if not res.ok:
            return []
        devices: list[dict[str, str]] = []
        for line in res.stdout.splitlines()[1:]:
            parts = line.strip().split()
            if len(parts) >= 2:
                devices.append({"serial": parts[0], "state": parts[1], "meta": " ".join(parts[2:])})
        return devices

    def shell(self, serial: str, command: str, as_root: bool = False) -> CommandResult:
        if as_root:
            return self.run(["shell", "su", "-c", command], serial=serial)
        return self.run(["shell", command], serial=serial)

    def emu(self, serial: str, *emu_args: str) -> CommandResult:
        return self.run(["emu", *emu_args], serial=serial)

    def push(self, serial: str, local_path: Path | str, remote_path: str) -> CommandResult:
        return self.run(["push", str(local_path), remote_path], serial=serial)

    def getprop(self, serial: str, prop: str) -> str:
        res = self.shell(serial, f"getprop {prop}")
        return res.stdout if res.ok else ""

