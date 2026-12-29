#!/usr/bin/env python3
"""Tests for check_supervision_revoke.

Accepted evidence exists here only as structured values. Serial text is used
only for input the checker must reject, so no passing transcript is ever made.
"""

import contextlib
import io
from pathlib import Path
import unittest
from unittest import mock

import check_supervision_revoke as checker
from check_supervision_revoke import CheckError, INT64_MAX, MAX_CPUS, NO_AP, Withdrawal

VALID = Withdrawal(
    serial=7, bsp=0, ap=3, first=11, second=12, active=1, word1=1, right=2,
    released=1, stale=1, retired=1, balanced=1,
)

# Well-formed but failed: it parses, and can never be accepted.
FAILED_RECORD = (
    b"[SUPERVISION-WITHDRAW] serial=7 bsp=0 ap=3 first=11 second=12 active=1"
    b" word1=1 right=2 released=0 stale=0 retired=0 balanced=0 PASS"
)


class RecordTests(unittest.TestCase):
    def test_valid_boundaries(self):
        for changes in (
            {},
            {"ap": 1},
            {"ap": MAX_CPUS - 1},
            {"serial": 1, "first": 1, "second": 2},
            {"serial": INT64_MAX, "first": INT64_MAX - 1, "second": INT64_MAX},
        ):
            with self.subTest(changes=changes):
                checker.check_record(VALID._replace(**changes))

    def test_rejected_values(self):
        for message, changes in (
            ("serial is not positive", {"serial": 0}),
            ("bounds", {"serial": -1}),
            ("bounds", {"serial": INT64_MAX + 1}),
            ("bounds", {"second": INT64_MAX + 1}),
            ("bsp is not 0", {"bsp": 1}),
            ("distinct, valid CPU", {"ap": 0}),
            ("distinct, valid CPU", {"ap": MAX_CPUS}),
            ("first stop ticket", {"first": 0}),
            ("does not follow", {"second": 0}),
            ("does not follow", {"second": 11}),  # reused
            ("does not follow", {"first": 12, "second": 11}),  # swapped
        ):
            with self.subTest(changes=changes):
                with self.assertRaisesRegex(CheckError, message):
                    checker.check_record(VALID._replace(**changes))

    def test_rejected_outcomes(self):
        for name in (
            "active", "word1", "right", "released", "stale", "retired", "balanced"
        ):
            # 0 is untouched; the others are stale or impossible outcomes.
            for value in {0, 1, 2, 3} - {getattr(VALID, name)}:
                with self.subTest(name=name, value=value):
                    with self.assertRaisesRegex(CheckError, f"{name} is not"):
                        checker.check_record(VALID._replace(**{name: value}))


class EventTests(unittest.TestCase):
    def test_valid_events(self):
        checker.check_withdrawal([VALID])
        checker.check_no_ap([NO_AP])

    def test_rejected_withdrawal_events(self):
        for message, events in (
            ("no gate records", []),
            ("exactly one", [VALID, VALID]),
            ("gate unavailable", [NO_AP]),
            ("gate unavailable", [VALID, NO_AP]),
        ):
            with self.subTest(events=events):
                with self.assertRaisesRegex(CheckError, message):
                    checker.check_withdrawal(events)

    def test_rejected_no_ap_events(self):
        for events in ([], [VALID], [NO_AP, NO_AP], [NO_AP, VALID]):
            with self.subTest(events=events), self.assertRaises(CheckError):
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
                    events,
                    [VALID._replace(released=0, stale=0, retired=0, balanced=0)],
                )
                with self.assertRaisesRegex(CheckError, "released is not 1"):
                    checker.check_withdrawal(events)

    def test_malformed_records(self):
        for name, old, new in (
            ("leading zero", b"serial=7", b"serial=07"),
            ("sign", b"serial=7", b"serial=+7"),
            ("negative", b"serial=7", b"serial=-7"),
            ("hex", b"serial=7", b"serial=0x7"),
            ("empty value", b"serial=7", b"serial="),
            ("oversized", b"serial=7", b"serial=" + b"9" * 5000),
            ("non-ASCII digit", b"serial=7", "serial=\u0667".encode()),
            ("double space", b" serial", b"  serial"),
            ("tab", b" serial", b"\tserial"),
            ("missing field", b" bsp=0", b""),
            ("swapped fields", b"bsp=0 ap=3", b"ap=3 bsp=0"),
            ("duplicate field", b" bsp=0", b" bsp=0 bsp=0"),
            ("truncated", b" balanced=0 PASS", b""),
            ("missing verdict", b" PASS", b""),
            ("trailing space", b" PASS", b" PASS "),
            ("extra field", b" PASS", b" PASS x=1"),
            ("extra CR", b" PASS", b" PASS\r"),
        ):
            with self.subTest(name):
                self.assertEqual(FAILED_RECORD.count(old), 1)
                self.assert_unreadable(
                    FAILED_RECORD.replace(old, new) + b"\r\n", "malformed"
                )

    def test_malformed_denials(self):
        for body in (b"", b" DENIED", b" DENIED other", b" DENIED no-ap extra"):
            with self.subTest(body=body):
                self.assert_unreadable(checker.TAG + body + b"\n", "malformed")

    def test_impostors(self):
        for name, line in (
            ("log prefix", b"[COMP-LOG] 10: " + FAILED_RECORD),
            ("space prefix", b" " + FAILED_RECORD),
            ("CR prefix", b"noise\r" + FAILED_RECORD),
            ("NUL prefix", b"\0" + FAILED_RECORD),
            ("missing bracket", FAILED_RECORD[1:]),
            ("lowercase tag", b"[supervision-withdraw] serial=7"),
            ("partial tag", b"[SUPERVISION-WITH"),
            ("short partial tag", b"noise [SUPERV"),
            ("pair trial", b"[SUPERVISION-PAIR] mode=3"),
            ("pair completion", b"[SUPERVISION-PAIR] PASS balanced=1"),
            ("pair denial", b"[SUPERVISION-PAIR] DENIED no-ap"),
            ("other subtag", b"[SUPERVISION-OTHER] PASS"),
        ):
            with self.subTest(name):
                self.assert_unreadable(line + b"\n", "prefixed, damaged or foreign")

    def test_mixed_with_pair_record(self):
        self.assert_unreadable(
            FAILED_RECORD + b"\n[SUPERVISION-PAIR] PASS balanced=1\n",
            "line 2: prefixed, damaged or foreign",
        )

    def test_unterminated_records(self):
        for data in (FAILED_RECORD, FAILED_RECORD + b"\r", b"[SUPERV"):
            with self.subTest(data=data):
                self.assert_unreadable(data, "unterminated")

    def test_panics_and_failures(self):
        for data, message in (
            (b"PANIC: trap\n", "panic"),
            (b"Kernel panic - not syncing", "panic"),
            (FAILED_RECORD + b"\nPANIC: trap\n", "line 2: panic"),
            (checker.TAG + b" FAIL\n", "failure"),
            (b"[OTHER-GATE] FAILED", "failure"),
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
        self.assertNotIn("SUPERVISION-", stdout.getvalue() + stderr.getvalue())
        return status, stdout.getvalue(), stderr.getvalue()

    def test_modes_are_exclusive(self):
        for args, events, status, message in (
            ((), [VALID], 0, "withdrawal evidence consistent"),
            ((), [NO_AP], 1, "gate unavailable"),
            (("--expect-no-ap",), [NO_AP], 0, "withdrawal NOT tested"),
            (("--expect-no-ap",), [VALID], 1, "expected exactly one no-AP denial"),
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
        data = b"noise\nsecret " + FAILED_RECORD + b"\n"
        with mock.patch.object(Path, "read_bytes", return_value=data):
            status, stdout, stderr = self.run_main()
        self.assertEqual((status, stdout), (1, ""))
        self.assertIn("line 2: prefixed", stderr)
        self.assertNotIn("secret", stderr)

    def test_unreadable_log(self):
        error = FileNotFoundError(2, "No such file or directory")
        with mock.patch.object(Path, "read_bytes", side_effect=error):
            status, stdout, stderr = self.run_main()
        self.assertEqual((status, stdout), (2, ""))
        self.assertIn("cannot read serial log", stderr)


if __name__ == "__main__":
    unittest.main()
