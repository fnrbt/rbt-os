# fsc Compiler Memory

- [Multiarch + Win32](multiarch-win32.md) — x86 32-bit backend & `--emit-win32` PE32 .exe output, sharing the x64 pipeline via `Encoding.arch64`/`CodeGen.arch`
- [Display isolation](feedback-display-isolation.md) — NEVER test wine/GUI on :1 (user's live desktop); use private Xvfb :9
- [fsc build quirks 2026-12](fsc-build-quirks-2026-12.md) — mostly FIXED 2026-12-14 (x<-if, join regs, codegen stack, printf); new clflush/sfence/wbinvd intrinsics; hex>=0x80000000 sign-extends
- [Emulator fidelity](feedback-emulator-fidelity.md) — fake GPU must act like real HW as judged by Linux i915, not match old model; never use /tmp
- [fakegpu Intel emulator](fakegpu-intel-emulator.md) — in-QEMU F#/NativeAOT Intel GPU model, Linux-verdict harness, seed state, OS takeover driver status
- [fakenic I226 NIC](fakenic-igc.md) — emulated igc NIC model, harness, multi hook; sprintf breaks NativeAOT
- [Own all bugs](feedback-own-all-bugs.md) — fix OS/compiler bugs found en route; don't hand back as "your code"; keep working
- [GC heap usage rule](feedback-gc-heap-usage.md) — GC heaps for data structures only; bulk data in out-of-heap ref-counted bufs; many small-heap procs
- [../gpu compute project](gpu-compute-project.md) — sibling F# kernel compiler (AMD done, Intel Gen12 stub); fill Intel backend when fsc reaches GPU acceleration

## Project Structure
- F# compiler that compiles F# subset → x86-64 machine code (no LLVM)
- Key files: Main.fs, Lower.fs, CodeGen.fs, ClosureConvert.fs, X64Codec.fs, BootImage.fs, Encoding.fs
- Test files: test_gc_simple.fsx, test_gc_tiny.fsx, test_obj.fsx, test_cleaner*.fsx, test_large*.fsx, test_cml.fsx
- OS kernel: 15 `.fs` files in os/, compiled via multi-file `--emit-pe`

## Architecture
- All values are 64-bit ints (no uint8/uint16/uint32 types)
- Calling convention: System V-style registers (RDI, RSI, RDX, RCX, R8, R9), overflow on stack
- R14 = context pointer, R12 = allocation pointer (cached from context)
- Mutable variables → pre-boxed (AllocBox/StoreBox/LoadBox) before closure conversion
- Lambda lifting adds extra params for captured mutable variable boxes
- See [bugs.md](bugs.md) for past bugs and fixes

## Intrinsics
- Attribute-based: `[<CompilerIntrinsic("builtin_name")>]` on functions in Main.fs prelude + userPrelude
- Lower.fs checks `m.Attributes` for CompilerIntrinsicAttribute, maps to `Builtin(name, args)`
- Memory: ptrRead8/16/32/64, ptrWrite8/16/32/64
- Port I/O: portIn8/16/32, portOut8/16/32
- CPU: cpuHlt, cpuSti, cpuCli, cpuPause, cpuMfence, cpuXchg64, cpuReadCr3
- Special: `structAt<'T>(addr)` → identity (returns addr), enables typed struct field access
- userPrelude is shared (defined once in Main.fs), used by all 4 compilation paths

## Struct Records
- `[<Struct>]` records compile to MMIO-style field access (no heap allocation)
- Field width from FCS type: byte→1, int16→2, int→4, int64→8
- Layout: sequential with natural alignment (align to field width)
- Field get → `Builtin("ptr_readN", [addr + offset])`, field set → `Builtin("ptr_writeN", [addr + offset; value])`
- `structAt<T>(addr)` returns addr as the struct "value" — `let mutable s = structAt<T> addr`
- `structLayouts` dictionary in Lower.fs maps type name → field info map
- IR.fs: `StructFieldInfo` type (with BitOffset/BitWidth) + `StructDef` variant in TypeDef
- LowerData.fs: StructDef → empty Product (no heap layout needed)
- **Bitfields**: `[<Bits N>]` attribute on fields → N bits packed into 32-bit container
  - Adjacent bitfields share a container; overflow starts new 4-byte-aligned word
  - Get: `(ptr_read32(base+off) >>> bitOffset) & mask`, Set: read-modify-write
  - `BitsAttribute(n: int)` defined in userPrelude (Main.fs), detected via `tryGetBitsAttr` in Lower.fs

## OS Kernel (os/)
- See [os-architecture.md](os-architecture.md) for two-level design (kernel + driver processes)
- Two levels: kernel (PID 0, no GC, pageAlloc only) + driver processes (each with own GC heap)
- `spawn` gives each process: 256KB GC semispaces, R14 context, cleaner table, 64KB stack
- IPC: zero-copy ref-counted msg buffers (shared phys mem) through ring buffers; cleaners auto-release on GC
- UEFI PE boot via BootImage.fs generateUefiStub
- Heap at fixed physical 2MB-10MB (4MB per semispace) — kernel boot heap
- Page allocator starts at 10MB (above GC heap) — see bugs.md
- UART COM1, PIC, PIT, PCI scan, page allocator, virtio-blk driver
- CML event system with DU-based events, array channels, closures in Wrap, WaitFlag for ISR→CML
- Virtio-net driver with MSI-X interrupts, NIC driver process + test process (ARP, ICMP ping)
- Generalized virtqueue system (vqCtx array) supporting multiple devices/queues
- xHCI USB 3.0 host controller driver + USB keyboard/mouse (HID boot protocol) + mass storage (BOT/SCSI)
- FAT32 reader: fat32Init/ReadCluster/NextCluster/ListRoot/ReadFile + readSector wrappers
- `putS` function for string output (reads byte length from object header, outputs via putc)
- String object layout: header(8: kind=4, slotCount=byteLen) + charCount(8) + UTF-8 bytes(at +16)
- **GPU abstraction**: `gpu_drv.fs` (dispatch table, IPC, detection), `gpu_virtio.fs` (virtio-GPU backend), `gpu_intel.fs`/`gpu_amd.fs` (stubs)
  - Closure dispatch: mutable function pointers (`gpuDoFlush`, `gpuDoFillRect`, etc.) set at init by backend
  - Backend registration: `gpuBindVirtio`/`gpuBindIntel`/`gpuBindAmd`/`gpuBindSw` mutable closures (avoids forward refs)
  - PCI class 03h scan in `gpuDetect()` selects best GPU; IPC process `gpuProc` serves requests via ring buffers
  - UEFI GOP info stored at physical 0x1000–0x1024 by `generateUefiStub`; read by `gopReadInfo()`
- Build: `dotnet run -- --emit-pe os/esp/EFI/BOOT/BOOTX64.EFI os/base.fs os/pci.fs os/page.fs os/virtio.fs os/scsi.fs os/ipc.fs os/proc.fs os/gpu_drv.fs os/gpu_virtio.fs os/gpu_intel.fs os/gpu_amd.fs os/net.fs os/udp.fs os/tcp.fs os/xhci.fs os/blk.fs os/fat32.fs os/jfs.fs os/vfs.fs os/ap.fs os/kernel.fs`
- Boot: `bash os/run.sh` — OVMF_CODE_4M.fd, virtio-blk, virtio-scsi, virtio-net, xHCI+USB, `-smp 1` (debugging)
- Disk images: 34MB FAT32 (`-F 32 -s 1`) for scsi_disk.img and usb_disk.img

## Multi-File Compilation
- `checkProject` in Main.fs: accepts list of `.fs` files, writes `[<AutoOpen>] module Prelude` temp file for intrinsics
- Uses dummy script to get FCS base options, overrides `SourceFiles` with prelude + user files
- `unwrapModuleDecls`: strips FCS module Entity wrappers so cross-file names share flat scope
- `lowerMultiFile`: merges all declarations into one Module, then runs through pipeline
- Each `.fs` file uses `[<AutoOpen>] module Name` header for unqualified access
- Backward compat: single `.fsx` file still works via legacy `readSource` + `GetProjectOptionsFromScript`
- OS kernel files (compilation order): base→pci→page→virtio→scsi→ipc→proc→gpu_drv→gpu_virtio→gpu_intel→gpu_amd→net→udp→tcp→xhci→blk→fat32→jfs→vfs→vmx→ap→kernel
- **Hypervisor (vmx.fs)**: Dual Intel VMX / AMD SVM support. SVM tested working (HLT guest exits correctly).
  - DR6 must be 0 (not 0xFFFF0FF0) — KVM nested validation rejects the standard initial value
  - VMRUN codegen saves/restores all callee-saved regs (RBX,RBP,R12-R15) since VMRUN clobbers them
  - CPUID codegen must save/restore RBX (callee-saved, clobbered by CPUID)
  - NPT uses standard x86-64 page table format, shared between AMD NPT and Intel EPT
  - Test server: `ssh ai` (AMD Threadripper PRO 5975WX, SVM, nested=1, QEMU 8.2.2 with KVM)
  - Boot with KVM: `os/run-kvm.sh` (uses `-enable-kvm -cpu host`)

## CodeGen Frame Size
- Frame size is dynamic: computed as max(4096, -(StackOffset) + 256) aligned to 16
- Large functions (kernel main) can use >4096 bytes of stack; old fixed 4096 caused VReg corruption
- GC push offsets use sentinels during body gen, patched after frame size is known

## UEFI Boot
- BootImage.fs generates FAT32 images with too few clusters (~8156 vs 65525 required by OVMF)
- Workaround: extract PE, create proper FAT32 with `mkfs.fat -F 32 -s 1` (64MB image), `mcopy` EFI binary
- Need separate data disk for virtio-blk (can't share boot disk)

## SMP (Multi-CPU)
- 4 CPUs: BSP (CPU 0) + 3 APs, configured via `-smp 4` in QEMU
- Per-CPU state table: `perCpuTable` (64 bytes/CPU): currentPid, idle save area (RSP/RBP/RBX), idle context ptr
- `getLapicId()` reads LAPIC ID register (bits 24-31 of 0xFEE00020)
- `getMyPid()`/`setMyPid()` for per-CPU current PID (replaces global `currentPid` in process code)
- Spinlocks: `spinLock`/`spinUnlock` using `cpuXchg64` (atomic XCHG); no-op when lockAddr=0 (pre-init)
- `schedLock` protects scheduler state, `pageAllocLock` protects page allocator
- AP trampoline at physical 0x8000: 16-bit→32-bit→64-bit mode transition
- GDT at 0x8200, data area at 0x8250 (CR3, closure, counter, IDTR, stacks, contexts)
- Boot via INIT-SIPI-SIPI broadcast to all APs; vector 0x08 → address 0x8000
- AP heap: 64 pages (256KB) per AP — closures need significant heap space
- `apReadyFlag` at 0x8300: APs spin-wait until BSP finishes all init
- **PROC_YIELDING state (=5)**: AP yield_ sets YIELDING (not schedulable) before processSwitch
  - Fixes race: READY before state saved → other CPU dispatches with unsaved registers
  - Schedulers convert YIELDING→READY under schedLock at top of each iteration
  - AP processExit: sets DEAD directly (not schedulable, no race)
  - AP sync: releases schedLock before processSwitch (SLEEPING not schedulable)
- AP scheduler: local `let rec apLoop()` inside `apEntry` (not module-level)
  - smp47 pattern: no code after processSwitch in then branch; continuation falls through
  - BSP lock-transfer pattern (yield_ holds schedLock through processSwitch) still used for BSP
- BSP keeps `currentPid` global for scheduler loop; `yield_`/`processExit`/`sync` use getLapicId to dispatch per-CPU

## Terminology
- [Proc terminology](feedback-proc-terminology.md) — "isolated procs" (ring-3, MMU) vs "native procs" (ring-0, cooperative); avoid "user procs"

## Isolated procs (ring 3)
- [SYSCALL stub clobbers](syscall-stub-clobbers.md) — stub clobbers r10 and rdx in addition to rcx/r11; C inline asm must list all of them
- [SYSCALL → F# dispatch](syscall-fsharp-dispatch.md) — stub saves user state + switches to kernel stack + calls a closure (umDispatch); new syscalls = F# code, not raw asm
- [Yield SYSCALL](yield-syscall.md) — rax=0x60 yield primitive works (ring 3 → kernel work → ring 3 resumes), verified by triple-yield test; not yet scheduler-integrated
- [Preemptive scheduler](preemptive-scheduler.md) — hybrid: native procs cooperative, isolated procs preempted via LAPIC timer ISR (CS check). Scheduler restructure DONE — isolated proc has full Ring3State + dispatch trampoline + processSwitch-based loop; yield→sched→re-dispatch cycle verified. Remaining: route timer ISR through the save path (#14), interleave native procs (#15)
- IPC shared region: kernel maps a phys page into the isolated proc's user PML4 at `umIpcSharedVa = umUserVaBase + 0x10000 = 0x80_0001_0000` with U/S=1. Top half [0..127] = kernel→ring3 (kernel pre-writes); bottom half [128..] = ring3→kernel (drain syscall reads). Bidirectional shared memory verified end-to-end.
- **fsc codegen quirks hit while building this** (workaround = extract into helpers; don't nest/chain): (a) while-loop inside if-branch breaks the *other* branch; (b) nested if/elif breaks dispatch; (c) too many sequential let/putS bindings in one function overflows fsc's `CpsEmit.emitExprBinding` recursion; (d) long `ptrWrite8 (p+N) v` byte-emitter chains compile to absurd stack frames (~40KB) — splitting into helpers doesn't fix it; (e) just *adding* functions to a big module can shift codegen into a crash elsewhere (binary grew ~400KB, crash appeared with no logic change). All the same family: fsc's codegen is fragile to function size/shape. For raw-asm emitters, prefer precomputed byte-array constants over long ptrWrite8 chains.

## Design Notes
- [Deprivileged procs design](os-deprivileged-procs-design.md) — ring-3 procs, capability/ring-IPC primary, single `yield` SYSCALL, per-process namespaces, wait-strategy abstraction, .NET-on-C-shim medium-term goal
- [Ring-3 implementation](os-ring3-implementation.md) — current working ring-3 + C-program demo: file layout, build steps, GDT/SYSCALL/PML4 cheat-sheet, gotchas (CR0.WP, fsc codegen flakiness, virtio-blk skipped)
- [Bugs to investigate](bugs-to-investigate.md) — RESOLVED 2026-05-13: both ring-3-era bugs (virtio-blk #GP + CR2=0x10000_0000_2038) were the same `genBranching` state-reset issue; fix was to remove the `restoreBaseState` mechanism
- [HW scope decisions](hw-scope-decisions.md) — IPU6 cameras out (user laptop is USB-cam); HDCP 2.2 held; USB webcams in
- [Two devices per class](feedback-two-devices.md) — every device class gets two dissimilar devices so OS APIs stay portable
- [OS under QEMU goal](goal-os-under-qemu.md) — standing milestone: usable desktop on stock QEMU (gfx, kbd, mouse); keep owned + gated
- [mdai host](reference-mdai-host.md) — physical host of this VM; borrow its KVM/QEMU for tests, conservatively; dedicated ~/fsc-offload dir
