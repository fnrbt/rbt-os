#!/usr/bin/env python3
"""Serve the current published release to the VST guest until Ctrl-C.

    python3 scripts/storage/dev_lan.py

The generation is pinned at startup; restart to serve a newer one. Published trees are
trusted and immutable.
"""
from http.server import HTTPServer
from pathlib import Path
import os
import re
import stat

from test_installed_boot import BootRelease, regular
from test_package_boot import Handler, check

ADDRESS = ('10.34.110.114', 18764)
CLIENT = '10.34.110.80'  # The VST host, which NATs the guest.
RELEASES = Path.home() / '.local/share/rbt-os-vst-releases'


def directory(path):
    check(stat.S_ISDIR(path.lstat().st_mode), f'{path}: not a directory')
    return path


def load_current():
    target = os.readlink(RELEASES / 'current')  # Read once, so a concurrent publish cannot mix releases.
    match = re.fullmatch(r'generations/([1-9][0-9]*)', target)
    check(match, f'{RELEASES / "current"}: unexpected target {target!r}')
    root = directory(directory(RELEASES / 'generations') / match[1])
    directory(root / 'boot')
    for item in directory(root / 'objects').iterdir():
        regular(item)  # BootRelease checks everything else, but would follow object symlinks.
    return BootRelease(root, int(match[1]))


class LanHandler(Handler):
    default_request_version = 'HTTP/1.0'  # Otherwise replies to malformed requests lack headers.

    def do_GET(self):
        # self.path has leading slashes collapsed, so take the path from the raw request line.
        match = re.fullmatch(r'GET (/[!-~]*) HTTP/1\.[01]', self.requestline)
        if not match:
            self.request_version = self.default_request_version  # An explicit HTTP/0.9 also gets headers.
            self.send_error(400)
            return
        self.path = match[1]
        super().do_GET()

    def send_response(self, code, message=None):
        super().send_response(code, message)
        self.send_header('Cache-Control', 'no-store')
        if code == 200:  # send_error adds its own.
            self.send_header('Connection', 'close')

    def log_request(self, code='-', size='-'):
        pass  # The test handler records every request, which would grow without bound.


class LanServer(HTTPServer):
    allow_reuse_port = False  # A second instance must fail to bind, not share the port.

    def __init__(self, files):
        self.files = files
        super().__init__(ADDRESS, LanHandler)

    def verify_request(self, request, client_address):
        return client_address[0] == CLIENT


def main():
    try:
        release = load_current()
        with LanServer(release) as server:
            print(f'Ready: http://{ADDRESS[0]}:{ADDRESS[1]} generation={release.generation}', flush=True)
            server.serve_forever()
    except KeyboardInterrupt:
        print('\nStopped', flush=True)


if __name__ == '__main__':
    main()
