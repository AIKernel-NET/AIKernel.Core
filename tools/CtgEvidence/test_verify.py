"""Exercise verify.py against copies of a known-good CLI archive without modifying it."""
import argparse
import copy
import json
from pathlib import Path
import shutil
import tempfile
import unittest

from verify import verify


def cases(trace):
    step = ("Steps", 0)
    council = step + ("CouncilEvaluation",)
    gate = step + ("DecisionGate",)
    decision = council + ("Decision",)
    votes = decision + ("Votes",)
    one_vote = trace["Steps"][0]["CouncilEvaluation"]["Decision"]["Votes"]
    flip_kind = lambda n: 2 if n == 1 else 1

    yield "final accepted", ("Accepted",), lambda b: not b
    yield "trajectory kind", ("DecisionKind",), flip_kind
    yield "gate kind", gate + ("DecisionKind",), flip_kind
    yield "gate accepted", gate + ("Accepted",), lambda b: not b
    yield "gate incomplete", gate + ("Succeeded",), lambda _: False
    yield "gate display", gate + ("Metadata", "decision_kind"), lambda s: s + "-changed"
    yield "gate approve count", gate + ("Metadata", "approve_count"), lambda n: str(int(n) + 1)
    yield "council decision", decision + ("DecisionKind",), lambda _: 1
    for i, vote in enumerate(one_vote):
        yield "changed vote " + str(vote["CouncilKind"]), votes + (i, "VoteValue"), flip_kind
    yield "missing vote", votes, lambda rows: rows[:-1]
    yield "duplicate role", votes, lambda rows: [rows[0], rows[0], rows[2]]
    logos = next(i for i, vote in enumerate(one_vote) if vote["CouncilKind"] == 1)
    other = next(vote for vote in one_vote if vote["CouncilKind"] != 1)
    refs = votes + (logos, "CanonReferences")
    yield "missing Logos reference", refs, lambda _: []
    yield "foreign role reference", refs, lambda _: other["CanonReferences"]
    yield "vote ROM digest", refs + (0, "ContentHash"), lambda _: "0" * 64
    yield "vote ROM ID", refs + (0, "CanonId"), lambda _: "Other.Council.Logos"
    yield "aggregate ROM ID", council + ("CanonReferences", 0, "CanonId"), lambda s: "Other." + s
    for key in ("model.sha256", "prompt.contract", "evidence.requirements.sha256"):
        yield key, council + ("Metadata", key), lambda s: s + "-changed"


def suite(source, newline):
    trace = json.loads((source / "trace.json").read_bytes())
    expected = {k: trace[k] for k in ("RomHash", "StateHash", "ActionHash", "ReplayLogHash")}
    assertions = unittest.TestCase()

    def unchanged():
        assertions.assertEqual(verify(source, newline), expected)

    def changed(path, transform):
        altered = copy.deepcopy(trace)
        parent = altered
        for key in path[:-1]:
            parent = parent[key]
        key = path[-1]
        parent[key] = transform(parent[key])
        with tempfile.TemporaryDirectory() as tmp:
            archive = Path(tmp) / source.name
            shutil.copytree(source, archive)
            (archive / "trace.json").write_text(json.dumps(altered), encoding="utf-8")
            with assertions.assertRaises(ValueError):
                verify(archive, newline)

    tests = unittest.TestSuite([unittest.FunctionTestCase(unchanged, description="unmodified four hashes")])
    for name, path, transform in cases(trace):
        tests.addTest(unittest.FunctionTestCase(lambda p=path, f=transform: changed(p, f), description=name))
    return tests


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--producer", choices=["windows", "unix"], required=True)
    args = parser.parse_args()
    tests = suite(args.archive, "\r\n" if args.producer == "windows" else "\n")
    raise SystemExit(not unittest.TextTestRunner(verbosity=2).run(tests).wasSuccessful())
