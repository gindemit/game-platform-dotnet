#!/usr/bin/env python3
"""Shared helpers for the slice-1 SDK evals.

All committed content is read at HEAD through git plumbing (`git show`,
`git ls-tree`, `git rev-list`), so an uncommitted edit from another lane never
changes the HEAD column. Working-tree reads are separate and labelled. Results
are written to new timestamped files and are never overwritten.

These evals are source/contract measurements only. They are not Unity, IL2CPP,
browser, device, hosted-service or PostgreSQL runtime evidence.
"""
from __future__ import annotations

import datetime as _dt
import hashlib
import json
import platform
import subprocess
import sys
from pathlib import Path

RESULT_SCHEMA_VERSION = 1
NOT_RUNTIME_EVIDENCE = (
    "Source/contract measurement only; not Unity, IL2CPP, browser, device, "
    "hosted-service or PostgreSQL runtime evidence."
)


def git(repo: Path, *args: str) -> bytes:
    return subprocess.run(
        ["git", "-C", str(repo), *args], check=True, capture_output=True
    ).stdout


def git_text(repo: Path, *args: str) -> str:
    return git(repo, *args).decode("utf-8")


def head_sha(repo: Path) -> str:
    return git_text(repo, "rev-parse", "HEAD").strip()


def status_short(repo: Path) -> list[str]:
    return [line for line in git_text(repo, "status", "--short").splitlines() if line]


def head_tree(repo: Path, prefix: str) -> dict[str, str]:
    """Map path (relative to `prefix`) to blob id for every file under prefix at HEAD."""
    out = git_text(repo, "ls-tree", "-r", "HEAD", "--", prefix)
    result = {}
    base = prefix.rstrip("/") + "/"
    for line in out.splitlines():
        meta, path = line.split("\t", 1)
        if meta.split()[1] != "blob":
            continue
        result[path[len(base):] if path.startswith(base) else path] = meta.split()[2]
    return result


def head_blobs(repo: Path, prefix: str) -> dict[str, bytes]:
    """Read every file under `prefix` at HEAD with one `git cat-file --batch` call."""
    tree = head_tree(repo, prefix)
    names = sorted(tree)
    request = "".join(f"{tree[name]}\n" for name in names).encode("ascii")
    raw = subprocess.run(["git", "-C", str(repo), "cat-file", "--batch"], input=request,
                         check=True, capture_output=True).stdout
    result, pos = {}, 0
    for name in names:
        header_end = raw.index(b"\n", pos)
        _, kind, size = raw[pos:header_end].split(b" ")
        if kind != b"blob":
            raise ValueError(f"unexpected object type for {name}: {kind!r}")
        start = header_end + 1
        result[name] = raw[start:start + int(size)]
        pos = start + int(size) + 1
    return result


def head_bytes(repo: Path, path: str) -> bytes:
    return git(repo, "show", f"HEAD:{path}")


def head_bytes_or_none(repo: Path, path: str) -> bytes | None:
    try:
        return head_bytes(repo, path)
    except subprocess.CalledProcessError:
        return None


def worktree_bytes_or_none(repo: Path, path: str) -> bytes | None:
    candidate = repo / path
    return candidate.read_bytes() if candidate.is_file() else None


def worktree_tree(repo: Path, prefix: str) -> dict[str, Path]:
    root = repo / prefix
    if not root.is_dir():
        return {}
    return {p.relative_to(root).as_posix(): p for p in sorted(root.rglob("*")) if p.is_file()}


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    return sha256_bytes(Path(path).read_bytes())


def utc_stamp() -> str:
    return _dt.datetime.now(_dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")


def environment() -> dict:
    return {
        "python": sys.version.split()[0],
        "platform": platform.platform(),
        "git": git_text(Path("."), "--version").strip(),
    }


def repo_identity(repo: Path) -> dict:
    return {"path": str(repo.resolve()).replace("\\", "/"), "head": head_sha(repo),
            "statusShort": status_short(repo)}


def write_result(out: Path, payload: dict) -> Path:
    """Write JSON to `out`; refuse to overwrite an existing file."""
    out = Path(out)
    out.parent.mkdir(parents=True, exist_ok=True)
    payload = {"schemaVersion": RESULT_SCHEMA_VERSION, "note": NOT_RUNTIME_EVIDENCE, **payload}
    with out.open("x", encoding="utf-8", newline="\n") as handle:
        json.dump(payload, handle, indent=2, sort_keys=False)
        handle.write("\n")
    return out


def compare_to_baseline(current: dict[str, int], baseline: dict[str, int] | None,
                        exact_zero: tuple[str, ...] = (), higher_is_better: tuple[str, ...] = ()) -> dict:
    """Ratchet verdict: fail only when a counter is worse than the baseline.

    Counters in `exact_zero` must be 0 regardless of baseline. Counters in
    `higher_is_better` worsen when they decrease; all others worsen when they increase.
    """
    worsened, failures = [], []
    for name in exact_zero:
        if current.get(name, 0) != 0:
            failures.append(f"{name} must be 0, got {current.get(name)}")
    if baseline is not None:
        for name, value in current.items():
            if name not in baseline:
                continue
            before = baseline[name]
            worse = value < before if name in higher_is_better else value > before
            if worse:
                worsened.append({"counter": name, "baseline": before, "current": value})
    failures.extend(f"{w['counter']} worsened: {w['baseline']} -> {w['current']}" for w in worsened)
    return {"verdict": "fail" if failures else ("pass" if baseline is not None else "baseline-recorded"),
            "worsened": worsened, "failures": failures}


def load_json_or_none(path: str | None) -> dict | None:
    if not path:
        return None
    return json.loads(Path(path).read_text(encoding="utf-8"))
