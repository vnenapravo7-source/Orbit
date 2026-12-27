"""Pack the optional x64 RAISR DLL for embedding as sTools.Raisr.bin."""
import gzip
import hashlib
from pathlib import Path
import sys


def pack(source: Path) -> Path:
    if source.stat().st_size > 512 * 1024:
        raise ValueError("RAISR binary too large")
    dll = source.read_bytes()
    if not dll.startswith(b"MZ"):
        raise ValueError("Expected a Windows DLL")
    resource = hashlib.sha256(dll).digest() + gzip.compress(dll, compresslevel=9, mtime=0)
    if len(resource) > 200 * 1024:
        raise ValueError("RAISR resource too large")
    output = source.with_suffix(source.suffix + ".gz")
    output.write_bytes(resource)
    return output


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: python tools/raisr/pack.py stools_raisr.dll")
    print(pack(Path(sys.argv[1])))
