#!/usr/bin/env python3
"""Host-side TCP peer for the Wi-Fi bulk tests (reached from the guest as 10.0.2.2:PORT
through QEMU user-net). First byte selects the test:
  R  send RX_BYTES zero bytes to the guest, then close (guest counts them)
  T  read TX_BYTES from the guest, reply with the count received, then close
  E  echo four request bytes, then close
  D  echo after an idle interval so downlink must wake a dozing station
  C  read 4-byte LE byte count, stream deterministic pattern, append 4-byte LE Adler-32
"""
import socket, struct, sys, threading, time, zlib

port, log = int(sys.argv[1]), sys.argv[2]
RX_BYTES, TX_BYTES = 4_000_000, 2_000_000
MAX_CSUM_BYTES = 100 * 1024 * 1024
CSUM_BLOCK = bytes(((i ^ (i >> 8)) & 0xFF) for i in range(65536))

def serve(c):
    with c:
        c.settimeout(150)
        try:
            op = c.recv(1)
            if op == b"R":
                buf = bytes(65536); left = RX_BYTES
                while left:
                    n = c.send(buf[:min(left, len(buf))]); left -= n
                msg = f"R sent {RX_BYTES}"
            elif op == b"T":
                got = 0
                while got < TX_BYTES:
                    d = c.recv(65536)
                    if not d: break
                    got += len(d)
                c.sendall(str(got).encode())
                msg = f"T received {got}"
            elif op in (b"E", b"D"):
                data = bytearray()
                while len(data) < 4:
                    chunk = c.recv(4 - len(data))
                    if not chunk:
                        raise IOError("short echo request")
                    data.extend(chunk)
                if op == b"D":
                    time.sleep(0.6)
                c.sendall(data)
                msg = f"{op.decode()} echoed {data.hex()}"
            elif op == b"C":
                hdr = bytearray()
                while len(hdr) < 4:
                    chunk = c.recv(4 - len(hdr))
                    if not chunk:
                        raise IOError("short bulk length header")
                    hdr.extend(chunk)
                total = struct.unpack("<I", hdr)[0]
                if total == 0 or total > MAX_CSUM_BYTES:
                    raise IOError(f"invalid bulk length {total}")
                left = total
                adler = 1
                while left:
                    n = min(left, len(CSUM_BLOCK))
                    chunk = CSUM_BLOCK if n == len(CSUM_BLOCK) else CSUM_BLOCK[:n]
                    adler = zlib.adler32(chunk, adler)
                    c.sendall(chunk)
                    left -= n
                adler &= 0xFFFFFFFF
                c.sendall(struct.pack("<I", adler))
                msg = f"C sent {total} adler32=0x{adler:08x}"
            else:
                msg = f"bad op {op!r}"
        except OSError as e:
            msg = f"error {e}"
        with open(log, "a") as f: f.write(msg + "\n")

s = socket.socket(); s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
s.bind(("127.0.0.1", port)); s.listen(4)
if port == 0:
    print(s.getsockname()[1], flush=True)
while True:
    c, _ = s.accept()
    threading.Thread(target=serve, args=(c,), daemon=True).start()
