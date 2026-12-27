"""Reproduce the six embedded signed driver files without running an installer.

Source: https://github.com/tarekwasfy01/Virtual-Optical-Cables/releases/download/Virtual-Optical-Cables/VirtualOpticalCables_1.2.0_x64.msix
The MSIX is a distribution of usbip-win2 (BSD-2-Clause). No application or
installer from it runs or is extracted. SHA-256 is from the release digest.
"""
import gzip
import hashlib
from pathlib import Path
import sys
import zipfile

SOURCE = "cbdd0ae0bd987a6f5e9a485ef9d1b2a7d4b49bf0cad7eec61c7652880754b0b0"
assets = Path(__file__).resolve().parents[1] / "assets"
target = assets / "usbip"
source = Path(sys.argv[1])
sha = lambda data: hashlib.sha256(data).hexdigest()
if sha(source.read_bytes()) != SOURCE:
    raise SystemExit("Unexpected MSIX digest")
target.mkdir(exist_ok=True)
with zipfile.ZipFile(source) as bundle, (target / "SHA256SUMS").open("w", newline="\n") as hashes:
    for variant in ["filter", "ude"]:
        for extension in ["inf", "cat", "sys"]:
            name = f"usbip2_{variant}.{extension}"
            raw = bundle.read(f"Driver/USBip/drivers/{variant}/{name}")
            with (target / f"{name}.gz").open("wb") as file:
                with gzip.GzipFile(filename="", fileobj=file, mode="wb", mtime=0) as archive:
                    archive.write(raw)
            print(sha(raw), name, sep="  ", file=hashes)
    license = "usbip-win2_BSD-2-Clause.txt"
    (assets / "licenses" / license).write_bytes(bundle.read("LICENSES/" + license))
