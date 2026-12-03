import json
from pathlib import Path
import struct
import tempfile
import unittest

from register_snapshot import read_snapshot
from snapshot_matrices import bind_inputs, definitions, validate


class MatrixDefinitionTests(unittest.TestCase):
    def test_author_bindings_preserve_payload_and_relocate_shards(self):
        with tempfile.TemporaryDirectory() as work:
            root = Path(work)
            (root / "config.json").write_text('{"model_type":"tiny"}')
            (root / "tokenizer.json").write_text('{}')
            data = b"\x01\x02\x03\x04"
            header = json.dumps({"alias": {"shape": [2, 2], "dtype": "U8", "data_offsets": [0, 4]}}).encode()
            shard = root / "model.safetensors"
            shard.write_bytes(struct.pack("<Q", len(header)) + header + data)
            arch, _, inventory = read_snapshot(root)
            definition = definitions(arch, inventory)
            definition["tensors"]["alias"]["role"] = "model.proj.weight"
            wrong = json.loads(json.dumps(definition))
            wrong["tensors"]["alias"]["shape"] = [4]
            with self.assertRaisesRegex(ValueError, "shape or dtype"):
                validate(wrong, arch, inventory)
            aliases = validate(definition, arch, inventory)
            bind_inputs(root, aliases)
            _, _, updated = read_snapshot(root)
            self.assertEqual(list(updated), ["model.proj.weight"])
            location = updated["model.proj.weight"]["location"]
            self.assertEqual(shard.read_bytes()[location["byteOffset"]:], data)
            self.assertEqual(location["byteLength"], 4)


class SourceLayoutTests(unittest.TestCase):
    def test_invalid_storage_width_and_empty_snapshot(self):
        with tempfile.TemporaryDirectory() as work:
            root = Path(work)
            (root / "config.json").write_text('{"model_type":"tiny"}')
            (root / "tokenizer.json").write_text('{}')
            shard = root / "model.safetensors"
            for header, payload, reason in [
                ({"__metadata__": {}}, b"", "no tensor"),
                ({"w": {"shape": [2], "dtype": "F16", "data_offsets": [0, 2]}}, b"xx", "Payload length"),
                ({"w": {"shape": [2], "dtype": "unknown", "data_offsets": [0, 2]}}, b"xx", "Payload length")
            ]:
                encoded = json.dumps(header).encode()
                shard.write_bytes(struct.pack("<Q", len(encoded)) + encoded + payload)
                with self.subTest(reason=reason), self.assertRaisesRegex(ValueError, reason):
                    read_snapshot(root)


if __name__ == "__main__":
    unittest.main()
