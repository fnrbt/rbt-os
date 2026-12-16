# Track H: hypervisor (VMM in the fsc OS), handoff (wind-down 2026-12-16)

## Owned
- `os/vmx.fs`: SVM and VMX behind one interface, NPT/EPT, vCPU load/run, XSAVE/XCR0 switch, stub bytes.
  - Historically generated from `H/src/vmx_head.fs` + `src/stubs.fs` (from `scripts/hv_stubs.sh`) +
    `src/vmx_body.fs` by `src/mkvmx.sh`. The src copies in handoff/H/src match H.2's vmx.fs exactly.
    Editing vmx.fs directly is fine; only regenerate the stub block when hv_stubs.S changes.
- `os/hv_dev.fs`: platform devices (x2APIC LAPIC, IOAPIC, PIT, 16550, CMOS, PIC stubs), MMIO decoder, GPA->host.
- `os/hv_virtio.fs`: virtio-mmio transport + backend procs (console, blk RAM disk, net local ARP/ICMP responder).
- `os/hv_vmm.fs`: VMM proc per guest, one proc per vCPU (HVM_* messages on down/up rings), Linux boot loader,
  fw_cfg options, reboot loop, teardown with leak check, soak mode.
- `os/HYPERVISOR.md`: design, proc layout, message kinds, verdict matrix, gaps.
- `harness/hv/`: hv_run.sh, hv_claim.sh, mkinitrd.sh, hvtest_virtio.sh; `scripts/hv_stubs.{S,sh}`.

## Landed today
- Nothing of H has landed yet (both sets below are pending).

## Pending sets (R exports them to docs/handoff/H/sets/)
1. **H/1216-103345-2081766**, --after L/1216-052705-1238971. Sets 1+2 combined; replaces all earlier H sets.
   - VMM proc + proc per vCPU, rings only; SVM (VMX symmetric, untested); devices; virtio console/blk/net;
     Linux boot; teardown/leak check; soak. Removes the old intrinsic-based vmx.fs and kernel.fs hvInit.
   - Claims: `bash harness/hv/hv_claim.sh test`, `bash harness/hv/hv_claim.sh linux`.
     hv_claim.sh now defaults to local KVM (HV_REMOTE=local). Selftest PASS selftest-H-1216-103201 (local).
   - Earlier evidence (remote nested-SVM pool, 1 vCPU): test, Linux shell, reboot PASS; soak PASS
     (21 boots, 342 I/O rounds over 600 s, free pages equal at boot 2 and 21, teardown OK).
2. **H.2/1216-094115-508487**, --after H. int32 bug fixes only (fsc style, no helpers), files vmx.fs + hv_vmm.fs:
   fw_cfg sel|size packing as int64; boot PDE/GDT as 32-bit halves; VM_TSCHZ in int64; CPUID leaf u32 +
   zero-extended results; MSR >>> masked; "not local" sentinel -2 and x2APIC RDMSR validity by register;
   initrd_addr_max unsigned; MMIO decode failure test d = -1; VM_TSCHZ use-after-free after vmTeardown.
   Claims: `HV_REMOTE=local bash harness/hv/hv_claim.sh test|linux`; selftest PASS selftest-H.2-1216-084740.

## Unsubmitted work: handoff/H/overlay/ (see overlay/NOTES.txt for state of each)
- `h3_strings/`: string sites -> RB7's rt_str (strCopyBytes/strByteLen/strByteAt). Not built/tested.
  Submit --next --after H.2,RB7.7 (RB7.7/1216-075109-1932900).
- `h4_disk/`: virtio-blk on V's bdev (FSCVM-<name> partition). Passed once before int32 work; needs rebase on H.2.
  Chain --after H.3,V5.
- `port_int32_ref/`: withdrawn full int32 port (reference for the v1-layer port).
- `next_features/`: gpu/input/acpi/vmnet/chunked-RAM WIP from 12-15, never booted.
- `smp_trace/`: debug instrumentation for the SMP stall.
- rbt-compiler: no H work there.

## Open bugs
- **2 vCPUs with a proc per vCPU stall under ttyS0 load** (not claimed; HYPERVISOR.md Gaps).
  Evidence (smp_trace dumps, nokaslr): vCPU0 sits in io_serial_in (+0x2c, the LSR poll) with IF=0 and
  IRR=0xfb (CALL_FUNCTION IPI) pending, irqwin=1, making only ~600 exits/s (~1.6 ms per exit, about one
  scheduler quantum); vCPU1 waits in smp_call_function_many_cond or halts. Guest reports RCU stalls; an NMI
  from the other CPU unblocks it. Also seen: vCPU1 halted with IF=1 and IRR=0xfb pending in consecutive
  10 s dumps (still making ~250 exits per interval), so a delayed injection to a halted vCPU is NOT ruled
  out; leading suspect is still the per-exit cost. Ruled out: UART model correctness (1 vCPU passes soak),
  RDQ ordering (fixed in H).
  Next: count yields/scheduler rounds per vCPU exit; make LSR/IER/MSR reads local in the vCPU proc
  (shadow), or use console=hvc0 for the guest console; then re-run GUEST_SMP=2.
- **VMX is completely untested** (no Intel host).
- **Console slow when nested**: 20-40 ms per guest line (UART exits).
- **int32 hazards left for the port** (not fixable in fsc style): hvM32 = (1 <<< 32) - 1 is 0 at int32;
  every 64-bit value through ptrRead64/ptrWrite64/msgRead/WriteI64, cpuRdtsc, MSR/CR reads, putx is truncated.
- `net eth0: Unexpected TXQ (0) queue failure: -5` after guest halt: harmless, pre-existing.

## Next steps, in order
1. Watch H and H.2 land; fix if red (claims run local KVM; nested SVM works on the dev VM).
2. Submit h3_strings (build + selftest first).
3. Rebase h4_disk on H.2/H.3, selftest with DISK=1, submit --after H.3,V5.
4. When RC's v1 layer lands (units/raw/addr/hw/dma/time/rt/stubs): redo the int32 port ON THE LAYER.
   Use port_int32_ref for the type decisions and hazard list, but no local helpers: stub calls through
   stubs.fs (hvCall0/1 sites map to callRaw*: `callRaw2 (code at slot+8) 0 arg`, stub bytes unchanged,
   arg stays in RSI), time via time.fs, units on every dimensioned number. hvCpuLock -> a pageAlloc'd word
   (never the address of a heap array); GET_ID strings -> strByteAt or byte constants.
5. SMP stall (above).
6. Later goals: vmnet --after N2 (set 5 N2/1216-041909-211530; Wraps must be pure), gpu/input/acpi from
   next_features, distro (mkdistro.sh), final report.

## Rulings to keep
- Layer first (LAYER_NOTICE): abstract hardware, no compiler/runtime knowledge outside rt.fs/stubs.fs,
  F# units everywhere; an int->int64 widening alone is rejected; no local helper layers.
- Native-entry contract (rbt a2f82bc5): H stubs are all raw (group A); call_raw* takes the code address.
- Freeze: no new intrinsics/prelude changes, no new fake-closure stub calls or ISR stubs calling F#.
- Processes interact only via rings (+ refcounted bufs); ISRs only set WaitFlag/wake.
- Guest RAM from pageAlloc, never a GC heap; no proc-heap pointers in module mutables.
- No remote pool use (since 12-16 09:00); local KVM through b launchers only, <= 3 VMs per track.

## External inputs
- Linux guest kernel: Ubuntu vmlinuz-7.0.0-48-generic (cached by the harness under fakegpu/runs/.kernel/),
  sha256 f913bd9c704ac8a5fc7f06603d8edc5f93714e9ebadade2a846c4cb0beb410a3. Any x86-64 bzImage with
  virtio_mmio/console/blk/net works (KERNEL=).
- initrd: built per run by harness/hv/mkinitrd.sh from Ubuntu busybox-static 1:1.37.0-7ubuntu1.
- Distro (mkdistro.sh, not run): Debian 12 nocloud qcow2 build 20261209-2687, SHA512
  644f6a0920e65145731615b3de5da3de0fa4e56ea50bbda9700abda6c68fbfcf0c387c2f9cfe478e6f396cbaa41088c56058cf0078cd2a480a856149b1f12106,
  packages from snapshot.debian.org 20261209T000000Z.
- Agreements: J compositor protocol v1 (src/COMP_CLIENT_API.txt); M 16 MiB bufs/buf caps; N2 set 5 unregister;
  V FSCVM- partitions (V5), NVMe 512 B LBA; RB7 rt_str (RB7.7).
