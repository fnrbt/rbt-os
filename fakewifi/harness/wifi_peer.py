#!/usr/bin/env python3
"""Host-side TCP peer for the Wi-Fi bulk tests (reached from the guest as 10.0.2.2:PORT
through QEMU user-net). First byte selects the test:
  R  send RX_BYTES zero bytes to the guest, then close (guest counts them)
  T  read TX_BYTES from the guest, reply with the count received, then close
  E  echo four request bytes, then close
  D  echo after an idle interval so downlink must wake a dozing station
  C  read 4-byte LE byte count, stream deterministic pattern, append 4-byte LE Adler-32
  U  read 4-byte LE byte count, receive deterministic pattern + 4-byte LE Adler-32,
     reply with 8-byte LE (status_u32, server_adler32_u32) where status 0 = exact match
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
            elif op == b"U":
                hdr = bytearray()
                while len(hdr) < 4:
                    chunk = c.recv(4 - len(hdr))
                    if not chunk:
                        raise IOError("short upload length header")
                    hdr.extend(chunk)
                total = struct.unpack("<I", hdr)[0]
                if total == 0 or total > MAX_CSUM_BYTES:
                    raise IOError(f"invalid upload length {total}")
                got = 0
                adler = 1
                bad_offset = -1
                short_read = False
                while got < total:
                    chunk = c.recv(min(total - got, 65536))
                    if not chunk:
                        short_read = True
                        break
                    adler = zlib.adler32(chunk, adler)
                    if bad_offset < 0:
                        off = 0
                        clen = len(chunk)
                        while off < clen:
                            start = (got + off) & 0xFFFF
                            take = min(clen - off, len(CSUM_BLOCK) - start)
                            if chunk[off:off + take] != CSUM_BLOCK[start:start + take]:
                                for i in range(take):
                                    if chunk[off + i] != CSUM_BLOCK[start + i]:
                                        bad_offset = got + off + i
                                        break
                                break
                            off += take
                    got += len(chunk)
                cli_adler = 0
                if not short_read:
                    tr = bytearray()
                    while len(tr) < 4:
                        chunk = c.recv(4 - len(tr))
                        if not chunk:
                            short_read = True
                            break
                        tr.extend(chunk)
                    if not short_read:
                        cli_adler = struct.unpack("<I", tr)[0]
                adler &= 0xFFFFFFFF
                if short_read or got != total:
                    status = 3
                elif bad_offset >= 0:
                    status = 1
                elif adler != cli_adler:
                    status = 2
                else:
                    status = 0
                c.sendall(struct.pack("<II", status, adler))
                msg = f"U recv {got}/{total} adler32=0x{adler:08x} cli=0x{cli_adler:08x} status={status} bad={bad_offset}"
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
