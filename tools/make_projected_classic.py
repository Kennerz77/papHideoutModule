"""
The classic Pack-a-Punch look as one picture for the camo projector (user, 2026-11-28: "pap camo on wonderweapons still
black not the same as on other guns"). On the game's guns the classic look reads through their own shader: its colour map
(UnityAssets/PaP/Camo/pap_camo_c.png) is near black and almost flat (average 0.11), and the pattern shows through its
coloured spec map (pap_camo_s.png: copper-red traces) and the reflections. The projector takes one colour picture and a
grey spec, so the mod guns drawn through it (the Ray Gun Mark II, the Thundergun) came out black.

Here both are baked into one: a lilac-silver metal base (the colour map's own pattern, stretched) with the spec map's
copper-red traces on top. Drawn part metal (PaPCamo.ClassicGloss), the traces shine copper as on the game's guns.

-> assets/pap_camo_projected.png (copied beside the DLL by the build; PaPCamo loads it)
Run: C:\\Git\\.venv\\Scripts\\python.exe -I tools\\make_projected_classic.py
"""
import os

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
CAMO = os.path.join(HERE, '..', 'UnityAssets', 'PaP', 'Camo')
OUT = os.path.join(HERE, '..', 'assets', 'pap_camo_projected.png')


def load(name):
    return np.asarray(Image.open(os.path.join(CAMO, name)).convert('RGB').resize((1024, 1024), Image.LANCZOS)).astype(np.float64) / 255


def stretch(a, lo=2.0, hi=98.0):
    x, y = np.percentile(a, lo), np.percentile(a, hi)
    return np.clip((a - x) / max(1e-6, y - x), 0, 1)


def main():
    c = load('pap_camo_c.png')
    s = load('pap_camo_s.png')
    base = stretch(c.mean(-1))
    # Lilac-silver metal, the colour map's pattern in it (darker lines, lighter plates)
    metal = np.array([0.42, 0.4, 0.5])[None, None, :] + base[..., None] * np.array([0.32, 0.3, 0.34])[None, None, :]
    # The spec map's copper-red traces: where its red stands above its blue and green
    trace = stretch(s[..., 0] - 0.5 * (s[..., 1] + s[..., 2]), 50, 99.5)
    trace = trace ** 0.8
    copper = np.array([0.78, 0.3, 0.16])
    out = metal * (1 - trace[..., None]) + copper * trace[..., None]
    Image.fromarray((np.clip(out, 0, 1) * 255 + 0.5).astype(np.uint8)).save(OUT)
    print('wrote', OUT, 'trace cover', round(float((trace > 0.5).mean()), 3))


if __name__ == '__main__':
    main()
