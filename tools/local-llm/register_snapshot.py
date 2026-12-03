"""Import an original Hugging Face SafeTensors snapshot into a new portable paged-model profile."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
from snapshot_matrices import bind_inputs, definitions, validate
from snapshot_rules import RULE_VERSION, allocation, infer_definition, snapshot_directory, source_file

CONVERTER_REVISION = "f727eab9afb29fbf6a8a0f1aed30c369a1949bbc"


# The storage width in a SafeTensors shard is independent of the converted GGUF encoding.
DTYPE_BITS = {
    "BOOL": 8, "U8": 8, "I8": 8, "U16": 16, "I16": 16, "U32": 32, "I32": 32,
    "U64": 64, "I64": 64, "F16": 16, "BF16": 16, "F32": 32, "F64": 64,
    "F8_E4M3": 8, "F8_E5M2": 8, "F8_E8M0": 8, "F4": 4, "F6_E2M3": 6, "F6_E3M2": 6,
}


def unique(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key {key!r}. Restore the original snapshot.")
        result[key] = value
    return result


def digest(path):
    with source_file(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def read_snapshot(root):
    config = json.loads(source_file(root / "config.json").read_bytes(), object_pairs_hook=unique)
    if not (root / "tokenizer.json").is_file():
        raise ValueError("Missing tokenizer.json. Download the tokenizer from the same revision.")
    shards = sorted(root.glob("*.safetensors"))
    if not shards:
        raise ValueError("No SafeTensors weights. Download the original checkpoint shards.")
    index = root / "model.safetensors.index.json"
    if len(shards) > 1 and not index.is_file():
        raise ValueError("Multiple shards require model.safetensors.index.json. Restore the upstream index.")
    observed = {}
    inventory = {}
    for shard in shards:
        with source_file(shard).open("rb") as stream:
            size, = struct.unpack("<Q", stream.read(8))
            if size > 100_000_000 or size + 8 > shard.stat().st_size:
                raise ValueError(f"Invalid SafeTensors header in {shard.name}. Re-download this shard.")
            header = json.loads(stream.read(size), object_pairs_hook=unique)
            end = 0
            for name, tensor in sorted(((k, v) for k, v in header.items() if k != "__metadata__"),
                                       key=lambda pair: pair[1]["data_offsets"]):
                start, stop = tensor["data_offsets"]
                if type(start) is not int or type(stop) is not int or name in observed or start != end or stop < start:
                    raise ValueError(f"Inconsistent tensor offsets or duplicate {name}. Restore the original shard set.")
                observed[name] = shard.name
                shape, dtype = tensor["shape"], tensor["dtype"]
                if not isinstance(shape, list) or any(type(n) is not int or n < 0 for n in shape) or not isinstance(dtype, str):
                    raise ValueError(f"Invalid shape or dtype for '{name}'. Restore the original tensor header.")
                bits = DTYPE_BITS.get(dtype)
                if bits is None or math.prod(shape) * bits != (stop - start) * 8:
                    raise ValueError(f"Payload length does not match shape and dtype for '{name}'. Restore the original tensor header.")
                inventory[name] = {"shape": shape, "dtype": dtype,
                                   "location": {"shard": shard.name, "byteOffset": size + 8 + start,
                                                "byteLength": stop - start}}
                end = stop
            if not header or end != shard.stat().st_size - size - 8:
                raise ValueError(f"Wrong payload length in {shard.name}. Re-download this shard.")
    if not inventory:
        raise ValueError("Snapshot has no tensor definitions. Supply the original model weights.")
    if index.exists() and json.loads(source_file(index).read_bytes(), object_pairs_hook=unique)["weight_map"] != observed:
        raise ValueError("Shard index and actual tensors differ. Restore all files from one revision.")
    # Only these local data files are made visible to the converter.
    extras = ("config.json", "generation_config.json", "tokenizer.json", "tokenizer_config.json",
              "special_tokens_map.json", "tokenizer.model", "vocab.json", "merges.txt", "added_tokens.json",
              "chat_template.jinja", "preprocessor_config.json", "processor_config.json", index.name)
    files = shards + [root / name for name in extras if (root / name).is_file()]
    for file in files:
        if not source_file(file).is_file():
            raise ValueError(f"Missing source asset {file.name}. Restore the complete snapshot.")
    return config["model_type"], files, inventory


def register(args):
    root = snapshot_directory(args.snapshot)
    requested = args.snapshot.resolve(strict=True)
    target = (args.output or requested.with_name(requested.name + (".profile-draft.json" if args.draft else ".aikernel"))).resolve()
    architecture, files, inventory = read_snapshot(root)
    configuration = json.loads(source_file(root / "config.json").read_bytes(), object_pairs_hook=unique)
    report = None
    plan = None
    if args.definition:
        definition = json.loads(args.definition.read_bytes(), object_pairs_hook=unique)
    elif args.describe:
        definition = definitions(architecture, inventory)
    else:
        definition, report = infer_definition(architecture, configuration, inventory)
        if not args.draft and any(report.values()):
            raise ValueError("Profile gate rejected this snapshot: " + json.dumps(report, ensure_ascii=False) +
                             ". Restore the supported upstream model, or use --draft to inspect every issue.")
    if args.draft:
        if args.definition or args.describe or target.is_relative_to(root):
            raise ValueError("Choose a new draft file outside the source snapshot and omit --definition/--describe.")
        source = {f.name: digest(f) for f in files}
        draft = dict(status="draft", sourceDirectory=str(root), ruleVersion=RULE_VERSION,
                     assets=source, matrices=definition["tensors"], architecture=architecture,
                     weightLocations={name: tensor["location"] for name, tensor in inventory.items()},
                     intendedUse=None, validationConditions=None, diagnostics=report)
        if not any(report.values()):
            try:
                draft["allocation"] = allocation(configuration, inventory, args.context, args.ram_bytes, args.vram_bytes)
            except (OSError, ValueError) as error:
                draft["allocationIssue"] = str(error)
        with target.open("x", encoding="utf8") as stream:
            json.dump(draft, stream, ensure_ascii=False, indent=2, sort_keys=True)
            stream.write("\n")
        print(f"Draft {target}")
        return
    aliases = validate(definition, architecture, inventory)
    if target.is_relative_to(root):
        raise ValueError("Choose an output path outside the source snapshot.")
    if args.describe:
        with target.open("x", encoding="utf8") as file:
            json.dump(definition, file, ensure_ascii=False, indent=2)
            file.write("\n")
        return
    if report is not None:
        plan = allocation(configuration, inventory, args.context, args.ram_bytes, args.vram_bytes)
        print(json.dumps(plan, ensure_ascii=False, indent=2), flush=True)
    elif not args.model_id or not args.revision:
        raise ValueError("Manual definitions require --model-id and --revision.")
    if not args.converter:
        raise ValueError("Set AIKERNEL_LLAMA_CPP to the installed pinned llama.cpp directory. Use --draft to inspect without converting.")
    if target.exists() or target.is_relative_to(root):
        raise ValueError("Choose a new output directory outside the source snapshot.")
    converter = args.converter.resolve(strict=True)
    revision = subprocess.check_output(["git", "-C", str(converter), "rev-parse", "HEAD"], text=True).strip()
    dirty = subprocess.check_output(["git", "-C", str(converter), "status", "--porcelain", "--untracked-files=normal"], text=True)
    if revision != CONVERTER_REVISION or dirty.strip():
        raise ValueError(f"Use a clean llama.cpp checkout at {CONVERTER_REVISION}.")
    cache_name = root.parent.parent.name if root.parent.name == "snapshots" else ""
    cache_model = cache_name.removeprefix("models--").replace("--", "/") if cache_name.startswith("models--") else None
    model_id = args.model_id or cache_model or configuration.get("_name_or_path") or requested.name
    if not isinstance(model_id, str) or not model_id.strip() or (args.revision is not None and not args.revision.strip()):
        raise ValueError("Supply a valid upstream model ID and immutable revision.")
    if plan is not None:
        output_volume = next(parent for parent in target.parents if parent.is_dir())
        input_volume = (args.staging_directory or output_volume).resolve(strict=True)
        needed_for_copy = sum(physical.stat().st_size for physical in map(source_file, files)
                              if physical.stat().st_dev != input_volume.stat().st_dev)
        required = 2 * (plan["estimatedCheckpointBytes"] + (64 << 20))
        if input_volume.stat().st_dev == output_volume.stat().st_dev:
            required += needed_for_copy
        elif needed_for_copy > shutil.disk_usage(input_volume).free:
            raise OSError(f"Staging needs {needed_for_copy} bytes; {shutil.disk_usage(input_volume).free} bytes are available. "
                          "Choose an existing staging directory with sufficient space.")
        available = shutil.disk_usage(output_volume).free
        if required > available:
            raise OSError(f"Conversion needs {required} bytes of temporary and output space; {available} bytes are available. "
                          "Choose an output on a volume with sufficient free space.")
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as work, tempfile.TemporaryDirectory(
            dir=args.staging_directory or target.parent) as input_work:
        stage = Path(work)
        inputs = Path(input_work) / "snapshot"
        inputs.mkdir()
        receipts = {}
        for source in files:
            copy = inputs / source.name
            physical = source_file(source)
            try:
                os.link(physical, copy)
            except OSError:
                if physical.stat().st_size > shutil.disk_usage(inputs).free:
                    raise OSError(f"Insufficient staging space for {source.name}. Choose --staging-directory on the source volume.")
                shutil.copyfile(physical, copy)
            receipts[source.name] = digest(copy)
        # Bind the definition to the staged headers whose source digests are recorded.
        staged_arch, _, staged_inventory = read_snapshot(inputs)
        if staged_arch != architecture or staged_inventory != inventory:
            raise ValueError("Staged matrix definitions or weight locations changed. Restore one complete snapshot and retry.")
        bind_inputs(inputs, aliases)
        output = stage / "registered"
        output.mkdir()
        checkpoint = output / "weights.gguf"
        env = dict(os.environ, HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", OMP_NUM_THREADS="4",
                   MKL_NUM_THREADS="4", PYTHONDONTWRITEBYTECODE="1")
        env.pop("NO_LOCAL_GGUF", None)
        subprocess.run([sys.executable, str(converter / "convert_hf_to_gguf.py"), str(inputs),
                        "--outfile", str(checkpoint), "--outtype", "q8_0", "--use-temp-file"], check=True, env=env)
        if any(digest(root / name) != expected for name, expected in receipts.items()):
            raise ValueError("Snapshot changed during conversion. Restore the recorded files and retry.")
        revision_id = args.revision or (root.name if cache_model else hashlib.sha256(
            json.dumps(receipts, sort_keys=True).encode("utf8")).hexdigest())
        if plan is not None and checkpoint.stat().st_size > plan["weightCacheBytes"]:
            raise ValueError(f"Converted checkpoint needs {checkpoint.stat().st_size} cache bytes; "
                             f"the estimate reserved {plan['weightCacheBytes']} bytes. Review the size before registering.")
        profile = dict(format="aikernel-paged-snapshot-v1", modelId=model_id, revision=revision_id,
                       architecture=architecture, converterRevision=revision, outputType="q8_0",
                       assets=receipts, matrices=definition["tensors"],
                       weightLocations={name: meta["location"] for name, meta in inventory.items()},
                       checkpointSha256=digest(checkpoint))
        if plan is not None:
            profile.update(sourceDirectory=str(root), ruleVersion=RULE_VERSION, allocation=plan,
                           intendedUse=None, validationConditions=None)
        (output / "profile.json").write_text(json.dumps(profile, indent=2, sort_keys=True) + "\n", encoding="utf8")
        output.rename(target)
        print(f"Created {target / 'profile.json'}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("snapshot", type=Path)
    converter_path = os.environ.get("AIKERNEL_LLAMA_CPP")
    parser.add_argument("output", type=Path, nargs="?")
    parser.add_argument("--converter", type=Path, default=Path(converter_path) if converter_path else None)
    parser.add_argument("--draft", action="store_true", help="Write the derived profile and gate report without registering.")
    parser.add_argument("--context", type=int, default=256)
    parser.add_argument("--ram-bytes", type=int)
    parser.add_argument("--vram-bytes", type=int)
    parser.add_argument("--model-id")
    parser.add_argument("--revision")
    parser.add_argument("--describe", action="store_true", help="Write an editable matrix definition to OUTPUT and exit.")
    parser.add_argument("--definition", type=Path, help="Checked source tensor names, shapes, types and architecture input roles.")
    parser.add_argument("--staging-directory", type=Path,
                        help="Existing directory on the source volume to stage input files using hard links.")
    try:
        register(parser.parse_args())
    except (OSError, KeyError, TypeError, ValueError, struct.error, subprocess.CalledProcessError) as error:
        sys.exit(f"Registration failed: {error}. Check the original files and converter, then retry in a new output directory.")
