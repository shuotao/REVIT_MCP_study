"""Mutation probes for bridge/python/skills/dwg_audit_worker.py: every guard must turn the suite red.

Usage (the same Python as the tests, i.e. one with ezdxf):
    py -3 tests/python/mutate_dwg_audit.py              # every probe, about 15 minutes
    py -3 tests/python/mutate_dwg_audit.py M51,M55      # a subset, by id
    py -3 tests/python/mutate_dwg_audit.py --restore    # after an interrupted run, see below

Each probe rewrites the worker with one mutant, runs test_dwg_audit_worker.py, and puts the
original bytes back. A probe whose anchor is not found exactly once is a SKIP, and a SKIP is
not a catch. Exit 0 = every probe caught, 1 = any SKIP or SURVIVED, 2 = refused to start
(suite red before probing, or leftovers of an interrupted run).

Only test_dwg_audit_worker.py runs under a mutant. test_mutate_dwg_audit.py reads the worker
to check these anchors, so it goes red under every mutant and would make each one look caught.

Interrupted runs: the original worker is copied to <worker>.mutate-backup before the first
probe and removed once the original is written back. Ctrl+C restores. A killed
process (closed terminal, ended session) leaves the worker holding a mutant and the backup in
place; the next run then refuses to start until --restore copies the backup back. That is how
a mutant once outlived its run here (2026-10-30, M72) and turned the next session's suite red.
Do not edit the worker while probes run: the edit is overwritten on restore.
"""
import os
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
WORKER = os.path.join(ROOT, "bridge", "python", "skills", "dwg_audit_worker.py")
SUITE = "test_dwg_audit_worker.py"
BACKUP_SUFFIX = ".mutate-backup"

# (id + description, anchor that must occur exactly once in the worker, replacement)
MUTANTS = [
    ("M2 fill ratio", "RECT_FILL = 0.9", "RECT_FILL = 0.5"),
    ("M3 swapped branch", 'return "swapped"', 'return "size_mismatch"'),
    ("M5 exact threshold", "EXACT = 5.0", "EXACT = 50.0"),
    ("M6 ascii stdout", "ensure_ascii=True", "ensure_ascii=False"),
    ("M7 dedup", "dup += 1\n", "kept.append(c)\n"),
    ("M8 line loops", "for pts, hs in loops:", "for pts, hs in []:"),
    ("M9 unit scale", "x, y = p[0] * self.s, p[1] * self.s", "x, y = p[0], p[1]"),
    ("M10 rotation check", 'return "rotation_mismatch"\n    if _close(along_b', 'along_b, along_h = l1, l2\n    if _close(along_b'),
    ("M11 size filter", 'excluded["size_out_of_range"] = excluded.get("size_out_of_range", 0) + 1\n            continue',
     'pass'),
    ("M12 column one-to-one", "if i in ud or j in ur:\n            continue\n        ud.add(i)\n        ur.add(j)\n        c, r = dwg[i], revit[j]",
     "if False:\n            continue\n        ud.add(i)\n        ur.add(j)\n        c, r = dwg[i], revit[j]"),
    ("M30 beam one-to-one", "if i in ud or j in ur:\n            continue\n        ud.add(i)\n        ur.add(j)\n        c, r = dwg[i], rv[j]\n        st = ",
     "if False:\n            continue\n        ud.add(i)\n        ur.add(j)\n        c, r = dwg[i], rv[j]\n        st = "),
    ("M41 grid one-to-one", "if i in ud or j in ur:\n            continue\n        ud.add(i)\n        ur.add(j)\n        c, r = dwg[i], rv[j]\n        name",
     "if False:\n            continue\n        ud.add(i)\n        ur.add(j)\n        c, r = dwg[i], rv[j]\n        name"),
    ("M31 shared-line tie", "if up[c[0]] <= down[c[0]] + JOIN_TOL and", "if up[c[0]] < down[c[0]] and"),
    ("M13 schema check", 'if payload.get("schema") != SCHEMA:', "if False:"),
    ("M14 no layer-0 inheritance", 'lyr = parent_layer if (parent_layer is not None and own == "0") else own',
     "lyr = own"),
    ("M15 always insert layer", 'lyr = parent_layer if (parent_layer is not None and own == "0") else own',
     "lyr = parent_layer if parent_layer is not None else own"),
    ("M16 no block explode", "for item in walk(children, stats, lyr, h, top or h, depth + 1):", "for item in []:"),
    ("M17 one block level only", "if depth >= MAX_BLOCK_DEPTH:", "if depth >= 1:"),
    ("M18 top = innermost", "for item in walk(children, stats, lyr, h, top or h, depth + 1):",
     "for item in walk(children, stats, lyr, h, h, depth + 1):"),
    ("M19 block handle reuse", 'h = e.dxf.handle if parent_handle is None else "%s/%d" % (parent_handle, i)',
     'h = e.dxf.handle if parent_handle is None else parent_handle'),
    ("M20 end-cap guard", "if ov1 - ov0 < max(MIN_OVERLAP, sep):", "if ov1 - ov0 < MIN_OVERLAP:"),
    ("M21 mutual sides",
     "pairs = [c for c in cand if up[c[0]] <= down[c[0]] + JOIN_TOL and down[c[1]] <= up[c[1]] + JOIN_TOL]",
     "pairs = list(cand)"),
    ("M22 adjacency", "            if not blocked:\n                cand.append", "            if True:\n                cand.append"),
    ("M23 single threshold", "if l[2] - l[1] >= SINGLE_MIN:", "if False:"),
    ("M24 merge collinear", "        lines = _merge_collinear(lines)\n", "\n"),
    ("M25 no break pass", "            if ratio >= 0.5:", "            if False:"),
    ("M26 beam width check", 'st = "size_mismatch" if not width_ok(c["w"], r["b"]) else', 'st = "size_mismatch" if False else'),
    ("M27 coverage parallel", 'if _angle_between(c["p"], c["q"], r["p"], r["q"]) <= PAR_TOL and _pt_seg(pt, r["p"], r["q"]) <= TOL:',
     'if _pt_seg(pt, r["p"], r["q"]) <= TOL:'),
    ("M28 direction wrap", "    if len(groups) > 1 and groups[0][0][0] + 180.0 - groups[-1][-1][0] <= DIR_TOL:",
     "    if False:"),
    ("M32 bubble on axis", "if abs(-(cx - end[0]) * d[1] + (cy - end[1]) * d[0]) > BUBBLE_AXIS * r:", "if False:"),
    ("M33 text inside bubble", "if math.hypot(x - cx, y - cy) <= TEXT_IN * r]", "]"),
    ("M34 nearest bubble", "if best is None or dist < best[0]:", "if best is None or dist > best[0]:"),
    ("M35 bubble at start end", "labels = [x for x in (_bubble_label(p, (-d[0], -d[1]), circles, texts),",
     "labels = [x for x in (None,"),
    ("M36 attrib values", 'for n, a in enumerate(getattr(e, "attribs", ())):', "for n, a in enumerate(()):"),
    ("M37 grid angle status", "elif _angle_between(c[\"p\"], c[\"q\"], r[\"p\"], r[\"q\"]) > GRID_ANG_TOL:", "elif False:"),
    ("M38 grid label compare", 'elif c["label"] != name:', "elif False:"),
    ("M39 grid pieces merge", "        for g in groups:\n            c = g[0][0]", "        for g in [[l] for gg in groups for l in gg]:\n            c = g[0][0]"),
    ("M40 grid min length", "if t1 - t0 < GRID_MIN:", "if False:"),
    ("M42 code cut", "if ch in _CODE_END:", "if False:"),
    ("M43 code boundary", 'return rest == "" or not (rest[0].isascii() and rest[0].isalnum())', "return True"),
    ("M44 ascii boundary", "not (rest[0].isascii() and rest[0].isalnum())", "not rest[0].isalnum()"),
    ("M45 case-sensitive", "if not code or not tn.startswith(code):", "if not code or not tn.lower().startswith(code.lower()):"),
    ("M46 text picks nearest", "if d <= max_d and (best is None or d < best[0]):", "if d <= max_d and best is None:"),
    ("M47 nearest text wins", "(best[1] not in got or best[0] < got[best[1]][0])", "True"),
    ("M48 column label check", "st = column_shape_status(c, r) or label_status(c, r)", "st = column_shape_status(c, r)"),
    ("M49 beam label check", 'else label_status(c, r["r"])', "else None"),
    ("M50 label reach", "if d <= max_d and (best is None", "if True and (best is None"),
    ("M51 misalignment flag", "mis = (math.hypot(dx, dy) > MISALIGN", "mis = False and (math.hypot(dx, dy) > MISALIGN"),
    ("M52 suppress issues", "        issues = []\n        code = 4", "        code = 4"),
    ("M53 guess candidates", "GUESS_SCALES = (1.0, 10.0, 1000.0)", "GUESS_SCALES = (1.0,)"),
    ("M54 guess picks best", "best = max(tries,", "best = min(tries,"),
    ("M55 shift must beat as-is", "\n           and shifted > 2 * as_is)", ")"),
    ("M62 twice, not once", "and shifted > 2 * as_is)", "and shifted > as_is)"),
    ("M56 shift pairs enough", "shifted >= max(3, 0.5 * min(len(dwg_pts), len(rv_pts)))", "shifted >= 0"),
    ("M57 exit 4", "code = 4", "code = 0"),
    ("M58 beam vote fallback", "if len(align[0]) < 3:", "if False:"),
    ("M59 insunits path", "elif INSUNITS_MM.get(ins) is not None:", "elif False:"),
    ("M60 tie prefers mm", "-GUESS_SCALES.index(t[0])", "GUESS_SCALES.index(t[0])"),
    ("M61 misalign threshold", "MISALIGN = 500.0", "MISALIGN = 50000.0"),
    ("M63 csv BOM", 'encoding="utf-8-sig", newline=""', 'encoding="utf-8", newline=""'),
    ("M64 unknown field raises", 'extrasaction="raise"', 'extrasaction="ignore"'),
    ("M65 blank verdict", 'row = dict(i, verdict="")', 'row = dict(i, verdict="?")'),
    ("M73 quote doubling", ".replace('\"', '\"\"')", ""),
    ("M74 wrap identifiers", "row[k] = _excel_text(row[k])", "pass"),
    ("M75 empty stays empty", "if row.get(k) is not None:", "if k in row:"),
    ("M76 labels protected too", 'CSV_TEXT_FIELDS = ("dwgHandle", "dwgLabel",', 'CSV_TEXT_FIELDS = ("dwgHandle",'),
    ("M66 sheet after withholding", 'write_issues_csv(payload["outputDir"], issues)',
     'write_issues_csv(payload["outputDir"], run["issues"])'),
    ("M67 per-kind row count", 'sum(1 for i in issues if i["kind"] == name)', "len(issues)"),
    ("M68 withheld note", "if withheld:\n            line +=", "if False:\n            line +="),
    ("M69 fail note", 'if k.get("fail"):', "if False:"),
    ("M70 unaudited line", 'lines.append("%s: not audited" % name)', "pass"),
    ("M71 no dir no sheet", 'if payload.get("outputDir") else None', "if True else None"),
    ("M72 identity first", 'CSV_FIELDS = ["kind", "status",', 'CSV_FIELDS = ["status", "kind",'),
    ("M29 beam zero guard", "        if k[\"counts\"][\"dwg\"] == 0:", "        if False:"),
    # Found in a live smoke test: the shared-line tie is within JOIN_TOL, each side of the test on its own
    ("M77 exact tie, lower line", "up[c[0]] <= down[c[0]] + JOIN_TOL and", "up[c[0]] <= down[c[0]] and"),
    ("M78 exact tie, upper line", "and down[c[1]] <= up[c[1]] + JOIN_TOL]", "and down[c[1]] <= up[c[1]]]"),
    ("M79 tie too wide", "+ JOIN_TOL and down[c[1]] <= up[c[1]] + JOIN_TOL]", "+ 5.0 and down[c[1]] <= up[c[1]] + 5.0]"),
]


class Refused(Exception):
    """The harness will not probe: the suite is red, or an interrupted run left a mutant behind."""


def suite_command():
    return [sys.executable, "-m", "unittest", "discover", "-s", HERE, "-p", SUITE]


def run_suite():
    return subprocess.run(suite_command(), cwd=ROOT, capture_output=True).returncode


def _read(path):
    with open(path, "rb") as f:
        return f.read()


def _write(path, data):
    with open(path, "wb") as f:
        f.write(data)


def restore(src):
    """Copy the backup of an interrupted run back over the worker and drop it."""
    bak = src + BACKUP_SUFFIX
    if not os.path.exists(bak):
        raise Refused("no %s to restore from" % bak)
    shutil.copyfile(bak, src)
    os.remove(bak)


def probe(src, mutants, run=run_suite, out=print):
    """Run each mutant against the suite; return [(name, "caught" | "SURVIVED" | "SKIP")]."""
    bak = src + BACKUP_SUFFIX
    if os.path.exists(bak):
        raise Refused("%s exists: an earlier run was interrupted and the worker may still hold a mutant;"
                      " run with --restore first" % bak)
    orig = _read(src)
    if run() != 0:
        raise Refused("the suite is red before probing; fix that first")
    shutil.copyfile(src, bak)
    text = orig.decode("utf-8").replace("\r\n", "\n")
    results = []
    try:
        for name, old, new in mutants:
            n = text.count(old)
            if n != 1:
                results.append((name, "SKIP"))
                out("%-28s SKIP: anchor found %d times" % (name, n))
                continue
            _write(src, text.replace(old, new).encode("utf-8"))
            rc = run()
            results.append((name, "caught" if rc != 0 else "SURVIVED"))
            out("%-28s %s" % (name, results[-1][1]))
    finally:
        _write(src, orig)       # raises if it cannot write, which keeps the backup for --restore
        os.remove(bak)
    return results


def exit_code(results):
    return 0 if all(r == "caught" for _, r in results) else 1


def main(argv):
    try:
        if argv[1:] == ["--restore"]:
            restore(WORKER)
            print("restored %s from its backup" % WORKER)
            return 0
        mutants = MUTANTS
        if len(argv) > 1:
            only = argv[1].split(",")
            mutants = [m for m in MUTANTS if m[0].split()[0] in only]
            unknown = set(only) - set(m[0].split()[0] for m in mutants)
            if unknown:
                raise Refused("unknown probe id(s): %s" % ", ".join(sorted(unknown)))
        results = probe(WORKER, mutants)
    except Refused as e:
        print("refused: %s" % e)
        return 2
    caught = sum(1 for _, r in results if r == "caught")
    print("caught %d/%d" % (caught, len(results)))
    return exit_code(results)


if __name__ == "__main__":
    sys.exit(main(sys.argv))
