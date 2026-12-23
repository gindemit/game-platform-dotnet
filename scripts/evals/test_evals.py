#!/usr/bin/env python3
"""Offline self-tests for the slice-1 evals (synthetic inputs only; no git, dotnet or LLM).

Run: python scripts/evals/test_evals.py
This directory has no __init__.py, so CI's `unittest discover -s scripts` does not
collect these tests until the owner promotes the evals.
"""
from __future__ import annotations

import hashlib
import json
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE / "lint"))

import codec_golden_replay as c2  # noqa: E402
import context_freshness as c4  # noqa: E402
import contract_parity as c1  # noqa: E402
import eval_common as ec  # noqa: E402
import run_lint as c5  # noqa: E402

TABLE = json.loads((HERE / "route-families.json").read_text(encoding="utf-8"))


def snap(files: dict[str, bytes], names: list[str], **extra) -> bytes:
    body = {"schemaVersion": 1, "algorithm": "sha256", "contractVersion": "x",
            "files": {n: hashlib.sha256(files[n]).hexdigest() for n in names}}
    body.update(extra)
    return json.dumps(body).encode()


class ExtractionTests(unittest.TestCase):
    def test_whole_slash_literals_only(self):
        source = r'''
            // var ignored = "/comment";
            /* "/block" */
            var a = "/sync/push";
            var b = $"/interp/{x}";
            var c = @"/verbatim";
            var d = "v1/apps/";
            var e = '/';
            var f = "/esc\"aped";
            var g = """/raw""";
            var h = "/";
        '''
        self.assertEqual(c1.extract_slash_literals(source), ["/sync/push", '/esc"aped', "/"])

    def test_enforced_snapshot_names(self):
        source = 'root / "contracts" / "snapshot.json"\nPath("contracts/friends/snapshot.json")'
        self.assertEqual(c1.enforced_snapshot_names(source), ["friends/snapshot.json", "snapshot.json"])


    def test_schema_check_files_need_the_ci_step(self):
        generator = ("paths = [*sorted((root/'contracts/v1/schemas').glob('*.json')),\n"
                     "         root/'contracts/g3/receipt.schema.json']\nfor path in paths:\n")
        files = ["v1/schemas/a.json", "v1/schemas/deep/b.json", "g3/receipt.schema.json", "teams/fixtures.json"]
        ci = "      - run: python src/X/generate-schema.py --check\n"
        self.assertEqual(c1.schema_check_files(generator, ci, files),
                         ["g3/receipt.schema.json", "v1/schemas/a.json"])
        self.assertEqual(c1.schema_check_files(generator, "      # generate-schema.py --check\n", files), [])
        with self.assertRaises(ValueError):
            c1.schema_check_files("nothing", ci, files)


class ParityTests(unittest.TestCase):
    def test_schema_checked_pins_count_as_enforced_but_unpinned_files_do_not(self):
        sdk, backend, routes = self.build()
        base = c1.compute(sdk, backend, routes, ["snapshot.json"], TABLE)["counters"]
        more = c1.compute(sdk, backend, routes, ["snapshot.json"], TABLE,
                          ["v1/schemas/push.schema.json", "v1/schemas/teams.schema.json", "teams/fixtures.json"])
        self.assertEqual(more["counters"]["enforced_pin_coverage_numerator"],
                         base["enforced_pin_coverage_numerator"] + 1)

    def build(self):
        sdk = {"README.md": b"sdk", "v1/schemas/push.schema.json": b"push", "teams/fixtures.json": b"t",
               "v1/schemas/teams.schema.json": b"ts"}
        sdk["snapshot.json"] = snap(sdk, ["v1/schemas/push.schema.json"])
        sdk["teams/snapshot.json"] = json.dumps({"version": 1, "files": {
            "v1/schemas/teams.schema.json": hashlib.sha256(b"ts").hexdigest()}}).encode()
        backend = dict(sdk)
        backend["README.md"] = b"backend"
        backend["teams/snapshot.json"] = b"{}"
        backend["storefront/schema.json"] = b"s"
        routes = [{"file": "A.cs", "literal": "/sync/push"}, {"file": "A.cs", "literal": "/"},
                  {"file": "B.cs", "literal": "/store/offers"}, {"file": "C.cs", "literal": "/teams/"}]
        return sdk, backend, routes

    def test_counters_and_allowlist(self):
        sdk, backend, routes = self.build()
        result = c1.compute(sdk, backend, routes, ["snapshot.json"], TABLE)
        counters = result["counters"]
        self.assertEqual(result["enforced_pin_coverage"], "1/3")
        self.assertEqual(counters["consumed_mismatch"], 1)  # README allowlisted; teams snapshot is not
        self.assertEqual(result["details"]["consumedMismatchFiles"], ["teams/snapshot.json"])
        self.assertEqual(counters["unmapped_routes"], 0)  # "/" is an ignored fragment
        self.assertEqual([u["family"] for u in result["details"]["unmirroredFamilies"]], ["storefront"])
        kinds = sorted(v["kind"] for v in result["details"]["pinShapeViolations"])
        self.assertEqual(kinds, ["snapshot-shape", "unpinned-file"])

    def test_unmapped_route_is_counted(self):
        sdk, backend, routes = self.build()
        routes.append({"file": "D.cs", "literal": "/brand/new"})
        result = c1.compute(sdk, backend, routes, ["snapshot.json"], TABLE)
        self.assertEqual(result["details"]["unmappedRoutes"], ["/brand/new"])


class RatchetTests(unittest.TestCase):
    def test_baseline_ratchet(self):
        base = {"a": 2, "cov": 10}
        self.assertEqual(ec.compare_to_baseline({"a": 2, "cov": 10}, None)["verdict"], "baseline-recorded")
        self.assertEqual(ec.compare_to_baseline({"a": 1, "cov": 11}, base, higher_is_better=("cov",))["verdict"], "pass")
        self.assertEqual(ec.compare_to_baseline({"a": 3, "cov": 10}, base, higher_is_better=("cov",))["verdict"], "fail")
        self.assertEqual(ec.compare_to_baseline({"a": 2, "cov": 9}, base, higher_is_better=("cov",))["verdict"], "fail")
        self.assertEqual(ec.compare_to_baseline({"z": 1}, {"z": 5}, exact_zero=("z",))["verdict"], "fail")


class CodecCompareTests(unittest.TestCase):
    def test_first_offset(self):
        self.assertEqual(c2.first_diff_offset("0102", "0103"), 1)
        self.assertEqual(c2.first_diff_offset("0102", "010203"), 2)

    def test_compare_and_id_delta(self):
        golden = {"cases": [{"id": "a", "schema": "s", "hex": "81a1"}, {"id": "b", "schema": "s", "hex": "c0"}],
                  "fingerprints": [{"id": "f", "sha256": "AA"}]}
        produced = {"cases": [{"id": "a", "schema": "s", "hex": "81A1"}, {"id": "c", "schema": "s", "hex": "c0"}],
                    "fingerprints": [{"id": "f", "sha256": "ab"}]}
        result = c2.compare(golden, produced)
        self.assertEqual(result["byteDiffs"], [])  # hex comparison is case-insensitive
        self.assertEqual(result["idSetDelta"], {"missingFromProduced": ["b"], "newInProduced": ["c"]})
        self.assertEqual(result["fingerprintDiffs"], ["f"])

    def test_opaque_token_equivalence(self):
        token = b"\x01\x02\x03\x04\x05"
        text = "AQIDBAU"  # base64url without padding
        golden = "81a174" + "a7" + text.encode().hex()
        produced = "81a174" + "c405" + token.hex()
        self.assertTrue(c2.opaque_token_only(golden, produced)["opaqueTokenOnly"])
        other = "81a174" + "c405" + b"\x09\x02\x03\x04\x05".hex()
        self.assertFalse(c2.opaque_token_only(golden, other)["opaqueTokenOnly"])

    def test_triage_requires_evidence_and_commit(self):
        comparison = {"byteDiffs": [{"id": "x", "opaqueTokenOnly": False}, {"id": "y", "opaqueTokenOnly": True}],
                      "idSetDelta": {"missingFromProduced": [], "newInProduced": []},
                      "fingerprintDiffs": [], "fingerprintIdSetDelta": {"missingFromProduced": [], "newInProduced": []}}
        reviewed = {"x": {"class": "intended contract change", "commit": "6d761df", "requires": "opaqueTokenOnly"},
                    "y": {"class": "intended contract change", "commit": "6d761df", "requires": "opaqueTokenOnly"}}
        classes = {t["id"]: t["class"] for t in c2.triage(comparison, reviewed)}
        self.assertEqual(classes, {"x": "unresolved", "y": "intended contract change"})
        no_commit = {"y": {"class": "harness change"}}
        self.assertEqual(c2.triage(comparison, no_commit)[1]["class"], "unresolved")

    def test_verdict(self):
        ok = {"ok": True}
        self.assertEqual(c2.verdict(ok, [], []), "pass")
        self.assertEqual(c2.verdict(ok, [{"class": "unresolved"}], []), "not-passed")
        self.assertEqual(c2.verdict(ok, [{"class": "regression"}], []), "fail")
        self.assertEqual(c2.verdict(ok, [], ["lock changed"]), "fail")
        self.assertEqual(c2.verdict({"ok": False}, [], []), "fail")

    def test_parse_last_json(self):
        self.assertEqual(c2.parse_last_json('noise\n{"a": 1}\n{"schemaCases": 73}\n'), {"schemaCases": 73})


class FreshnessTests(unittest.TestCase):
    STATUS = "# Status\n\n## Head 2026\n\nLatest inspected source `32a34d6`; 98 Python / 1,391 .NET.\n\n## Old\n\n75 / 998\n"

    def test_head_section_and_numbers(self):
        head = c4.head_section(self.STATUS)
        self.assertNotIn("998", head)
        self.assertEqual(c4.numbers(head) & {"98", "1391", "2026"}, {"98", "1391", "2026"})

    def test_summary_mismatch_and_stale_env(self):
        provider = {"sections": [{"id": "ok", "kind": "status", "summary": "98 Python and 1,391 .NET at 32a34d6"},
                                 {"id": "stale", "kind": "status", "summary": "75 Python/998 .NET"},
                                 {"id": "req", "kind": "requirement", "summary": "12345"}],
                    "checks": [{"id": "a", "environment": "dotnet; disposable checkout"},
                               {"id": "b", "environment": "dotnet; canonical checkout"}]}
        mismatch = c4.summary_mismatches(provider, self.STATUS)
        self.assertEqual([m["section"] for m in mismatch], ["stale"])
        self.assertEqual(mismatch[0]["missingNumbers"], ["75", "998"])
        self.assertEqual([s["check"] for s in c4.stale_env(provider)], ["a"])

    def test_unmeasured_baseline_counter_is_reported(self):
        names = ("summary_mismatch", "stale_env", "incomplete_packets")
        baseline = {"summary_mismatch": 1, "stale_env": 4, "incomplete_packets": 4}
        self.assertEqual(c4.unmeasured_counters({"summary_mismatch": 0, "stale_env": 0, "incomplete_packets": None},
                                                baseline, names), ["incomplete_packets"])
        self.assertEqual(c4.unmeasured_counters({"summary_mismatch": 0, "stale_env": 0, "incomplete_packets": 4},
                                                baseline, names), [])
        self.assertEqual(c4.unmeasured_counters({"incomplete_packets": None}, None, names), [])


class LintScoringTests(unittest.TestCase):
    def test_parse_findings(self):
        reply = 'Here you go:\n```json\n{"findings": [{"rule_id": "NO-JSON-FALLBACK", "summary": "x"}]}\n```'
        parsed = c5.parse_findings(reply)
        self.assertTrue(parsed["parsed"])
        self.assertEqual(parsed["findings"][0]["rule_id"], "NO-JSON-FALLBACK")
        self.assertFalse(c5.parse_findings("no json here")["parsed"])
        self.assertEqual(c5.parse_findings('{"findings": []}'), {"parsed": True, "findings": []})

    def test_score_and_summary(self):
        known = c5.rule_ids((HERE / "lint" / "rules.md").read_text(encoding="utf-8"))
        self.assertEqual(len(known), 10)
        seed = {"label": "seeded", "expectedRuleId": "RETRY-IDENTITY"}
        clean = {"label": "clean", "expectedRuleId": None}
        self.assertTrue(c5.score_item(seed, [{"rule_id": "RETRY-IDENTITY"}], known)["caught"])
        wrong = c5.score_item(seed, [{"rule_id": "UUIDV7-IDS"}], known)
        self.assertFalse(wrong["caught"])
        self.assertTrue(wrong["wrongRuleOnly"])
        self.assertTrue(c5.score_item(clean, [{"rule_id": "X"}], known)["falseAlarm"])
        rows = [{"sample": 0, "id": f"s{i}", "label": "seeded", "parsed": True, "score": {"caught": i < 5}}
                for i in range(6)]
        rows += [{"sample": 0, "id": f"c{i}", "label": "clean", "parsed": True, "score": {"falseAlarm": i == 0}}
                 for i in range(4)]
        self.assertEqual(c5.summarize(rows, 1)["decision"], "go")
        rows[-1]["score"]["falseAlarm"] = True
        self.assertEqual(c5.summarize(rows, 1)["decision"], "no-go")

    def test_dataset_labels_match_diffs(self):
        dataset = c5.load_dataset(HERE / "lint" / "dataset.json")
        labels = [i["label"] for i in dataset["items"]]
        self.assertEqual((labels.count("seeded"), labels.count("clean")), (6, 4))
        known = c5.rule_ids((HERE / "lint" / "rules.md").read_text(encoding="utf-8"))
        self.assertTrue(all(i["expectedRuleId"] in known for i in dataset["items"] if i["label"] == "seeded"))

    def test_subject_is_read_only(self):
        argv = c5.subject_argv("haiku")
        self.assertEqual(argv[argv.index("--tools") + 1], "Read,Grep,Glob")
        self.assertIn("--strict-mcp-config", argv)
        self.assertNotIn("--mcp-config", argv)
        self.assertNotIn("--dangerously-skip-permissions", argv)


class GoldenCopyTests(unittest.TestCase):
    def test_golden_is_the_b8b60bb_corpus(self):
        golden = json.loads((HERE / "golden" / "csharp-corpus-b8b60bb.json").read_text(encoding="utf-8"))
        self.assertEqual((len(golden["cases"]), len(golden["fingerprints"])), (34, 24))


if __name__ == "__main__":
    unittest.main(verbosity=2)
