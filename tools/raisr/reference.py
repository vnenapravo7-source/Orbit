"""Double precision check of the deterministic opaque fixtures from RaisrTests.

No model download, camera or file modification. Requires NumPy, Pillow and
SciPy 1.10+. Input sizes are limited to keep independently generated patch
views and double precision intermediate planes small.
"""
import argparse
import hashlib
from pathlib import Path

import numpy as np
from numpy.lib.stride_tricks import sliding_window_view
from PIL import Image
from scipy.ndimage import gaussian_filter


TABLES = {
    3: ("1.5", "38e58df189952a3c39a0b8b40e716bc4607138993700e20f90b81bbea94e060c",
        (0.001149, 0.020424), (0.213046, 0.441748)),
    4: ("2", "4f17a198a594e4680d49bc90c890fdd5d29de829c4b7527929b9bbd5e0403918",
        (0.001269, 0.022169), (0.192916, 0.405942)),
}


def rgb(path):
    with Image.open(path) as image:
        if not (13 <= image.width <= 1024 and 13 <= image.height <= 1024):
            raise ValueError(f"{path} has an unexpected size")
        if image.convert("RGBA").getchannel("A").getextrema() != (255, 255):
            raise ValueError("This reference assumes an opaque image")
        return np.asarray(image.convert("RGB"), np.float64)


def compare(models, ratio, base, full):
    name, digest, strength_cuts, coherence_cuts = TABLES[ratio]
    table = (models / f"intel-raisr-{name}x.bin").read_bytes()
    if hashlib.sha256(table).hexdigest() != digest:
        raise ValueError("Unexpected filter table")
    bank = np.frombuffer(table, dtype="<f4", offset=16).reshape(216, -1, 11, 11)
    original, actual = rgb(base), rgb(full)
    if actual.shape != original.shape:
        raise ValueError("Mismatched fixture dimensions")
    y = np.floor(((original * [54, 183, 19]).sum(-1) + 128) / 256)
    gy, gx = np.gradient(y / 255)
    a, b, d = (gaussian_filter(value, sigma=2, radius=5) for value in (gy*gy, gx*gy, gx*gx))
    diff = np.sqrt((a - d)**2 + 4*b*b)
    l1 = (a + d + diff) / 2
    l2 = np.maximum(0, (a + d - diff) / 2)
    theta = np.arctan2(b, np.where(b == 0, 1, l1 - d)) % np.pi
    angle = np.floor(theta * 24 / np.pi).clip(0, 23).astype(int)
    strength = np.searchsorted(strength_cuts, l1)
    coherence = np.searchsorted(coherence_cuts, (l1**.5 - l2**.5)/(l1**.5 + l2**.5 + 1e-14))
    index = angle * 9 + strength * 3 + coherence
    subpixel = np.zeros(y.shape, int)
    if ratio == 4:
        yy, xx = np.indices(y.shape)
        subpixel = ((yy-5) % 2)*2 + (xx-5) % 2
    high = y.copy()
    patches = sliding_window_view(y, (11, 11))
    for row in range(6, y.shape[0] - 6):
        weights = bank[index[row, 6:-6], subpixel[row, 6:-6]]
        estimate = np.einsum("ijk,ijk->i", patches[row-5, 1:-1], weights)
        eligible = (estimate >= 0) & (estimate <= 255) & (l1[row, 6:-6] > 0)
        high[row, 6:-6] = np.where(eligible, estimate, y[row, 6:-6])
    changed = np.zeros(y.shape)
    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            before = np.roll(y, (dy, dx), (0, 1)) < y
            after = np.roll(high, (dy, dx), (0, 1)) < high
            changed += before != after
    delta = np.floor((high - y) * (1 - changed / 8) + .5)
    expected = (original + delta[..., None]).clip(0, 255)
    error = np.abs(actual - expected).max(-1)
    fraction = (error == 0).mean()
    print(f"x{name}: {fraction:.5%} exact, maximum {error.max():.0f}/255")
    if fraction < .999 or error.max() > 1:
        raise SystemExit("Unexpected deviation from reference")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("models", type=Path)
    parser.add_argument("samples", type=Path)
    args = parser.parse_args()
    for factor in TABLES:
        compare(args.models, factor, args.samples / f"{factor}-base.png",
                args.samples / f"{factor}-full.png")
