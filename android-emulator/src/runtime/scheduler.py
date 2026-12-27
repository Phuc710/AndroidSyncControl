"""Phase 4 — Adaptive Resource Scheduler with oversubscription protection."""

from __future__ import annotations

from dataclasses import asdict, dataclass
import os
from typing import Callable, Dict, List, Optional


@dataclass
class ScheduleResult:
    status: str  # GRANTED | REJECTED
    instance_id: str
    requested_guest_ram_mb: int
    granted_guest_ram_mb: int
    host_reserve_mb: int
    required_total_mb: int
    available_ram_mb: int
    granted_vcpu: int = 0
    console_port: Optional[int] = None
    reason: Optional[str] = None
    recommended_profile: Optional[str] = None

    def to_dict(self) -> Dict[str, object]:
        return asdict(self)


class AdaptiveScheduler:
    """Calculates safe CPU, RAM, disk, and port allocations."""

    def __init__(
        self,
        *,
        host_reserve_mb: int = 1536,
        qemu_overhead_mb: int = 512,
        port_start: int = 5554,
        port_end: int = 5584,
        avail_ram_fn: Optional[Callable[[], int]] = None,
        logical_cpu_fn: Optional[Callable[[], int]] = None,
    ) -> None:
        self.host_reserve_mb = host_reserve_mb
        self.qemu_overhead_mb = qemu_overhead_mb
        self.port_start = port_start
        self.port_end = port_end
        self._avail_ram_fn = avail_ram_fn
        self._cpu_fn = logical_cpu_fn
        self._grants: Dict[str, ScheduleResult] = {}

    def _avail_ram(self) -> int:
        if self._avail_ram_fn is not None:
            return self._avail_ram_fn()
        try:
            import psutil  # type: ignore

            return int(psutil.virtual_memory().available // (1024 * 1024))
        except ImportError:
            return 0

    def _cpus(self) -> int:
        if self._cpu_fn is not None:
            return self._cpu_fn()
        return os.cpu_count() or 2

    def _recommend(self, usable_ram: int) -> Optional[str]:
        if usable_ram >= 4096 + self.qemu_overhead_mb:
            return "performance"
        if usable_ram >= 3072 + self.qemu_overhead_mb:
            return "standard"
        if usable_ram >= 1536 + self.qemu_overhead_mb:
            return "light"
        return None

    def _next_port(self) -> Optional[int]:
        used = {g.console_port for g in self._grants.values() if g.console_port is not None}
        for p in range(self.port_start, self.port_end + 1, 2):
            if p not in used:
                return p
        return None

    def request(
        self,
        instance_id: str,
        requested_guest_ram_mb: int,
        requested_vcpu: int,
        *,
        available_disk_gb: float = 100.0,
        min_disk_gb: float = 5.0,
    ) -> ScheduleResult:
        if instance_id in self._grants:
            return self._grants[instance_id]

        avail_ram = self._avail_ram()
        already_allocated = sum(
            g.granted_guest_ram_mb + self.qemu_overhead_mb for g in self._grants.values()
        )
        required_total = requested_guest_ram_mb + self.qemu_overhead_mb + self.host_reserve_mb + already_allocated

        if available_disk_gb < min_disk_gb:
            return ScheduleResult(
                status="REJECTED",
                instance_id=instance_id,
                requested_guest_ram_mb=requested_guest_ram_mb,
                granted_guest_ram_mb=0,
                host_reserve_mb=self.host_reserve_mb,
                required_total_mb=required_total,
                available_ram_mb=avail_ram,
                reason="INSUFFICIENT_DISK_SPACE",
            )

        if avail_ram < required_total:
            usable = max(0, avail_ram - self.host_reserve_mb - already_allocated)
            return ScheduleResult(
                status="REJECTED",
                instance_id=instance_id,
                requested_guest_ram_mb=requested_guest_ram_mb,
                granted_guest_ram_mb=0,
                host_reserve_mb=self.host_reserve_mb,
                required_total_mb=required_total,
                available_ram_mb=avail_ram,
                reason="INSUFFICIENT_HOST_MEMORY",
                recommended_profile=self._recommend(usable),
            )

        port = self._next_port()
        if port is None:
            return ScheduleResult(
                status="REJECTED",
                instance_id=instance_id,
                requested_guest_ram_mb=requested_guest_ram_mb,
                granted_guest_ram_mb=0,
                host_reserve_mb=self.host_reserve_mb,
                required_total_mb=required_total,
                available_ram_mb=avail_ram,
                reason="NO_AVAILABLE_CONSOLE_PORTS",
            )

        cpus = self._cpus()
        granted_vcpu = max(1, min(requested_vcpu, max(1, cpus - 1)))
        grant = ScheduleResult(
            status="GRANTED",
            instance_id=instance_id,
            requested_guest_ram_mb=requested_guest_ram_mb,
            granted_guest_ram_mb=requested_guest_ram_mb,
            host_reserve_mb=self.host_reserve_mb,
            required_total_mb=required_total,
            available_ram_mb=avail_ram,
            granted_vcpu=granted_vcpu,
            console_port=port,
        )
        self._grants[instance_id] = grant
        return grant

    def release(self, instance_id: str) -> None:
        self._grants.pop(instance_id, None)

    def active_grants(self) -> List[ScheduleResult]:
        return list(self._grants.values())

