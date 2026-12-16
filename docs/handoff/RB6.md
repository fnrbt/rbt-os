# RB6 handoff (2026-12-16 wind-down)

Track RB6 (stream W7 of the move to rbt-compiler). The coordinator is main; RC leads the switch and merges rbt branches.

## What RB6 owns
- `tools/rbtcov/`: the rbt coverage meter. Per os file it runs rbt's F# front end, lowering and AOT, and produces a status table, FCS int32-port error counts and unresolved externals. `--audit` runs the RC.md 9.3 globals audit.
- `tools/hostbuild/`: the layer-v1 host build. This is a .NET simulated machine:
  - HostMem: distinct kva/phys/dma bases, guard pages, MMIO windows, ports.
  - VirtualClock.
  - HostIrq: LAPIC and MSI.
  - COM1.
  - HostPci over fakegpu's IPciDeviceModel.
  - The fakenic I226 model on the host bus.
  - host Raw (internal to the layer).
  - Stand-ins for layer files that haven't landed.
  - An overlay generator (FCS, parse-only).
  - Tests (175 checks).
  - The host-clean meter (`meter.sh`).
  - The raw.fs parity check (`check_raw_parity.sh`).
- rbt (earlier today, all merged into rbt `fsc-os`): branches `fsc-os-w7` (5c512101) and `fsc-os-w7b` (64398a91: heap-entry roots, per-root slot sets). Neither was pushed. Both worktrees (/home/dave/Dev/rbt-compiler-wt/w7, w7b) are clean.

## Landed today
Nothing from RB6. All of its sets are still queued.

## Pending sets (R exports them to docs/handoff/RB6/sets/)
| set | id | --after | claims |
|---|---|---|---|
| RB6 | 1216-071237-1351443 | (none) | `bash -n tools/rbtcov/*.sh && python3 -I -c "import ast;ast.parse(open(\"tools/rbtcov/summarize.py\").read())"` |
| RB6.hb | 1216-104515-2471915 | (none) | `tools/hostbuild/build.sh . .cache/hostbuild-claim` |
| RB6.hb.2 | 1216-104621-2499666 | RB6.hb, RC.30 | same build.sh claim |
| RB6.hb.3 | 1216-104919-2624833 | RB6.hb.2, RC.23 | `bash scripts/check_hw_abstraction.sh --report`; the build.sh claim |

- **RB6.hb**: the whole host build.
  - Tree gate: it applies only to layer-v1 trees, marked by `os/raw.fs` existing. Master's R0 addr.fs uses the stand-ins.
  - `rt.fs`/`rt_boot.fs` are always the host's own. Those files are the runtime, and the host is a third runtime.
  - The tests switch to the tree's layer files only once those files define every public name in the stand-ins. Until then the tree's layer files only have to compile on the host (Layer.Tree).
  - `meter.sh` refuses without `$OUT/OK` (a passing build.sh run) and refuses on errors outside `os/*.fs`.
  - The meter's skip list follows the ALLOW list in `scripts/check_hw_abstraction.sh`:
    - not compiled: rc_attrs units raw addr addr_k time mem hw dev pci_enum rt rt_boot stubs dma;
    - compiled but not counted: rt_str page rt_heap pci_compat.
  - HostPage stubs: pageTlbFlushAll (M7a), plus pageMapIdentityRangeWbP, pageUnmapRangeP and pageAnyMappedP (RC.29).
  - Host Raw has `scratch` (RC.28).
- **RB6.hb.2**: RC.30's length rule in the stand-ins.
  - kCopy/kZero take int<bytes> and live in addr; they are memmove-safe.
  - kCopyL/kZeroL take int64<bytes>.
  - kFlushRange, kSum64, kEq and crc32* take int<bytes>.
  - It also adds RB3's rt.fsi additions to the host rt for M's ipc.fs:
    - cleanerKindWithAdopt: adopt never runs, because all host procs share one heap;
    - gcPressureAdd: clamped at 0, counts toward the gcSafePoint threshold;
    - gcCleanersLiveAll.
  - The description says `REMOVES RB6.hb`, because kCopy/kZero move from standin/mem.fs to standin/addr.fs.
- **RB6.hb.3**: main's ruling, wired into RC's lint.
  - `tools/hostbuild/check_raw_parity.sh`: every public top-level name in os/raw.fs, in any #if branch, must also be defined in `tools/hostbuild/layer/Raw.fs`.
  - `scripts/check_hw_abstraction.sh` runs it, enforced even with --report.
  - Host Raw gains the 12 rbt-runtime names from RC.28's raw.fs as HostFault stubs.
  - Selftest on RC's chain: 63 names, all present.

All four passed their selftests. If RB6.hb fails at the gate, rerun its claim on the candidate tree and fix in `tools/hostbuild`. The overlays are in the scratch dir (`trackRB6/hb`, `hb30`, `par`, `ov`) and match the submitted sets.

## Unsubmitted work
None. Every overlay matches its pending set. Nothing is half done in rbt.

## Open bugs / known gaps
- RC's layer still lacks 25 names that the stand-ins define. RC confirmed all of them are layer API that will land:
  - kStaticBlock, vectorAlloc, lapicEoi, lapicBase;
  - overlay/overlayAt/overlaySize/overlayStride;
  - spinLockK/Irq, spinUnlockK/Irq;
  - gva*, kCas64, kIsNull, kRdDma/kWrDma, dmaAdd;
  - pciFindClass/pciFindId/pciEntBdf/pciRescan, which RB8 adds to hw.fsi via V's pci_enum.

  Until all 25 land, the tests run on the stand-ins (v1 .fsi shapes). When a name lands, nothing needs to change: the switch is automatic. Keep the "define every public name" rule (RC said so).
- The meter on master reports host-clean 14/54 (`RB6/meter_master_host_clean.tsv`). The top missing names are the prelude ptrRead*/ptrWrite* intrinsics (`RB6/meter_master_missing_names.tsv`).
- The test tree `trackRB6/tree13` has no fakenic, so build.sh stops at the fakenic step there. That's a gap in the test tree, not a bug in the tool.

## Next steps, in order
1. Watch RB6.hb, then RB6.hb.2 and RB6.hb.3, through the gate. If one fails, fix it, run `w selftest`, then `w submit <track> <overlay> --replace` with the same claims and --after.
2. The igc.fs port (the layer-v1 pilot). Main assigned it to a fresh agent. Everything is in `RB6/HANDOFF-igc-pilot.txt`:
   - base: I3.2/1216-104748-2594096, which is `trackI/wave10/os/igc.fs`; chain the port --after I3.2;
   - main's ruling: igcProc allocates a driver-state record in its own heap and passes it down. The record holds rxNextQ: int[] and the other proc-only mutables. Revert the igcRxNextQ raw-page words. There are no module-level mutable arrays. Write the pattern in the set description;
   - dependencies: RC layer sets, RB8 (ex-RB7) pci.fs/page.fs/irqWaitAlloc, and RB3's generic ISR stub;
   - host-test plan: the fakenic I226 is already on the host bus (`devices/IgcModel.fs`).
3. When RC's layer files define every stand-in name, check that the tests run on the tree files. build.sh prints which files it uses (`layer: <f> <- ...`).
4. Keep the host fakes in step with the layer.
   - New raw.fs names now fail the lint (RB6.hb.3).
   - New page.fs/base.fs functions that layer files call need a line in `layer/HostPage.fs`. RC and M have asked for these (pageTlbFlushAll and the RC.29 trio).

## Rulings to keep
- Layer v1:
  - offsets and sizes are int<bytes>;
  - the length rule: int<bytes>, with L forms taking int64<bytes>;
  - opaque value types are used only through accessors;
  - lyr* names are layer-internal (in host copies they become `internal`);
  - only layer files open Raw;
  - Deadline is a measured int64, accepted as not opaque on the host;
  - there are no value-struct records in the OS layer.
- Host build:
  - rt.fs and rt_boot.fs are runtime-specific, and the host provides its own.
  - Raw parity is enforced: any raw.fs addition carries its host version, a body over HostMem/HostIrq/VirtualClock or `unsupported "name"` (main, 12-16).
- Heap rule (main, 12-16): driver-private mutable state lives in a record that the driver proc allocates in its own GC heap and passes down. Module-level mutables are only for scalars that the kernel or ISRs must see. Raw pages hold only device-visible memory and buf-handle maps.
- OS source changes go through `tools/wave/w`, normally by the owning tracks. Don't edit os/ in /home/dave/Dev/fsc directly.
- rbt rules: work only on own `fsc-os-*` branches; no push, no master, no publish-nuget; skip the JS build; keep test-native green.
- Builds run locally (the mdai pool has been off since 09:00 12-16). Paths under .cache can't be offloaded anyway.

## External inputs
None beyond the repo. The host build needs only the .NET 10 SDK, FSharp.Compiler.Service 43.12.204 and FSharp.Core 10.1.403 (pinned in `gen/Gen.fsproj`), plus the repo's fakegpu/ and fakenic/ sources.

## Files in handoff/RB6/
- `HANDOFF-igc-pilot.txt`: the igc port plan, dependencies, base and main's driver-state-record ruling.
- `meter_master_host_clean.tsv`, `meter_master_missing_names.tsv`: the meter baseline on master (14/54).
