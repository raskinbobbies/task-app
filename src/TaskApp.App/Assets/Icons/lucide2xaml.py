"""Convert Lucide SVGs (24 grid, stroke only) to WPF path-markup Geometry resources.

usage: python lucide2xaml.py <svg-dir> <key=name> ... > Icons.xaml
Every element becomes explicit-command path markup (M/L/C/A/Z ...), so WPF's parser never has to guess.
"""
import re
import sys
import xml.etree.ElementTree as ET

NUM = r"[-+]?(?:\d*\.\d+|\d+\.?)(?:[eE][-+]?\d+)?"
ARITY = {"M": 2, "L": 2, "H": 1, "V": 1, "C": 6, "S": 4, "Q": 4, "T": 2, "A": 7, "Z": 0}


def fmt(v: float) -> str:
    s = f"{v:.3f}".rstrip("0").rstrip(".")
    return "0" if s in ("-0", "") else s


def tokens(d: str):
    i = 0
    while i < len(d):
        c = d[i]
        if c.isalpha():
            yield c
            i += 1
        elif c in " ,\t\n":
            i += 1
        else:
            m = re.match(NUM, d[i:])
            if not m:
                raise ValueError(f"bad path data at {d[i:]!r}")
            yield m.group(0)
            i += len(m.group(0))


def path(d: str) -> str:
    out, cmd, toks = [], None, list(tokens(d))
    first_rel = bool(toks) and toks[0] == "m"
    if first_rel:
        toks[0] = "M"  # a path's first moveto is absolute even when written lowercase
    i = 0
    while i < len(toks):
        if toks[i][0].isalpha():
            cmd = toks[i]
            i += 1
            if cmd in "Zz":
                out.append("Z")
                continue
        n = ARITY[cmd.upper()]
        args = []
        while len(args) < n:
            t = toks[i]
            if cmd in "Aa" and len(args) in (3, 4) and len(t) > 1 and t[0] in "01" and "." not in t:
                # compact arc flags, e.g. "01" -> 0 1
                args.append(t[0])
                toks[i] = t[1:]
                continue
            args.append(t)
            i += 1
        out.append(cmd + " " + " ".join(fmt(float(a)) for a in args))
        if cmd == "M":
            cmd = "l" if first_rel else "L"
            first_rel = False
        elif cmd == "m":
            cmd = "l"
    return " ".join(out)


def circle(cx, cy, r):
    return f"M {fmt(cx - r)} {fmt(cy)} A {fmt(r)} {fmt(r)} 0 1 0 {fmt(cx + r)} {fmt(cy)} A {fmt(r)} {fmt(r)} 0 1 0 {fmt(cx - r)} {fmt(cy)} Z"


def rect(x, y, w, h, rx):
    if not rx:
        return f"M {fmt(x)} {fmt(y)} H {fmt(x + w)} V {fmt(y + h)} H {fmt(x)} Z"
    r = rx
    return (f"M {fmt(x + r)} {fmt(y)} H {fmt(x + w - r)} A {fmt(r)} {fmt(r)} 0 0 1 {fmt(x + w)} {fmt(y + r)} "
            f"V {fmt(y + h - r)} A {fmt(r)} {fmt(r)} 0 0 1 {fmt(x + w - r)} {fmt(y + h)} H {fmt(x + r)} "
            f"A {fmt(r)} {fmt(r)} 0 0 1 {fmt(x)} {fmt(y + h - r)} V {fmt(y + r)} A {fmt(r)} {fmt(r)} 0 0 1 {fmt(x + r)} {fmt(y)} Z")


def element(el) -> str:
    tag = el.tag.split("}")[-1]
    a = {k: v for k, v in el.attrib.items()}
    f = lambda k, default=0.0: float(a.get(k, default))
    if tag == "path":
        return path(a["d"])
    if tag == "circle":
        return circle(f("cx"), f("cy"), f("r"))
    if tag == "line":
        return f"M {fmt(f('x1'))} {fmt(f('y1'))} L {fmt(f('x2'))} {fmt(f('y2'))}"
    if tag in ("polyline", "polygon"):
        pts = [fmt(float(p)) for p in re.findall(NUM, a["points"])]
        pairs = [f"{pts[i]} {pts[i + 1]}" for i in range(0, len(pts), 2)]
        s = "M " + pairs[0] + "".join(" L " + p for p in pairs[1:])
        return s + (" Z" if tag == "polygon" else "")
    if tag == "rect":
        return rect(f("x"), f("y"), f("width"), f("height"), f("rx", a.get("ry", 0)))
    raise ValueError(f"unsupported element {tag}")


def main():
    src, pairs = sys.argv[1], sys.argv[2:]
    for pair in pairs:
        key, name = pair.split("=")
        root = ET.parse(f"{src}/{name}.svg").getroot()
        data = " ".join(element(el) for el in root)
        print(f'    <!-- lucide: {name} -->')
        print(f'    <PathGeometry x:Key="Icon.{key}" Figures="{data}"/>')


if __name__ == "__main__":
    main()
