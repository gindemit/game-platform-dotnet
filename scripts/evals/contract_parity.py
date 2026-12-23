#!/usr/bin/env python3
"""C1: contract mirror parity and enforced pin coverage (slice 1, one-time measurement).

Reads the SDK and backend `contracts/**` and SDK `src/GamePlatform.Transport.Http/*.cs`
at HEAD (primary column) and from the working tree (secondary, labelled column).
Writes a JSON result to a new file. It never edits either repository and never
executes commands taken from manifests.

Counters:
  enforced_pin_coverage  pinnable files whose pin CI checks: every file of a snapshot that
                         scripts/validate.py reads, plus the files generate-schema.py --check hashes
  consumed_mismatch      files present in both mirrors whose SHA-256 differs (allowlist excluded)
  unmirrored_families    route families whose SDK contract paths are all absent
  unmapped_routes        extracted route literals neither mapped nor ignored (must be 0)
  pin_shape_violations   snapshots missing required keys + pinnable files pinned by no snapshot
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path
from typing import Iterable

sys.path.insert(0, str(Path(__file__).resolve().parent))
import eval_common as ec  # noqa: E402

HERE = Path(__file__).resolve().parent
DEFAULT_TABLE = HERE / "route-families.json"
DEFAULT_BASELINE = HERE / "baselines" / "c1-contract-parity.json"


# ---------------------------------------------------------------- extraction
def extract_slash_literals(source: str) -> list[str]:
    """Return decoded regular string literals whose content starts with '/'.

    Skips // and /* */ comments, char literals, verbatim (@"..."), interpolated
    ($"...") and raw (\"\"\"...) strings. Rule id: whole-literal-slash-v1.
    """
    found: list[str] = []
    i, n = 0, len(source)
    while i < n:
        c = source[i]
        nxt = source[i + 1] if i + 1 < n else ""
        if c == "/" and nxt == "/":
            j = source.find("\n", i)
            i = n if j < 0 else j
            continue
        if c == "/" and nxt == "*":
            j = source.find("*/", i + 2)
            i = n if j < 0 else j + 2
            continue
        if c == "'":
            i += 1
            while i < n and source[i] != "'":
                i += 2 if source[i] == "\\" else 1
            i += 1
            continue
        if c in "@$" and (nxt == '"' or (nxt in "@$" and source[i + 2:i + 3] == '"')):
            prefix_end = i + (2 if nxt in "@$" else 1)
            verbatim = "@" in source[i:prefix_end]
            i = prefix_end + 1
            while i < n:
                if source[i] == "\\" and not verbatim:
                    i += 2
                    continue
                if source[i] == '"':
                    if verbatim and source[i + 1:i + 2] == '"':
                        i += 2
                        continue
                    break
                i += 1
            i += 1
            continue
        if c == '"':
            if source.startswith('"""', i):
                j = source.find('"""', i + 3)
                i = n if j < 0 else j + 3
                continue
            j = i + 1
            chars = []
            while j < n and source[j] != '"' and source[j] != "\n":
                if source[j] == "\\" and j + 1 < n:
                    chars.append(source[j:j + 2].encode().decode("unicode_escape"))
                    j += 2
                    continue
                chars.append(source[j])
                j += 1
            value = "".join(chars)
            if value.startswith("/"):
                found.append(value)
            i = j + 1
            continue
        i += 1
    return found


def transport_files_head(sdk: Path) -> dict[str, str]:
    blobs = ec.head_blobs(sdk, "src/GamePlatform.Transport.Http")
    return {name: data.decode("utf-8-sig") for name, data in sorted(blobs.items())
            if "/" not in name and name.endswith(".cs")}


def transport_files_worktree(sdk: Path) -> dict[str, str]:
    root = sdk / "src" / "GamePlatform.Transport.Http"
    return {p.name: p.read_text(encoding="utf-8-sig") for p in sorted(root.glob("*.cs"))}


def extract_routes(files: dict[str, str]) -> list[dict]:
    return [{"file": name, "literal": lit} for name, text in files.items() for lit in extract_slash_literals(text)]


# ---------------------------------------------------------------- metrics
def enforced_snapshot_names(validate_source: str) -> list[str]:
    """Snapshots that validate.py reads: 'snapshot.json' (root) and '<family>/snapshot.json'."""
    names = set()
    if re.search(r'"contracts"\s*/\s*"snapshot\.json"', validate_source):
        names.add("snapshot.json")
    for match in re.finditer(r'contracts/([\w.-]+)/snapshot\.json', validate_source):
        names.add(f"{match.group(1)}/snapshot.json")
    return sorted(names)


SCHEMA_CHECK = "src/GamePlatform.Serialization.MessagePack/generate-schema.py"
CI_WORKFLOW = ".github/workflows/ci.yml"


def schema_check_files(generator_source: str, ci_source: str, contract_files: Iterable[str]) -> list[str]:
    """Contract files whose pin `generate-schema.py --check` verifies, when CI runs that check.

    Reads the `<dir>.glob('*.json')` and single-file entries of its `paths` list. The script
    raises on an unpinned or mismatching file, so every file it hashes is enforced.
    """
    if not re.search(r"^\s*(?:- )?run:.*generate-schema\.py --check", ci_source, re.M):
        return []
    block = re.search(r"^paths = \[(.*?)\]\n", generator_source, re.M | re.S)
    if not block:
        raise ValueError("generate-schema.py: `paths` list not found; update schema_check_files")
    globs = re.findall(r"'contracts/([^']+)'\)\.glob\('\*\.json'\)", block.group(1))
    singles = set(re.findall(r"'contracts/([^']+\.json)'", block.group(1)))
    return sorted(p for p in contract_files
                  if p in singles or (p.endswith(".json") and p.rpartition("/")[0] in globs))


def is_pinnable(path: str) -> bool:
    return path != "README.md" and Path(path).name != "snapshot.json"


def compute(sdk_files: dict[str, bytes], backend_files: dict[str, bytes], routes: list[dict],
            enforced: list[str], table: dict, schema_checked: Iterable[str] = ()) -> dict:
    pinnable = sorted(p for p in sdk_files if is_pinnable(p))
    snapshots: dict[str, dict] = {}
    for path in sorted(p for p in sdk_files if Path(p).name == "snapshot.json"):
        try:
            snapshots[path] = json.loads(sdk_files[path].decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError):
            snapshots[path] = {}

    pinned_by: dict[str, list[str]] = {}
    hash_mismatches = []
    for snap, data in snapshots.items():
        for rel, expected in (data.get("files") or {}).items():
            pinned_by.setdefault(rel, []).append(snap)
            actual = ec.sha256_bytes(sdk_files[rel]) if rel in sdk_files else None
            if actual != expected:
                hash_mismatches.append({"snapshot": snap, "file": rel, "expected": expected, "actual": actual})

    enforced_pinned = sorted({rel for snap in enforced for rel in (snapshots.get(snap, {}).get("files") or {})
                              if rel in sdk_files and is_pinnable(rel)}
                             | {rel for rel in schema_checked if rel in pinned_by and is_pinnable(rel)})
    unenforced_only = sorted(p for p in pinnable if p in pinned_by and p not in enforced_pinned)
    unpinned = sorted(p for p in pinnable if p not in pinned_by)

    required = table["requiredSnapshotKeys"]
    shape = [{"snapshot": snap, "missingKeys": [k for k in required if k not in data]}
             for snap, data in snapshots.items() if any(k not in data for k in required)]
    pin_shape_violations = [{"kind": "snapshot-shape", **s} for s in shape] + \
                           [{"kind": "unpinned-file", "file": p} for p in unpinned]

    expected_diff = table["expectedDifferences"]
    common = sorted(set(sdk_files) & set(backend_files))
    differing = [p for p in common if ec.sha256_bytes(sdk_files[p]) != ec.sha256_bytes(backend_files[p])]
    consumed_mismatch = [p for p in differing if p not in expected_diff]

    route_to_family = {r: fam for fam, spec in table["families"].items() for r in spec["routes"]}
    ignored = table["ignoredFragments"]
    unmapped = sorted({r["literal"] for r in routes if r["literal"] not in route_to_family and r["literal"] not in ignored})
    used_families = sorted({route_to_family[r["literal"]] for r in routes if r["literal"] in route_to_family})
    unmirrored = []
    for fam in used_families:
        paths = table["families"][fam]["sdkContractPaths"]
        if not any(p in sdk_files for p in paths):
            backend_present = [p for p in paths if p in backend_files]
            unmirrored.append({"family": fam, "sdkContractPaths": paths, "backendHas": backend_present})
    stale_table_routes = sorted(set(route_to_family) - {r["literal"] for r in routes})

    counters = {
        "enforced_pin_coverage_numerator": len(enforced_pinned),
        "enforced_pin_coverage_denominator": len(pinnable),
        "consumed_mismatch": len(consumed_mismatch),
        "unmirrored_families": len(unmirrored),
        "unmapped_routes": len(unmapped),
        "pin_shape_violations": len(pin_shape_violations),
    }
    return {
        "counters": counters,
        "enforced_pin_coverage": f"{len(enforced_pinned)}/{len(pinnable)}",
        "details": {
            "sdkContractFiles": len(sdk_files),
            "backendContractFiles": len(backend_files),
            "enforcedSnapshots": enforced,
            "schemaCheckFiles": sorted(schema_checked),
            "allSnapshots": sorted(snapshots),
            "pinnedButUnenforcedFiles": unenforced_only,
            "unpinnedPinnableFiles": unpinned,
            "pinHashMismatches": hash_mismatches,
            "commonFiles": len(common),
            "differingCommonFiles": differing,
            "consumedMismatchFiles": consumed_mismatch,
            "expectedDifferencesApplied": {p: expected_diff[p] for p in differing if p in expected_diff},
            "sdkOnlyFiles": sorted(set(sdk_files) - set(backend_files)),
            "backendOnlyFiles": sorted(set(backend_files) - set(sdk_files)),
            "rawRoutes": routes,
            "routeLiteralCount": len(routes),
            "unmappedRoutes": unmapped,
            "familiesUsed": used_families,
            "unmirroredFamilies": unmirrored,
            "tableRoutesNotFound": stale_table_routes,
            "pinShapeViolations": pin_shape_violations,
        },
    }


def ratchet_counters(counters: dict) -> dict:
    return {k: v for k, v in counters.items() if k != "enforced_pin_coverage_denominator"}


def head_contracts(repo: Path) -> dict[str, bytes]:
    return ec.head_blobs(repo, "contracts")


def worktree_contracts(repo: Path) -> dict[str, bytes]:
    return {p: f.read_bytes() for p, f in ec.worktree_tree(repo, "contracts").items()}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--sdk", type=Path, required=True)
    parser.add_argument("--backend", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--table", type=Path, default=DEFAULT_TABLE)
    parser.add_argument("--baseline", default=str(DEFAULT_BASELINE),
                        help="Baseline counters JSON; ignored when the file does not exist")
    args = parser.parse_args(argv)
    table = json.loads(args.table.read_text(encoding="utf-8"))
    baseline_path = Path(args.baseline) if args.baseline else None
    baseline = ec.load_json_or_none(str(baseline_path)) if baseline_path and baseline_path.is_file() else None

    validate_head = ec.head_bytes(args.sdk, "scripts/validate.py").decode("utf-8")
    sdk_head = head_contracts(args.sdk)
    checked_head = schema_check_files(ec.head_bytes(args.sdk, SCHEMA_CHECK).decode("utf-8"),
                                      ec.head_bytes(args.sdk, CI_WORKFLOW).decode("utf-8"), sdk_head)
    head = compute(sdk_head, head_contracts(args.backend), extract_routes(transport_files_head(args.sdk)),
                   enforced_snapshot_names(validate_head), table, checked_head)
    validate_wt = (args.sdk / "scripts" / "validate.py").read_text(encoding="utf-8")
    sdk_work = worktree_contracts(args.sdk)
    checked_wt = schema_check_files((args.sdk / SCHEMA_CHECK).read_text(encoding="utf-8"),
                                    (args.sdk / CI_WORKFLOW).read_text(encoding="utf-8"), sdk_work)
    work = compute(sdk_work, worktree_contracts(args.backend),
                   extract_routes(transport_files_worktree(args.sdk)), enforced_snapshot_names(validate_wt), table,
                   checked_wt)
    verdict = ec.compare_to_baseline(ratchet_counters(head["counters"]),
                                     baseline.get("counters") if baseline else None,
                                     exact_zero=("unmapped_routes",),
                                     higher_is_better=("enforced_pin_coverage_numerator",))
    payload = {
        "eval": "C1-contract-parity",
        "generatedUtc": ec.utc_stamp(),
        "environment": ec.environment(),
        "repositories": {"sdk": ec.repo_identity(args.sdk), "backend": ec.repo_identity(args.backend)},
        "extractionRule": table["extractionRule"],
        "routeTableSha256": ec.sha256_file(args.table),
        "baseline": str(baseline_path).replace("\\", "/") if baseline else None,
        "verdict": verdict,
        "head": head,
        "workingTree": work,
    }
    out = ec.write_result(args.out, payload)
    summary = {"verdict": verdict["verdict"], "head": head["counters"], "workingTree": work["counters"], "out": str(out)}
    print(json.dumps(summary, indent=2))
    return 1 if verdict["verdict"] == "fail" else 0


if __name__ == "__main__":
    sys.exit(main())
