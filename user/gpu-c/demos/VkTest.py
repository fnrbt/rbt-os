#!/usr/bin/env python3
"""Host x64 differential gate: python3 -B VkTest.py OUT [--native-only] [--demo NAME]"""
import argparse
import ctypes as C
import hashlib
import os
import pathlib
import subprocess
import sys

LIBDIR = pathlib.Path("/usr/lib/x86_64-linux-gnu")
DEMOS = {"vk_3d_demo": (320, 240, (0, 0)), "vkcube": (512, 384, (0, 7, 31))}
TRIANGLE = {(10, 10): (15, 23, 41), (160, 120): (255, 64, 64),
            (100, 70): (255, 64, 64), (80, 190): (0, 230, 166)}
GUARD = b"\xa7" * 64
TIMEOUT = 180


def need(ok, message):
    if not ok:
        raise RuntimeError(message)


class Guarded:
    """64-byte-aligned buffer with a canary on each side."""
    def __init__(self, size, fill):
        self.raw, self.size = (C.c_ubyte * (size + 192))(), size
        self.at = (C.addressof(self.raw) + 127) & ~63
        C.memset(self.at, fill, size)
        for guard in (self.at - 64, self.at + size):
            C.memmove(guard, GUARD, 64)

    def check(self, what):
        for side, guard in (("before", self.at - 64), ("after", self.at + self.size)):
            need(C.string_at(guard, 64) == GUARD, f"{what}: canary {side} buffer overwritten")


def rgb(data, width, x, y):
    b, g, r = data[(y * width + x) * 4:][:3]
    return r, g, b


def validate(demo, data, width, height, what):
    if demo == "vk_3d_demo":
        for (x, y), want in TRIANGLE.items():
            got = rgb(data, width, x, y)
            need(all(abs(a - b) <= 4 for a, b in zip(got, want)),
                 f"{what}: pixel {x},{y} is {got}, expected {want} +/-4")
        return
    clear = (51, 51, 51)
    need(rgb(data, width, 0, 0) == clear, f"{what}: corner is {rgb(data, width, 0, 0)}, expected {clear}")
    middle = [rgb(data, width, x, y) for y in range(height // 2 - 64, height // 2 + 64)
              for x in range(width // 2 - 64, width // 2 + 64)]
    covered, colors = sum(p != clear for p in middle), len(set(middle))
    # Untextured flat faces would give only a handful of colors.
    need(covered * 2 > len(middle) and colors >= 32,
         f"{what}: interior not textured (covered={covered}/{len(middle)}, colors={colors})")


def capture(out, demo, leg):
    width, height, frames = DEMOS[demo]
    call = C.CDLL(str(out / f"{demo}.capture.so")).rbt_demo_capture
    call.argtypes, call.restype = [C.c_int64] * 4, C.c_int64
    seen = {}
    for index, frame in enumerate(frames):
        what = f"{demo}.{leg}.{frame}"
        # Poison differs per leg and run, so unwritten pixels cannot compare equal.
        poison = (0x5A if leg == "rbt" else 0xA5) ^ index
        scratch, dst = Guarded(8192, 0), Guarded(width * height * 4, poison)
        status = call(scratch.at, frame, dst.at, dst.size)
        scratch.check(f"{what} scratch")
        dst.check(f"{what} output")
        need(status == 0, f"{what}: rbt_demo_capture returned {status}")
        data = C.string_at(dst.at, dst.size)
        (out / f"{what}.bgra").write_bytes(data)
        print(f"{what} run={index} sha256={hashlib.sha256(data).hexdigest()}", flush=True)
        validate(demo, data, width, height, what)
        need(seen.setdefault(frame, data) == data, f"{what}: repeated capture is not deterministic")
    need(len(set(seen.values())) == len(seen), f"{demo}.{leg}: animation frames are not distinct")


def check_native_mapping():
    lines = pathlib.Path("/proc/self/maps").read_text().splitlines()
    paths = {f[5] for f in (line.split(None, 5) for line in lines) if len(f) == 6}
    vulkan = {p for p in paths if os.path.basename(p).startswith("libvulkan.so")}
    need({os.path.realpath(p) for p in vulkan} == {os.path.realpath(LIBDIR / "libvulkan.so.1")},
         f"native leg mapped unexpected Vulkan loader: {sorted(vulkan)}")
    rbt = sorted(p for p in paths if os.path.basename(p).startswith("librbt"))
    need(not rbt, f"native leg mapped RBT libraries: {rbt}")


def child(out, demo, leg):
    if leg == "native":
        capture(out, demo, leg)
        check_native_mapping()
        return
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "environments/posix/vulkan"))
    import probe
    provider = probe.Provider()
    try:
        probe.bind(out, provider)
        capture(out, demo, leg)
        probe.check_mapping(out / "libvulkan.so.1")
        provider.finish()
    finally:
        provider.abort()


def run_leg(out, demo, leg):
    env = {k: v for k, v in os.environ.items() if not k.startswith("LD_")}
    env.setdefault("VK_DRIVER_FILES", "/usr/share/vulkan/icd.d/intel_icd.json")
    if leg == "rbt":
        env.update(LD_LIBRARY_PATH=str(out), RBT_VULKAN="1")
    subprocess.run([sys.executable, "-B", __file__, str(out), "--demo", demo, "--leg", leg],
                   env=env, check=True, timeout=TIMEOUT)


def same(out, demo, frame):
    width = DEMOS[demo][0]
    a, b = ((out / f"{demo}.{leg}.{frame}.bgra").read_bytes() for leg in ("native", "rbt"))
    if a == b:
        print(f"{demo}.{frame}: identical ({len(a)} bytes)")
        return True
    need(len(a) == len(b), f"{demo}.{frame}: sizes differ, native={len(a)} rbt={len(b)}")
    diff = [i for i in range(len(a)) if a[i] != b[i]]
    pixels = sorted({i // 4 for i in diff})
    print(f"{demo}.{frame}: MISMATCH pixels={len(pixels)} channels={len(diff)} "
          f"max_delta={max(abs(a[i] - b[i]) for i in diff)}")
    for p in pixels[:8]:
        print(f"  {p % width},{p // width} BGRA native={tuple(a[p*4:p*4+4])} rbt={tuple(b[p*4:p*4+4])}")
    return False


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("out", type=pathlib.Path)
    parser.add_argument("--native-only", action="store_true")
    parser.add_argument("--demo", choices=DEMOS)
    parser.add_argument("--leg", choices=("native", "rbt"), help=argparse.SUPPRESS)
    args = parser.parse_args()
    out = args.out.resolve()
    if args.leg:
        return child(out, args.demo, args.leg)
    if not args.native_only:
        for name in ("libvulkan.so.1", "librbt_posix.so.1"):
            need((out / name).is_file(), f"missing {out / name}")
        for name in ("RBT_GPU_SRC", "RBT_GPU_WORKER"):
            need(os.environ.get(name), f"{name} must be set")
    ok = True
    for demo in [args.demo] if args.demo else DEMOS:
        subprocess.run(["ld", "-shared", "-Bsymbolic", "-z", "defs", "-z", "noexecstack",
                        "-o", str(out / f"{demo}.capture.so"), str(out / f"{demo}.capture.o"),
                        f"-L{LIBDIR}", "-l:libvulkan.so.1"], check=True, timeout=TIMEOUT)
        run_leg(out, demo, "native")
        if not args.native_only:
            run_leg(out, demo, "rbt")
            for frame in dict.fromkeys(DEMOS[demo][2]):
                ok &= same(out, demo, frame)
    need(ok, "native and RBT frames differ")
    print("PASS (native only)" if args.native_only else "PASS (native == RBT)")


if __name__ == "__main__":
    main()
