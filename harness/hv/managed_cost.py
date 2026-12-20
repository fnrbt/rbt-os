"""Sample the QEMU processes only while *both* Linux guests are in a phase."""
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


def host(pids):
    ticks = rss = 0
    for pid in pids:
        # /proc/PID/stat fields 14, 15 and 24; comm can contain spaces.
        fields = Path(f'/proc/{pid}/stat').read_text().rsplit(')', 1)[1].split()
        ticks += int(fields[11]) + int(fields[12])
        rss += int(fields[21]) * PAGE_KIB
    return time.monotonic(), ticks, rss


def measure(work, deadline, pair=None):
    logs = [vm.log for vm in pair] if pair else [work / 'serial.log']
    pids = [vm.proc.pid for vm in pair] if pair else None
    samples = [[], []]
    windows = {'idle': [], 'active': []}
    partial = [''] * len(logs)
    with ExitStack() as stack:
        files = [stack.enter_context(path.open(errors='replace')) for path in logs]
        while min(map(len, samples)) < len(PHASES):
            require(time.monotonic() < deadline, 'timed out waiting for managed cost phases')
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
                    match = re.search(SAMPLE, line)
                    if not match:
                        continue
                    guest = int(match[1])
                    require(guest in (0, 1) and (guest == index if pair else line.startswith(f'[G{guest}] ')),
                            f'wrong cost sample identity: {line}')
                    history = samples[guest]
                    require(len(history) < 4 and match[2] == PHASES[len(history)], f'bad cost sample order: {line}')
                    history.append(tuple(map(int, match.groups()[2:])))
            stage = len(samples[0])
            if stage == len(samples[1]) and stage in (1, 3):
                if pids is None:
                    pids = [int((work / 'qemu.pid').read_text())]
                windows[PHASES[stage - 1].split('-')[0]].append(host(pids))
            time.sleep(0.05)

    report = {'mode': 'stock' if pair else 'nested'}
    for phase, start in [('idle', 0), ('active', 2)]:
        observed = windows[phase]
        require(observed and observed[-1][0] - observed[0][0] >= 1, f'insufficient {phase} overlap')
        elapsed = observed[-1][0] - observed[0][0]
        cores = (observed[-1][1] - observed[0][1]) / TICKS / elapsed
        rss = sum(row[2] for row in observed) // len(observed)
        report[phase] = dict(overlap_s=round(elapsed, 3), qemu_cpu_cores=round(cores, 3),
                             qemu_mean_rss_kib=rss, guests=[])
        print(f'{phase}: overlap={elapsed:.2f}s QEMU cores={cores:.2f} mean RSS={rss / 1024:.1f} MiB')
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
    for guest in (0, 1):
        idle, active = [report[name]['guests'][guest] for name in windows]
        require(all(a > i for i, a in zip(idle['cpu_busy'], active['cpu_busy'])),
                f'guest {guest}: workload failed to occupy both vCPUs')
    (work / 'cost.json').write_text(json.dumps(report, indent=2) + '\n')


if __name__ == '__main__':
    measure(Path(sys.argv[1]), time.monotonic() + int(sys.argv[2]))
