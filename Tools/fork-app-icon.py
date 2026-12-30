#!/usr/bin/env python3
# AgOpenWeb
# Copyright (C) 2024-2026 AgOpenWeb Contributors
# SPDX-License-Identifier: Apache-2.0
"""Make the fork's app icon: the AgOpenWeb logo with its pin turned Case red, nothing added (fork only).

The official app's icon is the logo, a green pin round green and teal fields, on a white square. This
fork's app is installed beside the official one (Android: its own app id), so its icon tells them apart
by the pin's colour alone (Renato, 20 Dec 2026: "com o pino vermelho, escusa ter o trator"). Each green
pixel outside the white disk the fields are drawn in has its hue moved to Case red (#a6192e), its
saturation kept and its lightness a little darker, so the pin's shading stays; the fields, the sun and
the white are left as they are.

From the official logo (by definition the iOS icon on origin/develop, which mirrors the official app),
it writes:

  iOS      Platforms/AgOpenWeb.iOS/Assets.xcassets/AppIcon.appiconset/appicon-1024.png
  Windows  Platforms/AgOpenWeb.Desktop/Assets/agopenweb.ico     16 to 256 px, the logo alone

then runs Tools/app-icons.py, which makes the Android, macOS, Linux and web app icons from the iOS one.

Usage: Tools/fork-app-icon.py [--official <the official 1024 px logo>]    (needs Pillow and numpy)
"""
import argparse
import colorsys
import importlib.util
import io
import os
import subprocess
import sys

import numpy as np
from PIL import Image

ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
IOS_REL = "Platforms/AgOpenWeb.iOS/Assets.xcassets/AppIcon.appiconset/appicon-1024.png"
IOS = os.path.join(ROOT, *IOS_REL.split("/"))
ICO = os.path.join(ROOT, "Platforms", "AgOpenWeb.Desktop", "Assets", "agopenweb.ico")
ICO_SIZES = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
ICO_PX, ICO_SHARE = 256, 0.96

CASE_RED = (0xA6, 0x19, 0x2E)
DISK_CENTRE = (512, 496)   # the white disk the fields are drawn in, on the 1024 px logo
DISK_RADIUS = 318          # just outside it, short of the pin's inner ring (329)


def official_logo(path):
    if path:
        return Image.open(path).convert("RGB")
    data = subprocess.run(["git", "-C", ROOT, "show", "origin/develop:" + IOS_REL],
                          check=True, capture_output=True).stdout
    return Image.open(io.BytesIO(data)).convert("RGB")


def red_pin(logo):
    """The logo with the green pin turned Case red; the fields inside the white disk left as they are."""
    if logo.size != (1024, 1024):
        sys.exit(f"the official logo should be 1024 x 1024 px, not {logo.size[0]} x {logo.size[1]}")
    rgb = np.asarray(logo).astype(np.float64) / 255.0
    mx, mn = rgb.max(axis=2), rgb.min(axis=2)
    yy, xx = np.mgrid[0:logo.height, 0:logo.width]
    outside = np.hypot(xx - DISK_CENTRE[0], yy - DISK_CENTRE[1]) > DISK_RADIUS
    green = (rgb[..., 1] >= mx - 1e-6) & (mx - mn > 0.12) & outside
    hue = colorsys.rgb_to_hsv(*(c / 255 for c in CASE_RED))[0]
    out = rgb.copy()
    for y, x in zip(*np.nonzero(green)):
        _, s, v = colorsys.rgb_to_hsv(*rgb[y, x])
        out[y, x] = colorsys.hsv_to_rgb(hue, min(1.0, s * 1.05), v * 0.82)
    return Image.fromarray((out * 255).round().astype(np.uint8), "RGB")


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--official", help="the official 1024 px logo (by definition the iOS icon on origin/develop)")
    args = ap.parse_args()
    icon = red_pin(official_logo(args.official))
    icon.save(IOS, optimize=True)
    spec = importlib.util.spec_from_file_location("app_icons", os.path.join(ROOT, "Tools", "app-icons.py"))
    app_icons = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(app_icons)
    logo = app_icons.cut_out(IOS)
    app_icons.placed(logo, ICO_PX, ICO_PX * ICO_SHARE / max(logo.size)).save(ICO, sizes=ICO_SIZES)
    print("wrote", os.path.relpath(IOS, ROOT), "and", os.path.relpath(ICO, ROOT))
    subprocess.run([sys.executable, os.path.join(ROOT, "Tools", "app-icons.py")], check=True)


if __name__ == "__main__":
    main()
