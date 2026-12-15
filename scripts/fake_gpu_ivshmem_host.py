#!/usr/bin/env python3
import argparse
import mmap
import os
import struct
import time


MAGIC = 0x46534750
VERSION = 1
REG_MAGIC = 0x00
REG_VERSION = 0x04
REG_FB_BASE = 0x10
REG_FB_SIZE = 0x18
REG_WIDTH = 0x20
REG_HEIGHT = 0x24
REG_STRIDE = 0x28
REG_FORMAT = 0x2C
REG_CONTROL = 0x30
REG_FLUSH_X = 0x40
REG_FLUSH_Y = 0x44
REG_FLUSH_W = 0x48
REG_FLUSH_H = 0x4C
REG_FLUSH_CMD = 0x50
FB_OFFSET = 0x1000


def u32(buf, off):
    return struct.unpack_from("<I", buf, off)[0]


def put_u32(buf, off, value):
    struct.pack_into("<I", buf, off, value & 0xFFFFFFFF)


def put_u64(buf, off, value):
    struct.pack_into("<Q", buf, off, value & 0xFFFFFFFFFFFFFFFF)


def sample_checksum(buf, start, length):
    end = start + length
    step = max(4, length // 4096)
    step -= step % 4
    if step <= 0:
        step = 4
    total = 0
    nonzero = 0
    off = start
    while off + 4 <= end:
        value = u32(buf, off)
        total = (total + value) & 0xFFFFFFFF
        if value != 0:
            nonzero += 1
        off += step
    return total, nonzero


def write_ppm(path, buf, width, height, stride):
    with open(path, "wb") as out:
        out.write(f"P6\n{width} {height}\n255\n".encode("ascii"))
        for y in range(height):
            row = FB_OFFSET + y * stride
            for x in range(width):
                value = u32(buf, row + x * 4)
                out.write(bytes([(value >> 16) & 0xFF, (value >> 8) & 0xFF, value & 0xFF]))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--path", required=True)
    parser.add_argument("--width", type=int, default=320)
    parser.add_argument("--height", type=int, default=200)
    parser.add_argument("--size", type=int, default=16 * 1024 * 1024)
    parser.add_argument("--timeout", type=float, default=30.0)
    parser.add_argument("--proof")
    parser.add_argument("--ppm")
    parser.add_argument("--require-flush", action="store_true")
    args = parser.parse_args()

    stride = args.width * 4
    fb_size = stride * args.height
    if FB_OFFSET + fb_size > args.size:
        raise SystemExit("framebuffer does not fit in shared memory")

    fd = os.open(args.path, os.O_RDWR | os.O_CREAT)
    try:
        os.ftruncate(fd, args.size)
        with mmap.mmap(fd, args.size, mmap.MAP_SHARED, mmap.PROT_READ | mmap.PROT_WRITE) as mem:
            mem[:] = b"\x00" * args.size
            put_u32(mem, REG_MAGIC, MAGIC)
            put_u32(mem, REG_VERSION, VERSION)
            put_u64(mem, REG_FB_BASE, 0)
            put_u64(mem, REG_FB_SIZE, fb_size)
            put_u32(mem, REG_WIDTH, args.width)
            put_u32(mem, REG_HEIGHT, args.height)
            put_u32(mem, REG_STRIDE, stride)
            put_u32(mem, REG_FORMAT, 1)
            put_u32(mem, REG_CONTROL, 1)
            mem.flush()

            print(f"[host-fakegpu] initialized {args.path} {args.width}x{args.height}")
            deadline = time.monotonic() + args.timeout
            last_flush = 0
            saw_flush = False
            saw_pixels = False
            last_checksum = 0
            last_nonzero = 0

            while time.monotonic() < deadline:
                flush_cmd = u32(mem, REG_FLUSH_CMD)
                if flush_cmd != 0 and flush_cmd != last_flush:
                    x = u32(mem, REG_FLUSH_X)
                    y = u32(mem, REG_FLUSH_Y)
                    w = u32(mem, REG_FLUSH_W)
                    h = u32(mem, REG_FLUSH_H)
                    print(f"[host-fakegpu] flush cmd={flush_cmd} rect={x},{y} {w}x{h}")
                    last_flush = flush_cmd
                    saw_flush = True

                checksum, nonzero = sample_checksum(mem, FB_OFFSET, fb_size)
                if nonzero > 0:
                    saw_pixels = True
                    last_checksum = checksum
                    last_nonzero = nonzero
                    if saw_flush:
                        break
                time.sleep(0.05)

            if args.proof:
                with open(args.proof, "w", encoding="utf-8") as proof:
                    proof.write(f"saw_flush={int(saw_flush)}\n")
                    proof.write(f"saw_pixels={int(saw_pixels)}\n")
                    proof.write(f"checksum=0x{last_checksum:08x}\n")
                    proof.write(f"nonzero_samples={last_nonzero}\n")

            if saw_pixels and (saw_flush or not args.require_flush):
                if args.ppm:
                    write_ppm(args.ppm, mem, args.width, args.height, stride)
                print(f"[host-fakegpu] PASS checksum=0x{last_checksum:08x} samples={last_nonzero}")
                return 0

            print(f"[host-fakegpu] FAIL saw_flush={saw_flush} saw_pixels={saw_pixels}")
            return 1
    finally:
        os.close(fd)


if __name__ == "__main__":
    raise SystemExit(main())
