"""Diagnostic report generator (JSON + Markdown)."""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any, Dict

from utils.fs import atomic_write_json, atomic_write_text


def write_diagnostic_reports(reports_dir: Path, payload: Dict[str, Any]) -> Dict[str, str]:
    reports_dir = Path(reports_dir)
    reports_dir.mkdir(parents=True, exist_ok=True)
    json_path = reports_dir / "runtime-report.json"
    md_path = reports_dir / "runtime-report.md"

    atomic_write_json(json_path, payload)
    md = [
        "# Android Emulator Diagnostic Report",
        "",
        "```json",
        json.dumps(payload, indent=2, ensure_ascii=False),
        "```",
    ]
    atomic_write_text(md_path, "\n".join(md))
    return {"json": str(json_path), "markdown": str(md_path)}

