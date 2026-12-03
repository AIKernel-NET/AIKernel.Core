"""Declarative SafeTensors source-to-architecture role bindings used during import."""
import json
import shutil
import struct


def definitions(architecture, inventory):
    return {"architecture": architecture, "tensors": {
        name: {"role": name, "shape": value["shape"], "dtype": value["dtype"]}
        for name, value in sorted(inventory.items())
    }}


def validate(definition, architecture, inventory):
    if not isinstance(definition, dict) or set(definition) != {"architecture", "tensors"}:
        raise ValueError("A matrix definition needs an architecture and a tensors object. Generate a draft with --describe.")
    if definition["architecture"] != architecture or set(definition["tensors"]) != set(inventory):
        raise ValueError("The architecture or tensor set differs from the source. Generate a fresh matrix definition with --describe.")
    roles = set()
    for name, meta in inventory.items():
        row = definition["tensors"][name]
        if not isinstance(row, dict) or set(row) != {"role", "shape", "dtype"} or row["dtype"] != meta["dtype"] or row["shape"] != meta["shape"]:
            raise ValueError(f"Matrix '{name}' shape or dtype differs from the shard. Correct the definition or restore the expected weights.")
        role = row["role"]
        if not isinstance(role, str) or not role.strip() or role == "__metadata__" or role in roles:
            raise ValueError(f"Missing or duplicate architecture role for '{name}'. Bind each tensor to one distinct input role.")
        roles.add(role)
    return {name: row["role"] for name, row in definition["tensors"].items() if name != row["role"]}


def bind_inputs(inputs, names):
    if not names:
        return
    index = inputs / "model.safetensors.index.json"
    for shard in inputs.glob("*.safetensors"):
        with shard.open("rb") as stream:
            size, = struct.unpack("<Q", stream.read(8))
            header = json.loads(stream.read(size))
            if not any(key in names for key in header):
                continue
            renamed = {names.get(key, key): value for key, value in header.items()}
            encoded = json.dumps(renamed, ensure_ascii=False, separators=(",", ":")).encode()
            encoded += b" " * (-len(encoded) % 8)
            replacement = shard.with_suffix(".renamed")
            with replacement.open("xb") as out:
                out.write(struct.pack("<Q", len(encoded)))
                out.write(encoded)
                shutil.copyfileobj(stream, out, 4 << 20)
        replacement.replace(shard)
    if index.exists():
        data = json.loads(index.read_bytes())
        data["weight_map"] = {names.get(key, key): shard for key, shard in data["weight_map"].items()}
        replacement = index.with_suffix(".renamed")
        replacement.write_text(json.dumps(data), encoding="utf8")
        replacement.replace(index)
