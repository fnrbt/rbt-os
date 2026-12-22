#!/usr/bin/env python3
"""Replay a --trace-jsonl capture into libfakegpu_model.so through its C ABI.

    python3 replay.py LIB.so TRACE.jsonl [--snapshot DIR] [--limit N]

The in-process counterpart of models/gpu/Core/Replay (which drives the F# model
directly): it implements fakegpu_host with ctypes (sparse guest RAM, a
hand-advanced clock, an irq counter), feeds every write / cfg_write / reset
into the ABI and compares each read / cfg_read with the recorded value.

Differences from Core/Replay, all forced by the ABI boundary:
  * DMA regions are fixed at create (one region covering guest RAM); dma_map /
    dma_unmap events are not replayed (no DmaMapChanged after start).
  * "run to the next vblank" is done by stepping the host clock: jump to the
    armed timer when there is one, else 50 us steps until PIPEFRAME moves.
  * Config reads the C device owns (std header < 0x40, MSI cap) are skipped.
  * GGTT pages for DSB pre-seeding come from a shadow of the PTE writes.
"""
import ctypes as C
import json
import os
import sys

LIB, TRACE = sys.argv[1], sys.argv[2]
SNAP = sys.argv[sys.argv.index("--snapshot") + 1] if "--snapshot" in sys.argv else None
LIMIT = int(sys.argv[sys.argv.index("--limit") + 1]) if "--limit" in sys.argv else None

ARGV = ["--width", "320", "--height", "200", "--size", "0x1000000", "--bar2-size", "0x10000000",
        "--vendor", "0x8086", "--device", "0x4680", "--probe-no-fb", "--i915-ack-forcewake",
        "--i915-virtual-edp", "--i915-scanout-sniff", "--pci-msi-cap", "--irq-msi-count", "1"]

RAM_TOP = 0x30000000
PAGE = 4096
GGTT_BASE, GGTT_SIZE = 0x800000, 0x800000
TIMING = set()
for p in range(4):
    TIMING |= {0x70000 + 0x1000 * p, 0x70040 + 0x1000 * p, 0x70044 + 0x1000 * p, 0x44408 + 0x10 * p}
TIMING |= {0x190010, 0x44200}


class Host:
    def __init__(self):
        self.pages = {}
        self.now = 0
        self.armed = -1
        self.irqs = 0

    def poke(self, addr, data):
        i = 0
        while i < len(data):
            a = addr + i
            po = a & (PAGE - 1)
            n = min(len(data) - i, PAGE - po)
            pg = self.pages.get(a >> 12)
            if pg is None:
                pg = self.pages[a >> 12] = bytearray(PAGE)
            pg[po:po + n] = data[i:i + n]
            i += n

    def peek(self, addr, length):
        out = bytearray(length)
        i = 0
        while i < length:
            a = addr + i
            po = a & (PAGE - 1)
            n = min(length - i, PAGE - po)
            pg = self.pages.get(a >> 12)
            if pg is not None:
                out[i:i + n] = pg[po:po + n]
            i += n
        return bytes(out)


H = Host()
DMA = C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_uint64, C.c_void_p, C.c_uint64)
IRQ = C.CFUNCTYPE(None, C.c_void_p, C.c_int)
NOW = C.CFUNCTYPE(C.c_int64, C.c_void_p)
ARM = C.CFUNCTYPE(None, C.c_void_p, C.c_int64)


@DMA
def dma_read(_o, addr, buf, n):
    if addr + n > RAM_TOP:
        return -1
    C.memmove(buf, H.peek(addr, n), n)
    return 0


@DMA
def dma_write(_o, addr, buf, n):
    if addr + n > RAM_TOP:
        return -1
    H.poke(addr, C.string_at(buf, n))
    return 0


@IRQ
def irq_raise(_o, _v):
    H.irqs += 1


@NOW
def clock_now(_o):
    return H.now


@ARM
def timer_arm(_o, due):
    H.armed = due


class HostStruct(C.Structure):
    _fields_ = [("opaque", C.c_void_p), ("dma_read", DMA), ("dma_write", DMA), ("irq_raise", IRQ),
                ("clock_now_ns", NOW), ("timer_arm", ARM), ("ram_region_count", C.c_int),
                ("ram_region_start", C.POINTER(C.c_uint64)), ("ram_region_size", C.POINTER(C.c_uint64))]


lib = C.CDLL(LIB)
lib.fakegpu_create.restype = C.c_void_p
lib.fakegpu_create.argtypes = [C.POINTER(HostStruct), C.c_int, C.POINTER(C.c_char_p)]
for name in ["destroy", "start", "stop", "on_timer", "reset"]:
    getattr(lib, "fakegpu_" + name).argtypes = [C.c_void_p]
lib.fakegpu_passed.argtypes = [C.c_void_p]
lib.fakegpu_bar_read.argtypes = [C.c_void_p, C.c_int, C.c_uint64, C.c_void_p, C.c_uint32]
lib.fakegpu_bar_write.argtypes = [C.c_void_p, C.c_int, C.c_uint64, C.c_char_p, C.c_uint32]
lib.fakegpu_config_read.argtypes = [C.c_void_p, C.c_uint32, C.c_uint32, C.POINTER(C.c_uint32)]
lib.fakegpu_config_write.argtypes = [C.c_void_p, C.c_uint32, C.c_uint32, C.c_uint32]

starts = (C.c_uint64 * 1)(0)
sizes = (C.c_uint64 * 1)(RAM_TOP)
host = HostStruct(None, dma_read, dma_write, irq_raise, clock_now, timer_arm, 1, starts, sizes)
argv = (C.c_char_p * len(ARGV))(*[a.encode() for a in ARGV])

# model stderr -> file (keeps the report readable)
logpath = os.path.join(os.environ.get("TMPDIR", "."), "replay_model.log")
saved = os.dup(2)
fd = os.open(logpath, os.O_CREAT | os.O_TRUNC | os.O_WRONLY, 0o644)
os.dup2(fd, 2)
os.close(fd)
M = lib.fakegpu_create(C.byref(host), len(ARGV), argv)
if not M:
    os.dup2(saved, 2)
    sys.exit("fakegpu_create failed, see " + logpath)
lib.fakegpu_start(M)

rbuf = C.create_string_buffer(64 * 1024)


def bar_read(region, off, n):
    lib.fakegpu_bar_read(M, region, off, rbuf, n)
    return rbuf.raw[:n]


def r32(off):
    return int.from_bytes(bar_read(0, off, 4), "little")


def fire():
    if H.armed >= 0:
        H.now = max(H.now, H.armed)
        lib.fakegpu_on_timer(M)


def run_to_next_vblank():
    pipes = [p for p in range(4) if r32(0x70008 + 0x1000 * p) & (1 << 30)]
    if not pipes:
        return
    f0 = [r32(0x70040 + 0x1000 * p) for p in pipes]
    step = 50_000
    for _ in range(2000):
        if 0 <= H.armed <= H.now + step:
            fire()
        else:
            H.now += step
        if [r32(0x70040 + 0x1000 * p) for p in pipes] != f0:
            return


ggtt = bytearray(GGTT_SIZE)


def ggtt_lookup(page):
    pte = int.from_bytes(ggtt[page * 8:page * 8 + 8], "little")
    if pte & 1 and not pte & 2:
        return pte & 0x00003FFFFFFFF000
    return None


seeded = False


def seed_snapshot():
    global seeded
    if SNAP is None or seeded:
        return
    seeded = True
    snap = json.load(open(os.path.join(SNAP, "snapshot.json")))
    blob = open(os.path.join(SNAP, snap["pages_file"]), "rb").read()
    ps = snap["page_size"]
    for i, phys in enumerate(snap["pages_phys"]):
        H.poke(phys, blob[i * ps:(i + 1) * ps])
    g = {int(k): v for k, v in snap["ggtt"].items()}
    for pl in snap["planes"]:
        if "scanout_file" in pl:
            data = open(os.path.join(SNAP, pl["scanout_file"]), "rb").read()
            surf = pl["surf"] & 0xFFFFF000
            k = 0
            while k < len(data):
                ga = surf + k
                n = min(4096 - ga % 4096, len(data) - k)
                if ga // 4096 in g:
                    H.poke(g[ga // 4096] + ga % 4096, data[k:k + n])
                k += n
    for d in snap.get("ram_dumps", []):
        if "file" in d:
            H.poke(d["ram"], open(os.path.join(SNAP, d["file"]), "rb").read())
        elif "data" in d:
            H.poke(d["ram"], bytes.fromhex(d["data"]))


events = []
with open(TRACE) as f:
    for i, line in enumerate(f):
        if LIMIT is not None and i >= LIMIT:
            break
        events.append(json.loads(line))

reads = matched = timing_mis = other_mis = cfg_skipped = 0
mis_by_reg = {}
model_irqs = last_irq = 0
ticks = followups = 0
finish = None
cv = C.c_uint32()

for idx, e in enumerate(events):
    ev = e["ev"]
    if ev == "reset":
        lib.fakegpu_reset(M)
    elif ev in ("write", "cfg_write"):
        data = bytes.fromhex(e["val"])
        region, off = e["region"], e["off"]
        j = idx + 1
        while j < len(events) and events[j]["ev"] in ("dsb_exec", "dsb_gosub", "dsb_mmio", "irq", "vblank", "sample"):
            ej = events[j]
            if ej["ev"] in ("dsb_exec", "dsb_gosub"):
                b = bytes.fromhex(ej["data"])
                for k in range(len(b)):
                    ga = ej["head"] + k
                    phys = ggtt_lookup(ga // 4096)
                    if phys is not None:
                        H.poke(phys + ga % 4096, b[k:k + 1])
            j += 1
        if ev == "write":
            lib.fakegpu_bar_write(M, region, off, data, len(data))
            if region == 0 and off + len(data) > GGTT_BASE and off < GGTT_BASE + GGTT_SIZE:
                for k, byte in enumerate(data):
                    o = off + k - GGTT_BASE
                    if 0 <= o < GGTT_SIZE:
                        ggtt[o] = byte
        else:
            o = 0
            while o < len(data):
                n = min(4, len(data) - o)
                lib.fakegpu_config_write(M, off + o, n, int.from_bytes(data[o:o + n], "little"))
                o += n
        model_irqs += H.irqs - last_irq
        last_irq = H.irqs
    elif ev in ("read", "cfg_read"):
        region, off, n = e["region"], e["off"], e["len"]
        if ev == "read":
            got = bar_read(region, off, n)
        else:
            if n > 4 or lib.fakegpu_config_read(M, off, n, C.byref(cv)) != 1:
                cfg_skipped += 1
                continue
            got = cv.value.to_bytes(4, "little")[:n]
        reads += 1
        if "val" not in e or got.hex() == e["val"]:
            matched += 1
        else:
            timing = region == 0 and off in TIMING
            if timing:
                timing_mis += 1
            else:
                other_mis += 1
            key = (timing, region, off, n)
            ex = mis_by_reg.setdefault(key, [])
            if len(ex) < 3:
                ex.append("seq=%d exp=%s got=%s" % (e["seq"], e["val"], got.hex()))
    elif ev == "vblank":
        pipe = e["pipe"]
        prev = events[idx - 1] if idx > 0 else None
        if not (prev and prev["ev"] == "vblank" and prev["pipe"] < pipe):
            run_to_next_vblank()
            ticks += 1
            model_irqs += H.irqs - last_irq
            last_irq = H.irqs
    elif ev == "irq":
        if model_irqs > 0:
            model_irqs -= 1
        else:
            run_to_next_vblank()
            followups += 1
            model_irqs += H.irqs - last_irq
            last_irq = H.irqs
            if model_irqs > 0:
                model_irqs -= 1
    elif ev == "sample":
        if e.get("reason") == "finish":
            seed_snapshot()
    elif ev == "finish":
        seed_snapshot()
        finish = e

seed_snapshot()
lib.fakegpu_stop(M)
passed = lib.fakegpu_passed(M)
lib.fakegpu_destroy(M)
os.dup2(saved, 2)

log = open(logpath).read().splitlines()
print("trace: %s (%d events)" % (TRACE, len(events)))
print("irq: model=%d ticks=%d followups=%d" % (H.irqs, ticks, followups))
print("reads: %d compared (%d cfg reads owned by the C device skipped), %d match (%.2f%%)"
      % (reads, cfg_skipped, matched, 100.0 * matched / max(1, reads)))
print("  non-timing mismatches: %d" % other_mis)
print("  timing-dependent mismatches: %d" % timing_mis)
for (timing, region, off, n), ex in sorted(mis_by_reg.items()):
    if not timing:
        print("  NON-TIMING %s+0x%x len=%d" % ("cfg" if region == 7 else "bar%d" % region, off, n))
        for x in ex:
            print("      " + x)
verdict = [l for l in log if " saw_flush=" in l]
print("model: " + (verdict[-1] if verdict else "-"))
if finish:
    print("trace finish: " + json.dumps(finish))
    exp = finish["checksum"]
    print("checksum: %s" % ("REPRODUCED" if verdict and ("checksum=" + exp) in verdict[-1] else "DIFFERENT"))
print("passed=%d  (model log: %s)" % (passed, logpath))
sys.exit(0 if other_mis == 0 else 1)
