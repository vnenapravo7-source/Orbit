"""Stage a complete compressed catalogue and manifests from one set of module EXEs.

Point STOOLS_CATALOG_MANIFEST_DIR at the output when building the matching hub.
Keep catalog-packages beside that hub to support clean, on-demand installation
from a portable archive. A normal online build can publish the same .gz files
under the package branch for its release version.
"""
import argparse
import gzip
import hashlib
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path, help="directory with the native module EXEs")
    parser.add_argument("managed", type=Path, help="directory with the rebuilt managed module EXEs")
    parser.add_argument("output", type=Path)
    args = parser.parse_args()

    manifest = Path(__file__).resolve().parents[1] / "packages.sha256"
    files = sorted({
        name for _, name in (line.split("  ", 1) for line in manifest.read_text().splitlines())
        if name != "layout.exe"
    } | {"radial.exe", "weather.exe"})
    native = {"audio.exe", "battery.exe", "brightness.exe"}
    archives = args.output / "catalog-packages"
    archives.mkdir(parents=True, exist_ok=True)
    extra = {path.name for path in archives.glob("*.exe.gz")} - {file + ".gz" for file in files}
    if extra:
        raise ValueError(f"Unexpected archives in destination: {', '.join(sorted(extra))}")

    hashes = []
    sizes = []
    compressed_hashes = []
    for name in files:
        source = (args.baseline if name in native else args.managed) / name
        raw = source.read_bytes()
        offset = int.from_bytes(raw[60:64], "little")
        if raw[:2] != b"MZ" or raw[offset:offset + 6] != b"PE\0\0\x64\x86":
            raise ValueError(f"{source} is not a Windows x64 PE file")
        compressed = gzip.compress(raw, compresslevel=9, mtime=0)
        if max(len(raw), len(compressed)) > 32 * 1024 * 1024:
            raise ValueError(f"{name} exceeds the catalogue limit")
        archive = archives / f"{name}.gz"
        archive.write_bytes(compressed)
        if gzip.decompress(archive.read_bytes()) != raw:
            raise ValueError(f"{archive} failed round-trip verification")
        hashes.append(f"{hashlib.sha256(raw).hexdigest()}  {name}")
        sizes.append(f"{source.stem} {len(compressed)}")
        compressed_hashes.append(f"{hashlib.sha256(compressed).hexdigest()}  {archive.name}")

    for name, lines in (
        ("packages.sha256", hashes),
        ("packages.sizes", sizes),
        ("compressed.sha256", compressed_hashes),
    ):
        (args.output / name).write_text("\n".join(lines) + "\n", encoding="ascii")
    print(f"Verified {len(files)} x64 modules and their compressed archives.")


if __name__ == "__main__":
    main()
