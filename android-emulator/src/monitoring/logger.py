"""Phase 11 — Structured observability, secret redaction, and runtime metrics."""

from __future__ import annotations

import json
import logging
from logging.handlers import RotatingFileHandler
from pathlib import Path
import time
from typing import Any, Dict, Optional

from utils.fs import redact_sensitive


class StructuredLogger:
    """Console + rotating text + rotating JSONL logger with secret redaction."""

    def __init__(
        self,
        log_dir: Path,
        *,
        verbose: bool = False,
        max_bytes: int = 5 * 1024 * 1024,
        backup_count: int = 5,
    ) -> None:
        self.log_dir = Path(log_dir)
        self.log_dir.mkdir(parents=True, exist_ok=True)
        self.text_log = self.log_dir / "emulator-manager.log"
        self.json_log = self.log_dir / "events.jsonl"

        self._text_handler = RotatingFileHandler(
            self.text_log, maxBytes=max_bytes, backupCount=backup_count, encoding="utf-8"
        )
        self._json_handler = RotatingFileHandler(
            self.json_log, maxBytes=max_bytes, backupCount=backup_count, encoding="utf-8"
        )
        self._verbose = verbose

    def log(
        self,
        level: str,
        component: str,
        operation: str,
        result: str,
        *,
        instance_id: str = "global",
        duration_ms: Optional[float] = None,
        error_code: Optional[str] = None,
        message: str = "",
    ) -> Dict[str, Any]:
        safe_msg = redact_sensitive(message)
        entry = {
            "timestamp": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "level": level.upper(),
            "component": component,
            "operation": operation,
            "instance_id": instance_id,
            "duration_ms": round(duration_ms, 2) if duration_ms is not None else None,
            "result": result,
            "error_code": error_code,
            "message": safe_msg,
        }
        lvl_num = getattr(logging, level.upper(), logging.INFO)
        self._json_handler.emit(
            logging.LogRecord("obs", lvl_num, __file__, 0, json.dumps(entry), (), None)
        )
        line = f"{entry['timestamp']} [{entry['level']}] {component}.{operation}({instance_id}) -> {result}"
        if safe_msg:
            line += f" | {safe_msg}"
        self._text_handler.emit(logging.LogRecord("obs", lvl_num, __file__, 0, line, (), None))
        return entry

    def __enter__(self) -> "StructuredLogger":
        return self

    def __exit__(self, exc_type, exc_val, exc_tb) -> None:
        self.close()

    def close(self) -> None:
        self._text_handler.close()
        self._json_handler.close()

