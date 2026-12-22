#!/usr/bin/env python3
"""Load libfakexhci.so the way fsc-pci-model does (dlopen, C callbacks) and
run it far enough to see DMA, the timer and an MSI-X message cross the ABI.
usage: native_abi.py [LIB]"""
import ctypes as C
import os
import struct
import sys

lib = C.CDLL(sys.argv[1] if len(sys.argv) > 1 else
             os.path.join(os.path.dirname(os.path.abspath(__file__)), "../Native/out/libfakexhci.so"))
P, U8, U16, U32, U64, I32, I64 = C.c_void_p, C.c_uint8, C.c_uint16, C.c_uint32, C.c_uint64, C.c_int, C.c_int64
RAM = bytearray(1 << 20)
now, armed, irqs, logs, fails = [10**9], [-1], [], [], []

DMA = C.CFUNCTYPE(I32, P, U64, P, U64)
RAISE = C.CFUNCTYPE(None, P, I32)
CLOCK = C.CFUNCTYPE(I64, P)
ARM = C.CFUNCTYPE(None, P, I64)
MODE = C.CFUNCTYPE(I32, P)
MASKED = C.CFUNCTYPE(I32, P, I32)
LOG = C.CFUNCTYPE(None, P, I32, C.c_char_p)


def dma_read(_o, a, buf, n):
    if a + n > len(RAM):
        return -1
    C.memmove(buf, bytes(RAM[a:a + n]), n)
    return 0


def dma_write(_o, a, buf, n):
    if a + n > len(RAM):
        return -1
    RAM[a:a + n] = C.string_at(buf, n)
    return 0


def arm(_o, due):
    armed[0] = due


class Host(C.Structure):
    _fields_ = [("opaque", P), ("dma_read", DMA), ("dma_write", DMA), ("irq_raise", RAISE), ("clock", CLOCK),
                ("timer_arm", ARM), ("n", I32), ("start", P), ("size", P)]


class Ext(C.Structure):
    _fields_ = [("size", U32), ("r", U32), ("irq_mode", MODE), ("set_level", RAISE), ("masked", MASKED),
                ("opaque", P), ("log", LOG), ("id", C.c_char_p)]


def check(name, ok):
    print(("ok   " if ok else "FAIL ") + name)
    if not ok:
        fails.append(name)


for f, res, args in [("abi_version", U32, []), ("create", P, [P, I32, P]), ("attach_host_ext", None, [P, P]),
                     ("vendor_id", U16, [P]), ("device_id", U16, [P]), ("class_code", U32, [P]), ("pci_caps", I32, [P, P]),
                     ("bar_count", I32, [P]), ("bar_info", None, [P, I32, P]), ("config_read", I32, [P, U32, U32, P]),
                     ("bar_read", None, [P, I32, U64, P, U32]), ("bar_write", None, [P, I32, U64, P, U32]),
                     ("start", None, [P]), ("reset", None, [P]), ("stop", None, [P]), ("on_timer", None, [P]),
                     ("passed", I32, [P]), ("control", I32, [P, C.c_char_p]), ("destroy", None, [P])]:
    fn = getattr(lib, "fakegpu_" + f)
    fn.restype, fn.argtypes = res, args

host = Host(None, DMA(dma_read), DMA(dma_write), RAISE(lambda _o, v: irqs.append(v)), CLOCK(lambda _o: now[0]), ARM(arm), 0, None, None)
ext = Ext(C.sizeof(Ext), 0, MODE(lambda _o: 2), RAISE(lambda _o, _l: None), MASKED(lambda _o, _v: 0), None,
          LOG(lambda _o, _l, m: logs.append(m.decode())), b"x")


def create(*args):
    argv = (C.c_char_p * max(1, len(args)))(*[a.encode() for a in args])
    return lib.fakegpu_create(C.addressof(host), len(args), argv)


def r32(off):
    b = (U8 * 4)()
    lib.fakegpu_bar_read(m, 0, off, b, 4)
    return struct.unpack("<I", bytes(b))[0]


def w(off, v, n=4):
    lib.fakegpu_bar_write(m, 0, off, v.to_bytes(n, "little"), n)


check("abi version 1", lib.fakegpu_abi_version() == 1)
check("bad arguments: NULL, no crash", not create("--dev", "99:msc"))
m = create("--dev", "1:msc", "--dev", "5:msc")
check("create", bool(m))
lib.fakegpu_attach_host_ext(m, C.addressof(ext))
check("identity 1b36:000d class 0c0330", (lib.fakegpu_vendor_id(m), lib.fakegpu_device_id(m), lib.fakegpu_class_code(m)) == (0x1B36, 0xD, 0xC0330))
bar = (U8 * 24)()
lib.fakegpu_bar_info(m, 0, bar)
check("one 64-bit 16 KiB BAR", lib.fakegpu_bar_count(m) == 1 and struct.unpack("<IIIIQ", bytes(bar)) == (0, 1, 0, 0, 0x4000))
caps = (U8 * 28)()
caps[0] = 28
check("caps: MSI + MSI-X, 8 vectors, table 0x3000, PBA 0x3800",
      lib.fakegpu_pci_caps(m, caps) == 1 and struct.unpack("<IIBBBBBBBBHBBII", bytes(caps))
      == (28, 3, 0xC0, 1, 1, 0, 0x70, 0, 0, 0x40, 8, 1, 0, 0x3000, 0x3800))
v = U32()
check("config: PM capability is the model's, the header is not",
      lib.fakegpu_config_read(m, 0x40, 1, C.byref(v)) == 1 and v.value == 1 and lib.fakegpu_config_read(m, 0, 4, C.byref(v)) == 0)
lib.fakegpu_start(m)
check("capability registers", r32(0) == 0x01100040)
# command ring 0x1000, event ring 0x2000, ERST 0x3000, DCBAA 0x4000, scratchpads 0x5000..
struct.pack_into("<Q", RAM, 0x4000, 0x5000)
struct.pack_into("<4Q", RAM, 0x5000, 0x6000, 0x7000, 0x8000, 0x9000)
struct.pack_into("<QII", RAM, 0x3000, 0x2000, 64, 0)
struct.pack_into("<QII", RAM, 0x1000, 0, 0, (23 << 10) | 1)
w(0x78, 64)
w(0x70, 0x4000, 8)
w(0x58, 0x1001, 8)
w(0x1028, 1)
w(0x1038, 0x2000, 8)
w(0x1030, 0x3000, 8)
w(0x1020, 2)
w(0x40, 5)
w(0x2000, 0)
check("the doorbell arms the host timer", armed[0] == now[0] + 50_000)
now[0] = armed[0]
lib.fakegpu_on_timer(m)
ev = [struct.unpack_from("<QII", RAM, 0x2000 + 16 * i) for i in range(3)]
check("events by DMA: two ports, the no-op completion",
      [(e[2] >> 10) & 63 for e in ev] == [34, 34, 33] and ev[2][0] == 0x1000 and ev[2][1] >> 24 == 1)
check("MSI-X message 0", irqs[:1] == [0])
w(0x480, 0x210)
check("port reset arms the host timer", armed[0] == now[0] + 10_000_000)
now[0] = armed[0]
lib.fakegpu_on_timer(m)
check("timer finishes the reset", r32(0x480) & 0x200012 == 0x200002)
check("control: status accepted, nonsense refused", lib.fakegpu_control(m, b"status") == 0 and lib.fakegpu_control(m, b"dev 2 x") != 0)
check("passed", lib.fakegpu_passed(m) == 1)
lib.fakegpu_stop(m)
check("summary line in the instance log", any("PASS commands=1" in x for x in logs))
lib.fakegpu_destroy(m)
print("ALL PASS" if not fails else f"{len(fails)} FAILED")
sys.exit(bool(fails))
