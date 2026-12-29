#!/usr/bin/env python3
"""Sanity-check AP live-lease withdrawal evidence in a captured serial log.

The gate stops two timer-interrupted threads of one delegated process, leaves
the first (BSP) ticket outstanding and reloads only the second (AP) ticket. The
AP must run afresh, have its lease withdrawn under an active claim, see stale
tickets and completion refused, then release the gate and retire its worker.

This is a host-side consistency check of a trusted, independently captured
guest log. It does not authenticate the log: anyone able to write it can
satisfy it. A pass admits neither NT nor a VM. Diagnostics never echo log text,
so this tool's own output cannot be mistaken for gate evidence.

Exit status: 0 accepted, 1 evidence rejected, 2 usage or I/O error.
"""

import argparse
from pathlib import Path
import re
import sys
from typing import NamedTuple

from check_supervision_pair import (
    CheckError,
    FAIL_RE,
    INT64_MAX,
    MAX_CPUS,
    PANIC_RE,
    mentions_tag,
)

NAME = b"SUPERVISION-WITHDRAW"
TAG = b"[" + NAME + b"]"
NO_AP = "no-ap"


class Withdrawal(NamedTuple):
    """The withdrawal record; field order is the wire order."""

    serial: int
    bsp: int
    ap: int
    first: int
    second: int
    active: int
    word1: int
    right: int
    released: int
    stale: int
    retired: int
    balanced: int


EXPECTED = {
    "bsp": 0,
    "active": 1,
    "word1": 1,
    "right": 2,
    "released": 1,
    "stale": 1,
    "retired": 1,
    "balanced": 1,
}

# 19 digits hold any int64; check_record applies the exact upper bound.
RECORD_RE = re.compile(
    re.escape(TAG)
    + b"".join(
        rb" %s=(0|[1-9][0-9]{0,18})" % name.encode() for name in Withdrawal._fields
    )
    + b" PASS"
)


def parse_record(line):
    """Parse one complete record, without its line ending."""
    if line == TAG + b" DENIED no-ap":
        return NO_AP
    match = RECORD_RE.fullmatch(line)
    if match:
        return Withdrawal(*map(int, match.groups()))
    if not line.startswith(TAG):
        raise CheckError("prefixed, damaged or foreign supervision record")
    raise CheckError("malformed record")


def read_events(data):
    """Extract records in order, ignoring only unrelated serial noise."""
    events = []
    lines = data.split(b"\n")
    for number, line in enumerate(lines, 1):
        if PANIC_RE.search(line):
            raise CheckError(f"line {number}: panic reported")
        if FAIL_RE.search(line):
            raise CheckError(f"line {number}: failure marker reported")
        # mentions_tag covers every bracketed supervision tag, even cut short.
        if not (mentions_tag(line) or NAME in line):
            continue
        if number == len(lines):
            raise CheckError(f"line {number}: unterminated record")
        try:
            events.append(parse_record(line.removesuffix(b"\r")))
        except CheckError as error:
            raise CheckError(f"line {number}: {error}") from None
    return events


def check_record(record):
    """Check the values of one withdrawal record."""

    def require(condition, message):
        if not condition:
            raise CheckError(message)

    for name, value in record._asdict().items():
        require(0 <= value <= INT64_MAX, f"{name} is outside int64 bounds")
    require(record.serial > 0, "process serial is not positive")
    require(1 <= record.ap < MAX_CPUS, "ap is not a distinct, valid CPU")
    require(record.first > 0, "first stop ticket is missing")
    require(record.second > record.first, "second stop ticket does not follow first")
    for name, value in EXPECTED.items():
        require(getattr(record, name) == value, f"{name} is not {value}")


def check_withdrawal(events):
    """Require exactly one valid withdrawal record."""
    if not events:
        raise CheckError("no gate records found")
    if NO_AP in events:
        raise CheckError("gate unavailable (no AP); withdrawal was not tested")
    if len(events) != 1:
        raise CheckError("expected exactly one withdrawal record")
    check_record(events[0])


def check_no_ap(events):
    """Require a lone no-AP denial."""
    if events != [NO_AP]:
        raise CheckError("expected exactly one no-AP denial and no other records")


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="Sanity-check trusted serial output from the AP live-lease "
        "withdrawal gate. Does not authenticate the log or admit NT or a VM."
    )
    parser.add_argument(
        "--expect-no-ap",
        action="store_true",
        help="accept only the gate's no-AP denial; this is not withdrawal evidence",
    )
    parser.add_argument("serial_log", metavar="SERIAL_LOG", type=Path)
    args = parser.parse_args(argv)

    try:
        events = read_events(args.serial_log.read_bytes())
        if args.expect_no_ap:
            check_no_ap(events)
            print("gate unavailable as expected: no AP; withdrawal NOT tested")
        else:
            check_withdrawal(events)
            print("withdrawal evidence consistent; log authenticity NOT checked")
    except OSError as error:
        print(f"error: cannot read serial log: {error.strerror}", file=sys.stderr)
        return 2
    except CheckError as error:
        print(f"rejected: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
