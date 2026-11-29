"""Recompute a v1 Bonsai trace from its archived originals (Python 3.9+)."""
from pathlib import Path
import argparse
import hashlib
import json
import struct


def check(condition, message):
    if not condition:
        raise ValueError(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


# Numeric fields use the v1 .NET DTO enums; replay metadata uses their names.
COUNCILS = {1: "Logos", 2: "Ethos", 3: "Pathos"}
VOTE_NAMES = {0: "Unknown", 1: "Approve", 2: "Abstain", 3: "Reject"}


def council_votes(council):
    votes = {}
    for vote in council["Decision"]["Votes"]:
        kind = vote["CouncilKind"]
        check(type(kind) is int and kind in COUNCILS, "unknown council")
        role = COUNCILS[kind]
        check(role not in votes, "duplicate " + role + " vote")
        value = vote["VoteValue"]
        check(type(value) is int and value in VOTE_NAMES, role + " vote value")
        votes[role] = vote
    check(set(votes) == set(COUNCILS.values()), "incomplete council votes")
    return votes


def canon_identity(reference):
    return reference["CanonId"], reference["ContentHash"].lower()


def verify_rom(data, votes, council, step, trace):
    header = b"AIKernel.CTG.CouncilROM.v1\n"
    check(data.startswith(header), "ROM format")
    pos = len(header)
    originals = set()
    for role in COUNCILS.values():
        check(pos + 4 <= len(data), role + " ROM length")
        length, = struct.unpack_from("<I", data, pos)
        pos += 4
        content = data[pos:pos + length]
        check(len(content) == length, role + " ROM content")
        pos += length
        # Match BonsaiCouncilRule.FromUtf8's one exact ID header.
        headers = [line.rstrip("\r") for line in content.decode("utf-8").split("\n")
                   if line.startswith("ID:")]
        refs = votes[role]["CanonReferences"]
        check(len(refs) == 1, role + " vote ROM reference")
        canon_id, canon_hash = canon_identity(refs[0])
        check(headers == ["ID: " + canon_id] and canon_id.endswith(".Council." + role)
              and canon_hash == digest(content), role + " original")
        originals.add((canon_id, canon_hash))
    check(pos == len(data), "ROM length")
    for owner in (council, step["DecisionGate"], trace):
        refs = owner["CanonReferences"]
        check(len(refs) == len(originals) and {canon_identity(r) for r in refs} == originals,
              "aggregate ROM references")
    # The step merges the council and gate lists and can repeat the same reference.
    check({canon_identity(r) for r in step["CanonReferences"]} == originals, "step ROM references")


def verify_decision(trace, step, council, votes, values):
    names = {role: VOTE_NAMES[vote["VoteValue"]] for role, vote in votes.items()}
    gate = step["DecisionGate"]
    for role, name in names.items():
        check(values[role] == name and gate["Metadata"][role.lower() + "_vote"] == name,
              role + " replay/gate vote")
    for replay_key, council_key in (("model.sha256", "model.sha256"),
                                    ("prompt.contract", "prompt.contract"),
                                    ("requirements.sha256", "evidence.requirements.sha256")):
        check(values[replay_key] == council["Metadata"][council_key], "replay " + replay_key)

    # CtgDecisionGateEvaluator: Ethos veto, unknown vote, then two approvals.
    approvals = sum(name == "Approve" for name in names.values())
    allow = names["Ethos"] != "Reject" and "Unknown" not in names.values() and approvals >= 2
    decision = "Allow" if allow else "Deny"
    check(values["decision"] == decision and gate["Metadata"]["decision_kind"] == decision
          and gate["Metadata"]["approve_count"] == str(approvals), "replay decision")
    # GateDecisionKind Allow/Deny and TrajectoryGateDecisionKind Continue/Halt serialize to 1/2.
    expected_kind = 1 if allow else 2
    check(gate["Succeeded"] is True and gate["Accepted"] is allow
          and type(gate["DecisionKind"]) is int and gate["DecisionKind"] == expected_kind, "step gate")
    check(trace["Accepted"] is allow and type(trace["DecisionKind"]) is int
          and trace["DecisionKind"] == expected_kind, "trajectory decision")


def verify(directory, newline):
    trace = json.loads((directory / "trace.json").read_bytes())
    meta = trace["Metadata"]
    check(meta["evidence.id"] == directory.name, "evidence id")
    for role, name in (("rom", "rom.bin"), ("state", "state.json"),
                       ("action", "action.json"), ("replay", "replay.json")):
        check(meta["evidence." + role] == directory.name + "/" + name, role + " locator")
    check(meta["evidence.format"] == "bonsai-ctg-evidence-v1", "evidence format")
    check(len(trace["Steps"]) == 1, "expected one decision step")
    decision_step = trace["Steps"][0]
    council = decision_step["CouncilEvaluation"]
    check(council["Succeeded"] is True, "incomplete council")
    # Bonsai v1 records its three votes here; the gate emits the actual verdict.
    kind = council["Decision"]["DecisionKind"]
    check(type(kind) is int and kind == 0, "unexpected council decision kind")
    votes = council_votes(council)
    expected = {}
    for field, name, key in (("StateHash", "state.json", "facts.sha256"),
                             ("ActionHash", "action.json", "proposal.sha256")):
        expected[field] = digest((directory / name).read_bytes())
        check(expected[field] == council["Metadata"][key], key)
    data = (directory / "rom.bin").read_bytes()
    verify_rom(data, votes, council, decision_step, trace)
    expected["RomHash"] = digest(data)
    entries = json.loads((directory / "replay.json").read_bytes())
    check(len(entries) == 1, "expected one decision entry")
    lines = ["aikernel.result-step.replay-log.v1", str(len(entries))]
    for entry in entries:
        delta = entry["SemanticDelta"]
        check(entry["IsSuccess"] is True and entry["ErrorCode"] is None
              and delta["Label"] == "ctg.bonsai.decision"
              and delta["Kind"] == "decision", "unexpected decision entry")
        values = delta["Metadata"]
        verify_decision(trace, decision_step, council, votes, values)
        for key, field in (("rom.sha256", "RomHash"), ("state.sha256", "StateHash"),
                           ("action.sha256", "ActionHash")):
            check(values[key] == expected[field], "replay " + key)
        check(delta["OriginStep"] is None and delta["SemanticSlot"] is None, "unexpected delta")
        tail = ["success" if entry["IsSuccess"] else "failure", entry["ErrorCode"] or "",
                delta["Label"], delta["Kind"] or "", "", ""]
        tail.extend(k + "=" + v for k, v in sorted(values.items()))
        tail.append(str(len(values)))
        parent = entry["ParentStepId"] or ""
        step = digest((newline.join(["aikernel.result-step.v1", parent, *tail]) + newline).encode())
        check(entry["StepId"] == "step:sha256:" + step, "replay step id")
        lines.extend([entry["StepId"], parent, *tail])
    expected["ReplayLogHash"] = digest((newline.join(lines) + newline).encode())
    for field, value in expected.items():
        check(value == trace[field], field + " mismatch")
    check(meta["evidence.replay.identity"] == "replay:sha256:" + expected["ReplayLogHash"], "replay identity")
    return expected


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("archive", type=Path)
    parser.add_argument("--producer", choices=["windows", "unix"], required=True)
    args = parser.parse_args()
    print(json.dumps(verify(args.archive, "\r\n" if args.producer == "windows" else "\n"), indent=2))
