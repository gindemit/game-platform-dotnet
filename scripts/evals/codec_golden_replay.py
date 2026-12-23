#!/usr/bin/env python3
"""C2/C3: MessagePack byte-golden replay against b8b60bb plus harness smoke (slice 1).

Runs a CodecHarness DLL that was built into an external scratch artifacts path
(never the stale in-repo bin/ output), then:
  C3  `dotnet <dll> self-test --root <sdk>` -> schemaCases==73, hostileJsonCases==5, exit 0
  C2  `dotnet <dll> produce ...` into a new file, compared by case/fingerprint ID with
      the frozen golden copy (scripts/evals/golden/csharp-corpus-b8b60bb.json).
The golden file hash and its `commits` block are ignored; only `cases[].hex` and
`fingerprints[].sha256` are compared. Each diff is triaged from an optional
reviewed triage file; anything without a reviewed class is `unresolved`.

Verdicts: pass (0 diffs, or every diff is an intended contract change or harness
change with its commit), fail (any regression, or a tracked lock/harness file
changed), not-passed (unresolved diffs), blocked (precheck or run failure).
This is codec qualification only, not Unity/IL2CPP/device/live-service evidence.
"""
from __future__ import annotations

import argparse
import base64
import datetime as dt
import json
import os
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import eval_common as ec  # noqa: E402

GOLDEN_BASE = "b8b60bb"
HARNESS_DIR = "tests/acceptance/GamePlatform.CodecHarness"
TRIAGE_CLASSES = {"intended contract change", "harness change", "regression", "unresolved"}
EXPECTED_SCHEMA_CASES = 73
EXPECTED_HOSTILE_JSON_CASES = 5


# ---------------------------------------------------------------- minimal MessagePack reader (triage evidence)
def _mp_decode(data: bytes, i: int = 0):
    t = data[i]
    if t <= 0x7F:
        return t, i + 1
    if t >= 0xE0:
        return t - 256, i + 1
    if 0x80 <= t <= 0x8F:
        return _mp_map(data, i + 1, t & 0x0F)
    if 0x90 <= t <= 0x9F:
        return _mp_array(data, i + 1, t & 0x0F)
    if 0xA0 <= t <= 0xBF:
        n = t & 0x1F
        return ("str", data[i + 1:i + 1 + n].decode("utf-8")), i + 1 + n
    simple = {0xC0: None, 0xC2: False, 0xC3: True}
    if t in simple:
        return simple[t], i + 1
    widths = {0xC4: 1, 0xC5: 2, 0xC6: 4, 0xD9: 1, 0xDA: 2, 0xDB: 4}
    if t in widths:
        w = widths[t]
        n = int.from_bytes(data[i + 1:i + 1 + w], "big")
        start = i + 1 + w
        chunk = data[start:start + n]
        value = ("bin", bytes(chunk)) if t in (0xC4, 0xC5, 0xC6) else ("str", chunk.decode("utf-8"))
        return value, start + n
    ints = {0xCC: (1, False), 0xCD: (2, False), 0xCE: (4, False), 0xCF: (8, False),
            0xD0: (1, True), 0xD1: (2, True), 0xD2: (4, True), 0xD3: (8, True)}
    if t in ints:
        w, signed = ints[t]
        return int.from_bytes(data[i + 1:i + 1 + w], "big", signed=signed), i + 1 + w
    if t in (0xDC, 0xDD, 0xDE, 0xDF):
        w = 2 if t in (0xDC, 0xDE) else 4
        n = int.from_bytes(data[i + 1:i + 1 + w], "big")
        return (_mp_array if t in (0xDC, 0xDD) else _mp_map)(data, i + 1 + w, n)
    raise ValueError(f"unsupported MessagePack type 0x{t:02x} at {i}")


def _mp_array(data: bytes, i: int, n: int):
    items = []
    for _ in range(n):
        value, i = _mp_decode(data, i)
        items.append(value)
    return items, i


def _mp_map(data: bytes, i: int, n: int):
    pairs = []
    for _ in range(n):
        key, i = _mp_decode(data, i)
        value, i = _mp_decode(data, i)
        pairs.append((key, value))
    return ("map", pairs), i


def _opaque_normalize(value, converted: list):
    """Render non-UUID bin values as unpadded base64url strings (the diagnostic opaque-token form)."""
    if isinstance(value, tuple) and value[0] == "bin" and len(value[1]) != 16:
        converted.append(len(value[1]))
        return ("str", base64.urlsafe_b64encode(value[1]).decode("ascii").rstrip("="))
    if isinstance(value, tuple) and value[0] == "map":
        return ("map", [(_opaque_normalize(k, converted), _opaque_normalize(v, converted)) for k, v in value[1]])
    if isinstance(value, list):
        return [_opaque_normalize(v, converted) for v in value]
    return value


def opaque_token_only(golden_hex: str, produced_hex: str) -> dict:
    """True when the two payloads are equal once bin opaque tokens are shown as base64url text."""
    try:
        g_raw, p_raw = bytes.fromhex(golden_hex), bytes.fromhex(produced_hex)
        g_val, g_end = _mp_decode(g_raw)
        p_val, p_end = _mp_decode(p_raw)
        g_conv, p_conv = [], []
        equal = _opaque_normalize(g_val, g_conv) == _opaque_normalize(p_val, p_conv)
        return {"opaqueTokenOnly": equal and g_end == len(g_raw) and p_end == len(p_raw),
                "goldenBinTokens": len(g_conv), "producedBinTokens": len(p_conv)}
    except (ValueError, IndexError, UnicodeDecodeError) as exc:
        return {"opaqueTokenOnly": False, "error": str(exc)}


# ---------------------------------------------------------------- comparison (pure)
def first_diff_offset(left_hex: str, right_hex: str) -> int:
    """Byte offset of the first differing byte; the shorter length if one is a prefix."""
    left, right = bytes.fromhex(left_hex), bytes.fromhex(right_hex)
    for index, (a, b) in enumerate(zip(left, right)):
        if a != b:
            return index
    return min(len(left), len(right))


def compare(golden: dict, produced: dict) -> dict:
    g_cases = {c["id"]: c for c in golden.get("cases", [])}
    p_cases = {c["id"]: c for c in produced.get("cases", [])}
    g_fp = {f["id"]: f["sha256"] for f in golden.get("fingerprints", [])}
    p_fp = {f["id"]: f["sha256"] for f in produced.get("fingerprints", [])}
    byte_diffs = []
    for cid in sorted(set(g_cases) & set(p_cases)):
        g_hex, p_hex = g_cases[cid]["hex"].lower(), p_cases[cid]["hex"].lower()
        if g_hex != p_hex:
            byte_diffs.append({"id": cid, "schema": g_cases[cid].get("schema"),
                               "goldenBytes": len(g_hex) // 2, "producedBytes": len(p_hex) // 2,
                               "firstDifferingByteOffset": first_diff_offset(g_hex, p_hex),
                               **opaque_token_only(g_hex, p_hex)})
    schema_changes = sorted(cid for cid in set(g_cases) & set(p_cases)
                            if g_cases[cid].get("schema") != p_cases[cid].get("schema"))
    fingerprint_diffs = sorted(fid for fid in set(g_fp) & set(p_fp) if g_fp[fid].lower() != p_fp[fid].lower())
    return {
        "goldenCases": len(g_cases), "producedCases": len(p_cases),
        "goldenFingerprints": len(g_fp), "producedFingerprints": len(p_fp),
        "byteDiffs": byte_diffs,
        "idSetDelta": {"missingFromProduced": sorted(set(g_cases) - set(p_cases)),
                       "newInProduced": sorted(set(p_cases) - set(g_cases))},
        "fingerprintIdSetDelta": {"missingFromProduced": sorted(set(g_fp) - set(p_fp)),
                                  "newInProduced": sorted(set(p_fp) - set(g_fp))},
        "schemaRefChanges": schema_changes,
        "fingerprintDiffs": fingerprint_diffs,
    }


def triage(comparison: dict, reviewed: dict) -> list[dict]:
    """Attach a reviewed class/commit to each diff; default `unresolved`."""
    evidence = {d["id"]: d for d in comparison["byteDiffs"]}
    items = [("case", d["id"]) for d in comparison["byteDiffs"]]
    items += [("case-missing", i) for i in comparison["idSetDelta"]["missingFromProduced"]]
    items += [("case-new", i) for i in comparison["idSetDelta"]["newInProduced"]]
    items += [("fingerprint", i) for i in comparison["fingerprintDiffs"]]
    items += [("fingerprint-missing", i) for i in comparison["fingerprintIdSetDelta"]["missingFromProduced"]]
    items += [("fingerprint-new", i) for i in comparison["fingerprintIdSetDelta"]["newInProduced"]]
    result = []
    for kind, ident in items:
        entry = reviewed.get(ident) or {}
        cls = entry.get("class", "unresolved")
        if cls not in TRIAGE_CLASSES:
            cls = "unresolved"
        if cls in {"intended contract change", "harness change"} and not entry.get("commit"):
            cls = "unresolved"
        requirement = entry.get("requires")
        held = None
        if requirement:
            held = bool(kind == "case" and evidence.get(ident, {}).get(requirement))
            if not held:
                cls = "unresolved"
        result.append({"kind": kind, "id": ident, "class": cls, "commit": entry.get("commit"),
                       "reason": entry.get("reason"), "requires": requirement, "requirementHeld": held})
    return result


def verdict(smoke: dict, triaged: list[dict], tree_failures: list[str]) -> str:
    if tree_failures or any(t["class"] == "regression" for t in triaged):
        return "fail"
    if not smoke.get("ok"):
        return "fail"
    if any(t["class"] == "unresolved" for t in triaged):
        return "not-passed"
    return "pass"


def parse_last_json(stdout: str) -> dict | None:
    for line in reversed(stdout.strip().splitlines()):
        line = line.strip()
        if line.startswith("{"):
            try:
                return json.loads(line)
            except json.JSONDecodeError:
                continue
    return None


# ---------------------------------------------------------------- side-effect steps
def list_processes() -> list[dict]:
    """dotnet/MSBuild/Unity processes with command lines (Windows CIM; ps elsewhere)."""
    if os.name == "nt":
        script = ("Get-CimInstance Win32_Process -Filter \"Name='dotnet.exe' OR Name='MSBuild.exe' OR Name='Unity.exe'\" "
                  "| Select-Object ProcessId,Name,CommandLine | ConvertTo-Json -Compress")
        proc = subprocess.run(["powershell", "-NoProfile", "-NonInteractive", "-Command", script],
                              capture_output=True, text=True)
        text = proc.stdout.strip()
        if not text:
            return []
        data = json.loads(text)
        data = data if isinstance(data, list) else [data]
        return [{"pid": d.get("ProcessId"), "name": d.get("Name"), "commandLine": d.get("CommandLine")} for d in data]
    proc = subprocess.run(["ps", "-eo", "pid,args"], capture_output=True, text=True)
    return [{"pid": line.split(None, 1)[0], "name": "", "commandLine": line.split(None, 1)[1]}
            for line in proc.stdout.splitlines()[1:]
            if any(k in line for k in ("dotnet", "MSBuild", "Unity")) and len(line.split(None, 1)) == 2]


def precheck(sdk: Path) -> dict:
    sdk_norm = str(sdk.resolve()).replace("\\", "/").lower()
    procs = list_processes()
    blockers, unknown = [], []
    for p in procs:
        cmd = (p.get("commandLine") or "").replace("\\", "/").lower()
        if sdk_norm in cmd:
            blockers.append(p)
        else:
            unknown.append(p)
    return {"processes": procs, "blockers": blockers, "unknownTargets": unknown}


def tracked_build_inputs_changed(sdk: Path) -> list[str]:
    out = ec.git_text(sdk, "status", "--porcelain", "--untracked-files=no", "--",
                      ":(glob)**/packages.lock.json", HARNESS_DIR)
    return [line for line in out.splitlines() if line]


def run(cmd: list[str], cwd: Path) -> dict:
    started = dt.datetime.now(dt.timezone.utc)
    proc = subprocess.run(cmd, cwd=str(cwd), capture_output=True, text=True, encoding="utf-8", errors="replace")
    return {"argv": cmd, "exitCode": proc.returncode, "stdout": proc.stdout[-4000:], "stderr": proc.stderr[-4000:],
            "seconds": round((dt.datetime.now(dt.timezone.utc) - started).total_seconds(), 2)}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--sdk", type=Path, required=True)
    parser.add_argument("--dll", type=Path, required=True, help="Scratch-built GamePlatform.CodecHarness.dll")
    parser.add_argument("--golden", type=Path, required=True)
    parser.add_argument("--sdk-commit", required=True)
    parser.add_argument("--backend-commit", required=True)
    parser.add_argument("--unity-commit", required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--triage", type=Path, help="Reviewed triage JSON: {id: {class, commit, reason}}")
    parser.add_argument("--pre-status", type=Path, help="`git status --short` captured before the build")
    args = parser.parse_args(argv)
    sdk = args.sdk.resolve()
    stamp = ec.utc_stamp()
    payload: dict = {"eval": "C2-C3-codec-golden-replay", "generatedUtc": stamp, "environment": ec.environment(),
                     "repositories": {"sdk": ec.repo_identity(sdk)}, "goldenBase": GOLDEN_BASE,
                     "commitsArgument": {"sdk": args.sdk_commit, "backend": args.backend_commit,
                                         "unity": args.unity_commit}}
    dotnet_info = run(["dotnet", "--version"], sdk)
    payload["environment"]["dotnet"] = dotnet_info["stdout"].strip()

    pre = precheck(sdk)
    payload["precheck"] = pre
    dll = args.dll.resolve()
    stale_dir = (sdk / HARNESS_DIR / "bin").resolve()
    problems = []
    if pre["blockers"]:
        problems.append("a dotnet/MSBuild/Unity process references the SDK checkout")
    if not dll.is_file():
        problems.append(f"DLL not found: {dll}")
    elif stale_dir in dll.parents or sdk in dll.parents:
        problems.append("refusing an in-repository DLL; build into an external --artifacts-path")
    if problems:
        payload.update(verdict="blocked", blockers=problems)
        ec.write_result(args.out, payload)
        print(json.dumps({"verdict": "blocked", "blockers": problems}, indent=2))
        return 2
    payload["dll"] = {"path": str(dll).replace("\\", "/"), "sha256": ec.sha256_file(dll),
                      "builtUtc": dt.datetime.fromtimestamp(dll.stat().st_mtime, dt.timezone.utc).isoformat()}

    # C3: harness smoke
    self_test = run(["dotnet", str(dll), "self-test", "--root", str(sdk)], sdk)
    parsed = parse_last_json(self_test["stdout"]) or {}
    smoke = {"exitCode": self_test["exitCode"], "schemaCases": parsed.get("schemaCases"),
             "hostileJsonCases": parsed.get("hostileJsonCases"), "raw": parsed, "seconds": self_test["seconds"]}
    smoke["ok"] = (self_test["exitCode"] == 0 and smoke["schemaCases"] == EXPECTED_SCHEMA_CASES
                   and smoke["hostileJsonCases"] == EXPECTED_HOSTILE_JSON_CASES)
    if not parsed:
        smoke["stderr"] = self_test["stderr"]
    payload["c3"] = smoke

    # C2: produce + compare
    produced_path = args.out.with_name(args.out.stem + "-produced.json")
    produce = run(["dotnet", str(dll), "produce", "--root", str(sdk), "--output", str(produced_path),
                   "--sdk-commit", args.sdk_commit, "--backend-commit", args.backend_commit,
                   "--unity-commit", args.unity_commit], sdk)
    payload["produce"] = {k: produce[k] for k in ("argv", "exitCode", "seconds")} | \
                         {"stdoutSummary": parse_last_json(produce["stdout"]),
                          "output": str(produced_path).replace("\\", "/")}
    if produce["exitCode"] != 0 or not produced_path.is_file():
        payload["produce"]["stderr"] = produce["stderr"]
        payload.update(verdict="blocked", blockers=["produce failed"])
        ec.write_result(args.out, payload)
        print(json.dumps({"verdict": "blocked", "blockers": ["produce failed"], "c3": smoke}, indent=2, default=str))
        return 2
    golden = json.loads(args.golden.read_text(encoding="utf-8"))
    produced = json.loads(produced_path.read_text(encoding="utf-8"))
    comparison = compare(golden, produced)
    reviewed = json.loads(args.triage.read_text(encoding="utf-8")) if args.triage else {}
    triaged = triage(comparison, reviewed)
    payload["golden"] = {"path": str(args.golden).replace("\\", "/"), "sha256": ec.sha256_file(args.golden),
                         "commits": golden.get("commits")}
    payload["c2"] = comparison | {"triage": triaged,
                                  "counters": {"byte_diffs": len(comparison["byteDiffs"]),
                                               "id_set_delta": sum(len(v) for v in comparison["idSetDelta"].values()),
                                               "fingerprint_diffs": len(comparison["fingerprintDiffs"])}}
    payload["commitsSinceGolden"] = ec.git_text(
        sdk, "log", "--format=%h %s", f"{GOLDEN_BASE}..HEAD", "--",
        "src/GamePlatform.Serialization.MessagePack", HARNESS_DIR, "contracts/v1", "tests/acceptance/core-corpus.json",
        "Directory.Packages.props").splitlines()

    # Tree check after the build and runs
    changed_inputs = tracked_build_inputs_changed(sdk)
    post_status = ec.status_short(sdk)
    pre_status = [line for line in args.pre_status.read_text(encoding="utf-8").splitlines() if line] \
        if args.pre_status else None
    tree_failures = [f"tracked build input changed: {line}" for line in changed_inputs]
    payload["treeCheck"] = {"trackedLockOrHarnessChanges": changed_inputs, "postStatusShort": post_status,
                            "preStatusShort": pre_status,
                            "concurrentActivity": sorted(set(post_status) ^ set(pre_status)) if pre_status is not None else None}
    payload["verdict"] = verdict(smoke, triaged, tree_failures)
    payload["failures"] = tree_failures + ([] if smoke["ok"] else ["C3 smoke failed"])
    ec.write_result(args.out, payload)
    print(json.dumps({"verdict": payload["verdict"], "c3": {k: smoke[k] for k in ("exitCode", "schemaCases", "hostileJsonCases", "ok")},
                      "c2": payload["c2"]["counters"], "triage": triaged, "treeFailures": tree_failures}, indent=2))
    return {"pass": 0, "not-passed": 3, "fail": 1}.get(payload["verdict"], 2)


if __name__ == "__main__":
    sys.exit(main())
