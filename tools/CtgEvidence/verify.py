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


def verify(directory, newline):
    trace = json.loads((directory / "trace.json").read_bytes())
    meta = trace["Metadata"]
    check(meta["evidence.id"] == directory.name, "evidence id")
    for role, name in (("rom", "rom.bin"), ("state", "state.json"),
                       ("action", "action.json"), ("replay", "replay.json")):
        check(meta["evidence." + role] == directory.name + "/" + name, role + " locator")
    council = trace["Steps"][0]["CouncilEvaluation"]
    check(len(trace["Steps"]) == 1 and council["Succeeded"], "incomplete council")
    expected = {}
    for field, name, key in (("StateHash", "state.json", "facts.sha256"),
                             ("ActionHash", "action.json", "proposal.sha256")):
        expected[field] = digest((directory / name).read_bytes())
        check(expected[field] == council["Metadata"][key], key)
    data = (directory / "rom.bin").read_bytes()
    header = b"AIKernel.CTG.CouncilROM.v1\n"
    check(data.startswith(header), "ROM format")
    pos = len(header)
    refs = council["CanonReferences"]
    for role in ("Logos", "Ethos", "Pathos"):
        length, = struct.unpack_from("<I", data, pos)
        pos += 4
        content = data[pos:pos + length]
        check(len(content) == length and any(r["CanonId"].endswith(".Council." + role)
              and r["ContentHash"].lower() == digest(content) for r in refs), role + " original")
        pos += length
    check(pos == len(data), "ROM length")
    expected["RomHash"] = digest(data)
    entries = json.loads((directory / "replay.json").read_bytes())
    check(len(entries) == 1, "expected one decision entry")
    lines = ["aikernel.result-step.replay-log.v1", str(len(entries))]
    for entry in entries:
        delta = entry["SemanticDelta"]
        values = delta["Metadata"]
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
