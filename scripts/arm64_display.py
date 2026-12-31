"""Host side of the os/arm64/display.fs handshake: screenshot both splash frames and check them.

The guest prints "GPU1\\n" or "GPU2\\n" once a frame is up, then waits for the digit on its UART.
"""
import json
import os
import select
import socket
import subprocess
import tempfile
import time
from pathlib import Path

NAVY = bytes.fromhex("0a1433")
RED = bytes.fromhex("e8433a")
GREEN = bytes.fromhex("3cc46b")
BLUE = bytes.fromhex("4a90f5")
TRACK = bytes.fromhex("243156")
FILL = bytes.fromhex("7f8fc4")
GOLD = bytes.fromhex("f2c14e")

# Cap on the whole serial transcript, which is normally about 230 bytes.
TRANSCRIPT_LIMIT = 4096

# The rectangle the second frame updates; x and y are relative to the screen center.
UPDATE_X, UPDATE_Y, UPDATE_WIDTH, UPDATE_HEIGHT = -40, 54, 80, 12

# Expected first-frame pixels, relative to the screen center. Written out by hand rather than
# derived from glyph bitmaps, so that they check the guest's drawing independently.
PROBES = {
    RED: [(-114, -66), (-60, -48), (-84, -12), (-72, 0), (-55, 17)],
    GREEN: [(-30, -66), (24, -48), (0, -24), (29, 5), (17, 17)],
    BLUE: [(54, -66), (113, -55), (78, 17), (89, 17)],
    FILL: [(-120, 54), (-41, 54), (-120, 65), (-41, 65)],
    TRACK: [(-40, 54), (119, 54), (-40, 65), (119, 65)],
    NAVY: [
        # R: outside its corners, then the cutouts
        (-115, -66), (-114, -67), (-54, 17), (-55, 18),
        (-60, -60), (-84, -48), (-96, -12), (-84, 0),
        # B
        (-31, -66), (-30, -67), (30, 5), (18, 17), (17, 18),
        (24, -60), (0, -48), (24, -24), (0, -12),
        # T: outside the crossbar, then beside and below the stem
        (53, -66), (54, -67), (114, -55), (113, -54),
        (77, 17), (90, 17), (89, 18),
        # bar: outside its corners
        (-121, 54), (-120, 53), (120, 54), (119, 53),
        (-121, 65), (-120, 66), (120, 65), (119, 66),
    ],
}


def _remaining(deadline: float) -> float:
    seconds = deadline - time.monotonic()
    if seconds <= 0:
        raise TimeoutError("display: deadline passed")
    return seconds


class _Qmp:
    def __init__(self, sock: socket.socket, path: Path, deadline: float) -> None:
        self.sock = sock
        self.deadline = deadline
        self.received = bytearray()
        sock.settimeout(_remaining(deadline))
        sock.connect(str(path))
        greeting = self._message()
        if "QMP" not in greeting:
            raise RuntimeError(f"QMP: bad greeting {greeting!r}")
        self.execute("qmp_capabilities")

    def _message(self) -> dict:
        while b"\n" not in self.received:
            self.sock.settimeout(_remaining(self.deadline))
            chunk = self.sock.recv(4096)
            if not chunk:
                raise RuntimeError("QMP: connection closed")
            self.received += chunk
        line, _, self.received = self.received.partition(b"\n")
        try:
            message = json.loads(line)
        except ValueError as error:
            raise RuntimeError(f"QMP: bad message {bytes(line)!r}") from error
        if not isinstance(message, dict):
            raise RuntimeError(f"QMP: bad message {message!r}")
        return message

    def execute(self, command: str, **arguments: str) -> None:
        request = json.dumps({"execute": command, "arguments": arguments})
        self.sock.settimeout(_remaining(self.deadline))
        self.sock.sendall(request.encode() + b"\n")
        reply = self._message()
        while "event" in reply:
            reply = self._message()
        if "return" not in reply:
            raise RuntimeError(f"QMP: {command} failed: {reply!r}")


def _read_through(fd: int, marker: bytes, deadline: float, transcript: bytearray) -> None:
    """Append serial output to `transcript` up to and including `marker`, and read nothing after it."""
    start = len(transcript)
    while not transcript.endswith(marker, start):
        if len(transcript) >= TRANSCRIPT_LIMIT:
            raise RuntimeError(f"serial: no {marker!r} within {TRANSCRIPT_LIMIT} bytes; "
                               f"last output {bytes(transcript[-200:])!r}")
        if not select.select([fd], [], [], _remaining(deadline))[0]:
            raise TimeoutError(f"serial: no {marker!r}; last output {bytes(transcript[-200:])!r}")
        # One byte at a time, so that output after the marker stays in the pipe.
        chunk = os.read(fd, 1)
        if not chunk:
            raise RuntimeError(f"serial: closed before {marker!r}; last output {bytes(transcript[-200:])!r}")
        transcript += chunk


def _screenshot(qmp: _Qmp, path: Path, size: tuple[int, int]) -> memoryview:
    """The RGB payload of a new screendump."""
    qmp.execute("screendump", filename=str(path))
    data = path.read_bytes()
    width, height = size
    header = b"P6\n%d %d\n255\n" % size
    if not data.startswith(header):
        raise RuntimeError(f"{path.name}: expected header {header!r}, got {data[:20]!r}")
    pixels = memoryview(data)[len(header):]
    if len(pixels) != width * height * 3:
        raise RuntimeError(f"{path.name}: {len(pixels)} payload bytes, expected {width * height * 3}")
    return pixels


def _check_first(pixels: memoryview, size: tuple[int, int]) -> None:
    width, height = size
    expected = [(width // 2 + dx, height // 2 + dy, color)
                for color, points in PROBES.items() for dx, dy in points]
    expected += [(x, y, NAVY) for x in (0, width - 1) for y in (0, height - 1)]
    for x, y, color in expected:
        at = (y * width + x) * 3
        actual = pixels[at:at + 3]
        if actual != color:
            raise RuntimeError(f"frame 1: pixel ({x}, {y}) is {actual.hex()}, expected {color.hex()}")


def _check_update(before: memoryview, after: memoryview, size: tuple[int, int]) -> None:
    """The update rectangle goes from track to gold and every other pixel stays the same."""
    width, height = size
    stride = width * 3
    left = (width // 2 + UPDATE_X) * 3
    right = left + UPDATE_WIDTH * 3
    top = height // 2 + UPDATE_Y
    for y in range(height):
        row = y * stride
        old, new = before[row:row + stride], after[row:row + stride]
        if top <= y < top + UPDATE_HEIGHT:
            if old[left:right] != TRACK * UPDATE_WIDTH:
                raise RuntimeError(f"frame 1: row {y} of the update rectangle is not all track color")
            if new[left:right] != GOLD * UPDATE_WIDTH:
                raise RuntimeError(f"frame 2: row {y} of the update rectangle is not all gold")
            unchanged = old[:left] == new[:left] and old[right:] == new[right:]
        else:
            unchanged = old == new
        if not unchanged:
            raise RuntimeError(f"frame 2: row {y} changed outside the update rectangle")


def capture(qmp_socket_path: Path, process: "subprocess.Popen[bytes]", deadline: float,
            transcript: bytearray, *, size: tuple[int, int] = (640, 480)) -> None:
    """Check and acknowledge both frames of a running guest.

    `process` is QEMU with the guest UART on unbuffered stdin and stdout pipes; `deadline` is a
    time.monotonic() value. All serial output read is appended to `transcript`, also on failure.
    Raises RuntimeError, TimeoutError or OSError. Leaves QEMU running: after the second
    acknowledgement the caller reads the remaining output and waits for the guest to shut down.
    """
    if process.stdin is None or process.stdout is None:
        raise RuntimeError("display: QEMU needs stdin and stdout pipes")
    serial = process.stdout.fileno()
    with tempfile.TemporaryDirectory(prefix="arm64-display-") as directory, \
            socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as sock:
        _read_through(serial, b"GPU1\n", deadline, transcript)
        qmp = _Qmp(sock, qmp_socket_path, deadline)
        first = _screenshot(qmp, Path(directory, "frame1.ppm"), size)
        _check_first(first, size)
        process.stdin.write(b"1")

        _read_through(serial, b"GPU2\n", deadline, transcript)
        second = _screenshot(qmp, Path(directory, "frame2.ppm"), size)
        _check_update(first, second, size)
        process.stdin.write(b"2")
