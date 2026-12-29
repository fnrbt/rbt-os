#!/usr/bin/env python3
"""Run a locally owned Crysis (2007) install in one isolated NT game guest.

The host never executes the game or its .bat files; it reads the install, builds
an isolated image with the needed private DLLs, and boots it. Nothing is
downloaded and copy protection is left alone.
"""
import argparse
from collections import Counter
import json
import math
import os
from pathlib import Path
import re
import signal
import struct
import subprocess
import sys
import wave

ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = ROOT / 'scripts'
BENCHMARK_LOG = 'Game/Levels/island/benchmark_gpu.log'
ARGUMENTS = {'menu': '-dx9', 'gameplay': '-dx9',
             'benchmark': '-dx9 -DEVMODE +map island +exec benchmark_gpu'}
RUNS = [0, 1, 2, 3]
# Parts of the static report that result.json also has at its top level.
SUMMARY_KEYS = ('private_dlls', 'expected_from_system', 'absent_likely_runtime_dlls')
# Settings this script owns, and ones that would alter its child interpreters.
OWNED_ENV = re.compile(r'(RBT_NT_|CRYSIS_|NT_).*|WORKDIR|OS_EFI|ENGINE_PAGES|TIMEOUT|'
                       r'PYTHONPATH|PYTHONHOME|BASH_ENV|ENV')
FINISHED = re.compile(rb'!TimeDemo Run ([0-9]+) Finished\.')
SCORE = re.compile(rb'[ \t]*Play Time: ([^\s,]+)s, Average FPS: ([^\s,]+)[ \t]*')
NUMBER = re.compile(rb'[0-9]+(?:\.[0-9]+)?')
# Each [NT-METRIC] snapshot is one line of each kind, in this order, with the same header.
METRIC_HEADER = ('pid', 'id', 'root', 'end', 'presents')
METRICS = {'app': ('nt', 'gui', 'submit', 'readback', 'bell', 'park', 'other'),
           'gpu': ('queued', 'waits', 'wait_us'),
           'exec': ('probe', 'reload', 'control', 'render', 'tcp', 'resource', 'other')}
METRIC_LINES = {kind: re.compile((
    rf'\[NT-METRIC\] {kind} ' + ' '.join(f'{name}=(0|[1-9][0-9]{{0,19}})' for name in (*METRIC_HEADER, *names))
    + r'\r?\n').encode()) for kind, names in METRICS.items()}

LIMITATIONS = f"""\
requirements:
  * An owned, installed copy of the game. For benchmark mode its stock
    benchmark_gpu timedemo must be unmodified: runs 0 to 3 must all finish
    within --timeout.
  * A first-party d3d9.dll outside the install, granted with --dll. Every other
    needed DLL that is neither a stock client image nor supplied by the desktop
    (such as VC or D3DX runtimes) also needs a --dll grant, even one in Bin64.
  * Microsoft.VC80.CRT.manifest for version 8.0.50727.762 (amd64), granted with
    --manifest, beside --dll grants of the CRT files that the game imports.
  * An NT_CACHE whose split client DLLs (engine-amd64/client-amd64) are already
    built. The static check needs them before this script builds anything.
  * A GPU worker prebuilt with: bash user/gpu-worker/build.sh OUTPUT
  * A prebuilt OS_EFI, and Pillow for the system python3 (guest driver).

display:
  The guest uses the software GPU by default. Set GL=1 in the environment for a
  VirGL display; GL_DISPLAY=egl-headless,rendernode=/dev/dri/renderDN selects the
  render node, and QEMU_BIN a QEMU with VirGL support.

limitations:
  * Only an isolated image is built. If that is rejected the run fails; there is
    no trusted fallback.
  * Benchmark mode always builds a fresh disk, and the install must not contain
    {BENCHMARK_LOG}.
  * Menu and gameplay runs end once the mode's reference stage matched. A
    benchmark keeps running after its match until the timedemo has finished; the
    guest driver records the timestamps.
  * Without --reference a run only collects evidence and is reported as failed.
    See scripts/crysis_guest.py for the --input and --reference formats.
  * An existing --disk is used as is and modified by the guest. It is not checked
    against INSTALL_ROOT.

sound:
  Every run that gets as far as collecting results reports an audio check: PCM
  that the launched Crysis.exe submitted and the guest mixer consumed must be in
  the captured WAV, bit for bit. That relies on unity gain, no resampling and no
  second source on the way there. It only affects the exit status with
  --require-audio; use that for any recording claimed to have sound. Menu and
  gameplay runs then also wait for game audio, up to the time limit, and no
  --input event is sent once the mode's reference stage matched.
  To offer the game this repository's x64 sound DLLs, build and grant both:
    bash user/win/wave/build.sh /ABS/wave       --dll /ABS/wave/winmm.dll
    bash user/win/dsound/build.sh /ABS/dsound   --dll /ABS/dsound/dsound.dll
  dsound.dll plays through winmm.dll. Granting them does not show that the game
  uses them; only the audio check does.

common controls:
  By default an embedded manifest that requests Microsoft.Windows.Common-Controls
  blocks the launch. --common-controls builds the image with the desktop's own
  comctl32.dll as side-by-side versions 5.82 and 6.0, and accepts requests for
  exactly 5.82.0.0 or 6.0.0.0 (amd64, language-neutral), one version per image.
  The DLL and both manifests in NT_CACHE must be the pinned ones, or the static
  check fails. This grants no private DLL, and no environment variable selects it.

diagnostics:
  CRYSIS_NT_METRICS=1 in the environment (default off) makes the guest print
  cumulative [NT-METRIC] counters. result.json then has "nt_metrics": trap and
  GPU counts of the one app on the game's admitted root, in total and per
  successful present, and engine-wide exec counts, in total and per present of the
  whole engine, that are not attributed to the game. "partial" means that counts
  may be missing. It never affects the checks.

static check:
  Every run first checks the selected images and grants statically, and stops
  before the image build if anything is unresolved. --preflight does only that:
  no build, disk, VM or work directory. It exits with 0 if nothing was found, 1
  if the launch is blocked and 2 for invalid input. Passing does not show that
  the game starts; the report lists what stays unverified.

results: WORK/result.json, WORK/build.log, WORK/media.log, WORK/vm.log, WORK/vm/
exit status: 0 passed, 1 failed, 2 invalid arguments, install or work directory
"""


def parse_timedemo(data):
    """Return the four runs of a benchmark log, or raise ValueError."""
    if not data.endswith(b'\n'):
        raise ValueError('timedemo log is empty or truncated')
    lines = [line.removesuffix(b'\r') for line in data.split(b'\n')[:-1]]
    runs, scores = [], set()
    for i, line in enumerate(lines):
        if not (header := FINISHED.fullmatch(line)):
            if b'TimeDemo Run' in line and b'Finished' in line:
                raise ValueError(f'malformed timedemo line {i + 1}: {line!r}')
            if b'Play Time:' in line and i not in scores:
                raise ValueError(f'timedemo score without a finished run on line {i + 1}')
            continue
        run = int(header[1])
        score = SCORE.fullmatch(lines[i + 1]) if i + 1 < len(lines) else None
        if not score:
            raise ValueError(f'timedemo run {run} has no complete score line')
        values = [float(text) if NUMBER.fullmatch(text) else math.nan for text in score.groups()]
        if not all(math.isfinite(value) and value > 0 for value in values):
            raise ValueError(f'timedemo run {run} has an invalid score: {lines[i + 1]!r}')
        scores.add(i + 1)
        runs.append({'run': run, 'play_time_seconds': values[0], 'average_fps': values[1]})
    if [run['run'] for run in runs] != RUNS:
        raise ValueError(f'expected timedemo runs {RUNS}, found {[run["run"] for run in runs]}')
    return runs


def inspect_audio(path):
    """Describe a 48 kHz 16-bit stereo PCM capture, or raise ValueError."""
    try:
        with wave.open(str(path), 'rb') as source:
            layout = source.getframerate(), source.getsampwidth(), source.getnchannels()
            if layout != (48000, 2, 2):
                raise ValueError(f'expected 48000 Hz 16-bit stereo, got {layout}')
            frames, size, first = source.getnframes(), 0, None
            while chunk := source.readframes(1 << 16):
                if first is None and (rest := chunk.lstrip(b'\0')):
                    first = (size + len(chunk) - len(rest)) // 4
                size += len(chunk)
    except (EOFError, wave.Error) as error:
        raise ValueError(f'invalid WAV: {error or "truncated header"}') from error
    if not frames or size != frames * 4:
        raise ValueError(f'empty, unfinalized or truncated WAV: {size} bytes for {frames} frames')
    return {'duration_seconds': frames / 48000, 'nonzero': first is not None,
            'first_nonzero_seconds': None if first is None else first / 48000}


def valid_excerpt(pcm):
    """Whether wave_excerpt() in harness/nt-host/engine/wave.c could have chosen these bytes."""
    if len(pcm) != 128:
        return False
    samples = struct.unpack('<64h', pcm)
    frames = list(zip(samples[::2], samples[1::2]))
    changes = sum(old != new for old, new in zip(frames, frames[1:]))
    return changes >= 2 and max(samples) < 0x7f00 and max(map(abs, samples)) >= 256


def find_pcm(path, excerpts):
    """Return (index, frame) of the first excerpt found in a valid capture, or None."""
    overlap = max(map(len, excerpts)) - 4
    with wave.open(str(path), 'rb') as source:
        data, base = b'', 0
        while chunk := source.readframes(1 << 16):
            data += chunk
            for index, pcm in enumerate(excerpts):
                at = data.find(pcm)
                while at >= 0 and at % 4:  # Not on a frame boundary.
                    at = data.find(pcm, at + 1)
                if at >= 0:
                    return index, (base + at) // 4
            keep = data[-overlap:]
            base += len(data) - len(keep)
            data = keep
    return None


def audio_status(vm):
    """Pass only if the capture holds completed PCM attributed to the launched game."""
    path = vm / 'movie.wav'
    status = {'status': 'failed', 'error': None}
    try:
        status.update(inspect_audio(path))
        progress = json.loads((vm / 'progress.json').read_text())
        pid = progress['process'].get('pid')
        game = [entry for entry in progress['audio']['game'] if pid is not None and entry['pid'] == pid]
        status['completed_excerpts'] = len(game)
        if not game:
            raise ValueError('no completed, non-silent PCM from the launched Crysis.exe')
        excerpts = [bytes.fromhex(entry['pcm']) for entry in game]
        if not all(map(valid_excerpt, excerpts)):
            raise ValueError('invalid PCM excerpt in the guest report')
        found = find_pcm(path, excerpts)
        if found is None:
            raise ValueError('the capture does not contain the PCM that Crysis.exe played')
        index, frame = found
        status.update(status='passed', match={
            **{name: game[index][name] for name in ('claim', 'pid', 'seq')}, 'wav_seconds': frame / 48000})
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        status['error'] = f'{type(error).__name__}: {error}'
    return status


def metric_record(line):
    """Return (kind, header, counts) of one complete, valid [NT-METRIC] line, or None.

    An app has a root token exactly once it has presented. The exec line names the
    app's root but counts the presents of the whole engine, so there a zero root may
    come with presents.
    """
    for kind, names in METRICS.items():
        if match := METRIC_LINES[kind].fullmatch(line):
            values = list(map(int, match.groups()))
            header = dict(zip(METRIC_HEADER, values))
            rooted, presented = header['root'] > 0, header['presents'] > 0
            if (max(values) < 1 << 63 and header['pid'] and header['id'] and header['end'] <= 1
                    and (rooted == presented or kind == 'exec' and presented)):
                return kind, header, dict(zip(names, values[len(METRIC_HEADER):]))
    return None


def same_snapshot(snapshot, kind, header):
    """Whether this gpu or exec header continues the snapshot that its app line began."""
    if any(snapshot[name] != header[name] for name in METRIC_HEADER if name != 'presents'):
        return False
    if kind == 'exec':  # Engine-wide presents include the app's own.
        return header['presents'] >= snapshot['presents']
    return header['presents'] == snapshot['presents']


def metric_conflict(old, new, engine):
    """Say why a snapshot cannot follow its app's last one and its engine's last exec counts."""
    def decreased(before, after):
        return any(after[name] < before[name] for name in before)

    if old:
        if old['end']:
            return 'after_end'
        if old['root'] not in (0, new['root']):
            return 'root_changed'
        if new['presents'] < old['presents'] or decreased(old['app'], new['app']) or decreased(old['gpu'], new['gpu']):
            return 'decreasing'
    return 'decreasing' if engine and decreased(engine, new['exec']) else None


def engine_summary(pid, presents, **counts):
    """Report one engine's exec traps, in total and per present of the whole engine."""
    total = sum(counts.values())
    return {'pid': pid, 'presents': presents, 'total': total, 'counts': counts, 'per_present': {
        'total': total / presents, 'counts': {name: count / presents for name, count in counts.items()},
    } if presents else None}


def nt_metrics(lines, root):
    """Summarize [NT-METRIC] serial lines (bytes) for the app presenting on the admitted root.

    Counters are cumulative, so only the last coherent snapshot of each (pid, id) is
    kept. Invalid telemetry is counted in "issues" and never raises. An app that never
    presented has root 0: it is listed in "apps" but is never the game. Neither is an
    identity seen again after its end, as its lines may describe two apps.
    """
    root = root if type(root) is int and root > 0 else None
    issues, pending, samples, engines, owners = Counter(), {}, {}, {}, set()
    order, ended, reused = list(METRICS), {}, set()  # ended: key -> last line of its final snapshot
    for line in lines:
        if b'[NT-METRIC]' not in line:
            continue
        record = metric_record(line)
        if record is None:  # It may have belonged to any unfinished snapshot.
            issues['malformed'] += 1
            issues['incomplete'] += len(pending)
            pending.clear()
            continue
        kind, header, counts = record
        key = header['pid'], header['id']
        if header['root'] == root:
            owners.add(key)  # Even an incomplete snapshot shows a second app on the root.
        position = order.index(kind)
        if key in ended and (not header['end'] or position <= ended[key]):
            reused.add(key)  # Not a later line of the final snapshot.
        if header['end']:
            ended[key] = position
        snapshot = pending.pop(key, None)
        if kind == 'app':
            issues['incomplete'] += snapshot is not None
            pending[key] = {**header, kind: counts}
            continue
        if (snapshot is None or not same_snapshot(snapshot, kind, header)
                or ('gpu' in snapshot) != (kind == 'exec')):
            issues['incomplete'] += 1
            continue
        if kind == 'gpu':
            pending[key] = {**snapshot, kind: counts}
            continue
        snapshot[kind] = {'presents': header['presents'], **counts}  # The engine's presents, not the app's.
        old = samples.get(key)
        if conflict := metric_conflict(old, snapshot, engines.get(header['pid'])):
            issues[conflict] += 1
            continue
        engines[header['pid']] = snapshot.pop('exec')
        samples[key] = {**snapshot, 'samples': old['samples'] + 1 if old else 1}
    issues['incomplete'] += len(pending)
    issues = dict(+issues)  # Drops the zero counts.

    matches = [samples[key] for key in owners if key in samples and samples[key]['root'] == root]
    game = None
    if not samples:
        status = 'no_metrics'
    elif root is None:
        status = 'no_root'
    elif len(owners) > 1:
        status = 'ambiguous_root'
    elif owners & reused:
        status = 'reused_identity'
    elif not matches:
        status = 'no_match'
    else:
        status, sample = 'attributed', matches[0]
        totals = {'trap_total': sum(sample['app'].values()), 'traps': sample['app'], 'gpu': sample['gpu']}
        presents = sample['presents']  # Positive, as the root is.
        game = {**{name: sample[name] for name in (*METRIC_HEADER, 'samples')}, **totals, 'per_present': {
            'trap_total': totals['trap_total'] / presents,
            **{part: {name: count / presents for name, count in totals[part].items()} for part in ('traps', 'gpu')},
        }}
    unfinished = any(not sample['end'] for sample in ([game] if game else samples.values()))
    return {'status': status, 'partial': bool(issues) or unfinished, 'issues': issues, 'root': root,
            'game': game, 'apps': list(samples.values()),
            'engine_exec': {'note': 'engine-wide totals by engine pid, not attributed to the game',
                            'engines': [engine_summary(pid, **record) for pid, record in engines.items()]}}


def reported_metrics(vm):
    """Return the guest driver's nt_metrics; diagnostic only, so never raise for a bad report."""
    try:
        return json.loads((vm / 'progress.json').read_text())['nt_metrics']
    except (OSError, ValueError, KeyError, TypeError) as error:
        return {'status': 'unavailable', 'error': f'{type(error).__name__}: {error}'}


def engine_cache(cache):
    """Return the engine tree that build.sh would use when run from ROOT."""
    return ROOT / (os.environ.get('RBT_ENGINE_CACHE') or cache / 'engine-amd64')


def static_preflight(args, ci, install, bin64, exe):
    """Return the static gate's report for exactly what a launch would grant."""
    engine = engine_cache(args.cache)
    system, room, limit = ci.launch_profile(args.cache, engine)
    report = ci.launch_gate(install, bin64, exe, args.dll, args.manifest, system, room,
                            (args.cache / 'out', engine.resolve()),
                            common_controls=(args.cache, engine) if args.common_controls else None)
    report['boot_volume_files']['media_file_max'] = limit
    return report


def blocked_summary(report):
    lines = [f'{finding["kind"]}: ' + ', '.join(
        str(value) for name, value in finding.items() if name not in ('kind', 'required_by') and value is not None)
        for finding in report['findings']]
    return f'{len(lines)} static findings: ' + '; '.join(lines)


def run(command, log, **settings):
    """Run one of our tools in its own process group and return its exit status."""
    env = {name: value for name, value in os.environ.items() if not OWNED_ENV.fullmatch(name)}
    print(f'crysis: running {Path(command[1]).name} (log: {log})', flush=True)
    with open(log, 'xb') as output:
        process = subprocess.Popen(command, cwd=ROOT, env=env | settings, stdin=subprocess.DEVNULL,
                                   stdout=output, stderr=subprocess.STDOUT, start_new_session=True)
        try:
            code = process.wait()
        except BaseException:
            # The guest driver needs time to stop QEMU and write its report.
            os.killpg(process.pid, signal.SIGTERM)
            try:
                process.wait(timeout=30)
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
                process.wait()
            raise
    if code < 0:  # Killed by a signal, so it may have left children behind.
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    return code


def visual_status(vm, mode, code):
    path = vm / 'progress.json'
    status = {'status': 'failed', 'driver_exit': code, 'progress': str(path), 'error': None}
    try:
        progress = json.loads(path.read_text())
        matched = [match['stage'] for match in progress['visual_matches']]
        status.update(matched_stages=matched, process=progress['process'], error=progress['error'])
        if code == 0 and progress['status'] == 'passed' and progress['mode'] == mode and mode in matched:
            status['status'] = 'passed'
    except (OSError, ValueError, KeyError, TypeError) as error:
        status['error'] = f'no usable guest report: {error!r}'
    return status


def benchmark_reader(ci, install):
    """Check the source has no log to mistake for a new one; return read_profile."""
    path = install
    for part in BENCHMARK_LOG.split('/'):
        path = ci._child(path, part) if path.is_dir() else None
        if path is None:
            break
    else:
        raise ValueError(f'benchmark needs an install without an existing log: {path}')
    try:
        from nt_game_media import read_profile
    except ImportError as error:
        raise RuntimeError(f'benchmark prerequisite missing in scripts/nt_game_media.py: {error}') from error
    return read_profile


def execute(args, ci, install, bin64, exe, work, result, save):
    def stage(name):
        result['stage'] = name
        save()

    ci.validate_exe(exe)
    for name in ('efi', 'gpu_worker', 'input', 'reference', 'disk'):
        path = getattr(args, name)
        if path and not (path.is_file() and path.stat().st_size):
            raise ValueError(f'--{name.replace("_", "-")} is not a nonempty file: {path}')
    result['gpu_worker'] = str(args.gpu_worker)
    benchmark = args.mode == 'benchmark'
    read_profile = benchmark_reader(ci, install) if benchmark else None
    preflight = result['preflight'] = static_preflight(args, ci, install, bin64, exe)
    result.update({name: preflight[name] for name in SUMMARY_KEYS})
    if preflight['status'] != 'passed':
        raise RuntimeError(blocked_summary(preflight))

    stage('build')
    image = work / 'image'
    data = {'RBT_NT_DATA': preflight['manifest']} if preflight['manifest'] else {}
    if args.common_controls:
        data['RBT_NT_SXS_COMMON_CONTROLS'] = '1'
    code = run(['bash', str(ROOT / 'harness/nt-host/engine/build.sh'), str(args.cache), str(image), '--desktop'],
               work / 'build.log', PYTHONPATH=str(args.cache / 'pefile.whl'),
               RBT_ENGINE_CACHE=str(engine_cache(args.cache)), RBT_NT_SPLIT='1', RBT_NT_APP=str(exe),
               RBT_NT_DLLS=':'.join(preflight['private_dlls']), RBT_NT_CWD='G:\\Bin64',
               RBT_NT_ARGS=ARGUMENTS[args.mode], **data)
    pages = image / 'engine.pages'
    if code or not pages.is_file() or not pages.stat().st_size:
        raise RuntimeError(f'isolated image prerequisite not met (build exit {code}, see {work}/build.log); '
                           'there is no trusted fallback')

    disk = args.disk
    if disk is None:
        stage('media')
        disk = work / 'game.raw'
        options = ['--benchmark-log'] if benchmark else []
        code = run([sys.executable, str(SCRIPTS / 'nt_game_media.py'), *options, str(install), str(disk)],
                   work / 'media.log')
        if code or not disk.is_file():
            raise RuntimeError(f'game disk build failed (exit {code}, see {work}/media.log)')
    if benchmark:
        try:
            stale = read_profile(disk, BENCHMARK_LOG)
        except FileNotFoundError:
            stale = b''
        if stale:
            raise RuntimeError('the new game disk already holds a benchmark log')

    stage('vm')
    vm = work / 'vm'
    metrics = os.environ.get('CRYSIS_NT_METRICS') == '1'
    settings = {'WORKDIR': vm, 'OS_EFI': args.efi, 'ENGINE_PAGES': pages, 'CRYSIS_DISK': disk,
                'WIN_GPU_WORKER': args.gpu_worker,
                'CRYSIS_MODE': args.mode, 'CRYSIS_REFERENCE': args.reference,
                'CRYSIS_INPUT': args.input, 'TIMEOUT': args.timeout,
                'CRYSIS_REQUIRE_AUDIO': int(args.require_audio),
                'CRYSIS_NT_METRICS': 1 if metrics else None}
    code = run(['bash', str(SCRIPTS / 'crysis_vm.sh')], work / 'vm.log',
               **{name: str(value) for name, value in settings.items() if value is not None})

    stage('collect')
    if metrics:
        result['nt_metrics'] = reported_metrics(vm)
    result['visual'] = visual_status(vm, args.mode, code)
    if benchmark:
        timedemo = result['timedemo'] = {'status': 'failed', 'error': None}
        try:
            data = read_profile(disk, BENCHMARK_LOG)
            (work / 'benchmark_gpu.log').write_bytes(data)
            timedemo.update(runs=parse_timedemo(data), status='passed')
        except (OSError, ValueError) as error:
            timedemo['error'] = f'{type(error).__name__}: {error}'
    result['audio'] = {'required': args.require_audio, **audio_status(vm)}

    checks = ('visual', 'timedemo', 'audio') if args.require_audio else ('visual', 'timedemo')
    failed = [name for name in checks if name in result and result[name]['status'] != 'passed']
    if failed:
        raise RuntimeError('; '.join(f'{name} check failed: {result[name]["error"]}' for name in failed))


def positive(text):
    value = int(text)
    if value <= 0:
        raise ValueError
    return value


def absolute(text):
    return Path(os.path.abspath(text))


def parse_args(argv):
    parser = argparse.ArgumentParser(description=__doc__, epilog=LIMITATIONS,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('install', type=absolute, metavar='INSTALL_ROOT',
                        help='directory holding Bin64/Crysis.exe')
    parser.add_argument('--cache', type=absolute, required=True, metavar='NT_CACHE',
                        help='prepared NT cache, including pefile.whl')
    parser.add_argument('--preflight', action='store_true',
                        help='only check the grants statically and print a JSON report; launch options are '
                             'not needed and ignored')
    parser.add_argument('--efi', type=absolute, metavar='OS_EFI', help='prebuilt OS EFI image')
    parser.add_argument('--gpu-worker', type=absolute, default=os.environ.get('WIN_GPU_WORKER') or None,
                        metavar='FILE',
                        help='prebuilt user/gpu-worker/build.sh output (default: $WIN_GPU_WORKER)')
    parser.add_argument('--work', type=absolute, metavar='FRESH',
                        help='directory to create, outside the install')
    parser.add_argument('--mode', choices=ARGUMENTS)
    parser.add_argument('--dll', type=Path, action='append', default=[], metavar='/ABS/NAME.dll',
                        help='grant another private DLL; repeatable, d3d9.dll is required')
    parser.add_argument('--manifest', type=Path, metavar='/ABS/Microsoft.VC80.CRT.manifest',
                        help='grant the private VC80 CRT manifest, read-only; the static check always '
                             'requires it')
    parser.add_argument('--common-controls', action='store_true',
                        help='opt in to the side-by-side common controls 5.82 and 6.0 of the split desktop '
                             '(default: off; see below)')
    parser.add_argument('--input', type=absolute, metavar='FILE', help='timed guest input (JSON)')
    parser.add_argument('--reference', type=absolute, metavar='FILE', help='visual reference crops (JSON)')
    parser.add_argument('--require-audio', action='store_true',
                        help='fail unless the capture holds sound played by the game')
    parser.add_argument('--timeout', type=positive, metavar='SECONDS',
                        help='guest time limit (default: 600, benchmark 3600)')
    parser.add_argument('--disk', type=absolute, metavar='FILE',
                        help='reuse a game disk; not allowed for benchmark')
    args = parser.parse_args(argv)
    missing = [f'--{name.replace("_", "-")}' for name in ('efi', 'gpu_worker', 'work', 'mode')
               if getattr(args, name) is None]
    if missing and not args.preflight:
        parser.error(f'the following arguments are required: {", ".join(missing)}')
    if args.disk and args.mode == 'benchmark':
        parser.error('--disk cannot be used with --mode benchmark')
    args.timeout = args.timeout or (3600 if args.mode == 'benchmark' else 600)
    return args


def main(argv=None):
    args = parse_args(argv)
    try:
        args.cache = args.cache.resolve(strict=True)
        wheel = args.cache / 'pefile.whl'
        if not wheel.exists():
            raise ValueError(f'missing {wheel}')
        sys.path.insert(0, str(wheel))
        import crysis_inventory as ci

        install, bin64, exe = ci.locate(args.install)
        if args.preflight:
            report = static_preflight(args, ci, install, bin64, exe)
            print(json.dumps(report, indent=2))
            return 0 if report['status'] == 'passed' else 1
        work = args.work.parent.resolve(strict=True) / args.work.name
        if work.is_relative_to(install):
            raise ValueError(f'work directory must be outside the install: {work}')
        work.mkdir(mode=0o700)
    except (ImportError, OSError, ValueError) as error:
        print(f'crysis: {error}', file=sys.stderr)
        return 2

    result = {'status': 'running', 'stage': 'prepare', 'error': None, 'mode': args.mode,
              'install_root': str(install), 'exe': str(exe)}
    path = work / 'result.json'

    def save():
        path.write_text(json.dumps(result, indent=2) + '\n')

    try:
        execute(args, ci, install, bin64, exe, work, result, save)
        result['status'] = 'passed'
    except Exception as error:
        result.update(status='failed', error=f'{type(error).__name__}: {error}')
    except BaseException as error:
        result.update(status='failed', error=f'interrupted: {type(error).__name__}')
        raise
    finally:
        save()
    for demo in result.get('timedemo', {}).get('runs', ()):
        print(f'crysis: timedemo run {demo["run"]}: {demo["average_fps"]} FPS over {demo["play_time_seconds"]} s')
    if audio := result.get('audio'):
        need = 'required' if audio['required'] else 'not required'
        print(f'crysis: audio check {audio["status"]} ({need})' + (f': {audio["error"]}' if audio['error'] else ''))
    if result['error']:
        print(f'crysis: failed during {result["stage"]}: {result["error"]}', file=sys.stderr)
    print(f'crysis: {args.mode} {result["status"]} ({path})')
    return 0 if result['status'] == 'passed' else 1


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    sys.exit(main())
