"""Verify and stage the source-built RDP Wrapper for Yomori's release packaging."""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import shutil
import struct

from verify_native_runtime import PEImage, SYSTEM_DLLS, SYSTEM_PREFIXES


UPSTREAM_SHA = "a5c64a43319e4e375b391ad42c41504bcb349b4a"
SOURCE_DIR = Path(__file__).resolve().parents[1] / "third_party" / "rdpwrap"
COMPONENT_FILES = ("rdpwrap.dll", "rdpwrap.ini", "LICENSE.txt")


def package(dll: Path, output: Path, app_sha: str, run_id: str) -> None:
    image = PEImage(dll)
    coff = image.pe_off + 4
    machine = struct.unpack_from("<H", image.data, coff)[0]
    characteristics = struct.unpack_from("<H", image.data, coff + 18)[0]
    if machine != 0x8664 or not image.pe32_plus or not characteristics & 0x2000:
        raise ValueError(f"Expected an x64 PE32+ DLL: {dll}")

    imports = sorted(image.imports())
    if not imports or any(
        name not in SYSTEM_DLLS and not name.startswith(SYSTEM_PREFIXES)
        for name in imports
    ):
        raise ValueError(f"Unexpected RDP Wrapper imports: {', '.join(imports)}")

    # Copy only the DLL we built and the two accompanying upstream text files.
    sources = {
        "rdpwrap.dll": dll,
        "rdpwrap.ini": SOURCE_DIR / "rdpwrap.ini",
        "LICENSE.txt": SOURCE_DIR / "LICENSE",
    }
    output.mkdir()
    hashes = {}
    for name, source in sources.items():
        destination = output / name
        shutil.copyfile(source, destination)
        hashes[name] = hashlib.sha256(destination.read_bytes()).hexdigest()

    manifest = {
        "upstream": "stascorp/rdpwrap",
        "upstream_sha": UPSTREAM_SHA,
        "app_sha": app_sha,
        "run_id": run_id,
        "architecture": "x64",
        "ini_upstream": "sebaxakerhtc/rdpwrap.ini",
        "ini_upstream_sha": "314105a95bd2458c05863952414b9ba0661a7dc1",
        "ini_updated": "2026-11-16",
        "imports": imports,
        "sha256": hashes,
    }
    text = json.dumps(manifest, indent=2) + "\n"
    (output / "manifest.json").write_text(text, encoding="utf-8")
    print(text, end="")


def verify_package(directory: Path) -> None:
    """Check the exact directory shared by the portable ZIP and installer."""
    expected_files = set(COMPONENT_FILES) | {"manifest.json"}
    if {path.name for path in directory.iterdir()} != expected_files:
        raise ValueError(f"Unexpected RDP Wrapper package contents: {directory}")
    manifest = json.loads((directory / "manifest.json").read_text(encoding="utf-8"))
    if (manifest.get("upstream_sha") != UPSTREAM_SHA or manifest.get("architecture") != "x64"
            or set(manifest.get("sha256", {})) != set(COMPONENT_FILES)):
        raise ValueError("Invalid RDP Wrapper package manifest")
    for name in COMPONENT_FILES:
        actual = hashlib.sha256((directory / name).read_bytes()).hexdigest()
        if manifest["sha256"][name] != actual:
            raise ValueError(f"RDP Wrapper package hash mismatch: {name}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("app_sha")
    parser.add_argument("run_id")
    args = parser.parse_args()
    package(args.dll, args.output, args.app_sha, args.run_id)
    verify_package(args.output)


if __name__ == "__main__":
    main()
