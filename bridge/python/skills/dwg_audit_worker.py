"""DWG import audit worker: compare raw DXF/DWG geometry with what the DWG import tools built in Revit.

Usage:  py -3 dwg_audit_worker.py <input.json>
Input : JSON written by DwgAuditExecutor.cs (contract below, "schema": 1)
Output: one JSON object on stdout, ASCII-escaped (the Revit side reads the pipe with a
        non-UTF-8 default); exit 0 = audited, 3 = an audited kind compared 0 items,
        4 = the CAD link looks misaligned (per-item issues withheld),
        1 = error (unreadable input, missing CAD file, ezdxf missing).
        With outputDir set, every issue is also a row of <outputDir>/issues.csv with a blank
        verdict column for a person to fill in.

This extractor is deliberately independent of DwgColumnExecutor / DwgBeamExecutor /
GridFromDwg: it reads raw DXF entities with ezdxf and uses its own shape rules
(minimum-area rectangle + fill ratio), so a mistake in the import tools does not
reappear here and cancel itself out. Do not import or port their extraction code.

Input contract (schema 1):
  cadPath       DXF/DWG on disk (DWG needs ODA File Converter)
  unitScaleMm   mm per drawing unit, or null to derive from $INSUNITS
  outputDir     folder for issues.csv, or null to write no sheet
  transform     {originMm, basisX, basisY, basisZ}: drawing (mm) -> Revit internal (mm)
  layers        {column?, beam?, grid?, columnText?, beamText?, gridText?}
  revit.columns [{id, x, y, b, h, rotationDeg, typeName, familyName}]  (mm, deg)
"""
import csv
import json
import math
import os
import sys

SCHEMA = 1
TOL = 50.0            # pairing radius, mm
EXACT = 5.0           # "match" vs "offset", mm
SIZE_TOL = 6.0        # section size tolerance, mm (import tools quantize to 5 mm)
ANG_TOL = 2.0         # orientation tolerance, deg
RECT_FILL = 0.9       # polygon area / min-area rectangle >= this -> rectangular (allows chamfers)
COL_MIN, COL_MAX = 100.0, 3000.0
INSUNITS_MM = {1: 25.4, 2: 304.8, 4: 1.0, 5: 10.0, 6: 1000.0, 14: 100.0}


class AuditError(Exception):
    pass


# ---------------------------------------------------------------- geometry
def _hull(pts):
    pts = sorted(set(pts))
    if len(pts) < 3:
        return pts

    def cross(o, a, b):
        return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])
    lower, upper = [], []
    for p in pts:
        while len(lower) >= 2 and cross(lower[-2], lower[-1], p) <= 0:
            lower.pop()
        lower.append(p)
    for p in reversed(pts):
        while len(upper) >= 2 and cross(upper[-2], upper[-1], p) <= 0:
            upper.pop()
        upper.append(p)
    return lower[:-1] + upper[:-1]


def _area(pts):
    s = 0.0
    for i in range(len(pts)):
        x1, y1 = pts[i]
        x2, y2 = pts[(i + 1) % len(pts)]
        s += x1 * y2 - x2 * y1
    return abs(s) / 2.0


def _dedup_ring(pts, eps=1e-6):
    out = []
    for p in pts:
        if not out or abs(p[0] - out[-1][0]) > eps or abs(p[1] - out[-1][1]) > eps:
            out.append(p)
    if len(out) > 1 and abs(out[0][0] - out[-1][0]) <= eps and abs(out[0][1] - out[-1][1]) <= eps:
        out.pop()
    return out


def classify_polygon(pts):
    """Closed polygon (mm) -> {shape: rect|non_rect, cx, cy, l1, l2, angle} or None if degenerate.

    l1 runs along `angle` (deg, 0..180), l2 perpendicular to it.
    """
    pts = _dedup_ring([(float(x), float(y)) for x, y in pts])
    hull = _hull(pts)
    if len(hull) < 3 or _area(pts) <= 0:
        return None
    best = None
    for i in range(len(hull)):
        x1, y1 = hull[i]
        x2, y2 = hull[(i + 1) % len(hull)]
        L = math.hypot(x2 - x1, y2 - y1)
        if L == 0:
            continue
        ux, uy = (x2 - x1) / L, (y2 - y1) / L
        us = [px * ux + py * uy for px, py in hull]
        vs = [-px * uy + py * ux for px, py in hull]
        a = (max(us) - min(us)) * (max(vs) - min(vs))
        if best is None or a < best[0] - 1e-9:
            best = (a, ux, uy, min(us), max(us), min(vs), max(vs))
    a, ux, uy, u0, u1, v0, v1 = best
    if a <= 0:
        return None
    um, vm = (u0 + u1) / 2.0, (v0 + v1) / 2.0
    ang = math.degrees(math.atan2(uy, ux)) % 180.0
    return {
        "shape": "rect" if _area(pts) / a >= RECT_FILL else "non_rect",
        "cx": um * ux - vm * uy, "cy": um * uy + vm * ux,
        "l1": u1 - u0, "l2": v1 - v0, "angle": ang,
    }


def _ang_diff(a, period):
    d = (a % period + period) % period
    return min(d, period - d)


def _close(a, b):
    return abs(a - b) <= SIZE_TOL


def column_shape_status(rect, col):
    """None when the Revit column's section and orientation agree with the DWG rectangle.

    Revit width b runs along the column's local X, rotated by rotationDeg; h is perpendicular.
    Returns rotation_mismatch / swapped / size_mismatch otherwise.
    A square needs no special case: a quarter turn swaps two equal sides, which the
    in-place check accepts before the swapped check is reached.
    """
    l1, l2, a = rect["l1"], rect["l2"], rect["angle"]
    b, h, rot = float(col["b"]), float(col["h"]), float(col.get("rotationDeg") or 0.0)
    d = _ang_diff(a - rot, 180.0)
    if d <= ANG_TOL:
        along_b, along_h = l1, l2
    elif abs(d - 90.0) <= ANG_TOL:
        along_b, along_h = l2, l1
    else:
        return "rotation_mismatch"
    if _close(along_b, b) and _close(along_h, h):
        return None
    if _close(along_b, h) and _close(along_h, b):
        return "swapped"
    return "size_mismatch"


# ---------------------------------------------------------------- DXF reading
class Frame(object):
    """Drawing units -> Revit internal mm."""

    def __init__(self, scale_mm, t):
        self.s = float(scale_mm)
        self.o = [float(v) for v in t.get("originMm", (0, 0, 0))]
        self.bx = [float(v) for v in t.get("basisX", (1, 0, 0))]
        self.by = [float(v) for v in t.get("basisY", (0, 1, 0))]
        self.bz = [float(v) for v in t.get("basisZ", (0, 0, 1))]
        self.len_scale = self.s * math.sqrt(sum(v * v for v in self.bx))

    def pt(self, p):
        x, y = p[0] * self.s, p[1] * self.s
        z = (p[2] if len(p) > 2 else 0.0) * self.s
        return (self.o[0] + self.bx[0] * x + self.by[0] * y + self.bz[0] * z,
                self.o[1] + self.bx[1] * x + self.by[1] * y + self.bz[1] * z)


def read_cad(path):
    try:
        import ezdxf
    except Exception as e:
        raise AuditError("ezdxf is not installed for %s (%s: %s); run: py -3 -m pip install ezdxf"
                         % (sys.executable, type(e).__name__, e))
    if not os.path.exists(path):
        raise AuditError("CAD file not found: %s" % path)
    try:
        if path.lower().endswith(".dwg"):
            from ezdxf.addons import odafc
            return odafc.readfile(path)
        return ezdxf.readfile(path)
    except Exception as e:
        raise AuditError("cannot read CAD file %s (%s: %s); DWG needs ODA File Converter"
                         % (path, type(e).__name__, e))


def _line_loops(segments):
    """segments: [(p, q, handle)] in mm -> (loops [(pts, handles)], open_components)."""
    def key(p):
        return (int(round(p[0])), int(round(p[1])))
    adj, pos = {}, {}
    for idx, (p, q, _) in enumerate(segments):
        for a in (p, q):
            pos.setdefault(key(a), a)
        adj.setdefault(key(p), []).append((key(q), idx))
        adj.setdefault(key(q), []).append((key(p), idx))
    seen, loops, open_n = set(), [], 0
    for start in adj:
        if start in seen:
            continue
        comp, stack = [], [start]
        seen.add(start)
        while stack:
            n = stack.pop()
            comp.append(n)
            for m, _ in adj[n]:
                if m not in seen:
                    seen.add(m)
                    stack.append(m)
        edges = set(i for n in comp for _, i in adj[n])
        if len(comp) >= 3 and len(edges) == len(comp) and all(len(adj[n]) == 2 for n in comp):
            ring, prev, cur = [comp[0]], None, comp[0]
            while True:
                nxt = [m for m, _ in adj[cur] if m != prev]
                prev, cur = cur, nxt[0]
                if cur == comp[0]:
                    break
                ring.append(cur)
            loops.append(([pos[n] for n in ring], [segments[i][2] for i in sorted(edges)]))
        else:
            open_n += 1
    return loops, open_n


MAX_BLOCK_DEPTH = 8


def walk(entities, stats, parent_layer=None, parent_handle=None, top=None, depth=0):
    """Yield (entity, effective layer, handle, top-level INSERT handle or None), exploding INSERTs.

    CAD layer rule: block content on layer "0" takes the layer of the INSERT that places it;
    content on any other layer keeps its own. Nested blocks apply the rule at every level.
    Handles of block content are "<insert handle>/<index>" since virtual entities have none.
    """
    for i, e in enumerate(entities):
        own = e.dxf.get("layer", "0")
        lyr = parent_layer if (parent_layer is not None and own == "0") else own
        h = e.dxf.handle if parent_handle is None else "%s/%d" % (parent_handle, i)
        if e.dxftype() == "INSERT":
            for n, a in enumerate(getattr(e, "attribs", ())):   # attribute values live on the INSERT
                own_a = a.dxf.get("layer", "0")
                yield a, (lyr if own_a == "0" else own_a), "%s/a%d" % (h, n), top or h
            if depth >= MAX_BLOCK_DEPTH:
                stats["tooDeepInserts"] += 1
                continue
            try:
                children = list(e.virtual_entities())
            except Exception:
                stats["unreadableInserts"] += 1
                continue
            for item in walk(children, stats, lyr, h, top or h, depth + 1):
                yield item
        else:
            yield e, lyr, h, top


def extract_columns(doc, layer, frame):
    shapes, segments, open_n, other = [], [], 0, 0
    stats = {"tooDeepInserts": 0, "unreadableInserts": 0}
    tops = set()
    for e, lyr, h, top in walk(doc.modelspace(), stats):
        if lyr != layer:
            continue
        if top is not None:
            tops.add(top)
        t = e.dxftype()
        if t == "LWPOLYLINE":
            pts = [frame.pt(v) for v in e.vertices_in_wcs()]
            if e.closed:
                shapes.append(("poly", pts, h))
            else:
                open_n += 1
        elif t == "POLYLINE" and not (e.is_3d_polyline or e.is_poly_face_mesh or e.is_polygon_mesh):
            pts = [frame.pt(v) for v in e.points_in_wcs()]
            if e.is_closed:
                shapes.append(("poly", pts, h))
            else:
                open_n += 1
        elif t == "LINE":
            segments.append((frame.pt(e.dxf.start), frame.pt(e.dxf.end), h))
        elif t == "CIRCLE":
            c = e.ocs().to_wcs(e.dxf.center)
            shapes.append(("circle", (frame.pt(c), 2.0 * e.dxf.radius * frame.len_scale), h))
        else:
            other += 1
    loops, open_lines = _line_loops(segments)
    for pts, hs in loops:
        shapes.append(("poly", pts, ";".join(hs)))
    open_n += open_lines

    cands, excluded = [], {}
    for kind, data, h in shapes:
        if kind == "circle":
            (cx, cy), d = data
            c = {"shape": "circle", "cx": cx, "cy": cy, "l1": d, "l2": d, "angle": 0.0}
        else:
            c = classify_polygon(data)
            if c is None:
                open_n += 1
                continue
        if min(c["l1"], c["l2"]) < COL_MIN or max(c["l1"], c["l2"]) > COL_MAX:
            excluded["size_out_of_range"] = excluded.get("size_out_of_range", 0) + 1
            continue
        c["handle"] = h
        cands.append(c)

    kept, dup = [], 0
    for c in cands:
        if any(k["shape"] == c["shape"] and math.hypot(k["cx"] - c["cx"], k["cy"] - c["cy"]) <= TOL
               for k in kept):
            dup += 1
        else:
            kept.append(c)
    info = {"excluded": excluded, "duplicates": dup, "openGeometry": open_n,
            "otherEntities": other, "blockInserts": len(tops)}
    info.update(stats)
    return kept, info


# ---------------------------------------------------------------- beams
BEAM_MIN_W, BEAM_MAX_W = 100.0, 2500.0
MIN_OVERLAP = 300.0     # a side pair must overlap at least this much, and at least its own width
SINGLE_MIN = 1000.0     # unpaired lines at least this long are reported as single-line beams
DIR_TOL = 0.5           # deg, lines closer than this in direction are treated as parallel
PAR_TOL = 1.0           # deg, DWG vs Revit beam parallelism
JOIN_TOL = 1.0          # mm, collinear pieces closer than this are merged
SAMPLE = 100.0          # mm, centreline coverage sampling step


def collect_segments(doc, layer, frame):
    segs, other = [], 0
    stats = {"tooDeepInserts": 0, "unreadableInserts": 0}
    tops = set()
    for e, lyr, h, top in walk(doc.modelspace(), stats):
        if lyr != layer:
            continue
        if top is not None:
            tops.add(top)
        t = e.dxftype()
        if t == "LINE":
            segs.append((frame.pt(e.dxf.start), frame.pt(e.dxf.end), h))
            continue
        if t == "LWPOLYLINE":
            pts, closed = [frame.pt(v) for v in e.vertices_in_wcs()], e.closed
        elif t == "POLYLINE" and not (e.is_3d_polyline or e.is_poly_face_mesh or e.is_polygon_mesh):
            pts, closed = [frame.pt(v) for v in e.points_in_wcs()], e.is_closed
        else:
            other += 1
            continue
        n = len(pts)
        for i in range(n if closed else n - 1):
            segs.append((pts[i], pts[(i + 1) % n], h))
    segs = [s for s in segs if math.hypot(s[1][0] - s[0][0], s[1][1] - s[0][1]) > 1e-6]
    info = {"otherEntities": other, "blockInserts": len(tops)}
    info.update(stats)
    return segs, info


def _direction_clusters(segs):
    """Group segments whose directions differ by <= DIR_TOL (mod 180), wrapping 180 -> 0."""
    items = sorted((math.degrees(math.atan2(q[1] - p[1], q[0] - p[0])) % 180.0, p, q, h) for p, q, h in segs)
    groups = []
    for it in items:
        if groups and it[0] - groups[-1][-1][0] <= DIR_TOL:
            groups[-1].append(it)
        else:
            groups.append([it])
    if len(groups) > 1 and groups[0][0][0] + 180.0 - groups[-1][-1][0] <= DIR_TOL:
        groups[0] = [(a - 180.0, p, q, h) for a, p, q, h in groups.pop()] + groups[0]
    out = []
    for g in groups:
        ang = math.radians(sum(it[0] for it in g) / len(g))
        d, n = (math.cos(ang), math.sin(ang)), (-math.sin(ang), math.cos(ang))
        lines = []
        for _, p, q, h in g:
            c = (n[0] * (p[0] + q[0]) + n[1] * (p[1] + q[1])) / 2.0
            t0, t1 = sorted((d[0] * p[0] + d[1] * p[1], d[0] * q[0] + d[1] * q[1]))
            lines.append([c, t0, t1, [h]])
        out.append((d, n, lines))
    return out


def _merge_collinear(lines):
    lines = sorted(lines, key=lambda l: (l[0], l[1]))
    groups = []
    for l in lines:
        if groups and abs(l[0] - groups[-1][0][0]) <= JOIN_TOL:
            groups[-1].append(l)
        else:
            groups.append([l])
    out = []
    for g in groups:
        g.sort(key=lambda l: l[1])
        cur = [g[0][0], g[0][1], g[0][2], list(g[0][3])]
        for l in g[1:]:
            if l[1] <= cur[2] + JOIN_TOL:
                cur[2] = max(cur[2], l[2])
                cur[3] += l[3]
            else:
                out.append(cur)
                cur = [l[0], l[1], l[2], list(l[3])]
        out.append(cur)
    return sorted(out, key=lambda l: l[0])


def pair_beam_lines(lines):
    """Pair parallel lines of one direction into beams.

    A pair (i below j) is a candidate when the gap is a plausible beam width, the lines overlap by
    at least max(MIN_OVERLAP, width) (rejects the two end caps of a short beam), and no other line
    lies between them over that overlap. Each line then takes the side where its nearest partner
    is (both sides on a tie, so the shared middle line of two touching beams serves both); a pair
    is kept only when both lines face each other. That stops the facing lines of two neighbouring
    beams from pairing into a phantom beam the width of the gap.
    A tie is within JOIN_TOL, not exact: a rotated link transform leaves the two gaps 400 +- 1e-11,
    and an exact test then dropped one of the two touching beams (found in a live Revit smoke test).
    Known limit: a centreline drawn on the beam layer is geometrically the same as the shared
    middle line of two touching beams, so it splits the beam in two. Telling them apart needs the
    linetype, which is not read yet.
    Returns (pairs [(i, j, width, ov0, ov1)], used line indices).
    """
    cand = []
    for i in range(len(lines)):
        ci, a0, a1 = lines[i][0], lines[i][1], lines[i][2]
        for j in range(i + 1, len(lines)):
            sep = lines[j][0] - ci
            if sep > BEAM_MAX_W:
                break
            if sep < BEAM_MIN_W:
                continue
            ov0, ov1 = max(a0, lines[j][1]), min(a1, lines[j][2])
            if ov1 - ov0 < max(MIN_OVERLAP, sep):
                continue
            blocked = any(ci + JOIN_TOL < lines[k][0] < lines[j][0] - JOIN_TOL
                          and min(lines[k][2], ov1) - max(lines[k][1], ov0) > JOIN_TOL
                          for k in range(i + 1, j))
            if not blocked:
                cand.append((i, j, sep, ov0, ov1))
    inf = float("inf")
    up, down = [inf] * len(lines), [inf] * len(lines)
    for i, j, sep, _, _ in cand:
        up[i] = min(up[i], sep)
        down[j] = min(down[j], sep)
    pairs = [c for c in cand if up[c[0]] <= down[c[0]] + JOIN_TOL and down[c[1]] <= up[c[1]] + JOIN_TOL]
    used = set(i for c in pairs for i in c[:2])
    return pairs, used


def extract_beams(doc, layer, frame):
    segs, info = collect_segments(doc, layer, frame)
    beams, singles, short = [], [], 0
    for d, n, lines in _direction_clusters(segs):
        lines = _merge_collinear(lines)

        def xy(t, c):
            return (d[0] * t + n[0] * c, d[1] * t + n[1] * c)
        pairs, used = pair_beam_lines(lines)
        for i, j, w, ov0, ov1 in pairs:
            c = (lines[i][0] + lines[j][0]) / 2.0
            beams.append({"p": xy(ov0, c), "q": xy(ov1, c), "w": w,
                          "handle": ";".join(lines[i][3] + lines[j][3])})
        for k, l in enumerate(lines):
            if k in used:
                continue
            if l[2] - l[1] >= SINGLE_MIN:
                singles.append({"p": xy(l[1], l[0]), "q": xy(l[2], l[0]), "handle": ";".join(l[3])})
            else:
                short += 1
    info.update({"singleLines": len(singles), "shortSegments": short})
    return beams, singles, info


def _seg_len(p, q):
    return math.hypot(q[0] - p[0], q[1] - p[1])


def _end_dev(p, q, a, b):
    """Direction-agnostic endpoint deviation between segments pq and ab."""
    return min(max(_seg_len(p, a), _seg_len(q, b)), max(_seg_len(p, b), _seg_len(q, a)))


def _pt_seg(pt, a, b):
    vx, vy = b[0] - a[0], b[1] - a[1]
    ll = vx * vx + vy * vy
    s = 0.0 if ll == 0 else max(0.0, min(1.0, ((pt[0] - a[0]) * vx + (pt[1] - a[1]) * vy) / ll))
    return math.hypot(pt[0] - a[0] - s * vx, pt[1] - a[1] - s * vy)


def _angle_between(p, q, a, b):
    a1 = math.degrees(math.atan2(q[1] - p[1], q[0] - p[0]))
    a2 = math.degrees(math.atan2(b[1] - a[1], b[0] - a[0]))
    return _ang_diff(a1 - a2, 180.0)


def compare_beams(dwg, singles, revit):
    rv = [{"r": r, "p": (float(r["x1"]), float(r["y1"])), "q": (float(r["x2"]), float(r["y2"])),
           "b": (float(r["b"]) if r.get("b") is not None else None)} for r in revit]
    status, issues = {}, []

    def width_ok(w, b):
        return b is None or _close(w, b)

    def add(st, c=None, r=None, d=None):
        status[st] = status.get(st, 0) + 1
        if st == "match":
            return
        seg = c if c is not None else r
        issues.append({
            "kind": "beam", "status": st, "reason": None,
            "dwgHandle": c["handle"] if c else None, "revitId": r["r"]["id"] if r else None,
            "x": round((seg["p"][0] + seg["q"][0]) / 2.0, 1), "y": round((seg["p"][1] + seg["q"][1]) / 2.0, 1),
            "devMm": round(d, 1) if d is not None else None,
            "dwgWidth": round(c["w"], 1) if c else None, "revitWidth": r["b"] if r else None,
            "dwgLabel": c.get("label") if c else None,
            "revitType": r["r"].get("typeName") if r else None,
            "dwgLengthMm": round(_seg_len(c["p"], c["q"]), 1) if c else None,
            "revitLengthMm": round(_seg_len(r["p"], r["q"]), 1) if r else None,
        })

    pairs = []
    for i, c in enumerate(dwg):
        for j, r in enumerate(rv):
            d = _end_dev(c["p"], c["q"], r["p"], r["q"])
            if d <= TOL:
                pairs.append((d, i, j))
    pairs.sort()
    ud, ur = set(), set()
    for d, i, j in pairs:
        if i in ud or j in ur:
            continue
        ud.add(i)
        ur.add(j)
        c, r = dwg[i], rv[j]
        st = "size_mismatch" if not width_ok(c["w"], r["b"]) else label_status(c, r["r"])
        add(st or ("offset" if d > EXACT else "match"), c, r, d)

    cand = []
    for i, c in enumerate(dwg):
        if i in ud:
            continue
        Lc = _seg_len(c["p"], c["q"])
        for j, r in enumerate(rv):
            if j in ur or _angle_between(c["p"], c["q"], r["p"], r["q"]) > PAR_TOL:
                continue
            ux, uy = (c["q"][0] - c["p"][0]) / Lc, (c["q"][1] - c["p"][1]) / Lc
            perp = max(abs(-(pt[0] - c["p"][0]) * uy + (pt[1] - c["p"][1]) * ux) for pt in (r["p"], r["q"]))
            if perp > TOL:
                continue
            s0, s1 = sorted(((pt[0] - c["p"][0]) * ux + (pt[1] - c["p"][1]) * uy) for pt in (r["p"], r["q"]))
            ratio = max(0.0, min(Lc, s1) - max(0.0, s0)) / max(Lc, _seg_len(r["p"], r["q"]))
            if ratio >= 0.5:
                cand.append((-ratio, i, j))
    cand.sort()
    for _, i, j in cand:
        if i in ud or j in ur:
            continue
        ud.add(i)
        ur.add(j)
        add("break_diff", dwg[i], rv[j], _end_dev(dwg[i]["p"], dwg[i]["q"], rv[j]["p"], rv[j]["q"]))
    for i, c in enumerate(dwg):
        if i not in ud:
            add("missing", c=c)
    for j, r in enumerate(rv):
        if j not in ur:
            add("extra", r=r)
    for s in singles:
        issues.append({"kind": "beam", "status": "single_line", "reason": "unpaired_line",
                       "dwgHandle": s["handle"], "revitId": None,
                       "x": round((s["p"][0] + s["q"][0]) / 2.0, 1), "y": round((s["p"][1] + s["q"][1]) / 2.0, 1),
                       "devMm": None, "dwgWidth": None, "revitWidth": None, "dwgLabel": None, "revitType": None,
                       "dwgLengthMm": round(_seg_len(s["p"], s["q"]), 1), "revitLengthMm": None})

    total = cov = same = 0.0
    for c in dwg:
        L = _seg_len(c["p"], c["q"])
        n = max(1, int(L // SAMPLE))
        for k in range(n):
            f = (k + 0.5) / n
            pt = (c["p"][0] + (c["q"][0] - c["p"][0]) * f, c["p"][1] + (c["q"][1] - c["p"][1]) * f)
            total += L / n
            hit = hit_same = False
            for r in rv:
                if _angle_between(c["p"], c["q"], r["p"], r["q"]) <= PAR_TOL and _pt_seg(pt, r["p"], r["q"]) <= TOL:
                    hit = True
                    if r["b"] is not None and _close(c["w"], r["b"]):
                        hit_same = True
                        break
            cov += L / n if hit else 0.0
            same += L / n if hit_same else 0.0
    coverage = {"dwgLengthM": round(total / 1000.0, 3),
                "coveredPct": cov / total * 100.0 if total else 0.0,
                "coveredSameWidthPct": same / total * 100.0 if total else 0.0,
                "revitWidthUnknown": sum(1 for r in rv if r["b"] is None)}
    counts = {"dwg": len(dwg), "revit": len(rv), "paired": len(ud)}
    return status, counts, issues, coverage


# ---------------------------------------------------------------- grids
GRID_MIN = 2000.0       # merged grid lines shorter than this are noise (leaders, ticks)
GRID_ANG_TOL = 0.1      # deg, DWG vs Revit grid collinearity
BUBBLE_DIST = 1500.0    # mm, bubble centre to grid line end
BUBBLE_AXIS = 1.2       # bubble centre must lie within this many radii of the grid's axis
TEXT_IN = 1.1           # bubble text anchor must lie within this many radii of the centre


def _text_of(e, frame):
    """(x, y, text) for TEXT / MTEXT / ATTRIB, or None."""
    t = e.dxftype()
    if t in ("TEXT", "ATTRIB"):
        aligned = (e.dxf.get("halign", 0) or e.dxf.get("valign", 0)) and e.dxf.hasattr("align_point")
        pt = e.dxf.align_point if aligned else e.dxf.insert
        txt = e.plain_text()
    elif t == "MTEXT":
        pt, txt = e.dxf.insert, e.plain_text()
    else:
        return None
    pt = e.ocs().to_wcs(pt) if t != "MTEXT" else pt
    x, y = frame.pt(pt)
    txt = (txt or "").strip()
    return (x, y, txt) if txt else None


def collect_bubbles(doc, layers, frame):
    """Circles and texts on any of `layers` -> (circles [(x, y, r)], texts [(x, y, text)])."""
    circles, texts = [], []
    stats = {"tooDeepInserts": 0, "unreadableInserts": 0}
    for e, lyr, h, top in walk(doc.modelspace(), stats):
        if lyr not in layers:
            continue
        if e.dxftype() == "CIRCLE":
            c = frame.pt(e.ocs().to_wcs(e.dxf.center))
            circles.append((c[0], c[1], e.dxf.radius * frame.len_scale))
        else:
            t = _text_of(e, frame)
            if t:
                texts.append(t)
    return circles, texts


def _bubble_label(end, d, circles, texts):
    """Label of the bubble on the axis beyond `end` (unit direction d along the grid), or None."""
    best = None
    for cx, cy, r in circles:
        dist = math.hypot(cx - end[0], cy - end[1])
        if dist > BUBBLE_DIST:
            continue
        if abs(-(cx - end[0]) * d[1] + (cy - end[1]) * d[0]) > BUBBLE_AXIS * r:
            continue
        if best is None or dist < best[0]:
            best = (dist, cx, cy, r)
    if best is None:
        return None
    _, cx, cy, r = best
    inside = [(math.hypot(x - cx, y - cy), t) for x, y, t in texts if math.hypot(x - cx, y - cy) <= TEXT_IN * r]
    return min(inside)[1] if inside else None


def extract_grids(doc, layer, text_layer, frame):
    segs, info = collect_segments(doc, layer, frame)
    circles, texts = collect_bubbles(doc, set([layer, text_layer or layer]), frame)
    grids, short = [], 0
    for d, n, lines in _direction_clusters(segs):
        lines.sort(key=lambda l: l[0])
        groups = []
        for l in lines:                       # one grid per offset, whatever the gaps between pieces
            if groups and abs(l[0] - groups[-1][0][0]) <= JOIN_TOL:
                groups[-1].append(l)
            else:
                groups.append([l])
        for g in groups:
            c = g[0][0]
            t0, t1 = min(l[1] for l in g), max(l[2] for l in g)
            if t1 - t0 < GRID_MIN:
                short += len(g)
                continue
            p = (d[0] * t0 + n[0] * c, d[1] * t0 + n[1] * c)
            q = (d[0] * t1 + n[0] * c, d[1] * t1 + n[1] * c)
            labels = [x for x in (_bubble_label(p, (-d[0], -d[1]), circles, texts),
                                  _bubble_label(q, d, circles, texts)) if x is not None]
            grids.append({"p": p, "q": q, "handle": ";".join(h for l in g for h in l[3]),
                          "label": labels[0] if labels else None,
                          "labelConflict": len(set(labels)) > 1})
    info.update({"shortSegments": short,
                 "labels": [g["label"] for g in grids if g["label"] is not None],
                 "unlabeled": sum(1 for g in grids if g["label"] is None),
                 "labelConflicts": sum(1 for g in grids if g["labelConflict"])})
    return grids, info


def compare_grids(dwg, revit):
    rv = [{"r": r, "p": (float(r["x1"]), float(r["y1"])), "q": (float(r["x2"]), float(r["y2"]))} for r in revit]
    pairs = []
    for i, c in enumerate(dwg):
        L = _seg_len(c["p"], c["q"])
        ux, uy = (c["q"][0] - c["p"][0]) / L, (c["q"][1] - c["p"][1]) / L
        for j, r in enumerate(rv):
            perp = max(abs(-(pt[0] - c["p"][0]) * uy + (pt[1] - c["p"][1]) * ux) for pt in (r["p"], r["q"]))
            if perp <= TOL:
                pairs.append((perp, i, j))
    pairs.sort()
    ud, ur, status, issues = set(), set(), {}, []

    def add(st, c=None, r=None, d=None):
        status[st] = status.get(st, 0) + 1
        if st == "match":
            return
        seg = c if c is not None else r
        issues.append({
            "kind": "grid", "status": st, "reason": None,
            "dwgHandle": c["handle"] if c else None, "revitId": r["r"]["id"] if r else None,
            "x": round((seg["p"][0] + seg["q"][0]) / 2.0, 1), "y": round((seg["p"][1] + seg["q"][1]) / 2.0, 1),
            "devMm": round(d, 1) if d is not None else None,
            "dwgLabel": c["label"] if c else None, "revitName": r["r"].get("name") if r else None,
        })

    for d, i, j in pairs:
        if i in ud or j in ur:
            continue
        ud.add(i)
        ur.add(j)
        c, r = dwg[i], rv[j]
        name = (r["r"].get("name") or "").strip()
        if c["label"] is None:
            st = "name_unknown"
        elif c["label"] != name:
            st = "name_mismatch"
        elif _angle_between(c["p"], c["q"], r["p"], r["q"]) > GRID_ANG_TOL:
            st = "angle_mismatch"   # ends can stay within TOL on a long grid while the axis is turned
        else:
            st = "offset" if d > EXACT else "match"
        add(st, c, r, d)
    for i, c in enumerate(dwg):
        if i not in ud:
            add("missing", c=c)
    for j, r in enumerate(rv):
        if j not in ur:
            add("extra", r=r)
    return status, {"dwg": len(dwg), "revit": len(rv), "paired": len(ud)}, issues


# ---------------------------------------------------------------- labels
COL_LABEL_DIST = 2000.0    # mm, label text to column centre
BEAM_LABEL_DIST = 1500.0   # mm, label text to beam centreline
_CODE_END = set(" \t(（[【")


def label_code(text):
    """Member code of a CAD label: the text up to the first space or opening bracket.

    "C3a(100×60)" -> "C3a", "G1-1 (40x70)" -> "G1-1". None for blank text.
    """
    s = (text or "").strip()
    for i, ch in enumerate(s):
        if ch in _CODE_END:
            s = s[:i]
            break
    return s or None


def label_matches(code, type_name):
    """The type name starts with the code, case-sensitive, and the next character is not an
    ASCII letter or digit (or there is none). B1 matches "B1_50 x 70" and "B1", not "B10_..."."""
    tn = (type_name or "").strip()
    if not code or not tn.startswith(code):
        return False
    rest = tn[len(code):]
    return rest == "" or not (rest[0].isascii() and rest[0].isalnum())


def assign_labels(items, texts, dist, max_d):
    """Give each item the nearest text that chose it. Each text picks its single nearest item
    (within max_d), so one label never names two members."""
    got = {}
    for x, y, t in texts:
        best = None
        for i, it in enumerate(items):
            d = dist(it, (x, y))
            if d <= max_d and (best is None or d < best[0]):
                best = (d, i)
        if best is not None and (best[1] not in got or best[0] < got[best[1]][0]):
            got[best[1]] = (best[0], t)
    for i, it in enumerate(items):
        it["label"] = label_code(got[i][1]) if i in got else None
    labeled = sum(1 for it in items if it["label"] is not None)
    return {"labeled": labeled, "unlabeled": len(items) - labeled}


def apply_labels(doc, items, text_layer, frame, dist, max_d):
    if not text_layer:
        for it in items:
            it["label"] = None
        return {"checked": False, "textLayer": None}
    _, texts = collect_bubbles(doc, set([text_layer]), frame)
    out = {"checked": True, "textLayer": text_layer}
    out.update(assign_labels(items, texts, dist, max_d))
    return out


def label_status(c, r):
    """type_mismatch when the DWG member carries a code the Revit type name does not start with."""
    if c.get("label") and not label_matches(c["label"], r.get("typeName")):
        return "type_mismatch"
    return None


def layer_census(doc, limit=30):
    n = {}
    for e in doc.modelspace():
        lyr = e.dxf.get("layer")
        n[lyr] = n.get(lyr, 0) + 1
    return [k for k, _ in sorted(n.items(), key=lambda kv: -kv[1])[:limit]]


# ---------------------------------------------------------------- comparison
def _fmt(l1, l2, ang):
    return "%gx%g@%g" % (round(l1, 1), round(l2, 1), round(ang, 1))


def compare_columns(dwg, revit):
    pairs = []
    for i, c in enumerate(dwg):
        for j, r in enumerate(revit):
            d = math.hypot(c["cx"] - float(r["x"]), c["cy"] - float(r["y"]))
            if d <= TOL:
                pairs.append((d, i, j))
    pairs.sort()
    ud, ur, status, issues = set(), set(), {}, []

    def add(st, c=None, r=None, d=None, reason=None):
        status[st] = status.get(st, 0) + 1
        if st == "match":
            return
        base = c if c is not None else {"cx": float(r["x"]), "cy": float(r["y"])}
        issues.append({
            "kind": "column", "status": st, "reason": reason,
            "dwgHandle": c["handle"] if c else None, "revitId": r["id"] if r else None,
            "x": round(base["cx"], 1), "y": round(base["cy"], 1),
            "devMm": round(d, 1) if d is not None else None,
            "dwgShape": c["shape"] if c else None,
            "dwgSize": _fmt(c["l1"], c["l2"], c["angle"]) if c else None,
            "revitSize": _fmt(float(r["b"]), float(r["h"]), float(r.get("rotationDeg") or 0)) if r else None,
            "dwgLabel": c.get("label") if c else None,
            "revitType": r.get("typeName") if r else None,
        })

    for d, i, j in pairs:
        if i in ud or j in ur:
            continue
        ud.add(i)
        ur.add(j)
        c, r = dwg[i], revit[j]
        if c["shape"] != "rect":
            add("present_unchecked", c, r, d)
            continue
        st = column_shape_status(c, r) or label_status(c, r)
        add(st or ("offset" if d > EXACT else "match"), c, r, d)
    for i, c in enumerate(dwg):
        if i not in ud:
            add("missing", c=c, reason={"rect": "not_built", "circle": "circle"}.get(c["shape"], "non_rect"))
    for j, r in enumerate(revit):
        if j not in ur:
            add("extra", r=r)
    counts = {"dwg": len(dwg), "revit": len(revit), "paired": len(ud)}
    return status, counts, issues


# ---------------------------------------------------------------- units and alignment
GUESS_SCALES = (1.0, 10.0, 1000.0)    # mm, cm, m per drawing unit
MISALIGN = 500.0                      # mm, a consistent offset beyond this means the CAD link is misplaced
ALIGN_SEARCH = 10000.0                # mm, nearest-neighbour reach when estimating the offset


def _median(v):
    s = sorted(v)
    n = len(s)
    return s[n // 2] if n % 2 else (s[n // 2 - 1] + s[n // 2]) / 2.0


def _paired_within(dwg_pts, rv_pts, dx=0.0, dy=0.0):
    return sum(1 for x, y in dwg_pts
               if any(math.hypot(rx - x - dx, ry - y - dy) <= TOL for rx, ry in rv_pts))


def detect_misalignment(dwg_pts, rv_pts):
    """Spot a CAD link that sits at a consistent offset from the model.

    Every DWG point votes with the vector to its nearest Revit point; the median vote is the
    estimated offset. It counts as a misplaced link only when the offset exceeds MISALIGN and
    shifting by it pairs at least 3 points, at least half of the smaller side, and more than
    twice as many as pair as drawn. The last two conditions keep a partly built floor (whose
    nearest neighbours are the next column over) from reading as a shift: with 2 of 5 columns
    built, a one-bay shift pairs 3, which beats 2 but not 4.
    """
    if len(dwg_pts) < 3 or len(rv_pts) < 3:
        return {"checked": False, "misaligned": False}
    votes = []
    for x, y in dwg_pts:
        best = None
        for rx, ry in rv_pts:
            d = math.hypot(rx - x, ry - y)
            if d <= ALIGN_SEARCH and (best is None or d < best[0]):
                best = (d, rx - x, ry - y)
        if best:
            votes.append(best[1:])
    as_is = _paired_within(dwg_pts, rv_pts)
    if len(votes) < 3:
        return {"checked": True, "misaligned": False, "pairedAsIs": as_is}
    dx, dy = _median([v[0] for v in votes]), _median([v[1] for v in votes])
    shifted = _paired_within(dwg_pts, rv_pts, dx, dy)
    mis = (math.hypot(dx, dy) > MISALIGN and shifted >= max(3, 0.5 * min(len(dwg_pts), len(rv_pts)))
           and shifted > 2 * as_is)
    return {"checked": True, "misaligned": mis, "offsetMm": [round(dx, 1), round(dy, 1)],
            "pairedAsIs": as_is, "pairedIfShifted": shifted}


# ---------------------------------------------------------------- report
ISSUES_CSV = "issues.csv"
# Union of the issue fields of every kind, identity first. An issue carrying a field missing
# here makes the writer raise: a new field must be added, never silently dropped from the sheet.
CSV_FIELDS = ["kind", "status", "reason", "dwgHandle", "revitId", "x", "y", "devMm",
              "dwgShape", "dwgSize", "revitSize", "dwgWidth", "revitWidth",
              "dwgLengthMm", "revitLengthMm", "dwgLabel", "revitType", "revitName", "verdict"]
# Identifiers Excel would rewrite on open (handle 1E3 -> 1000, 12/3 or grid 1-1 -> a date) and keep
# rewritten on save. Written as ="..." they display as typed; this also keeps a label that starts
# with = from running as a formula.
CSV_TEXT_FIELDS = ("dwgHandle", "dwgLabel", "revitType", "revitName")


def _excel_text(v):
    return '="%s"' % str(v).replace('"', '""')


def write_issues_csv(out_dir, issues):
    """One row per issue plus a blank verdict column. BOM so Excel reads it as UTF-8."""
    os.makedirs(out_dir, exist_ok=True)
    path = os.path.join(out_dir, ISSUES_CSV)
    with open(path, "w", encoding="utf-8-sig", newline="") as f:
        w = csv.DictWriter(f, fieldnames=CSV_FIELDS, extrasaction="raise")
        w.writeheader()
        for i in issues:
            row = dict(i, verdict="")
            for k in CSV_TEXT_FIELDS:
                if row.get(k) is not None:
                    row[k] = _excel_text(row[k])
            w.writerow(row)
    return {"path": path, "rows": len(issues)}


def summary_lines(kinds, issues, withheld):
    """Every audited kind states its denominators: DWG extracted N, Revit collected M, paired K."""
    lines = []
    for name in ("column", "beam", "grid"):
        k = kinds[name]
        if not k.get("audited"):
            lines.append("%s: not audited" % name)
            continue
        c = k["counts"]
        line = "%s: dwg %d, revit %d, paired %d; %d issue row(s)" % (
            name, c["dwg"], c["revit"], c["paired"], sum(1 for i in issues if i["kind"] == name))
        if withheld:
            line += " withheld (link misaligned)"
        if k.get("fail"):
            line += "; FAIL: " + k["fail"]
        lines.append(line)
    return lines


# ---------------------------------------------------------------- driver
def audit(payload):
    if payload.get("schema") != SCHEMA:
        raise AuditError("unsupported input schema %r (worker speaks %d)" % (payload.get("schema"), SCHEMA))
    doc = read_cad(payload["cadPath"])
    ins = doc.header.get("$INSUNITS", 0)
    transform = payload.get("transform") or {}
    layers = payload.get("layers") or {}
    revit = payload.get("revit") or {}
    cad = {"path": payload["cadPath"], "insunits": ins}

    if payload.get("unitScaleMm") is not None:
        scale, cad["unitScaleSource"] = float(payload["unitScaleMm"]), "override"
        run = run_kinds(doc, Frame(scale, transform), layers, revit)
    elif INSUNITS_MM.get(ins) is not None:
        scale, cad["unitScaleSource"] = INSUNITS_MM[ins], "insunits"
        run = run_kinds(doc, Frame(scale, transform), layers, revit)
    else:
        # unitless or unknown code: the scale that pairs the most members with the model wins
        tries = [(s, run_kinds(doc, Frame(s, transform), layers, revit)) for s in GUESS_SCALES]
        best = max(tries, key=lambda t: (t[1]["paired"], -GUESS_SCALES.index(t[0])))
        scale, run = best
        cad["unitScaleSource"] = "guessed"
        cad["unitScaleScores"] = dict(("%g" % s, r["paired"]) for s, r in tries)
        run["warnings"].insert(0, "$INSUNITS=%s gives no unit; guessed 1 unit = %g mm from %d paired member(s)"
                               % (ins, scale, run["paired"]))
    cad["unitScaleMm"] = scale

    warnings, issues = run["warnings"], run["issues"]
    alignment = detect_misalignment(*run["alignPoints"])
    code = 3 if run["failed"] else 0
    withheld = bool(alignment.get("misaligned"))
    if withheld:
        warnings.append("CAD link looks misaligned by %s mm (%d member(s) would pair if shifted, %d pair as drawn);"
                        " fix the link position before reading per-item results"
                        % (alignment["offsetMm"], alignment["pairedIfShifted"], alignment["pairedAsIs"]))
        issues = []
        code = 4
    sheet = write_issues_csv(payload["outputDir"], issues) if payload.get("outputDir") else None
    out = {"schema": SCHEMA, "success": True, "cad": cad, "alignment": alignment,
           "summary": summary_lines(run["kinds"], run["issues"], withheld),
           "warnings": warnings, "kinds": run["kinds"], "issues": issues, "issuesCsv": sheet}
    return out, code


def run_kinds(doc, frame, layers, revit):
    """Extract and compare every requested kind under one frame."""
    kinds, issues, warnings, failed = {}, [], [], False
    paired = 0
    align = ([], [])

    def finish(name, k, info):
        k.update(info)
        if k["counts"]["dwg"] == 0:
            k["fail"] = "0 items compared"
            k["layersAvailable"] = layer_census(doc)
        for key, what in (("tooDeepInserts", "nested deeper than %d levels" % MAX_BLOCK_DEPTH),
                          ("unreadableInserts", "could not be exploded")):
            if info[key]:
                warnings.append("%s layer: %d block insert(s) %s and were not read" % (name, info[key], what))
        kinds[name] = k
        return k["fail"] is not None

    if layers.get("column"):
        dwg, info = extract_columns(doc, layers["column"], frame)
        info["labelCheck"] = apply_labels(doc, dwg, layers.get("columnText"), frame,
                                          lambda c, pt: math.hypot(c["cx"] - pt[0], c["cy"] - pt[1]),
                                          COL_LABEL_DIST)
        status, counts, iss = compare_columns(dwg, revit.get("columns") or [])
        failed |= finish("column", dict(audited=True, layer=layers["column"], counts=counts, status=status,
                                        fail=None), info)
        issues += iss
        paired += counts["paired"]
        align = ([(c["cx"], c["cy"]) for c in dwg],
                 [(float(r["x"]), float(r["y"])) for r in revit.get("columns") or []])
    else:
        kinds["column"] = {"audited": False}
    if layers.get("beam"):
        dwg, singles, info = extract_beams(doc, layers["beam"], frame)
        info["labelCheck"] = apply_labels(doc, dwg, layers.get("beamText"), frame,
                                          lambda b, pt: _pt_seg(pt, b["p"], b["q"]), BEAM_LABEL_DIST)
        status, counts, iss, coverage = compare_beams(dwg, singles, revit.get("beams") or [])
        failed |= finish("beam", dict(audited=True, layer=layers["beam"], counts=counts, status=status,
                                      coverage=coverage, fail=None), info)
        issues += iss
        paired += counts["paired"]
        if len(align[0]) < 3:   # no usable columns: beam midpoints vote instead
            mid = lambda p, q: ((p[0] + q[0]) / 2.0, (p[1] + q[1]) / 2.0)
            align = ([mid(b["p"], b["q"]) for b in dwg],
                     [mid((float(r["x1"]), float(r["y1"])), (float(r["x2"]), float(r["y2"])))
                      for r in revit.get("beams") or []])
    else:
        kinds["beam"] = {"audited": False}
    if layers.get("grid"):
        dwg, info = extract_grids(doc, layers["grid"], layers.get("gridText"), frame)
        status, counts, iss = compare_grids(dwg, revit.get("grids") or [])
        failed |= finish("grid", dict(audited=True, layer=layers["grid"], textLayer=layers.get("gridText"),
                                      counts=counts, status=status, fail=None), info)
        issues += iss
        paired += counts["paired"]
    else:
        kinds["grid"] = {"audited": False}
    return {"kinds": kinds, "issues": issues, "warnings": warnings, "failed": failed,
            "paired": paired, "alignPoints": align}


def _emit(obj):
    sys.stdout.write(json.dumps(obj, ensure_ascii=True))
    sys.stdout.flush()


def main(argv):
    if len(argv) < 2:
        _emit({"schema": SCHEMA, "success": False, "error": "usage: dwg_audit_worker.py <input.json>"})
        return 1
    try:
        with open(argv[1], encoding="utf-8-sig") as f:
            payload = json.load(f)
        out, code = audit(payload)
    except AuditError as e:
        _emit({"schema": SCHEMA, "success": False, "error": str(e)})
        return 1
    except Exception as e:
        _emit({"schema": SCHEMA, "success": False, "error": "%s: %s" % (type(e).__name__, e)})
        return 1
    _emit(out)
    return code


if __name__ == "__main__":
    sys.exit(main(sys.argv))
