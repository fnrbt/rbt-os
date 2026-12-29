#!/usr/bin/env python3
"""Sanity-check supervision-pair evidence in a captured serial log.

This is a host-side consistency check of trusted serial output produced by an
independently controlled synthetic gate. It does not authenticate arbitrary
input: anyone able to write the log can satisfy it. A pass admits neither NT
nor a VM. Diagnostics never echo log lines, so this tool's own output cannot
be mistaken for gate evidence.

Exit status: 0 accepted, 1 evidence rejected, 2 usage or I/O error.
"""

import argparse
import enum
from pathlib import Path
import re
import sys
from typing import NamedTuple

TAG = b"[SUPERVISION-PAIR]"
INT64_MAX = 2**63 - 1
MAX_CPUS = 16  # rtMaxCpus


class CheckError(Exception):
    """The log is not acceptable evidence."""


class Trial(NamedTuple):
    """One trial record; field order is the wire order."""

    mode: int
    epoch: int
    bsp: int
    ap: int
    serial: int
    first: int
    second: int
    left: int
    right: int
    word0: int
    word1: int
    released: int
    ok: int


class Epilogue(enum.Enum):
    BALANCED = b" PASS balanced=1"
    NO_AP = b" DENIED no-ap"


SOLO = 3
MODE_NAMES = {3: "solo", 2: "timer", 0: "rendezvous", 1: "fault"}
# Required mode order, with the exact (left, right, word0, word1) of each.
OUTCOMES = (
    (3, (2, 0, 1, 0)),
    (2, (2, 2, 1, 1)),
    (0, (1, 1, 3, 3)),
    (1, (3, 2, 1, 1)),
)

EPILOGUES = {TAG + epilogue.value: epilogue for epilogue in Epilogue}
# 19 digits hold any int64; check_trials applies the exact upper bound.
TRIAL_RE = re.compile(
    re.escape(TAG)
    + b"".join(rb" %s=(0|[1-9][0-9]{0,18})" % name.encode() for name in Trial._fields)
)
TAG_RE = re.compile(rb"(?i:\[supervision-)|SUPERVISION-PAIR")
PANIC_RE = re.compile(rb"PANIC|(?i:kernel panic)")
FAIL_RE = re.compile(
    rb"\[[\w.:-]+\].*(?<![A-Za-z])FAIL(?:S|ED|URE)?(?![A-Za-z])"
)


def mentions_tag(line):
    """Whether line holds the tag, a damaged tag, or ends partway through it."""
    return bool(TAG_RE.search(line)) or any(
        line.endswith(TAG[:size]) for size in range(len(b"[SUP"), len(TAG))
    )


def parse_record(line):
    """Parse one complete record, without its line ending."""
    if line in EPILOGUES:
        return EPILOGUES[line]
    match = TRIAL_RE.fullmatch(line)
    if match:
        return Trial(*map(int, match.groups()))
    if not line.startswith(TAG):
        raise CheckError("prefixed record or damaged tag")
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
        if not mentions_tag(line):
            continue
        if number == len(lines):
            raise CheckError(f"line {number}: unterminated record")
        try:
            events.append(parse_record(line.removesuffix(b"\r")))
        except CheckError as error:
            raise CheckError(f"line {number}: {error}") from None
    return events


def check_trials(trials):
    """Check the complete four-trial sequence."""

    def require(condition, message):
        if not condition:
            raise CheckError(f"trial {index} ({MODE_NAMES[mode]}): {message}")

    epoch = 0
    tickets = set()
    for index, (trial, (mode, outcome)) in enumerate(zip(trials, OUTCOMES), 1):
        require(trial.mode == mode, f"expected mode {mode}, got {trial.mode}")
        for name, value in trial._asdict().items():
            require(0 <= value <= INT64_MAX, f"{name} is outside int64 bounds")

        require(trial.epoch > epoch, "epoch is not positive and strictly increasing")
        epoch = trial.epoch
        require(trial.serial > 0, "process serial is not positive")
        require(trial.serial == trials[0].serial, "process serial changed")

        require(trial.bsp == 0, "bsp is not CPU 0")
        require(trial.first > 0, "first stop ticket is missing")
        if mode == SOLO:
            require(trial.ap == 0, "solo trial used an AP")
            require(trial.second == 0, "solo trial has a second stop ticket")
        else:
            require(1 <= trial.ap < MAX_CPUS, "ap is not a distinct, valid CPU")
            require(trial.second > 0, "second stop ticket is missing")
        for ticket in filter(None, (trial.first, trial.second)):
            require(ticket not in tickets, f"stop ticket {ticket} was reused")
            tickets.add(ticket)

        actual = (trial.left, trial.right, trial.word0, trial.word1)
        require(
            actual == outcome,
            f"(left, right, word0, word1) is {actual}, expected {outcome}",
        )
        require(trial.released == 1, "released is not 1")
        require(trial.ok == 1, "ok is not 1")

    if len(trials) != len(OUTCOMES):
        raise CheckError(f"expected {len(OUTCOMES)} trials, found {len(trials)}")


def check_overlap(events):
    """Require one complete overlap session and return its trials."""
    if not events:
        raise CheckError("no gate records found")
    if Epilogue.NO_AP in events:
        raise CheckError("gate unavailable (no AP); overlap was not tested")
    trials = [event for event in events if isinstance(event, Trial)]
    check_trials(trials)
    if events[len(OUTCOMES):] != [Epilogue.BALANCED]:
        raise CheckError("expected exactly one completion, after the last trial")
    return trials


def check_no_ap(events):
    """Require a lone no-AP denial."""
    if events != [Epilogue.NO_AP]:
        raise CheckError("expected exactly one no-AP denial and no other records")


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="Sanity-check trusted serial output from the synthetic "
        "supervision-pair gate. Does not authenticate the log or admit NT or a VM."
    )
    parser.add_argument(
        "--expect-no-ap",
        action="store_true",
        help="accept only the gate's no-AP denial; this is not overlap evidence",
    )
    parser.add_argument("serial_log", metavar="SERIAL_LOG", type=Path)
    args = parser.parse_args(argv)

    try:
        events = read_events(args.serial_log.read_bytes())
        if args.expect_no_ap:
            check_no_ap(events)
            print("gate unavailable as expected: no AP; overlap NOT tested")
        else:
            trials = check_overlap(events)
            aps = ", ".join(str(trial.ap) for trial in trials if trial.mode != SOLO)
            print(
                "overlap evidence consistent: 1 solo and 3 paired trials, "
                f"process serial {trials[0].serial}, paired APs {aps}"
            )
    except OSError as error:
        print(f"error: cannot read serial log: {error.strerror}", file=sys.stderr)
        return 2
    except CheckError as error:
        print(f"rejected: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
