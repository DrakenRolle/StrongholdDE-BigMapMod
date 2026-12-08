"""python check_mapimage.py <out folder>: decodes every PNG that `PatcherTest mapimage <out folder>` wrote (manifest.txt)
with PIL and compares every pixel with the pattern of MapImageTest.Pattern at picture row (row + cut). Independent of
the C# code: a wrong row order, a band flipped inside itself, a red/blue swap, a missing or doubled row, a wrong cut or
a column out of place shows up here."""
import os
import sys

import numpy as np
from PIL import Image

Image.MAX_IMAGE_PIXELS = None


def pattern(w, h, cut):
    x = np.arange(w, dtype=np.int64)[None, :]
    y = np.arange(cut, cut + h, dtype=np.int64)[:, None]
    out = np.empty((h, w, 3), dtype=np.uint8)
    for ch in range(3):
        out[:, :, ch] = ((x * 7 + y * 13 + ch * 101 + (x >> 8) * 3 + (y >> 8) * 5) & 255).astype(np.uint8)
    return out


def main(folder):
    bad = 0
    n = 0
    pixels = 0
    with open(os.path.join(folder, "manifest.txt")) as f:
        for line in f:
            name, w, h, cut, first = line.split()
            w, h, cut, first = int(w), int(h), int(cut), int(first)
            im = Image.open(os.path.join(folder, name))
            im.load()
            ok = im.mode == "RGB" and im.size == (w, h) and cut == first
            if ok:
                a = np.asarray(im)
                diff = np.count_nonzero(np.any(a != pattern(w, h, cut), axis=2))
                ok = diff == 0
                why = "%d wrong pixels" % diff
            else:
                why = "mode %s size %s, expected %dx%d, cut %d first %d" % (im.mode, im.size, w, h, cut, first)
            n += 1
            pixels += w * h
            if not ok:
                bad += 1
                print("BAD", name, why)
    print("check_mapimage: %d pictures, %.1f Mpx decoded by PIL, %d bad" % (n, pixels / 1e6, bad))
    return 1 if bad or n == 0 else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
