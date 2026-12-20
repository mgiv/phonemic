#!/usr/bin/env python3
"""Generate the PNG icons used by iOS home screen and the web manifest."""
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "static"
SIZE = 1024
BG = "#131a23"
ACCENT = "#3ddc97"
GLYPH = "#3ddc97"

image = Image.new("RGB", (SIZE, SIZE), BG)
draw = ImageDraw.Draw(image)

# Flat microphone mark. iOS applies its own rounded mask, so the PNG stays square.
draw.rounded_rectangle((392, 190, 632, 566), radius=120, fill=GLYPH)
draw.arc((276, 302, 748, 704), start=0, end=180, fill=GLYPH, width=74)
draw.line((276, 500, 276, 552), fill=GLYPH, width=74)
draw.line((748, 500, 748, 552), fill=GLYPH, width=74)
draw.rounded_rectangle((478, 666, 546, 806), radius=24, fill=GLYPH)
draw.rounded_rectangle((362, 796, 662, 870), radius=37, fill=GLYPH)

for name, size in (
    ("apple-touch-icon.png", 180),
    ("icon-152.png", 152),
    ("icon-167.png", 167),
    ("icon-192.png", 192),
    ("icon-512.png", 512),
):
    image.resize((size, size), Image.Resampling.LANCZOS).save(OUT / name, optimize=True)
    print(f"{OUT / name}: {size}x{size}")
