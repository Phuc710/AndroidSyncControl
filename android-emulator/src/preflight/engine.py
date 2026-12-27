"""Phase 1 — Host preflight validation engine."""

from __future__ import annotations

from dataclasses import asdict, dataclass, field
from enum import Enum
import socket
import ssl
from typing import Any, Callable, Dict, List, Optional
import urllib.request

from platform.detector import PlatformDetector, PlatformSnapshot


class PreflightStatus(str, Enum):
    PASS = "PASS"
    WARNING = "WARNING"
    FAILED = "FAILED"
    BLOCKED = "BLOCKED"
    SKIPPED = "SKIPPED"


@dataclass
class PreflightCheck:
    name: str
    status: PreflightStatus
    error_code: Optional[str]
    explanation: str
    details: Dict[str, Any] = field(default_factory=dict)
    remediation: str = ""
    can_continue: bool = True


@dataclass
class ResourceBudget:
    total_host_ram_mb: int
    available_host_ram_mb: int
    required_guest_ram_mb: int
    reserved_host_ram_mb: int
    required_total_ram_mb: int
    granted_guest_ram_mb: int
    available_disk_gb: float
    estimated_install_size_gb: float
    result: str


@dataclass
class PreflightReport:
    overall_status: PreflightStatus
    snapshot: PlatformSnapshot
    budget: ResourceBudget
    network: Dict[str, Any]
    checks: List[PreflightCheck]

    def to_dict(self) -> Dict[str, Any]:
        return {
            "overall_status": self.overall_status.value,
            "snapshot": self.snapshot.to_dict(),
            "budget": asdict(self.budget),
            "network": self.network,
            "checks": [
                {**asdict(c), "status": c.status.value} for c in self.checks
            ],
        }


class PreflightEngine:
    """Validates host hardware, virtualization, network, and resource budgets."""

    def __init__(
        self,
        detector: PlatformDetector,
        *,
        host_reserve_ram_mb: int = 1536,
        min_disk_gb: float = 10.0,
        estimated_install_gb: float = 4.5,
        network_probe: Optional[Callable[[str, int], bool]] = None,
    ) -> None:
        self.detector = detector
        self.host_reserve_ram_mb = host_reserve_ram_mb
        self.min_disk_gb = min_disk_gb
        self.estimated_install_gb = estimated_install_gb
        self._net_probe = network_probe or self._default_tls_probe

    @staticmethod
    def _default_tls_probe(host: str, port: int) -> bool:
        try:
            ctx = ssl.create_default_context()
            with socket.create_connection((host, port), timeout=5) as sock:
                with ctx.wrap_socket(sock, server_hostname=host):
                    return True
        except Exception:
            return False

    def check_network(self) -> Dict[str, Any]:
        dns_ok = False
        try:
            socket.getaddrinfo("dl.google.com", 443)
            dns_ok = True
        except OSError:
            pass
        tls_ok = self._net_probe("dl.google.com", 443) if dns_ok else False
        proxies = urllib.request.getproxies()
        return {
            "dns_resolution": dns_ok,
            "tls_connectivity": tls_ok,
            "endpoint": "https://dl.google.com/android/repository/",
            "proxy_configured": bool(proxies),
            "proxies": list(proxies.keys()),
        }

    def run(
        self,
        *,
        requested_guest_ram_mb: int = 3072,
        snapshot: Optional[PlatformSnapshot] = None,
    ) -> PreflightReport:
        snap = snapshot or self.detector.collect()
        checks: List[PreflightCheck] = []

        # 1. Virtualization
        if snap.virtualization.runtime_usable:
            checks.append(
                PreflightCheck(
                    "virtualization",
                    PreflightStatus.PASS,
                    None,
                    f"Hardware virtualization ready ({snap.virtualization.backend}).",
                    {"details": snap.virtualization.details},
                )
            )
        else:
            checks.append(
                PreflightCheck(
                    "virtualization",
                    PreflightStatus.BLOCKED,
                    "VIRTUALIZATION_UNAVAILABLE",
                    "Hardware virtualization is not usable on this host.",
                    {"details": snap.virtualization.details},
                    snap.virtualization.remediation,
                    can_continue=False,
                )
            )

        # 2. RAM Budget (never zero out required_guest_ram_mb when rejected)
        req_total = requested_guest_ram_mb + self.host_reserve_ram_mb
        ram_ok = snap.available_ram_mb >= req_total
        granted = requested_guest_ram_mb if ram_ok else 0
        budget = ResourceBudget(
            total_host_ram_mb=snap.total_ram_mb,
            available_host_ram_mb=snap.available_ram_mb,
            required_guest_ram_mb=requested_guest_ram_mb,
            reserved_host_ram_mb=self.host_reserve_ram_mb,
            required_total_ram_mb=req_total,
            granted_guest_ram_mb=granted,
            available_disk_gb=snap.available_disk_gb,
            estimated_install_size_gb=self.estimated_install_gb,
            result="GRANTED" if ram_ok else "REJECTED",
        )
        if ram_ok:
            checks.append(
                PreflightCheck(
                    "memory_budget",
                    PreflightStatus.PASS,
                    None,
                    f"Available RAM {snap.available_ram_mb} MB >= required {req_total} MB.",
                )
            )
        else:
            checks.append(
                PreflightCheck(
                    "memory_budget",
                    PreflightStatus.BLOCKED,
                    "INSUFFICIENT_HOST_MEMORY",
                    f"Available RAM {snap.available_ram_mb} MB < required {req_total} MB (guest {requested_guest_ram_mb} MB + reserve {self.host_reserve_ram_mb} MB).",
                    asdict(budget),
                    "Free host RAM or select a lighter profile (e.g., --profile light).",
                    can_continue=False,
                )
            )

        # 3. Disk
        if snap.available_disk_gb >= self.min_disk_gb:
            checks.append(
                PreflightCheck(
                    "disk_space",
                    PreflightStatus.PASS,
                    None,
                    f"Available disk {snap.available_disk_gb} GB >= {self.min_disk_gb} GB.",
                )
            )
        else:
            checks.append(
                PreflightCheck(
                    "disk_space",
                    PreflightStatus.BLOCKED,
                    "INSUFFICIENT_DISK_SPACE",
                    f"Available disk {snap.available_disk_gb} GB < {self.min_disk_gb} GB.",
                    remediation=f"Free at least {self.min_disk_gb} GB of disk space.",
                    can_continue=False,
                )
            )

        # 4. Java & SDK
        if snap.java_version:
            checks.append(
                PreflightCheck("java", PreflightStatus.PASS, None, f"Java found: {snap.java_version}")
            )
        else:
            checks.append(
                PreflightCheck(
                    "java",
                    PreflightStatus.FAILED,
                    "JAVA_NOT_FOUND",
                    "Java runtime not found; required for sdkmanager/avdmanager.",
                    remediation="Install JDK 17+ and add 'java' to PATH.",
                    can_continue=False,
                )
            )

        # 5. Network
        net = self.check_network()
        if net["tls_connectivity"]:
            checks.append(
                PreflightCheck("network", PreflightStatus.PASS, None, "Official SDK endpoint reachable via TLS.")
            )
        else:
            checks.append(
                PreflightCheck(
                    "network",
                    PreflightStatus.WARNING,
                    "SDK_ENDPOINT_UNREACHABLE",
                    "Cannot reach dl.google.com over HTTPS; offline/cached SDK only.",
                    net,
                    "Check internet/proxy connectivity if SDK download is needed.",
                    can_continue=True,
                )
            )

        statuses = {c.status for c in checks}
        if PreflightStatus.BLOCKED in statuses:
            overall = PreflightStatus.BLOCKED
        elif PreflightStatus.FAILED in statuses:
            overall = PreflightStatus.FAILED
        elif PreflightStatus.WARNING in statuses:
            overall = PreflightStatus.WARNING
        else:
            overall = PreflightStatus.PASS

        return PreflightReport(overall, snap, budget, net, checks)

