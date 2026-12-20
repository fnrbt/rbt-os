"""Run the freestanding ring-3 ELF as a Linux process, with the same RBM1 grants."""
import mmap
import os
from pathlib import Path
import struct
import subprocess
import sys

work = Path(sys.argv[1])
elf = work / 'decoder.elf'
OUTPUT = 4096
INPUT = OUTPUT + (64 << 20)


def exercise(source, run):
    data = (work / source).read_bytes()
    fd = os.memfd_create('rbt-media')
    if fd != 3:
        os.dup2(fd, 3)
        os.close(fd)
    os.ftruncate(3, INPUT + len(data))
    with mmap.mmap(3, 0) as shm, subprocess.Popen([elf], stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, pass_fds=(3,)) as worker:
        os.close(3)
        shm[INPUT:] = data

        def step(op, flags=0, pts=0, size=None):
            if size is None:
                size = len(data) if op <= 2 else 0
            struct.pack_into('<IIIIq', shm, 0, 0x314d4252, op, size, flags, pts)
            worker.stdin.write(b'\1')
            worker.stdin.flush()
            assert worker.stdout.read(1) == b'\1', (source, op, worker.poll())
            return struct.unpack_from('<iIIIIIqq', shm, 32)

        run(step, shm)
        worker.stdin.close()
        assert worker.wait(timeout=2) == 0 and worker.stdout.read() == b''
        assert shm[INPUT:] == data


def image(step, shm):
    result = step(1, 1)
    assert result[:4] == (1, 64 * 48 * 4, 64, 48), result
    for pos in (OUTPUT, OUTPUT + 4096, OUTPUT + result[1] - 4):
        b, g, r, a = shm[pos:pos+4]
        assert b < 16 and g < 16 and r >= 240 and a == 255, (b, g, r, a)


def movie(step, shm):
    result = step(2, 3)
    assert result[0] == 0 and result[4] == 3 and result[7] == 500000, result
    video = []
    samples = 0
    audible = False
    for _ in range(64):
        status, size, w, h, _, n, pts, _ = step(3)
        if status == 3:
            break
        if status == 1:
            assert (w, h, size) == (64, 48, 64 * 48 * 4)
            assert shm[OUTPUT+3] == 255
            video.append(pts)
        else:
            assert status == 2 and n > 0 and size == n * 4, (status, n, size)
            samples += n
            audible |= any(shm[OUTPUT:OUTPUT+size])
    else:
        raise AssertionError('missing EOF')
    assert video == [0, 125000, 250000, 375000], video
    assert audible and 23000 <= samples < 26000, samples
    assert step(4)[0] == 0 and step(3)[0] in (1, 2)
    assert step(5)[0] == 0 and step(3)[0] < 0

    # Stop while the demuxer still needs its file signature. Resume that
    # OPEN, then pull video-only frames as further input becomes available.
    data = shm[INPUT:]
    shm[INPUT+5:] = bytes(len(data)-5)
    result = step(2, 9, size=5)
    assert result[0] == 4, result
    size = 5
    op = 2
    streamed = []
    for _ in range(64):
        end = min(size + 653, len(data))
        shm[INPUT+size:INPUT+end] = data[size:end]
        size = end
        result = step(op, 9 if size < len(data) else 1, size=size)
        if result[0] == 4:
            assert size < len(data)
        elif op == 2:
            assert result[0] == 0 and result[4] == 1, result
            op = 3
        elif result[0] == 3:
            break
        else:
            assert result[0] == 1, result
            streamed.append(result[6])
    assert streamed == video and size == len(data) and result[0] == 3, streamed
    assert step(5)[0] == 0 and step(2, 1)[0] == 0 and step(4, pts=250000)[0] == 0
    result = step(3)
    assert result[0] == 1 and result[6] == 250000, result


# Keep the ELF layout intact and replace only the entry instruction. The OS
# must dispatch it, contain #UD, and still decode both subsequent grants.
raw = bytearray(elf.read_bytes())
entry, = struct.unpack_from('<Q', raw, 24)
off, va = struct.unpack_from('<QQ', raw, 64 + 8)
start = off + entry - va
assert 0 <= start <= len(raw) - 2
raw[start:start+2] = b'\x0f\x0b'
(work / 'fault.elf').write_bytes(raw)

# Feed the actual program headers to the native F# loader, including sparse
# BSS. Exercise rejected W+X, misalignment, file overrun and width overflow.
header = ';'.join(f'{b}uy' for b in raw[:64 + 3 * 56])
(work / 'Loader.fs').write_text(f'''module Loader
open MediaProtocol
let main () =
    let h = [|{header}|]
    let rejected i byte =
        let old = h.[i]
        h.[i] <- byte
        let none = Option.isNone (parse h {len(raw)})
        h.[i] <- old
        none
    match parse h {len(raw)} with
    | Some x when find x x.Entry = 0 && find x (x.Loads.[2].Finish - 1L) = 2 && find x mapping = -1 &&
                  rejected 68 7uy && rejected (64+56+16) 1uy && rejected (64+39) 127uy &&
                  rejected (64+112+47) 127uy && rejected 31 1uy &&
                  validFrame 1 1 12288 64 48 0 && validFrame 2 2 4096 0 0 1024 &&
                  not (validFrame 1 1 4 65537 65537 0) && not (validFrame 1 1 4 1 2 0) &&
                  not (validFrame 1 1 4 1073741825 1 0) &&
                  not (validFrame 1 2 4 0 0 1) && not (validFrame 2 2 8 0 0 1) &&
                  not (validFrame 1 1 67108868 16777217 1 0) -> 42
    | _ -> 0
''')
exercise('red.avif', image)
exercise('movie.mp4', movie)
