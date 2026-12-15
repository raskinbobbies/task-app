"""Draws the Task mark and writes the app and tray .ico files (and the SVG masters).

The mark: a dot and a short line, "this one, then the next". The app icon puts it in white on a cobalt rounded
square; the tray icons are the glyph alone, light (for a dark taskbar) and dark (for a light taskbar), plus a "reading" (accent
dot) and a "paused" (two amber bars) variant of each.
Each size is drawn on its own pixel grid at 8x and downsampled, so 16 and 20 px stay crisp.

usage: python make_icons.py <out-dir>      (needs Pillow)
"""
import io
import struct
import sys

from PIL import Image, ImageDraw

COBALT = (37, 99, 235, 255)     # Light.Accent #2563EB
INK = (27, 27, 27, 255)         # Light.Ink #1B1B1B
WHITE = (255, 255, 255, 255)    # Light.AccentInk #FFFFFF
SS = 8  # supersampling

# Glyph on a 16-unit grid: dot (x, y, r) and bar (x0, y0, x1, y1, radius). Tuned so 16 px lands on whole pixels.
GLYPH_DOT = (4.5, 8, 3.25)
GLYPH_BAR = (9.5, 6.75, 15, 9.25, 1.25)

# The same glyph inside the app tile (16-unit grid, tile fills it).
TILE_RADIUS = 3.75
TILE_DOT = (5.75, 8, 2.5)
TILE_BAR = (9.5, 7, 12.75, 9, 1)


def draw_glyph(d, unit, dot, bar, colour):
    x, y, r = dot
    d.ellipse([(x - r) * unit, (y - r) * unit, (x + r) * unit, (y + r) * unit], fill=colour)
    x0, y0, x1, y1, br = bar
    d.rounded_rectangle([x0 * unit, y0 * unit, x1 * unit, y1 * unit], radius=br * unit, fill=colour)


# Tray states: the glyph plus a badge in the bottom-right corner (the reading dot has a clear ring so it never touches the bar).
# Reading: a solid accent dot (moss on a light taskbar, the dark theme's accent on a dark one). Paused: two bars in the
# nudge amber (the same colours the app's tokens give Light.Nudge and Dark.Nudge).
BADGE = (13, 13.2, 2.1)
BADGE_RING = 2.6
PAUSE_BARS = [(11.4, 10.8, 12.5, 15.4), (13.7, 10.8, 14.8, 15.4)]
ACCENT = {"tray-light": (110, 160, 255, 255), "tray-dark": COBALT}      # Dark.Accent #6EA0FF / Light.Accent
NUDGE = {"tray-light": (242, 193, 102, 255), "tray-dark": (138, 90, 18, 255)}  # Dark.Nudge #F2C166 / Light.Nudge #8A5A12


def draw_badge(d, unit, base, state):
    x, y, r = BADGE
    if state == "reading":
        d.ellipse([(x - r) * unit, (y - r) * unit, (x + r) * unit, (y + r) * unit], fill=ACCENT[base])
    else:
        for x0, y0, x1, y1 in PAUSE_BARS:
            d.rounded_rectangle([x0 * unit, y0 * unit, x1 * unit, y1 * unit], radius=0.4 * unit, fill=NUDGE[base])


def render(size, kind):
    big = size * SS
    img = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    unit = big / 16
    if kind == "app":
        d.rounded_rectangle([0, 0, big - 1, big - 1], radius=TILE_RADIUS * unit, fill=COBALT)
        draw_glyph(d, unit, TILE_DOT, TILE_BAR, WHITE)
    else:
        base, _, state = kind.partition("+")
        draw_glyph(d, unit, GLYPH_DOT, GLYPH_BAR, WHITE if base == "tray-light" else INK)
        if state == "reading":
            # Erasing needs the pixels themselves, not a paint over them: draw the ring on its own layer and clear it.
            ring = Image.new("L", (big, big), 255)
            ImageDraw.Draw(ring).ellipse([(BADGE[0] - BADGE_RING) * unit, (BADGE[1] - BADGE_RING) * unit,
                                          (BADGE[0] + BADGE_RING) * unit, (BADGE[1] + BADGE_RING) * unit], fill=0)
            alpha = img.getchannel("A")
            img.putalpha(Image.composite(alpha, Image.new("L", (big, big), 0), ring))
        if state:
            draw_badge(ImageDraw.Draw(img), unit, base, state)
    return img.resize((size, size), Image.LANCZOS)


def write_ico(path, images):
    """ICO with PNG-compressed entries (Vista+), one per size."""
    blobs = []
    for img in images:
        buf = io.BytesIO()
        img.save(buf, format="PNG")
        blobs.append(buf.getvalue())
    header = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries = b""
    for img, blob in zip(images, blobs):
        w = img.width if img.width < 256 else 0
        entries += struct.pack("<BBBBHHII", w, w, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
    with open(path, "wb") as f:
        f.write(header + entries + b"".join(blobs))


def svg(kind):
    def glyph(dot, bar, colour):
        x, y, r = dot
        x0, y0, x1, y1, br = bar
        return (f'<circle cx="{x}" cy="{y}" r="{r}" fill="{colour}"/>'
                f'<rect x="{x0}" y="{y0}" width="{x1 - x0}" height="{y1 - y0}" rx="{br}" fill="{colour}"/>')
    hexc = lambda c: "#%02X%02X%02X" % c[:3]
    if kind == "app":
        body = (f'<rect width="16" height="16" rx="{TILE_RADIUS}" fill="{hexc(COBALT)}"/>'
                + glyph(TILE_DOT, TILE_BAR, hexc(WHITE)))
    else:
        body = glyph(GLYPH_DOT, GLYPH_BAR, "currentColor")
    return f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16">{body}</svg>\n'


def main():
    out = sys.argv[1]
    app_sizes = [16, 20, 24, 32, 48, 256]
    tray_sizes = [16, 20, 24, 32, 48]
    write_ico(f"{out}/Task.ico", [render(s, "app") for s in app_sizes])
    write_ico(f"{out}/Tray-Light.ico", [render(s, "tray-light") for s in tray_sizes])
    write_ico(f"{out}/Tray-Dark.ico", [render(s, "tray-dark") for s in tray_sizes])
    for state in ("reading", "paused"):
        name = state.capitalize()
        write_ico(f"{out}/Tray-Light-{name}.ico", [render(s, f"tray-light+{state}") for s in tray_sizes])
        write_ico(f"{out}/Tray-Dark-{name}.ico", [render(s, f"tray-dark+{state}") for s in tray_sizes])
    render(256, "app").save(f"{out}/Task-256.png")
    with open(f"{out}/mark.svg", "w", newline="\n") as f:
        f.write(svg("app"))
    with open(f"{out}/mark-glyph.svg", "w", newline="\n") as f:
        f.write(svg("glyph"))


if __name__ == "__main__":
    main()
