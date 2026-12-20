#!/usr/bin/env python3
"""Check lifecycle isolation and the two actual backing images after QEMU exits."""
import hashlib
import os
import re
import sys
from pathlib import Path


FAILURE = re.compile(r"(?im)^.*(?:HV-MANAGED-FAIL|Kernel panic|\[PANIC\]|\bOops:|soft lockup|hard LOCKUP).*$")
PARTITION = 2048 * 512
MARKER_OFFSET = PARTITION + 8 * 512
BOOT_ID = r"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}"
STRESS = os.environ.get("MANAGED_STRESS") == "1"


def require(condition, message):
    if not condition:
        raise SystemExit("FAIL: " + message)


def no_guest_failure(log):
    bad = FAILURE.search(log)
    require(not bad, bad[0] if bad else "guest failure")


def disk_counter(guest, path, offset):
    with open(path, "rb") as image:
        image.seek(offset)
        sector = image.read(512)
    match = re.fullmatch(rb"FSC-MANAGED ([01]) ([0-9]+)\n\x00*", sector)
    require(len(sector) == 512 and match is not None and int(match[1]) == guest,
            f"guest {guest}: wrong offline disk signature")
    return int(match[2])


def disk_trace(log, guest, prefix=""):
    line = r"(?m)^" + re.escape(prefix) + r"[^\n]*"
    ready = list(re.finditer(line + rf"HV-MANAGED-READY id=([01]) cpus=2 counter=([0-9]+) boot-id=({BOOT_ID})(?=\n)", log))
    require(all(int(entry[1]) == guest for entry in ready), f"guest {guest}: wrong boot identity")
    beats = list(re.finditer(line + r"HV-HEARTBEAT ([0-9]+)(?=\n)", log))
    return ready, beats


def check_trace(guest, ready, beats, boots, initial):
    require(len(ready) == boots, f"guest {guest}: expected {boots} boots, observed {len(ready)}")
    require(len({entry[3] for entry in ready}) == boots, f"guest {guest}: Linux boot identity reused")
    require(int(ready[0][2]) == initial,
            f"guest {guest}: expected reopening counter {initial}, found {ready[0][2]}")
    require(beats and ready[0].end() < beats[0].start(), f"guest {guest}: missing ready/heartbeat ordering")
    last = initial
    for boot, entry in enumerate(ready):
        loaded = int(entry[2])
        # A forced restart can interrupt one write after it reaches disk but
        # before its heartbeat. It cannot lose an acknowledged write.
        require(last <= loaded <= last + 1,
                f"guest {guest} boot {boot + 1}: reloaded {loaded} after durable heartbeat {last}")
        end = ready[boot + 1].start() if boot + 1 < boots else float("inf")
        values = [int(beat[1]) for beat in beats if entry.end() < beat.start() < end]
        require(len(values) >= 2, f"guest {guest} boot {boot + 1}: missing durable heartbeats")
        require(all(value == loaded + n for n, value in enumerate(values, 1)),
                f"guest {guest} boot {boot + 1}: counter not contiguous from {loaded}: {values}")
        last = values[-1]
    return last


def check_persisted(guest, last, persisted):
    # Destruction may land between a durable write and its serial heartbeat.
    require(last <= persisted <= last + 1,
            f"guest {guest}: disk counter {persisted}, last heartbeat {last}")


def check_records(guest, path, ready, beats, persisted, partition=PARTITION):
    # The Linux boot UUID comes from the console, not the disk. Reconstruct
    # every committed record independently, including the last write if a
    # reset reached the disk before its serial acknowledgement.
    first = {int(entry[2]) + 1 for entry in ready}
    for beat in beats:
        cpu = 0 if int(beat[1]) in first else 1
        require(f"HV-MANAGED-IO cpu={cpu} ping=2 HV-HEARTBEAT " in beat[0],
                f"guest {guest}: missing CPU {cpu} network/disk completion at {beat[1]}")
    require(persisted < (896 if STRESS else 1024), f"guest {guest}: record log exceeds its grant")
    with open(path, "rb") as image:
        image.seek(partition + 8192)
        for i, entry in enumerate(ready):
            end = int(ready[i + 1][2]) if i + 1 < len(ready) else persisted
            for n in range(int(entry[2]) + 1, end + 1):
                header = f"FSC-IO {guest} {n:08d} {entry[3]} ".encode()
                expected = b"".join(header + b"%08d\n" % line for line in range(128))
                require(image.read(8192) == expected,
                        f"guest {guest}: corrupt or foreign record {n} from boot {entry[3]}")
    print(f"guest {guest}: verified {persisted} private 8 KiB records across {len(ready)} boot(s), CPU hotplug and gateway echoes")


def check_resets(log, guest, path, boots, nested=False, partition=PARTITION):
    warning = re.search(r'(?m)^.*(?:WARNING: CPU|BUG:|Call Trace:|cut here|hard LOCKUP|soft lockup).*$', log)
    require(not warning, warning[0] if warning else 'kernel warning')
    prefix = rf'\[G{guest}\] ' if nested else ''
    device = r'00:02\.0' if nested else r'01:00\.0'
    expected = [r'HV-HOTPLUG-OFFLINE cpu=1 direct-read=ok', r'HV-HOTPLUG-ONLINE cpu=1 direct-read=ok']
    expected += [rf'HV-PCI-RING {stage} cpu=1 rx=[1-9]\d* tx=[1-9]\d*' for stage in ('rx', 'tx', 'restore')]
    expected += [r'HV-PCI-LOAD round=1 passes=([2-9]|[1-9]\d+) bytes=131072',
                 r'HV-PCI-FLR cpu=1 status=0 queue=[1-9]\d* rx=[1-9]\d*',
                 rf'HV-PCI-RESET-OK round=1 cpu=1 rescan=0000:{device} direct-read=ok ping=ok',
                 r'HV-PCI-DATA sha256=[0-9a-f]{64}', rf'HV-MANAGED-READY id={guest} .*']
    records = re.findall(rf'(?m)^{prefix}(HV-(?:PCI-|HOTPLUG-|MANAGED-READY ).*)$', log)
    require(len(records) == boots * len(expected), f'guest {guest}: incomplete PCI reset records: {records}')
    for record, pattern in zip(records, expected * boots):
        require(re.fullmatch(pattern, record), f'guest {guest}: expected {pattern}, got {record}')
    with open(path, 'rb') as image:
        image.seek(partition + 7 * 1024 * 1024)
        digest = hashlib.sha256(image.read(131072)).hexdigest()
    require(records[-2] == 'HV-PCI-DATA sha256=' + digest, f'guest {guest}: corrupt post-FLR payload')
    print(f'guest {guest}: {boots} live queue reset/FLR cycles; private 128 KiB payload intact')


def check_resources(log, boots):
    # Each guest owns two workers across all resets. Do not count a spinning
    # device CPU as evidence that all four vCPUs can run at the same time.
    hosts = int(os.environ.get('HOST_SMP') or 4)
    placement = list(map(int, re.findall(r'(?m)^\[HV\] vcpu \d+ pid=[1-9]\d* host-cpu=(\d+)$', log)))
    require(len(placement) == 4 and len(set(placement)) == min(hosts, 4) and max(placement) < hosts,
            f'guest workers do not use the available CPUs: {placement} on {hosts} hosts')
    require(hosts <= 4 or 0 not in placement, 'no CPU reserved for host devices despite spare capacity')
    print(f'dual guest worker CPUs: {placement}')
    # The manager always retires guest 0 before shutting down guest 1.
    # Reconcile each boot independently: an aggregate can conceal a lost
    # vCPU report at reset followed by a stale duplicate at shutdown.
    stops = list(re.finditer(r'(?m)^\[HV\] VM stopped state=\d+ exits=0x(?:0x)?([0-9a-f]+) free pages=(\d+)$', log))
    require(len(stops) == boots + 1, 'missing VM stop counters')
    for i, stop in enumerate(stops):
        guest = int(i == boots)
        end = stops[i + 1].start() if i < boots else len(log)
        rows = re.findall(r'(?m)^\[HV\] exit reasons vm=(\d+) vcpu=(\d+)((?: \d+=0x[0-9a-f]+)+)$',
                          log[stop.end():end])
        require([(int(vm), int(cpu)) for vm, cpu, _ in rows] == [(guest, 0), (guest, 1)],
                f'guest {guest}: missing or out-of-order vCPU exit reports')
        totals = [sum(int(word.split('=')[1], 16) for word in row.split()) for _, _, row in rows]
        require(min(totals) > 0 and sum(totals) == int(stop[1], 16), f'guest {guest}: inconsistent VM exit total')
        print(f'guest {guest} boot {1 if guest else i + 1}: vCPU exits={totals}, L1 free pages={stop[2]}')


def nested(logpath, disk0, disk1, domains, pci, boots, mode=None, *previous):
    log = Path(logpath).read_text(errors="replace").replace("\r", "")
    boots = int(boots)
    if mode == "lifecycle":
        # Only this exact panic of guest 0 is expected. Its ordering, source,
        # and actual VMM triple fault are independently required by measure.py.
        failure_log, n = re.subn(r"(?m)^\[G0\] Kernel panic - not syncing: sysrq triggered crash$", "", log, count=1)
        require(n == 1, "missing expected guest 0 panic")
        no_guest_failure(failure_log)
    else:
        no_guest_failure(log)
    require(re.search(rf"(?m)^\[MANAGER\] domains={domains}$", log), "wrong manager topology")
    failed = re.search(r"(?m)^\[MANAGER\] (?:mismatch|progress failed|failed to sample|FAIL)\b.*$", log)
    require(not failed, failed[0] if failed else "manager failed")
    markers = ["ready both", "paused 0", "resumed 0", "reset request 0", "reset 0"]
    if boots == 3:
        markers += ["power-cycle held 0", "power-cycle request 0", "power-cycle started 0", "power-cycle recovered 0"]
    markers += ["destroyed 0", "stale commands denied 0"]
    if pci == "1":
        markers.append("shutdown 1")
    markers += ["destroyed 1", "PASS"]
    positions = {}
    pos = 0
    for marker in markers:
        match = re.search(r"(?m)^\[MANAGER\] " + marker + "$", log[pos:])
        require(match is not None, f"missing or out-of-order manager marker {marker}")
        pos += match.end()
        positions[marker] = pos

    if pci == "1":
        shutdown = log[positions["stale commands denied 0"]:positions["shutdown 1"]]
        require(re.search(r"(?m)^\[G1\].*HV-POWER-OFF$", shutdown), "missing Linux power-button shutdown")
    returned = re.search(r"(?m)^\[MANAGER\] unreclaimed pages=(-?\d+)$",
                         log[positions["destroyed 1"]:positions["PASS"]])
    require(returned and int(returned[1]) <= 0, "missing or incomplete managed guest page recovery")
    print(f"manager: unreclaimed pages={returned[1]}")
    if STRESS:
        check_resources(log, boots)
    cow = mode in ("fresh", "rollback")
    if mode == "rollback":
        require("[HV] COW guest 0 rolled back" in log, "composer did not roll back guest 0")
    ready_ends = []
    boot_ids = set()
    heartbeats = []
    for guest, path in enumerate((disk0, disk1)):
        ready, beats = disk_trace(log, guest, f"[G{guest}]")
        initial = 0
        if mode == "rollback":
            prior = disk_counter(guest, previous[guest], 0)
            require(prior > 0, f"guest {guest}: previous run did not persist a private marker")
            if guest == 1:
                initial = prior
        last = check_trace(guest, ready, beats, 1 if guest else boots, initial)
        require(boot_ids.isdisjoint(entry[3] for entry in ready), "guests shared a Linux boot identity")
        boot_ids.update(entry[3] for entry in ready)
        ready_ends.append(ready[0].end())
        heartbeats.append([entry.start() for entry in beats])
        require(heartbeats[guest][0] < positions["ready both"], f"guest {guest}: no heartbeat before ready")
        stop = positions[f"destroyed {guest}"]
        require(heartbeats[guest][-1] < stop, f"guest {guest}: heartbeat after destroy")
        if guest == 0:
            require(positions["reset request 0"] < ready[1].start() < positions.get("power-cycle held 0", stop),
                    "guest 0: second boot outside reset/recovery window")
            if boots == 3:
                require(positions["power-cycle request 0"] < ready[2].start() < positions["power-cycle recovered 0"],
                        "guest 0: third boot outside forced power cycle")
                require(not any(positions["power-cycle held 0"] < beat < ready[2].start() for beat in heartbeats[0]),
                        "guest 0's old boot ran after it was held for forced power cycle")
                positions["reset boot ready"] = ready[1].start()
                positions["power-cycle boot ready"] = ready[2].start()
        partition = 20480 * 512 if guest == 1 and mode == 'shared-nvme' else PARTITION
        persisted = disk_counter(guest, path, 0 if cow else partition + 8 * 512)
        check_persisted(guest, last, persisted)
        if boots == 3 and not cow:
            check_records(guest, path, ready, beats, persisted, partition)
            if STRESS:
                check_resets(log, guest, path, len(ready), nested=True, partition=partition)
        print(f"guest {guest}: {len(beats)} durable heartbeats, offline counter {persisted}")

    both_live = log[max(ready_ends):positions["ready both"]]
    for guest in (0, 1):
        probe = re.search(rf"(?m)^\[G{guest}\].*HV-NET-PROBE id={guest}$", both_live)
        require(probe is not None and
                re.search(rf"(?m)^\[G{guest}\].*HV-NET-ISOLATED id={guest}$", both_live[probe.end():]),
                f"guest {guest}: peer isolation was not probed while both guests were running")

    def count(guest, start, end):
        return sum(positions[start] < beat < positions[end] for beat in heartbeats[guest])

    require(count(0, "paused 0", "resumed 0") == 0, "paused guest 0 made progress")
    require(count(0, "resumed 0", "reset request 0") >= 2, "guest 0 disk did not resume")
    for start, end, minimum in [("paused 0", "resumed 0", 3),
                                ("reset request 0", "destroyed 0", 1),
                                ("destroyed 0", "destroyed 1", 2)]:
        require(count(1, start, end) >= minimum, f"guest 1 disk made insufficient progress after {start}")
    if boots == 3:
        for action in ("reset", "power-cycle"):
            require(count(1, f"{action} request 0", f"{action} boot ready") >= 1,
                    f"guest 1 made no durable progress while guest 0 rebooted after {action}")
        require(count(1, "power-cycle held 0", "power-cycle request 0") >= 3,
                "guest 1 disk stalled while guest 0 was held")
        require(count(1, "power-cycle request 0", "power-cycle recovered 0") >= 2,
                "guest 1 disk stalled during guest 0 recovery")
        print("PASS: Linux disk persistence through pause/resume, reset and forced power cycle, with sibling isolation")
    else:
        print("PASS: Linux disk persistence through pause/resume and reset, with sibling isolation")


if __name__ == "__main__":
    nested(*sys.argv[1:])
