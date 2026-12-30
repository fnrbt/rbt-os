"""Test check_waydroid_calculator.py on two real recordings.

python3 -IB scripts/test_waydroid_calculator.py FIRST_DIR SECOND_DIR

The recordings must pass. Then each mutation of the first one, in memory or in a
temporary copy, must be rejected for its own reason. The recordings are only read.
"""
from pathlib import Path
import re
import shutil
import sys
import tempfile

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from check_waydroid_calculator import (
    SCREEN, check, check_virgl_guest, compare, load, read_screen, require_virgl_draw,
    require_virgl_renderer, verify)
from run_waydroid import CAPTURES, DISPLAY, OUTER, foreground

HARDWARE_RENDERER = 'GLES: Mesa, virgl (RBT Render/1), OpenGL ES 3.2 Mesa 25.2.8'


def rejects(name, reason, judge, *args):
    """Require judge to fail with a message that has the pattern reason."""
    try:
        judge(*args)
    except (OSError, RuntimeError) as error:
        if not re.search(reason, str(error)):
            raise RuntimeError(f'{name}: rejected for another reason: {error}') from error
    else:
        raise RuntimeError(f'{name}: accepted')
    print(f'rejected: {name}')


def line_of(log, pattern):
    """The first complete line that has pattern, with its newline."""
    if not (line := re.search(rf'^.*{pattern}.*\n', log, re.M)):
        raise RuntimeError(f'the recording has no line with {pattern}')
    return line[0]


def test_log(good):
    system = line_of(good.log, 'RBT-ANDROID system ')
    renderer = line_of(good.log, 'RBT-ANDROID renderer ')
    resumed = line_of(good.log, 'RBT-ANDROID resumed ')
    guest = line_of(good.log, r'^\[HV\] guest start, RAM ')
    ready = line_of(good.log, r'^\[WAYLAND-WIN\] ready ')
    frame = line_of(good.log, r'^\[WAYLAND-WIN\] frame ')
    stopping = line_of(good.log, r'^\[HOME\] stopping ')
    teardown = line_of(good.log, r'^\[HV\] teardown: free pages')
    closed = line_of(good.log, r'^\[WAYLAND-WIN\] closed')
    retired = line_of(good.log, r'^\[HOME\] retired ')
    slot = resumed[:5]
    other = '[G2] ' if slot != '[G2] ' else '[G3] '
    claim = renderer[renderer.index('GLES: '):-1]

    for name, reason, old, new in (
            ('wrong UID', 'unexpected Android app', resumed, re.sub(r' uid=\d+', ' uid=1000', resumed)),
            ('PID 1', 'unexpected Android app', resumed, re.sub(r' pid=\d+', ' pid=1', resumed)),
            ('wrong component', 'unexpected Android app',
             resumed, re.sub(r'activity=\S+', 'activity=com.android.settings/.Settings', resumed)),
            ('another guest slot', 'one guest slot', resumed, other + resumed[5:]),
            ('no guest slot', 'one guest slot', resumed, resumed[5:]),
            ('no renderer', 'RBT-ANDROID renderer ", saw 0', renderer, ''),
            ('two renderers', 'RBT-ANDROID renderer ", saw 2', renderer, renderer * 2),
            ('conflicting renderers', 'RBT-ANDROID renderer ", saw 2',
             renderer, renderer + renderer.replace(claim, HARDWARE_RENDERER)),
            ('hardware renderer', 'ANGLE on SwiftShader', renderer, renderer.replace(claim, HARDWARE_RENDERER)),
            ('mixed renderer', 'ANGLE on SwiftShader', renderer, renderer.replace(claim, claim + ' virgl')),
            ('hardware graphics profile', 'not in the log: .*system',
             system, system.replace('egl=angle', 'egl=mesa')),
            ('GPU claimed by the host', 'claims a GPU', renderer, renderer + '[HV-VIRGL] negotiated\n'),
            ('GPU claimed by the guest', 'claims a GPU',
             renderer, f'{slot}rbt-android: virtio-gpu render node ready\n{renderer}'),
            ('window never ready', r'\[WAYLAND-WIN\] ready ", saw 0', ready, ''),
            ('frame before the guest start', 'frame before the window was ready', guest, frame + guest),
            ('teardown before the stop', r'ended before it was revoked: \[HV\] teardown: high chunks',
             stopping, '[HV] teardown: high chunks\n' + stopping),
            ('no retirement', r'\[HOME\] retired ", saw 0', retired, ''),
            ('retirement claimed by the guest', 'not in the log: .*retired', retired, slot + retired),
            ('two teardowns', r'\[HV\] teardown: free pages", saw 2', teardown, teardown * 2),
            ('frame after the window closed', 'activity after the retirement', closed, closed + frame),
            ('frame after the retirement', 'activity after the retirement', retired, retired + frame)):
        if good.log.count(old) != 1:
            raise RuntimeError(f'{name}: the line to change is not unique: {old}')
        rejects(name, reason, verify, good._replace(log=good.log.replace(old, new)))

    for name in ('wayland bridge published', 'VMM proc pid=', 'virtio-blk: scoped disk'):
        line = line_of(good.log, rf'^\[HV\] {name}')
        late = good.log.replace(line, '').replace(guest, guest + line)
        rejects(f'{name} after the guest start', rf'out of order: \[HV\] {name}', verify, good._replace(log=late))

    renumbered = good._replace(log=good.log.replace(resumed, re.sub(r' pid=\d+', ' pid=4242', resumed)))
    rejects('same boot with another PID', 'same cold boot', compare, (good, renumbered))


def test_virgl_denials(good):
    """A real software session and isolated invalid claims, never a stand-in GPU run."""
    reason = 'expected a Mesa VirGL renderer'
    rejects('actual SwiftShader session as VirGL', reason, check_virgl_guest, good.log)
    renderer = line_of(good.log, 'RBT-ANDROID renderer ')
    rejects('no SurfaceFlinger identity for VirGL', 'RBT-ANDROID renderer ", saw 0',
            check_virgl_guest, good.log.replace(renderer, ''))
    rejects('conflicting SurfaceFlinger identities for VirGL', 'RBT-ANDROID renderer ", saw 2',
            check_virgl_guest, good.log.replace(renderer, renderer + renderer.split('GLES:')[0] + HARDWARE_RENDERER + '\n'))
    for driver in ('SwiftShader', 'ANGLE', 'llvmpipe', 'SoftPipe', 'swrast', 'lavapipe', 'software', 'zink'):
        rejects(f'VirGL backed by {driver}', reason, require_virgl_renderer,
                HARDWARE_RENDERER.replace('RBT Render/1', driver))
    for name, renderer in (
            ('missing renderer', ''),
            ('truncated driver identity', HARDWARE_RENDERER.split(', OpenGL')[0]),
            ('virgl outside renderer field', HARDWARE_RENDERER.replace('Mesa, virgl', 'virgl, other')),
            ('extra renderer field', HARDWARE_RENDERER.replace('), OpenGL', '), unknown (host), OpenGL')),
            ('host name alone', HARDWARE_RENDERER.replace('virgl ', ''))):
        rejects(name, reason, require_virgl_renderer, renderer)

    resumed = line_of(good.log, 'RBT-ANDROID resumed ')
    pid = re.search(r' pid=(\d+)', resumed)[1]
    package = re.search(r' package=(\S+)', resumed)[1]
    for name, draw in (
            ('unrelated PID', f'package={package} pid={int(pid) + 1} node=renderD128 pipeline=SkiaGL frames=1'),
            ('wrong package', f'package=android pid={pid} node=renderD128 pipeline=SkiaGL frames=1'),
            ('wrong node', f'package={package} pid={pid} node=renderD129 pipeline=SkiaGL frames=1'),
            ('wrong pipeline', f'package={package} pid={pid} node=renderD128 pipeline=Vulkan frames=1'),
            ('no rendered frames', f'package={package} pid={pid} node=renderD128 pipeline=SkiaGL frames=0')):
        rejects(name, 'no verified SkiaGL frames', require_virgl_draw, draw, pid)


def upside_down(image):
    """The same screen with its one result glyph rotated, which makes a 6 a 9."""
    left, top, right, bottom = foreground(image).getbbox()
    box = left + DISPLAY[0], top + DISPLAY[1], right + DISPLAY[0], bottom + DISPLAY[1]
    turned = image.copy()
    turned.paste(image.crop(box).transpose(Image.Transpose.ROTATE_180), box)
    return turned


def test_screens(first, good):
    screens = good.screens
    five, six, sum_five = (f'{name}-result' for name in ('reference-5+0', 'negative-5+1', 'actual-2+3'))
    typed, swapped = 'actual-2+3-expression', 'reference-5+0-expression'
    shown = read_screen(Path(first) / f'{sum_five}.png', SCREEN)
    for name, reason, change in (
            ('relaunch with a stale result instead of a blank display', '"before" is not in that state',
             {'before': screens[sum_five]}),
            ('swapped expressions', r"reads '2\+3', expected '5\+0'",
             {typed: screens[swapped], swapped: screens[typed]}),
            ('5+1 shows 5', r'5\+1 result looks like', {six: screens[five]}),
            ('5+1 shows an upside-down 6', r"reads '9', expected '6'|unreadable glyph",
             {six: upside_down(screens[six])}),
            ('2+3 shows 6', r'2\+3 result differs from', {sum_five: screens[six]}),
            ('blank readout', f'"{re.escape(sum_five)}" is not in that state',
             {sum_five: screens['actual-2+3-blank']}),
            ('result still shown after revocation', 'window is still on the desktop', {'final': shown}),
            ('black screen after revocation', 'toolbar is blank', {'final': Image.new('RGB', OUTER)})):
        rejects(name, reason, verify, good._replace(screens=screens | change))


def test_files(first):
    rejects('same directory', 'same directory', check, first, first)
    with tempfile.TemporaryDirectory() as name:
        copy = Path(name) / 'renamed'
        copy.mkdir()
        for file in ('serial.log', *(f'{capture}.png' for capture in (*CAPTURES, 'final'))):
            shutil.copyfile(Path(first) / file, copy / file)
        rejects('renamed copy', 'same cold boot', check, first, copy)

        final = copy / 'final.png'
        data = final.read_bytes()
        final.write_bytes(data[:len(data) // 2])
        rejects('truncated screenshot', 'cannot read', load, copy)
        with Image.open(copy / 'before.png') as image:
            image.crop((0, 0, OUTER[0], OUTER[1] - 1)).save(final)
        rejects('screenshot of another size', 'expected RGB', load, copy)
        final.unlink()
        rejects('missing screenshot', r'final\.png', load, copy)
        shutil.copyfile(copy / 'before.png', copy / 'failure.png')
        rejects('failed run', 'failed run', load, copy)


def main():
    if len(sys.argv) != 3:
        raise ValueError('usage: test_waydroid_calculator.py FIRST_DIR SECOND_DIR')
    first, second = sys.argv[1:]
    check(first, second)
    print('accepted: the two recordings')
    good = load(first)
    test_log(good)
    test_virgl_denials(good)
    test_screens(first, good)
    test_files(first)
    print('PASS')


if __name__ == '__main__':
    try:
        main()
    except (OSError, RuntimeError, ValueError) as error:
        sys.exit(f'test_waydroid_calculator.py: {error}')
