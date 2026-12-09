"""Tests for bridge/python/skills/dwg_audit_worker.py.

Run (needs ezdxf; Revit not required):
    py -3 -m unittest discover -s tests/python -v

The end-to-end cases run the worker as a subprocess so the CLI, the JSON contract and the
exit codes are exercised, not just the functions behind them.
"""
import csv
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
WORKER = os.path.join(ROOT, "bridge", "python", "skills", "dwg_audit_worker.py")
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.dirname(WORKER))

import make_audit_fixture as F  # noqa: E402
import dwg_audit_worker as W  # noqa: E402


def run_worker(in_path):
    p = subprocess.run([sys.executable, WORKER, in_path], capture_output=True)
    out = p.stdout.decode("utf-8")
    return p.returncode, (json.loads(out) if out.strip() else None), p.stderr.decode("utf-8", "replace")


class EndToEndColumns(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def audit(self, **kw):
        code, out, err = run_worker(F.build(self.tmp, **kw))
        self.assertIsNotNone(out, err)
        return code, out

    def check_columns(self, out):
        col = out["kinds"]["column"]
        E = F.EXPECTED
        self.assertEqual(col["status"], E["status"])
        self.assertEqual(col["counts"], {"dwg": E["dwg"], "revit": E["revit"], "paired": E["paired"]})
        self.assertEqual(col["excluded"], E["excluded"])
        self.assertEqual(col["duplicates"], E["duplicates"])
        self.assertEqual(col["openGeometry"], E["open_geometry"])
        reasons = {}
        for i in out["issues"]:
            if i["kind"] == "column" and i["status"] == "missing":
                reasons[i["reason"]] = reasons.get(i["reason"], 0) + 1
        self.assertEqual(reasons, E["missing_reasons"])

    def test_seeded_column_differences(self):
        code, out = self.audit()
        self.assertEqual(code, 0)
        self.assertEqual(out["schema"], 1)
        self.check_columns(out)

    def test_issue_rows_identify_both_sides(self):
        code, out = self.audit()
        issues =[i for i in out["issues"] if i["kind"] == "column"]
        non_match = sum(v for k, v in F.EXPECTED["status"].items() if k != "match")
        self.assertEqual(len(issues), non_match)
        for i in issues:
            if i["status"] in ("missing",):
                self.assertTrue(i["dwgHandle"])
                self.assertIsNone(i["revitId"])
            elif i["status"] == "extra":
                self.assertIsNone(i["dwgHandle"])
                self.assertIsNotNone(i["revitId"])
            else:
                self.assertTrue(i["dwgHandle"])
                self.assertIsNotNone(i["revitId"])

    def test_columns_drawn_as_blocks_give_same_result(self):
        code, out = self.audit(as_insert=True)
        self.assertEqual(code, 0)
        self.check_columns(out)
        self.assertEqual(out["kinds"]["column"]["blockInserts"], F.BLOCK_INSERTS)
        self.assertEqual(out["warnings"], [])

    def test_plain_drawing_reports_no_block_inserts(self):
        code, out = self.audit()
        self.assertEqual(out["kinds"]["column"]["blockInserts"], 0)

    def test_blocks_in_cm(self):
        code, out = self.audit(insunits=5, as_insert=True)
        self.assertEqual(code, 0)
        self.check_columns(out)

    def test_drawing_in_cm_gives_same_result(self):
        code, out = self.audit(insunits=5)
        self.assertEqual(code, 0)
        self.assertEqual(out["cad"]["unitScaleMm"], 10.0)
        self.check_columns(out)

    def test_wrong_layer_is_a_failure_not_a_pass(self):
        code, out = self.audit(layer="NO-SUCH-LAYER")
        self.assertEqual(code, 3)
        self.assertEqual(out["kinds"]["column"]["fail"], "0 items compared")
        self.assertIn("S-COL", out["kinds"]["column"]["layersAvailable"])

    def test_unaudited_kinds_are_marked(self):
        code, out = self.audit()
        self.assertFalse(out["kinds"]["beam"]["audited"])
        self.assertFalse(out["kinds"]["grid"]["audited"])
        self.assertFalse(any(i["kind"] == "beam" for i in out["issues"]))

    def test_schema_mismatch_is_an_error(self):
        in_path = F.build(self.tmp)
        with open(in_path, encoding="utf-8") as f:
            data = json.load(f)
        data["schema"] = 99
        with open(in_path, "w", encoding="utf-8") as f:
            json.dump(data, f)
        code, out, err = run_worker(in_path)
        self.assertEqual(code, 1)
        self.assertIn("schema", out["error"])

    def test_missing_cad_file_is_an_error(self):
        in_path = F.build(self.tmp)
        os.remove(os.path.join(self.tmp, "fixture.dxf"))
        code, out, err = run_worker(in_path)
        self.assertEqual(code, 1)
        self.assertFalse(out["success"])

    def test_stdout_is_ascii(self):
        # Revit reads the pipe with a non-UTF-8 default on this platform; escapes keep it lossless.
        in_path = F.build(self.tmp, layer="柱-不存在")
        p = subprocess.run([sys.executable, WORKER, in_path], capture_output=True)
        p.stdout.decode("ascii")
        self.assertIn("柱-不存在", json.loads(p.stdout)["kinds"]["column"]["layer"])


class EndToEndBeams(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def audit(self, **kw):
        code, out, err = run_worker(F.build(self.tmp, beam_layer=F.BEAM, **kw))
        self.assertIsNotNone(out, err)
        return code, out

    def check_beams(self, out):
        bm = out["kinds"]["beam"]
        E = F.BEAM_EXPECTED
        self.assertTrue(bm["audited"])
        self.assertEqual(bm["status"], E["status"])
        self.assertEqual(bm["counts"], {"dwg": E["dwg"], "revit": E["revit"], "paired": E["paired"]})
        self.assertEqual(bm["singleLines"], E["single_lines"])
        self.assertEqual(bm["shortSegments"], E["short_segments"])
        self.assertAlmostEqual(bm["coverage"]["coveredPct"], E["coverage_pct"], delta=0.5)
        self.assertAlmostEqual(bm["coverage"]["coveredSameWidthPct"], E["coverage_same_width_pct"], delta=0.5)

    def test_seeded_beam_differences(self):
        code, out = self.audit()
        self.assertEqual(code, 0)
        self.check_beams(out)

    def test_beams_in_cm(self):
        code, out = self.audit(insunits=5)
        self.check_beams(out)

    def test_issue_rows(self):
        code, out = self.audit()
        rows = [i for i in out["issues"] if i["kind"] == "beam"]
        singles = [i for i in rows if i["status"] == "single_line"]
        self.assertEqual(len(singles), 1)
        self.assertTrue(singles[0]["dwgHandle"])
        self.assertIsNone(singles[0]["revitId"])
        brk = [i for i in rows if i["status"] == "break_diff"]
        self.assertEqual(len(brk), 1)
        self.assertAlmostEqual(brk[0]["devMm"], 1000.0, delta=1.0)
        n_non_match = sum(v for k, v in F.BEAM_EXPECTED["status"].items() if k != "match")
        self.assertEqual(len(rows), n_non_match + F.BEAM_EXPECTED["single_lines"])

    def test_dwg_beam_widths(self):
        code, out = self.audit()
        widths = [i["dwgWidth"] for i in out["issues"] if i["kind"] == "beam" and i["status"] == "size_mismatch"]
        self.assertEqual(len(widths), 1)
        self.assertAlmostEqual(widths[0], 400.0, delta=0.5)

    def test_wrong_beam_layer_fails(self):
        code, out, err = run_worker(F.build(self.tmp, beam_layer="NOPE"))
        self.assertEqual(code, 3)
        self.assertEqual(out["kinds"]["beam"]["fail"], "0 items compared")


class EndToEndGrids(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def audit(self, **kw):
        code, out, err = run_worker(F.build(self.tmp, grid_layer=F.GRID, **kw))
        self.assertIsNotNone(out, err)
        return code, out

    def check_grids(self, out):
        g = out["kinds"]["grid"]
        E = F.GRID_EXPECTED
        self.assertTrue(g["audited"])
        self.assertEqual(g["status"], E["status"])
        self.assertEqual(g["counts"], {"dwg": E["dwg"], "revit": E["revit"], "paired": E["paired"]})
        self.assertEqual(g["shortSegments"], E["short_segments"])

    def test_seeded_grid_differences(self):
        code, out = self.audit()
        self.assertEqual(code, 0)
        self.check_grids(out)

    def test_grids_in_cm(self):
        self.check_grids(self.audit(insunits=5)[1])

    def test_skipped_number_is_reported_with_both_names(self):
        code, out = self.audit()
        rows = [i for i in out["issues"] if i["kind"] == "grid" and i["status"] == "name_mismatch"]
        self.assertEqual([(r["dwgLabel"], r["revitName"]) for r in rows], [("4", "3")])

    def test_labels_read_from_text_and_attrib_bubbles(self):
        code, out = self.audit()
        labels = out["kinds"]["grid"]["labels"]
        self.assertEqual(sorted(labels), sorted(["1", "2", "4", "5", "A", "B", "C", "D"]))
        self.assertEqual(out["kinds"]["grid"]["unlabeled"], 2)

    def test_wrong_grid_layer_fails(self):
        code, out, err = run_worker(F.build(self.tmp, grid_layer="NOPE"))
        self.assertEqual(code, 3)
        self.assertEqual(out["kinds"]["grid"]["fail"], "0 items compared")


class EndToEndLabels(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def audit(self, **kw):
        code, out, err = run_worker(F.build(self.tmp, beam_layer=F.BEAM, labels=True, **kw))
        self.assertIsNotNone(out, err)
        return code, out

    def test_column_labels(self):
        code, out = self.audit()
        col = out["kinds"]["column"]
        self.assertEqual(col["status"], F.EXPECTED_LABELED["status"])
        self.assertEqual(col["labelCheck"], {"checked": True, "textLayer": F.COL_TXT,
                                             "labeled": F.EXPECTED_LABELED["labeled"],
                                             "unlabeled": F.EXPECTED_LABELED["unlabeled"]})
        rows = sorted((i["dwgLabel"], i["revitType"]) for i in out["issues"]
                      if i["kind"] == "column" and i["status"] == "type_mismatch")
        self.assertEqual(rows, [("C1", "C10_60x80"), ("c2", "C2_60x80")])

    def test_beam_labels(self):
        code, out = self.audit()
        bm = out["kinds"]["beam"]
        self.assertEqual(bm["status"], F.BEAM_EXPECTED_LABELED["status"])
        self.assertEqual(bm["labelCheck"]["labeled"], F.BEAM_EXPECTED_LABELED["labeled"])
        self.assertEqual(bm["labelCheck"]["unlabeled"], F.BEAM_EXPECTED_LABELED["unlabeled"])
        rows = [(i["dwgLabel"], i["revitType"]) for i in out["issues"]
                if i["kind"] == "beam" and i["status"] == "type_mismatch"]
        self.assertEqual(rows, [("B1", "B10_40x70")])
        off = [i for i in out["issues"] if i["kind"] == "beam" and i["status"] == "offset"]
        self.assertEqual(off[0]["dwgLabel"], "G1-1")

    def test_without_text_layers_labels_are_not_checked(self):
        code, out, err = run_worker(F.build(self.tmp, beam_layer=F.BEAM))
        self.assertEqual(out["kinds"]["column"]["status"], F.EXPECTED["status"])
        self.assertFalse(out["kinds"]["column"]["labelCheck"]["checked"])
        self.assertFalse(out["kinds"]["beam"]["labelCheck"]["checked"])


class LabelRules(unittest.TestCase):
    def test_code_extraction(self):
        self.assertEqual(W.label_code("C3a(100×60)"), "C3a")
        self.assertEqual(W.label_code(" G1-1 (40x70)"), "G1-1")
        self.assertEqual(W.label_code("B1（全形）"), "B1")
        self.assertIsNone(W.label_code("   "))

    def test_d2_rule(self):
        self.assertTrue(W.label_matches("B1", "B1_50 x 70"))
        self.assertTrue(W.label_matches("B1", "B1"))
        self.assertTrue(W.label_matches("B1", "B1梁"))       # CJK is not an ASCII letter or digit
        self.assertTrue(W.label_matches("B1", "B1-50x70"))
        self.assertFalse(W.label_matches("B1", "B10_50 x 70"))
        self.assertFalse(W.label_matches("B1", "B1a_50x70"))
        self.assertFalse(W.label_matches("b1", "B1_50x70"))
        self.assertFalse(W.label_matches("B1", None))
        self.assertFalse(W.label_matches("B1", "XB1_50x70"))

    @staticmethod
    def _assign(items, texts, max_d=2000.0):
        dist = lambda it, pt: abs(it["x"] - pt[0])
        info = W.assign_labels(items, texts, dist, max_d)
        return [it["label"] for it in items], info

    def test_text_goes_to_its_nearest_member_only(self):
        items = [{"x": 0.0}, {"x": 1000.0}]
        labels, info = self._assign(items, [(800.0, 0.0, "C2")])
        self.assertEqual(labels, [None, "C2"])
        self.assertEqual(info, {"labeled": 1, "unlabeled": 1})

    def test_nearest_of_competing_texts_wins(self):
        labels, _ = self._assign([{"x": 0.0}], [(100.0, 0.0, "C1"), (900.0, 0.0, "C9")])
        self.assertEqual(labels, ["C1"])
        labels, _ = self._assign([{"x": 0.0}], [(900.0, 0.0, "C9"), (100.0, 0.0, "C1")])
        self.assertEqual(labels, ["C1"])

    def test_text_beyond_reach_is_ignored(self):
        labels, info = self._assign([{"x": 0.0}], [(2500.0, 0.0, "C1")])
        self.assertEqual(labels, [None])


class UnitsAndAlignment(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def audit(self, **kw):
        code, out, err = run_worker(F.build(self.tmp, beam_layer=F.BEAM, grid_layer=F.GRID, **kw))
        self.assertIsNotNone(out, err)
        return code, out

    def test_insunits_is_used_when_known(self):
        code, out = self.audit(insunits=5)
        self.assertEqual((out["cad"]["unitScaleMm"], out["cad"]["unitScaleSource"]), (10.0, "insunits"))

    def test_unitless_drawing_in_cm_is_guessed(self):
        code, out = self.audit(insunits=5, header=0)
        self.assertEqual(code, 0)
        self.assertEqual((out["cad"]["unitScaleMm"], out["cad"]["unitScaleSource"]), (10.0, "guessed"))
        self.assertEqual(out["kinds"]["column"]["status"], F.EXPECTED["status"])
        self.assertEqual(out["kinds"]["grid"]["status"], F.GRID_EXPECTED["status"])
        self.assertTrue(any("guessed" in w for w in out["warnings"]))

    def test_unitless_drawing_in_mm_is_guessed(self):
        code, out = self.audit(header=0)
        self.assertEqual((out["cad"]["unitScaleMm"], out["cad"]["unitScaleSource"]), (1.0, "guessed"))
        self.assertEqual(out["kinds"]["beam"]["status"], F.BEAM_EXPECTED["status"])

    def test_unknown_insunits_code_is_guessed(self):
        code, out = self.audit(header=21)        # US survey feet: no factor in the worker
        self.assertEqual((out["cad"]["unitScaleMm"], out["cad"]["unitScaleSource"]), (1.0, "guessed"))

    def test_override_wins(self):
        code, out = self.audit(header=0, unit_scale=1.0)
        self.assertEqual((out["cad"]["unitScaleMm"], out["cad"]["unitScaleSource"]), (1.0, "override"))
        self.assertNotIn("unitScaleScores", out["cad"])

    def test_aligned_drawing_passes_the_alignment_check(self):
        code, out = self.audit()
        self.assertEqual(code, 0)
        self.assertTrue(out["alignment"]["checked"])
        self.assertFalse(out["alignment"]["misaligned"])

    def test_shifted_link_is_flagged_not_itemised(self):
        code, out = self.audit(origin=(1000, 0))
        self.assertEqual(code, 4)
        a = out["alignment"]
        self.assertTrue(a["misaligned"])
        self.assertAlmostEqual(a["offsetMm"][0], -1000.0, delta=1.0)
        self.assertAlmostEqual(a["offsetMm"][1], 0.0, delta=1.0)
        self.assertEqual(out["issues"], [])
        self.assertTrue(any("misaligned" in w for w in out["warnings"]))

    def test_beams_vote_when_columns_cannot(self):
        code, out = self.audit(layer="NO-COLUMNS", origin=(1000, 0))
        self.assertTrue(out["alignment"]["misaligned"])
        self.assertAlmostEqual(out["alignment"]["offsetMm"][0], -1000.0, delta=1.0)
        self.assertEqual(code, 4)

    def test_guess_with_nothing_to_pair_falls_back_to_mm(self):
        code, out, err = run_worker(F.build(self.tmp, header=0, only_revit=set()))
        self.assertEqual((out["cad"]["unitScaleMm"], out["cad"]["unitScaleSource"]), (1.0, "guessed"))
        self.assertEqual(set(out["cad"]["unitScaleScores"].values()), {0})

    def test_mostly_unbuilt_floor_is_not_mistaken_for_a_shift(self):
        code, out = self.audit(only_revit={"match", "match_3mm", "offset_20mm"})
        self.assertEqual(code, 0)
        self.assertFalse(out["alignment"]["misaligned"])
        self.assertGreater(len(out["issues"]), 0)


class IssuesSheet(unittest.TestCase):
    """issues.csv is the sheet a person fills in; the summary carries every denominator."""

    def setUp(self):
        self.tmp = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def audit(self, **kw):
        kw.setdefault("beam_layer", F.BEAM)
        kw.setdefault("grid_layer", F.GRID)
        code, out, err = run_worker(F.build(self.tmp, output_dir=os.path.join(self.tmp, "out"), **kw))
        self.assertIsNotNone(out, err)
        return code, out

    def read_sheet(self, out):
        with open(out["issuesCsv"]["path"], encoding="utf-8-sig", newline="") as f:
            return list(csv.reader(f))

    def test_one_row_per_seeded_difference(self):
        code, out = self.audit()
        self.assertEqual(code, 0)
        non_match = lambda E: sum(v for k, v in E["status"].items() if k != "match")
        want = (non_match(F.EXPECTED) + non_match(F.BEAM_EXPECTED) + F.BEAM_EXPECTED["single_lines"]
                + non_match(F.GRID_EXPECTED))
        self.assertEqual(len(self.read_sheet(out)) - 1, want)
        self.assertEqual(out["issuesCsv"]["rows"], want)
        self.assertEqual(os.path.dirname(out["issuesCsv"]["path"]), os.path.join(self.tmp, "out"))

    def test_rows_carry_the_issues_and_a_blank_verdict(self):
        code, out = self.audit()
        sheet = self.read_sheet(out)
        header, rows = sheet[0], sheet[1:]
        self.assertEqual(header[:5], ["kind", "status", "reason", "dwgHandle", "revitId"])
        self.assertEqual(header[-1], "verdict")
        self.assertEqual(len(rows), len(out["issues"]))
        for row, issue in zip(rows, out["issues"]):
            cells = dict(zip(header, row))
            self.assertEqual(cells["verdict"], "")
            for k, v in issue.items():
                if k in W.CSV_TEXT_FIELDS and v is not None:
                    self.assertEqual(cells[k], '="%s"' % v, k)
                else:
                    self.assertEqual(cells[k], "" if v is None else str(v), k)

    def test_identifiers_survive_excel_number_and_date_parsing(self):
        # Excel turns a bare 1E3 into 1000 and 12/3 into a date, and a saved sheet keeps the damage.
        # ="..." makes it show the literal text; an embedded quote is doubled, and a leading = stays text.
        W.write_issues_csv(self.tmp, [
            {"kind": "column", "status": "missing", "dwgHandle": "1E3", "dwgLabel": "1-1"},
            {"kind": "beam", "status": "extra", "dwgHandle": "12/3", "revitType": 'B1 "x"'},
            {"kind": "grid", "status": "name_mismatch", "dwgLabel": "=1+1", "revitName": "3", "revitId": 9001},
        ])
        with open(os.path.join(self.tmp, W.ISSUES_CSV), encoding="utf-8-sig", newline="") as f:
            rows = list(csv.DictReader(f))
        self.assertEqual([r["dwgHandle"] for r in rows], ['="1E3"', '="12/3"', ""])
        self.assertEqual([r["dwgLabel"] for r in rows], ['="1-1"', "", '="=1+1"'])
        self.assertEqual(rows[1]["revitType"], '="B1 ""x"""')
        self.assertEqual(rows[2]["revitName"], '="3"')
        self.assertEqual(rows[2]["revitId"], "9001")

    def test_sheet_opens_in_excel_as_utf8(self):
        code, out = self.audit()
        with open(out["issuesCsv"]["path"], "rb") as f:
            self.assertEqual(f.read(3), b"\xef\xbb\xbf")

    def test_an_issue_field_the_sheet_lacks_is_an_error_not_a_dropped_column(self):
        with self.assertRaises(ValueError):
            W.write_issues_csv(self.tmp, [{"kind": "column", "status": "missing", "surprise": 1}])

    def test_misaligned_link_gives_a_header_only_sheet(self):
        code, out = self.audit(origin=(1000, 0))
        self.assertEqual(code, 4)
        self.assertEqual(len(self.read_sheet(out)), 1)
        self.assertEqual(out["issuesCsv"]["rows"], 0)
        self.assertTrue(any("withheld" in line for line in out["summary"]))

    def test_without_output_dir_no_sheet_is_written(self):
        code, out, err = run_worker(F.build(self.tmp))
        self.assertIsNone(out["issuesCsv"])
        self.assertFalse(os.path.exists(os.path.join(self.tmp, W.ISSUES_CSV)))

    def test_summary_gives_every_denominator(self):
        code, out = self.audit()
        for kind, E in (("column", F.EXPECTED), ("beam", F.BEAM_EXPECTED), ("grid", F.GRID_EXPECTED)):
            rows = sum(1 for i in out["issues"] if i["kind"] == kind)
            self.assertIn("%s: dwg %d, revit %d, paired %d; %d issue row(s)"
                          % (kind, E["dwg"], E["revit"], E["paired"], rows), out["summary"])

    def test_summary_marks_failed_and_unaudited_kinds(self):
        code, out, err = run_worker(F.build(self.tmp, layer="NOPE"))
        self.assertEqual(code, 3)
        self.assertIn("beam: not audited", out["summary"])
        self.assertIn("column: dwg 0, revit %d, paired 0; %d issue row(s); FAIL: 0 items compared"
                      % (F.EXPECTED["revit"], F.EXPECTED["revit"]), out["summary"])

    def test_denominators_reconcile_with_status_counts(self):
        code, out = self.audit()
        for kind in ("column", "beam", "grid"):
            c, st = out["kinds"][kind]["counts"], out["kinds"][kind]["status"]
            self.assertEqual(c["dwg"], c["paired"] + st.get("missing", 0), kind)
            self.assertEqual(c["revit"], c["paired"] + st.get("extra", 0), kind)
            self.assertEqual(sum(st.values()), c["paired"] + st.get("missing", 0) + st.get("extra", 0), kind)


class MisalignmentRules(unittest.TestCase):
    def test_partly_built_floor_is_not_a_shift(self):
        # 5 DWG columns on two lines, Revit built 3 on the second line; 2 pair as drawn.
        # A one-bay (8 m) shift would pair 3: more than 2, but not more than twice 2.
        dwg = [(0, 0), (0, 8000), (0, 16000), (8000, 0), (8000, 8000)]
        rv = [(8000, 0), (8000, 8000), (8000, 16000)]
        a = W.detect_misalignment(dwg, rv)
        self.assertEqual((a["pairedAsIs"], a["pairedIfShifted"]), (2, 3))
        self.assertFalse(a["misaligned"])

    def test_weak_shift_evidence_is_not_a_shift(self):
        # nothing pairs as drawn; the median vote (+1 m) pairs 3 of 11, under half
        dwg = [(x, 0) for x in (0, 20000, 40000, 60000, 80000)] + [(x, 500000) for x in range(0, 60000, 10000)]
        rv = [(1000, 0), (21000, 0), (41000, 0), (61000, 3000), (81000, -3000)] + \
             [(x, -500000) for x in range(0, 60000, 10000)]
        a = W.detect_misalignment(dwg, rv)
        self.assertEqual((a["pairedAsIs"], a["pairedIfShifted"]), (0, 3))
        self.assertEqual(a["offsetMm"], [1000.0, 0.0])
        self.assertFalse(a["misaligned"])

    def test_clean_shift_is_a_shift(self):
        dwg = [(x, y) for x in (0, 8000, 16000) for y in (0, 8000)]
        a = W.detect_misalignment(dwg, [(x + 1000, y) for x, y in dwg])
        self.assertTrue(a["misaligned"])


class BlockWalk(unittest.TestCase):
    def test_block_inserts_counts_top_level_references_only(self):
        # one placed block holding two nested column blocks: 2 columns, 1 top-level insert
        import ezdxf
        doc = ezdxf.new()
        inner = doc.blocks.new("C")
        inner.add_lwpolyline([(-300, -400), (300, -400), (300, 400), (-300, 400)], close=True)
        pair = doc.blocks.new("PAIR")
        pair.add_blockref("C", (0, 0))
        pair.add_blockref("C", (5000, 0))
        doc.modelspace().add_blockref("PAIR", (0, 0), dxfattribs={"layer": "S-COL"})
        cols, info = W.extract_columns(doc, "S-COL", W.Frame(1.0, {}))
        self.assertEqual(len(cols), 2)
        self.assertEqual(info["blockInserts"], 1)
        self.assertEqual(len(set(c["handle"] for c in cols)), 2)


class Geometry(unittest.TestCase):
    def test_rectangle_is_rect(self):
        s = W.classify_polygon([(0, 0), (600, 0), (600, 800), (0, 800)])
        self.assertEqual(s["shape"], "rect")
        self.assertAlmostEqual(sorted([s["l1"], s["l2"]])[0], 600, places=3)

    def test_l_shape_is_not_rect(self):
        pts = [(0, 0), (800, 0), (800, 300), (300, 300), (300, 800), (0, 800)]
        self.assertEqual(W.classify_polygon(pts)["shape"], "non_rect")

    def test_small_chamfer_is_still_rect(self):
        c, hs = 50, 350
        pts = [(-hs + c, -hs), (hs - c, -hs), (hs, -hs + c), (hs, hs - c),
               (hs - c, hs), (-hs + c, hs), (-hs, hs - c), (-hs, -hs + c)]
        s = W.classify_polygon(pts)
        self.assertEqual(s["shape"], "rect")
        self.assertAlmostEqual(s["l1"], 700, places=3)

    def test_orientation_rules(self):
        # dwg rect 600 along 0 deg, 800 along 90 deg
        rect = {"l1": 600.0, "l2": 800.0, "angle": 0.0}
        self.assertEqual(W.column_shape_status(rect, {"b": 600, "h": 800, "rotationDeg": 0}), None)
        self.assertEqual(W.column_shape_status(rect, {"b": 800, "h": 600, "rotationDeg": 90}), None)
        self.assertEqual(W.column_shape_status(rect, {"b": 800, "h": 600, "rotationDeg": 0}), "swapped")
        self.assertEqual(W.column_shape_status(rect, {"b": 600, "h": 900, "rotationDeg": 0}), "size_mismatch")
        self.assertEqual(W.column_shape_status(rect, {"b": 600, "h": 800, "rotationDeg": 30}), "rotation_mismatch")
        self.assertEqual(W.column_shape_status(rect, {"b": 600, "h": 800, "rotationDeg": 180}), None)

    def test_square_ignores_quarter_turns_but_not_others(self):
        sq = {"l1": 700.0, "l2": 700.0, "angle": 0.0}
        self.assertEqual(W.column_shape_status(sq, {"b": 700, "h": 700, "rotationDeg": 90}), None)
        self.assertEqual(W.column_shape_status(sq, {"b": 700, "h": 700, "rotationDeg": 45}), "rotation_mismatch")


class BeamPairing(unittest.TestCase):
    # lines are [offset across the direction, start, end, handles]
    @staticmethod
    def lines(*cs):
        return [[c, 0.0, 6000.0, [str(k)]] for k, c in enumerate(cs)]

    def test_shared_middle_line_serves_both_beams_despite_float_noise(self):
        # Found in a live smoke test: after a rotated link transform the two gaps came out 400 +- 1e-11, and an
        # exact tie test handed the middle line to one side only, so one of the two beams vanished.
        for eps in (1e-9, -1e-9):
            with self.subTest(eps=eps):
                pairs, used = W.pair_beam_lines(self.lines(0.0, 400.0 + eps, 800.0))
                self.assertEqual(sorted((i, j) for i, j, *_ in pairs), [(0, 1), (1, 2)])
                self.assertEqual(used, {0, 1, 2})

    def test_a_real_difference_is_not_a_tie(self):
        # gaps 400 and 402: the middle line belongs to the nearer side only
        pairs, _ = W.pair_beam_lines(self.lines(0.0, 400.0, 802.0))
        self.assertEqual([(i, j) for i, j, *_ in pairs], [(0, 1)])


if __name__ == "__main__":
    unittest.main()
