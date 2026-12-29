#!/usr/bin/env python3
"""Check the VNC scanout capture of d3d9_check.py against a small RFB 3.8 server on a real local socket.

python3 -IB scripts/test_egl_scanout.py
"""
from concurrent.futures import ThreadPoolExecutor
from contextlib import chdir, contextmanager, suppress
from pathlib import Path
import socket
import struct
import sys
import tempfile
import unittest

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from d3d9_check import egl_scanout, raw_scanout_session, scanout_session

SIZE = WIDTH, HEIGHT = 2, 2
FIRST = [(255, 0, 0), (0, 255, 0), (0, 0, 255), (10, 20, 30)]
SECOND = [(1, 2, 3), (200, 100, 50), (255, 255, 0), (0, 255, 255)]
SETUP = [b'RFB 003.008\n', b'\x01', b'\x01',
         bytes([0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0]),  # Little-endian BGRX.
         bytes([2, 0, 0, 1, 0, 0, 0, 0])]                                               # Raw only.
REQUEST = bytes([3, 0, 0, 0, 0, 0, 0, WIDTH, 0, HEIGHT])                                # All, not incremental.


def update(pixels, height=HEIGHT):
    """A raw update of the top `height` rows. The unused byte of each pixel is not zero."""
    return (struct.pack('>BxHHHHHi', 0, 1, 0, 0, WIDTH, height, 0)
            + b''.join(bytes([b, g, r, 0xaa]) for r, g, b in pixels))


def respond(listener, updates):
    """Serve one connection, a byte at a time. Return the client's messages once it has closed."""
    conn, _ = listener.accept()
    with conn, conn.makefile('rb') as stream:
        conn.settimeout(5)
        received = []

        def send(data):
            for n in range(len(data)):
                conn.sendall(data[n:n + 1])

        def receive(length):
            received.append(stream.read(length))

        send(b'RFB 003.008\n')
        receive(12)
        send(b'\x01\x01')
        receive(1)
        send(bytes(4))
        receive(1)
        send(struct.pack('>HH16xI', *SIZE, 4) + b'test')
        receive(20)
        receive(8)
        for data in updates:
            receive(len(REQUEST))
            with suppress(ConnectionError):  # The client may close as soon as it sees a bad header.
                send(data)
        conn.shutdown(socket.SHUT_WR)
        with suppress(ConnectionError):
            received.append(stream.read())  # Until the client closes, or else a timeout.
        return [data for data in received if data]


class ScanoutTest(unittest.TestCase):
    @contextmanager
    def server(self, *updates):
        """Serve these updates in a new current directory. Require one connection, and one request for each."""
        with (tempfile.TemporaryDirectory() as name, chdir(name), socket.socket(socket.AF_UNIX) as listener,
              ThreadPoolExecutor(1) as pool):
            listener.settimeout(5)
            listener.bind('scanout.sock')
            listener.listen()
            served = pool.submit(respond, listener, updates)
            yield
            self.assertEqual(served.result(10), SETUP + [REQUEST] * len(updates))
            listener.setblocking(False)
            with self.assertRaises(BlockingIOError):
                listener.accept()

    def assert_frame(self, path, pixels):
        with Image.open(path) as image:
            self.assertEqual((image.mode, image.size), ('RGB', SIZE))
            self.assertEqual(image.tobytes(), b''.join(map(bytes, pixels)))

    def test_single_shot(self):
        with self.server(update(FIRST)):
            egl_scanout('first.ppm')
            self.assert_frame('first.ppm', FIRST)

    def test_two_frames_on_one_connection(self):
        with self.server(update(FIRST), update(SECOND)):
            with scanout_session() as capture:
                capture('first.ppm')
                capture('second.ppm')
            self.assert_frame('first.ppm', FIRST)
            self.assert_frame('second.ppm', SECOND)
            with self.assertRaises(OSError):
                capture('late.ppm')
            self.assertFalse(Path('late.ppm').exists())

    def test_partial_rectangle(self):
        with self.server(update(FIRST), update(SECOND[:WIDTH], height=1)):
            with scanout_session() as capture:
                capture('first.ppm')
                with self.assertRaisesRegex(RuntimeError, 'expected a full raw VNC frame'):
                    capture('partial.ppm')
                with self.assertRaises(OSError):  # Also not from what is left of that reply.
                    capture('next.ppm')
            self.assert_frame('first.ppm', FIRST)
            self.assertFalse(Path('partial.ppm').exists() or Path('next.ppm').exists())

    def test_missing_pixels(self):
        with self.server(update(FIRST), update(SECOND[:-1])):
            with self.assertRaisesRegex(RuntimeError, 'short VNC scanout read'):
                with scanout_session() as capture:
                    capture('first.ppm')
                    capture('short.ppm')
            self.assert_frame('first.ppm', FIRST)
            self.assertFalse(Path('short.ppm').exists())

    def test_raw_frames(self):
        with self.server(update(FIRST), update(SECOND)):
            with raw_scanout_session() as read_frame:
                first, second = read_frame(), read_frame()
            for (size, pixels), colours in ((first, FIRST), (second, SECOND)):
                self.assertEqual(size, SIZE)
                self.assertIs(type(pixels), bytes)
                self.assertEqual(pixels, b''.join(bytes([b, g, r, 0xaa]) for r, g, b in colours))
            with self.assertRaises(OSError):
                read_frame()

    def test_raw_partial_rectangle(self):
        with self.server(update(FIRST[:WIDTH], height=1)):
            with raw_scanout_session() as read_frame:
                with self.assertRaisesRegex(RuntimeError, 'expected a full raw VNC frame'):
                    read_frame()
                with self.assertRaises(OSError):
                    read_frame()

    def test_raw_missing_pixels(self):
        with self.server(update(FIRST[:-1])):
            with raw_scanout_session() as read_frame:
                with self.assertRaisesRegex(RuntimeError, 'short VNC scanout read'):
                    read_frame()
                with self.assertRaises(OSError):
                    read_frame()


if __name__ == '__main__':
    unittest.main()
