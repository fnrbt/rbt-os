#!/usr/bin/env python3
"""Attempt standalone rbtc compilation of Tier-1 rbt-* libraries into .rbo
packages plus Packages/1 JSON manifests (TrustedManagedRbo provenance).

Usage:
    python3 scripts/build_rbt_packages.py [--out DIR] [--rbtc PATH] [--only NAME...]
"""

from __future__ import annotations

import argparse
import glob
import hashlib
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO_ROOT = Path(__file__).resolve().parent.parent
DEV_ROOT = REPO_ROOT.parent
DEFAULT_OUT = REPO_ROOT / ".cache" / "rbt-packages"

# Ordered Tier-1 library inventory (name, fsproj relative to DEV_ROOT, declared version override if fsproj omits/lags, extra defines)
TIER1_LIBRARIES: List[Tuple[str, str, Optional[str], List[str]]] = [
    ("rbt-crypto", "rbt-crypto/src/Rbt.Crypto/Rbt.Crypto.fsproj", None, []),
    ("rbt-tls", "rbt-tls/src/Rbt.Tls.fsproj", None, []),
    ("rbt-http", "rbt-http/src/Rbt.Http.fsproj", None, []),
    ("rbt-image", "rbt-image/src/Rbt.Image.fsproj", None, []),
    ("rbt-term", "rbt-term/src/Rbt.Term/Rbt.Term.fsproj", "0.2.0", []),
    ("rbt-ssh", "rbt-ssh/Rbt.Ssh.fsproj", "0.2.2", []),
    ("rbt-mime", "rbt-mime/src/Rbt.Mime.fsproj", None, []),
    ("rbt-markdown", "rbt-markdown/Rbt.Markdown.fsproj", None, []),
    ("rbt-lua", "rbt-lua/src/Rbt.Lua/Rbt.Lua.fsproj", None, []),
    ("rbt-git", "rbt-git/src/Rbt.Git/Rbt.Git.fsproj", None, []),
    ("rbt-postgres", "rbt-postgres/src/Rbt.Postgres/Rbt.Postgres.fsproj", None, []),
]


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def find_rbtc(explicit: Optional[str]) -> Path:
    if explicit:
        p = Path(explicit)
        if not p.is_file():
            sys.exit(f"error: rbtc binary not found: {p}")
        return p
    current = REPO_ROOT / ".cache" / "b" / "builds" / "rbtc" / "current" / "out" / "rbtc"
    if current.is_file():
        return current
    candidates = sorted(glob.glob(str(REPO_ROOT / ".cache" / "b" / "builds" / "rbtc" / "*" / "out" / "rbtc")))
    if candidates:
        return Path(candidates[-1])
    sys.exit("error: no cached rbtc binary found under .cache/b/builds/rbtc/*/out/rbtc")


def git_head(repo_dir: Path) -> str:
    try:
        return (
            subprocess.check_output(["git", "-C", str(repo_dir), "rev-parse", "--short", "HEAD"], stderr=subprocess.DEVNULL)
            .decode()
            .strip()
        )
    except Exception:
        return "unknown"


def parse_fsproj(fsproj: Path) -> Dict[str, object]:
    tree = ET.parse(fsproj)
    root = tree.getroot()
    version = next((e.text.strip() for e in root.iter("Version") if e.text and e.text.strip()), "0.1.0")
    fsproj_dir = fsproj.parent
    sources: List[Path] = []
    for elem in root.iter("Compile"):
        inc = elem.attrib.get("Include")
        if not inc:
            continue
        inc_norm = inc.replace("\\", "/")
        if "*" in inc_norm:
            sources.extend(sorted(Path(p) for p in glob.glob(str(fsproj_dir / inc_norm), recursive=True)))
        else:
            p = (fsproj_dir / inc_norm).resolve()
            sources.append(p)
    deps: List[str] = []
    for elem in root.iter("PackageReference"):
        inc = elem.attrib.get("Include")
        if inc and inc not in deps:
            deps.append(inc)
    for elem in root.iter("ProjectReference"):
        inc = elem.attrib.get("Include")
        if inc:
            name = os.path.basename(inc.replace("\\", "/")).replace(".fsproj", "")
            if name and name not in deps:
                deps.append(name)
    return {
        "version": version,
        "sources": sources,
        "dependencies": deps,
    }


def extract_blocker(output: str) -> str:
    lines = [ln.strip() for ln in output.splitlines() if ln.strip()]
    for i, ln in enumerate(lines):
        if re.match(r"^\[typed-frontend\] \d+ type error\(s\):$", ln):
            if i + 1 < len(lines):
                return f"{ln} {lines[i + 1]}"[:240]
            return ln[:240]
    for ln in lines:
        if re.search(r"(error\b|ERROR\b|unsupported|cannot |failed|undefined|not implemented|expected )", ln, re.IGNORECASE):
            return ln[:240]
    return lines[0][:240] if lines else "non-zero exit with no diagnostic output"


def build_package(
    rbtc: Path,
    rbtc_sha: str,
    out_dir: Path,
    name: str,
    rel_fsproj: str,
    version_override: Optional[str],
    extra_defines: List[str],
) -> Dict[str, object]:
    fsproj = DEV_ROOT / rel_fsproj
    repo_dir = DEV_ROOT / rel_fsproj.split("/")[0]
    if not fsproj.is_file():
        return {
            "schema": "Packages/1",
            "name": name,
            "version": version_override or "0.0.0",
            "provenance": "TrustedManagedRbo",
            "status": "failed",
            "blocker": f"fsproj not found: {fsproj}",
        }

    meta = parse_fsproj(fsproj)
    version = version_override or str(meta["version"])
    sources: List[Path] = meta["sources"]  # type: ignore[assignment]
    # Exclude standalone CLI Program.fs when compiling a library package.
    lib_sources = [s for s in sources if s.name != "Program.fs"]
    deps: List[str] = meta["dependencies"]  # type: ignore[assignment]
    head = git_head(repo_dir)

    missing = [str(s) for s in lib_sources if not s.is_file()]
    if missing:
        return {
            "schema": "Packages/1",
            "name": name,
            "version": version,
            "gitHead": head,
            "provenance": "TrustedManagedRbo",
            "dependencies": deps,
            "status": "failed",
            "blocker": f"missing source file: {missing[0]}",
        }

    out_rbo = out_dir / f"{name}.rbo"
    if out_rbo.exists():
        out_rbo.unlink()

    defines = ["RBT", *extra_defines]
    entry_shim = out_dir / "_lib_entry_shim.fs"
    entry_shim.write_text("module RbtPkgEntry\nlet main () = 0\n")
    cmd: List[str] = [str(rbtc), "-o", str(out_rbo), "--entry", "main"]
    for d in defines:
        cmd.extend(["--define", d])
    cmd.extend(str(s) for s in lib_sources)
    cmd.append(str(entry_shim))

    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=30)
        combined = (proc.stdout + "\n" + proc.stderr).strip()
        rc = proc.returncode
    except subprocess.TimeoutExpired:
        combined = "error: rbtc timed out after 30s"
        rc = -1

    manifest: Dict[str, object] = {
        "schema": "Packages/1",
        "name": name,
        "version": version,
        "gitHead": head,
        "provenance": "TrustedManagedRbo",
        "dependencies": deps,
        "defines": defines,
        "sourceCount": len(lib_sources),
        "sources": [os.path.relpath(s, repo_dir) for s in lib_sources],
        "rbtc": {
            "path": str(rbtc),
            "sha256": rbtc_sha,
        },
    }

    if rc == 0 and out_rbo.is_file() and out_rbo.stat().st_size > 0:
        size = out_rbo.stat().st_size
        digest = sha256_file(out_rbo)
        manifest["status"] = "ok"
        manifest["rbo"] = str(out_rbo)
        manifest["rboBytes"] = size
        manifest["rboSha256"] = digest
        manifest["assets"] = [
            {
                "name": out_rbo.name,
                "bytes": size,
                "sha256": digest,
            }
        ]
    else:
        if out_rbo.exists():
            out_rbo.unlink()
        manifest["status"] = "failed"
        manifest["exitCode"] = rc
        manifest["blocker"] = extract_blocker(combined)
        manifest["diagnosticTail"] = "\n".join(combined.splitlines()[-10:])

    manifest_path = out_dir / f"{name}.manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n")
    return manifest


def main() -> int:
    parser = argparse.ArgumentParser(description="Compile Tier-1 rbt-* libraries into .rbo + Packages/1 manifests.")
    parser.add_argument("--out", default=str(DEFAULT_OUT), help="Output directory for .rbo and manifest JSON files.")
    parser.add_argument("--rbtc", default=None, help="Explicit path to rbtc binary.")
    parser.add_argument("--only", nargs="*", default=None, help="Optional subset of library names.")
    args = parser.parse_args()

    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)
    rbtc = find_rbtc(args.rbtc)
    rbtc_sha = sha256_file(rbtc)

    selected = set(args.only) if args.only else None
    results: List[Dict[str, object]] = []
    for name, rel_fsproj, ver_override, extra_defines in TIER1_LIBRARIES:
        if selected and name not in selected:
            continue
        m = build_package(rbtc, rbtc_sha, out_dir, name, rel_fsproj, ver_override, extra_defines)
        results.append(m)
        if m["status"] == "ok":
            print(f"PASS  {name:14s} v{m['version']:6s}  {m['rboBytes']:>8d} bytes  sha256={str(m['rboSha256'])[:16]}...")
        else:
            print(f"FAIL  {name:14s} v{m['version']:6s}  {m.get('blocker', 'unknown')}")

    index = {
        "schema": "Packages/1",
        "rbtc": {"path": str(rbtc), "sha256": rbtc_sha},
        "total": len(results),
        "passed": sum(1 for r in results if r["status"] == "ok"),
        "failed": sum(1 for r in results if r["status"] != "ok"),
        "packages": results,
    }
    (out_dir / "index.json").write_text(json.dumps(index, indent=2) + "\n")
    print(f"\nSummary: {index['passed']}/{index['total']} compiled into standalone .rbo packages -> {out_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
