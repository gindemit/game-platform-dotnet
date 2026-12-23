# SDK evals (slice 1)

One-time, mostly deterministic measurements from the agreed plan in the workspace,
`docs/work/evals-2026-12-08/dotnet-sdk/AGREED-PLAN.md`. They answer questions that
affect the next Pocket Bloom repin. They are **not** Unity, IL2CPP, browser, device,
hosted-service or PostgreSQL runtime evidence, and nothing reruns them on a schedule.

This folder has no `__init__.py` on purpose: CI's
`python -m unittest discover -s scripts -p "test_*.py"` does not descend into it, so
these evals stay out of CI until the owner promotes them.

| ID | Script | Question it informs | Pass rule |
|---|---|---|---|
| C1 | `contract_parity.py` | Which mirrored contract files does CI not hash-check (`validate.py` plus `generate-schema.py --check`), and should quests/storefront be mirrored, before the next repin? | `unmapped_routes` exactly 0; other counters not worse than `baselines/c1-contract-parity.json` |
| C2 | `codec_golden_replay.py` | Did MessagePack 3.1.9 (`086dfd1`) or the codec promotion (`684ed49`) change wire bytes since `b8b60bb`? | 0 byte diffs, or every diff triaged as an intended contract or harness change with its commit |
| C3 | `codec_golden_replay.py` | None; proves the scratch build runs | `schemaCases==73`, `hostileJsonCases==5`, exit 0 |
| C4 | `context_freshness.py` | Can an agent trust `agent/provider.json` and `docs/IMPLEMENTATION_STATUS.md` at HEAD? | ratchet counters not worse than `baselines/c4-context-freshness.json`; `status_lag`/`upm_lag` are report-only |
| C5 | `lint/run_lint.py` (optional) | Is a larger trial of a cheap Haiku pre-review lint worth running? | go if every sample catches >=5/6 seeds with the right rule ID and raises <=1/4 false alarms |

Every script reads committed content at `HEAD` (`git show`/`git ls-tree`) for the
compared column and reports the working tree in a separate column. Results are JSON
files written with exclusive create (never overwritten) and carry both SHAs and
`git status --short`.

## Run

From the SDK root, with `S` an external scratch directory (never inside the repo):

```powershell
python scripts/evals/test_evals.py
python scripts/evals/contract_parity.py   --sdk . --backend ../game-platform-backend --out $S/c1-<ts>.json
python scripts/evals/context_freshness.py --sdk . --workspace ../game-platform-workspace --out $S/c4-<ts>.json
dotnet build tests/acceptance/GamePlatform.CodecHarness -c Release --artifacts-path $S/build-<ts> -p:RestoreLockedMode=true
python scripts/evals/codec_golden_replay.py --sdk . `
  --dll $S/build-<ts>/bin/GamePlatform.CodecHarness/release/GamePlatform.CodecHarness.dll `
  --golden scripts/evals/golden/csharp-corpus-b8b60bb.json --triage scripts/evals/golden/triage-b8b60bb.json `
  --sdk-commit <sdk HEAD> --backend-commit <backend HEAD> --unity-commit <PocketBloomUnity HEAD> `
  --pre-status $S/sdk-status-prebuild-<ts>.txt --out $S/c2-<ts>.json
python scripts/evals/lint/run_lint.py --dataset scripts/evals/lint/dataset.json --samples 2 --out $S/c5-<ts>.json   # optional, 20 Haiku runs
```

Exit codes: 0 pass or baseline recorded, 1 fail, 2 blocked (C2 only), 3 not-passed
(C2 only: at least one diff has no accepted triage). C4 also fails when a ratchet
counter in its baseline could not be measured (for example no `--workspace`).

Rules for C2: run only one .NET writer at a time; `codec_golden_replay.py` stops with
`blocked` when a dotnet/MSBuild/Unity process references the SDK checkout. Never drop
`RestoreLockedMode`, and never run the stale in-repo
`tests/acceptance/GamePlatform.CodecHarness/bin/` output. C2 fails if a tracked
`packages.lock.json` or harness file changes during the run.

C5 sends each diff and `lint/rules.md` to `claude -p --model haiku` with only the
Read, Grep and Glob tools and `--strict-mcp-config` (no MCP connector tools), from an
empty temporary directory. Diffs are never applied. `dataset.json` labels and diff
SHA-256 values are frozen before any run. A go justifies only a larger trial; it never
qualifies a model as the required fresh nonauthor reviewer.

## Data

- `route-families.json`: route literal to contract family map, ignored fragments and
  expected differences, each with a reason, plus the pinned route extraction rule.
- `golden/csharp-corpus-b8b60bb.json`: byte copy of the committed blob of
  `docs/implementation/evidence/P2/csharp-corpus.json` (commit `73435cc`, corpus
  produced at SDK `b8b60bb`), SHA-256
  `b878887bdc4d27daecafba9d69b3a70358d7827dab417fd31d9fe45b18f58c9a`. The evidence
  file itself is never edited.
- `golden/triage-b8b60bb.json`: author triage for the known diffs; each entry
  applies only while its `requires` evidence flag holds. Needs nonauthor review.
- `baselines/*.json`: first HEAD-column measurement (2026-12-08). Update only with a
  reviewed improvement.
- `lint/`: C5 rules, 10 labelled text-only diffs (6 seeded, 4 clean) and the runner.

## Promotion

To promote an eval, an SDK writer adds a call to `scripts/validate.py` or a CI step,
adds `__init__.py` (or moves the self-tests) so discovery picks them up, and records
the owner decision. C1/C4 as CI gates and contract mirroring are owner decisions, not
part of slice 1.
