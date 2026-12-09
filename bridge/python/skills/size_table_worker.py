"""Structural size table parser.

Input is the TEXT/MTEXT of one CAD layer as [{"text", "x", "y", "height"?}]. Pure Python, no ezdxf,
so the rules are unit-tested without a drawing (tests/python/test_size_table.py).
Named *_worker.py so the deploy step that ships workers next to RevitMCP.dll ships it too: the export
tool runs it as a CLI and ezdxf_worker.py imports it.

Table shape this reads (Taiwanese structural sheets):
    a header row "編號 | 尺寸" repeated once per half (one or more halves side by side);
    in each half a category column (柱 / 大梁 / 小梁 / 基礎 / 板厚 / ...) left of the codes, where a
    category label applies to the rows below it until the next label in that half;
    a code cell is a comma list of codes, "a1~a4" ranges on the last number, or "其餘 X開頭";
    a code cell ending in a comma continues on the next row, which has no size;
    the unit on a line like "單位：cm".
Columns are found by clustering the start x of the body texts and naming the cluster nearest
each header; text right of the last size column (notes) and above the header is not the table.
Rows that look like members but cannot be read go to "unparsed", never silently away.
"""
import re

MEMBER_KINDS = {"柱": "column", "大梁": "beam", "小梁": "beam"}
UNIT_MM = {"mm": 1.0, "cm": 10.0, "m": 1000.0}

_SIZE = re.compile(r"^\s*(\d+(?:\.\d+)?)\s*[xX×＊*]\s*(\d+(?:\.\d+)?)\s*$")
_CODE = re.compile(r"^[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*$")
_UNIT = re.compile(r"單位\s*[:：]\s*(mm|cm|m)\b", re.IGNORECASE)
_REST = re.compile(r"^其餘\s*(\S+?)\s*開頭$")
_RANGE = re.compile(r"^(.*?)(\d+)\s*~\s*(.*?)(\d+)$")
_SPLIT = re.compile(r"[,，、]")


def parse_size(s):
    """'60x90' / '60X90' / '60×90' -> (60.0, 90.0); anything else -> None."""
    m = _SIZE.match(s or "")
    return (float(m.group(1)), float(m.group(2))) if m else None


def is_code(s):
    """A member code: letters/digits with '-' joins, starting with a letter. '(1FL-20)' is not."""
    return bool(_CODE.match((s or "").strip()))


def filter_labels(labels):
    """Keep labels whose text is a code (text stripped); return (kept, number dropped)."""
    kept = []
    for lb in labels:
        s = (lb.get("text") or "").strip()
        if is_code(s):
            kept.append(dict(lb, text=s))
    return kept, len(labels) - len(kept)


def _compact(s):
    return re.sub(r"\s+", "", s or "")


def _clusters(xs, gap):
    out = []
    for x in sorted(xs):
        if out and x - out[-1][-1] <= gap:
            out[-1].append(x)
        else:
            out.append([x])
    return [(c[0], c[-1]) for c in out]


def parse_table(texts, default_unit=None):
    """Return {"unit", "factor", "rules": [...], "skipped": {section: rows}, "unparsed": [...]}."""
    items = [dict(t, text=(t.get("text") or "").strip()) for t in texts if (t.get("text") or "").strip()]

    unit = None
    for t in items:
        m = _UNIT.search(t["text"])
        if m:
            unit = m.group(1).lower()
            break
    unit = unit or default_unit
    if unit not in UNIT_MM:
        raise ValueError("尺寸表沒有單位列（例如「單位：cm」），也沒有給 default_unit")

    code_heads = sorted((t for t in items if _compact(t["text"]) == "編號"), key=lambda t: t["x"])
    size_heads = sorted((t for t in items if _compact(t["text"]) == "尺寸"), key=lambda t: t["x"])
    if not code_heads or len(code_heads) != len(size_heads):
        raise ValueError("找不到尺寸表表頭（「編號」「尺寸」成對）")

    heights = sorted(t.get("height") or 0 for t in items if t.get("height"))
    h = heights[len(heights) // 2] if heights else 40.0
    head_y = code_heads[0]["y"]
    body = [t for t in items if t["y"] < head_y - h / 2]

    cols = _clusters([t["x"] for t in body], 1.5 * h)

    def nearest(x):
        return min(range(len(cols)), key=lambda i: abs(cols[i][0] - x))

    halves = []
    for ch, sh in zip(code_heads, size_heads):
        ci, si = nearest(ch["x"]), nearest(sh["x"])
        cat = ci - 1 if ci > 0 and all(ci - 1 != hv["size"] for hv in halves) else None
        halves.append({"cat": cat, "code": ci, "size": si})

    def col_of(x):
        for i, (lo, hi) in enumerate(cols):
            if lo <= x <= hi:
                return i
        return None

    # rows by y, top to bottom
    rows = []
    for t in sorted(body, key=lambda t: -t["y"]):
        if rows and abs(rows[-1][0]["y"] - t["y"]) <= 0.75 * h:
            rows[-1].append(t)
        else:
            rows.append([t])

    factor = UNIT_MM[unit]
    rules, skipped, unparsed = [], {}, []
    for hv in halves:
        section, open_rule = None, None
        for row in rows:
            cell = {"cat": None, "code": None, "size": None}
            for t in row:
                c = col_of(t["x"])
                for role in ("cat", "code", "size"):
                    if c is not None and c == hv[role]:
                        cell[role] = t
            if cell["cat"] is not None:
                section, open_rule = cell["cat"]["text"], None
            if cell["code"] is None or section is None:
                continue
            kind = MEMBER_KINDS.get(section)
            if kind is None:
                skipped[section] = skipped.get(section, 0) + 1
                continue
            code_text = cell["code"]["text"]
            if cell["size"] is None:
                if open_rule is not None:                     # continuation of a comma-ended cell
                    _add_codes(open_rule, code_text, unparsed, cell["code"])
                    open_rule = open_rule if code_text.rstrip().endswith((",", "，")) else None
                else:
                    unparsed.append({"text": code_text, "reason": "沒有尺寸，上一列也不是逗號結尾"})
                continue
            size = parse_size(cell["size"]["text"])
            if size is None:
                unparsed.append({"text": code_text, "reason": "尺寸讀不出寬x深：" + cell["size"]["text"]})
                open_rule = None
                continue
            rule = {"kind": kind, "section": section, "w": size[0] * factor, "d": size[1] * factor,
                    "explicit": [], "ranges": [], "prefixes": [], "text": code_text}
            _add_codes(rule, code_text, unparsed, cell["code"])
            rules.append(rule)
            open_rule = rule if code_text.rstrip().endswith((",", "，")) else None

    return {"unit": unit, "factor": factor, "rules": rules, "skipped": skipped, "unparsed": unparsed}


def _add_codes(rule, code_text, unparsed, src):
    if rule["text"] != code_text:
        rule["text"] = rule["text"] + " " + code_text
    for piece in _SPLIT.split(code_text):
        piece = piece.strip()
        if not piece:
            continue
        m = _REST.match(piece)
        if m:
            rule["prefixes"].append(m.group(1))
            continue
        m = _RANGE.match(piece)
        if m and m.group(1) == m.group(3) and is_code(m.group(1) + m.group(2)):
            rule["ranges"].append((m.group(1), int(m.group(2)), int(m.group(4))))
            continue
        if is_code(piece):
            rule["explicit"].append(piece)
        else:
            unparsed.append({"text": piece, "reason": "編號格式讀不懂（" + src["text"] + "）"})


def lookup(table, code, kind):
    """Size for a member code: explicit > range > 其餘 prefix (longest prefix wins). None if no rule."""
    rules = [r for r in table["rules"] if r["kind"] == kind]
    for r in rules:
        if code in r["explicit"]:
            return _hit(r, "explicit")
    for r in rules:
        for prefix, lo, hi in r["ranges"]:
            if code.startswith(prefix) and code[len(prefix):].isdigit() and lo <= int(code[len(prefix):]) <= hi:
                return _hit(r, "range")
    best = None
    for r in rules:
        for prefix in r["prefixes"]:
            if code.startswith(prefix) and (best is None or len(prefix) > best[0]):
                best = (len(prefix), r)
    return _hit(best[1], "default") if best else None


def _hit(rule, source):
    return {"w": rule["w"], "d": rule["d"], "source": source, "rule": rule["text"], "section": rule["section"]}


# ---------------------------------------------------------------- CSV
# The import tools read only a CSV a person has reviewed: the drawing's table can be incomplete
# (a real drawing left one beam code out) and only a person can add the missing row.

CSV_FIELDS = ["類別", "編號", "寬mm", "深mm", "來源"]
_REST_CODE = "其餘 {}開頭"


def to_csv_rows(table):
    """One row per code (ranges expanded); each 其餘 prefix stays one row. Table order is kept."""
    rows = []
    for r in table["rules"]:
        codes = list(r["explicit"])
        for prefix, lo, hi in r["ranges"]:
            codes += ["%s%d" % (prefix, n) for n in range(lo, hi + 1)]
        codes += [_REST_CODE.format(p) for p in r["prefixes"]]
        rows += [{"category": r["section"], "code": c, "w": r["w"], "d": r["d"], "source": r["text"]} for c in codes]
    return rows


def _num(v):
    return str(int(v)) if float(v).is_integer() else str(v)


def write_csv(rows, path, overwrite=False):
    """UTF-8 with BOM (Excel opens it as UTF-8). Refuses to replace an existing file unless overwrite."""
    import csv
    import os
    if os.path.exists(path) and not overwrite:
        raise FileExistsError("已有 %s；人工改過的內容會被蓋掉，確定要覆寫請加 overwrite" % path)
    folder = os.path.dirname(path)
    if folder:
        os.makedirs(folder, exist_ok=True)
    with open(path, "w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f)
        w.writerow(CSV_FIELDS)
        for r in rows:
            w.writerow([r["category"], r["code"], _num(r["w"]), _num(r["d"]), r["source"]])


def load_csv(path):
    """Read a reviewed CSV. Every bad line is reported (by line number) in one ValueError."""
    import csv
    with open(path, encoding="utf-8-sig", newline="") as f:
        lines = list(csv.reader(f))
    if not lines or [c.strip() for c in lines[0][:len(CSV_FIELDS)]] != CSV_FIELDS:
        raise ValueError("%s 的表頭應為「%s」" % (path, ",".join(CSV_FIELDS)))
    rows, errors, seen = [], [], {}
    for n, cells in enumerate(lines[1:], start=2):
        cells = [c.strip() for c in cells] + [""] * (len(CSV_FIELDS) - len(cells))
        if not any(cells):
            continue
        category, code, ws, ds, source = cells[:5]
        kind = MEMBER_KINDS.get(category)
        if kind is None:
            errors.append("第 %d 行：類別「%s」不是 柱／大梁／小梁" % (n, category))
            continue
        m = _REST.match(code)
        if not m and not is_code(code):
            errors.append("第 %d 行：編號「%s」不是編號，也不是「其餘 X開頭」" % (n, code))
            continue
        try:
            w, d = float(ws), float(ds)
        except ValueError:
            errors.append("第 %d 行：寬深要是數字（%s、%s）" % (n, ws, ds))
            continue
        if w <= 0 or d <= 0:
            errors.append("第 %d 行：寬深要大於 0（%s、%s）" % (n, ws, ds))
            continue
        key = (kind, code)
        if key in seen:
            prev = seen[key]
            if (prev["w"], prev["d"]) != (w, d):
                errors.append("編號 %s 第 %d 行 %sx%s 與第 %d 行 %sx%s 衝突"
                              % (code, prev["line"], _num(prev["w"]), _num(prev["d"]), n, _num(w), _num(d)))
            continue
        row = {"kind": kind, "category": category, "code": code, "prefix": m.group(1) if m else None,
               "w": w, "d": d, "source": source, "line": n}
        seen[key] = row
        rows.append(row)
    if errors:
        raise ValueError("%s 有 %d 處錯誤：\n" % (path, len(errors)) + "\n".join(errors))
    return rows


def lookup_csv(rows, code, kind):
    """Explicit code first, then the longest matching 其餘 prefix. None if nothing applies."""
    for r in rows:
        if r["kind"] == kind and r["prefix"] is None and r["code"] == code:
            return _csv_hit(r, "explicit")
    best = None
    for r in rows:
        if r["kind"] == kind and r["prefix"] is not None and code.startswith(r["prefix"]):
            if best is None or len(r["prefix"]) > len(best["prefix"]):
                best = r
    return _csv_hit(best, "default") if best else None


def _csv_hit(row, source):
    return {"w": row["w"], "d": row["d"], "source": source, "rule": row["source"], "line": row["line"],
            "category": row["category"]}


# ---------------------------------------------------------------- CLI

def read_layer_texts(path, layer):
    """TEXT/MTEXT on one layer of a DXF (or a DWG through ODA File Converter)."""
    import ezdxf
    if path.lower().endswith(".dwg"):
        from ezdxf.addons import odafc
        doc = odafc.readfile(path)
    else:
        doc = ezdxf.readfile(path)
    out = []
    for e in doc.modelspace().query("TEXT MTEXT"):
        if e.dxf.layer != layer:
            continue
        if e.dxftype() == "TEXT":
            h = e.dxf.get("halign", 0)
            p = e.dxf.align_point if (h != 0 and e.dxf.hasattr("align_point")) else e.dxf.insert
            out.append({"text": e.dxf.text, "x": p.x, "y": p.y, "height": e.dxf.get("height", 0)})
        else:
            out.append({"text": e.plain_text(), "x": e.dxf.insert.x, "y": e.dxf.insert.y,
                        "height": e.dxf.get("char_height", 0)})
    return out


def main(argv):
    import json
    usage = "usage: size_table_worker.py export <dxf|dwg> <layer> <csv> [--overwrite]"
    args = [a for a in argv[1:] if a != "--overwrite"]
    if len(args) != 4 or args[0] != "export":
        print(json.dumps({"success": False, "error": usage}))
        return 1
    _, cad, layer, csv_path = args
    try:
        texts = read_layer_texts(cad, layer)
        if not texts:
            raise ValueError("圖層「%s」沒有文字" % layer)
        table = parse_table(texts)
        rows = to_csv_rows(table)
        write_csv(rows, csv_path, overwrite="--overwrite" in argv)
    except (ValueError, FileExistsError, OSError, IOError) as e:
        print(json.dumps({"success": False, "error": str(e)}))
        return 1
    print(json.dumps({"success": True, "path": csv_path, "rows": len(rows), "rules": len(table["rules"]),
                      "unit": table["unit"], "skipped": table["skipped"], "unparsed": table["unparsed"]}))
    return 0


if __name__ == "__main__":
    import sys
    sys.exit(main(sys.argv))
