import csv
import gzip
import json
import os
import sys
import tempfile
import unittest
from collections import Counter
from contextlib import ExitStack
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import run
from report import check_trial
from workloads import OFFLINE, Read, fixture, offline_args


class HarnessTests(unittest.TestCase):
    def test_report_distinguishes_late_skipped_and_failed_slots(self):
        with tempfile.TemporaryDirectory() as d:
            folder = Path(d)
            with gzip.open(folder / "operations.csv.gz", "wt") as stream:
                stream.write("slot,outcome\n0,ok\n2,TimeoutError\n")
            summary = dict(completed=True, scheduled=3, attempted=2, delivered=1,
                           late=1, skipped=1, errors={"TimeoutError": 1}, missed_deadlines=3)
            file = folder / "summary.json"
            file.write_text(json.dumps(summary))
            self.assertEqual(check_trial(folder), summary)
            file.write_text(json.dumps(dict(summary, delivered=0)))
            with self.assertRaisesRegex(ValueError, "delivery counters"):
                check_trial(folder)

    def test_offline_process_checks_fresh_output(self):
        with tempfile.TemporaryDirectory() as d:
            for mode in OFFLINE:
                with ExitStack() as stack:
                    a = SimpleNamespace(mode=mode, output=Path(d), preset="small",
                                        workload_args=["--input", "{fixture}", "--output", "{output}"],
                                        timeout=2, max_rss_mib=140,
                                        max_temp_c=100, pi=False)
                    stub = ("import sys, pathlib; "
                            "assert sys.argv[1:4] == ['offline', '" + mode + "', '--input']; "
                            "assert pathlib.Path(sys.argv[4]).is_file(); "
                            "assert sys.argv[5] == '--output'; "
                            "pathlib.Path(sys.argv[6]).write_text('{}')")
                    _, job = run.start(a, [sys.executable, "-c", stub], os.environ, stack, {})
                    self.assertEqual(job(1), (True, None))
                    _, empty = run.start(a, [sys.executable, "-c", "pass"], os.environ, stack, {})
                    self.assertEqual(empty(1), (False, None))

    def test_default_workloads_use_real_command_options(self):
        source = Path("sample.csv")
        self.assertEqual(offline_args("forecast", None, source, "result.json"),
                         ["offline", "forecast", "--input", "sample.csv", "--out", "result.json"])
        self.assertEqual(offline_args("scenario", None, source, "result.json", "large"),
                         ["offline", "scenario", "--devices", "48", "--hours", "24"])
        self.assertEqual(offline_args("replay", None, source, "result.json"),
                         ["offline", "replay", "--input", "sample.csv", "--speed", "1000000"])

    def test_rejects_wrong_route_invoke_and_truncated_values(self):
        ack = bytes.fromhex("81 0a 00 1b 01 08 0b b8 01 01 30 07 0c "
                            "0c 00 00 00 01 19 55 3e 44 41 90 00 00 3f")
        request = Read("small", 1)
        self.assertTrue(request.validate(ack, 7))
        self.assertFalse(request.validate(ack, 8))
        self.assertFalse(Read("large", 1).validate(ack, 7))
        self.assertFalse(request.validate(ack[:-1], 7))
        self.assertFalse(request.validate(ack[:-5] + bytes.fromhex("7f c0 00 00 3f"), 7))

    def test_offline_fixture_and_boundaries(self):
        with tempfile.TemporaryDirectory() as d:
            source = Path(d) / "sample.csv"
            fixture(source, 192)
            with source.open() as f:
                rows = list(csv.DictReader(f))
            self.assertEqual(len(rows), 192)
            self.assertEqual(rows[0]["timestamp"], "2026-07-01T00:00:00Z")
            for mode in OFFLINE:
                args = offline_args(mode, ["--input", "{fixture}"], source, "result.json")
                self.assertEqual(args, ["offline", mode, "--input", str(source)])
            for flag in ["--bind", "--storm-target=example.com", "--port", "http://example.com"]:
                with self.assertRaises(ValueError):
                    offline_args("scenario", [flag], source, "result.json")

    def test_nearest_rank(self):
        self.assertIsNone(run.quantiles(Counter()))
        self.assertEqual(run.quantiles(Counter(range(1, 101))), {"p50": .05, "p95": .095, "p99": .099})

    def test_skipped_slots_are_misses(self):
        clock = [0.]

        def advance(seconds):
            clock[0] += seconds

        def operation(index):
            advance(.26 if index == 1 else .01)
            return index != 2, None

        with tempfile.TemporaryDirectory() as d, ExitStack() as stack:
            for name, value in [("time.monotonic", lambda: clock[0]), ("time.sleep", advance),
                                ("temperature", lambda: None), ("usage", lambda proc: (0, 0))]:
                stack.enter_context(patch("run." + name, value))
            a = SimpleNamespace(mode="live", points=4, duration=1, rate=10, output=Path(d),
                                max_rss_mib=140, pi=False)
            report = {}
            run.measure(a, None, operation, stack, report)
            self.assertEqual(report["delivered"], 8)
            self.assertEqual(report["skipped"], 1)
            self.assertEqual(report["late"], 1)
            self.assertEqual(report["missed_deadlines"], 3)
            self.assertEqual(report["errors"], {"invalid": 1})

    def test_resource_guards(self):
        a = SimpleNamespace(max_rss_mib=140, max_temp_c=80, pi=True)
        for rss, temp in [(140, 20), (30, 80), (30, None)]:
            with self.assertRaises(RuntimeError):
                run.guard(a, rss, temp)


if __name__ == "__main__":
    unittest.main()
