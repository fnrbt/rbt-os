# OS architecture — historical implementation notes

The current contract is [OS service blocks and authority](../../../../os/ARCHITECTURE.md).
The implementation details below describe an earlier build, not a template for
new code. In particular, a ring number is not permission to use a service.

## Overview
Microkernel-style: kernel (PID 0) manages hardware init + scheduling with no GC.
Each driver/service runs as a spawned process with its own GC heap, able to use
full F# runtime features (closures, DUs, CML combinators, arrays, strings).

## Level 1: Kernel (PID 0)
- Runs inline in kernel main — no GC heap (uses the boot-time heap, which is shared)
- Uses `pageAlloc` for all memory (raw physical pages)
- Responsibilities: UART, PIC, PCI scan, page allocator, IDT, LAPIC, scheduler
- Hardware init (probe + basic setup) can happen here, but driver logic should not

## Level 2: Driver Processes (PID 1+)
- Each created via `spawn`, gets its own:
  - GC heap: 256KB semispaces (from/to) allocated via `pageAllocContiguous`
  - R14 context: allocPtr, allocEnd, from/to bases, heap size
  - Cleaner table: per-process (1 page, 256 entries)
  - Stack: 256KB (64 pages) — deep closure nesting needs large frames (≥4096B each)
- Can freely use: closures, DUs, CML events, arrays, strings, combinators
- Each driver is an isolated process — no shared mutable state

## Inter-Process Communication (Zero-Copy)
- **Ring buffers**: lock-free SPSC (`ringCreate`, `ringTryRead`, `ringTryWrite`)
- **Ref-counted message buffers**: `msgAlloc`/`msgAddRef`/`msgRelease`
  - Allocated from slab allocator (page-backed, not in any process's GC heap)
  - Shared physical memory — all processes see the same buffer, no copies
  - Ref count tracks how many processes hold a reference
  - Cleaners/finalizers: when a process's GC collects a msg buffer reference,
    the cleaner automatically calls `msgRelease`, decrementing the ref count
  - When ref count hits 0, buffer returns to slab free list
- **Zero-copy data flow**: the producer fills an out-of-heap buffer and grants
  the consumer access to the required region through an explicitly wired
  endpoint. No buffer address crosses the process boundary.
- **CML events**: `sync`/`trySync` with `Recv`/`Send`/`Choose`/`Wrap`/`Always`/`Never`
  - Processes can block on `sync` (scheduler puts them to sleep)
  - `WaitFlag` for ISR→process wakeup

## Target Driver Processes
Each should be a `spawn`ed process with its own GC heap:
- **SCSI driver**: virtio-scsi init, command submission, sector read/write
- **USB/xHCI driver**: xHCI init, port enumeration, device management
- **Block device abstraction**: routes read/write requests to SCSI or USB MSC
- **FAT32 filesystem**: takes readSector requests via ring buffer from block device
- **JFS filesystem** (`os/jfs.fs`): journaling FS on USB disk, IPC dispatch loop
  - On-disk: superblock(0), journal(1-1025), inode bmp(1026), block bmp(1027-1035), inodes(1036-2059), data(2060+)
  - Supports: mkfs, mount, mkdir, create, read, write, unlink, rmdir, xattrs, metadata journaling
  - Communicates via ring IPC (fsReqRing/fsRespRing) — VFS sends FS ops, JFS executes and responds
  - Dispatch loop uses `while` (not `let rec`) due to compiler closure bug
- **VFS layer** (`os/vfs.fs`): capability-based virtual filesystem
  - Sits between clients and FS backend (JFS), enforces permissions via caps
  - Share labels (xattr `s:NAME`), per-label permissions (xattr `p:NAME`), capability handles
  - MAKE_CAP creates restricted view, MOUNT gives process a mountId for that view
  - Client protocol: LOOKUP, READ, WRITE, CREATE, DELETE, LIST, STAT, DEFINE_SHARE, SET_PERM, MAKE_CAP, MOUNT
  - Dispatch loop uses `while` with `putd op` codegen stabilizer (see bugs.md)
- **NIC driver**: already spawned (`nicDriverProc`)
- **Net test**: already spawned (`netTestProc`)
- **Keyboard/Mouse**: input event processing

## Historical state
- Hardware init (PCI probe, virtio setup, xHCI enum) runs inline in kernel main
- Block drivers (SCSI, USB MSC) run as spawned processes via ring IPC
- FAT32 reader runs as spawned process on SCSI block driver
- JFS runs as spawned process on USB block driver, serves VFS via FS ring protocol
- VFS runs as spawned process, mediates client access to JFS with capability-based permissions
- NIC runs as spawned driver + net stack process (ARP, ICMP, UDP, DHCP, DNS, TCP)

## IPC ownership

An endpoint grant defines who can submit or receive messages. A failed send
does not transfer the message. The sender must retain it for a retry or release
it, including any attached grants. See the current contract for teardown.
