"""Isolated host.test origins used by the live browser KVM proof."""
from contextlib import ExitStack, contextmanager
from http.client import HTTPResponse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from io import BytesIO
import os
from pathlib import Path
import socket
import ssl
import subprocess
from threading import Event

from PIL import Image

from web_net_wire import dns_server, serving


HOME = b'''<!doctype html><title>Field notebook</title>
<link rel="stylesheet" href="/notes.css">
<main>
  <div id="title">Field notebook</div>
  <div id="pick">Click here, then press K</div>
  <div id="end">End of the notebook</div>
</main>
<script src="/notes.js"></script>'''
STYLE = b'''body { margin: 0; font-family: "Noto Sans", sans-serif; font-size: 20px; color: white }
main { position: relative; height: 580px; background: #153a52 }
#title { position: absolute; left: 32px; top: 32px }
#pick { position: absolute; left: 32px; top: 104px; width: 300px; height: 96px; background: #94325e }
#pick.chosen { background: #c85e23 }
#pick.confirmed { background: #129873 }
#end { position: absolute; left: 0; top: 500px; width: 720px; height: 80px; background: #633daf }
'''
SCRIPT = b'''const pick = document.getElementById('pick');
pick.addEventListener('click', () => {
    pick.classList.add('chosen');
    pick.textContent = 'Press K to confirm';
});
document.addEventListener('keydown', event => {
    if (event.key === 'k' && pick.classList.contains('chosen')) {
        pick.classList.add('confirmed');
        pick.textContent = 'Confirmed';
    }
    if (event.key === 'r' && pick.classList.contains('confirmed')) {
        pick.classList.remove('confirmed');
        pick.textContent = 'Press K to confirm';
    }
});'''

# Each file has a distinct left half and the same dark right half. Backgrounds,
# broken-image icons and images aliased to the wrong resource cannot pass.
FORMATS = {'png': '#e4426a', 'jpeg': '#29c274', 'webp': '#4270ec', 'avif': '#f5ba24'}
DARK = '#253446'
MOVIE = ('#ed702a', '#2e84e0')
TONES = (640, 940)
SAMPLE = 'iWi.iWi@'


def gallery(media):
    html = '''<!doctype html><title>Secure gallery</title>
<style>
@font-face { font-family: PressProof; src: url("/print.ttf") format("truetype") }
body { margin: 0; font: 20px "Noto Sans"; color: white }
#sample { position: absolute; left: 32px; top: 260px; font-family: PressProof; font-size: 40px }
main { height: 500px; background: #33204e }
#title { position: absolute; left: 32px; top: 32px }
img { position: absolute; top: 112px }</style>
<main><div id="title">Secure gallery</div>'''
    if media:
        for i, ext in enumerate(FORMATS):
            html += f'<img src="/print.{ext}" style="left:{32+i*176}px" width="128" height="96" alt="{ext}">'
    return (html + f'<div id="sample">{SAMPLE}</div></main>').encode()


def ffmpeg(*args):
    subprocess.run(['ffmpeg', '-nostdin', '-v', 'error', '-y', *args], check=True, timeout=10)


def gallery_files(media):
    files = {'/': ('text/html', gallery(media)), '/print.ttf': ('font/ttf', Path(os.environ['BROWSER_FONT']).read_bytes())}
    if not media:
        return files
    for ext, color in FORMATS.items():
        image = Image.new('RGB', (128, 96), color)
        image.paste(DARK, (64, 0, 128, 96))
        if ext == 'avif':
            image.save('source.png')
            ffmpeg('-i', 'source.png', '-pix_fmt', 'yuv420p', '-frames:v', '1', '-c:v', 'libaom-av1',
                   '-threads', '1', '-cpu-used', '8', '-still-picture', '1', 'print.avif')
            data = Path('print.avif').read_bytes()
        else:
            output = BytesIO()
            image.save(output, format=ext, quality=96)
            data = output.getvalue()
        files['/print.' + ext] = ('image/' + ext, data)
    if os.environ['BROWSER_MOVIE'] == '1':
        audio = []
        if os.environ['BROWSER_AUDIO'] == '1':
            # Switch pitch with the picture, so an unrelated beep or one
            # endlessly replayed buffer cannot satisfy the capture oracle.
            tones = ';'.join(f'sine=f={hz}:r=48000:d=1.5[a{i}]' for i, hz in enumerate(TONES))
            audio = ['-f', 'lavfi', '-i', tones + ';[a0][a1]concat=n=2:v=0:a=1',
                     '-ac', '2', '-c:a', 'aac', '-b:a', '128k']
        ffmpeg('-f', 'lavfi', '-i', f'color=c={MOVIE[0]}:s=160x96:r=4:d=3', *audio,
               '-vf', f"drawbox=c={MOVIE[1]}:t=fill:enable='gte(t,1.5)'", '-c:v', 'libx264',
               '-threads', '1', '-g', '1', '-movflags', '+faststart', 'movie.mp4')
        files['/movie.mp4'] = ('video/mp4', Path('movie.mp4').read_bytes())
        movie = b'''<!doctype html><title>Motion</title>
<style>body { margin: 0 } video { position: absolute; left: 32px; top: 112px }</style>
<video id="movie" muted autoplay loop width="160" height="96" src="/movie.mp4"></video>'''
        if audio:
            # Unmuted playback requires a user gesture.
            movie += b'''<script>
document.addEventListener('keydown', event => {
    if (event.key === 'p') {
        const player = document.getElementById('movie');
        player.muted = false;
        player.play();
    }
});
</script>'''
        files['/movie'] = ('text/html', movie)
    return files


class Handler(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def do_GET(self):
        self.server.paths.add(self.path)
        if self.path == '/stall':
            # Deliberately leave the initial response blocked until the
            # driver sees Escape take effect, well before TCP times out.
            self.server.resume.wait(20)
            return
        if self.path not in self.server.files:
            self.send_error(404)
            return
        kind, body = self.server.files[self.path]
        self.send_response(200)
        self.send_header('Content-Type', kind)
        self.send_header('Content-Length', str(len(body)))
        self.send_header('Cache-Control', 'no-store')
        self.send_header('Connection', 'close')
        self.end_headers()
        if self.path == '/movie.mp4' and not self.server.resume.is_set():
            # Require a decoded frame while a portion of mdat is outstanding.
            cut = len(body) * 3 // 4
            self.wfile.write(body[:cut])
            if not self.server.resume.wait(25):
                return
            body = body[cut:]
        self.wfile.write(body)

    def log_message(self, fmt, *args):
        print(self.server.server_port, fmt % args, flush=True)


def origin(port, files, cert=None):
    listener = ThreadingHTTPServer(('127.0.0.1', port), Handler)
    listener.paths = set()
    listener.resume = Event()
    listener.resume.set()
    listener.names = []
    listener.files = files
    if cert:
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(cert + '.pem', cert + '.key')
        tls.sni_callback = lambda sock, name, ctx: listener.names.append(name)
        listener.socket = tls.wrap_socket(listener.socket, server_side=True)
    return serving(listener)


@contextmanager
def notebook():
    files = {'/': ('text/html', HOME), '/notes.js': ('text/javascript', SCRIPT), '/notes.css': ('text/css', STYLE)}
    with dns_server(), origin(80, files) as http:
        yield http


@contextmanager
def site(media):
    secure = gallery_files(media)
    with notebook() as http, ExitStack() as stack:
        servers = {80: http}
        for port, cert in ((443, 'server'), (444, 'wrong'), (445, 'untrusted')):
            servers[port] = stack.enter_context(origin(port, secure, cert))
        yield servers


def check_site(origins):
    # Independent TLS client, only for testing the fixtures, never the VM run.
    assert socket.gethostbyname('host.test') == '10.0.2.2'
    ctx = ssl.create_default_context(cafile='ca.pem')
    ctx.maximum_version = ssl.TLSVersion.TLSv1_2
    for port, server in origins.items():
        for path, (mime, expected) in server.files.items():
            with socket.create_connection(server.server_address, timeout=3) as sock:
                try:
                    conn = ctx.wrap_socket(sock, server_hostname='host.test') if port != 80 else sock
                except ssl.SSLCertVerificationError as exc:
                    assert exc.verify_code == {444: 62, 445: 18}[port], exc
                    break
                with conn:
                    assert port in (80, 443)
                    conn.sendall(f'GET {path} HTTP/1.1\r\nHost: host.test\r\nConnection: close\r\n\r\n'.encode())
                    response = HTTPResponse(conn)
                    response.begin()
                    assert response.status == 200 and response.getheader('Content-Type') == mime
                    assert response.read() == expected
        if port != 80:
            assert server.names and set(server.names) == {'host.test'}
    assert not origins[444].paths and not origins[445].paths
    print('PASS: isolated HTTP, TLS 1.2, wrong SAN and unknown issuer fixtures')
