"""Tests for bridge/python/skills/size_table_worker.py (structural size table parser).

Run (the parser needs no ezdxf; the Cli cases do; no Revit needed):
    py -3 -m unittest discover -s tests/python -p test_size_table.py -v

The fixture is synthetic. It copies the LAYOUT of the real drawing's table (two halves under one
"code / size" header, category labels down the left of each half, a code cell ending in a comma
that continues on the next row, ranges with "~", "remaining X-prefix" rows, sections that are
not member sizes, a notes column beside the table, a unit line above it) but none of its codes
or sizes: the real drawing is client data and stays out of the repo.
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.join(ROOT, "bridge", "python", "skills"))

import size_table_worker as S  # noqa: E402

SCRIPT = os.path.join(ROOT, "bridge", "python", "skills", "size_table_worker.py")

ROW = 80.0
TOP = 10000.0
# x of each column; the real table puts category labels left of the codes, codes left-aligned
L_CAT, L_CODE, L_SIZE = 1000.0, 1140.0, 2030.0
R_CAT, R_CODE, R_SIZE = 2320.0, 2450.0, 3340.0
NOTES = 3640.0


def t(text, x, y):
    return {"text": text, "x": x, "y": y}


def table(unit=True, header=True):
    rows = []
    if unit:
        rows.append(t("單位：cm", 3400.0, TOP + 82.0))
    rows.append(t("結構尺寸表", 1000.0, TOP + 80.0))
    if header:
        rows += [t("編        號", 1260.0, TOP), t("尺  寸", 2055.0, TOP),
                 t("編        號", 2580.0, TOP), t("尺  寸", 3370.0, TOP)]
    left = [
        ("柱", "Z0", "50X50"),
        (None, "Z3,Z4,Z7", "80X90"),
        (None, "Z5", "90X80"),
        (None, "其餘 Z開頭", "80X80"),
        ("大梁", "GA1,GB2", "50x65"),
        (None, "GB3,GB4,", "60x60"),
        (None, "GB5", None),                 # continuation of the row above
        (None, "GC1~GC4", "45x70"),
        (None, "其餘 G開頭,HG", "50x80"),
        (None, "GQ9", None),                 # no size, previous code did not end in a comma
        ("小梁", "s1", "25x45"),
    ]
    right = [
        ("小梁", "s2", "30x55"),
        (None, "s3-1~s3-3,s4-1~s4-2", "30x60"),
        ("基礎", "基座 A", "60x300"),
        (None, "F1", "300x300x50"),
        ("板厚", "S1", "t=15"),
        (None, "其餘 S開頭", "t=12"),
        ("材料強度：", "#6~#10 fy=5000", None),
    ]
    for half, (cat_x, code_x, size_x) in ((left, (L_CAT, L_CODE, L_SIZE)), (right, (R_CAT, R_CODE, R_SIZE))):
        for i, (cat, code, size) in enumerate(half):
            y = TOP - 87.0 - i * ROW
            if cat:
                rows.append(t(cat, cat_x, y - 3.0))   # category labels sit a few units off the row
            rows.append(t(code, code_x, y))
            if size:
                rows.append(t(size, size_x, y))
    rows.append(t("註：", NOTES, TOP - 87.0))
    rows.append(t("1.    梁板降板15cm。", NOTES + 80.0, TOP - 87.0))
    rows.append(t("LL=800kgf/m²", NOTES + 80.0, TOP + 240.0))
    return rows


class Parse(unittest.TestCase):
    def setUp(self):
        self.tb = S.parse_table(table())

    def size(self, code, kind):
        hit = S.lookup(self.tb, code, kind)
        return None if hit is None else (hit["w"], hit["d"], hit["source"])

    def test_unit_line_gives_mm_factor(self):
        self.assertEqual(self.tb["unit"], "cm")
        self.assertEqual(self.tb["factor"], 10.0)

    def test_explicit_code_in_a_list(self):
        self.assertEqual(self.size("Z4", "column"), (800.0, 900.0, "explicit"))

    def test_remaining_prefix_row(self):
        self.assertEqual(self.size("Z9", "column"), (800.0, 800.0, "default"))

    def test_explicit_beats_remaining_prefix(self):
        self.assertEqual(self.size("Z5", "column"), (900.0, 800.0, "explicit"))

    def test_continuation_row_joins_the_row_above(self):
        self.assertEqual(self.size("GB4", "beam"), (600.0, 600.0, "explicit"))
        self.assertEqual(self.size("GB5", "beam"), (600.0, 600.0, "explicit"))

    def test_range_expands_last_number(self):
        self.assertEqual(self.size("GC3", "beam"), (450.0, 700.0, "range"))
        self.assertEqual(self.size("GC5", "beam"), (500.0, 800.0, "default"))

    def test_range_ends_are_inclusive(self):
        self.assertEqual(self.size("GC1", "beam"), (450.0, 700.0, "range"))
        self.assertEqual(self.size("GC4", "beam"), (450.0, 700.0, "range"))

    def test_ranges_inside_a_list(self):
        self.assertEqual(self.size("s3-2", "beam"), (300.0, 600.0, "range"))
        self.assertEqual(self.size("s4-2", "beam"), (300.0, 600.0, "range"))
        self.assertIsNone(self.size("s4-3", "beam"))

    def test_explicit_code_on_a_remaining_row(self):
        self.assertEqual(self.size("HG", "beam"), (500.0, 800.0, "explicit"))
        self.assertIsNone(self.size("HG1", "beam"))

    def test_girder_and_secondary_sections_both_serve_beams(self):
        self.assertEqual(self.size("s1", "beam"), (250.0, 450.0, "explicit"))
        self.assertEqual(self.size("GA1", "beam"), (500.0, 650.0, "explicit"))

    def test_right_half_continues_its_own_category(self):
        self.assertEqual(self.size("s2", "beam"), (300.0, 550.0, "explicit"))

    def test_kinds_do_not_leak(self):
        self.assertIsNone(self.size("Z4", "beam"))
        self.assertIsNone(self.size("GA1", "column"))
        self.assertIsNone(self.size("Z9", "beam"))      # the Z default belongs to columns

    def test_case_matters(self):
        self.assertIsNone(self.size("z4", "column"))
        self.assertIsNone(self.size("S1", "beam"))      # slab thickness, not a beam

    def test_non_member_sections_are_skipped_and_counted(self):
        self.assertEqual(self.tb["skipped"], {"基礎": 2, "板厚": 2, "材料強度：": 1})
        self.assertIsNone(self.size("F1", "beam"))
        self.assertIsNone(self.size("基座 A", "beam"))

    def test_row_without_size_and_no_comma_is_reported(self):
        self.assertEqual([u["text"] for u in self.tb["unparsed"]], ["GQ9"])

    def test_notes_and_text_outside_the_table_are_not_rules_or_unparsed(self):
        texts = [u["text"] for u in self.tb["unparsed"]]
        self.assertNotIn("註：", texts)
        self.assertNotIn("1.    梁板降板15cm。", texts)

    def test_rule_count(self):
        # Z0, Z3/4/7, Z5, Z*, GA1/GB2, GB3/4/5, GC1~4, G*/HG, s1, s2, s3~/s4~
        self.assertEqual(len(self.tb["rules"]), 11)


class Rules(unittest.TestCase):
    @staticmethod
    def rule(prefixes, w, d):
        return {"kind": "beam", "section": "大梁", "w": w, "d": d, "explicit": [], "ranges": [],
                "prefixes": prefixes, "text": "其餘"}

    def test_longest_remaining_prefix_wins(self):
        tb = {"rules": [self.rule(["G"], 600.0, 900.0), self.rule(["GY"], 700.0, 700.0)]}
        self.assertEqual(S.lookup(tb, "GY5", "beam")["w"], 700.0)
        self.assertEqual(S.lookup(tb, "GX5", "beam")["w"], 600.0)

    def test_range_with_different_prefixes_is_not_a_range(self):
        rule, unparsed = self.rule([], 0.0, 0.0), []
        S._add_codes(rule, "GC1~HC4", unparsed, {"text": "GC1~HC4"})
        self.assertEqual(rule["ranges"], [])
        self.assertEqual([u["text"] for u in unparsed], ["GC1~HC4"])


class ParseFailures(unittest.TestCase):
    def test_no_header_is_an_error(self):
        with self.assertRaises(ValueError):
            S.parse_table(table(header=False))

    def test_no_unit_without_default_is_an_error(self):
        with self.assertRaises(ValueError):
            S.parse_table(table(unit=False))

    def test_default_unit_used_when_the_line_is_missing(self):
        tb = S.parse_table(table(unit=False), default_unit="cm")
        self.assertEqual(tb["factor"], 10.0)
        self.assertEqual(S.lookup(tb, "Z0", "column")["w"], 500.0)


class Sizes(unittest.TestCase):
    def test_separators(self):
        for s in ("60x90", "60X90", "60×90", " 60 x 90 "):
            with self.subTest(s=s):
                self.assertEqual(S.parse_size(s), (60.0, 90.0))

    def test_not_two_numbers(self):
        for s in ("t=20", "300x300x50", "60", "", "x90"):
            with self.subTest(s=s):
                self.assertIsNone(S.parse_size(s))


class Codes(unittest.TestCase):
    def test_codes(self):
        for s in ("C0", "WG", "b6a-1", "GY4-3", "G4a-2", "TB3", "GX3-0"):
            with self.subTest(s=s):
                self.assertTrue(S.is_code(s))

    def test_not_codes(self):
        for s in ("(1FL-20)", "(GL+132)", "(FL-20)", "", "  ", "60x90", "結構尺寸表", "C1 C2", "-1"):
            with self.subTest(s=s):
                self.assertFalse(S.is_code(s))

    def test_filter_labels_counts_what_it_drops(self):
        labels = [{"text": x} for x in ("GX4-5", "(1FL-20)", "WG", "(GL+132)", " b1 ")]
        kept, ignored = S.filter_labels(labels)
        self.assertEqual([k["text"] for k in kept], ["GX4-5", "WG", "b1"])
        self.assertEqual(ignored, 2)


CSV_HEADER = "類別,編號,寬mm,深mm,來源"


def write_text(path, text, bom=True):
    with open(path, "w", encoding="utf-8-sig" if bom else "utf-8", newline="") as f:
        f.write(text)


class CsvExport(unittest.TestCase):
    def setUp(self):
        self.tb = S.parse_table(table())
        self.rows = S.to_csv_rows(self.tb)
        self.tmp = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def codes(self, category):
        return [r["code"] for r in self.rows if r["category"] == category]

    def test_one_row_per_code_ranges_expanded_remaining_kept(self):
        self.assertEqual(self.codes("柱"), ["Z0", "Z3", "Z4", "Z7", "Z5", "其餘 Z開頭"])
        self.assertEqual(self.codes("大梁"), ["GA1", "GB2", "GB3", "GB4", "GB5", "GC1", "GC2", "GC3", "GC4",
                                             "HG", "其餘 G開頭"])
        self.assertEqual(self.codes("小梁"), ["s1", "s2", "s3-1", "s3-2", "s3-3", "s4-1", "s4-2"])
        self.assertEqual(len(self.rows), 24)

    def test_sizes_in_mm_and_source_cell_kept(self):
        row = next(r for r in self.rows if r["code"] == "GC2")
        self.assertEqual((row["w"], row["d"]), (450.0, 700.0))
        self.assertEqual(row["source"], "GC1~GC4")
        gb5 = next(r for r in self.rows if r["code"] == "GB5")
        self.assertEqual(gb5["source"], "GB3,GB4, GB5")

    def test_file_has_bom_header_and_integer_sizes(self):
        path = os.path.join(self.tmp, "t.csv")
        S.write_csv(self.rows, path)
        raw = open(path, "rb").read()
        self.assertTrue(raw.startswith(b"\xef\xbb\xbf"))
        lines = raw.decode("utf-8-sig").splitlines()
        self.assertEqual(lines[0], CSV_HEADER)
        self.assertIn("柱,Z0,500,500,Z0", lines)

    def test_existing_file_is_not_overwritten_without_flag(self):
        path = os.path.join(self.tmp, "t.csv")
        write_text(path, "hand edited\n")
        with self.assertRaises(FileExistsError):
            S.write_csv(self.rows, path)
        self.assertEqual(open(path, encoding="utf-8-sig").read(), "hand edited\n")
        S.write_csv(self.rows, path, overwrite=True)
        self.assertTrue(open(path, encoding="utf-8-sig").read().startswith(CSV_HEADER))

    def test_round_trip_gives_the_same_answers_as_the_table(self):
        path = os.path.join(self.tmp, "t.csv")
        S.write_csv(self.rows, path)
        loaded = S.load_csv(path)
        for code, kind in (("Z4", "column"), ("Z9", "column"), ("Z5", "column"), ("GB5", "beam"),
                           ("GC1", "beam"), ("GC4", "beam"), ("GC5", "beam"), ("HG", "beam"),
                           ("s4-2", "beam"), ("s4-3", "beam"), ("Z4", "beam"), ("GA1", "column")):
            with self.subTest(code=code, kind=kind):
                a, b = S.lookup(self.tb, code, kind), S.lookup_csv(loaded, code, kind)
                self.assertEqual(a and (a["w"], a["d"]), b and (b["w"], b["d"]))


class CsvLoad(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def load(self, body, bom=True):
        path = os.path.join(self.tmp, "t.csv")
        write_text(path, CSV_HEADER + "\n" + body, bom)
        return S.load_csv(path)

    def error(self, body):
        with self.assertRaises(ValueError) as cm:
            self.load(body)
        return str(cm.exception)

    def test_hand_added_row_is_used(self):
        rows = self.load("大梁,其餘 G開頭,600,900,x\n大梁,WG3,600,900,人工補\n")
        self.assertEqual(S.lookup_csv(rows, "WG3", "beam")["w"], 600.0)
        self.assertEqual(S.lookup_csv(rows, "WG3", "beam")["source"], "explicit")

    def test_explicit_beats_remaining_and_longest_prefix_wins(self):
        rows = self.load("大梁,其餘 G開頭,600,900,x\n大梁,其餘 GY開頭,700,700,x\n大梁,GY5,500,800,x\n")
        self.assertEqual(S.lookup_csv(rows, "GY5", "beam")["w"], 500.0)
        self.assertEqual(S.lookup_csv(rows, "GY6", "beam")["w"], 700.0)
        self.assertEqual(S.lookup_csv(rows, "GX6", "beam")["w"], 600.0)
        self.assertEqual(S.lookup_csv(rows, "GX6", "beam")["source"], "default")
        self.assertIsNone(S.lookup_csv(rows, "TB1", "beam"))

    def test_girder_and_secondary_are_beams_columns_are_not(self):
        rows = self.load("柱,C1,900,900,x\n小梁,b1,300,500,x\n")
        self.assertEqual(S.lookup_csv(rows, "b1", "beam")["d"], 500.0)
        self.assertIsNone(S.lookup_csv(rows, "C1", "beam"))
        self.assertIsNone(S.lookup_csv(rows, "b1", "column"))

    def test_without_bom_still_reads(self):
        rows = self.load("柱,C1,900,900,x\n", bom=False)
        self.assertEqual(S.lookup_csv(rows, "C1", "column")["w"], 900.0)

    def test_identical_duplicate_is_fine(self):
        rows = self.load("柱,C1,900,900,x\n柱,C1,900,900,y\n")
        self.assertEqual(S.lookup_csv(rows, "C1", "column")["w"], 900.0)

    def test_conflicting_duplicate_names_both_lines(self):
        msg = self.error("柱,C1,900,900,x\n柱,C1,900,1000,y\n")
        self.assertIn("C1", msg)
        self.assertIn("第 2 行", msg)
        self.assertIn("第 3 行", msg)

    def test_bad_width_names_its_line(self):
        self.assertIn("第 3 行", self.error("柱,C1,900,900,x\n柱,C2,九十,900,x\n"))

    def test_non_positive_size_is_an_error(self):
        self.assertIn("第 2 行", self.error("柱,C1,0,900,x\n"))

    def test_unknown_category_names_its_line(self):
        self.assertIn("第 2 行", self.error("基礎,F1,300,300,x\n"))

    def test_bad_code_names_its_line(self):
        self.assertIn("第 2 行", self.error("大梁,(1FL-20),600,900,x\n"))

    def test_every_error_is_reported_not_just_the_first(self):
        msg = self.error("柱,C1,x,900,x\n柱,C2,900,y,x\n")
        self.assertIn("第 2 行", msg)
        self.assertIn("第 3 行", msg)

    def test_wrong_header_is_an_error(self):
        # the data row is valid, so only the header check can reject this file
        path = os.path.join(self.tmp, "t.csv")
        write_text(path, "kind,code,w,d,src\n柱,C1,900,900,x\n")
        with self.assertRaises(ValueError) as cm:
            S.load_csv(path)
        self.assertIn("表頭", str(cm.exception))

    def test_blank_lines_are_skipped(self):
        rows = self.load("柱,C1,900,900,x\n\n,,,,\n")
        self.assertEqual(len(rows), 1)


class Cli(unittest.TestCase):
    """`size_table_worker.py export <dxf> <layer> <csv>` end to end on a synthetic DXF."""

    def setUp(self):
        import ezdxf
        self.tmp = tempfile.mkdtemp()
        self.dxf = os.path.join(self.tmp, "t.dxf")
        doc = ezdxf.new()
        msp = doc.modelspace()
        for tx in table():
            msp.add_text(tx["text"], height=40, dxfattribs={"layer": "SIZE"}).set_placement((tx["x"], tx["y"]))
        msp.add_text("Z1", height=40, dxfattribs={"layer": "OTHER"}).set_placement((0, 0))
        doc.saveas(self.dxf)
        self.csv = os.path.join(self.tmp, "out", "t.csv")

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def run_cli(self, *extra):
        p = subprocess.run([sys.executable, SCRIPT, "export", self.dxf, "SIZE", self.csv] + list(extra),
                           capture_output=True)
        return p.returncode, json.loads(p.stdout.decode("utf-8"))

    def test_export_writes_the_csv_and_reports(self):
        code, out = self.run_cli()
        self.assertEqual(code, 0, out)
        self.assertTrue(out["success"])
        self.assertEqual(out["rows"], 24)
        self.assertEqual(out["unit"], "cm")
        self.assertEqual([u["text"] for u in out["unparsed"]], ["GQ9"])
        self.assertEqual(out["skipped"], {"基礎": 2, "板厚": 2, "材料強度：": 1})
        self.assertEqual(len(S.load_csv(self.csv)), 24)

    def test_second_export_refuses_then_overwrites_with_flag(self):
        self.assertEqual(self.run_cli()[0], 0)
        code, out = self.run_cli()
        self.assertEqual(code, 1)
        self.assertFalse(out["success"])
        self.assertIn("overwrite", out["error"])
        self.assertEqual(self.run_cli("--overwrite")[0], 0)

    def test_missing_layer_is_an_error(self):
        p = subprocess.run([sys.executable, SCRIPT, "export", self.dxf, "NOPE", self.csv], capture_output=True)
        out = json.loads(p.stdout.decode("utf-8"))
        self.assertEqual(p.returncode, 1)
        self.assertIn("NOPE", out["error"])


if __name__ == "__main__":
    unittest.main()
