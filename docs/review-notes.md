# Review Notes: fsc Compiler + OS

Scope: static review of the compiler and bare-metal OS, plus `dotnet build compiler/fsc.fsproj` and a full OS `--emit-pe` compile on 2026-05-10.

## Fix Status

Fixed in this pass:

- Compiler no longer substitutes zero for missing VRegs.
- The lowering bug that leaked `then` branch bindings into `else` branch lowering is fixed.
- Unknown compiler intrinsics now fail closed.
- `try/finally` now fails as unsupported instead of silently dropping `finally`.
- Ring capacities are validated as powers of two.
- TCP retransmit timers now track/double an interval instead of computing from an expired deadline.
- UEFI stub call alignment was adjusted for the compiled SysV callee.
- UEFI boot now allocates the GC heap and memory-map buffer through BootServices, hands the descriptor list to the kernel, calls `ExitBootServices`, and seeds `pageInit` from `EfiConventionalMemory` descriptors instead of a hard-coded range.
- GPU detection now decodes BAR0 as I/O, 32-bit MMIO, or 64-bit MMIO instead of truncating every display BAR to 32-bit MMIO.
- Intel/AMD GPU stubs can bind a tiny fake-GPU MMIO ABI for QEMU experiments, documented in `docs/fake_gpu_qemu.md`.

Still open:

- Large compiler-generated frames are still a scalability problem.
- Real Intel/AMD display drivers are still out of scope for the current stubs; the fake-GPU path is a test harness, not hardware emulation.

Resolved since 2026-05-10 (historical findings below kept as originally written):

- GOP metadata is now read exclusively from the allocated boot-info page (`os/rt_boot.fs`, `Raw.ctxRead64 -120`); `tools/osimg/Link.fs` now defaults `LegacyGop1000 = false` so the UEFI stub no longer writes physical `0x1000..0x1023`.
- TCP receive-side IPv4/IPv6 checksum validation (`services/network/netsvc.fs:netRxCsumOk` / `netOnIpv6`, `services/network/ipv6.fs:ip6Checksum`), 5-tuple demux (`services/network/tcp.fs:tcOnIp`), RFC 9293/5961 SEQ/ACK/RST handling, bounded `WebNet` receive flow control, and clean FIN/half-close/TIME-WAIT teardown are implemented in `services/network/tcp.fs`. (Hardened: restart TIME-WAIT deadline on retransmitted FIN; send zero-window probe ACK when closing with `c.Nxt = c.End`.)

## Findings

1. **Compiler silently emits wrong code when register state is lost.**
   - `CodeGen.loadAtom` and `loadAtomTo` print a warning and emit zero when a VReg is missing from `VRegLoc`: `CodeGen.fs:221-230`, `CodeGen.fs:240-249`.
   - Full OS compile triggers this repeatedly:
     `WARNING: loadAtomTo VReg v5942 not in VRegLoc - producing 0`.
   - This is not recoverable. The compiler still writes a bootable PE after corrupting generated code. These cases should be hard compile errors with enough IR/function context to debug the allocator/control-flow bug.

2. **UEFI handoff uses fixed physical memory without allocation or memory-map ownership.**
   - GOP metadata is written to physical `0x1000`: `BootImage.fs:98`, `BootImage.fs:136-170`; the OS later trusts that block: `drivers/graphics/gpu_drv.fs:73-80`.
   - The runtime heap is hard-coded to `0x200000..0xA00000`: `BootImage.fs:185-207`.
   - There is no `GetMemoryMap`, `AllocatePages`, or `ExitBootServices` path in the boot stub. On real firmware, those addresses may be reserved, used by firmware, or overlap the loaded PE/code/data. QEMU may tolerate this; it is not a valid UEFI ownership model.

3. **Page allocator invents a usable RAM map.**
   - `pageInit` marks `10MB..128MB` free unconditionally: `os/page.fs:41-53`.
   - All later page allocations are derived from that bitmap: `os/page.fs:55-117`.
   - This ignores actual UEFI/E820 memory descriptors, PCI MMIO windows, firmware runtime regions, ACPI/NVS, and the loaded image. Any non-QEMU layout can be corrupted.

4. **Main stack alignment is wrong when called from the UEFI stub.**
   - The stub calls compiled code after stack cleanup at `BootImage.fs:182-214`.
   - The generated main prologue assumes normal SysV entry shape: `push rbp; mov rbp,rsp; sub rsp, frameSize` with 16-byte frame size: `CodeGen.fs:1856-1867`.
   - At the UEFI call site, the stack is 8 mod 16 before `call`, so the compiled callee starts 0 mod 16 rather than SysV's expected 8 mod 16. Internal calls and any ABI-sensitive helper calls can then run misaligned.

5. **TCP retransmit timer resets deadlines incorrectly.**
   - In `checkRetransmitTimers`, after `deadline <= now`, it computes `now + (deadline - now) * 2`: `services/network/tcp.fs:130-140`.
   - Since `deadline - now` is non-positive in that branch, the new deadline is at or before `now`; the code then usually falls into the overflow guard and assigns a fixed `now + 100000000`. It never actually doubles the timeout.

6. **Networking has incomplete protocol validation and connection semantics.**
   - TCP receive path accepts packets without validating checksums, ack ranges, source/destination tuple beyond dispatcher match, or sequence windows: `services/network/tcp.fs:159-214`.
   - `tcpConnect` returns only a data ring, while send/close require caller-managed seq/ack/port state that is not returned: `services/network/tcp.fs:147-157`, `services/network/tcp.fs:259-268`. The API cannot correctly send on the connection it creates.
   - UDP/TCP checksums exist in parts, but the code has placeholder comments elsewhere and no receive-side verification.

7. **Ring buffer API relies on power-of-two capacity but does not enforce it.**
   - `ringTryWrite`/`ringTryRead` use `mask = cap - 1`: `os/ipc.fs:22-43`.
   - All current callers seem to use powers of two, but `ringCreate` accepts any integer: `os/ipc.fs:8-20`. A non-power-of-two capacity will corrupt queue indexing.

8. **`try/finally` is parsed but finally blocks are dropped.**
   - `CpsEmit.emitFromSTX` explicitly ignores `try/finally` without catch: `CpsEmit.fs:360-362`.
   - That is a semantic bug, not an unsupported-feature error. Code with cleanup compiles and silently omits cleanup.

9. **Unknown compiler intrinsics compile to zero.**
   - The catch-all intrinsic lowering case returns zero: `CodeGen.fs:1609-1611`.
   - A misspelled or newly added `[<CompilerIntrinsic>]` becomes successful codegen with a bogus value. It should fail closed.

10. **Large kernel frames indicate allocator/codegen scalability problems.**
    - Full OS compile prints many frame sizes in the 20KB-65KB range; example `xhciWriteEpCtx` is `65952` bytes.
    - The compiler enforces a minimum 4KB frame plus 256 bytes of headroom in every function: `CodeGen.fs:1937-1941`.
    - This is expensive for interrupts/process stacks and makes stack sizing brittle. It also hides actual push/headroom requirements instead of proving them.

## Verification

- `dotnet build compiler/fsc.fsproj` succeeds with warnings.
- Full OS PE compile succeeds:
  `dotnet run --project compiler/fsc.fsproj -- --emit-pe /tmp/fsc-review-BOOTX64.EFI ... os/kernel.fs`
- The OS compile produced repeated VReg missing warnings and still wrote `/tmp/fsc-review-BOOTX64.EFI`.
- After the VReg and boot fixes, full OS PE compile succeeds without VReg-missing warnings:
  `dotnet run --project compiler/fsc.fsproj -- --emit-pe /tmp/fsc-fakegpu-BOOTX64.EFI ... os/kernel.fs`
- QEMU smoke boot reaches the kernel after `ExitBootServices` and reports page allocator initialization, then is terminated by the test timeout:
  `[fsc] Booting...`, `[PIC] Disabled`, `[PAGE] 47556 free pages`, `[PCI] Bus scan:`.

## GPU Experiment Notes

- Local disk is tight but usable for this pass: root has about 4.4GB free; repo is about 405MB. I did not attach a host disk because no QEMU source build was needed.
- Installed QEMU already has `edu`, `ivshmem-plain`, `bochs-display`, `VGA`, `ramfb`, and `virtio-gpu-pci`. That is enough for staged device experiments without a custom QEMU build at first.
- The lowest-risk path is not emulating i915/amdgpu. Instead, add a fake PCI display device with Intel or AMD vendor IDs and a tiny BAR0 register ABI, then compare fsc and a small Linux driver against that same ABI.
- `edu` is useful for learning QEMU PCI/MMIO mechanics, but it is not a display device and cannot stand in for scanout without QEMU-side display work.
- A host/guest loop now works with QEMU `ivshmem-plain`: `scripts/run_fake_gpu_ivshmem.sh` boots fsc, the kernel writes test bars into the shared BAR framebuffer, writes the fake-GPU flush register, and the host watcher writes `/tmp/fsc-fakegpu.ppm`.
- The strict ivshmem proof now passes: `REQUIRE_FLUSH=1 scripts/run_fake_gpu_ivshmem.sh` reports `saw_pixels=1`, `saw_flush=1`, checksum `0x00ff0000`.
- The experiment exposed and fixed a useful high-MMIO compiler/runtime issue: QEMU maps the `ivshmem` BAR above 4GB here, and the original repeated `ptrWrite32 (bar + off)` path could fault at a bad doubled address like `0x1800000044`. The current fake-GPU path uses an explicit base-plus-offset MMIO write intrinsic plus identity-maps the BAR before touching it.
- The broad early `pciScan` path now returns under QEMU and prints host bridge, ISA bridge, IDE, ACPI bridge, and `ivshmem` at `2.0`. The fake-GPU ivshmem probe now uses a bounded PCI search instead of a hardcoded `00:02.0` probe.
