---
name: os-ring3-implementation
description: "Concrete details of the working ring-3 + C-program loader in the fsc OS — file layout, build steps, gotchas"
metadata: 
  node_type: memory
  type: project
  originSessionId: 23f5f174-292d-4cbb-9795-687c8cff0918
---

# What works

A C program compiled by clang runs in ring 3 with its own page table, calls a SYSCALL into the kernel, gets a response. End-to-end: `os/user_blobs.fs` (generated from `user/hello.elf`) → `os/usermode.fs:umElfLoad` → IRETQ → SYSCALL → UART output → "Hello from C in ring 3!" on serial.

# Key files

- **`os/usermode.fs`** — all ring-3 plumbing in one module. GDT/TSS construction, raw-bytes stubs (reload-GDT, SYSCALL entry, IRETQ-to-ring-3, #PF handler), per-process PML4 creation, U/S page mapping, ELF64 loader.
- **`os/user_blobs.fs`** — *generated* by `user/build-hello.sh`. Contains `helloElf : int[]` (4712 bytes) and `helloElfLen`. Regenerate after any C source change.
- **`user/hello.c`** — the test program. Calls a single `0x55` syscall with the char in RDI.
- **`user/build-hello.sh`** — clang build with `-mcmodel=large -ffreestanding -nostdlib -static -Wl,--image-base=0x8000000000`. The image base is what places PT_LOAD segments in PML4[1] so they don't conflict with the kernel-shared PML4[0].
- **`user/emit-blob.py`** — converts a binary file to an F# `int[]` literal in a module.

# Build / run

```
bash user/build-hello.sh          # rebuild hello.elf + regenerate os/user_blobs.fs
dotnet build                       # build fsc itself
dotnet run -- --emit-pe os/esp/EFI/BOOT/BOOTX64.EFI \
  os/base.fs os/pci.fs os/page.fs os/virtio.fs os/scsi.fs os/ipc.fs os/proc.fs \
  os/gpu_drv.fs os/gpu_virtio.fs os/gpu_intel.fs os/gpu_amd.fs \
  os/net.fs os/udp.fs os/tcp.fs os/xhci.fs os/blk.fs os/fat32.fs os/jfs.fs os/vfs.fs \
  os/vmx.fs os/ap.fs os/user_blobs.fs os/usermode.fs os/kernel.fs
bash os/run.sh                     # boot in QEMU
```

`os/user_blobs.fs` goes right before `os/usermode.fs` in the compile list.

# Architecture cheat-sheet

- GDT: kernel CS=0x08, kernel SS=0x10, user SS=0x18, user CS=0x20, TSS=0x28 (16-byte system descriptor). Chosen so STAR MSR makes SYSCALL/SYSRET CS+SS line up.
- STAR = `(0x10 <<< 48) ||| (0x08 <<< 32)`. LSTAR points at the syscall stub. FMASK clears IF on entry. EFER.SCE set.
- TSS.RSP0 holds the kernel stack for ring-3→ring-0 interrupt transitions.
- Per-process PML4: `umCreateUserPml4` allocates a fresh PML4, shallow-copies kernel's `PML4[0]` (pointer to kernel's PDPT — covers entire low-VA kernel + identity-mapped RAM + MMIO). User mappings go in `PML4[1]+` (private). User VA base = `1 <<< 39` = `0x80_0000_0000`.
- `umMapUserVa pml4 va phys flags` walks PML4→PDPT→PD→PT, allocs intermediate tables with U/S=1 as needed, sets leaf PTE.
- Isolation is enforced by the MMU: kernel addresses < 0x80_0000_0000 walk PML4[0] which inherits U/S=0 from kernel — ring 3 gets #PF.

# CR0.WP gotcha

UEFI sets CR0.WP. The kernel's PML4 from UEFI is in a write-protected page, so even supervisor writes to it fault. **Don't modify the UEFI PML4 directly** — always allocate a fresh PML4 and copy entries by value. The legacy `umMarkUser4k` (which patched the kernel PML4) does need to toggle WP off briefly.

# C program ABI

The test program issues `syscall` with RAX=0x55, RDI=char. The SYSCALL stub:
1. Stores RAX→`umOff_LastSyscall`, RDI→`umOff_LastArg`, increments syscall count
2. `mov dx, 0x3F8; mov al, dil; out dx, al` (writes char to COM1)
3. `sysretq`

Stays on the user stack (no SS switch since handler is short and doesn't push much). For a real OS, swap to RSP0 via SWAPGS+gs-base.

# fsc codegen instability — RESOLVED 2026-05-13

Was: kernel image at certain sizes triggered a kernel-time #PF at `CR2=0x10000_0000_2038` somewhere in `umMaterializeElf` / `umElfLoad`; `umLog` lines were load-bearing. Root cause turned out to be the `restoreBaseState` mechanism in `genBranching` for `Low.MultiLabel`. See [[bugs-to-investigate]] for full write-up. `umLog` lines are now ordinary diagnostics; strip freely.

# Pre-existing kernel issues — RESOLVED 2026-05-13

- `virtioBlkInitQueue ()` #GP: same root cause as above. Full BLK init (queue + sector-0 read + boot-sig check) is restored in `os/kernel.fs` and works.
- `currentCS` defaults to 0x38 (UEFI). After our `lgdt`, set it to 0x08 explicitly so any later IDT entries use the right CS selector. (Still applies.)

# What's still TBD

- Kernel CR3 not yet restored on syscall entry — `usermodeJumpRing3` saves it to `umOff_KernelCr3` but no return path. Fine for one-shot demo; needed for scheduling between processes.
- No PCID — every CR3 switch flushes TLB.
- SYSCALL handler runs on user stack (technically dangerous; user could fault us via pathological RSP). Move to RSP0 via SWAPGS+GS-base when adding multiple processes.
- ELF loader doesn't honor PT_LOAD flags — all pages get R/W/U. Add W-bit gating and an NX path when that matters.
- No `exit` syscall — programs spin forever after their work.
- Only one user process — no scheduler integration. Spawning more requires repeating `umCreateUserPml4` + ELF load per process, plus a CR3-swap in the scheduler.
