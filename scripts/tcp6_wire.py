#!/usr/bin/env python3
"""Private Ethernet link between two guests; inject first/tail loss and reorder."""
import argparse
import asyncio
import gzip
import os
from pathlib import Path
import socket
import stat
import struct

PEER_MAC = bytes.fromhex('525400470101')
PEER_LL = socket.inet_pton(socket.AF_INET6, 'fe80::1')
PREFIX = socket.inet_pton(socket.AF_INET6, 'fd51:47:1::')
ON_LINK = socket.inet_pton(socket.AF_INET6, 'fd51:47:1::1')
ROUTED = socket.inet_pton(socket.AF_INET6, 'fd51:47:2::2')
ALL_NODES = socket.inet_pton(socket.AF_INET6, 'ff02::1')


def initramfs(out, binary, busybox):
    init = b'''#!/bin/busybox sh
set -eu
trap 'echo TCP6-SETUP-FAIL' EXIT
/bin/busybox --install -s /bin
export PATH=/bin
mount -t proc proc /proc
mount -t sysfs sys /sys
mount -t devtmpfs dev /dev
echo 0 >/proc/sys/net/ipv6/conf/eth0/accept_ra
echo 0 >/proc/sys/net/ipv6/conf/eth0/accept_dad
ip link set lo up
ip link set eth0 up
case " $(cat /proc/cmdline) " in
    *' tcp6=peer '*)
        ip -6 addr add fe80::1/64 dev eth0
        ip -6 addr add fd51:47:1::1/64 dev eth0
        ip -6 addr add fd51:47:2::2/128 dev lo
        /oracle peer ;;
    *' tcp6=client '*)
        ip -6 addr add fd51:47:1::42/64 dev eth0
        ip -6 route add default via fe80::1 dev eth0
        /oracle client ;;
    *) exit 1 ;;
esac
trap - EXIT
# Keep the kernel servicing orphaned FIN/data retransmits after userspace
# closes. The harness stops both guests once both endpoints verify the bytes.
exec sleep 60
'''
    archive = bytearray()

    def add(name, mode, data=b'', dev=(0, 0)):
        key = name.encode() + b'\0'
        fields = (len(archive) + 1, mode, 0, 0, 1, 0, len(data), 0, 0, *dev, len(key), 0)
        archive.extend(('070701' + ''.join(f'{value:08x}' for value in fields)).encode())
        archive.extend(key)
        archive.extend(bytes(-len(archive) % 4))
        archive.extend(data)
        archive.extend(bytes(-len(archive) % 4))

    for directory in ('bin', 'dev', 'proc', 'sys'):
        add(directory, stat.S_IFDIR | 0o755)
    add('dev/console', stat.S_IFCHR | 0o600, dev=(5, 1))
    add('bin/busybox', stat.S_IFREG | 0o755, Path(busybox).read_bytes())
    add('oracle', stat.S_IFREG | 0o755, Path(binary).read_bytes())
    add('init', stat.S_IFREG | 0o755, init)
    add('TRAILER!!!', 0)
    Path(out).write_bytes(gzip.compress(archive, mtime=0))


def router_advertisement():
    # Router lifetime + SLAAC and on-link PIO. No source-LL option: the
    # native client must resolve the default router with real Linux NDP.
    icmp = struct.pack('!BBHBBHII', 134, 0, 0, 64, 0, 60, 0, 0)
    icmp += struct.pack('!BBBBIII16s', 3, 4, 64, 0xc0, 60, 60, 0, PREFIX)
    pseudo = PEER_LL + ALL_NODES + struct.pack('!I3xB', len(icmp), 58)
    total = sum(x[0] for x in struct.iter_unpack('!H', pseudo + icmp))
    while total >> 16:
        total = (total & 0xffff) + (total >> 16)
    icmp = icmp[:2] + struct.pack('!H', total ^ 0xffff) + icmp[4:]
    header = struct.pack('!IHBB16s16s', 6 << 28, len(icmp), 58, 255, PEER_LL, ALL_NODES)
    return bytes.fromhex('333300000001') + PEER_MAC + b'\x86\xdd' + header + icmp


class Wire:
    def __init__(self, log):
        self.log = log
        self.ready = [asyncio.Event(), asyncio.Event()]
        self.output = [None, None]
        self.dropped = None
        self.resent = False
        self.tail_dropped = False
        self.tail_resent = False
        self.held = None
        self.reordered = False
        self.next_hops = set()
        self.routed_syn = False
        self.onlink_syn = False
        self.advertised = False

    def record(self, msg):
        print(msg, file=self.log, flush=True)

    async def send(self, to, frame):
        writer = self.output[to]
        writer.write(struct.pack('!I', len(frame)) + frame)
        await writer.drain()

    async def deliver(self, source, frame):
        to = 1 - source
        if len(frame) >= 54 and frame[12:14] == b'\x86\xdd':
            dst = frame[38:54]
            proto = frame[20]
            side = 'client' if source == 0 else 'peer'
            if proto == 58 and len(frame) >= 62 and frame[54] in (133, 134, 135, 136):
                src_ip = socket.inet_ntop(socket.AF_INET6, frame[22:38])
                dst_ip = socket.inet_ntop(socket.AF_INET6, dst)
                target = socket.inet_ntop(socket.AF_INET6, frame[62:78]) if frame[54] in (135, 136) and len(frame) >= 78 else '-'
                self.record(f'{side} nd={frame[54]} {src_ip} -> {dst_ip} target={target}')
            if source == 0 and proto == 58:
                if frame[54:55] == b'\x85':
                    self.advertised = True
                    await self.send(0, router_advertisement())
                if frame[54:55] == b'\x87' and len(frame) >= 78:
                    self.next_hops.add(frame[62:78])
            if proto == 6 and len(frame) >= 74:
                payload = int.from_bytes(frame[18:20], 'big') - (frame[66] >> 4) * 4
                seq = int.from_bytes(frame[58:62], 'big')
                if frame[67] & 2:
                    src_ip = socket.inet_ntop(socket.AF_INET6, frame[22:38])
                    dst_ip = socket.inet_ntop(socket.AF_INET6, dst)
                    self.record(f'{side} syn flags={frame[67]:02x} {src_ip} -> {dst_ip} eth_dst={frame[:6].hex()}')
                if source == 0 and frame[67] & 2 and frame[:6] == PEER_MAC:
                    self.routed_syn |= dst == ROUTED
                    self.onlink_syn |= dst == ON_LINK
                if payload > 0 and source == 0 and dst == ROUTED:
                    if self.dropped is None:
                        self.dropped = seq
                        self.record(f'drop client data seq={seq} bytes={payload}')
                        return
                    if seq == self.dropped and not self.resent:
                        self.resent = True
                        self.record(f'observed retransmission seq={seq}')
                    if ((seq + payload - self.dropped) & 0xffffffff) == 32768:
                        if not self.tail_dropped:
                            self.tail_dropped = True
                            self.record(f'drop client tail seq={seq} bytes={payload}')
                            return
                        if not self.tail_resent:
                            self.tail_resent = True
                            self.record(f'observed tail retransmission seq={seq}')
                if payload > 0 and source == 1 and frame[22:38] == ROUTED and not self.reordered:
                    if self.held is None:
                        self.held = (seq, frame)
                        self.record(f'hold peer data seq={seq} bytes={payload}')
                        return
                    prior, held = self.held
                    if seq == prior:
                        return
                    if 0 < ((seq - prior) & 0xffffffff) < 0x80000000:
                        self.reordered = True
                        self.record(f'reorder peer data seq={seq} before seq={prior}')
                        await self.send(to, frame)
                        await self.send(to, held)
                        return
        await self.send(to, frame)

    async def connect(self, source, reader, writer):
        if self.ready[source].is_set():
            writer.close()
            return
        self.output[source] = writer
        self.ready[source].set()
        try:
            await self.ready[1 - source].wait()
            while True:
                (size,) = struct.unpack('!I', await reader.readexactly(4))
                if not 14 <= size <= 65535:
                    raise ValueError(f'invalid frame size {size}')
                await self.deliver(source, await reader.readexactly(size))
        except (asyncio.IncompleteReadError, ConnectionError):
            pass  # QEMU closed its end during teardown
        finally:
            writer.close()

    def confirm(self, native):
        assert self.resent and self.tail_resent and self.reordered, 'loss or reordering not exercised'
        assert self.routed_syn and self.onlink_syn, 'both route choices must be exercised'
        assert PEER_LL in self.next_hops and ON_LINK in self.next_hops, 'both IPv6 next hops must be resolved'
        assert ROUTED not in self.next_hops, 'an off-link address must not be resolved as a neighbor'
        if native:
            assert self.advertised, 'SLAAC/router advertisement was not exercised'
        self.record('TCP6-WIRE-OK')


async def run(args):
    out = Path(args.out)
    native = args.efi is not None
    children = []
    log = open(out / 'wire.log', 'w')
    wire = Wire(log)
    paths = [Path(args.sockdir) / (name + '.sock') for name in ('client', 'peer')]
    for path in paths:
        path.unlink(missing_ok=True)
    servers = [await asyncio.start_unix_server(lambda r, w, i=i: wire.connect(i, r, w), path)
               for i, path in enumerate(paths)]
    common = [args.qemu, '-smp', '1', '-display', 'none',
              '-vga', 'none', '-nic', 'none', '-monitor', 'none', '-no-reboot', '-serial', 'stdio']

    async def guest(index, name, options, expected, started=None):
        dev = f'stream,id=wire,server=off,addr.type=unix,addr.path={paths[index]}'
        with open(out / (name + '.qemu'), 'w') as err, open(out / (name + '.log'), 'w') as serial:
            proc = await asyncio.create_subprocess_exec(*common, '-netdev', dev, *options,
                                                        stdout=asyncio.subprocess.PIPE, stderr=err)
            children.append(proc)
            pending = set(expected)
            async for line in proc.stdout:
                text = line.decode(errors='replace').strip()
                print(text, file=serial, flush=True)
                if any(error in text for error in ('TCP6-SETUP-FAIL', '[TCP6] FAIL', 'KERNEL PANIC',
                                                     'sync timeout test failed', '[BUFCAP] STRICT denied')):
                    raise RuntimeError(f'{name}: {text}')
                if started and text == 'TCP6-PEER-READY':
                    started.set()
                pending.discard(text)
                if not pending:
                    return
            raise RuntimeError(f'{name} ended before {sorted(pending)}')

    def linux(mode, mac):
        return ['-enable-kvm', '-cpu', 'host', '-m', '256', '-machine', 'microvm', '-kernel', args.kernel,
                '-initrd', args.initrd, '-append', f'console=ttyS0 quiet tcp6={mode}',
                '-device', f'virtio-net-device,netdev=wire,mac={mac},csum=off,guest_csum=off,host_tso6=off,guest_tso6=off']

    async def trial():
        ready = asyncio.Event()
        async with asyncio.TaskGroup() as group:
            group.create_task(guest(1, 'peer', linux('peer', '52:54:00:47:01:01'),
                                    [f'TCP6-PEER-OK channel={i} bytes=32768/32768' for i in range(2)], ready))
            await ready.wait()
            if native:
                # Use the native network harness's deterministic TSC/LAPIC
                # clock, paced so the private Linux peer shares real deadlines.
                options = ['-accel', 'tcg', '-cpu', 'max', '-icount', 'shift=1,sleep=on',
                           '-rtc', 'clock=vm', '-m', '512', '-machine', 'q35',
                           '-drive', f'if=pflash,format=raw,readonly=on,file={args.ovmf}',
                           '-drive', f'format=raw,file=fat:rw:{args.efi}',
                           '-device', 'virtio-net-pci,netdev=wire,disable-modern=on,disable-legacy=off,mac=52:54:00:47:01:42,romfile=']
                expected = ['[TCP6] PASS two streams and foreign/stale socket denied']
            else:
                options = linux('client', '52:54:00:47:01:42')
                expected = [f'TCP6-LINUX-OK channel={i} bytes=32768/32768' for i in range(2)]
            group.create_task(guest(0, 'client', options, expected))

    try:
        await asyncio.wait_for(trial(), 55)
        wire.confirm(native)
        print('TCP6-WIRE-OK loss, retransmission, reorder, on-link and routed flows')
    finally:
        for proc in children:
            if proc.returncode is None:
                proc.terminate()
        await asyncio.gather(*(proc.wait() for proc in children))
        for server in servers:
            server.close()
            await server.wait_closed()
        for path in paths:
            path.unlink(missing_ok=True)
        log.close()


if __name__ == '__main__':
    p = argparse.ArgumentParser()
    p.add_argument('--pack', nargs=3, metavar=('OUT', 'BINARY', 'BUSYBOX'))
    for arg in ('qemu', 'kernel', 'ovmf', 'initrd', 'efi', 'out', 'sockdir'):
        p.add_argument('--' + arg)
    opts = p.parse_args()
    if opts.pack:
        initramfs(*opts.pack)
    else:
        asyncio.run(run(opts))
