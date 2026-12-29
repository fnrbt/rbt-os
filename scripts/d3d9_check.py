"""Scanout oracles for the Direct3D clients. No guest memory or draw commands.

run() checks the cube in user/win/d3d9/demo.c. run_triangles() checks
Microsoft's Tut02_Vertices and user/win/d3d11/demo.c.
"""
from contextlib import contextmanager
from math import cos, dist, radians, sin, sqrt
import socket
import struct
from PIL import Image, ImageChops

from engine_screen import FRAME, TITLE


BACKGROUNDS = ((16, 28, 48), (33, 25, 46))  # Both demo.c files, by role.
# Endpoints of the gradient on each face, in local cube coordinates.
FACES = {
    (2, -1): (0x45e6dc, 0x1471c6), (0, 1): (0x987aff, 0x4939aa),
    (1, -1): (0xa1ffed, 0x55baff), (0, -1): (0xff965a, 0xcd365b),
    (2, 1): (0xffdf78, 0xf46950), (1, 1): (0xef7fcd, 0x773bb5),
}


def cube(role, turn):
    """Return the color expected at a client pixel, or None too near an edge."""
    # Undo the two rotations on a camera ray. Intersect the six planes of
    # the box instead of reproducing the DLL's triangles or its depth test.
    yaw = radians(20 + 30 * (4 * role + turn))
    c, s, cp = cos(yaw), sin(yaw), sqrt(1 - .4**2)

    def local(x, y, z):
        t = cp*z - .4*y
        return c*x - s*t, cp*y + .4*z, s*x + c*t

    origin = local(0, 0, -5)

    def color(px, py):
        direction = local((px-160)/208, (py-100)/208, 1)
        hits = []
        for (axis, side), colors in FACES.items():
            if abs(direction[axis]) < 1e-6:
                continue
            t = (side - origin[axis]) / direction[axis]
            if t <= 0:
                continue
            point = [a+t*b for a, b in zip(origin, direction)]
            edge = max(abs(p) for i, p in enumerate(point) if i != axis)
            if edge <= 1.02:
                hits.append((t, edge, point[0 if axis == 1 else 1], colors))
        if not hits:
            return BACKGROUNDS[role]
        _, edge, coordinate, (a, b) = min(hits)
        if edge > .98:
            return None  # Subpixel silhouette and face boundaries.
        u = (coordinate+1)/2
        return tuple(round((1-u)*(a >> n & 255) + u*(b >> n & 255)) for n in (16, 8, 0))

    return color


def samples(role, turn):
    color = cube(role, turn)
    for y in range(18, 183, 9):
        for x in range(78, 243, 9):
            rgb = color(x, y)
            if rgb is not None:
                yield (x, y), rgb


def close(got, rgb):
    return all(abs(a-b) <= 1 for a, b in zip(got, rgb))


SHADOW_GAP = 16  # Nearer the frame, GPU images yield to the shadow's own pixels.


def shaded(got, rgb):
    """Whether got is rgb, perhaps under the active Motif frame's soft shadow.

    GPU images are left untinted there; CPU-composed clients are not. Beyond
    SHADOW_GAP the shadow passes at least 60% of the light, equally in every
    channel, and adds under 30/255 of its blue glow. Its box passes truncate by
    fewer than seven levels, as in engine_screen.shadow_pixels.
    """
    if close(got, rgb):
        return True
    for tint in range(31):
        lo, hi = .6, 1 - tint/255
        for p, c, glow in zip(got, rgb, (92, 149, 219)):
            value = p - glow*tint/255
            lo, hi = max(lo, (value-7)/c), min(hi, (value+7)/c)
        if lo <= hi:
            return True
    return False


def overlap_samples(front, rear, front_turn, rear_turn):
    """Split screen samples for role 0 overlapping role 1.

    Returns (foreground, covered, visible) lists of (screen point, color).
    Covered points would show the rear cube, but must show the foreground.
    """
    fx, fy = front[:2]
    front_color = cube(0, front_turn)
    foreground = [((fx+x, fy+y), rgb) for (x, y), rgb in samples(0, front_turn)]
    covered, visible = [], []
    for (x, y), rgb in samples(1, rear_turn):
        px, py = rear[0]+x, rear[1]+y
        if front[0] <= px < front[2] and front[1] <= py < front[3]:
            over = front_color(px-fx, py-fy)
            if rgb != BACKGROUNDS[1] and over is not None and max(abs(a-b) for a, b in zip(rgb, over)) > 32:
                covered.append(((px, py), over))
        elif max(front[0]-FRAME-px, px-front[2]-FRAME, front[1]-TITLE-py, py-front[3]-FRAME) >= SHADOW_GAP:
            visible.append(((px, py), rgb))
    faces = sum(rgb != BACKGROUNDS[1] for _, rgb in visible)
    if len(covered) < 12 or faces < 12:
        raise RuntimeError(f'overlap proves too little: {len(covered)} covered, {faces} visible cube samples')
    return foreground, covered, visible


def locate(image, color):
    # A full-width clear row uniquely identifies the client, independent of
    # decorations, workspace placement and which process acquired focus first.
    offset = image.find(bytes(color)*320)
    if offset < 0:
        return None
    y, x = divmod(offset//3, 1600)
    return x, y, x+320, y+200


@contextmanager
def raw_scanout_session():
    """Yield read_frame(), which returns complete frames over one connection.

    Each is ((width, height), pixels), whose immutable bytes are BGRX rows from
    the top, without padding between them. X is undefined. After a failed read,
    or once the context exits, read_frame only raises.
    """
    # QMP screendump has no DisplaySurface on a GL texture console. QEMU's
    # EGL listener blits that texture to its 2D listeners, including VNC.
    # Request complete raw frames from the local socket (RFB 3.8, no auth).
    with socket.socket(socket.AF_UNIX) as sock:
        sock.settimeout(5)
        sock.connect('scanout.sock')
        with sock.makefile('rb') as stream:
            def read(n):
                data = stream.read(n)
                if len(data) != n:
                    raise RuntimeError('short VNC scanout read')
                return data

            if read(12) != b'RFB 003.008\n':
                raise RuntimeError('expected RFB 3.8')
            sock.sendall(b'RFB 003.008\n')
            if 1 not in read(read(1)[0]):
                raise RuntimeError('expected local VNC without authentication')
            sock.sendall(b'\x01')
            if read(4) != bytes(4):
                raise RuntimeError('VNC security negotiation failed')
            sock.sendall(b'\x01')  # shared
            w, h, length = struct.unpack('>HH16xI', read(24))
            read(length)
            # QEMU's native format, which it need not convert: 32 bits, little
            # endian, true color, BGRX in memory. Raw encoding only.
            sock.sendall(struct.pack('>B3xBBBBHHHBBB3x', 0, 32, 24, 0, 1,
                                     255, 255, 255, 16, 8, 0))
            sock.sendall(struct.pack('>BxHi', 2, 1, 0))

            def read_frame():
                try:
                    # Not incremental: every frame must stand on its own.
                    sock.sendall(struct.pack('>BBHHHH', 3, 0, 0, 0, w, h))
                    # Require the whole scanout, even for the final no-clients check.
                    update = struct.unpack('>BxHHHHHi', read(16))
                    if update != (0, 1, 0, 0, w, h, 0):
                        raise RuntimeError(f'expected a full raw VNC frame, got {update}')
                    return (w, h), read(w*h*4)
                except BaseException:
                    # The rest of this reply must not pass for the next one.
                    stream.close()
                    sock.close()
                    raise

            yield read_frame


def save_frame(path, size, pixels):
    """Save what read_frame() returned."""
    Image.frombytes('RGB', size, pixels, 'raw', 'BGRX').save(path)


@contextmanager
def scanout_session():
    """Yield capture(path), which saves complete frames over one connection.

    After a failed read, or once the context exits, capture only raises.
    """
    with raw_scanout_session() as read_frame:
        yield lambda path: save_frame(path, *read_frame())


def egl_scanout(path):
    """Save one complete frame over a connection of its own."""
    with scanout_session() as capture:
        capture(path)


def run(proof, capture, center, titlebar_close, passed):
    proof.until('native PS/2 mouse', lambda: b'[PS2] mouse ready' in proof.log or None)
    proof.move((0, 0))

    def frame(name, turns, places=None):
        # Known places need no clear row, which the cursor covers during a drag.
        expected = {role: list(samples(role, turn)) for role, turn in turns.items()}
        path = name + '.ppm'
        mismatch = None

        def observe():
            nonlocal mismatch
            capture(path)
            with Image.open(path) as image:
                if image.size != (1600, 900):
                    return None
                pixels = image.tobytes()
                boxes = {}
                for role, color in enumerate(BACKGROUNDS):
                    box = locate(pixels, color) if places is None else places.get(role)
                    if (box is not None) != (role in expected):
                        mismatch = f'client {role} presence: {box}'
                        return None
                    if box is None:
                        continue
                    boxes[role] = box
                    for (x, y), rgb in expected[role]:
                        got = image.getpixel((box[0]+x, box[1]+y))
                        if not close(got, rgb):
                            mismatch = f'role {role} pixel {x},{y}: {got}, expected {rgb}'
                            return None
                image.save(name + '.png')
                return boxes

        try:
            return proof.until(name, observe, 30)
        except RuntimeError as exc:
            raise RuntimeError(f'{exc}; {mismatch}') from exc

    def overlapped(name, front, rear):
        foreground, covered, visible = overlap_samples(front, rear, 1, 0)
        checks = (('foreground', foreground, close), ('covered rear', covered, close),
                  ('visible rear', visible, shaded))
        path = name + '.ppm'
        mismatch = None

        def observe():
            nonlocal mismatch
            capture(path)
            with Image.open(path) as image:
                if image.size != (1600, 900):
                    return None
                for label, points, matches in checks:
                    for point, rgb in points:
                        got = image.getpixel(point)
                        if not matches(got, rgb):
                            mismatch = f'{label} at {point}: {got}, expected {rgb}'
                            return None
                image.save(name + '.png')
                return True

        try:
            proof.until(name, observe, 30)
        except RuntimeError as exc:
            raise RuntimeError(f'{exc}; {mismatch}') from exc

    def drag(start, end, arrived):
        # Hold the button until the scanout shows the window in place, so the
        # release cannot overtake the motion. Then take the cursor away.
        proof.move((start[0]+160, start[1]-11))
        proof.button(True)
        proof.move((end[0]+160, end[1]-11))
        arrived()
        proof.button(False)
        proof.move((0, 0))

    both = frame('cubes', {0: 0, 1: 0})
    proof.click(center(both[0]))
    changed = frame('turned', {0: 1, 1: 0})

    # The click raised role 0. Drag it over a corner of role 1's cube, leaving
    # the rest visible, then back to where role 1 already matched unshaded.
    home, rear = changed[0], changed[1]
    x = rear[0] + (150 if rear[2]+150+FRAME <= 1600 else -150)
    y = rear[1] + (60 if rear[3]+60+FRAME <= 900 else -60)
    over = x, y, x+320, y+200
    drag(home, over, lambda: overlapped('overlap-held', over, rear))
    overlapped('overlap', over, rear)
    drag(over, home, lambda: frame('restored-held', {0: 1, 1: 0}, changed))
    restored = frame('restored', {0: 1, 1: 0})
    if restored != changed:
        raise RuntimeError(f'windows did not return to {changed}: {restored}')

    proof.click(titlebar_close('restored', restored[0]))
    survivor = frame('survivor', {1: 0})
    proof.click(center(survivor[1]))
    changed = frame('last-turn', {1: 1})
    proof.click(titlebar_close('last-turn', changed[1]))
    frame('closed', {})
    proof.until(passed.decode(), lambda: passed in proof.log or None, 15)


EDGE = 1/8  # Pixels this close to an edge depend on the fill rule and snapping.
OVER = [0, 0] + [255] * 254  # One level of rounding is allowed.


class Triangle:
    """One triangle with affine colors (constant w) over a clear.

    Corners are in viewport pixels, y down. Pixel (x, y) is evaluated at
    (x+center, y+center): 0 for Direct3D 9, 1/2 for Direct3D 10 and later.
    """

    def __init__(self, clear, corners, colors, center):
        self.clear = clear
        self.expected = Image.new('RGB', (320, 200), clear)
        self.ambiguous = Image.new('L', (320, 200))
        a, b, c = corners
        (ax, ay), (bx, by), (cx, cy) = corners
        area = (bx-ax)*(cy-ay) - (by-ay)*(cx-ax)
        # A weight times its altitude is the distance from the opposite edge.
        altitudes = [abs(area)/dist(p, q) for p, q in ((b, c), (c, a), (a, b))]
        for y in range(200):
            for x in range(320):
                px, py = x+center-ax, y+center-ay
                v = (px*(cy-ay) - py*(cx-ax)) / area
                w = ((bx-ax)*py - (by-ay)*px) / area
                weights = 1-v-w, v, w
                inside = min(k*h for k, h in zip(weights, altitudes))
                if abs(inside) < EDGE:
                    self.ambiguous.putpixel((x, y), 255)
                elif inside > 0:
                    self.expected.putpixel((x, y), tuple(
                        round(sum(k*n for k, n in zip(weights, channel))) for channel in zip(*colors)))

    def mismatch(self, image, box):
        """Compare the whole client; describe its first wrong pixel, or None."""
        client = image.crop(box)
        r, g, b = ImageChops.difference(client, self.expected).split()
        worst = ImageChops.lighter(ImageChops.lighter(r, g), b)
        worst.paste(0, mask=self.ambiguous)
        bad = worst.point(OVER).getbbox()
        if bad is None:
            return None
        y = bad[1]
        x = next(x for x in range(bad[0], bad[2]) if worst.getpixel((x, y)) > 1)
        return f'pixel {x},{y}: {client.getpixel((x, y))}, expected {self.expected.getpixel((x, y))}'


def tut02_vertices():
    # Microsoft's three XYZRHW vertices. The lower two are below the 200-line
    # target, so the viewport clips the triangle.
    triangle = Triangle((0, 0, 255), ((150, 50), (250, 250), (50, 250)),
                        ((255, 0, 0), (0, 255, 0), (0, 255, 255)), center=0)
    return (triangle,), (triangle,)


def d3d11_demo():
    # The demo turns clockwise in five-degree steps. Role 1 starts 60 degrees
    # ahead; the initial burst and each click add 120 degrees, then it rests.
    # The outline repeats every 120 degrees, but its corner colors do not.
    colors = [[255*n for n in rgb] for rgb in ((1, .35, .3), (.3, .95, .55), (.35, .5, 1))]

    def at_rest(role, clicks):
        turns = [radians(60*role + 120*(1+clicks) + corner) for corner in (0, 120, 240)]
        return Triangle(BACKGROUNDS[role], [(160 + 80*sin(t), 100 - 80*cos(t)) for t in turns], colors, center=.5)

    return tuple((at_rest(role, 0), at_rest(role, 1)) for role in (0, 1))


# Per role: the image at rest, then after a click if the client responds to one.
SESSIONS = {'--vertices': tut02_vertices, '--d3d11': d3d11_demo}


def locate_all(image, colors):
    """Find every client by its clear, including identical and surplus ones."""
    boxes = []
    for color in colors:
        rest = image.copy()
        while len(boxes) < 3 and (box := locate(rest.tobytes(), color)) is not None:
            boxes.append(box)
            rest.paste(tuple(255-n for n in color), box)
    return boxes


def run_triangles(proof, capture, center, titlebar_close, passed, profile, presented):
    sessions = SESSIONS[profile]()
    clears = {images[0].clear for images in sessions}
    clickable = len(sessions[0]) > 1
    closed = b'[WIN] closed hwnd=1'
    preflight = b'[WIN] offscreen and private mappings PASS'

    def count(marker):
        # The boot self-test closes a window of its own before this line, and
        # the two clients start after it.
        return proof.log.partition(preflight)[2].count(marker)

    proof.until('native PS/2 mouse', lambda: b'[PS2] mouse ready' in proof.log or None)
    proof.move((0, 0))

    def frame(name, expected, places=None):
        """Match each expected role to its own window, at its place if known."""
        path = name + '.ppm'
        mismatch = None

        def observe():
            nonlocal mismatch
            capture(path)
            with Image.open(path) as image:
                if image.size != (1600, 900) or image.mode != 'RGB':
                    mismatch = f'scanout is {image.mode} {image.size}'
                    return None
                found = locate_all(image, clears)
                if len(found) != len(expected):
                    mismatch = f'expected {len(expected)} clients, found {found}'
                    return None
                boxes = {}
                for box in found:
                    faults = []
                    for role, triangle in expected.items():
                        if role in boxes:
                            continue
                        if places is not None and places[role] != box:
                            fault = f'expected at {places[role]}'
                        else:
                            fault = triangle.mismatch(image, box)
                        if fault is None:
                            boxes[role] = box
                            break
                        faults.append(f'role {role} {fault}')
                    else:
                        mismatch = f'client at {box}: ' + '; '.join(faults)
                        return None
                image.save(name + '.png')
                return boxes

        try:
            return proof.until(name, observe, 30)
        except RuntimeError as exc:
            raise RuntimeError(f'{exc}; {mismatch}') from exc

    # Identical sessions have no visible role; 0 is then the upper window.
    shot = 'triangles'
    boxes = frame(shot, {role: images[0] for role, images in enumerate(sessions)})
    proof.until(preflight.decode(), lambda: preflight in proof.log or None, 15)
    if clickable:
        proof.click(center(boxes[0]))
        shot = 'turned'
        frame(shot, {0: sessions[0][1], 1: sessions[1][0]}, boxes)
    proof.click(titlebar_close(shot, boxes[0]))
    frame('survivor', {1: sessions[1][0]}, boxes)
    proof.until('first window to close', lambda: count(closed) > 0 or None, 15)
    if count(closed) != 1 or passed in proof.log:
        raise RuntimeError('the survivor retired with the first client')

    # Retained pixels do not show that the survivor still runs. It must either
    # respond to a click or, as Tut02 renders whenever idle, present again.
    shot = 'survivor-live'
    if clickable:
        proof.click(center(boxes[1]))
    else:
        before = count(presented)
        proof.until('the survivor to present again',
                    lambda: count(presented) > before or None, 15)
    frame(shot, {1: sessions[1][-1]}, boxes)
    proof.click(titlebar_close(shot, boxes[1]))
    frame('closed', {})
    proof.until(passed.decode(), lambda: passed in proof.log or None, 15)
    if count(closed) != 2:
        raise RuntimeError(f'expected two closed windows, observed {count(closed)}')
