"""Pack the supplied Codex Pets directory and optional themes as separate assets.
Output is reproducible with Python 3.11 + zlib 1.2.13. Only the files specified
in the two checked-in inventories are allowed to leave the source directories.
"""
import argparse
from pathlib import Path
import hashlib
import zipfile

BASE = Path(__file__).resolve().parents[1]
PETS = {"fern-goth-plus", "reze-set-plus", "reze-torn-plus"}
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("app", type=Path)
parser.add_argument("themes", type=Path)
parser.add_argument("--out", type=Path, default=BASE / "dist")
parser.add_argument("--selected-models", action="store_true")
args = parser.parse_args()
OUT = args.out
OUT.mkdir(exist_ok=True)
for variant, folder in (("app", args.app), ("themes", args.themes)):
    archive = OUT / f"CodexPets-0.13.1-{variant}.zip"
    with zipfile.ZipFile(archive, "w") as bundle:
        for record in (BASE / "assets" / f"codex-pets-{variant}.sha256").read_text().splitlines():
            sha, name = record.split("  ", 1)
            member = name if variant == "app" else "resources/pets/" + name
            parts = member.split("/")
            if args.selected_models and parts[:2] == ["resources", "pets"] and parts[2] not in PETS:
                continue
            path = folder / name
            if not path.resolve().is_relative_to(folder.resolve()) or path.is_symlink() or not path.is_file():
                raise SystemExit(f"Unexpected member {name}")
            data = path.read_bytes()
            if hashlib.sha256(data).hexdigest() != sha:
                raise SystemExit(f"Unexpected contents for {name}")
            info = zipfile.ZipInfo(member,(2026,12,25,0,0,0))
            info.create_system = 0
            info.external_attr = 32
            compressed = zipfile.ZIP_STORED if path.suffix in (".webp",".png") else zipfile.ZIP_DEFLATED
            bundle.writestr(info, data, compress_type=compressed, compresslevel=9)
    print(archive.name, archive.stat().st_size, hashlib.sha256(archive.read_bytes()).hexdigest())
