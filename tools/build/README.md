# tools/build/b: shared build service

One content-addressed store for everything the agents keep rebuilding:
the compiler, the model `.so`, QEMU, the OS EFI, the Core tests and
RegsCheck. Each build is keyed by a hash of its inputs. Concurrent requests
for the same key wait on a single build, and finished builds are immutable,
so they can be shared. A *pinned run* gives a test fixed copies of all of
these plus snapshots of the harness scripts. Edits and rebuilds made while
the test runs cannot reach it.

## Commands

```sh
tools/build/b path rbtc           # compiler built from tools/build/rbt.pin in ../rbt-compiler
tools/build/b path osimg          # native EFI linker
tools/build/b path driver-buttons # standalone ACPI button actor, no kernel sources
tools/build/b path protocolgen    # SDK F# contract checker and generator
tools/build/b path kernel         # kernel object, not a bootable image
tools/build/b path efi            # OS EFI (default file list = os/files.txt)
tools/build/b path efi --files-from my-files.txt
tools/build/b build rbtc so efi    # several at once ("comp key path" per line)
tools/build/b warm                # background build of rbtc efi coretests regscheck; returns at once
tools/build/b run CMD ARGS...     # pinned run (below)
tools/build/b publish so          # build the .so from source, then atomically replace the legacy .so
tools/build/b publish qemu        # build QEMU from source, then point models/gpu/qemu/prefix at it (symlink swap)
tools/build/b status              # current keys, builds in progress, running pinned runs
tools/build/b gc [--keep N] [--dry-run] [--runs-older-than DAYS]
```

Components:

| comp | inputs (hashed) | recipe | artifact |
|---|---|---|---|
| `rbtc` | pinned compiler revision and build recipe | .NET build | RBT compiler |
| `osimg` | linker project and encoder sources | .NET build | `osimg.dll` |
| `so` | `models/gpu/Core` (not Tests/Replay), `models/gpu/Native` sources | `dotnet publish -c Release -r linux-x64` (NativeAOT) | `libfakegpu_model.so` |
| `coretests` | `models/gpu/Core` incl. Tests | `dotnet build` | `out/FakeGpu.Core.Tests.dll` |
| `regscheck` | `models/gpu/regs` | `dotnet build` | `out/RegsCheck.dll` |
| `qemu` | `models/gpu/qemu/{build.sh,qemu-version.sh,patches,device,abi,stub}`, ABI header, gcc version | a snapshot of **the owner's `build.sh`**, run in a private incremental work tree (`KEEP_SRC=1` when version, patches and build.sh are unchanged) | `prefix/bin/qemu-system-x86_64` |
| `native:<dir>` | any NativeAOT shared-library project in `<dir>` (e.g. `native:models/nic/Native`, `native:models/hid/Native`): its sources, its `ProjectReference`s (followed, with `$(Prop)` defaults resolved), and out-of-dir `<Compile Include="../x.fs">` items; sub-projects such as Tests/ are excluded | `dotnet publish -c Release -r linux-x64` | `<AssemblyName>.so` |
| `igt` | everything in `models/gpu/igt/` except `work/` (G1's `build.sh` pins the IGT tag and .deb versions itself), gcc and dpkg arch | `models/gpu/igt/build.sh WORK OUT`; WORK is a persistent private sysroot at `.cache/b/work/igt` (locked; `gc --drop-work` drops it) | `out/MANIFEST.txt` (OUT = the initrd overlay: `usr/libexec/igt-gpu-tools/`, libs, data) |
| `protocolgen` | `tools/protocol` sources and SDK version | .NET build | `out/ProtocolGen.dll` |
| `kernel` | compiler key, native prelude and ordered kernel source manifest | `rbtc --kernel` | `unit.rbo` and companions |
| `driver-*`, `compositor`, `native-window` | compiler key, unit protocol, implementation and actor entry | separate `rbtc --kernel` per unit, no kernel prelude | `unit.rbo` and companions |
| `efi` | compiler and linker keys, ordered unit sources and driver IDs | `osimg link` | `BOOTX64.EFI` |

### Selecting a native window app

`native-window` builds actor 3 on its own. The desktop EFI links that same
actor when its OS list includes `user/packages/NativeWindowHost.fs`. Both use
`user/apps/depth.txt` by default. To replace it, list just the app's F# sources
and private dependencies in compile order, with paths relative to the repo
root (including sibling paths such as `../rbt-wisp/Checkbox.fs`). Whitespace
separates names and `#` starts a comment.

For example, build the depth app explicitly, then substitute your own list
ending with a module implementing `Actor.create` using `Window.run`:

```sh
app=user/apps/depth.txt
tools/build/b path native-window --app-from "$app"
tools/build/b path efi --files-from os/files_desktop.txt --app-from "$app"
```

`key` and `build` accept the same options. The build supplies the shared contracts,
`PixelRaster.fs`, `Window.fs` and the actor entry point. Don't list those or
kernel sources in the app manifest. The ordered app paths and file contents
affect the actor and EFI keys, not the kernel or compositor keys.

**Project references.** The inputs of `so`, `coretests`, `regscheck` and
`native:*` come from the `.fsproj` itself. That means the project dir (minus
`bin obj out test` and sub-projects such as Tests/ that have their own
`.fsproj`), plus every explicit `Include` item, plus the same again for each
`ProjectReference`, followed transitively. This includes references outside the
repo, one level up, such as `models/gpu/Core` referencing
`/home/dave/Dev/gpu/src/Intel/Gpu.Intel.fsproj`. Those files are part of the key
and are copied into the build snapshot at the matching relative place. Absolute
`Include` paths are rewritten to relative ones in the snapshot, so a build never
reads or writes (`obj/`) the live sibling tree. `pins.txt` lists every input
outside the repo with its hash; for published binaries it lists the current
sources and their key.

Not cached, because it is cheap: the Linux probe initrd (0.5 s to build) and the guest
kernel, which `run_linux_probe.sh` already caches in `models/gpu/runs/.kernel`.

## Layout (`.cache/b/`, gitignored)

```
builds/<comp>/<key>/        immutable (files read-only): artifact + META.json (inputs, hashes, time) + build.log.txt
builds/<comp>/current       symlink to the newest key (replaced atomically: symlink + rename)
builds/<comp>/.staging-*    in-progress builds; os.rename() into <key> publishes atomically
builds/<comp>/.failed/<key>.log   failure log; same key fails fast for 10 min (B_RETRY_FAILED=1 forces a retry)
locks/<comp>-<key>.lock     single-flight flock (holds the builder's pid); locks/slot.N = global job limit
work/qemu/                  private QEMU src/build tree (incremental); never touches models/gpu/qemu/{src,build,prefix}
pins/<id>/                  pinned runs: pins.txt, pins.json, root/ (the shadow tree)
used/<comp>/<key>           last-use stamps (gc order)
```

Builds snapshot their inputs into the staging dir and hash the snapshot.
If a file changes while it is being copied, the build restarts under the new
key. A key therefore always describes exactly what was compiled.

Limits: at most `B_SLOTS` builds at once (default 3 on this 18-core / 31 GiB
machine), QEMU `make -j$B_JOBS` (default nproc/2), and dotnet builds use
`-maxcpucount` = `B_JOBS`/2. The QEMU recipe won't start with less than
3 GiB of free disk (1 GiB for an incremental build).

## Pinned runs: `b run`

`tools/build/b run models/gpu/harness/accept_os.sh` (or any command):

1. Builds `.cache/b/pins/<id>/root/`, a *shadow* of the repo. Every
   top-level entry is a symlink to the real tree, except the snapshot roots,
   which are **copied recursively**: `scripts/`, every `models/*/harness/` and
   `models/*/multi/` (subdirectories included, such as `harness/multi/hooks`), plus
   anything in `B_SNAPSHOT="dir1 dir2"`. Files over 2 MiB, and dirs named
   `reference runs bin obj out __pycache__`, stay symlinked as data. The
   harness therefore runs private copies.
2. Pins the artifacts and overlays them at their legacy paths inside the
   shadow, so the scripts' defaults pick them up unchanged:
   * `RBTC` and `OSIMG` point to the pinned native compiler and EFI linker.
   * `models/gpu/Native/.../libfakegpu_model.so` points to a snapshot of the published `.so` (`B_SO=source` builds it from source instead).
   * `models/gpu/qemu/prefix` points to a snapshot of the published QEMU prefix (`B_QEMU=source` builds it).
   * Every other NativeAOT model (`models/*/Native` with `PublishAot` + `NativeLib=Shared`, e.g. the NIC
     and HID models) points to a snapshot of its published `.so`, overlaid at **both** conventional
     paths, `<dir>/bin/Release/net10.0/linux-x64/publish/` and `<dir>/out/` (`B_NATIVE=source` builds them).
   * `models/gpu/igt/out` points to the `igt` build, but only when the run uses the `igt` device (named in
     the args or `DEVICES`, or in the multi lines of the command script, such as check_all's `MULTI_*`
     sets). Its path is also in `B_PIN_IGT`.
   * `B_PIN_EFI` is the canonical RBT OS image. Custom manifests have distinct keys.
   * `B_PIN_CORETESTS` and `B_PIN_REGSCHECK` are used by `check_all.sh`.

   An explicit `MODEL_SO=` or `QEMU_BIN=` from the caller is respected and left unpinned.
   A failed source build is left unpinned, never replaced by an older build. The harness
   then builds it itself and reports the real error.
3. Writes `pins.txt` (component, key, sha256, path, plus the hash of every
   snapshotted script) to the pin dir, and to `$WORKDIR` if one is set.
   `check_all.sh` copies it into its check dir.
4. `exec`s the command inside the shadow root (same pid, same exit status).
   Exit status 97 means the setup failed; `check_all.sh` then falls back to the old path.

`check_all.sh` re-executes itself through `b run` by default
(`USE_BUILD_SERVICE=0` restores the old behaviour). Its interface, env vars,
output and check-dir location are unchanged.

## GC

`b run` starts a detached `b gc` at most once an hour (log `.cache/b/logs/gc.log`). `b gc` keeps, per component, the newest `B_KEEP` (default 3; 6 for efi) by last
use. It also keeps `current` and anything pinned by a run that is still alive or
started in the last 24 h. It removes old pin dirs, abandoned staging dirs, failure
logs older than a day, and `trash/`. With `--runs-older-than DAYS` it also deletes
`models/gpu/runs/*` dirs older than that, unless a process has its cwd inside one.
`--dry-run` shows what it would remove.

## Run retention and the disk guard

Without these, runs refill the disk in hours: a 4K OS run keeps 185 MB, a full check 1-2.6 GB.

* `b slim DIR --pass|--fail|--auto` handles retention for one run dir and is idempotent.
  * **On PASS** it removes the DMA/GGTT `*.bin` dumps (64 KiB or more), frame dumps (`frames/`,
    `linux-frames/`), ESP copies (`esp/`, `*-esp/`), initrd trees and `*.cpio.gz`, and
    scratch `*.img` disks. Any other file of 512 KiB or more whose sha256 matches a store artifact
    (EFI, model `.so`, QEMU) or a cached kernel (`models/*/runs/.kernel`) becomes a symlink to it.
    `scanout*.png` files that passed the golden compare become symlinks to their golden.
    Each action is listed in `DIR/RETENTION.txt`.
  * **On FAIL**, or with `KEEP_ARTIFACTS=1` (which writes a `.keep` marker that later prunes
    respect), it keeps everything. `--auto` reads the verdict from `summary.txt` (`CHECK: PASS`) or
    `result.txt` (no `fail=` lines and every `rc=` is 0); runs with no verdict are not touched.
* The harnesses call it themselves. `check_all.sh` slims each passing item, `accept_os.sh` and
  `run_linux_probe.sh` slim their WORKDIR on PASS, and `run_linux_probe.sh` also honours `KEEP_INITRD=1`.
* `b prune [--older-than H] [--dry-run]` slims every PASS run (and every passing item of a failed
  check) older than H hours (default 2) in **every `models/*/runs/`**, skipping dirs that a process
  is using. The hourly background `b gc --prune` runs it.
* **Disk guard:** `b run` (so also `check_all.sh` and `multi.sh`) checks free space first. Below
  `B_MIN_FREE_GB` (default 8) it runs `b gc` plus `b prune`. If that's not enough, it refuses
  with **exit 98** and tells you what to do; `check_all.sh` passes 98 through and does not fall back.

## Env

`B_SLOTS B_JOBS B_KEEP` (limits); `B_SO B_QEMU` = `source|published` (pin
modes); `B_NATIVE=source|published` (all `native:` models); `B_PINS="so qemu efi native:models/nic/Native ..."`
(what `b run` pins; default = all, models auto-discovered); `B_SNAPSHOT` (extra snapshot roots); `B_SALT=x` (extra
key input, e.g. to force a fresh build for a test); `B_RETRY_FAILED=1`;
`B_FAIL_TTL` (s); `B_STORE`, `B_ROOT` (tests).

## VM run slots (host-wide QEMU limiter)

Every QEMU launch in the harnesses takes a slot from a host-wide flock
semaphore at `~/.cache/fsc-b/vmslots` (shared by all trees, stores and wave
candidates).  Capacity `auto` by default: up to 8 VMs always, up to 16 while the 1-min load
is under 18 (B_VM_MIN/B_VM_MAX/B_VM_TARGET_LOAD; one admission per 20 s above
the minimum).  Fixed: `echo N > ~/.cache/fsc-b/vmslots/capacity` (or
B_VM_SLOTS=N; 0 = off).  Waiters are a priority queue: B_VM_PRIO=1 (wave
gates set it) goes first, then FIFO; only the head takes slots.
A VM weighs its `-smp` count (TCG: one thread per vCPU).

    tools/build/b status --vm                 holders + queue + load
    tools/build/b vm hold [--pid P] [--max S] [--tag T]   block until free, hold until P exits
    eval "$(tools/build/b vm hold --print ...)"   same, and exports B_VM_STARTED (epoch) / B_VM_WAITED
    (exec form: CMD gets B_VM_STARTED / B_VM_WAITED in its environment; time your test from B_VM_STARTED)
    tools/build/b vm release [--pid P]
    tools/build/b vm [--weight N] [--max S] -- CMD...      acquire, exec CMD holding the slot

Scripts call `vm hold --pid $BASHPID --max $TIMEOUT` right before they start
the backend/QEMU and their `timeout`, so queueing never eats into a timeout.
Wired: scripts/run_fake_gpu_vfio_user.sh, scripts/probe_linux_gpu_vfio_user.sh,
scripts/run_fake_gpu_ivshmem.sh, harness/multi/multi.sh (per phase),
models/hid/harness/run_linux.sh, models/nic/harness/run_igc.sh,
models/gpu/Native/run_linux_probe.sh.  A nested hold under a holder is a no-op.
Reaper: qemu-system processes still alive under the holder `--max`+60 s
after acquisition (default 2 h) are SIGKILLed.  Builds yield (up to 15 min)
while VM runs are queued and load > 1.5 x nproc.

## Build slots for any command (`b slot`, `dn`)

    tools/build/b slot [--tag T] -- CMD...     (= b exec --build -- CMD...)
    tools/build/dn build X.fsproj ...          (= b slot -- dotnet build ...)

Runs any build (dotnet build/test/run, RBT compiles, make) holding one of the
3 host-wide build slots (`~/.cache/fsc-b/buildslots`, shared with the
service's own builds).  Builds yield to queued VMs when load > 1.5 x nproc
unless B_VM_PRIO=1.  Nested use (inside b build or b slot) is a no-op.
