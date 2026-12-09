"""Tests for bridge/python/skills/ezdxf_worker.py (label reader for the DWG import tools).

Run (needs ezdxf; Revit not required):
    py -3 -m unittest discover -s tests/python -p test_ezdxf_worker.py -v

The worker is run as a subprocess, the way the C# side runs it. With two arguments its output is
the contract the column and beam tools already parse; the optional size-table CSV
adds fields and must not change that contract.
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
WORKER = os.path.join(ROOT, "bridge", "python", "skills", "ezdxf_worker.py")

CSV = ("類別,編號,寬mm,深mm,來源\n"
       "柱,C1,900,1000,C1\n"
       "柱,其餘 C開頭,900,900,其餘 C開頭\n"
       "大梁,GX4-5,600,750,GX4-5\n"
       "大梁,WG,600,900,其餘 G開頭,WG\n")
LABELS = ["C1", "(1FL-20)", "GX4-5", "WG", " b1 ", "C7"]


def run(*args):
    p = subprocess.run([sys.executable, WORKER] + list(args), capture_output=True)
    out = p.stdout.decode("utf-8")
    return p.returncode, json.loads(out) if out.strip() else None


class Worker(unittest.TestCase):
    def setUp(self):
        import ezdxf
        self.tmp = tempfile.mkdtemp()
        self.dxf = os.path.join(self.tmp, "t.dxf")
        doc = ezdxf.new()
        msp = doc.modelspace()
        for i, t in enumerate(LABELS):
            msp.add_text(t, height=40, dxfattribs={"layer": "LBL"}).set_placement((i * 1000.0, 500.0))
        doc.saveas(self.dxf)
        self.csv = os.path.join(self.tmp, "size.csv")
        self.write_csv(CSV)

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def write_csv(self, text):
        with open(self.csv, "w", encoding="utf-8-sig", newline="") as f:
            f.write(text)

    def by_text(self, out):
        return {d["text"]: d for d in out["data"]}

    # -- two arguments: the existing contract
    def test_two_args_keep_every_text_and_the_old_fields(self):
        code, out = run(self.dxf, "LBL")
        self.assertEqual(code, 0)
        self.assertEqual(set(out), {"success", "insunits", "insunits_to_mm", "data"})
        self.assertEqual([d["text"] for d in out["data"]], LABELS)
        self.assertEqual(set(out["data"][0]), {"text", "layer", "x", "y", "z", "rotation", "height"})

    # -- with a size-table CSV
    def test_csv_drops_non_codes_and_counts_them(self):
        code, out = run(self.dxf, "LBL", self.csv, "column")
        self.assertEqual(code, 0, out)
        self.assertEqual([d["text"] for d in out["data"]], ["C1", "GX4-5", "WG", "b1", "C7"])
        self.assertEqual(out["ignored"], 1)

    def test_column_sizes(self):
        out = self.by_text(run(self.dxf, "LBL", self.csv, "column")[1])
        self.assertEqual(out["C1"]["code"], "C1")
        self.assertEqual(out["C1"]["size"], {"w": 900.0, "d": 1000.0, "source": "explicit", "line": 2})
        self.assertEqual(out["C7"]["size"]["source"], "default")
        self.assertEqual((out["C7"]["size"]["w"], out["C7"]["size"]["d"]), (900.0, 900.0))
        self.assertIsNone(out["GX4-5"]["size"])          # a beam code, not a column
        self.assertIsNone(out["b1"]["size"])             # in no row at all

    def test_beam_sizes(self):
        out = self.by_text(run(self.dxf, "LBL", self.csv, "beam")[1])
        self.assertEqual((out["GX4-5"]["size"]["w"], out["GX4-5"]["size"]["d"]), (600.0, 750.0))
        self.assertEqual(out["WG"]["size"]["line"], 5)
        self.assertIsNone(out["C1"]["size"])

    def test_old_fields_stay_on_each_label(self):
        out = run(self.dxf, "LBL", self.csv, "beam")[1]
        self.assertTrue({"text", "layer", "x", "y", "z", "rotation", "height", "code", "size"} <= set(out["data"][0]))
        self.assertEqual(out["data"][0]["x"], 0.0)

    def test_bad_csv_is_an_error_with_line_number(self):
        self.write_csv(CSV + "柱,C2,九十,900,x\n")
        code, out = run(self.dxf, "LBL", self.csv, "column")
        self.assertEqual(code, 1)
        self.assertIn("第 6 行", out["error"])
        self.assertNotIn("data", out)

    def test_missing_csv_is_an_error(self):
        code, out = run(self.dxf, "LBL", os.path.join(self.tmp, "nope.csv"), "column")
        self.assertEqual(code, 1)
        self.assertIn("nope.csv", out["error"])

    def test_missing_size_table_module_is_a_json_error(self):
        # a deployment that copies the worker but not size_table_worker.py must say so, not crash silently
        lone = os.path.join(self.tmp, "lone")
        os.makedirs(lone)
        shutil.copy(WORKER, lone)
        p = subprocess.run([sys.executable, os.path.join(lone, "ezdxf_worker.py"), self.dxf, "LBL", self.csv, "column"],
                           capture_output=True)
        out = json.loads(p.stdout.decode("utf-8"))
        self.assertEqual(p.returncode, 1)
        self.assertIn("size_table_worker.py", out["error"])

    def test_csv_needs_a_kind(self):
        for args in ((self.csv,), (self.csv, "wall")):
            with self.subTest(args=args):
                code, out = run(self.dxf, "LBL", *args)
                self.assertEqual(code, 1)
                self.assertIn("column", out["error"])


if __name__ == "__main__":
    unittest.main()
