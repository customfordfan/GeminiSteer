#!/usr/bin/env python3
# AgOpenWeb
# Copyright (C) 2024-2026 AgOpenWeb Contributors
# SPDX-License-Identifier: Apache-2.0
"""Makes the two example machine picture packs in Docs/machine-pictures/ (fork only, Docs/MACHINE_PICTURES.md).

Each pack is a folder with picture.png and machine.json, and the .zip the app imports beside it:

    python3 Tools/machine-picture-examples.py            # writes Docs/machine-pictures/
    python3 Tools/machine-picture-examples.py <folder>   # writes somewhere else

The drawings are made up: a generic tractor and a generic 3 m trailed seed drill, no maker's shape, colour or name.
They are drawn in metres and turned into pixels at the pack's own scale, so the numbers in machine.json are the
numbers the drawing was made with. Needs Pillow.
"""

import json
import os
import sys
import zipfile

from PIL import Image, ImageDraw

SUPER = 4  # drawn this many times larger, then made smaller: smooth edges

AUTHOR = "AgOpenWeb fork example"
LICENCE = "CC BY 4.0"


class Sheet:
    """A drawing in metres: x right of the centre line, y backwards from a point named by the drawing."""

    def __init__(self, width_px, height_px, ppm, cx_px, y0_px):
        self.w, self.h, self.ppm = width_px, height_px, ppm
        self.cx, self.y0 = cx_px, y0_px
        self.img = Image.new("RGBA", (width_px * SUPER, height_px * SUPER), (0, 0, 0, 0))
        self.d = ImageDraw.Draw(self.img)

    def px(self, x, y):
        """A point in metres to the picture's pixels (before the supersampling)."""
        return self.cx + x * self.ppm, self.y0 + y * self.ppm

    def _s(self, x, y):
        a, b = self.px(x, y)
        return a * SUPER, b * SUPER

    def rect(self, x0, y0, x1, y1, fill, outline=None, radius=0.0, width=0.02):
        a, b = self._s(min(x0, x1), min(y0, y1))
        c, d = self._s(max(x0, x1), max(y0, y1))
        r = radius * self.ppm * SUPER
        lw = max(1, round(width * self.ppm * SUPER)) if outline else 0
        if r > 0:
            self.d.rounded_rectangle((a, b, c, d), radius=r, fill=fill, outline=outline, width=lw)
        else:
            self.d.rectangle((a, b, c, d), fill=fill, outline=outline, width=lw)

    def ellipse(self, x, y, rx, ry, fill, outline=None, width=0.02):
        a, b = self._s(x - rx, y - ry)
        c, d = self._s(x + rx, y + ry)
        lw = max(1, round(width * self.ppm * SUPER)) if outline else 0
        self.d.ellipse((a, b, c, d), fill=fill, outline=outline, width=lw)

    def line(self, pts, fill, width):
        self.d.line([self._s(x, y) for x, y in pts], fill=fill, width=max(1, round(width * self.ppm * SUPER)),
                    joint="curve")

    def polygon(self, pts, fill, outline=None, width=0.02):
        self.d.polygon([self._s(x, y) for x, y in pts], fill=fill, outline=outline,
                       width=max(1, round(width * self.ppm * SUPER)) if outline else 0)

    def png(self):
        return self.img.resize((self.w, self.h), Image.LANCZOS)


TYRE = (34, 34, 34, 255)
TREAD = (70, 70, 70, 255)
STEEL = (120, 124, 128, 255)
STEEL_D = (80, 84, 88, 255)


def tyre(s, x, y, width, diameter, lugs):
    """A tyre seen from above: a rounded block with its lugs across it."""
    s.rect(x - width / 2, y - diameter / 2, x + width / 2, y + diameter / 2, TYRE, radius=min(width, diameter) * 0.18)
    step = diameter / lugs
    for k in range(lugs):
        yy = y - diameter / 2 + step * (k + 0.5)
        # A chevron: the two halves of the lug slant back from the middle.
        s.line([(x - width * 0.42, yy + step * 0.18), (x, yy - step * 0.18), (x + width * 0.42, yy + step * 0.18)],
               TREAD, step * 0.28)


def tractor(folder):
    """A generic tractor: rear axle 0, front axle 2.6 m ahead, 1.9 m track, at 200 pixels a metre."""
    ppm = 200
    wheelbase = 2.6
    s = Sheet(540, 1000, ppm, 270, 770)  # the rear axle at (270, 770)
    body = (47, 111, 115, 255)       # a dark teal: no maker's colour
    body_d = (31, 78, 81, 255)
    roof = (222, 224, 226, 255)
    glass = (60, 70, 78, 255)

    # Rear 3-point linkage and the drawbar, under everything.
    for side in (-1, 1):
        s.line([(side * 0.30, 0.45), (side * 0.43, 1.05)], STEEL_D, 0.07)
        s.ellipse(side * 0.43, 1.05, 0.05, 0.05, STEEL_D)
    s.rect(-0.07, 0.35, 0.07, 0.95, STEEL)
    s.ellipse(0, 0.92, 0.07, 0.07, STEEL_D)

    # Front axle beam, then the four tyres.
    s.rect(-0.80, -wheelbase - 0.08, 0.80, -wheelbase + 0.08, STEEL_D, radius=0.03)
    for side in (-1, 1):
        tyre(s, side * 0.95, 0, 0.55, 1.70, 14)
        tyre(s, side * 0.84, -wheelbase, 0.42, 1.20, 10)

    # Front weights, bonnet and its grille.
    s.rect(-0.46, -3.78, 0.46, -3.50, STEEL_D, radius=0.04)
    for k in range(5):
        x = -0.36 + k * 0.18
        s.line([(x, -3.74), (x, -3.54)], STEEL, 0.03)
    s.rect(-0.38, -3.58, 0.38, -0.85, body, outline=body_d, radius=0.16, width=0.025)
    s.rect(-0.26, -3.55, 0.26, -3.38, body_d, radius=0.05)
    s.line([(0, -3.30), (0, -1.10)], body_d, 0.02)
    s.ellipse(0.24, -1.35, 0.06, 0.06, (20, 20, 20, 255), outline=STEEL, width=0.015)  # the exhaust pipe

    # Rear mudguards over the tyres, then the cab: its windows at the edge of the roof, the roof over them.
    for side in (-1, 1):
        s.rect(side * 0.64, -0.60, side * 1.26, 0.62, body, outline=body_d, radius=0.18, width=0.025)
    s.rect(-0.74, -1.30, 0.74, 0.42, glass, radius=0.12)
    s.rect(-0.68, -1.24, 0.68, 0.36, roof, outline=(170, 172, 175, 255), radius=0.10, width=0.02)
    s.rect(-0.30, -1.05, 0.30, -0.75, (200, 203, 206, 255), radius=0.04)  # a roof hatch
    for side in (-1, 1):
        s.line([(side * 0.74, -1.10), (side * 0.92, -1.20)], STEEL_D, 0.03)
        s.rect(side * 0.88, -1.30, side * 0.98, -1.12, (25, 25, 25, 255), radius=0.02)  # mirrors

    rear = s.px(0, 0)
    front = s.px(0, -wheelbase)
    info = {
        "format": "agopenweb-machine-picture",
        "version": 1,
        "name": "Example tractor",
        "author": AUTHOR,
        "licence": LICENCE,
        "kind": "tractor",
        "pixelsPerMetre": ppm,
        "rearAxle": [num(rear[0]), num(rear[1])],
        "frontAxle": [num(front[0]), num(front[1])],
    }
    write_pack(folder, "example-tractor", s.png(), info)


def seed_drill(folder):
    """A generic 3 m trailed seed drill: the drawbar pin at the top, the coulters 3.3 m behind it, 150 pixels a metre."""
    ppm = 150
    work_back = 3.30
    s = Sheet(620, 650, ppm, 310, 22)  # the drawbar pin at (310, 22)
    paint = (214, 130, 43, 255)   # orange: no maker's colour
    paint_d = (160, 92, 24, 255)
    lid = (236, 168, 86, 255)

    # The drawbar: an A frame from the pin to the frame, the eye at the pin.
    for side in (-1, 1):
        s.line([(0, 0.12), (side * 0.85, 1.62)], paint_d, 0.10)
    s.ellipse(0, 0, 0.10, 0.10, STEEL_D)
    s.ellipse(0, 0, 0.045, 0.045, (0, 0, 0, 0))
    s.rect(-0.05, 0.08, 0.05, 0.40, paint_d)

    # Transport wheels outside the hopper, the frame bar across.
    for side in (-1, 1):
        tyre(s, side * 1.70, 2.45, 0.30, 0.80, 7)
        s.rect(side * 1.48, 2.38, side * 1.56, 2.52, STEEL_D)
    s.rect(-1.62, 1.58, 1.62, 1.74, paint_d, radius=0.03)

    # The hopper with its lids.
    s.rect(-1.52, 1.76, 1.52, 3.02, paint, outline=paint_d, radius=0.06, width=0.03)
    for k in range(3):
        x0 = -1.42 + k * 0.97
        s.rect(x0, 1.86, x0 + 0.87, 2.92, lid, outline=paint_d, radius=0.04, width=0.02)
    s.line([(-1.50, 3.10), (1.50, 3.10)], STEEL_D, 0.05)  # the coulter bar

    # The coulters on the working line (20 at 0.15 m), the press wheels behind them.
    for k in range(20):
        x = -1.425 + k * 0.15
        s.line([(x, 3.10), (x, work_back)], STEEL_D, 0.025)
        s.ellipse(x, work_back, 0.025, 0.12, (45, 45, 45, 255))
        s.ellipse(x, 3.72, 0.04, 0.13, TYRE)
    s.line([(-1.50, 3.55), (1.50, 3.55)], STEEL, 0.04)

    hitch = s.px(0, 0)
    info = {
        "format": "agopenweb-machine-picture",
        "version": 1,
        "name": "Example trailed seed drill 3 m",
        "author": AUTHOR,
        "licence": LICENCE,
        "kind": "trailed",
        "pixelsPerMetre": ppm,
        "hitch": [num(hitch[0]), num(hitch[1])],
        "workLine": num(s.px(0, work_back)[1]),
        "workWidth": 3,
    }
    write_pack(folder, "example-seed-drill", s.png(), info)


def num(v):
    """A number as machine.json shows it: whole numbers without a point, others to a tenth of a pixel."""
    v = round(v, 1)
    return int(v) if v == int(v) else v


def machine_json(info):
    """machine.json as a person would write it: one field a line, a point's two numbers on its line."""
    lines = []
    for k, v in info.items():
        lines.append(f"  {json.dumps(k)}: {json.dumps(v, ensure_ascii=False, separators=(', ', ': '))}")
    return "{\n" + ",\n".join(lines) + "\n}\n"


def write_pack(folder, name, picture, info):
    here = os.path.join(folder, name)
    os.makedirs(here, exist_ok=True)
    png = os.path.join(here, "picture.png")
    picture.save(png, optimize=True)
    text = machine_json(info)
    with open(os.path.join(here, "machine.json"), "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    # The two files at the top of the zip, nothing else: the app reads only these two names.
    with zipfile.ZipFile(os.path.join(folder, name + ".zip"), "w", zipfile.ZIP_DEFLATED) as z:
        for entry in ("picture.png", "machine.json"):
            info_z = zipfile.ZipInfo(entry, date_time=(2026, 12, 18, 12, 0, 0))
            info_z.compress_type = zipfile.ZIP_DEFLATED
            info_z.external_attr = 0o644 << 16
            with open(os.path.join(here, entry), "rb") as src:
                z.writestr(info_z, src.read())
    print(f"{name}: {picture.width}x{picture.height} px, {os.path.getsize(png) // 1024} KB")


def main():
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    folder = sys.argv[1] if len(sys.argv) > 1 else os.path.join(root, "Docs", "machine-pictures")
    os.makedirs(folder, exist_ok=True)
    tractor(folder)
    seed_drill(folder)


if __name__ == "__main__":
    main()
