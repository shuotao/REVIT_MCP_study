#!/usr/bin/env python3
"""Draw a plan_data.json back onto the PDF page it was read from, before anything is built.

    python -I plan_data_overlay.py plan_data.json plan.pdf --out overlay.png
    python -I plan_data_overlay.py --selftest

The JSON must carry ``pdf_calibration``: two grid intersections, each with its position on
the PDF page (PDF points, origin top-left, y down -- what PyMuPDF reports) and in the model
(mm, origin at the plan's grid origin, y up). From those two pairs the script derives a
similarity transform (scale + rotation + translation) and prints the implied drawing scale,
so a wrong calibration shows up as "1:97" instead of "1:100" before anyone looks at lines.

What is drawn is the JSON as written (no snapping), so the picture shows what the AI read:
wall bodies in red, centre lines dark red, inferred items orange, grids blue, columns
magenta, openings green, rooms labelled, floors outlined.

Vector PDFs get an automatic check as well: for every wall, both faces (centre line +/- half
the thickness) are compared with the line segments actually drawn on the page. A face is
"found" when a drawn segment runs parallel to it (within 2 degrees), overlaps it along its
length, and lies within --tol mm (model units, default 30). Walls with no face found are
listed as suspects. Scanned PDFs have no vector lines; the script says so and the overlay
picture is the only check. Method: domain/pdf-plan-to-model.md.

Requires PyMuPDF (``pip install pymupdf``). Reads files only; writes only --out.
"""
from __future__ import annotations

import argparse
import cmath
import json
import math
import os
import sys
import tempfile

try:
    import pymupdf
except ImportError:  # pragma: no cover - environment message
    sys.stderr.write("PyMuPDF is required: pip install pymupdf\n")
    sys.exit(2)

PT_PER_MM_PAPER = 72.0 / 25.4

RED = (0.85, 0.1, 0.1)
DARK_RED = (0.55, 0.0, 0.0)
ORANGE = (1.0, 0.55, 0.0)
BLUE = (0.1, 0.35, 0.9)
MAGENTA = (0.75, 0.0, 0.75)
GREEN = (0.0, 0.6, 0.2)
GREY = (0.35, 0.35, 0.35)


# ---------------------------------------------------------------- transform

class Calibration:
    """model (mm, y up)  <->  page (pt, y down), as one complex similarity w = a*z + b."""

    def __init__(self, pairs):
        if len(pairs) != 2:
            raise ValueError("pdf_calibration.points needs exactly two {pdf, model} pairs")
        (p1, m1), (p2, m2) = pairs
        w1, w2 = complex(p1[0], -p1[1]), complex(p2[0], -p2[1])
        z1, z2 = complex(m1[0], m1[1]), complex(m2[0], m2[1])
        if abs(z2 - z1) < 1e-9:
            raise ValueError("the two calibration points are the same model point")
        self.a = (w2 - w1) / (z2 - z1)
        self.b = w1 - self.a * z1

    def to_page(self, x, y):
        w = self.a * complex(x, y) + self.b
        return (w.real, -w.imag)

    def to_model(self, px, py):
        z = (complex(px, -py) - self.b) / self.a
        return (z.real, z.imag)

    @property
    def pt_per_mm(self):
        return abs(self.a)

    @property
    def scale_denominator(self):
        # 1 model mm -> pt_per_mm points on paper -> pt_per_mm / PT_PER_MM_PAPER paper mm
        return PT_PER_MM_PAPER / self.pt_per_mm

    @property
    def rotation_deg(self):
        return math.degrees(cmath.phase(self.a))


def read_calibration(data):
    cal = data.get("pdf_calibration")
    if not isinstance(cal, dict):
        raise ValueError("plan_data has no pdf_calibration object")
    pts = cal.get("points") or []
    pairs = [(p["pdf"], p["model"]) for p in pts]
    return Calibration(pairs), int(cal.get("page") or 1)


# ---------------------------------------------------------------- geometry helpers

def offset_line(p1, p2, d):
    dx, dy = p2[0] - p1[0], p2[1] - p1[1]
    length = math.hypot(dx, dy)
    nx, ny = -dy / length, dx / length
    return (p1[0] + nx * d, p1[1] + ny * d), (p2[0] + nx * d, p2[1] + ny * d)


def page_segments(page, cal):
    """Every straight segment drawn on the page, converted to model mm."""
    segs = []
    for drawing in page.get_drawings():
        for item in drawing.get("items", []):
            kind = item[0]
            if kind == "l":
                a, b = item[1], item[2]
                segs.append((cal.to_model(a.x, a.y), cal.to_model(b.x, b.y)))
            elif kind == "re":
                r = item[1]
                corners = [(r.x0, r.y0), (r.x1, r.y0), (r.x1, r.y1), (r.x0, r.y1)]
                for i in range(4):
                    a, b = corners[i], corners[(i + 1) % 4]
                    segs.append((cal.to_model(*a), cal.to_model(*b)))
            elif kind == "qu":
                q = item[1]
                corners = [q.ul, q.ur, q.lr, q.ll]
                for i in range(4):
                    a, b = corners[i], corners[(i + 1) % 4]
                    segs.append((cal.to_model(a.x, a.y), cal.to_model(b.x, b.y)))
    return [s for s in segs if math.hypot(s[1][0] - s[0][0], s[1][1] - s[0][1]) > 1.0]


def face_distance(face, segs, max_angle_deg=2.0):
    """Smallest perpendicular distance from a wall face to a parallel, overlapping drawn segment."""
    (ax, ay), (bx, by) = face
    fx, fy = bx - ax, by - ay
    flen = math.hypot(fx, fy)
    ux, uy = fx / flen, fy / flen
    best = None
    for (sx1, sy1), (sx2, sy2) in segs:
        dx, dy = sx2 - sx1, sy2 - sy1
        slen = math.hypot(dx, dy)
        cross = abs(ux * dy - uy * dx) / slen
        if cross > math.sin(math.radians(max_angle_deg)):
            continue
        t1 = (sx1 - ax) * ux + (sy1 - ay) * uy
        t2 = (sx2 - ax) * ux + (sy2 - ay) * uy
        if max(t1, t2) < 0 or min(t1, t2) > flen:
            continue  # no overlap along the face
        mx, my = (sx1 + sx2) / 2, (sy1 + sy2) / 2
        d = abs((mx - ax) * uy - (my - ay) * ux)
        if best is None or d < best:
            best = d
    return best


def check_walls(data, segs, tol):
    rows = []
    for w in data.get("walls") or []:
        p1, p2 = w.get("p1"), w.get("p2")
        if not p1 or not p2 or math.hypot(p2[0] - p1[0], p2[1] - p1[1]) < 1:
            continue
        t = w.get("thickness_mm")
        faces = [offset_line(p1, p2, t / 2), offset_line(p1, p2, -t / 2)] if t else [(tuple(p1), tuple(p2))]
        dists = [face_distance(f, segs) for f in faces]
        found = [d for d in dists if d is not None and d <= tol]
        rows.append({
            "id": w.get("id"),
            "faces": len(faces),
            "found": len(found),
            "nearest_mm": [None if d is None else round(d, 1) for d in dists],
        })
    return rows


# ---------------------------------------------------------------- drawing

def font_for(text):
    """Built-in Helvetica for plain ASCII; the CJK font only when the text needs it (it spaces Latin wide)."""
    return "china-t" if any(ord(ch) > 127 for ch in text) else "helv"


def draw(page, data, cal, suspects=()):
    def P(pt):
        return pymupdf.Point(*cal.to_page(pt[0], pt[1]))

    s = cal.pt_per_mm
    for f in data.get("floors") or []:
        ring = f.get("boundary") or []
        if len(ring) >= 3:
            page.draw_polyline([P(p) for p in ring] + [P(ring[0])], color=GREY, width=0.6, dashes="[4 2] 0")
    for g in data.get("grids") or []:
        a, b = P(g["p1"]), P(g["p2"])
        page.draw_line(a, b, color=BLUE, width=0.5, dashes="[6 2 1 2] 0")
        if g.get("name"):
            page.insert_text(a + (2, -2), str(g["name"]), fontsize=8, color=BLUE)
    for w in data.get("walls") or []:
        color = ORANGE if w.get("inferred") else RED
        t = w.get("thickness_mm") or 0
        a, b = P(w["p1"]), P(w["p2"])
        if t:
            page.draw_line(a, b, color=color, width=max(t * s, 0.5), stroke_opacity=0.35)
        page.draw_line(a, b, color=DARK_RED if not w.get("inferred") else ORANGE, width=0.6)
        mid = pymupdf.Point((a.x + b.x) / 2, (a.y + b.y) / 2)
        if w.get("id") in suspects:
            page.draw_line(a, b, color=(1.0, 0.85, 0.0), width=max(t * s, 0.5) + 6, stroke_opacity=0.45)
            page.insert_text(mid + (2, 10), "no face on drawing", fontsize=6, color=(0.7, 0.4, 0.0))
        page.insert_text(mid + (2, -2), str(w.get("id", "")), fontsize=6, color=DARK_RED)
    for c in data.get("columns") or []:
        x, y = c["center"]
        hw = (c.get("width_mm") or 400) / 2
        hd = (c.get("depth_mm") or c.get("width_mm") or 400) / 2
        rot = math.radians(c.get("rotation_deg") or 0)
        cr, sr = math.cos(rot), math.sin(rot)
        local = [(-hw, -hd), (hw, -hd), (hw, hd), (-hw, hd)]
        corners = [P((x + u * cr - v * sr, y + u * sr + v * cr)) for u, v in local]
        page.draw_polyline(corners + [corners[0]], color=MAGENTA, width=0.8)
    walls = {w.get("id"): w for w in data.get("walls") or []}
    for o in data.get("openings") or []:
        host = walls.get(o.get("host_wall"))
        if not host:
            continue
        p1, p2 = host["p1"], host["p2"]
        length = math.hypot(p2[0] - p1[0], p2[1] - p1[1]) or 1
        ux, uy = (p2[0] - p1[0]) / length, (p2[1] - p1[1]) / length
        off = o.get("offset_from_p1_mm") or 0
        half = (o.get("width_mm") or 0) / 2
        c = (p1[0] + ux * off, p1[1] + uy * off)
        color = ORANGE if o.get("inferred") else GREEN
        if half:
            page.draw_line(P((c[0] - ux * half, c[1] - uy * half)), P((c[0] + ux * half, c[1] + uy * half)), color=color, width=2.0)
        page.draw_circle(P(c), 2.0, color=color, width=0.8)
        page.insert_text(P(c) + (3, 8), str(o.get("id", "")), fontsize=6, color=color)
    for r in data.get("rooms") or []:
        label = (r.get("name") or "") + (" " + str(r["number"]) if r.get("number") else "")
        page.insert_text(P(r["center"]), label, fontsize=8, color=GREEN, fontname=font_for(label))


def legend(page, lines):
    y = 14
    for line in lines:
        page.insert_text((10, y), line, fontsize=7, color=(0, 0, 0), fontname=font_for(line))
        y += 9


# ---------------------------------------------------------------- main

def run(json_path, pdf_path, out_path, page_no=None, dpi=150, tol=30.0):
    with open(json_path, encoding="utf-8-sig") as fh:
        data = json.load(fh)
    cal, cal_page = read_calibration(data)
    page_no = page_no or cal_page

    doc = pymupdf.open(pdf_path)
    if not 1 <= page_no <= doc.page_count:
        raise ValueError(f"page {page_no} out of range (PDF has {doc.page_count})")
    page = doc[page_no - 1]

    segs = page_segments(page, cal)
    rows = check_walls(data, segs, tol) if segs else []
    suspects = [r for r in rows if r["found"] == 0]

    summary = [
        f"plan_data overlay  page {page_no}  scale 1:{cal.scale_denominator:.1f}  rotation {cal.rotation_deg:.2f} deg",
        f"vector segments on page: {len(segs)}",
    ]
    if segs:
        summary.append(f"walls checked: {len(rows)}  no face within {tol:g} mm: {len(suspects)}"
                       + (" -> " + ", ".join(str(r['id']) for r in suspects) if suspects else ""))
    else:
        summary.append("no vector lines (scanned page?): automatic wall check skipped, compare the picture by eye")
    for c in data.get("conflicts") or []:
        summary.append("conflict: " + str(c))

    draw(page, data, cal, {r["id"] for r in suspects})
    legend(page, summary)
    page.get_pixmap(dpi=dpi).save(out_path)
    doc.close()

    result = {
        "out": os.path.abspath(out_path),
        "page": page_no,
        "scale": f"1:{cal.scale_denominator:.1f}",
        "rotation_deg": round(cal.rotation_deg, 3),
        "vector_segments": len(segs),
        "walls": rows,
        "suspects": [r["id"] for r in suspects],
    }
    return result


def selftest():
    """Differential test on a synthetic 1:100 vector plan: a correct JSON passes, a shifted wall is caught."""
    tmp = tempfile.mkdtemp(prefix="plan_overlay_selftest_")
    pdf = os.path.join(tmp, "plan.pdf")
    # 1:100 on paper: 1 model mm = 0.01 paper mm = 0.0283465 pt. Origin (grid A/1) at page (100, 700).
    k = PT_PER_MM_PAPER / 100.0
    ox, oy = 100.0, 700.0

    def pg(x, y):
        return (ox + x * k, oy - y * k)

    doc = pymupdf.open()
    page = doc.new_page(width=842, height=842)
    # 6000 x 4000 box, 200 thick walls: draw outer face loop and inner face loop
    for d in (100, -100):
        ring = [(-d, -d), (6000 + d, -d), (6000 + d, 4000 + d), (-d, 4000 + d)]
        pts = [pymupdf.Point(*pg(*p)) for p in ring]
        page.draw_polyline(pts + [pts[0]], color=(0, 0, 0), width=0.3)
    doc.save(pdf)
    doc.close()

    base = {
        "units": "mm",
        "pdf_calibration": {"page": 1, "points": [
            {"pdf": list(pg(0, 0)), "model": [0, 0]},
            {"pdf": list(pg(6000, 0)), "model": [6000, 0]},
        ]},
        "walls": [
            {"id": "W1", "thickness_mm": 200, "p1": [0, 0], "p2": [6000, 0]},
            {"id": "W2", "thickness_mm": 200, "p1": [6000, 0], "p2": [6000, 4000]},
            {"id": "W3", "thickness_mm": 200, "p1": [6000, 4000], "p2": [0, 4000]},
            {"id": "W4", "thickness_mm": 200, "p1": [0, 4000], "p2": [0, 0]},
        ],
    }
    good = os.path.join(tmp, "good.json")
    bad = os.path.join(tmp, "bad.json")
    with open(good, "w", encoding="utf-8") as fh:
        json.dump(base, fh)
    shifted = json.loads(json.dumps(base))
    shifted["walls"][0]["p1"] = [0, 500]
    shifted["walls"][0]["p2"] = [6000, 500]
    with open(bad, "w", encoding="utf-8") as fh:
        json.dump(shifted, fh)

    failures = []

    def check(label, cond):
        print(("PASS  " if cond else "FAIL  ") + label)
        if not cond:
            failures.append(label)

    cal = Calibration([(pg(0, 0), (0, 0)), (pg(6000, 0), (6000, 0))])
    check("scale reads 1:100", abs(cal.scale_denominator - 100.0) < 0.01)
    # 8000 mm at 1:100 = 80 paper mm = 226.77 pt above the origin
    px, py = cal.to_page(10000, 8000)
    check("model (10000, 8000) -> page (383.46, 473.23)", abs(px - 383.46) < 0.01 and abs(py - 473.23) < 0.01)
    mx, my = cal.to_model(px, py)
    check("page -> model round trip", abs(mx - 10000) < 1e-6 and abs(my - 8000) < 1e-6)

    r_good = run(good, pdf, os.path.join(tmp, "good.png"))
    check("correct JSON: every wall has both faces on the drawing",
          all(r["found"] == 2 for r in r_good["walls"]) and not r_good["suspects"])
    r_bad = run(bad, pdf, os.path.join(tmp, "bad.png"))
    check("W1 shifted 500 mm is flagged", r_bad["suspects"] == ["W1"])
    check("overlay PNG written", os.path.getsize(os.path.join(tmp, "good.png")) > 1000)

    print(f"selftest: {'PASS' if not failures else 'FAIL'}  (files in {tmp})")
    return 0 if not failures else 1


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("json", nargs="?")
    ap.add_argument("pdf", nargs="?")
    ap.add_argument("--out", help="output PNG path (default: next to the JSON, <name>.overlay.png)")
    ap.add_argument("--page", type=int, help="1-based page number (default: pdf_calibration.page or 1)")
    ap.add_argument("--dpi", type=int, default=150)
    ap.add_argument("--tol", type=float, default=30.0, help="wall-face match tolerance, model mm (default 30)")
    ap.add_argument("--selftest", action="store_true")
    args = ap.parse_args(argv)

    if args.selftest:
        return selftest()
    if not args.json or not args.pdf:
        ap.error("json and pdf are required (or --selftest)")
    out = args.out or os.path.splitext(args.json)[0] + ".overlay.png"
    result = run(args.json, args.pdf, out, args.page, args.dpi, args.tol)
    print(json.dumps(result, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
