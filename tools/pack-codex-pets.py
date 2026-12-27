"""Pack the supplied Codex Pets directory and optional themes as separate assets.
Output is reproducible with Python 3.11 + zlib 1.2.13. Only the files specified
in the two checked-in inventories are allowed to leave the source directories.
"""
from pathlib import Path
import hashlib
import sys
import zipfile

BASE = Path(__file__).resolve().parents[1]
OUT = BASE / "dist"
OUT.mkdir(exist_ok=True)
for variant, folder in zip(("app","themes"), (Path(sys.argv[1]),Path(sys.argv[2]))):
    archive = OUT / f"CodexPets-0.13.1-{variant}.zip"
    with zipfile.ZipFile(archive, "w") as bundle:
        for record in (BASE / "assets" / f"codex-pets-{variant}.sha256").read_text().splitlines():
            sha, name = record.split("  ", 1)
            path = folder / name
            if not path.resolve().is_relative_to(folder.resolve()) or path.is_symlink() or not path.is_file():
                raise SystemExit(f"Unexpected member {name}")
            data = path.read_bytes()
            if hashlib.sha256(data).hexdigest() != sha:
                raise SystemExit(f"Unexpected contents for {name}")
            member = name if variant=="app" else "resources/pets/"+name
            info = zipfile.ZipInfo(member,(2026,12,25,0,0,0))
            info.create_system = 0
            info.external_attr = 32
            compressed = zipfile.ZIP_STORED if path.suffix in (".webp",".png") else zipfile.ZIP_DEFLATED
            bundle.writestr(info, data, compress_type=compressed, compresslevel=9)
    print(archive.name, archive.stat().st_size, hashlib.sha256(archive.read_bytes()).hexdigest())
