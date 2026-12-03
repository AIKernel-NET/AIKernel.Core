"""Layout admission and allocation for directory-based SafeTensors imports."""
import ctypes
import json
import os
from pathlib import Path
import re
import subprocess

RULE_VERSION = "dense-safetensors-2026-12-04.1"
MiB = 1 << 20


def snapshot_directory(path):
    root = path.resolve(strict=True)
    if (root / "config.json").is_file():
        return root
    snapshots = root / "snapshots"
    if not root.name.startswith("models--") or not snapshots.is_dir():
        raise ValueError("config.json is missing. Select the downloaded model directory or its Hugging Face cache directory.")
    ref = root / "refs" / "main"
    if ref.is_file():
        revision = ref.read_text(encoding="ascii").strip()
        if not re.fullmatch(r"[0-9a-f]{40}", revision) or not (snapshots / revision / "config.json").is_file():
            raise ValueError("The Hugging Face main snapshot is incomplete. Finish the download or select a complete revision.")
        return (snapshots / revision).resolve(strict=True)
    candidates = [p for p in snapshots.iterdir() if re.fullmatch(r"[0-9a-f]{40}", p.name)
                  and (p / "config.json").is_file()]
    if len(candidates) != 1:
        raise ValueError("The cache has no unique complete snapshot. Select the downloaded revision directory.")
    return candidates[0].resolve(strict=True)


def source_file(path):
    if not path.is_symlink():
        return path
    snapshot = path.parent
    repository = snapshot.parent.parent
    blobs = repository / "blobs"
    storage = path.resolve(strict=True)
    if (snapshot.parent.name != "snapshots" or not re.fullmatch(r"[0-9a-f]{40}", snapshot.name)
            or not repository.name.startswith("models--") or blobs.is_symlink() or storage.parent != blobs
            or not re.fullmatch(r"[0-9a-f]{40}|[0-9a-f]{64}", storage.name) or not storage.is_file()):
        raise ValueError(f"Invalid Hugging Face cache link: {path.name}. Supply a complete local snapshot.")
    return storage


def compare_config(expected, actual, path="config.json"):
    if not isinstance(actual, dict):
        return [f"{path} must be a JSON object"]
    issues = []
    for key, value in expected.items():
        observed = actual.get(key)
        name = f"{path}.{key}"
        if isinstance(value, dict):
            issues.extend(compare_config(value, observed, name))
        elif type(value) is not type(observed) or value != observed:
            issues.append(f"{name} expected {value!r}, observed {observed!r}")
    return issues


def infer_definition(architecture, configuration, inventory):
    layouts = json.loads(Path(__file__).with_name("snapshot_layouts.json").read_bytes())
    variant = layouts.get(architecture)
    expected = {}
    if variant is not None:
        for pattern, shape, dtype, layers in variant["rows"]:
            names = (pattern,) if layers is None else (pattern.format(layer=i) for i in layers)
            for name in names:
                expected[name] = {"role": name, "shape": shape, "dtype": dtype}
    issues = (compare_config(variant["config"], configuration) if variant else
              [f"Unsupported architecture {architecture!r}. Select a supported checkpoint."])
    unsupported = sorted(inventory.keys() - expected.keys())
    missing = sorted(expected.keys() - inventory.keys())
    matrices = {}
    for name in sorted(expected.keys() & inventory.keys()):
        row = expected[name]
        tensor = inventory[name]
        if (row["shape"], row["dtype"]) != (tensor["shape"], tensor["dtype"]):
            issues.append(f"{name}: expected {row['shape']} {row['dtype']}; observed {tensor['shape']} {tensor['dtype']}")
        else:
            matrices[name] = row
    definition = {"architecture": architecture, "tensors": matrices}
    return definition, {"issues": issues, "unsupportedTensors": unsupported, "missingTensors": missing}


def host_memory():
    if os.name == "nt":
        class MemoryStatus(ctypes.Structure):
            _fields_ = [("length", ctypes.c_uint32), ("load", ctypes.c_uint32)] + [
                (field, ctypes.c_uint64) for field in
                ("total", "available", "page", "freePage", "virtual", "freeVirtual", "extended")]
        memory = MemoryStatus()
        memory.length = ctypes.sizeof(memory)
        if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(memory)):
            raise OSError("Windows did not report available physical memory.")
        return memory.total, memory.available
    meminfo = Path("/proc/meminfo")
    if meminfo.is_file():
        lines = meminfo.read_text(encoding="ascii").splitlines()
        values = {key: int(value.split()[0]) * 1024 for key, value in
                  (line.split(":", 1) for line in lines) if key in {"MemTotal", "MemAvailable"}}
        total, available = values["MemTotal"], values["MemAvailable"]
        if Path("/sys/fs/cgroup/memory.max").is_file():
            maximum = Path("/sys/fs/cgroup/memory.max").read_text(encoding="ascii").strip()
            current = Path("/sys/fs/cgroup/memory.current")
            if maximum != "max" and current.is_file():
                total = min(total, int(maximum))
                available = min(available, max(0, int(maximum) - int(current.read_text(encoding="ascii"))))
        return total, available
    raise OSError("Available physical memory could not be established on this operating system.")


def gpu_memory():
    try:
        result = subprocess.run(["nvidia-smi", "--query-gpu=memory.total,memory.free",
                                 "--format=csv,noheader,nounits"], capture_output=True, text=True, check=True, timeout=5)
        return [{"totalBytes": int(total) * MiB, "availableBytes": int(free) * MiB}
                for total, free in (row.split(",") for row in result.stdout.splitlines() if row.strip())]
    except (OSError, ValueError, subprocess.SubprocessError):
        return None


def allocation(config, inventory, context, ram=None, vram=None, *, memory=None):
    if not 64 <= context <= 2048:
        raise ValueError("Context must be between 64 and 2048 tokens.")
    text = config.get("text_config", config)
    hidden = text["hidden_size"]
    head = max(text.get("head_dim", hidden // text["num_attention_heads"]), text.get("global_head_dim", 0))
    kv = (2 * text["num_hidden_layers"] * text["num_key_value_heads"] * head * context * 4)
    reserve = max(512 * MiB, 384 * MiB + kv + text["vocab_size"] * 16)
    source_weights = sum(t["location"]["byteLength"] for t in inventory.values())
    # Whole-weight cache avoids silently admitting the small cache that caused the ELYZA timeout.
    # Q8_0 uses 34 bytes per 32 elements. Rank-0/1 floating tensors may retain FP32.
    encoded = 0
    for tensor in inventory.values():
        size = tensor["location"]["byteLength"]
        if tensor["dtype"] != "BF16":
            encoded += size
        elif len(tensor["shape"]) < 2:
            encoded += 2 * size
        else:
            encoded += (size * 17 + 31) // 32
    cache = ((encoded + 64 * MiB + MiB - 1) // MiB) * MiB
    minimum = cache + reserve + 64 * MiB
    total, available = host_memory() if memory is None else memory
    selected_ram = minimum if ram is None else ram
    selected_vram = 0 if vram is None else vram
    if selected_vram != 0:
        raise ValueError(f"Requested VRAM {selected_vram} bytes, available to the CPU paging graph 0 bytes. Remove the override or set 0.")
    if selected_ram < minimum or selected_ram > available:
        raise ValueError(f"RAM admission needs {minimum} bytes; requested {selected_ram} bytes; "
                         f"{available} bytes available of {total} bytes. Free RAM or select a smaller model/context.")
    return {"sourceWeightBytes": source_weights, "estimatedCheckpointBytes": encoded,
            "estimatedKvBytes": kv, "runtimeReserveBytes": reserve, "contextTokens": context,
            "physicalRamBytes": total, "availableRamBytes": available, "weightCacheBytes": cache,
            "automaticRamBytes": minimum, "ramBytes": selected_ram, "ramOrigin": "automatic" if ram is None else "explicit",
            "automaticVramBytes": 0, "vramBytes": selected_vram, "vramOrigin": "automatic" if vram is None else "explicit",
            "gpuMemory": gpu_memory(), "vramReason": "The configured paged inference graph executes on CPU."}
