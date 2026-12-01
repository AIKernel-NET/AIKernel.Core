"""Confirm that a release wheel contains the official managed NuGet binaries."""

import argparse
import hashlib
import io
import json
import urllib.request
import zipfile
from email.parser import BytesParser
from pathlib import Path

MANAGED_PREFIX = "aikernel_net/managed/"
PACKAGES = ("Abstractions", "Common", "Core", "Dtos", "Enums", "Kernel")


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def published_dll(package: str, version: str) -> bytes:
    lower_id = package.lower()
    archive = f"{lower_id}.{version}.nupkg"
    url = f"https://api.nuget.org/v3-flatcontainer/{lower_id}/{version}/{archive}"
    with urllib.request.urlopen(url, timeout=30) as response, zipfile.ZipFile(io.BytesIO(response.read())) as nuget:
        return nuget.read(f"lib/net10.0/{package}.dll")


def verify(wheel: Path, version: str) -> dict:
    expected_filename = f"aikernel_net-{version}-py3-none-any.whl"
    if wheel.name != expected_filename:
        raise ValueError(f"Expected {expected_filename}, got {wheel.name}")

    packages = {f"AIKernel.{name}/{version}" for name in PACKAGES}
    with zipfile.ZipFile(wheel) as bundle:
        info = BytesParser().parsebytes(bundle.read(f"aikernel_net-{version}.dist-info/METADATA"))
        if info["Name"] != "aikernel-net" or info["Version"] != version:
            raise ValueError("Unexpected distribution identity in wheel metadata")

        members = bundle.namelist()
        if len(members) != len(set(members)):
            raise ValueError("The wheel contains duplicate members")
        manifest = json.loads(bundle.read(f"{MANAGED_PREFIX}AIKernel.Python.Managed.deps.json"))
        resolved = {key for key, item in manifest["libraries"].items()
                    if key.startswith("AIKernel.") and item["type"] == "package"}
        if resolved != packages:
            raise ValueError(f"Expected {sorted(packages)}, resolved {sorted(resolved)}")
        if f"AIKernel.Python.Managed/{version}" not in manifest["libraries"]:
            raise ValueError("Unexpected managed publish project version")
        if any(name.startswith((f"{MANAGED_PREFIX}runtimes/", "aikernel_net/native/"))
               or name.endswith((".so", ".dylib", ".pyd"))
               for name in members):
            raise ValueError("The universal wheel contains native runtime assets")

        checked = {}
        for reference in sorted(resolved):
            name, pinned = reference.split("/")
            payload = bundle.read(f"{MANAGED_PREFIX}{name}.dll")
            official = published_dll(name, pinned)
            if payload != official:
                raise ValueError(f"{name}.dll differs from the published NuGet binary")
            checked[name] = {"version": pinned, "sha256": sha256(payload)}

    return {"distribution": "aikernel-net", "version": version, "file": wheel.name,
            "sha256": sha256(wheel.read_bytes()), "publicNuGetAssemblies": checked}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wheel", type=Path)
    parser.add_argument("version")
    args = parser.parse_args()
    print(json.dumps(verify(args.wheel, args.version), indent=2))
