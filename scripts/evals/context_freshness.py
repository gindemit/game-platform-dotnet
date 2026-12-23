#!/usr/bin/env python3
"""C4: agent-context freshness (slice 1, one-time measurement).

Reads declared data only: `agent/provider.json`, `docs/IMPLEMENTATION_STATUS.md`,
the UPM `package-content-manifest.json`, and git history. Command text found in
any manifest (for example provider `checks[].argv`) is inspected as data and is
never executed. The only subprocesses are `git` and the workspace's read-only
`scripts/agent-guide.py features|feature --compact` navigation CLI.

Counters (HEAD column is compared with the baseline; working-tree column is labelled):
  summary_mismatch    status-kind provider sections whose summary numbers/SHAs are
                      absent from the status document's head section
  stale_env           provider checks whose environment names a disposable checkout
  incomplete_packets  (cross-repo) workspace features whose `feature <id> --compact`
                      packet reports packetIncomplete (design-only proposals with no
                      feature/layer mapping are listed separately, not counted)
  status_lag          commits touching src/ after the status document's
                      "Latest inspected source" SHA (report; blocks only a consumer repin)
  upm_lag             commits touching src/ since the UPM manifest sourceCommit
                      (report; blocks only a consumer repin)
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import eval_common as ec  # noqa: E402

HERE = Path(__file__).resolve().parent
DEFAULT_BASELINE = HERE / "baselines" / "c4-context-freshness.json"
PROVIDER = "agent/provider.json"
STATUS = "docs/IMPLEMENTATION_STATUS.md"
UPM_MANIFEST = "upm/com.gindemit.game-platform/package-content-manifest.json"
NUMBER = re.compile(r"(?<![\w.])\d{1,3}(?:,\d{3})+(?![\w,])|(?<![\w.,])\d{2,}(?![\w,])")
SHA = re.compile(r"\b[0-9a-f]{7,40}\b")
LATEST_INSPECTED = re.compile(r"Latest inspected source\s+`?([0-9a-f]{7,40})`?", re.IGNORECASE)
DISPOSABLE = re.compile(r"disposable\s+checkout", re.IGNORECASE)


def head_section(markdown: str) -> str:
    """Text of the first `## ` section (the current-status head), excluding later sections."""
    lines = markdown.splitlines()
    start = next((i for i, line in enumerate(lines) if line.startswith("## ")), None)
    if start is None:
        return markdown
    end = next((i for i in range(start + 1, len(lines)) if lines[i].startswith("## ")), len(lines))
    return "\n".join(lines[start:end])


def numbers(text: str) -> set[str]:
    return {m.group(0).replace(",", "") for m in NUMBER.finditer(text)}


def shas(text: str) -> set[str]:
    return {m.group(0) for m in SHA.finditer(text) if re.search(r"[a-f]", m.group(0)) and re.search(r"\d", m.group(0))}


def summary_mismatches(provider: dict, status_text: str) -> list[dict]:
    head = head_section(status_text)
    head_numbers, head_shas = numbers(head), shas(head)
    result = []
    for section in provider.get("sections", []):
        if section.get("kind") != "status":
            continue
        summary = section.get("summary", "")
        missing_numbers = sorted(numbers(summary) - head_numbers, key=lambda x: (len(x), x))
        missing_shas = sorted(s for s in shas(summary)
                              if not any(h.startswith(s) or s.startswith(h) for h in head_shas))
        if missing_numbers or missing_shas:
            result.append({"section": section.get("id"), "path": section.get("path"),
                           "missingNumbers": missing_numbers, "missingShas": missing_shas})
    return result


def stale_env(provider: dict) -> list[dict]:
    return [{"check": c.get("id"), "environment": c.get("environment")}
            for c in provider.get("checks", []) if DISPOSABLE.search(str(c.get("environment", "")))]


def src_commits_since(sdk: Path, base: str | None) -> dict:
    if not base:
        return {"base": None, "count": None, "commits": [], "error": "base SHA not found"}
    try:
        out = ec.git_text(sdk, "log", "--format=%h %s", f"{base}..HEAD", "--", "src/")
    except subprocess.CalledProcessError as exc:
        return {"base": base, "count": None, "commits": [], "error": f"git log failed: {exc.returncode}"}
    commits = [line for line in out.splitlines() if line]
    return {"base": base, "count": len(commits), "commits": commits}


def incomplete_packets(workspace: Path | None) -> dict:
    """Cross-repo: ask the workspace navigation CLI for each feature packet (read-only)."""
    if workspace is None:
        return {"count": None, "features": [], "error": "no --workspace given"}
    cli = workspace / "scripts" / "agent-guide.py"
    if not cli.is_file():
        return {"count": None, "features": [], "error": f"missing {cli}"}

    def run(*args: str) -> dict:
        proc = subprocess.run([sys.executable, str(cli), *args], cwd=str(workspace),
                              capture_output=True, text=True, encoding="utf-8")
        return json.loads(proc.stdout)

    ids, offset = [], 0
    while offset is not None:
        page = run("features", "--offset", str(offset)) if offset else run("features")
        ids.extend(item["id"] for item in page["result"]["items"])
        offset = page["result"].get("nextOffset")
    def classify(feature: str) -> dict | None:
        envelope = run("feature", feature, "--compact")
        if not envelope.get("packetIncomplete"):
            return None
        result = envelope.get("result", {})
        errors = (result.get("mandatoryContext") or {}).get("errors") or []
        freshness = (result.get("freshness") or {}).get("errors") or []
        if result.get("omitted"):
            reason = "budget-overflow"
        elif any(str(e).startswith("missing feature/layer mapping") for e in errors):
            reason = "unmapped-design-only"
        else:
            reason = "context-error"
        return {"feature": feature, "reason": reason, "requiredCharacters": result.get("requiredCharacters"),
                "errors": [str(e) for e in errors + freshness]}

    with ThreadPoolExecutor(max_workers=8) as pool:
        incomplete = [item for item in pool.map(classify, ids) if item is not None]
    bound = [item for item in incomplete if item["reason"] != "unmapped-design-only"]
    return {"count": len(bound), "featuresChecked": len(ids), "features": bound,
            "unmappedDesignOnly": [item["feature"] for item in incomplete if item["reason"] == "unmapped-design-only"],
            "countDefinition": "features whose default `feature <id> --compact` packet reports packetIncomplete, "
                               "excluding design-only proposals that have no feature/layer mapping (listed separately)",
            "workspace": ec.repo_identity(workspace),
            "label": "cross-repo: workspace CLI reads the checked-out working trees of all four repositories"}


def measure(provider_bytes: bytes | None, status_bytes: bytes | None, manifest_bytes: bytes | None,
            sdk: Path, packets: dict) -> dict:
    provider = json.loads(provider_bytes.decode("utf-8")) if provider_bytes else {}
    status_text = status_bytes.decode("utf-8") if status_bytes else ""
    manifest = json.loads(manifest_bytes.decode("utf-8")) if manifest_bytes else {}
    mismatch = summary_mismatches(provider, status_text)
    stale = stale_env(provider)
    latest = LATEST_INSPECTED.search(head_section(status_text))
    status_lag = src_commits_since(sdk, latest.group(1) if latest else None)
    upm_lag = src_commits_since(sdk, manifest.get("sourceCommit"))
    counters = {
        "summary_mismatch": len(mismatch),
        "stale_env": len(stale),
        "incomplete_packets": packets.get("count"),
        "status_lag": status_lag["count"],
        "upm_lag": upm_lag["count"],
    }
    return {"counters": counters, "details": {
        "summaryMismatch": mismatch, "staleEnv": stale, "statusLag": status_lag, "upmLag": upm_lag,
        "statusHeadSection": head_section(status_text).splitlines()[0] if status_text else None,
        "upmManifestSourceCommit": manifest.get("sourceCommit"),
        "compareUpmProvenance": "not invoked: scripts/compare-upm-provenance.py has no report mode; it requires "
                                "--committed and --reproduced trees, so upm_lag is computed from git history",
    }}


def unmeasured_counters(counters: dict, baseline: dict | None, names: tuple[str, ...]) -> list[str]:
    """Ratchet counters the baseline holds but this run could not measure (value None)."""
    return [name for name in names if baseline and name in baseline and counters.get(name) is None]


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--sdk", type=Path, required=True)
    parser.add_argument("--workspace", type=Path, help="Workspace checkout for the cross-repo packet counter")
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--baseline", default=str(DEFAULT_BASELINE))
    args = parser.parse_args(argv)
    baseline_path = Path(args.baseline) if args.baseline else None
    baseline = ec.load_json_or_none(str(baseline_path)) if baseline_path and baseline_path.is_file() else None

    packets = incomplete_packets(args.workspace)
    head = measure(ec.head_bytes_or_none(args.sdk, PROVIDER), ec.head_bytes_or_none(args.sdk, STATUS),
                   ec.head_bytes_or_none(args.sdk, UPM_MANIFEST), args.sdk, packets)
    work = measure(ec.worktree_bytes_or_none(args.sdk, PROVIDER), ec.worktree_bytes_or_none(args.sdk, STATUS),
                   ec.worktree_bytes_or_none(args.sdk, UPM_MANIFEST), args.sdk, packets)
    ratchet_names = ("summary_mismatch", "stale_env", "incomplete_packets")
    ratchet = {k: v for k, v in head["counters"].items() if k in ratchet_names and v is not None}
    baseline_counters = baseline.get("counters") if baseline else None
    verdict = ec.compare_to_baseline(ratchet, baseline_counters)
    missing = unmeasured_counters(head["counters"], baseline_counters, ratchet_names)
    if missing:
        # A counter that was not measured cannot be shown to be "not worse than baseline".
        verdict["failures"].extend(f"{name} not measured; baseline comparison impossible" for name in missing)
        verdict["verdict"] = "fail"
    payload = {
        "eval": "C4-context-freshness",
        "generatedUtc": ec.utc_stamp(),
        "environment": ec.environment(),
        "repositories": {"sdk": ec.repo_identity(args.sdk)},
        "baseline": str(baseline_path).replace("\\", "/") if baseline else None,
        "verdict": verdict,
        "reportOnlyCounters": ["status_lag", "upm_lag"],
        "incompletePackets": packets,
        "head": head,
        "workingTree": work,
    }
    out = ec.write_result(args.out, payload)
    print(json.dumps({"verdict": verdict["verdict"], "head": head["counters"],
                      "workingTree": work["counters"], "out": str(out)}, indent=2))
    return 1 if verdict["verdict"] == "fail" else 0


if __name__ == "__main__":
    sys.exit(main())
