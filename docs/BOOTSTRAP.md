# Bootstrapping a fresh clone

How to get from `git clone` to a working tree on a new host: compiler, OS EFI,
device-model `.so`s, QEMU, and the Linux-guest harnesses. Everything listed as
*generated* below is gitignored and rebuilt by the scripts named here.

## Repo layout

| path | what |
|---|---|
| `compiler/` | fsc, the F#-subset → x86-64 / x86 compiler. `compiler/fsc.fsproj`; regression tests in `compiler/tests/test_*.fsx`; `compiler/tools/fuzz_join.py`. `compiler/Directory.Build.props` puts the build output at the **repo root** `bin/Debug/net10.0/fsc[.dll]`, the path every script uses. |
| `os/` | the hobby OS (UEFI kernel, drivers, procs). Build list in compile order: `os/files.txt`. `user/`: ring-3 C demo, whose bytes are generated into `os/user_blobs.fs` (committed). |
| `gpu/` | F# GPU kernel compiler (AMD GCN3, Intel Gen12, SPIR-V/GLSL backends + emulators), imported with history from the former `../gpu` repo. `gpu/src/Intel/Gpu.Intel.fsproj` is referenced by `fakegpu/Core`. |
| `fakegpu/` | emulated Intel Gen12 GPU: `Core/` (F# model + Tests), `Native/` (NativeAOT C-ABI `.so`), `Vfu/` (vfio-user frontend), `qemu/` (in-QEMU `fsc-pci-model` device: `device/` sources, `patches/`, `build.sh`, pinned version), `harness/` (Linux i915 verdict harness, reference seeds), `igt/build.sh`, `multi/` hooks, `regs/`, `native/build.sh` (libvfio-user). |
| `fakenic/`, `fakehid/`, `fakeusb/`, `fakewifi/` | other device models (I226 + RTL8125 NICs; I2C-HID touchpad/LPSS/GPIO/EC; UVC webcam; iwlwifi AX211 + MT7922 + air medium), same Core/Native/harness/multi pattern. |
| `harness/` | cross-device harnesses: `multi/multi.sh` (one VM, many devices), `acpi/` difftest, `cryptotest/`, `noalloc/`, `fsc/` (compiler repro/crypto). |
| `scripts/` | OS build/run helpers (`run_fake_gpu_vfio_user.sh` = the main OS-in-QEMU launcher), Python vfio-user GPU backend (Intel + AMD), Linux probe scripts, storage/test scripts. |
| `tools/build/` | `b`: content-addressed build store + VM/build slot service; `dn` = dotnet through a build slot. |
| `tools/wave/` | `w`: wave integration (sets, 3-way composition, gate, landing, per-wave commits); `tools/wave/policy/` = versioned xfail approvals / owners. |
| `docs/` | design docs (x86-gc, win32-reactivity, review notes, AMD roadmap + dispatch dump format, intel roadmap, fake_gpu_qemu, this file). |
| `examples/win32/` | Win32 PE32 demos for `--emit-win32`. |

History: master holds the original compiler history, branch `amd` merged in
(AMD vfio-user GPU backend work), and `gpu/` merged in with its own history.

## What is gitignored, and why

All of it is generated or downloaded, and reproducible from the steps below:

- `bin/`, `obj/` at any depth: .NET build output (old commits tracked root `bin/`/`obj/` by mistake; untracked since 6b0ea00).
- `/.cache/`: `b`'s build store (`.cache/b`, ~8 GB), wave state (`.cache/wave`), test caches.
- `runs/` at any depth, `*.log` (except `fakegpu/harness/reference/*.log`): harness run output.
- `*.img *.qcow2 *.raw *.iso`, `os/esp/EFI/`, `os/esp/NvVars`: disk images, built EFI, OVMF var store.
- `fakegpu/qemu/{dl,src,build,prefixes}/` and the `fakegpu/qemu/prefix` symlink: QEMU tarball, patched source, installs.
- `fakegpu/native/{src,meson,deps,build,prefix}/`: libvfio-user build.
- `fakegpu/igt/out/`, `fakegpu/igt/work/`: IGT build (binaries + Ubuntu shared-lib closure).
- `**/Native*/out/`, `**/Native*/publish/`: NativeAOT outputs.
- `fakehid/{dl,tools,osdev/gen}/`, `user/hello.elf`, `__pycache__/`.
- **Committed compressed:** `fakegpu/harness/reference/linux_i915.jsonl` (43 MB) and
  `fakegpu/harness/reference/dma/*.bin` (13 MB) are in git as `*.zst` (zstd -19); the uncompressed files
  stay gitignored. Unpack: `bash fakegpu/harness/reference/unpack.sh` (needs `zstd`);
  `fakegpu/harness/tracediff.py` also unpacks the trace on demand. They are a Linux i915 reference capture
  (register trace + GGTT/scanout dumps); recapture per `fakegpu/harness/reference/README.md`.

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

1. **Compiler**: `tools/build/dn build compiler/fsc.fsproj -nodeReuse:false` → `bin/Debug/net10.0/fsc`
   (or `tools/build/b path fsc` → store copy). Smoke: `bin/Debug/net10.0/fsc compiler/tests/test_gc_simple.fsx`.
   Full compiler test list: `fakegpu/harness/check_all.sh` item `fsc-tests` (runs every `compiler/tests/test_*.fsx`).
2. **OS EFI**: `tools/build/b path efi` (file list = `os/files.txt`), or by hand
   `bin/Debug/net10.0/fsc --emit-pe os/esp/EFI/BOOT/BOOTX64.EFI $(grep -v '^#' os/files.txt)`.
   Boot under QEMU: `scripts/run_fake_gpu_vfio_user.sh` (with the fake GPU) or `os/run.sh` (virtio devices).
3. **fakegpu model .so**: `tools/build/b path so` (NativeAOT publish of `fakegpu/Native`, pulls in `fakegpu/Core` and `gpu/src/Intel`).
   Other models: `tools/build/b path native:fakenic/Native` (likewise `fakenic/NativeRtl8125`, `fakehid/Native`, `fakehid/NativeEc`, `fakeusb/Native`, `fakewifi/Native`, `fakewifi/NativeMt7922`).
   Core unit tests: `tools/build/dn run -c Release --project fakegpu/Core/Tests/FakeGpu.Core.Tests.fsproj` (an Exe runner, not a `dotnet test` project; `dn test` runs nothing). Built copy: `b path coretests`.
4. **QEMU** (with the `fsc-pci-model` / `fsc-platform-model` devices): `tools/build/b publish qemu`.
   Downloads QEMU **11.1.4** (`https://download.qemu.org/qemu-11.1.4.tar.xz`, sha256
   `2ec793f6eb71425797906837e05f7539df2ba580810d5bcfcbb06f2dc9b07458`, signing key
   `CEACC9E15534EBABB82D3FA03353C9CEF108B584`), applies `fakegpu/qemu/patches/`, builds x86_64-softmmu,
   swaps `fakegpu/qemu/prefix`. Regenerate the patch after editing `fakegpu/qemu/device/`: `fakegpu/qemu/mkpatch.sh`.
5. **libvfio-user** (only for the out-of-process `fakegpu/Vfu` path): `fakegpu/native/build.sh` (clones meson, json-c, cmocka, libvfio-user at the refs pinned in the script).
6. **IGT**: `tools/build/b path igt` (= `fakegpu/igt/build.sh WORK OUT`; IGT tag **v2.6** from the upstream git, plus pinned Ubuntu .debs fetched with `apt-get download`, no root).
7. **Warm everything**: `tools/build/b warm`; status: `tools/build/b status`.
8. **Gate**: `fakegpu/harness/check_all.sh quick|full` (what the wave gate runs); integration via `tools/wave/w` (see `tools/wave/README.md`).

## External inputs not in git

| input | used by | where it comes from |
|---|---|---|
| Linux guest kernel + modules | every Linux-oracle harness (`fakegpu/harness/run_linux_probe.sh`, `harness/multi/multi.sh`, NIC/HID/USB/Wi-Fi harnesses) | the **host's** `/boot/vmlinuz-$KVER` and `/lib/modules/$KVER`; default `KVER=7.0.0-48-generic` (6.17.0-22-generic if present). Cached copy in `fakegpu/runs/.kernel`. Remote pool: `MODROOT` shims. |
| linux-firmware | i915 (DMC/GuC/HuC), iwlwifi (`iwlwifi-so-a0-gf-a0-89.ucode` etc.), MT7922, r8125 | host `/lib/firmware` (`${MODROOT:-}/lib/firmware`); the Ubuntu `linux-firmware` package matching the kernel. Never committed (redistribution not confirmed). |
| busybox | guest initrds | host `/usr/bin/busybox` (`${BUSYBOX:-...}`) |
| OVMF | OS boots, q35 runs | host `/usr/share/OVMF/` |
| QEMU 11.1.4 tarball | step 4 | download.qemu.org, sha256 pinned in `fakegpu/qemu/qemu-version.sh` |
| IGT v2.6 + Ubuntu .debs | step 6 | pinned in `fakegpu/igt/build.sh` |
| Mesa source/build (`-Dtools=intel`) | `gpu/tools/intel/build_brwc.sh`, corpus regeneration (`gpu/tests/intel/corpus`, committed) and G5's iris scenes | mesa 26.3.2 tarball from mesa3d.org (track G4/G5 notes); only needed to regenerate, not to build |
| LLVM (`llc`, `ld.lld`) | `gpu/tools/llvm_roundtrip.sh` (AMD gfx803 test vectors, committed) | distro LLVM; only to regenerate |
| Wycheproof vectors | `harness/cryptotest/vectors` | committed (Apache-2.0) |
| NuGet packages | all .NET builds | nuget.org |

Paths that still encode the old host: the scratch dirs `/home/dave/.cache/tmp/claude-1000/...` appear in a few
track scripts as defaults for `TMPDIR` (e.g. `fakewifi/Mt7922/harness/run_mt7922.sh`); override via env on a new host.

## Verifying a fresh clone

```sh
tools/build/dn build compiler/fsc.fsproj -nodeReuse:false
tools/build/b build efi so coretests
tools/build/dn run -c Release --project fakegpu/Core/Tests/FakeGpu.Core.Tests.fsproj
bash harness/fsc/repro.sh bin/Debug/net10.0/fsc      # deterministic output across dirs
bash harness/noalloc/run.sh bin/Debug/net10.0/fsc
tools/build/b publish qemu && fakegpu/harness/check_all.sh quick
```
