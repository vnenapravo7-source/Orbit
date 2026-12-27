"""Generate the two embedded Windows UI faces (fonttools 4.61.1).

Pass Inter[opsz,wght].ttf from google/fonts, ofl/inter, Git blob
047c92f6e2212473dc436020afed689527076d44. The SIL OFL license is in
assets/licenses/Inter-OFL.txt. Rebuilding the application does not run this.
"""
import hashlib
from pathlib import Path
import sys

from fontTools import subset
from fontTools.ttLib import TTFont
from fontTools.varLib.instancer import instantiateVariableFont

SOURCE = "29160a80ff49ddcab2c97711247e08b1fab27a484a329ce8b813d820dc559031"
DEST = Path(__file__).resolve().parents[1] / "assets" / "fonts"
RANGES = ("0020-024F,0300-052F,1C80-1C8F,1E00-1EFF,2000-206F,2070-209F,"
          "20A0-20CF,2100-218F,2190-21FF,2200-22FF,2300-23FF,2500-27BF,"
          "2C60-2C7F,2DE0-2DFF,A640-A69F,FEFF,FFFD")


def build(source, weight, style):
    font = TTFont(source, recalcTimestamp=False)
    instantiateVariableFont(font, {"opsz": 14, "wght": weight}, inplace=True)
    opt = subset.Options()
    opt.name_IDs = [0, 1, 2, 3, 4, 5, 6, 13, 14, 16, 17]
    opt.layout_features = ["ccmp", "locl", "kern", "mark", "mkmk", "liga"]
    keep = subset.Subsetter(options=opt)
    keep.populate(unicodes=subset.parse_unicodes(RANGES))
    keep.subset(font)
    family = "sTools Sans"
    face = family + " " + style
    postscript = "sToolsSans-" + style
    for i, value in ((1, family), (2, style), (3, postscript + "-1.0"),
                     (4, face), (6, postscript), (16, family), (17, style)):
        font["name"].removeNames(nameID=i)
        font["name"].setName(value, i, 3, 1, 0x409)
    if font["OS/2"].usWeightClass != weight:
        raise ValueError("unexpected weight")
    chars = font.getBestCmap()
    required = set(range(0x410, 0x450)) | set(map(ord, "ЁёЇїЄєІіҐґ№₽−…"))
    if required - chars.keys():
        raise ValueError("missing codepoints " + str(required - chars.keys()))
    font.save(DEST / (postscript + ".ttf"))


if __name__ == "__main__":
    path = Path(sys.argv[1])
    if hashlib.sha256(path.read_bytes()).hexdigest() != SOURCE:
        raise ValueError("unexpected source font")
    DEST.mkdir(parents=True, exist_ok=True)
    build(path, 400, "Regular")
    build(path, 600, "SemiBold")
