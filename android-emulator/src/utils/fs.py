"""Utility helpers for atomic filesystem ops, safe extraction, and secret redaction."""

from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import re
import tempfile
from typing import Any, Dict
import zipfile

_SECRET_PATTERNS = [
    re.compile(r"(?i)(password|passwd|pwd|token|secret|api[_-]?key|authorization)\s*[:=]\s*([^\s,;]+)"),
    re.compile(r"(?i)bearer\s+[a-zA-Z0-9._\-]+"),
]


def redact_sensitive(text: str) -> str:
    """Redacts passwords, tokens, and API secrets from log/report strings."""
    if not text:
        return text
    out = text
    out = _SECRET_PATTERNS[1].sub("Bearer [REDACTED]", out)
    out = _SECRET_PATTERNS[0].sub(lambda m: f"{m.group(1)}=[REDACTED]", out)
    return out


def atomic_write_text(target: Path, content: str) -> None:
    target = Path(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=str(target.parent), prefix=f".{target.name}.", suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as fh:
            fh.write(content)
            fh.flush()
            os.fsync(fh.fileno())
        os.replace(tmp, target)
    except Exception:
        if os.path.exists(tmp):
            os.unlink(tmp)
        raise


def atomic_write_json(target: Path, payload: Dict[str, Any]) -> None:
    atomic_write_text(target, json.dumps(payload, indent=2, ensure_ascii=False))


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with Path(path).open("rb") as fh:
        for chunk in iter(lambda: fh.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def safe_extract_zip(zip_path: Path, dest_dir: Path) -> None:
    """Extracts zip archive safely, preventing path traversal (Zip-Slip)."""
    dest_root = Path(dest_dir).resolve()
    dest_root.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(zip_path, "r") as zf:
        for member in zf.infolist():
            member_path = (dest_root / member.filename).resolve()
            if not str(member_path).startswith(str(dest_root) + os.sep) and member_path != dest_root:
                raise ValueError(f"Unsafe zip entry path traversal detected: {member.filename}")
        zf.extractall(dest_root)

