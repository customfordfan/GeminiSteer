#!/usr/bin/env python3
# AgOpenWeb
# Copyright (C) 2024-2026 AgOpenWeb Contributors
# SPDX-License-Identifier: Apache-2.0
"""Draws the icons of the quick buttons that AgOpenWeb's own pictures had none for (fork only).

    python3 Tools/quick-button-icons.py [out_dir]

ABTrackBoundaryCurve.png: a curve along the boundary (the field's fence dashed red, the line green inside it).
ABTrackLongestEdge.png: an AB line along the longest edge of the boundary.
Both 128 x 128, transparent, in the colours of ABTrackAB.png and ABTrackCurve.png (green line, orange A).
ABDrawStraight.png: ABDraw.png (a pencil drawing a curve, for a curve drawn on the map) with its line straight, for a
straight line drawn on the map; read from the icons folder, its size kept.
TramPassHere.png: the pass shown made a tram pass (the passes grey as in ABTrackAB.png, the tram pass orange as on the
map, an arrow on it). 128 x 128, transparent.
out_dir defaults to the web client's icons folder.
"""
import math
import os
import sys

from PIL import Image, ImageDraw

SIZE, K = 128, 4  # drawn 4 times larger, then scaled down for smooth edges
RED, GREEN, ORANGE = (230, 32, 32, 255), (34, 139, 34, 255), (245, 150, 30, 255)
GREY = (160, 160, 160, 255)


def dashed(d, pts, width, dash, gap, colour):
    """A closed outline drawn in dashes that carry on round its corners."""
    run, on = 0.0, True
    for (x1, y1), (x2, y2) in zip(pts, pts[1:] + pts[:1]):
        length = math.hypot(x2 - x1, y2 - y1)
        pos = 0.0
        while pos < length:
            left = (dash if on else gap) - run
            step = min(left, length - pos)
            if on:
                a, b = pos / length, (pos + step) / length
                d.line([(x1 + (x2 - x1) * a, y1 + (y2 - y1) * a), (x1 + (x2 - x1) * b, y1 + (y2 - y1) * b)],
                       fill=colour, width=width)
            pos += step
            run += step
            if run >= (dash if on else gap) - 1e-9:
                run, on = 0.0, not on


def canvas():
    im = Image.new('RGBA', (SIZE * K, SIZE * K), (0, 0, 0, 0))
    return im, ImageDraw.Draw(im)


def scaled(pts):
    return [(x * K, y * K) for x, y in pts]


def dot(d, x, y, r, colour):
    d.ellipse([(x - r) * K, (y - r) * K, (x + r) * K, (y + r) * K], fill=colour)


def done(im, path):
    im.resize((SIZE, SIZE), Image.LANCZOS).save(path)
    print('wrote', path)


def boundary_curve(path):
    im, d = canvas()
    dashed(d, scaled([(40, 10), (118, 10), (118, 118), (10, 118), (10, 40)]), 6 * K, 13 * K, 8 * K, RED)
    line = scaled([(32, 74), (32, 48), (50, 28), (100, 28), (100, 100), (32, 100), (32, 74)])
    d.line(line, fill=GREEN, width=12 * K, joint='curve')
    for x, y in line[1:-1]:
        d.ellipse([x - 6 * K, y - 6 * K, x + 6 * K, y + 6 * K], fill=GREEN)
    dot(d, 32, 76, 10, ORANGE)
    done(im, path)


def longest_edge(path):
    im, d = canvas()
    fence = [(10, 118), (118, 118), (104, 30), (46, 12), (18, 50)]
    dashed(d, scaled(fence), 6 * K, 13 * K, 8 * K, RED)
    d.line(scaled([(22, 101), (106, 101)]), fill=GREEN, width=12 * K)
    dot(d, 22, 101, 10, ORANGE)
    dot(d, 106, 101, 10, ORANGE)
    done(im, path)


def tram_pass_here(path):
    im, d = canvas()
    for x in (10, 34, 94, 118):
        for y in range(10, 118, 12):
            d.line(scaled([(x, y), (x, y + 6)]), fill=GREY, width=5 * K)
    d.line(scaled([(64, 58), (64, 120)]), fill=ORANGE, width=12 * K)
    d.line(scaled([(64, 6), (64, 30)]), fill=GREEN, width=12 * K)
    d.polygon(scaled([(44, 28), (84, 28), (64, 54)]), fill=GREEN)
    done(im, path)


def draw_straight(source, path):
    """ABDraw.png with its blue line taken out and a straight one drawn from the pencil's tip."""
    im = Image.open(source).convert('RGBA')
    w, h = im.size
    px = im.load()
    blue = (3, 149, 193)
    taken = set()
    for y in range(h):
        for x in range(w):
            r, g, b, a = px[x, y]
            on_pencil = x < 0.53 * w and y < 0.39 * h  # the pencil's band under its rubber is blue too
            if a > 0 and b > r + 50 and b > g + 10 and not on_pencil:  # the line, and its anti-aliased edge
                taken.add((x, y))
    # Each pixel taken is made the mean of the ones round it (premultiplied), a ring at a time from the line's edges:
    # over the background that is clear, across the pencil's shadow it is the shadow, so no gap is left in it.
    while taken:
        ring = {}
        for (x, y) in taken:
            near = [(x + dx, y + dy) for dx in (-1, 0, 1) for dy in (-1, 0, 1)
                    if (dx or dy) and 0 <= x + dx < w and 0 <= y + dy < h and (x + dx, y + dy) not in taken]
            if not near:
                continue
            a = sum(px[q][3] for q in near) / len(near)
            if a < 1:
                ring[(x, y)] = (0, 0, 0, 0)
            else:
                ring[(x, y)] = tuple(int(round(sum(px[q][i] * px[q][3] for q in near) / (a * len(near))))
                                     for i in range(3)) + (int(round(a)),)
        if not ring:
            break
        for q, c in ring.items():
            px[q] = c
        taken -= ring.keys()
    big = im.resize((w * K, h * K), Image.LANCZOS)
    d = ImageDraw.Draw(big)
    tip_x, tip_y = 19 * w / 90, 72 * h / 90  # the pencil's tip in the 90 px picture
    d.line([(tip_x * K, tip_y * K), (w * 0.92 * K, tip_y * K)], fill=blue + (255,), width=int(2.2 * w / 90 * K))
    big.resize((w, h), Image.LANCZOS).save(path)
    print('wrote', path)


if __name__ == '__main__':
    here = os.path.dirname(os.path.abspath(__file__))
    icons = os.path.join(here, '..', 'Shared', 'AgOpenWeb.RemoteServer', 'wwwroot', 'icons')
    out = sys.argv[1] if len(sys.argv) > 1 else icons
    boundary_curve(os.path.join(out, 'ABTrackBoundaryCurve.png'))
    longest_edge(os.path.join(out, 'ABTrackLongestEdge.png'))
    tram_pass_here(os.path.join(out, 'TramPassHere.png'))
    draw_straight(os.path.join(icons, 'ABDraw.png'), os.path.join(out, 'ABDrawStraight.png'))
