#!/usr/bin/env python3
"""C5: seeded-defect pre-review lint (slice 1, optional, go/no-go only).

Sends each labelled text-only diff, together with rules.md, to a headless
`claude -p --model haiku` subject with read-only tools, then scores the reply
deterministically. Diffs are never applied. The labels in dataset.json are frozen
before any run; their diff SHA-256 values are verified before the first call.

Go if every sample catches >= 5/6 seeds with the correct rule ID and raises
<= 1/4 false alarms on clean diffs. A go only justifies a larger trial. It never
qualifies a model as the required fresh nonauthor reviewer.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import eval_common as ec  # noqa: E402

HERE = Path(__file__).resolve().parent
MAX_RUNS = 30
GO_MIN_RECALL = 5
GO_MAX_FALSE_ALARMS = 1
PROMPT = """You are a pre-review lint for a portable .NET game-platform SDK.
Check the diff below ONLY against the numbered rules. Report a finding only when a
changed (+/-) line violates a rule. Ignore style and anything the rules do not cover.
Do not use tools; everything you need is below.

Reply with exactly one JSON object and nothing else:
{{"findings": [{{"rule_id": "<one rule ID from the table>", "summary": "<one sentence>"}}]}}
Use {{"findings": []}} when no rule is violated.

=== RULES ===
{rules}
=== DIFF ({diff_id}) ===
{diff}
"""


def load_dataset(path: Path) -> dict:
    dataset = json.loads(path.read_text(encoding="utf-8"))
    for item in dataset["items"]:
        data = (path.parent / item["diff"]).read_bytes()
        if hashlib.sha256(data).hexdigest() != item["diffSha256"]:
            raise SystemExit(f"diff hash changed after labelling: {item['id']}")
    return dataset


def rule_ids(rules_text: str) -> set[str]:
    return set(re.findall(r"^\|\s*`([A-Z0-9-]+)`\s*\|", rules_text, re.MULTILINE))


def parse_findings(text: str) -> dict:
    """Extract the last JSON object with a `findings` list from the subject's reply."""
    candidates = re.findall(r"\{.*\}", text, re.DOTALL)
    for blob in reversed(candidates):
        for start in [m.start() for m in re.finditer(r"\{", blob)]:
            try:
                value = json.loads(blob[start:])
            except json.JSONDecodeError:
                continue
            if isinstance(value, dict) and isinstance(value.get("findings"), list):
                findings = [f for f in value["findings"] if isinstance(f, dict)]
                return {"parsed": True, "findings": findings}
    return {"parsed": False, "findings": []}


def score_item(item: dict, findings: list[dict], known_rules: set[str]) -> dict:
    cited = [str(f.get("rule_id", "")).strip().strip("`") for f in findings]
    unknown = sorted({c for c in cited if c not in known_rules})
    if item["label"] == "seeded":
        return {"caught": item["expectedRuleId"] in cited, "anyFinding": bool(cited),
                "wrongRuleOnly": bool(cited) and item["expectedRuleId"] not in cited,
                "citedRules": cited, "unknownRules": unknown}
    return {"falseAlarm": bool(cited), "citedRules": cited, "unknownRules": unknown}


def summarize(results: list[dict], samples: int) -> dict:
    per_sample = []
    for s in range(samples):
        rows = [r for r in results if r["sample"] == s]
        seeds = [r for r in rows if r["label"] == "seeded"]
        clean = [r for r in rows if r["label"] == "clean"]
        per_sample.append({
            "sample": s,
            "recall": sum(r["score"]["caught"] for r in seeds), "seeds": len(seeds),
            "falseAlarms": sum(r["score"]["falseAlarm"] for r in clean), "clean": len(clean),
            "unparsed": sum(not r["parsed"] for r in rows),
        })
    go = all(p["recall"] >= GO_MIN_RECALL and p["falseAlarms"] <= GO_MAX_FALSE_ALARMS and p["unparsed"] == 0
             for p in per_sample) and bool(per_sample)
    by_item: dict[str, list] = {}
    for r in results:
        key = "caught" if r["label"] == "seeded" else "falseAlarm"
        by_item.setdefault(r["id"], []).append(r["score"][key])
    differing = sorted(i for i, v in by_item.items() if len(set(v)) > 1)
    return {"perSample": per_sample, "decision": "go" if go else "no-go",
            "threshold": f"every sample: recall >= {GO_MIN_RECALL}/6 with correct rule ID, "
                         f"false alarms <= {GO_MAX_FALSE_ALARMS}/4, 0 unparsed replies",
            "verdictsDifferingBetweenSamples": differing}


def subject_argv(model: str) -> list[str]:
    """Headless subject with read-only tools only; it runs in an empty temporary directory.

    `--strict-mcp-config` without `--mcp-config` loads no MCP server, so no connector
    tool (some of which can send messages) reaches the subject; `--tools` limits the
    built-in tools to Read, Grep and Glob.
    """
    return ["claude", "-p", "--model", model, "--tools", "Read,Grep,Glob",
            "--disallowed-tools", "Bash,PowerShell,Edit,Write,NotebookEdit,WebFetch,WebSearch",
            "--strict-mcp-config", "--no-session-persistence", "--output-format", "json"]


def call_subject(prompt: str, model: str, workdir: Path, timeout: int) -> dict:
    cmd = subject_argv(model)
    started = time.monotonic()
    proc = subprocess.run(cmd, input=prompt, cwd=str(workdir), capture_output=True, text=True,
                          encoding="utf-8", errors="replace", timeout=timeout)
    seconds = round(time.monotonic() - started, 2)
    text, meta = proc.stdout, {}
    try:
        envelope = json.loads(proc.stdout)
        text = str(envelope.get("result", ""))
        meta = {k: envelope.get(k) for k in ("is_error", "num_turns", "duration_ms", "total_cost_usd", "usage")}
    except json.JSONDecodeError:
        pass
    return {"exitCode": proc.returncode, "seconds": seconds, "text": text, "meta": meta,
            "stderr": proc.stderr[-2000:]}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--dataset", type=Path, default=HERE / "dataset.json")
    parser.add_argument("--samples", type=int, default=2)
    parser.add_argument("--model", default="haiku")
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--timeout", type=int, default=300)
    args = parser.parse_args(argv)
    dataset = load_dataset(args.dataset)
    rules_text = (args.dataset.parent / dataset["rulesFile"]).read_text(encoding="utf-8")
    known = rule_ids(rules_text)
    runs = len(dataset["items"]) * args.samples
    if runs > MAX_RUNS:
        raise SystemExit(f"{runs} runs exceed the {MAX_RUNS}-run ceiling")
    results = []
    with tempfile.TemporaryDirectory(prefix="c5-lint-") as empty:
        for sample in range(args.samples):
            for item in dataset["items"]:
                diff = (args.dataset.parent / item["diff"]).read_text(encoding="utf-8")
                reply = call_subject(PROMPT.format(rules=rules_text, diff_id=item["id"], diff=diff),
                                     args.model, Path(empty), args.timeout)
                parsed = parse_findings(reply["text"])
                results.append({"sample": sample, "id": item["id"], "label": item["label"],
                                "expectedRuleId": item["expectedRuleId"], "parsed": parsed["parsed"],
                                "findings": parsed["findings"], "score": score_item(item, parsed["findings"], known),
                                "exitCode": reply["exitCode"], "seconds": reply["seconds"], "meta": reply["meta"],
                                "rawReply": reply["text"][-3000:], "stderr": reply["stderr"]})
                print(f"sample {sample} {item['id']}: {results[-1]['score']}", file=sys.stderr)
    summary = summarize(results, args.samples)
    payload = {"eval": "C5-seeded-defect-lint", "generatedUtc": ec.utc_stamp(), "environment": ec.environment(),
               "model": args.model, "runs": runs, "datasetSha256": ec.sha256_file(args.dataset),
               "rulesSha256": ec.sha256_bytes(rules_text.encode("utf-8")), "subjectArgv": subject_argv(args.model),
               "caveat": "Two samples over 10 diffs is a tiny sample; a go justifies only a larger trial and never "
                         "qualifies a model as the required fresh nonauthor reviewer.",
               "summary": summary, "results": results}
    ec.write_result(args.out, payload)
    print(json.dumps(summary, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
