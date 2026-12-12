"""Tests for tests/python/mutate_dwg_audit.py, the mutation probe harness.

The harness rewrites the worker in place, so its own safety (byte-for-byte restore, refusing to
start over an interrupted run) is tested on a scratch file with a fake suite, never on the worker.
The anchor tests do read the real worker: a stale anchor shows up here in an ordinary test run
instead of as a SKIP fifteen minutes into a probe run.
"""
import os
import shutil
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

import mutate_dwg_audit as M  # noqa: E402

ORIG = b"A = 1\r\nB = 2\r\n"      # CRLF on purpose: restore must give back the bytes, not the text
PROBES = [("P1 caught", "A = 1", "A = 9"),
          ("P2 survives", "B = 2", "B = 3"),
          ("P3 no anchor", "C = 3", "C = 4")]


class Harness(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.src = os.path.join(self.tmp, "worker.py")
        self.bak = self.src + M.BACKUP_SUFFIX
        with open(self.src, "wb") as f:
            f.write(ORIG)
        self.lines = []

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def read(self):
        with open(self.src, "rb") as f:
            return f.read()

    def suite(self):
        # the fake suite only notices a mutated A line
        return 1 if b"A = 9" in self.read() else 0

    def probe(self, probes, run=None):
        return M.probe(self.src, probes, run=run or self.suite, out=self.lines.append)

    def test_classifies_caught_survived_and_skip(self):
        res = self.probe(PROBES)
        self.assertEqual(res, [("P1 caught", "caught"), ("P2 survives", "SURVIVED"), ("P3 no anchor", "SKIP")])
        self.assertEqual(M.exit_code(res), 1)

    def test_all_caught_exits_0(self):
        self.assertEqual(M.exit_code(self.probe(PROBES[:1])), 0)

    def test_a_skip_is_not_a_catch(self):
        self.assertEqual(M.exit_code(self.probe(PROBES[2:])), 1)

    def test_worker_restored_byte_for_byte_and_backup_removed(self):
        self.probe(PROBES)
        self.assertEqual(self.read(), ORIG)
        self.assertFalse(os.path.exists(self.bak))

    def test_ctrl_c_mid_probe_restores_and_cleans_up(self):
        calls = []

        def run():
            calls.append(1)
            if len(calls) > 1:      # baseline passes, the first mutant is interrupted
                raise KeyboardInterrupt
            return 0

        with self.assertRaises(KeyboardInterrupt):
            self.probe(PROBES, run=run)
        self.assertEqual(self.read(), ORIG)
        self.assertFalse(os.path.exists(self.bak))

    def test_red_baseline_refuses_without_touching_the_worker(self):
        with self.assertRaises(M.Refused):
            self.probe(PROBES, run=lambda: 1)
        self.assertEqual(self.read(), ORIG)
        self.assertFalse(os.path.exists(self.bak))

    def test_leftover_backup_refuses_before_running_anything(self):
        # what a killed run leaves behind: a mutant in place and the original beside it
        with open(self.bak, "wb") as f:
            f.write(ORIG)
        with open(self.src, "wb") as f:
            f.write(b"A = 9\r\nB = 2\r\n")
        calls = []
        with self.assertRaises(M.Refused) as cm:
            self.probe(PROBES, run=lambda: calls.append(1) or 0)
        self.assertIn("--restore", str(cm.exception))
        self.assertEqual(calls, [])
        self.assertTrue(os.path.exists(self.bak))

    def test_restore_puts_the_backup_back(self):
        with open(self.bak, "wb") as f:
            f.write(ORIG)
        with open(self.src, "wb") as f:
            f.write(b"A = 9\r\nB = 2\r\n")
        M.restore(self.src)
        self.assertEqual(self.read(), ORIG)
        self.assertFalse(os.path.exists(self.bak))

    def test_unknown_probe_id_refuses_instead_of_probing_nothing(self):
        # a typo in the subset must not come back as "caught 0/0"
        self.assertEqual(M.main(["mutate_dwg_audit.py", "M2,M999"]), 2)

    def test_restore_without_a_backup_refuses(self):
        with self.assertRaises(M.Refused):
            M.restore(self.src)
        self.assertEqual(self.read(), ORIG)


class Anchors(unittest.TestCase):
    def test_every_anchor_occurs_once_in_the_worker(self):
        with open(M.WORKER, "rb") as f:
            text = f.read().decode("utf-8").replace("\r\n", "\n")
        bad = [(name, text.count(old)) for name, old, _ in M.MUTANTS if text.count(old) != 1]
        self.assertEqual(bad, [])

    def test_ids_are_unique(self):
        ids = [name.split()[0] for name, _, _ in M.MUTANTS]
        self.assertEqual(len(ids), len(set(ids)))

    def test_probes_run_only_the_worker_suite(self):
        # this file reads the worker, so under a mutant it is red and every mutant would look caught
        cmd = M.suite_command()
        self.assertEqual(cmd[cmd.index("-p") + 1], "test_dwg_audit_worker.py")

    def test_backup_is_not_a_deployable_script(self):
        # The deploy copies bridge/python/skills/*.py next to the DLL
        self.assertFalse((M.WORKER + M.BACKUP_SUFFIX).endswith(".py"))


if __name__ == "__main__":
    unittest.main()
