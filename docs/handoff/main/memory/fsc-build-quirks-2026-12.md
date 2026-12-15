---
name: fsc-build-quirks-2026-12
description: As of 2026-12-14 the full OS build stack-overflows in fsc codegen unless run with ulimit -s 1048576; plus two fsc literal/printf bugs
metadata:
  node_type: memory
  type: project
  originSessionId: 41392710-c308-4c7b-8992-b85d953b8361
  modified: 2026-12-14T23:10:16.376Z
---

Found 2026-12-14 while adding fakegpu/regs/intel_regs.fs (Intel GPU emulator work, see [[multiarch-win32]] for other pipeline notes):
- Full OS `--emit-pe` build overflows the stack in fsc codegen even on the unchanged kernel file list; `ulimit -s 1048576` makes it build.
- `scripts/run_fake_gpu_vfio_user.sh` OS file list is stale: missing `os/user_blobs.fs` and `os/usermode.fs`, so kernel.fs fails to type-check.
- Hex literals >= 0x80000000 become negative and sign-extend in fsc, so they never equal a `ptrRead32` result — use bit-number constants / `[<Bits>]` fields.
- `printfn` with >=3 format args prints garbage for the 3rd arg (host-run path).

**Why:** these look like regressions/bugs to fix, not intended behaviour.
**How to apply:** use the ulimit workaround for OS builds until the codegen recursion is fixed; avoid large hex literals in OS code.

Also found 2026-12-14 (track J, Intel driver):
- **Codegen bug:** inside a function, `gW <- if c then a else b` (module-level mutable) or `arr.[i] <- if ...` stores 0 regardless of branch. Workaround: `let v = if ... in gW <- v`. Same latent pattern at `os/tcp.fs:115` (retransmitIntervals). Repros in that session's scratchpad trackJ/repro/ (r2/r3/r4.fsx) — may be gone.
- Compiling a `.fsx` writes a temp copy to `$TMPDIR/<samename>`; if TMPDIR is the source dir it overwrites the source.
- kernel.fs never reaches `gpuDetect` because `usermodeRunIsolated ()` doesn't return; gpu_drv.fs got `gpuTryBindIntelEarly` so Intel binds from the early PCI scan.

**FIXED later on 2026-12-14 (track K):** `x <- if` miscompile (LIRToSTX.fs valueChildren), join-register clobber in CodeGen.fs MultiLabel (was live in OS code), codegen stack overflow (iterative walkers + 512 MiB compiler thread; `FSC_NO_BIG_STACK=1` disables), printf 3+ args (Lower.fs). New intrinsics: cpuClflush, cpuClflushopt, cpuSfence, cpuWbinvd, cpuRdmsr/cpuWrmsr (aliases of cpuReadMsr/cpuWriteMsr). ulimit no longer needed. Hex-literal sign extension is F# int semantics, not fixed.
