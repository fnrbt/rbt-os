#!/usr/bin/env python3
"""Host TCP peer for the igc bulk test.  Protocol per connection: the guest
sends a 16-hex-digit length L then L bytes; the peer answers with L bytes
(the received data XOR 0x5A, so each direction carries different content) and
closes.  One log line per connection with both SHA-256 digests."""
import hashlib, socket, sys, time

port, logpath = int(sys.argv[1]), sys.argv[2]
host = sys.argv[3] if len(sys.argv) > 3 else "127.0.0.1"
srv = socket.socket()
srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
srv.bind((host, port))
srv.listen(4)
log = open(logpath, "a", buffering=1)
log.write(f"listening {host}:{srv.getsockname()[1]}\n")
tbl = bytes(b ^ 0x5A for b in range(256))
n = 0
while True:
    c, _ = srv.accept()
    c.settimeout(60)
    t0 = time.time()
    try:
        hdr = b""
        while len(hdr) < 16:
            d = c.recv(16 - len(hdr))
            if not d: raise EOFError("eof in header")
            hdr += d
        # Local HTTP availability probes can hit the ephemeral listener.
        # They aren't guest transfers; keep malformed bulk frames fatal.
        if hdr.startswith(b"GET / HTTP/"):
            continue
        want = int(hdr, 16)
        buf = bytearray()
        while len(buf) < want:
            d = c.recv(min(1 << 20, want - len(buf)))
            if not d: raise EOFError(f"eof after {len(buf)}")
            buf += d
        out = bytes(buf).translate(tbl)
        c.sendall(out)
        c.shutdown(socket.SHUT_WR)
        n += 1
        log.write(f"conn {n} len {want} recv_sha {hashlib.sha256(buf).hexdigest()} "
                  f"sent_sha {hashlib.sha256(out).hexdigest()} host_s {time.time()-t0:.1f}\n")
    except Exception as e:
        n += 1
        log.write(f"conn {n} error {e!r}\n")
    finally:
        c.close()
