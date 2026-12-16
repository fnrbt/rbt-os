# Wave set Ji/1216-060748-3104391

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 06:07:48
- base baseline: a61e675c7f2e5a7e
- --after: RC JB
- files: 2 changed

## Description

Ji (track J int32 port, set 1, after RC R0-addr + JB): gpu_virtio.fs and gpu_amd.fs ported to os/addr.fs types. virtio-GPU cfg windows (vgpuCommon/vgpuNotify) and AMD BAR0 are MmioBase; the command page (vgpuCmdBuf) and scanout backing (vgpuFbAddr) are KPtr from pageAllocK/pageAllocContiguousK; all command-page accesses go through kRd32/kWr32/kWr64; descriptor and ATTACH_BACKING addresses go through dmaOfKva/dmaRaw; the TRANSFER offset is int64 math. Calls into still-unported files (virtio.fs vq*/virtioModern*, base.fs memzero/putx32, gpu_drv gpuFbAddr, fakeGpuTryBind) convert with `int` at the call site until their owners port them. Behaviour-neutral under fsc (units erased). Tested: OS-DESKTOP virtio scene matches the golden pixel-exact (KVM, local). (The QMP short-socket fix for test_os_desktop.sh went into JB/1216-060025.) Selftest PASS selftest-Ji-1216-060235.

## Claims (tests)

    bash scripts/test_os_desktop.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
