import json
from pathlib import Path
from unittest.mock import patch
import struct
import tempfile
import unittest

from register_snapshot import read_snapshot
from snapshot_matrices import bind_inputs, definitions, validate
from snapshot_rules import allocation, infer_definition, snapshot_directory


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


class AutomaticProfileTests(unittest.TestCase):
    def setUp(self):
        layouts = json.loads(Path(__file__).with_name("snapshot_layouts.json").read_bytes())
        self.variant = layouts["llama"]
        self.inventory = {}
        for pattern, shape, dtype, layers in self.variant["rows"]:
            for name in (pattern,) if layers is None else (pattern.format(layer=i) for i in layers):
                self.inventory[name] = {"shape": shape, "dtype": dtype,
                                        "location": {"byteLength": 1000}}

    def test_complete_match_and_renamed_tensor(self):
        definition, report = infer_definition("llama", self.variant["config"], self.inventory)
        self.assertFalse(any(report.values()))
        self.assertEqual(len(definition["tensors"]), len(self.inventory))
        original = "model.norm.weight"
        self.inventory["model.norm.renamed"] = self.inventory.pop(original)
        self.inventory.pop("lm_head.weight")
        _, report = infer_definition("llama", self.variant["config"], self.inventory)
        self.assertEqual(report["unsupportedTensors"], ["model.norm.renamed"])
        self.assertEqual(report["missingTensors"], ["lm_head.weight", original])

    def test_config_and_tensor_shapes_must_match(self):
        config = self.variant["config"] | {"hidden_size": 1024}
        self.inventory["model.norm.weight"]["shape"] = [1024]
        _, report = infer_definition("llama", config, self.inventory)
        self.assertTrue(any("config.json.hidden_size" in issue for issue in report["issues"]))
        self.assertTrue(any("model.norm.weight" in issue for issue in report["issues"]))

    def test_unknown_architecture_lists_every_observed_tensor(self):
        definition, report = infer_definition("unknown", self.variant["config"], self.inventory)
        self.assertEqual(definition["tensors"], {})
        self.assertEqual(report["unsupportedTensors"], sorted(self.inventory))
        self.assertIn("Unsupported architecture", report["issues"][0])

    @patch("snapshot_rules.gpu_memory", return_value=None)
    def test_capacity_and_explicit_zero_vram(self, _):
        GiB = 1 << 30
        config = self.variant["config"]
        actual = allocation(config, self.inventory, 256, memory=(16 * GiB, 8 * GiB))
        self.assertEqual(actual["ramOrigin"], "automatic")
        manual = allocation(config, self.inventory, 256, actual["ramBytes"] + 1024, 0,
                            memory=(16 * GiB, 8 * GiB))
        self.assertEqual(manual["ramBytes"], actual["ramBytes"] + 1024)
        self.assertEqual(manual["vramOrigin"], "explicit")
        with self.assertRaisesRegex(ValueError, r"RAM admission needs \d+ bytes.*1 bytes available"):
            allocation(config, self.inventory, 256, memory=(16 * GiB, 1))
        with self.assertRaisesRegex(ValueError, "available to the CPU paging graph 0 bytes"):
            allocation(config, self.inventory, 256, vram=1, memory=(16 * GiB, 8 * GiB))

    def test_cache_main_selects_pinned_snapshot(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp) / "models--vendor--model"
            path = root / "snapshots" / ("a" * 40)
            path.mkdir(parents=True)
            (path / "config.json").write_text("{}")
            (root / "refs").mkdir()
            (root / "refs" / "main").write_text(path.name)
            self.assertEqual(snapshot_directory(root), path.resolve())


if __name__ == "__main__":
    unittest.main()
