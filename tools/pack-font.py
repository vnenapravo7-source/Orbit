"""Generate the embedded Windows UI faces (fonttools 4.61.1).

Pass Roboto[wdth,wght].ttf from google/fonts, ofl/roboto, Git blob
5522a368d9072fd88c299916e61fcff369949061. Matrix Sans Print is bundled
in assets/Matrix.ttf. Both fonts are licensed under SIL OFL 1.1.
Rebuilding the application does not run this.
"""
import hashlib
from pathlib import Path
import sys

from fontTools import subset
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTFont
from fontTools.varLib.instancer import instantiateVariableFont

SOURCE = "d7598e12c5dbef095ff8272cfc55da0250bd07fbdecbac8a530b9b277872a134"
DEST = Path(__file__).resolve().parents[1] / "assets" / "fonts"
RANGES = ("0020-024F,0300-052F,1C80-1C8F,1E00-1EFF,2000-206F,2070-209F,"
          "20A0-20CF,2100-218F,2190-21FF,2200-22FF,2300-23FF,2500-27BF,"
          "2C60-2C7F,2DE0-2DFF,A640-A69F,FEFF,FFFD")


def add_arrows(font):
    units = font["head"].unitsPerEm
    weights = font["OS/2"].usWeightClass
    available = font.getBestCmap()
    order = list(font.getGlyphOrder())
    for code, left, right in ((0x2190, True, False), (0x2192, False, True), (0x2194, True, True)):
        if code in available:
            continue
        name = f"uni{code:04X}"
        pen = TTGlyphPen(None)
        half = 36 if weights < 600 else 49
        start = 205 if left else 100
        end = 795 if right else 900
        outline = [(start, 430-half), (end, 430-half)]
        if right:
            outline.extend([(690, 325-half), (745, 270-half), (900, 430), (745, 590+half), (690, 535+half), (795, 430+half)])
        else:
            outline.append((900, 430+half))
        outline.append((start, 430+half))
        if left:
            outline.extend([(310, 535+half), (255, 590+half), (100, 430), (255, 270-half), (310, 325-half)])
        for index, (x, y) in enumerate(outline):
            point = (round(x * units / 1000), round(y * units / 1000))
            (pen.moveTo if index == 0 else pen.lineTo)(point)
        pen.closePath()
        font["glyf"][name] = pen.glyph()
        font["hmtx"][name] = (units, round(units / 10))
        order.append(name)
        for cmap in font["cmap"].tables:
            if cmap.isUnicode():
                cmap.cmap[code] = name
    font.setGlyphOrder(order)


def build(source, weight, style, family, matrix=False):
    font = TTFont(source, recalcTimestamp=False)
    if "fvar" in font:
        instantiateVariableFont(font, {"wdth": 100, "wght": weight}, inplace=True)
    opt = subset.Options()
    opt.name_IDs = [0, 1, 2, 3, 4, 5, 6, 13, 14, 16, 17]
    opt.layout_features = ["ccmp", "locl", "kern", "mark", "mkmk", "liga"]
    opt.hinting = False
    keep = subset.Subsetter(options=opt)
    keep.populate(unicodes=subset.parse_unicodes(RANGES))
    keep.subset(font)
    add_arrows(font)
    if matrix:
        # Give the print face a little more coverage at small screen sizes.
        # Adjust each dot in place so the font keeps its character and spacing.
        for glyph in font["glyf"].glyphs.values():
            glyph.expand(font["glyf"])
            if glyph.numberOfContours < 1:
                continue
            start = 0
            for end in glyph.endPtsOfContours:
                points = glyph.coordinates[start:end + 1]
                center_x = (min(p[0] for p in points) + max(p[0] for p in points)) / 2
                center_y = (min(p[1] for p in points) + max(p[1] for p in points)) / 2
                for i, (x, y) in enumerate(points, start):
                    glyph.coordinates[i] = (round(center_x + 1.10 * (x - center_x)),
                                            round(center_y + 1.10 * (y - center_y)))
                start = end + 1
        font["head"].unitsPerEm = round(font["head"].unitsPerEm / 1.055)
        font["OS/2"].usWeightClass = weight
    face = family + " " + style
    postscript = family.replace(" ", "") + "-" + style
    win_style = "Bold" if weight >= 600 else "Regular"
    if win_style == "Bold":
        font["head"].macStyle |= 1
        font["OS/2"].fsSelection = (font["OS/2"].fsSelection & ~64) | 32
    for i, value in ((1, family), (2, win_style), (3, postscript + "-1.0"),
                     (4, face), (6, postscript), (16, family), (17, style)):
        font["name"].removeNames(nameID=i)
        font["name"].setName(value, i, 3, 1, 0x409)
    if font["OS/2"].usWeightClass != weight:
        raise ValueError("unexpected weight")
    chars = font.getBestCmap()
    required = set(range(0x410, 0x450)) | set(map(ord, "ЁёЇїЄєІіҐґ№₽−…←→↔"))
    if required - chars.keys():
        raise ValueError("missing codepoints " + str(required - chars.keys()))
    dest = DEST / (postscript + ".ttf")
    font.save(dest)
    print(dest.name, dest.stat().st_size, hashlib.sha256(dest.read_bytes()).hexdigest())


if __name__ == "__main__":
    path = Path(sys.argv[1])
    if hashlib.sha256(path.read_bytes()).hexdigest() != SOURCE:
        raise ValueError("unexpected source font")
    DEST.mkdir(parents=True, exist_ok=True)
    build(path, 400, "Regular", "sTools Roboto")
    build(path, 600, "SemiBold", "sTools Roboto")
    build(DEST.parent / "Matrix.ttf", 550, "Medium", "sTools Matrix", matrix=True)
