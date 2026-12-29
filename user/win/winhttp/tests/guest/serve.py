#!/usr/bin/env python3
"""The peer of probe.exe: one fixed response to GET /proof, on loopback only.

  serve.py             http://web.test:18881/proof on 127.0.0.1:18881
  serve.py CERT KEY    https://web.test:18882/proof on 127.0.0.1:18882

CERT is a PEM chain for web.test, leaf first, and KEY its PEM private key.
Any other path or Host gets 404. Runs until interrupted.
"""
import http.server
import socketserver
import ssl
import sys

# As in probe.c.
BODY = bytes((i * 31 + (i >> 8) * 17 + 7) & 0xFF for i in range(5003))


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    timeout = 10

    def do_GET(self):
        host = f"web.test:{self.server.server_address[1]}"
        found = self.path == "/proof" and self.headers.get_all("Host") == [host]
        body = BODY if found else b"not found\n"
        self.log_request(200 if found else 404, len(body))
        # Unlike send_response, this adds no Server or Date header.
        self.send_response_only(200 if found else 404)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(body)


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


def main():
    if len(sys.argv) not in (1, 3):
        sys.exit("usage: serve.py [CERT KEY]")
    tls = len(sys.argv) == 3
    context = None
    if tls:
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(sys.argv[1], sys.argv[2])
    with Server(("127.0.0.1", 18882 if tls else 18881), Handler) as server:
        if context:
            # Handshake on first read, in the connection's own thread.
            server.socket = context.wrap_socket(server.socket, server_side=True, do_handshake_on_connect=False)
        print(f"listening on 127.0.0.1:{server.server_address[1]}", flush=True)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pass


if __name__ == "__main__":
    main()
