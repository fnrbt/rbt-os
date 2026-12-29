# Bootstrapping a fresh clone

How to get from `git clone` to a working tree on a new host: compiler, OS EFI,
device-model `.so`s, QEMU, and the Linux-guest harnesses. Everything listed as
*generated* below is gitignored and rebuilt by the scripts named here.

## Repo layout

| path | what |
|---|---|
| `tools/build/rbt.pin` | Source revision of the RBT compiler, built from the sibling `rbt-compiler` checkout or the location specified by `B_RBT_DIR`. |
| `tools/build/crypto.pin` | Source revision of `rbt-crypto` (`src/Rbt.Crypto.CodeGen`), built from the sibling `rbt-crypto` checkout or `B_CRYPTO_DIR` when building `rbtc`. Also referenced directly by `harness/cryptotest`. |
| `../rbt-composit/` | Required sibling checkout. The desktop and OS compile the same `src/ResizeGeometry.fs` for edge and corner drags. The OS links it into the native EFI; it does not load a desktop assembly. |
| `../rbt-renderer/`, `../rbt-wisp/` | Required sibling checkouts. `PixelRaster.fs` and `Checkbox.fs` compile into the same EFI. Boot with `-fw_cfg name=opt/fsc/render-probe,string=software` and click **Tint** in the nested window. |
| `os/` | Kernel mechanisms, runtime and boot composition. The `os/files*.txt` manifests select the complete source graph for each EFI image, not just kernel files. |
| `drivers/`, `services/` | Hardware backends and services (storage, networking, graphics, power and VM management). An EFI build can still statically link both. Directory placement is not a privilege boundary. |
| `lib/` | Reusable libraries and client protocols. The embedded database is linked by its consumers, not the firmware. |
| `user/`, `harness/probes/` | Application, Home, package and compatibility code; opt-in diagnostics, benchmarks and their generated images. |
| `../rbt-gpu/` | Separate user-space shader compiler, device library and emulators. `models/gpu/Core` references its `src/Intel/Rbt.Gpu.Intel.fsproj`; the OS driver does not link the compiler. |
| `models/gpu/` | Intel GPU model (including Gen9 Kaby Lake and Gen12): `Core/` (F# model + Tests), `Native/` (NativeAOT C-ABI `.so`), `Vfu/` (vfio-user frontend), `qemu/` (in-QEMU `fsc-pci-model` device: `device/` sources, `patches/`, `build.sh`, pinned version), `harness/` (Linux i915 verdict harness, reference seeds), `igt/build.sh`, `multi/` hooks, `regs/`, `native/build.sh` (libvfio-user). |
| `models/nic/`, `models/hid/`, `models/usb/`, `models/wifi/` | other device models (I226 + RTL8125 NICs; I2C-HID touchpad/LPSS/GPIO/EC; UVC webcam; iwlwifi AX211 + MT7922 + air medium), same Core/Native/harness/multi pattern. |
| `harness/` | cross-device harnesses: `multi/multi.sh` (one VM, many devices), `acpi/` difftest, `cryptotest/`, `noalloc/`, `rbt/` (compiler regression and reproducibility checks). |
| `scripts/` | OS build/run helpers (`run_fake_gpu_vfio_user.sh` = the main OS-in-QEMU launcher), Python vfio-user GPU backend (Intel + AMD), Linux probe scripts, storage/test scripts. |
| `tools/build/` | `b`: content-addressed build store + VM/build slot service; `dn` = dotnet through a build slot. |
| `tools/wave/` | `w`: wave integration (sets, 3-way composition, gate, landing, per-wave commits); `tools/wave/policy/` = versioned xfail approvals / owners. |
| `docs/` | design docs (x86-gc, win32-reactivity, review notes, AMD roadmap + dispatch dump format, intel roadmap, fake_gpu_qemu, this file). |
| `examples/win32/` | .NET F# demos using Win32. Cross-build all x86 examples with `bash examples/win32/build.sh`. |

History: master holds the original compiler history, branch `amd` merged in
(AMD vfio-user GPU backend work), and `gpu/` merged in with its own history.

## What is gitignored, and why

All of it is generated or downloaded, and reproducible from the steps below:

- `bin/`, `obj/` at any depth: .NET build output (old commits tracked root `bin/`/`obj/` by mistake; untracked since 6b0ea00).
- `/.cache/`: `b`'s build store (`.cache/b`, ~8 GB), wave state (`.cache/wave`), test caches.
- `runs/` at any depth, `*.log` (except `models/gpu/harness/reference/*.log`): harness run output.
- `*.img *.qcow2 *.raw *.iso`, `os/esp/EFI/`, `os/esp/NvVars`: disk images, built EFI, OVMF var store.
- `models/gpu/qemu/{dl,src,build,prefixes}/` and the `models/gpu/qemu/prefix` symlink: QEMU tarball, patched source, installs.
- `models/gpu/native/{src,meson,deps,build,prefix}/`: libvfio-user build.
- `models/gpu/igt/out/`, `models/gpu/igt/work/`: IGT build (binaries + Ubuntu shared-lib closure).
- `**/Native*/out/`, `**/Native*/publish/`: NativeAOT outputs.
- `models/hid/{dl,tools,osdev/gen}/`, `user/hello.elf`, `__pycache__/`.
- **Committed compressed:** `models/gpu/harness/reference/linux_i915.jsonl` (43 MB) and
  `models/gpu/harness/reference/dma/*.bin` (13 MB) are in git as `*.zst` (zstd -19); the uncompressed files
  stay gitignored. Unpack: `bash models/gpu/harness/reference/unpack.sh` (needs `zstd`);
  `models/gpu/harness/tracediff.py` also unpacks the trace on demand. They are a Linux i915 reference capture
  (register trace + GGTT/scanout dumps); recapture per `models/gpu/harness/reference/README.md`.

## Host requirements

Developed on Ubuntu 26.04 x86_64 (kernel `7.0.0-48-generic`), 18 cores.
- .NET SDK 10 (`dotnet --version` 10.0.x); NuGet access (FSharp.Compiler.Service 43.10.103, FSharp.Core 10.0.103).
- gcc, make, ninja, meson deps, flex, bison, pkg-config, python3 (+venv), git, xz, gpg (optional, QEMU signature), dpkg-deb/apt-get (IGT .debs, no root needed).
- glib-2.0, pixman-1, zlib, json-c, libslirp dev packages (QEMU `--enable-slirp`).
- OVMF: `/usr/share/OVMF/OVMF_CODE_4M.fd`, `OVMF_VARS_4M.fd`, `OVMF.fd` (Ubuntu `ovmf` package).
- KVM optional (most harnesses use TCG; `/dev/kvm` access for `-enable-kvm` paths).
- Disk: plan ≥ 60 GB free (b refuses runs under 8 GB free).

## Build steps (fresh clone)

All builds go through `tools/build/b` / `tools/build/dn` (host build slots); outputs are keyed by input hashes.

1. **Compiler**: Have the commit named in `tools/build/rbt.pin` available in the
   sibling `rbt-compiler` checkout (or set `B_RBT_DIR` to its location). Run
   `tools/build/b path rbtc` for the built compiler and `tools/build/b path osimg`
   for the OS linker. Run compiler regressions with `tools/build/b run bash harness/rbt/regress.sh`
   or the `rbt-tests` item of `models/gpu/harness/check_all.sh`.
2. **OS EFI**: `tools/build/b path efi` (file list = `os/files.txt`).
   For a custom OS source list, run `tools/build/b path efi --files-from PATH`.
   Boot under QEMU: `scripts/run_fake_gpu_vfio_user.sh` (with the fake GPU) or `os/run.sh` (virtio devices).
3. **fakegpu model .so**: `tools/build/b path so` (NativeAOT publish of `models/gpu/Native`, pulls in `models/gpu/Core` and `gpu/src/Intel`).
   Other models: `tools/build/b path native:models/nic/Native` (likewise `models/nic/NativeRtl8125`, `models/hid/Native`, `models/hid/NativeEc`, `models/usb/Native`, `models/wifi/Native`, `models/wifi/NativeMt7922`).
   Core unit tests: `tools/build/dn run -c Release --project models/gpu/Core/Tests/FakeGpu.Core.Tests.fsproj` (an Exe runner, not a `dotnet test` project; `dn test` runs nothing). Built copy: `b path coretests`.
4. **QEMU** (with the `fsc-pci-model` / `fsc-platform-model` devices): `tools/build/b publish qemu`.
   Downloads QEMU **11.1.4** (`https://download.qemu.org/qemu-11.1.4.tar.xz`, sha256
   `2ec793f6eb71425797906837e05f7539df2ba580810d5bcfcbb06f2dc9b07458`, signing key
   `CEACC9E15534EBABB82D3FA03353C9CEF108B584`), applies `models/gpu/qemu/patches/`, builds x86_64-softmmu,
   swaps `models/gpu/qemu/prefix`. Regenerate the patch after editing `models/gpu/qemu/device/`: `models/gpu/qemu/mkpatch.sh`.
5. **libvfio-user** (only for the out-of-process `models/gpu/Vfu` path): `models/gpu/native/build.sh` (clones meson, json-c, cmocka, libvfio-user at the refs pinned in the script).
6. **IGT**: `tools/build/b path igt` (= `models/gpu/igt/build.sh WORK OUT`; IGT tag **v2.6** from the upstream git, plus pinned Ubuntu .debs fetched with `apt-get download`, no root).
7. **Warm everything**: `tools/build/b warm`; status: `tools/build/b status`.
8. **Gate**: `models/gpu/harness/check_all.sh quick|full` (what the wave gate runs); integration via `tools/wave/w` (see `tools/wave/README.md`).

## External inputs not in git

| input | used by | where it comes from |
|---|---|---|
| Linux guest kernel + modules | every Linux-oracle harness (`models/gpu/harness/run_linux_probe.sh`, `harness/multi/multi.sh`, NIC/HID/USB/Wi-Fi harnesses) | the **host's** `/boot/vmlinuz-$KVER` and `/lib/modules/$KVER`; default `KVER=7.0.0-48-generic` (6.17.0-22-generic if present). Cached copy in `models/gpu/runs/.kernel`. Remote pool: `MODROOT` shims. |
| linux-firmware | i915 (DMC/GuC/HuC), iwlwifi (`iwlwifi-so-a0-gf-a0-89.ucode` etc.), MT7922, r8125 | host `/lib/firmware` (`${MODROOT:-}/lib/firmware`); the Ubuntu `linux-firmware` package matching the kernel. Never committed (redistribution not confirmed). |
| busybox | guest initrds | host `/usr/bin/busybox` (`${BUSYBOX:-...}`) |
| OVMF | OS boots, q35 runs | host `/usr/share/OVMF/` |
| QEMU 11.1.4 tarball | step 4 | download.qemu.org, sha256 pinned in `models/gpu/qemu/qemu-version.sh` |
| IGT v2.6 + Ubuntu .debs | step 6 | pinned in `models/gpu/igt/build.sh` |
| Mesa source/build (`-Dtools=intel`) | `gpu/tools/intel/build_brwc.sh`, corpus regeneration (`gpu/tests/intel/corpus`, committed) and G5's iris scenes | mesa 26.3.2 tarball from mesa3d.org (track G4/G5 notes); only needed to regenerate, not to build |
| LLVM (`llc`, `ld.lld`) | `gpu/tools/llvm_roundtrip.sh` (AMD gfx803 test vectors, committed) | distro LLVM; only to regenerate |
| Wycheproof vectors | `harness/cryptotest/vectors` | committed (Apache-2.0) |
| NuGet packages | all .NET builds | nuget.org |

Paths that still encode the old host: the scratch dirs `/home/dave/.cache/tmp/claude-1000/...` appear in a few
track scripts as defaults for `TMPDIR` (e.g. `models/wifi/Mt7922/harness/run_mt7922.sh`); override via env on a new host.

## Verifying a fresh clone

```sh
tools/build/b build rbtc osimg efi so coretests
tools/build/dn run -c Release --project models/gpu/Core/Tests/FakeGpu.Core.Tests.fsproj
tools/build/b run bash harness/rbt/repro.sh      # deterministic output across dirs
tools/build/b run bash harness/noalloc/run.sh
tools/build/b publish qemu && models/gpu/harness/check_all.sh quick
```
