"""Synthetic DXF + Revit-side JSON with seeded differences for dwg_audit_worker.

No real project data. Every case below names the status the worker must report,
and EXPECTED is derived from that table, so a case added without a status fails loudly.
"""
import json
import math
import os

import ezdxf

COL = "S-COL"

# (key, dwg shape, revit column or None, expected status, expected missing reason)
#   dwg shape: ("rect", cx, cy, w, h, angle_deg) | ("circle", cx, cy, d) | ("lshape", cx, cy)
#              ("chamfer", cx, cy, size, chamfer) | ("lines", cx, cy, w, h) | None (revit only)
#   revit: (x, y, b, h, rot_deg)
CASES = [
    ("match",          ("rect", 0, 0, 600, 800, 0),          (0, 0, 600, 800, 0),        "match", None),
    ("match_3mm",      ("rect", 8000, 0, 600, 800, 0),       (8003, 0, 600, 800, 0),     "match", None),
    ("offset_20mm",    ("rect", 16000, 0, 600, 800, 0),      (16020, 0, 600, 800, 0),    "offset", None),
    ("swapped",        ("rect", 0, 8000, 600, 800, 0),       (0, 8000, 800, 600, 0),     "swapped", None),
    ("size",           ("rect", 8000, 8000, 600, 800, 0),    (8000, 8000, 600, 900, 0),  "size_mismatch", None),
    ("not_built",      ("rect", 16000, 8000, 600, 800, 0),   None,                       "missing", "not_built"),
    ("extra",          None,                                  (24000, 0, 600, 800, 0),    "extra", None),
    # import tool run twice: second column on top of "match"; must not pair with the same DWG rectangle
    ("double_built",   None,                                  (0, 0, 600, 800, 0),        "extra", None),
    ("circle_missing", ("circle", 24000, 8000, 600),          None,                       "missing", "circle"),
    ("lshape_missing", ("lshape", 0, 16000),                  None,                       "missing", "non_rect"),
    ("chamfered",      ("chamfer", 8000, 16000, 700, 50),     (8000, 16000, 700, 700, 0), "match", None),
    ("line_loop",      ("lines", 16000, 16000, 500, 500),     (16000, 16000, 500, 500, 0), "match", None),
    ("rot30",          ("rect", 0, 24000, 600, 800, 30),     (0, 24000, 600, 800, 30),   "match", None),
    ("rot_wrong",      ("rect", 8000, 24000, 600, 800, 30),  (8000, 24000, 600, 800, 0),  "rotation_mismatch", None),
    ("circle_built",   ("circle", 16000, 24000, 500),         (16000, 24000, 500, 500, 0), "present_unchecked", None),
]
TINY = ("rect", 24000, 16000, 50, 50, 0)       # excluded: size_out_of_range
DUPLICATE_OF = 0                                # CASES[0] drawn twice -> 1 duplicate


def _expected():
    status, reasons = {}, {}
    for _, dwg, rv, st, why in CASES:
        status[st] = status.get(st, 0) + 1
        if why:
            reasons[why] = reasons.get(why, 0) + 1
    return {
        "status": status,
        "missing_reasons": reasons,
        "dwg": sum(1 for c in CASES if c[1] is not None),
        "revit": sum(1 for c in CASES if c[2] is not None),
        "paired": sum(1 for c in CASES if c[1] is not None and c[2] is not None),
        "excluded": {"size_out_of_range": 1},
        "duplicates": 1,
        "open_geometry": 2,
    }


EXPECTED = _expected()

# column labels: key -> (CAD text, Revit type name, status override when labels are audited)
COL_TXT = "S-COL-TXT"
COL_LABELS = {
    "match":     ("C1", "C1_60x80", None),
    "match_3mm": ("C1", "C10_60x80", "type_mismatch"),   # prefix trap: C1 must not accept C10
    "rot30":     ("c2", "C2_60x80", "type_mismatch"),    # case matters
    "size":      ("C3", "C3_60x90", None),               # geometry status wins over the label check
}


def _with_labels(expected, cases, labels, status_of):
    e = dict(expected)
    st = dict(e["status"])
    for c in cases:
        over = labels.get(c[0], (None, None, None))[2]
        if over:
            old = status_of(c)
            st[old] -= 1
            if not st[old]:
                del st[old]
            st[over] = st.get(over, 0) + 1
    e["status"] = st
    e["labeled"] = len(labels)
    e["unlabeled"] = e["dwg"] - len(labels)
    return e


EXPECTED_LABELED = _with_labels(EXPECTED, CASES, COL_LABELS, lambda c: c[3])


def _rect_pts(cx, cy, w, h, ang):
    a = math.radians(ang)
    ux, uy = math.cos(a), math.sin(a)
    vx, vy = -uy, ux
    pts = []
    for sw, sh in ((-1, -1), (1, -1), (1, 1), (-1, 1)):
        pts.append((cx + sw * w / 2 * ux + sh * h / 2 * vx, cy + sw * w / 2 * uy + sh * h / 2 * vy))
    return pts


def _draw(msp, shape, k, layer=COL):
    """Draw one shape in drawing units (mm divided by k)."""
    kind = shape[0]
    att = {"layer": layer}
    sc = lambda pts: [(x / k, y / k) for x, y in pts]
    if kind == "rect":
        _, cx, cy, w, h, ang = shape
        msp.add_lwpolyline(sc(_rect_pts(cx, cy, w, h, ang)), close=True, dxfattribs=att)
    elif kind == "circle":
        _, cx, cy, d = shape
        msp.add_circle((cx / k, cy / k), d / 2.0 / k, dxfattribs=att)
    elif kind == "lshape":
        _, cx, cy = shape
        pts = [(0, 0), (800, 0), (800, 300), (300, 300), (300, 800), (0, 800)]
        msp.add_lwpolyline(sc([(cx - 400 + x, cy - 400 + y) for x, y in pts]), close=True, dxfattribs=att)
    elif kind == "chamfer":
        _, cx, cy, s, c = shape
        hs = s / 2.0
        pts = [(-hs + c, -hs), (hs - c, -hs), (hs, -hs + c), (hs, hs - c),
               (hs - c, hs), (-hs + c, hs), (-hs, hs - c), (-hs, -hs + c)]
        msp.add_lwpolyline(sc([(cx + x, cy + y) for x, y in pts]), close=True, dxfattribs=att)
    elif kind == "lines":
        _, cx, cy, w, h = shape
        p = sc(_rect_pts(cx, cy, w, h, 0))
        for i in range(4):
            msp.add_line(p[i], p[(i + 1) % 4], dxfattribs=att)
    else:
        raise ValueError(kind)


def _block_shape(shape):
    """(shape drawn centred at the origin and unrotated, insert point, insert rotation)."""
    kind, cx, cy = shape[0], shape[1], shape[2]
    if kind == "rect":
        return ("rect", 0, 0, shape[3], shape[4], 0), (cx, cy), shape[5]
    return (kind, 0, 0) + tuple(shape[3:]), (cx, cy), 0


def _draw_as_insert(doc, msp, shape, k, n):
    """Draw a shape as a block reference. Exercises the CAD layer rules on purpose:
    - default: block content on layer "0", INSERT on the column layer (content inherits it)
    - "lines": content on the column layer itself, INSERT on layer "0" (content keeps its layer)
    - "chamfer": nested, outer block holds an INSERT of the inner block, both on "0"
    """
    local, at, rot = _block_shape(shape)
    name = "COLBLK_%d" % n
    blk = doc.blocks.new(name)
    if shape[0] == "lines":
        _draw(blk, local, k, layer=COL)
        ins_layer = "0"
    elif shape[0] == "chamfer":
        inner = doc.blocks.new(name + "_IN")
        _draw(inner, local, k, layer="0")
        blk.add_blockref(inner.name, (0, 0), dxfattribs={"layer": "0"})
        ins_layer = COL
    else:
        _draw(blk, local, k, layer="0")
        ins_layer = COL
    msp.add_blockref(name, (at[0] / k, at[1] / k), dxfattribs={"layer": ins_layer, "rotation": rot})


# ---------------------------------------------------------------- beams
BEAM = "S-BEAM"
W = 400  # default beam width, mm

# (key, dwg drawing, revit beams [(x1, y1, x2, y2, b)], expected statuses of the DWG/extra side)
#   dwg drawing: ("pair", x1, y1, x2, y2, w)  two lines offset +-w/2 from the centreline
#                ("pair_split", ...)          same, but one side drawn as two collinear pieces
#                ("single", x1, y1, x2, y2)   one lone line (the import tool ignores these)
#                ("tee",)                      main beam with one side broken by a secondary beam
#                ("pline", x1, y1, x2, y2, w)  short beam drawn as one closed polyline
#                None                          revit only
BEAM_CASES = [
    ("match",     ("pair_split", 0, 0, 6000, 0, W),      [(0, 0, 6000, 0, W)],                ["match"]),
    ("reversed",  ("pair", 0, 10000, 6000, 10000, W),    [(6000, 10000, 0, 10000, W)],        ["match"]),
    ("offset",    ("pair", 0, 20000, 6000, 20000, W),    [(0, 20020, 6000, 20020, W)],        ["offset"]),
    ("width",     ("pair", 0, 30000, 6000, 30000, W),    [(0, 30000, 6000, 30000, 500)],      ["size_mismatch"]),
    ("break",     ("pair", 0, 40000, 6000, 40000, W),    [(0, 40000, 5000, 40000, W)],        ["break_diff"]),
    ("missing",   ("pair", 0, 50000, 6000, 50000, W),    [],                                  ["missing"]),
    # extra beam laid 3 deg off across the start of "missing": it must neither pair with it nor
    # count as covering it, although its first ~1 m runs within 50 mm of that centreline
    ("extra",     None,                                  [(0, 50000, 6000, 50000 + 6000 * math.tan(math.radians(3)), W)],
     ["extra"]),
    # import tool run twice: second beam on top of "match"
    ("double",    None,                                  [(0, 0, 6000, 0, W)],                ["extra"]),
    ("single",    ("single", 0, 70000, 5000, 70000),     [],                                  []),
    # two parallel beams 2 m apart: the facing lines must not pair into a phantom 2 m-wide beam
    ("parallel",  ("pair2",),                            [(0, 80000, 6000, 80000, W), (0, 82400, 6000, 82400, W)],
     ["match", "match"]),
    ("tee",       ("tee",),                              [(0, 100000, 5800, 100000, W), (6200, 100000, 12000, 100000, W),
                                                          (6000, 96000, 6000, 99800, W)], ["match", "match", "match"]),
    # end caps of a 2 m polyline beam are 400 long and 2 m apart: must not become a phantom beam
    ("pline",     ("pline", 0, 110000, 2000, 110000, W), [(0, 110000, 2000, 110000, W)],      ["match"]),
    # sides drawn +-0.03 deg off horizontal: directions 0.03 and 179.97 must land in one cluster
    ("wrap",      ("wrap",),                             [(0, 120000, 6000, 120000, W)],      ["match"]),
    # two touching beams sharing their middle line: two 400 beams, not one 800 phantom
    ("shared",    ("shared",),                           [(0, 130000, 6000, 130000, W), (0, 130400, 6000, 130400, W)],
     ["match", "match"]),
]


def _line(msp, a, b, k):
    msp.add_line((a[0] / k, a[1] / k), (b[0] / k, b[1] / k), dxfattribs={"layer": BEAM})


def _offset_lines(x1, y1, x2, y2, w):
    L = math.hypot(x2 - x1, y2 - y1)
    nx, ny = -(y2 - y1) / L * w / 2.0, (x2 - x1) / L * w / 2.0
    return ((x1 + nx, y1 + ny), (x2 + nx, y2 + ny)), ((x1 - nx, y1 - ny), (x2 - nx, y2 - ny))


def _draw_beams(msp, k):
    for _, dwg, _, _ in BEAM_CASES:
        if dwg is None:
            continue
        kind = dwg[0]
        if kind in ("pair", "pair_split"):
            top, bot = _offset_lines(*dwg[1:])
            _line(msp, top[0], top[1], k)
            if kind == "pair":
                _line(msp, bot[0], bot[1], k)
            else:
                m = ((bot[0][0] + bot[1][0]) / 2.0, (bot[0][1] + bot[1][1]) / 2.0)
                _line(msp, bot[0], m, k)
                _line(msp, m, bot[1], k)
        elif kind == "single":
            _line(msp, dwg[1:3], dwg[3:5], k)
        elif kind == "pair2":
            for y in (80000, 82400):
                top, bot = _offset_lines(0, y, 6000, y, W)
                _line(msp, top[0], top[1], k)
                _line(msp, bot[0], bot[1], k)
        elif kind == "tee":
            _line(msp, (0, 100200), (12000, 100200), k)
            _line(msp, (0, 99800), (5800, 99800), k)
            _line(msp, (6200, 99800), (12000, 99800), k)
            _line(msp, (5800, 99800), (5800, 96000), k)
            _line(msp, (6200, 99800), (6200, 96000), k)
        elif kind == "pline":
            _, x1, y1, x2, y2, w = dwg
            pts = [(x1, y1 - w / 2.0), (x2, y1 - w / 2.0), (x2, y1 + w / 2.0), (x1, y1 + w / 2.0)]
            msp.add_lwpolyline([(x / k, y / k) for x, y in pts], close=True, dxfattribs={"layer": BEAM})
        elif kind == "wrap":
            _line(msp, (0, 120200), (6000, 120203), k)
            _line(msp, (0, 119800), (6000, 119797), k)
        elif kind == "shared":
            for y in (129800, 130200, 130600):
                _line(msp, (0, y), (6000, y), k)
        else:
            raise ValueError(kind)


def _beam_expected():
    status = {}
    for _, _, _, sts in BEAM_CASES:
        for s in sts:
            status[s] = status.get(s, 0) + 1
    centre = [(0, 0, 6000, 0), (0, 10000, 6000, 10000), (0, 20000, 6000, 20000), (0, 30000, 6000, 30000),
              (0, 40000, 6000, 40000), (0, 50000, 6000, 50000), (0, 80000, 6000, 80000),
              (0, 82400, 6000, 82400), (0, 100000, 5800, 100000), (6200, 100000, 12000, 100000),
              (6000, 96000, 6000, 99800), (0, 110000, 2000, 110000), (0, 120000, 6000, 120000),
              (0, 130000, 6000, 130000), (0, 130400, 6000, 130400)]
    total = sum(math.hypot(x2 - x1, y2 - y1) for x1, y1, x2, y2 in centre)
    covered = total - 6000 - 1000          # missing beam, and the 1 m the "break" beam stops short
    same_width = covered - 6000            # the "width" beam is covered but by a 500 beam
    return {
        "status": status,
        "dwg": len(centre),
        "revit": sum(len(c[2]) for c in BEAM_CASES),
        "paired": len(centre) - status.get("missing", 0),
        "single_lines": 1,
        "short_segments": 2,
        "coverage_pct": covered / total * 100.0,
        "coverage_same_width_pct": same_width / total * 100.0,
    }


BEAM_EXPECTED = _beam_expected()

BEAM_TXT = "S-BEAM-TXT"
BEAM_LABELS = {
    "match":    ("B1", "B1_40x70", None),
    "reversed": ("B1", "B10_40x70", "type_mismatch"),
    "pline":    ("b4(40x70)", "b4_40 x 70", None),        # code is the text before "("
    "offset":   ("G1-1 (40x70)", "G1-1_40x70", None),     # "-" belongs to the code; geometry status wins
}
BEAM_EXPECTED_LABELED = _with_labels(BEAM_EXPECTED, [c for c in BEAM_CASES if c[1] is not None],
                                     BEAM_LABELS, lambda c: c[3][0])

# ---------------------------------------------------------------- grids
GRID, GTXT = "S-GRID", "S-GRID-TXT"
R = 400.0  # bubble radius

# (key, dwg line ((x1, y1), (x2, y2)) or None, bubble label or None, bubble end "p"/"q"/"both",
#  bubble style "text"/"attrib", revit grid (name, x1, y1, x2, y2) or None, expected status)
GRID_CASES = [
    ("g1",    ((0, -2000), (0, 20000)),         "1", "q",    "text",   ("1", 0, -2000, 0, 20000),          "match"),
    # drawn in two collinear pieces with a gap: still one grid
    ("g2",    ((6000, -2000), (6000, 20000)),   "2", "q",    "text",   ("2", 6000, -3000, 6000, 21000),    "match"),
    # DWG skips 3; the import tool names by order, so Revit says "3"
    ("g4",    ((12000, -2000), (12000, 20000)), "4", "q",    "text",   ("3", 12000, -2000, 12000, 20000),  "name_mismatch"),
    ("g5",    ((18000, -2000), (18000, 20000)), "5", "q",    "text",   None,                               "missing"),
    # no bubble on the axis; an off-axis circle with text sits within 1.5 m of its end
    ("g6",    ((24000, -2000), (24000, 20000)), None, None,  None,     ("6", 24000, -2000, 24000, 20000),  "name_unknown"),
    ("gA",    ((-2000, 0), (26000, 0)),         "A", "both", "text",   ("A", -2000, 0, 26000, 0),          "match"),
    ("gB",    ((-2000, 8000), (26000, 8000)),   "B", "p",    "attrib", ("B", -2000, 8000, 26000, 8000),    "match"),
    ("gC",    ((-2000, 16000), (26000, 16000)), "C", "p",    "text",   ("C", -2000, 16020, 26000, 16020),  "offset"),
    ("gX",    None,                             None, None,  None,     ("X", 30000, -2000, 30000, 20000),  "extra"),
    # import tool run twice: Revit refuses duplicate names, so the second copy of grid 1 is renamed
    ("g1dup", None,                             None, None,  None,     ("10", 0, -2000, 0, 20000),         "extra"),
    # bubble on the axis but empty; a loose text 900 mm from its centre must not be taken
    ("g7",    ((-6000, -2000), (-6000, 20000)), "",  "q",    "empty",  ("0", -6000, -2000, -6000, 20000),  "name_unknown"),
    # Revit grid turned 0.15 deg about its middle: ends stay within 37 mm, still not the same grid
    ("gD",    ((-2000, 12000), (26000, 12000)), "D", "p",    "text",
     ("D", -2000, 12000 + 14000 * math.tan(math.radians(0.15)), 26000, 12000 - 14000 * math.tan(math.radians(0.15))),
     "angle_mismatch"),
]


def _grid_expected():
    status = {}
    for c in GRID_CASES:
        status[c[6]] = status.get(c[6], 0) + 1
    return {"status": status,
            "dwg": sum(1 for c in GRID_CASES if c[1] is not None),
            "revit": sum(1 for c in GRID_CASES if c[5] is not None),
            "paired": sum(1 for c in GRID_CASES if c[1] is not None and c[5] is not None),
            "short_segments": 1}


GRID_EXPECTED = _grid_expected()


def _bubble(doc, msp, centre, label, style, k, n):
    cx, cy = centre
    if style == "empty":
        msp.add_circle((cx / k, cy / k), R / k, dxfattribs={"layer": GRID})
    elif style == "text":
        msp.add_circle((cx / k, cy / k), R / k, dxfattribs={"layer": GRID})
        t = msp.add_text(label, height=300 / k, dxfattribs={"layer": GTXT})
        t.set_placement((cx / k, cy / k), align=ezdxf.enums.TextEntityAlignment.MIDDLE_CENTER)
    else:
        name = "GRIDBUBBLE_%d" % n
        if name not in doc.blocks:
            blk = doc.blocks.new(name)
            blk.add_circle((0, 0), R / k, dxfattribs={"layer": "0"})
            blk.add_attdef("GRIDNO", (0, 0), dxfattribs={"height": 300 / k, "layer": "0"})
        ref = msp.add_blockref(name, (cx / k, cy / k), dxfattribs={"layer": GRID})
        ref.add_attrib("GRIDNO", label, (cx / k, cy / k), dxfattribs={"height": 300 / k, "layer": GTXT})


def _draw_grids(doc, msp, k):
    for n, (key, line, label, end, style, _, _) in enumerate(GRID_CASES):
        if line is None:
            continue
        (x1, y1), (x2, y2) = line
        if key == "g2":
            ym = (y1 + y2) / 2.0
            msp.add_line((x1 / k, y1 / k), (x1 / k, (ym - 600) / k), dxfattribs={"layer": GRID})
            msp.add_line((x1 / k, (ym + 600) / k), (x2 / k, y2 / k), dxfattribs={"layer": GRID})
        else:
            msp.add_line((x1 / k, y1 / k), (x2 / k, y2 / k), dxfattribs={"layer": GRID})
        if style is None:
            continue
        L = math.hypot(x2 - x1, y2 - y1)
        ux, uy = (x2 - x1) / L, (y2 - y1) / L
        if end in ("q", "both"):
            _bubble(doc, msp, (x2 + ux * R, y2 + uy * R), label, style, k, n)
        if end in ("p", "both"):
            _bubble(doc, msp, (x1 - ux * R, y1 - uy * R), label, style, k, n)
    # distractors: an off-axis labelled circle near g6's top end, a loose text beside g7's empty bubble
    msp.add_circle((25200 / k, 20400 / k), R / k, dxfattribs={"layer": GRID})
    msp.add_text("Z", height=300 / k, dxfattribs={"layer": GTXT}).set_placement(
        (25200 / k, 20400 / k), align=ezdxf.enums.TextEntityAlignment.MIDDLE_CENTER)
    msp.add_text("99", height=300 / k, dxfattribs={"layer": GTXT}).set_placement(
        (-5100 / k, 20400 / k), align=ezdxf.enums.TextEntityAlignment.MIDDLE_CENTER)
    # a second labelled circle further out on g1's axis: the bubble nearest the line end wins
    msp.add_circle((0, 21300 / k), R / k, dxfattribs={"layer": GRID})
    msp.add_text("Q", height=300 / k, dxfattribs={"layer": GTXT}).set_placement(
        (0, 21300 / k), align=ezdxf.enums.TextEntityAlignment.MIDDLE_CENTER)
    # short noise, kept off every grid's axis: a piece collinear with a grid merges into it by design
    msp.add_line((40000 / k, -5000 / k), (40500 / k, -5000 / k), dxfattribs={"layer": GRID})

INSUNITS_MM_PER_UNIT = {4: 1.0, 5: 10.0, 6: 1000.0}
BLOCK_INSERTS = sum(1 for c in CASES if c[1] is not None) + 2   # + duplicate + tiny


def build(out_dir, insunits=4, layer=COL, as_insert=False, beam_layer=None, grid_layer=None, labels=False,
          header=None, origin=(0, 0), unit_scale=None, only_revit=None, output_dir=None):
    """Write fixture.dxf and input.json into out_dir; return the input.json path.

    insunits: DXF $INSUNITS code; the drawing is written in that unit, Revit data stays in mm.
    layer: column layer name passed to the worker (pass a wrong one to test the 0-item guard).
    beam_layer: beam layer passed to the worker; None leaves beams unaudited (they are always drawn).
    grid_layer: same for grids; the bubble text layer GTXT is passed along with it.
    labels: pass the column / beam text layers so labels are checked against Revit type names
            (the texts are always drawn).
    as_insert: draw every column as a block reference (see _draw_as_insert), plus a decoy
               column-sized block on a furniture layer that must not be read.
    header: $INSUNITS code written to the header when it should differ from the unit the
            drawing is really in (0 = unitless, or a code the worker has no factor for).
    origin: transform origin (mm) handed to the worker; non-zero simulates a misplaced CAD link.
    unit_scale: unitScaleMm override in the payload (None = let the worker decide).
    only_revit: keep only these column case keys on the Revit side (simulates an unbuilt floor).
    output_dir: outputDir in the payload, where the worker writes issues.csv (None = no sheet).
    """
    k = INSUNITS_MM_PER_UNIT[insunits]
    doc = ezdxf.new()
    doc.header["$INSUNITS"] = insunits if header is None else header
    doc.layers.add(COL)
    msp = doc.modelspace()
    shapes = [c[1] for c in CASES if c[1] is not None] + [CASES[DUPLICATE_OF][1], TINY]
    for n, shape in enumerate(shapes):
        if as_insert:
            _draw_as_insert(doc, msp, shape, k, n)
        else:
            _draw(msp, shape, k)
    if as_insert:
        decoy = doc.blocks.new("DECOY")
        _draw(decoy, ("rect", 0, 0, 600, 800, 0), k, layer="0")
        msp.add_blockref("DECOY", (40000 / k, 0), dxfattribs={"layer": "A-FURN"})
    msp.add_lwpolyline([(30000 / k, 0), (31000 / k, 0), (31000 / k, 1000 / k)], dxfattribs={"layer": COL})
    msp.add_line((30000 / k, 5000 / k), (32000 / k, 5000 / k), dxfattribs={"layer": COL})
    doc.layers.add(BEAM)
    _draw_beams(msp, k)
    doc.layers.add(GRID)
    doc.layers.add(GTXT)
    _draw_grids(doc, msp, k)
    for key, dwg, _, _, _ in CASES:                       # column label 700 mm above the centre
        if key in COL_LABELS:
            msp.add_text(COL_LABELS[key][0], height=250 / k, dxfattribs={"layer": COL_TXT}).set_placement(
                (dwg[1] / k, (dwg[2] + 700) / k), align=ezdxf.enums.TextEntityAlignment.MIDDLE_CENTER)
    for key, dwg, _, _ in BEAM_CASES:                     # beam label 500 mm off the centreline middle
        if key in BEAM_LABELS:
            _, x1, y1, x2, y2 = dwg[:5]
            msp.add_text(BEAM_LABELS[key][0], height=250 / k, dxfattribs={"layer": BEAM_TXT}).set_placement(
                ((x1 + x2) / 2.0 / k, ((y1 + y2) / 2.0 + 500) / k),
                align=ezdxf.enums.TextEntityAlignment.MIDDLE_CENTER)
    dxf_path = os.path.join(out_dir, "fixture.dxf")
    doc.saveas(dxf_path)

    columns = []
    for i, (key, _, rv, _, _) in enumerate(CASES):
        if rv is None or (only_revit is not None and key not in only_revit):
            continue
        x, y, b, h, rot = rv
        columns.append({"id": 1000 + i, "x": x, "y": y, "b": b, "h": h, "rotationDeg": rot,
                        "typeName": COL_LABELS[key][1] if key in COL_LABELS else "%dx%d" % (b, h),
                        "familyName": "RC Column", "key": key})
    beams = []
    for i, (key, _, rv, _) in enumerate(BEAM_CASES):
        for j, (x1, y1, x2, y2, b) in enumerate(rv):
            beams.append({"id": 5000 + 10 * i + j, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "b": b, "h": 700,
                          "typeName": BEAM_LABELS[key][1] if key in BEAM_LABELS else "B_%dx700" % b,
                          "usage": "Girder", "key": key})
    grids = []
    for i, c in enumerate(GRID_CASES):
        if c[5] is not None:
            name, x1, y1, x2, y2 = c[5]
            grids.append({"id": 9000 + i, "name": name, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "key": c[0]})
    layers = {"column": layer}
    if labels:
        layers["columnText"] = COL_TXT
        layers["beamText"] = BEAM_TXT
    if beam_layer:
        layers["beam"] = beam_layer
    if grid_layer:
        layers["grid"] = grid_layer
        layers["gridText"] = GTXT
    payload = {
        "schema": 1,
        "cadPath": dxf_path,
        "unitScaleMm": unit_scale,
        "outputDir": output_dir,
        "transform": {"originMm": [origin[0], origin[1], 0],
                      "basisX": [1, 0, 0], "basisY": [0, 1, 0], "basisZ": [0, 0, 1]},
        "layers": layers,
        "revit": {"columns": columns, "beams": beams, "grids": grids},
    }
    in_path = os.path.join(out_dir, "input.json")
    with open(in_path, "w", encoding="utf-8") as f:
        json.dump(payload, f, ensure_ascii=False)
    return in_path
