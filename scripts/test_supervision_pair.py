#!/usr/bin/env python3
"""Tests for check_supervision_pair.

Accepted sessions exist here only as structured values. Serial text is used
only for input the checker must reject, so no passing transcript is ever made.
"""

import contextlib
import io
from pathlib import Path
import unittest
from unittest import mock

import check_supervision_pair as checker
from check_supervision_pair import CheckError, Epilogue, Trial

SOLO, TIMER, RENDEZVOUS, FAULT = range(4)  # positions in TRIALS, not modes
TRIALS = (
    Trial(3, 4, 0, 0, 7, 11, 0, 2, 0, 1, 0, 1, 1),
    Trial(2, 5, 0, 1, 7, 12, 13, 2, 2, 1, 1, 1, 1),
    Trial(0, 9, 0, 3, 7, 15, 14, 1, 1, 3, 3, 1, 1),
    Trial(1, 10, 0, 15, 7, 16, 17, 3, 2, 1, 1, 1, 1),
)

# Well-formed but failed: it parses, and can never be accepted.
FAILED_RECORD = (
    b"[SUPERVISION-PAIR] mode=3 epoch=4 bsp=0 ap=0 serial=7 first=11 second=0"
    b" left=2 right=0 word0=1 word1=0 released=0 ok=0"
)


class TrialTests(unittest.TestCase):
    def assert_rejected(self, index, message, **changes):
        trials = list(TRIALS)
        trials[index] = trials[index]._replace(**changes)
        with self.assertRaisesRegex(CheckError, message):
            checker.check_trials(trials)

    def test_valid_transitions(self):
        checker.check_trials(TRIALS)

    def test_int64_bounds(self):
        last = TRIALS[FAULT]._replace(epoch=checker.INT64_MAX)
        checker.check_trials([*TRIALS[:FAULT], last])
        self.assert_rejected(FAULT, "bounds", epoch=checker.INT64_MAX + 1)

    def test_identity(self):
        for index, message, changes in (
            (SOLO, "epoch", {"epoch": 0}),
            (TIMER, "epoch", {"epoch": 4}),
            (RENDEZVOUS, "epoch", {"epoch": 3}),
            (SOLO, "serial is not positive", {"serial": 0}),
            (FAULT, "serial changed", {"serial": 8}),
        ):
            with self.subTest(index=index, changes=changes):
                self.assert_rejected(index, message, **changes)

    def test_cpus(self):
        for index, message, changes in (
            (SOLO, "used an AP", {"ap": 1}),
            (TIMER, "bsp", {"bsp": 1}),
            (TIMER, "distinct", {"ap": 0}),
            (TIMER, "distinct", {"ap": checker.MAX_CPUS}),
        ):
            with self.subTest(index=index, changes=changes):
                self.assert_rejected(index, message, **changes)

    def test_tickets(self):
        for index, message, changes in (
            (SOLO, "first stop ticket", {"first": 0}),
            (SOLO, "second stop ticket", {"second": 99}),
            (TIMER, "second stop ticket", {"second": 0}),
            (TIMER, "reused", {"second": 12}),
            (RENDEZVOUS, "reused", {"first": 11}),
            (FAULT, "reused", {"second": 13}),
        ):
            with self.subTest(index=index, changes=changes):
                self.assert_rejected(index, message, **changes)

    def test_outcomes(self):
        for name, index, changes in (
            ("solo peer ran", SOLO, {"word1": 1}),
            ("timer missed", TIMER, {"right": 1}),
            ("stalled handshake", RENDEZVOUS, {"word1": 1}),
            ("one side timed out", RENDEZVOUS, {"left": 2}),
            ("crossed fault", FAULT, {"left": 2, "right": 3}),
        ):
            with self.subTest(name):
                self.assert_rejected(index, "expected", **changes)

    def test_release_and_ok(self):
        for index in range(len(TRIALS)):
            for field in ("released", "ok"):
                for value in (0, 2):
                    with self.subTest(index=index, field=field, value=value):
                        self.assert_rejected(
                            index, f"{field} is not 1", **{field: value}
                        )


class SessionTests(unittest.TestCase):
    def test_valid_events(self):
        events = [*TRIALS, Epilogue.BALANCED]
        self.assertEqual(checker.check_overlap(events), list(TRIALS))
        checker.check_no_ap([Epilogue.NO_AP])

    def test_rejected_overlap_events(self):
        solo, timer, rendezvous, fault = TRIALS
        done = Epilogue.BALANCED
        for name, events in (
            ("empty", []),
            ("completion only", [done]),
            ("missing trial", [solo, timer, fault, done]),
            ("missing last trial", [solo, timer, rendezvous, done]),
            ("duplicate trial", [solo, timer, timer, rendezvous, fault, done]),
            ("extra trial", [*TRIALS, fault, done]),
            ("reordered", [timer, solo, rendezvous, fault, done]),
            ("missing completion", [*TRIALS]),
            ("early completion", [solo, timer, rendezvous, done, fault]),
            ("duplicate completion", [*TRIALS, done, done]),
            ("trailing trial", [*TRIALS, done, solo]),
            ("duplicate session", [*TRIALS, done, *TRIALS, done]),
            ("denied", [Epilogue.NO_AP]),
            ("denied after session", [*TRIALS, done, Epilogue.NO_AP]),
        ):
            with self.subTest(name), self.assertRaises(CheckError):
                checker.check_overlap(events)

    def test_rejected_no_ap_events(self):
        denied = Epilogue.NO_AP
        for name, events in (
            ("empty", []),
            ("overlap", [*TRIALS, Epilogue.BALANCED]),
            ("duplicate", [denied, denied]),
            ("with trial", [TRIALS[SOLO], denied]),
            ("with completion", [denied, Epilogue.BALANCED]),
        ):
            with self.subTest(name), self.assertRaises(CheckError):
                checker.check_no_ap(events)


class SerialTests(unittest.TestCase):
    def assert_unreadable(self, data, message):
        with self.assertRaisesRegex(CheckError, message):
            checker.read_events(data)

    def test_failed_record_parses_but_is_rejected(self):
        for ending in (b"\n", b"\r\n"):
            with self.subTest(ending=ending):
                events = checker.read_events(
                    b"boot \xff noise\n" + FAILED_RECORD + ending + b"partial noise"
                )
                self.assertEqual(
                    events, [TRIALS[SOLO]._replace(released=0, ok=0)]
                )
                with self.assertRaisesRegex(CheckError, "released"):
                    checker.check_overlap(events)

    def test_malformed_records(self):
        for name, old, new in (
            ("leading zero", b"epoch=4", b"epoch=04"),
            ("sign", b"epoch=4", b"epoch=+4"),
            ("negative", b"epoch=4", b"epoch=-4"),
            ("hex", b"epoch=4", b"epoch=0x4"),
            ("empty value", b"epoch=4", b"epoch="),
            ("oversized", b"epoch=4", b"epoch=" + b"9" * 5000),
            ("non-ASCII digit", b"epoch=4", "epoch=\u0664".encode()),
            ("double space", b" epoch", b"  epoch"),
            ("tab", b" epoch", b"\tepoch"),
            ("missing field", b" bsp=0", b""),
            ("swapped fields", b"bsp=0 ap=0", b"ap=0 bsp=0"),
            ("truncated", b" released=0 ok=0", b""),
            ("trailing space", b" ok=0", b" ok=0 "),
            ("extra field", b" ok=0", b" ok=0 x=1"),
            ("extra CR", b" ok=0", b" ok=0\r"),
        ):
            with self.subTest(name):
                self.assertEqual(FAILED_RECORD.count(old), 1)
                self.assert_unreadable(
                    FAILED_RECORD.replace(old, new) + b"\r\n", "malformed"
                )

    def test_malformed_epilogues(self):
        for body in (b"", b" PASS", b" PASS balanced=0", b" PASS balanced=1 ",
                     b" DENIED", b" DENIED other", b" DENIED no-ap extra"):
            with self.subTest(body=body):
                self.assert_unreadable(checker.TAG + body + b"\n", "malformed")

    def test_impostors(self):
        for name, line in (
            ("log prefix", b"[COMP-LOG] 10: " + FAILED_RECORD),
            ("space prefix", b" " + FAILED_RECORD),
            ("CR prefix", b"noise\r" + FAILED_RECORD),
            ("NUL prefix", b"\0" + FAILED_RECORD),
            ("lowercase tag", b"[supervision-pair] mode=3"),
            ("missing bracket", FAILED_RECORD[1:]),
            ("partial tag", b"[SUPERVISION-PA"),
            ("short partial tag", b"noise [SUPERV"),
        ):
            with self.subTest(name):
                self.assert_unreadable(line + b"\n", "prefixed|damaged")

    def test_unterminated_records(self):
        for data in (FAILED_RECORD, FAILED_RECORD + b"\r", b"[SUPERV"):
            with self.subTest(data=data):
                self.assert_unreadable(data, "unterminated")

    def test_panics_and_failures(self):
        for data, message in (
            (b"PANIC: trap\n", "panic"),
            (b"KERNEL PANIC", "panic"),
            (b"Kernel panic - not syncing\n", "panic"),
            (b"[SUPERVISION-PAIR] FAIL\n", "failure"),
            (b"[OTHER-GATE] FAIL reason=1\n", "failure"),
            (b"[COMP-LOG] 10: [OTHER-GATE] FAILED", "failure"),
        ):
            with self.subTest(data=data):
                self.assert_unreadable(data, message)

    def test_unrelated_noise_has_no_events(self):
        self.assertEqual(
            checker.read_events(b"cmdline panic=1\n[OTHER] fail=0\n\xff\0\r\n"), []
        )


class CommandTests(unittest.TestCase):
    def run_main(self, *args):
        stdout, stderr = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            status = checker.main([*args, "serial.log"])
        output = stdout.getvalue() + stderr.getvalue()
        self.assertNotIn("SUPERVISION-PAIR", output)
        return status, stdout.getvalue(), stderr.getvalue()

    def test_reports_distinguish_overlap_from_unavailable(self):
        overlap = [*TRIALS, Epilogue.BALANCED]
        denied = [Epilogue.NO_AP]
        for args, events, status, message in (
            ((), overlap, 0, "overlap evidence consistent"),
            ((), denied, 1, "gate unavailable"),
            (("--expect-no-ap",), denied, 0, "overlap NOT tested"),
            (("--expect-no-ap",), overlap, 1, "expected exactly one no-AP denial"),
        ):
            with (
                self.subTest(args=args, status=status),
                mock.patch.object(Path, "read_bytes", return_value=b""),
                mock.patch.object(checker, "read_events", return_value=events),
            ):
                actual, stdout, stderr = self.run_main(*args)
                self.assertEqual(actual, status)
                self.assertIn(message, stderr if status else stdout)
                self.assertEqual(stdout if status else stderr, "")

    def test_rejected_input_is_not_echoed(self):
        data = b"noise\n[COMP-LOG] 10: " + FAILED_RECORD + b"\n"
        with mock.patch.object(Path, "read_bytes", return_value=data):
            status, stdout, stderr = self.run_main()
        self.assertEqual((status, stdout), (1, ""))
        self.assertIn("line 2: prefixed", stderr)

    def test_unreadable_log(self):
        error = FileNotFoundError(2, "No such file or directory")
        with mock.patch.object(Path, "read_bytes", side_effect=error):
            status, stdout, stderr = self.run_main()
        self.assertEqual((status, stdout), (2, ""))
        self.assertIn("cannot read serial log", stderr)


if __name__ == "__main__":
    unittest.main()
