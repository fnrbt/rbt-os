"""File ABI of the published NT DLLs, against the real NT file service in a child process.

    PYTHONPATH=user/environments/nt /usr/bin/python3 -B abi_test.py OUT

The service issues every handle and decides every right. The DLL's transact callback
only carries whole frames to it and back, and records the operation and status of each.
"""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import ctypes
import os
from pathlib import Path
import select
import signal
import struct
import subprocess
import sys
import tempfile
import threading
import time

import loader

LOW = 0xFFFFFFFF
FRAME, HEADER, PAYLOAD = 4096, 128, 3968
MAGIC = 0x3146544E
OPEN, READ, WRITE, CLOSE = 1, 3, 4, 13

SUCCESS = 0
ACCESS_VIOLATION = 0xC0000005
INVALID_HANDLE = 0xC0000008
INVALID_PARAMETER = 0xC000000D
END_OF_FILE = 0xC0000011
ACCESS_DENIED = 0xC0000022
VOLUME_DISMOUNTED = 0xC000026E

ERROR_ACCESS_DENIED, ERROR_INVALID_HANDLE, ERROR_NOACCESS = 5, 6, 998
UNSET = 0x5A5A5A5A  # Last error before each Win32 call; success must leave it alone.

READ_DATA, WRITE_DATA, DELETE, SYNCHRONIZE = 0x1, 0x2, 0x10000, 0x100000
SHARE_ALL = 7
FILE_OPEN, FILE_CREATE = 1, 2
OPENED, CREATED = 1, 2
SYNCHRONOUS_FILE = 0x60  # FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE

START_SECONDS, CALL_SECONDS, EXIT_SECONDS = 300, 30, 60  # The first includes compilation.
FILL, GUARD = 0xA5, 64


def equal(what, actual, expected):
    if actual != expected:
        raise AssertionError(f'{what}: expected {expected!r}, got {actual!r}')


def error_status(what, status):
    if status < 0xC0000000:
        raise AssertionError(f'{what}: expected an error status, got {status:#010x}')


class Service:
    """The child process, and the test's own access to it, which bypasses the DLL."""

    def __init__(self, live):
        script = Path(__file__).resolve().with_name('service.fsx')
        self._seconds = START_SECONDS
        # dotnet fsi has a child of its own, hence the process group.
        self._child = subprocess.Popen(
            ['dotnet', 'fsi', '--quiet', '--define:HOST_TEST', '--exec', str(script), str(live)],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, bufsize=0, start_new_session=True,
            env={**os.environ, 'DOTNET_NOLOGO': '1', 'DOTNET_CLI_TELEMETRY_OPTOUT': '1'})

    def __enter__(self):
        return self

    def __exit__(self, kind, *_):
        child = self._child
        try:
            child.stdin.close()
            if kind is None:
                # It exits with 0 only if its volume became quiescent.
                equal('service exit code', child.wait(EXIT_SECONDS), 0)
                equal('service output after the last reply', child.stdout.read(), b'')
        finally:
            if child.returncode is None:
                try:
                    os.killpg(child.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                child.wait()
            child.stdout.close()

    def exchange(self, frame):
        equal('frame bytes sent', self._child.stdin.write(frame), FRAME)
        deadline = time.monotonic() + self._seconds
        reply = b''
        while len(reply) < FRAME:
            left = max(0, deadline - time.monotonic())
            if not select.select([self._child.stdout], [], [], left)[0]:
                raise TimeoutError(f'service sent {len(reply)} reply bytes in {self._seconds} s')
            part = self._child.stdout.read(FRAME - len(reply))
            if not part:
                raise EOFError(f'service ended after {len(reply)} reply bytes')
            reply += part
        self._seconds = CALL_SECONDS
        return reply

    def request(self, op, handle=0, name='', access=0, disposition=0, offset=0, length=0):
        """Return the status, information, handle and data of one direct request."""
        encoded = name.encode('utf-16-le')
        opening = op == OPEN
        frame = bytearray(FRAME)
        # Attributes, Flag, the four times and Volume stay zero.
        struct.pack_into('<IIQQ8I5QII', frame, 0, MAGIC, op, handle, 0,
                         len(encoded), 0, access, SHARE_ALL if opening else 0, disposition,
                         SYNCHRONOUS_FILE if opening else 0, 0, 0,
                         0, 0, 0, 0, offset, length, 0)
        frame[HEADER:HEADER + len(encoded)] = encoded
        reply = self.exchange(bytes(frame))
        magic, status, information, _, issued = struct.unpack_from('<4IQ', reply)
        name_bytes, data_bytes = struct.unpack_from('<II', reply, 88)
        equal('reply magic', magic, MAGIC)
        start = HEADER + name_bytes
        return status, information, issued, reply[start:start + data_bytes]

    def open(self, access, disposition=FILE_OPEN):
        status, information, handle, _ = self.request(
            OPEN, name='\\abi', access=access | SYNCHRONIZE, disposition=disposition)
        equal('open status', status, SUCCESS)
        equal('open result', information, CREATED if disposition == FILE_CREATE else OPENED)
        if not handle:
            raise AssertionError('the service issued a null handle')
        return handle

    def contents(self, handle):
        data = b''
        while True:
            status, _, _, part = self.request(READ, handle, offset=len(data), length=PAYLOAD)
            if status == END_OF_FILE:
                return data
            equal('contents status', status, SUCCESS)
            data += part


class Guarded:
    """Native memory between two guards, all of it filled unless content is given."""

    def __init__(self, size, content=None):
        self.size = size
        self._raw = (ctypes.c_ubyte * (size + 2 * GUARD))(*[FILL] * (size + 2 * GUARD))
        self.at = ctypes.addressof(self._raw) + GUARD
        if content is not None:
            ctypes.memmove(self.at, content, size)

    def value(self):
        raw = bytes(self._raw)
        guard = bytes([FILL]) * GUARD
        equal('bytes before the buffer', raw[:GUARD], guard)
        equal('bytes after the buffer', raw[GUARD + self.size:], guard)
        return raw[GUARD:GUARD + self.size]

    def filled(self, count):
        """The first count bytes; the rest must be untouched."""
        data = self.value()
        equal('bytes past the count', data[count:], bytes([FILL]) * (self.size - count))
        return data[:count]


class Api:
    """The calls under test, with every output checked for stray writes."""

    def __init__(self, image, service):
        self.image, self.service = image, service
        self.frame = (ctypes.c_ubyte * FRAME)()
        self.trail = []  # (operation, status) of every callback
        self._thread = threading.local()

    # Callbacks.

    def transact(self, address):
        equal('frame address', address, ctypes.addressof(self.frame))
        request = ctypes.string_at(address, FRAME)
        reply = self.service.exchange(request)
        ctypes.memmove(address, reply, FRAME)
        self.trail.append((struct.unpack_from('<I', request, 4)[0],
                           struct.unpack_from('<I', reply, 4)[0]))
        return 1

    def last_error(self):
        if not hasattr(self._thread, 'error'):
            self._thread.error = ctypes.c_uint32()
        return self._thread.error

    @contextmanager
    def serves(self, *expected):
        """The block must cause exactly these service calls."""
        start = len(self.trail)
        yield
        equal('service calls', self.trail[start:], list(expected))

    # NT. Results begin with the status, which the IOSB must repeat.

    def nt(self, symbol, handle, buffer, count, offset=None, event=0, apc=0, context=0):
        iosb = Guarded(16)
        place = Guarded(8, struct.pack('<q', offset or 0))
        status = self.image.call('ntdll.dll', symbol, handle, event, apc, context, iosb.at,
                                 buffer, count, 0 if offset is None else place.at, 0) & LOW
        final, _, moved = struct.unpack('<IIQ', iosb.value())
        equal(f'{symbol} IOSB status', final, status)
        equal(f'{symbol} ByteOffset', place.value(), struct.pack('<q', offset or 0))
        return status, moved

    def nt_read(self, handle, count, offset=None):
        buffer = Guarded(count)
        status, moved = self.nt('NtReadFile', handle, buffer.at, count, offset)
        return status, buffer.filled(moved)

    def nt_write(self, handle, data, offset=None):
        buffer = Guarded(len(data), data)
        result = self.nt('NtWriteFile', handle, buffer.at, len(data), offset)
        equal('NtWriteFile source', buffer.value(), data)
        return result

    def nt_close(self, handle):
        return self.image.call('ntdll.dll', 'NtClose', handle) & LOW

    # Win32. Results begin with the BOOL and end with the last error.

    def win(self, symbol, handle, buffer, count, overlapped=0):
        moved = Guarded(4)
        self.last_error().value = UNSET
        done = self.image.call('kernel32.dll', symbol, handle, buffer, count, moved.at,
                               overlapped) & LOW
        return done, struct.unpack('<I', moved.value())[0], self.last_error().value

    def win_read(self, handle, count):
        buffer = Guarded(count)
        done, moved, error = self.win('ReadFile', handle, buffer.at, count)
        return done, buffer.filled(moved), error

    def win_write(self, handle, data):
        buffer = Guarded(len(data), data)
        result = self.win('WriteFile', handle, buffer.at, len(data))
        equal('WriteFile source', buffer.value(), data)
        return result

    def win_close(self, handle):
        self.last_error().value = UNSET
        done = self.image.call('kernel32.dll', 'CloseHandle', handle) & LOW
        return done, self.last_error().value

    # The prebuilt SDK consumer. It imports ReadFile.

    def consume(self, handle, count):
        buffer = Guarded(count)
        result = self.image.call('avi_reader.dll', 'read_all', handle, buffer.at, count) & LOW
        return result, buffer


def pattern(seed, count):
    return bytes(1 + (seed * 37 + i) % 251 for i in range(count))


def failed_win(what, result):
    done, moved, error = result
    equal(f'{what} result', (done, moved), (0, 0))
    if error in (0, UNSET):
        raise AssertionError(f'{what}: no last error')


def failed_consumer(what, result):
    if not result & 0x80000000:
        raise AssertionError(f'{what}: expected a failure HRESULT, got {result:#010x}')


def unbound(api, handle):
    """Before rbt_env_start nothing can succeed, not even with a real handle."""
    with api.serves():
        status, data = api.nt_read(handle, 16)
        error_status('unbound NtReadFile', status)
        equal('unbound NtReadFile data', data, b'')
        status, moved = api.nt_write(handle, b'unbound')
        error_status('unbound NtWriteFile', status)
        equal('unbound NtWriteFile count', moved, 0)
        error_status('unbound NtClose', api.nt_close(handle))
        # There is no last error to set yet.
        equal('unbound ReadFile', api.win_read(handle, 16)[:2], (0, b''))
        equal('unbound WriteFile', api.win_write(handle, b'unbound')[:2], (0, 0))
        equal('unbound CloseHandle', api.win_close(handle)[0], 0)
    equal('contents after unbound calls', api.service.contents(handle), b'')


def arguments(api, handle):
    """Refused in the DLL, so none of these may reach the service."""
    large = Guarded(PAYLOAD + 1)
    with api.serves():
        for symbol in ('NtReadFile', 'NtWriteFile'):
            status = api.image.call('ntdll.dll', symbol, handle, 0, 0, 0, 0, large.at, 1, 0, 0)
            equal(f'{symbol} null IOSB', status & LOW, ACCESS_VIOLATION)
            equal(f'{symbol} null buffer', api.nt(symbol, handle, 0, 1), (ACCESS_VIOLATION, 0))
            for count in (PAYLOAD + 1, LOW):
                status, moved = api.nt(symbol, handle, large.at, count)
                error_status(f'{symbol} of {count}', status)
                equal(f'{symbol} of {count}, count', moved, 0)
            for argument in ('event', 'apc', 'context'):
                status, moved = api.nt(symbol, handle, large.at, 1, **{argument: large.at})
                error_status(f'{symbol} with {argument}', status)
                equal(f'{symbol} with {argument}, count', moved, 0)
        for symbol in ('ReadFile', 'WriteFile'):
            equal(f'{symbol} null buffer', api.win(symbol, handle, 0, 1), (0, 0, ERROR_NOACCESS))
            for count in (PAYLOAD + 1, LOW):
                failed_win(f'{symbol} of {count}', api.win(symbol, handle, large.at, count))
            overlapped = Guarded(32, bytes(32))
            failed_win(f'{symbol} overlapped',
                       api.win(symbol, handle, large.at, 1, overlapped.at))
            equal(f'{symbol} OVERLAPPED', overlapped.value(), bytes(32))
            api.last_error().value = UNSET
            done = api.image.call('kernel32.dll', symbol, handle, large.at, 1, 0, 0) & LOW
            equal(f'{symbol} null count', (done, api.last_error().value), (0, ERROR_NOACCESS))
    # Neither a position nor one of the two special values. Only a write can append.
    for symbol, offset in (('NtReadFile', -3), ('NtWriteFile', -3), ('NtReadFile', -1)):
        equal(f'{symbol} at {offset}', api.nt(symbol, handle, large.at, 1, offset),
              (INVALID_PARAMETER, 0))
    large.filled(0)
    equal('contents after bad arguments', api.service.contents(handle), b'')


def writes(api, handle):
    """Build the file through both interfaces, which share the handle's position."""
    data = pattern(1, 600)
    written = (WRITE, SUCCESS)
    with api.serves(*[written] * 3):
        equal('WriteFile', api.win_write(handle, data[:200]), (1, 200, UNSET))
        equal('NtWriteFile, no offset', api.nt_write(handle, data[200:400]), (SUCCESS, 200))
        equal('NtWriteFile at -2', api.nt_write(handle, data[400:500], -2), (SUCCESS, 100))
    equal('sequential contents', api.service.contents(handle), data[:500])

    with api.serves(*[written] * 4):
        equal('NtWriteFile at 10', api.nt_write(handle, b'<<<<<', 10), (SUCCESS, 5))
        equal('WriteFile after it', api.win_write(handle, b'>>>>>'), (1, 5, UNSET))
        equal('NtWriteFile at -1', api.nt_write(handle, data[500:], -1), (SUCCESS, 100))
        equal('WriteFile after the append', api.win_write(handle, b'tail'), (1, 4, UNSET))
    expected = data[:10] + b'<<<<<>>>>>' + data[20:] + b'tail'
    equal('contents', api.service.contents(handle), expected)

    with api.serves(*[written] * 2):
        equal('NtWriteFile of 0', api.nt('NtWriteFile', handle, 0, 0), (SUCCESS, 0))
        equal('WriteFile of 0', api.win('WriteFile', handle, 0, 0), (1, 0, UNSET))
    whole = pattern(2, PAYLOAD)
    with api.serves(written):
        equal('largest NtWriteFile', api.nt_write(handle, whole), (SUCCESS, PAYLOAD))
    expected += whole
    equal('contents after the largest write', api.service.contents(handle), expected)
    return expected


def reads(api, handle, writer, expected):
    done = (READ, SUCCESS)
    with api.serves(*[done] * 5):
        equal('ReadFile', api.win_read(handle, 100), (1, expected[:100], UNSET))
        equal('NtReadFile, no offset', api.nt_read(handle, 50), (SUCCESS, expected[100:150]))
        equal('NtReadFile at 300', api.nt_read(handle, 20, 300), (SUCCESS, expected[300:320]))
        equal('ReadFile after it', api.win_read(handle, 30), (1, expected[320:350], UNSET))
        equal('NtReadFile at -2', api.nt_read(handle, 10, -2), (SUCCESS, expected[350:360]))
    # The writer's position is its own, at the end of what it wrote.
    with api.serves((READ, END_OF_FILE)):
        equal('NtReadFile by the writer', api.nt_read(writer, 1), (END_OF_FILE, b''))

    with api.serves(*[done] * 3):
        equal('NtReadFile of 0', api.nt('NtReadFile', handle, 0, 0), (SUCCESS, 0))
        equal('ReadFile of 0', api.win('ReadFile', handle, 0, 0), (1, 0, UNSET))
        # Only the low half of a register holds a DWORD.
        buffer = Guarded(8)
        equal('ReadFile with a dirty count',
              api.win('ReadFile', handle, buffer.at, 0xDEADBEEF << 32 | 8), (1, 8, UNSET))
        equal('data after reads of 0', buffer.value(), expected[360:368])
    with api.serves(done):
        equal('largest NtReadFile', api.nt_read(handle, PAYLOAD, 604),
              (SUCCESS, expected[604:604 + PAYLOAD]))

    # Short at the end, and then nothing. Win32 reports that as success without bytes.
    size = len(expected)
    with api.serves(done, *[(READ, END_OF_FILE)] * 3):
        equal('short NtReadFile', api.nt_read(handle, 64, size - 10), (SUCCESS, expected[-10:]))
        equal('ReadFile at the end', api.win_read(handle, 64), (1, b'', UNSET))
        equal('NtReadFile at the end', api.nt_read(handle, 64), (END_OF_FILE, b''))
        equal('NtReadFile past the end', api.nt_read(handle, 64, size + 5000), (END_OF_FILE, b''))
    with api.serves(done, done):
        equal('position', api.nt_read(handle, 1, size - 21), (SUCCESS, expected[-21:-20]))
        equal('short ReadFile',api.win_read(handle, 64), (1, expected[-20:], UNSET))


def consumer(api, handle, expected):
    """read_all takes up the position that NtReadFile left."""
    size = len(expected)
    with api.serves(*[(READ, SUCCESS)] * 2):
        equal('position', api.nt_read(handle, 100, 0), (SUCCESS, expected[:100]))
        result, buffer = api.consume(handle, 500)
        equal('read_all', result, 0)
        equal('read_all data', buffer.value(), expected[100:600])
    with api.serves(*[(READ, SUCCESS)] * 2, (READ, END_OF_FILE)):
        equal('position', api.nt_read(handle, 10, size - 60), (SUCCESS, expected[-60:-50]))
        result, buffer = api.consume(handle, 80)
        failed_consumer('read_all of short input', result)
        equal('read_all short data', buffer.filled(50), expected[-50:])


def denied(api, reader, writer, owner, expected):
    """The service refuses, the caller sees its status, and nothing moves or changes."""
    refused = (WRITE, ACCESS_DENIED)
    for offset in (None, -2, -1, 0):
        with api.serves(refused):
            equal(f'denied NtWriteFile at {offset}', api.nt_write(reader, b'denied', offset),
                  (ACCESS_DENIED, 0))
    with api.serves(*[refused] * 3):
        equal('denied WriteFile', api.win_write(reader, b'denied'), (0, 0, ERROR_ACCESS_DENIED))
        equal('denied NtWriteFile of 0', api.nt('NtWriteFile', reader, 0, 0), (ACCESS_DENIED, 0))
        equal('denied WriteFile of 0', api.win('WriteFile', reader, 0, 0),
              (0, 0, ERROR_ACCESS_DENIED))
    # Last error is per thread. This one waits, so the shared frame has one user at a time.
    api.last_error().value = ERROR_NOACCESS
    with api.serves(refused), ThreadPoolExecutor(1) as other:
        equal('denied WriteFile on another thread',
              other.submit(api.win_write, reader, b'denied').result(),
              (0, 0, ERROR_ACCESS_DENIED))
    equal('last error of the waiting thread', api.last_error().value, ERROR_NOACCESS)
    equal('contents after denied writes', api.service.contents(owner), expected)

    with api.serves(*[(READ, ACCESS_DENIED)] * 4):
        equal('denied NtReadFile', api.nt_read(writer, 16), (ACCESS_DENIED, b''))
        equal('denied NtReadFile at 40', api.nt_read(writer, 16, 40), (ACCESS_DENIED, b''))
        equal('denied ReadFile', api.win_read(writer, 16), (0, b'', ERROR_ACCESS_DENIED))
        result, buffer = api.consume(writer, 16)
        failed_consumer('denied read_all', result)
        buffer.filled(0)
    # The same handle may write, and still does so at its start.
    with api.serves((WRITE, SUCCESS)):
        equal('write-only WriteFile', api.win_write(writer, b'write-only'), (1, 10, UNSET))
    expected = b'write-only' + expected[10:]
    equal('contents after the write-only handle', api.service.contents(owner), expected)
    return expected


def closing(api, reader, writer, owner, expected):
    """A closed or unknown handle is refused by the service, not by a table of the DLL."""
    def invalid(what, handle):
        with api.serves(*[(READ, INVALID_HANDLE), (WRITE, INVALID_HANDLE)] * 2,
                        *[(CLOSE, INVALID_HANDLE)] * 2):
            equal(f'{what} NtReadFile', api.nt_read(handle, 8), (INVALID_HANDLE, b''))
            equal(f'{what} NtWriteFile', api.nt_write(handle, b'x'), (INVALID_HANDLE, 0))
            equal(f'{what} ReadFile', api.win_read(handle, 8), (0, b'', ERROR_INVALID_HANDLE))
            equal(f'{what} WriteFile', api.win_write(handle, b'x'), (0, 0, ERROR_INVALID_HANDLE))
            equal(f'{what} NtClose', api.nt_close(handle), INVALID_HANDLE)
            equal(f'{what} CloseHandle', api.win_close(handle), (0, ERROR_INVALID_HANDLE))

    invalid('unknown', 0x7FFFFFFFFFFFFFF0)
    with api.serves((CLOSE, SUCCESS)):
        equal('NtClose', api.nt_close(reader), SUCCESS)
    invalid('closed by NtClose', reader)
    with api.serves((CLOSE, SUCCESS)):
        equal('CloseHandle', api.win_close(writer), (1, UNSET))
    invalid('closed by CloseHandle', writer)
    equal('contents after closes', api.service.contents(owner), expected)

    # A new handle to the same file starts at 0.
    again = api.service.open(READ_DATA)
    with api.serves((READ, SUCCESS), (CLOSE, SUCCESS)):
        equal('ReadFile, reopened', api.win_read(again, 16), (1, expected[:16], UNSET))
        equal('CloseHandle, reopened', api.win_close(again), (1, UNSET))


def revocation(api, handle, live):
    live.unlink()
    gone = VOLUME_DISMOUNTED
    with api.serves(*[(READ, gone), (WRITE, gone)] * 2, *[(CLOSE, gone)] * 2):
        equal('revoked NtReadFile', api.nt_read(handle, 16, 0), (gone, b''))
        equal('revoked NtWriteFile', api.nt_write(handle, b'late', 0), (gone, 0))
        done, data, error = api.win_read(handle, 16)
        failed_win('revoked ReadFile', (done, len(data), error))
        failed_win('revoked WriteFile', api.win_write(handle, b'late'))
        equal('revoked NtClose', api.nt_close(handle), gone)
        equal('revoked CloseHandle', api.win_close(handle)[0], 0)
    status, _, issued, _ = api.service.request(
        OPEN, name='\\abi', access=READ_DATA | SYNCHRONIZE, disposition=FILE_OPEN)
    equal('revoked open', (status, issued), (gone, 0))


def run(out, live):
    with Service(live) as service:
        owner = service.open(READ_DATA | WRITE_DATA, FILE_CREATE)
        reader = service.open(READ_DATA)
        writer = service.open(WRITE_DATA)
        equal('distinct handles', len({owner, reader, writer}), 3)
        status, _, issued, _ = service.request(
            OPEN, name='\\abi', access=DELETE | SYNCHRONIZE, disposition=FILE_OPEN)
        equal('open beyond the grant', (status, issued), (ACCESS_DENIED, 0))

        with loader.Image(Path(out), consumers=['avi_reader.dll']) as image:
            api = Api(image, service)
            unbound(api, owner)
            print('ok unbound', flush=True)
            with loader.callback(1, api.transact) as transact, \
                 loader.callback(0, lambda: ctypes.addressof(api.last_error())) as last_error:
                bind = (transact, ctypes.addressof(api.frame), last_error)
                with api.serves():
                    equal('first start', image.call('rbt_nt.dll', 'rbt_env_start', *bind), 0)
                    equal('second start', image.call('rbt_nt.dll', 'rbt_env_start', *bind), -1)
                arguments(api, owner)
                print('ok arguments', flush=True)
                expected = writes(api, owner)
                print('ok writes', flush=True)
                reads(api, reader, owner, expected)
                print('ok reads', flush=True)
                consumer(api, reader, expected)
                print('ok SDK consumer', flush=True)
                expected = denied(api, reader, writer, owner, expected)
                print('ok denied access', flush=True)
                closing(api, reader, writer, owner, expected)
                print('ok closing', flush=True)
                revocation(api, owner, live)
                print('ok revocation', flush=True)
        calls = len(api.trail)
    # Measured as the image was unmapped. The canonical DLL follows the header.
    print(*image.report().splitlines()[:2], sep='\n')
    print(f'NT file ABI: PASS, {calls} service calls')


def main():
    if len(sys.argv) != 2:
        sys.exit('usage: abi_test.py OUT')
    with tempfile.TemporaryDirectory(prefix='rbt-nt-files-') as scratch:
        live = Path(scratch).resolve() / 'live'
        live.touch()
        run(sys.argv[1], live)


if __name__ == '__main__':
    main()
