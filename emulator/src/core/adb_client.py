"""Safe, centralized ADB & AVD console client (KR-01 canonical ADB, SC-12 real state)."""
from __future__ import annotations

import posixpath
import secrets
import subprocess
import tempfile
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

    def devices(self, online_only: bool = True) -> list[str]:
        """Return device serials (online 'device' state by default)."""
        entries = self.list_devices()
        if online_only:
            return [d["serial"] for d in entries if d.get("state") == "device"]
        return [d["serial"] for d in entries]

    def shell(self, serial: str, command: str, as_root: bool = False) -> CommandResult:
        if as_root:
            return self.run(["shell", "su", "-c", command], serial=serial)
        return self.run(["shell", command], serial=serial)

    def emu(self, serial: str, *emu_args: str) -> CommandResult:
        return self.run(["emu", *emu_args], serial=serial)

    def push(self, serial: str, local_path: Path | str, remote_path: str) -> CommandResult:
        return self.run(["push", str(local_path), remote_path], serial=serial)

    def push_text(
        self,
        serial: str,
        content: str,
        remote_path: str,
        as_root: bool = False,
        chmod: str | None = None,
    ) -> CommandResult:
        """Atomically write UTF-8 text to a remote Android path (supports root-owned destinations)."""
        with tempfile.NamedTemporaryFile("w", suffix=".tmp", delete=False, encoding="utf-8", newline="\n") as tmp:
            tmp.write(content)
            tmp_path = Path(tmp.name)
        try:
            if not as_root:
                res = self.push(serial, tmp_path, remote_path)
                if res.ok and chmod:
                    self.shell(serial, f"chmod {chmod} '{remote_path}'", as_root=False)
                return res

            stage = f"/data/local/tmp/.ad_stage_{secrets.token_hex(6)}"
            push_res = self.push(serial, tmp_path, stage)
            if not push_res.ok:
                return push_res
            parent = posixpath.dirname(remote_path)
            ops = [f"mkdir -p '{parent}'", f"mv -f '{stage}' '{remote_path}'"]
            if chmod:
                ops.append(f"chmod {chmod} '{remote_path}'")
            return self.shell(serial, " && ".join(ops), as_root=True)
        finally:
            tmp_path.unlink(missing_ok=True)

    def getprop(self, serial: str, prop: str) -> str:
        res = self.shell(serial, f"getprop {prop}")
        return res.stdout if res.ok else ""

    def is_rooted(self, serial: str) -> bool:
        res = self.shell(serial, "id", as_root=True)
        return res.ok and "uid=0" in res.stdout

    def get_api_level(self, serial: str) -> int:
        raw = self.getprop(serial, "ro.build.version.sdk").strip()
        return int(raw) if raw.isdigit() else 0

