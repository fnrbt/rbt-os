#!/usr/bin/env python3
"""
Minimal vfio-user server presenting a fake AMD Polaris (1002:67df) PCI
display device to a QEMU vfio-user-pci client.

Scope of this skeleton:
- vfio-user protocol message framing (header parse/emit, SCM_RIGHTS fd pass).
- VFIO_USER_VERSION negotiation (with the QEMU 10.1 NUL-terminated JSON
  capabilities object the client requires).
- VFIO_USER_DMA_MAP / DMA_UNMAP (acks; we don't dma yet).
- VFIO_USER_DEVICE_GET_INFO / GET_REGION_INFO for PCI config + BAR0.
- VFIO_USER_REGION_READ / WRITE against PCI config space + a small BAR0 reg
  file. PCI config is shaped so amdgpu identifies the device as Polaris10.
- VFIO_USER_DEVICE_GET_IRQ_INFO / SET_IRQS: stubbed to "no irqs".
- VFIO_USER_DEVICE_RESET: clears BAR0 state.

What's intentionally NOT here yet:
- PM4 ring / SDMA handling.
- Shader bytecode execution (the eventual goal — handing IB shader pointers
  to gpu's emulator).
- ATOM BIOS, GMC/GART defaults, IH/MSI etc.

That's deliberate: this server is the *protocol skeleton*. We grow it
through observed-and-then-shimmed kernel behaviour, the same way
fsc-amd/scripts/fake_gpu_vfio_user.py grew. The point of this server existing
separately is that this project's emulator is the compute side; fsc-amd's
backend exists for a different audience (the fsc OS, not Linux compute).

Run:
    python3 server.py --sock /tmp/gpu-fakegpu.sock

Then point qemu at it:
    -device vfio-user-pci,socket=/tmp/gpu-fakegpu.sock
"""

from __future__ import annotations

import argparse
import array
import errno
import os
import socket
import struct
import subprocess
import sys
import tempfile
import time
from dataclasses import dataclass, field
from typing import Optional

# ---------------------------------------------------------------------------
# Protocol constants. Source: QEMU master interop/vfio-user.html, with the
# QEMU-10.1 client quirks discovered by the fsc-amd backend (notably the
# NUL-terminated JSON in VERSION reply).
# ---------------------------------------------------------------------------

CMD_VERSION                       = 1
CMD_DMA_MAP                       = 2
CMD_DMA_UNMAP                     = 3
CMD_DEVICE_GET_INFO               = 4
CMD_DEVICE_GET_REGION_INFO        = 5
CMD_DEVICE_GET_REGION_IO_FDS      = 6
CMD_DEVICE_GET_IRQ_INFO           = 7
CMD_DEVICE_SET_IRQS               = 8
CMD_REGION_READ                   = 9
CMD_REGION_WRITE                  = 10
CMD_DMA_READ                      = 11
CMD_DMA_WRITE                     = 12
CMD_DEVICE_RESET                  = 13
CMD_REGION_WRITE_MULTI            = 15

MSG_TYPE_MASK   = 0xF
MSG_TYPE_CMD    = 0x0
MSG_TYPE_REPLY  = 0x1
MSG_FLAG_NO_REPLY = 1 << 4
MSG_FLAG_ERROR    = 1 << 5

# VFIO device flags relevant to PCI.
VFIO_DEVICE_FLAGS_RESET = 1 << 0
VFIO_DEVICE_FLAGS_PCI   = 1 << 1

# PCI regions: BAR0..BAR5, ROM, CONFIG, VGA, MIGRATION. We expose the first 8.
VFIO_PCI_BAR0_INDEX     = 0
VFIO_PCI_BAR2_INDEX     = 2
VFIO_PCI_BAR5_INDEX     = 5
VFIO_PCI_CONFIG_INDEX   = 7
VFIO_PCI_NUM_REGIONS    = 9
VFIO_PCI_NUM_IRQS       = 5

VFIO_REGION_INFO_FLAG_READ  = 1 << 0
VFIO_REGION_INFO_FLAG_WRITE = 1 << 1
VFIO_REGION_INFO_FLAG_MMAP  = 1 << 2

HEADER_FMT  = "<HHIII"   # msg_id, cmd, msg_size, flags, error
HEADER_SIZE = struct.calcsize(HEADER_FMT)


# ---------------------------------------------------------------------------
# PCI device identity. Polaris10 (Ellesmere). Matches what fsc-amd's Linux
# probe uses, so a future amdgpu-binding experiment in this server can be
# diffed against fsc-amd's behaviour cleanly.
# ---------------------------------------------------------------------------

PCI_VENDOR_ID   = 0x1002
PCI_DEVICE_ID   = 0x67DF
PCI_CLASS_CODE  = 0x030000   # VGA-compatible display controller, prog-if 0
PCI_REVISION    = 0xE7
PCI_SUBVENDOR   = 0x1043
PCI_SUBSYSTEM   = 0x04E2

# BAR sizes (must be power-of-two; values picked to satisfy amdgpu's GMC/MMIO
# expectations enough to let the version handshake complete and the kernel
# enumerate the device. We grow these as the kernel demands.)
BAR0_SIZE = 0x40_0000        # 4 MB  (MMIO regs + FSCP scratch arena)
BAR2_SIZE = 0x200_0000       # 32 MB (VRAM aperture stand-in)
BAR5_SIZE = 0x4_0000         # 256K  (doorbells / ROM region)

# FSCP — "fake-shader compute protocol". The first half of BAR0 (the first
# 0x10000 bytes) is a control-register window; the rest is a scratch arena
# the guest uses for shader code + kernel args + I/O buffers. All offsets
# the kernel sees in kernargs are BAR0-relative; the emulator runs with
# Memory.Base=0 and Memory.Bytes = BAR0 contents.
FSCP_MAGIC          = 0x46534350    # 'FSCP'
FSCP_VERSION        = 1
FSCP_REG_MAGIC      = 0x00
FSCP_REG_VERSION    = 0x04
FSCP_REG_CAPS       = 0x08
FSCP_REG_SHADER_OFF = 0x10
FSCP_REG_SHADER_SZ  = 0x14
FSCP_REG_KERNARG    = 0x18
FSCP_REG_LANES      = 0x20
FSCP_REG_DISPATCH   = 0x40
FSCP_REG_STATUS     = 0x44
FSCP_REG_ERROR      = 0x48
FSCP_REG_STEPS      = 0x4C

FSCP_STATUS_IDLE    = 0
FSCP_STATUS_RUNNING = 2
FSCP_STATUS_DONE    = 1
FSCP_STATUS_ERROR   = 0xFFFFFFFF

FSCP_ARENA_OFFSET   = 0x10000


# ---------------------------------------------------------------------------
# Device state
# ---------------------------------------------------------------------------

@dataclass
class DmaRegion:
    address: int
    size:    int
    flags:   int
    offset:  int
    fd:      Optional[int] = None    # owned mmap'd fd, if directly mappable


@dataclass
class Device:
    name:        str
    gpu_dll:     Optional[str] = None
    config:      bytearray = field(default_factory=lambda: bytearray(0x100))
    bar0:        bytearray = field(default_factory=lambda: bytearray(BAR0_SIZE))
    bar2:        bytearray = field(default_factory=lambda: bytearray(BAR2_SIZE))
    bar5:        bytearray = field(default_factory=lambda: bytearray(BAR5_SIZE))
    dma_regions: list[DmaRegion] = field(default_factory=list)
    trace:       bool      = False

    def __post_init__(self) -> None:
        # FSCP control header: magic + version sit at the top of BAR0 so the
        # guest can verify it's talking to our device.
        struct.pack_into("<I", self.bar0, FSCP_REG_MAGIC,   FSCP_MAGIC)
        struct.pack_into("<I", self.bar0, FSCP_REG_VERSION, FSCP_VERSION)
        c = self.config
        struct.pack_into("<H", c, 0x00, PCI_VENDOR_ID)
        struct.pack_into("<H", c, 0x02, PCI_DEVICE_ID)
        # Command = MMIO|BUSMASTER initially zero; Linux sets it.
        struct.pack_into("<H", c, 0x04, 0x0000)
        # Status: capabilities-list present.
        struct.pack_into("<H", c, 0x06, 0x0010)
        c[0x08] = PCI_REVISION
        struct.pack_into("<I", c, 0x08,
                         (PCI_CLASS_CODE << 8) | PCI_REVISION)
        # Header type 0 (regular endpoint).
        c[0x0E] = 0x00
        # BAR0..BAR5: bottom 4 bits flag bits.
        # BAR0 = MMIO, 64-bit prefetch
        struct.pack_into("<I", c, 0x10, 0x0000_000C)   # 64-bit MMIO, prefetchable
        struct.pack_into("<I", c, 0x14, 0x0000_0000)   # high half
        struct.pack_into("<I", c, 0x18, 0x0000_000C)   # BAR2 (same)
        struct.pack_into("<I", c, 0x1C, 0x0000_0000)
        struct.pack_into("<I", c, 0x20, 0x0000_0000)   # BAR4 unused
        struct.pack_into("<I", c, 0x24, 0x0000_0004)   # BAR5 MMIO 64
        struct.pack_into("<I", c, 0x28, 0x0000_0000)
        # Subsystem.
        struct.pack_into("<H", c, 0x2C, PCI_SUBVENDOR)
        struct.pack_into("<H", c, 0x2E, PCI_SUBSYSTEM)
        # Capabilities pointer (advertised; the cap list itself is empty for
        # now — we add MSI / PCIe when amdgpu starts asking for them).
        c[0x34] = 0x40
        # Interrupt line 0xFF (unassigned), pin INTA
        c[0x3C] = 0xFF
        c[0x3D] = 0x01


# ---------------------------------------------------------------------------
# Wire-level helpers
# ---------------------------------------------------------------------------

def recv_exact(conn: socket.socket, n: int) -> tuple[bytes, list[int]]:
    """Receive exactly n bytes, plus any SCM_RIGHTS fds attached to the first
    chunk. Caller owns the fds (must close)."""
    buf  = b""
    fds: list[int] = []
    while len(buf) < n:
        msg, ancdata, _flags, _addr = conn.recvmsg(n - len(buf), socket.CMSG_LEN(32 * 4))
        if not msg:
            raise EOFError("client closed")
        buf += msg
        for level, ctype, cdata in ancdata:
            if level == socket.SOL_SOCKET and ctype == socket.SCM_RIGHTS:
                arr = array.array("i")
                arr.frombytes(cdata[: len(cdata) - (len(cdata) % arr.itemsize)])
                fds.extend(list(arr))
    return buf, fds


def send_msg(conn: socket.socket, data: bytes, fds: Optional[list[int]] = None) -> None:
    if fds:
        anc = [(socket.SOL_SOCKET, socket.SCM_RIGHTS, array.array("i", fds).tobytes())]
        conn.sendmsg([data], anc)
    else:
        conn.sendall(data)


def pack_header(msg_id: int, cmd: int, payload_size: int,
                is_reply: bool, error: int = 0) -> bytes:
    flags = (MSG_TYPE_REPLY if is_reply else MSG_TYPE_CMD)
    if error:
        flags |= MSG_FLAG_ERROR
    return struct.pack(HEADER_FMT, msg_id, cmd, HEADER_SIZE + payload_size,
                       flags, error)


# ---------------------------------------------------------------------------
# Command handlers
# ---------------------------------------------------------------------------

class Handlers:
    def __init__(self, dev: Device) -> None:
        self.dev = dev

    # -- VERSION ----------------------------------------------------------
    def version(self, payload: bytes, _fds: list[int]) -> bytes:
        major, minor = 0, 0
        if len(payload) >= 4:
            major, minor = struct.unpack_from("<HH", payload, 0)
        if self.dev.trace:
            print(f"[fakegpu] VERSION {major}.{minor}", flush=True)
        # QEMU 10.1 requires the JSON object NUL-terminated. fsc-amd's
        # backend discovered this empirically; keep it.
        return struct.pack("<HH", major, minor) + b'{"capabilities":{}}\x00'

    # -- DMA_MAP / UNMAP --------------------------------------------------
    def dma_map(self, payload: bytes, fds: list[int]) -> bytes:
        if len(payload) < 32:
            raise OSError(errno.EINVAL, "short DMA_MAP")
        argsz, flags, offset, addr, size = struct.unpack_from("<IIQQQ", payload, 0)
        fd = fds[0] if fds else None
        self.dev.dma_regions.append(DmaRegion(addr, size, flags, offset, fd))
        if self.dev.trace:
            print(f"[fakegpu] DMA_MAP addr=0x{addr:016x} size=0x{size:x} "
                  f"flags=0x{flags:x} fd={fd}", flush=True)
        return b""

    def dma_unmap(self, payload: bytes, _fds: list[int]) -> bytes:
        # Tolerate any payload shape. The QEMU 10.1 client sometimes emits
        # DMA_UNMAP with extra GET_DIRTY_BITMAP trailing data; rejecting on
        # short or oversized payloads gets logged as "error reply on async
        # request command 3" and accumulates noisily in the QEMU stderr.
        if len(payload) < 32:
            if self.dev.trace:
                print(f"[fakegpu] DMA_UNMAP (short payload, len={len(payload)})",
                      flush=True)
            return b""
        _argsz, _flags, _offset, addr, size = struct.unpack_from("<IIQQQ", payload, 0)
        # Accept the unmap even if we never saw a matching map. QEMU emits
        # DMA_UNMAP eagerly during PCI probe — for e820-reserved windows that
        # were never mapped — and treats EINVAL as a fatal protocol error
        # (logged as "error reply on async request command 3"). Silent accept
        # is what the QEMU client expects.
        kept = []
        for r in self.dev.dma_regions:
            if r.address == addr and r.size == size:
                if r.fd is not None:
                    try: os.close(r.fd)
                    except OSError: pass
                continue
            kept.append(r)
        self.dev.dma_regions = kept
        if self.dev.trace:
            print(f"[fakegpu] DMA_UNMAP addr=0x{addr:016x} size=0x{size:x}",
                  flush=True)
        return b""

    # -- DEVICE_GET_INFO --------------------------------------------------
    def device_get_info(self, _payload: bytes, _fds: list[int]) -> bytes:
        return struct.pack(
            "<IIII",
            16,                                              # argsz echoed
            VFIO_DEVICE_FLAGS_RESET | VFIO_DEVICE_FLAGS_PCI, # flags
            VFIO_PCI_NUM_REGIONS,                            # num_regions
            VFIO_PCI_NUM_IRQS,                               # num_irqs
        )

    # -- REGION_INFO ------------------------------------------------------
    def region_info(self, payload: bytes, _fds: list[int]) -> bytes:
        if len(payload) < 32:
            raise OSError(errno.EINVAL, "short REGION_INFO")
        argsz, _flags, index, _capoff, _size_in, _off_in = \
            struct.unpack_from("<IIIIQQ", payload, 0)
        if index == VFIO_PCI_CONFIG_INDEX:
            size = len(self.dev.config)
            rflags = VFIO_REGION_INFO_FLAG_READ | VFIO_REGION_INFO_FLAG_WRITE
        elif index == VFIO_PCI_BAR0_INDEX:
            size = BAR0_SIZE
            rflags = VFIO_REGION_INFO_FLAG_READ | VFIO_REGION_INFO_FLAG_WRITE
        elif index == VFIO_PCI_BAR2_INDEX:
            size = BAR2_SIZE
            rflags = VFIO_REGION_INFO_FLAG_READ | VFIO_REGION_INFO_FLAG_WRITE
        elif index == VFIO_PCI_BAR5_INDEX:
            size = BAR5_SIZE
            rflags = VFIO_REGION_INFO_FLAG_READ | VFIO_REGION_INFO_FLAG_WRITE
        else:
            size = 0
            rflags = 0
        return struct.pack(
            "<IIIIQQ",
            32,         # argsz echoed (no caps yet)
            rflags,
            index,
            0,          # cap_offset
            size,
            0,          # offset (none — we don't mmap-share BARs)
        )

    def region_io_fds(self, payload: bytes, _fds: list[int]) -> bytes:
        # No ioregionfd offload. argsz=16, count=0.
        return struct.pack("<IIII", 16, 0, 0, 0)

    # -- IRQ INFO / SET ---------------------------------------------------
    def irq_info(self, payload: bytes, _fds: list[int]) -> bytes:
        if len(payload) < 12:
            raise OSError(errno.EINVAL, "short IRQ_INFO")
        argsz, _flags, _index = struct.unpack_from("<III", payload, 0)
        # Report zero vectors for every index for now.
        return struct.pack("<IIII", 16, 0, 0, 0)

    def set_irqs(self, _payload: bytes, fds: list[int]) -> bytes:
        # Ack and close any incoming eventfds.
        for fd in fds:
            try: os.close(fd)
            except OSError: pass
        return b""

    # -- REGION_READ / WRITE ----------------------------------------------
    def _region_for(self, index: int) -> bytearray:
        if index == VFIO_PCI_CONFIG_INDEX: return self.dev.config
        if index == VFIO_PCI_BAR0_INDEX:   return self.dev.bar0
        if index == VFIO_PCI_BAR2_INDEX:   return self.dev.bar2
        if index == VFIO_PCI_BAR5_INDEX:   return self.dev.bar5
        raise OSError(errno.ENODEV, f"no region {index}")

    def region_read(self, payload: bytes, _fds: list[int]) -> bytes:
        offset, region, count = struct.unpack_from("<QII", payload, 0)
        buf = self._region_for(region)
        if offset + count > len(buf):
            raise OSError(errno.EFAULT, "region read OOB")
        data = bytes(buf[offset: offset + count])
        if self.dev.trace:
            print(f"[fakegpu] READ  region={region} off=0x{offset:x} "
                  f"count={count} data=0x{int.from_bytes(data, 'little'):x}",
                  flush=True)
        return struct.pack("<QII", offset, region, count) + data

    def region_write(self, payload: bytes, _fds: list[int]) -> bytes:
        offset, region, count = struct.unpack_from("<QII", payload, 0)
        data = payload[16: 16 + count]
        buf  = self._region_for(region)
        if offset + count > len(buf):
            raise OSError(errno.EFAULT, "region write OOB")
        # PCI config writes can only set bits the device allows. For the
        # skeleton we accept everything; later this is where we'd mask
        # vendor/device IDs read-only, validate BAR programming, etc.
        buf[offset: offset + count] = data
        if self.dev.trace:
            print(f"[fakegpu] WRITE region={region} off=0x{offset:x} "
                  f"count={count} data=0x{int.from_bytes(data, 'little'):x}",
                  flush=True)
        # FSCP doorbell: guest writes 1 to BAR0+0x40 to trigger a dispatch.
        if (region == VFIO_PCI_BAR0_INDEX
                and offset <= FSCP_REG_DISPATCH < offset + count
                and count >= 4):
            v = struct.unpack_from("<I", data, FSCP_REG_DISPATCH - offset)[0]
            if v == 1:
                self._fscp_dispatch()
        return struct.pack("<QII", offset, region, count)

    # -- FSCP dispatch ----------------------------------------------------
    def _fscp_dispatch(self) -> None:
        """Run the kernel currently programmed in BAR0 through the F#
        emulator. BAR0's bytes are the kernel's flat memory; the emulator
        runs with Memory.Base = 0."""
        if self.dev.gpu_dll is None or not os.path.exists(self.dev.gpu_dll):
            print(f"[fakegpu] dispatch: no gpu_dll configured "
                  f"(got {self.dev.gpu_dll!r})", flush=True)
            struct.pack_into("<I", self.dev.bar0, FSCP_REG_STATUS, FSCP_STATUS_ERROR)
            struct.pack_into("<I", self.dev.bar0, FSCP_REG_ERROR, errno.ENOEXEC)
            return

        struct.pack_into("<I", self.dev.bar0, FSCP_REG_STATUS, FSCP_STATUS_RUNNING)
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_ERROR, 0)
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_STEPS, 0)

        shader_off = struct.unpack_from("<I", self.dev.bar0, FSCP_REG_SHADER_OFF)[0]
        shader_sz  = struct.unpack_from("<I", self.dev.bar0, FSCP_REG_SHADER_SZ)[0]
        kernarg    = struct.unpack_from("<I", self.dev.bar0, FSCP_REG_KERNARG)[0]
        lanes      = struct.unpack_from("<I", self.dev.bar0, FSCP_REG_LANES)[0] or 64
        if lanes > 64 or lanes < 1:
            lanes = 64

        shader = bytes(self.dev.bar0[shader_off: shader_off + shader_sz])

        with tempfile.NamedTemporaryFile(prefix="fscp-shader-", suffix=".bin",
                                          delete=False) as sf, \
             tempfile.NamedTemporaryFile(prefix="fscp-mem-", suffix=".bin",
                                          delete=False) as mf:
            sf.write(shader)
            sf.flush()
            mf.write(bytes(self.dev.bar0))
            mf.flush()
            sh_path, mem_path = sf.name, mf.name

        try:
            result = subprocess.run(
                ["dotnet", self.dev.gpu_dll, "exec", "amdgcn3",
                 "--shader",         sh_path,
                 "--memory",         mem_path,
                 "--kernarg-offset", f"0x{kernarg:x}",
                 "--lanes",          str(lanes)],
                capture_output=True, text=True, timeout=60,
            )
        except subprocess.TimeoutExpired:
            struct.pack_into("<I", self.dev.bar0, FSCP_REG_STATUS, FSCP_STATUS_ERROR)
            struct.pack_into("<I", self.dev.bar0, FSCP_REG_ERROR, errno.ETIMEDOUT)
            print("[fakegpu] dispatch: emulator timed out", flush=True)
            return
        finally:
            try: os.unlink(sh_path)
            except OSError: pass

        if result.returncode != 0:
            struct.pack_into("<I", self.dev.bar0, FSCP_REG_STATUS, FSCP_STATUS_ERROR)
            struct.pack_into("<I", self.dev.bar0, FSCP_REG_ERROR,
                             result.returncode & 0xFFFFFFFF)
            print(f"[fakegpu] dispatch: emulator rc={result.returncode} "
                  f"stderr={result.stderr.strip()}", flush=True)
            try: os.unlink(mem_path)
            except OSError: pass
            return

        with open(mem_path, "rb") as f:
            new_mem = f.read()
        os.unlink(mem_path)
        # The emulator mutates only the bytes it touches but writes back
        # the whole image. Restore the full BAR0 from it.
        self.dev.bar0[:] = new_mem[: len(self.dev.bar0)]
        # Re-stamp control header in case the emulator's flat writes
        # clobbered it (shouldn't happen unless the kernel is buggy, but
        # keeping the magic stable means the guest can keep polling).
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_MAGIC,   FSCP_MAGIC)
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_VERSION, FSCP_VERSION)

        steps = 0
        for line in result.stdout.splitlines():
            if "steps=" in line:
                try:
                    steps = int(line.split("steps=", 1)[1].split()[0])
                except (IndexError, ValueError):
                    pass
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_STATUS, FSCP_STATUS_DONE)
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_ERROR,  0)
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_STEPS,  steps)
        if self.dev.trace:
            print(f"[fakegpu] FSCP dispatch ok lanes={lanes} steps={steps}",
                  flush=True)

    # -- DEVICE_RESET -----------------------------------------------------
    def reset(self, _payload: bytes, _fds: list[int]) -> bytes:
        # Zero the BARs but preserve config (Linux re-programs BARs after
        # reset anyway; preserving config keeps the PCI ID stable). Re-stamp
        # the FSCP header into BAR0 so the guest can identify the device
        # after a reset — otherwise magic reads as zero and the driver
        # bails out thinking it has the wrong device.
        self.dev.bar0[:] = b"\x00" * len(self.dev.bar0)
        self.dev.bar2[:] = b"\x00" * len(self.dev.bar2)
        self.dev.bar5[:] = b"\x00" * len(self.dev.bar5)
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_MAGIC,   FSCP_MAGIC)
        struct.pack_into("<I", self.dev.bar0, FSCP_REG_VERSION, FSCP_VERSION)
        return b""


# ---------------------------------------------------------------------------
# Dispatch loop
# ---------------------------------------------------------------------------

def serve(sock_path: str, trace: bool, gpu_dll: Optional[str]) -> int:
    if os.path.exists(sock_path):
        os.unlink(sock_path)
    srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    srv.bind(sock_path)
    srv.listen(1)
    print(f"[fakegpu] listening on {sock_path}", flush=True)

    conn, _ = srv.accept()
    dev = Device(name="polaris10", trace=trace, gpu_dll=gpu_dll)
    h = Handlers(dev)

    dispatch = {
        CMD_VERSION:                  h.version,
        CMD_DMA_MAP:                  h.dma_map,
        CMD_DMA_UNMAP:                h.dma_unmap,
        CMD_DEVICE_GET_INFO:          h.device_get_info,
        CMD_DEVICE_GET_REGION_INFO:   h.region_info,
        CMD_DEVICE_GET_REGION_IO_FDS: h.region_io_fds,
        CMD_DEVICE_GET_IRQ_INFO:      h.irq_info,
        CMD_DEVICE_SET_IRQS:          h.set_irqs,
        CMD_REGION_READ:              h.region_read,
        CMD_REGION_WRITE:             h.region_write,
        CMD_DEVICE_RESET:             h.reset,
    }

    while True:
        try:
            hdr, fds = recv_exact(conn, HEADER_SIZE)
        except EOFError:
            print("[fakegpu] client closed", flush=True)
            break
        msg_id, cmd, msg_size, flags, _error = struct.unpack(HEADER_FMT, hdr)
        payload_size = msg_size - HEADER_SIZE
        if payload_size:
            payload, more_fds = recv_exact(conn, payload_size)
            fds.extend(more_fds)
        else:
            payload = b""

        no_reply = bool(flags & MSG_FLAG_NO_REPLY)
        fn = dispatch.get(cmd)
        if fn is None:
            print(f"[fakegpu] unhandled cmd={cmd} (msg_id={msg_id})", flush=True)
            if not no_reply:
                send_msg(conn, pack_header(msg_id, cmd, 0, True, error=errno.ENOTSUP))
            continue

        try:
            reply = fn(payload, fds)
        except OSError as ex:
            err = ex.errno or errno.EIO
            print(f"[fakegpu] cmd={cmd} error={os.strerror(err)}", flush=True)
            if not no_reply:
                send_msg(conn, pack_header(msg_id, cmd, 0, True, error=err))
            continue
        finally:
            for fd in fds:
                # Close any fds we didn't take ownership of. dma_map clears
                # the list before this loop sees it (see how we drop fds in
                # the caller); here we err on the side of leaking less.
                pass

        if not no_reply:
            send_msg(conn, pack_header(msg_id, cmd, len(reply), True) + reply)

    return 0


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--sock", default="/tmp/gpu-fakegpu.sock",
                    help="path of the unix socket to listen on")
    ap.add_argument("--trace", action="store_true",
                    help="log every command and BAR access")
    ap.add_argument("--gpu-dll", default=None,
                    help="path to the compiled F# Gpu.dll (used by FSCP dispatch)")
    args = ap.parse_args()
    return serve(args.sock, args.trace, args.gpu_dll)


if __name__ == "__main__":
    sys.exit(main())
