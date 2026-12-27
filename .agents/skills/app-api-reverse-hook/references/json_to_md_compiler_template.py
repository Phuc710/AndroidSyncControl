"""Validate captured_apis.json against schema rules and compile grouped Markdown docs."""
import argparse
import json
import os
from collections import defaultdict

VALID_METHODS = {"GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "HTTP"}
VALID_SOURCES = {"live_h2", "live_h1", "dex_retrofit", "rn_bundle", "smali_string", "unidbg_verified"}


def validate_json(data: dict) -> list[str]:
    errors = []
    for k in ("app_package", "app_version", "captured_at", "auth_mechanisms", "endpoints"):
        if k not in data:
            errors.append(f"Missing root key: {k}")
    if errors:
        return errors

    seen = set()
    for idx, ep in enumerate(data["endpoints"]):
        for req in ("id", "group", "method", "base_url", "path", "evidence_sources", "verified"):
            if req not in ep:
                errors.append(f"endpoints[{idx}] missing '{req}'")
        if ep.get("method") not in VALID_METHODS:
            errors.append(f"endpoints[{idx}] invalid method: {ep.get('method')}")
        srcs = ep.get("evidence_sources", [])
        if not srcs or not all(s in VALID_SOURCES for s in srcs):
            errors.append(f"endpoints[{idx}] invalid evidence_sources: {srcs}")
        sig = (ep.get("method", "").upper(), ep.get("base_url", "").rstrip("/"), ep.get("path", ""))
        if sig in seen:
            errors.append(f"Duplicate endpoint: {sig}")
        seen.add(sig)
    return errors


def compile_markdown(data: dict, out_dir: str):
    os.makedirs(out_dir, exist_ok=True)
    by_group = defaultdict(list)
    for ep in data["endpoints"]:
        by_group[ep["group"]].append(ep)

    index_lines = [
        f"# API Documentation — `{data['app_package']}` (v{data['app_version']})",
        "",
        f"- **Captured At:** `{data['captured_at']}`",
        f"- **Total Endpoints:** `{len(data['endpoints'])}`",
        f"- **Verified Live:** `{sum(1 for e in data['endpoints'] if e['verified'])}`",
        "",
        "## Nhóm Tài Liệu",
        "- `01_auth_and_signing.md` — Cơ chế ký & xác thực",
    ]
    for grp in sorted(by_group):
        index_lines.append(f"- `02_{grp}.md` — Nhóm `{grp}` (`{len(by_group[grp])}` endpoints)")
    open(os.path.join(out_dir, "00_README_INDEX.md"), "w", encoding="utf-8").write("\n".join(index_lines) + "\n")

    auth_lines = ["# 01 — Auth & Native Signing Mechanisms", ""]
    for a in data["auth_mechanisms"]:
        auth_lines += [
            f"## Header: `{a['header_name']}`",
            f"- **Library:** `{a['library']}`",
            f"- **Unidbg Verified:** `{a['unidbg_verified']}`",
            f"- **Canonical Format:**\n```\n{a['canonical_format']}\n```",
            "",
        ]
    open(os.path.join(out_dir, "01_auth_and_signing.md"), "w", encoding="utf-8").write("\n".join(auth_lines))

    for grp, eps in sorted(by_group.items()):
        lines = [f"# Group: `{grp}` ({len(eps)} endpoints)", ""]
        for ep in eps:
            lines += [
                f"## `{ep['method']} {ep['base_url']}{ep['path']}`",
                f"- **ID:** `{ep['id']}` | **Verified:** `{ep['verified']}` | **Sources:** `{', '.join(ep['evidence_sources'])}`",
            ]
            if ep.get("headers"):
                lines.append(f"- **Headers:** `{', '.join(ep['headers'])}`")
            if ep.get("query_params"):
                lines.append(f"- **Query Params:** `{json.dumps(ep['query_params'], ensure_ascii=False)}`")
            if ep.get("body_schema"):
                lines.append(f"- **Body Schema:**\n```json\n{json.dumps(ep['body_schema'], indent=2, ensure_ascii=False)}\n```")
            if ep.get("sample_response") is not None:
                lines.append(f"- **Sample Response:**\n```json\n{json.dumps(ep['sample_response'], indent=2, ensure_ascii=False)}\n```")
            lines.append("")
        open(os.path.join(out_dir, f"02_{grp}.md"), "w", encoding="utf-8").write("\n".join(lines))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--out-dir", default="docs_api_generated")
    ap.add_argument("--validate-only", action="store_true")
    args = ap.parse_args()

    data = json.load(open(args.input, encoding="utf-8"))
    errs = validate_json(data)
    if errs:
        print("VALIDATION FAILED:")
        for e in errs:
            print(" -", e)
        raise SystemExit(1)
    print(f"[+] JSON Validation PASSED ({len(data['endpoints'])} endpoints)")
    if not args.validate_only:
        compile_markdown(data, args.out_dir)
        print(f"[+] Markdown docs generated -> {args.out_dir}")


if __name__ == "__main__":
    main()

