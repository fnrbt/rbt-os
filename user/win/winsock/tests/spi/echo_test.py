"""Tests echo.py with clients of its own, on ephemeral loopback ports."""

from pathlib import Path
import socket
import tempfile
import threading
import time
import unittest

import echo


class EchoTest(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.grant = Path(directory.name) / 'grant'

    def exchange(self, data, seconds=10, finish=True):
        """Send data to a server and return what came back, and the server's error."""
        started, result = threading.Event(), {}

        def ready(port):
            result['port'], result['grant'] = port, self.grant.read_bytes()
            started.set()

        def server():
            try:
                echo.run(self.grant, seconds, ready, port=0)
            except Exception as error:
                result['error'] = error
            started.set()

        thread = threading.Thread(target=server)
        thread.start()
        self.assertTrue(started.wait(10))
        self.assertEqual(result['grant'], bytes.fromhex('0a000202983b'))
        received = b''
        try:
            if data is not None:
                with socket.create_connection(('127.0.0.1', result['port']), 10) as client:
                    client.sendall(data)
                    if finish:
                        client.shutdown(socket.SHUT_WR)
                    while chunk := client.recv(4096):
                        received += chunk
        except ConnectionError:
            pass  # The server may close with data unread.
        thread.join(20)
        self.assertFalse(thread.is_alive())
        self.assertFalse(self.grant.exists())
        with self.assertRaises(ConnectionRefusedError):
            socket.create_connection(('127.0.0.1', result['port']), 10)
        return received, result.get('error')

    def assertFails(self, error, text):
        self.assertIsInstance(error, echo.Failure)
        self.assertIn(text, str(error))

    def test_exact(self):
        received, error = self.exchange(echo.EXPECTED)
        self.assertIsNone(error)
        self.assertEqual(received, echo.EXPECTED)

    def test_wrong_byte(self):
        data = bytearray(echo.EXPECTED)
        data[-1] ^= 1
        self.assertFails(self.exchange(bytes(data))[1], 'wrong or extra')

    def test_extra_byte(self):
        self.assertFails(self.exchange(echo.EXPECTED + b'\0')[1], 'wrong or extra')

    def test_short(self):
        self.assertFails(self.exchange(echo.EXPECTED[:-1])[1], 'ended after 4999')

    def test_deadlines(self):
        for data in None, echo.EXPECTED:  # No guest, and one that never closes.
            start = time.monotonic()
            self.assertFails(self.exchange(data, seconds=0.3, finish=False)[1], 'deadline')
            self.assertLess(time.monotonic() - start, 5)

    def test_keeps_existing_file(self):
        self.grant.write_bytes(b'mine')
        with self.assertRaises(FileExistsError):
            echo.run(self.grant, 1, lambda port: self.fail('ready'), port=0)
        self.assertEqual(self.grant.read_bytes(), b'mine')


if __name__ == '__main__':
    unittest.main()
