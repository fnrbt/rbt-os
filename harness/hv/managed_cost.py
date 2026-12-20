"""Sample QEMU only while all Linux guests are in the same phase."""
import json
import os
import re
import sys
import time
from contextlib import ExitStack
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from managed_check import no_guest_failure, require


TICKS = os.sysconf('SC_CLK_TCK')
PAGE_KIB = os.sysconf('SC_PAGE_SIZE') // 1024
PHASES = ('idle-start', 'idle-end', 'active-start', 'active-end')
SAMPLE = r'HV-COST id=(\d+) (\S+) cpu0=(\d+)/(\d+) cpu1=(\d+)/(\d+) available-kib=(\d+)$'
ASSIGNED_SAMPLE = r'HV-INIT: HV-COST id=(\d+) (\S+)$'
WAKE = r'HV-WAKE id=(\d+) p50-us=(\d+) p95-us=(\d+) max-us=(\d+)$'


def host(pids):
    ticks = rss = 0
    for pid in pids:
        # /proc/PID/stat fields 14, 15 and 24; comm can contain spaces.
        fields = Path(f'/proc/{pid}/stat').read_text().rsplit(')', 1)[1].split()
        ticks += int(fields[11]) + int(fields[12])
        rss += int(fields[21]) * PAGE_KIB
    return time.monotonic(), ticks, rss


def measure(work, deadline, pair=None, assigned=False):
    logs = [vm.log for vm in pair] if pair else [work / 'serial.log']
    pids = [vm.proc.pid for vm in pair] if pair else None
    samples = [[]] if assigned else [[], []]
    wake = [None] * len(samples)
    windows = {'idle': []} if assigned else {'idle': [], 'active': []}
    phases = PHASES[:2] if assigned else PHASES
    partial = [''] * len(logs)
    with ExitStack() as stack:
        files = [stack.enter_context(path.open(errors='replace')) for path in logs]
        while min(map(len, samples)) < len(phases) or None in wake:
            if deadline is not None:
                require(time.monotonic() < deadline, 'timed out waiting for guest cost phases')
            if pair:
                require(all(vm.proc.poll() is None for vm in pair), 'stock QEMU exited during cost measurement')
            else:
                require(Path('/proc', os.environ['QMP_PID']).exists(), 'nested QEMU exited during cost measurement')
            for index, stream in enumerate(files):
                # Read only complete records; serial writes can split a sample.
                lines = (partial[index] + stream.read()).split('\n')
                partial[index] = lines.pop()
                for line in lines:
                    no_guest_failure(line)
                    timing = re.search(WAKE, line)
                    match = timing or re.search(ASSIGNED_SAMPLE if assigned else SAMPLE, line)
                    if not match:
                        continue
                    guest = int(match[1])
                    require(guest < len(samples) and (guest == index if pair else line.startswith(f'[G{guest}] ')),
                            f'wrong cost sample identity: {line}')
                    history = samples[guest]
                    if timing:
                        require(len(history) == 2 and wake[guest] is None, f'bad timer sample order: {line}')
                        median, p95, longest = map(int, timing.groups()[1:])
                        require(median <= p95 <= longest, f'invalid timer sample: {line}')
                        wake[guest] = dict(p50_us=median, p95_us=p95, max_us=longest)
                    else:
                        require(len(history) < len(phases) and match[2] == phases[len(history)],
                                f'bad cost sample order: {line}')
                        history.append(tuple(map(int, match.groups()[2:])))
            stage = len(samples[0])
            if stage in (1, 3) and all(len(rows) == stage for rows in samples):
                if pids is None:
                    pids = [int((work / 'qemu.pid').read_text())]
                windows[PHASES[stage - 1].split('-')[0]].append(host(pids))
            time.sleep(0.05)

    report = {'mode': 'assigned' if assigned else 'stock' if pair else 'nested', 'wake': wake}
    for guest, result in enumerate(wake):
        print(f'guest {guest}: 10 ms timer lateness: {result}')
    for phase, observed in windows.items():
        start = phases.index(phase + '-start')
        require(observed and observed[-1][0] - observed[0][0] >= 1, f'insufficient {phase} overlap')
        elapsed = observed[-1][0] - observed[0][0]
        cores = (observed[-1][1] - observed[0][1]) / TICKS / elapsed
        rss = sum(row[2] for row in observed) // len(observed)
        report[phase] = dict(overlap_s=round(elapsed, 3), qemu_cpu_cores=round(cores, 3),
                             qemu_mean_rss_kib=rss)
        print(f'{phase}: overlap={elapsed:.2f}s QEMU cores={cores:.2f} mean RSS={rss / 1024:.1f} MiB')
        if assigned:
            continue
        report[phase]['guests'] = []
        for guest, history in enumerate(samples):
            before, after = history[start:start + 2]
            cpu = []
            for i in (0, 2):
                busy, total = after[i] - before[i], after[i + 1] - before[i + 1]
                require(0 <= busy <= total and total > 0, f'invalid guest {guest} CPU tick delta')
                cpu.append(round(busy / total, 3))
            require(after[4] > 0, f'missing guest {guest} MemAvailable')
            report[phase]['guests'].append(dict(cpu_busy=cpu, available_kib=after[4]))
            print(f'  guest {guest}: busy fractions={cpu} available={after[4] / 1024:.1f} MiB')
    (work / 'cost.json').write_text(json.dumps(report, indent=2) + '\n')
    for guest, result in enumerate(wake):
        require(result['p50_us'] < 1000 and result['p95_us'] < 5000, f'guest {guest}: excessive timer lateness')
        if not assigned:
            idle, active = [report[name]['guests'][guest] for name in windows]
            require(all(a > i for i, a in zip(idle['cpu_busy'], active['cpu_busy'])),
                    f'guest {guest}: workload failed to occupy both vCPUs')
    if not pair and os.environ.get('HV_IDLE') != '0':
        require(report['idle']['qemu_cpu_cores'] < 1, 'a full host core or more was busy during guest idle')


if __name__ == '__main__':
    assigned = sys.argv[2] == 'edu'
    measure(Path(sys.argv[1]), None if assigned else time.monotonic() + int(sys.argv[2]), assigned=assigned)
