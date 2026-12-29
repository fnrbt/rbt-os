# rbt-posix-sdk

Minimal Podman cross-compilation SDK for building native `rbt-os` ring-3 ELF64
`ET_EXEC` binaries targeting `rbt-posix-libc` and the UserProcess capability PAL.

Linux build tooling (`make`, `cmake`, `pkg-config`, `gcc`/`clang`, `ld`/`lld`)
stays strictly inside the container — no POSIX shell or hosted libc is shipped
inside `rbt-os`.

## Layout (`/opt/rbt-posix-sdk`)

- `bin/rbt-cc` — POSIX `sh` compiler/linker wrapper (symlinked to `/usr/local/bin/rbt-cc`)
- `include/` — `user/libc/*.h` and `rbt_pal.h`
- `dotnet-pal/rbt_pal.h` — preserves `#include "../dotnet-pal/rbt_pal.h"` from libc headers
- `lib/crt0.o` — freestanding `_start` stub (aligns `%rsp`, initializes `%fs` TLS, calls `main`, exits via `rbt_pal_exit`)
- `lib/librbt_posix.a` — freestanding `rbt_pal`, runtime helpers (`__errno_location`, `mem*`/`str*`, BSS allocator), `rbt_posix`, `rbt_posix_pal_adapter`, `rbt_posix_net`, `rbt_dl`, `rbt_dl_pal`, and `rbt_posix_sig`
- `rbt-posix.ld` — strict-W^X linker script (`PT_LOAD RX` at `0x8000010000`, `PT_LOAD RW` page-aligned after RX, zero `RWE` segments)

## Build the image

From the repository root:

```sh
podman build -f tools/rbt-posix-sdk/Containerfile -t rbt-posix-sdk .
```

## Build a JFS project in System Linux

The System Linux VM needs a Podman-capable root filesystem. Build the SDK
from the repository root and stage the image in that filesystem before
packaging the guest:

```sh
image=localhost/rbt-posix-sdk:system-linux-v1
podman build -f tools/rbt-posix-sdk/Containerfile -t "$image" .
make -C user/linux-guest test-podman
mkdir -p "${LINUX_GUEST_ROOTFS:?}/opt"
podman save -o "$LINUX_GUEST_ROOTFS/opt/rbt-posix-sdk.tar" "$image"
```

Open **C Development** in Home. Save `main.c` with Ctrl+S, build with F6, or
build and run the result in an isolated rbt-os process with F5.
The corresponding `LinuxRun/1` method 29, `podman_build`, takes `development-c`.
The desktop provider grants only that workspace, not a host path. The build
copies its non-hidden files (excluding the previous `app.elf`) over the
System Linux control stream. Use ASCII letters, digits, `_`, `-` and `.` in
names, no leading dash or `..`, up to 64 characters per name and 250 per
relative path. A build accepts up to 4096 entries and 16 MiB of input and
returns at most 16 MiB. It runs offline in a disposable, non-root container
with a read-only image and no host directory mounts.

Supply a Makefile with an `app.elf` target (`make CC=rbt-cc app.elf`) or
place C sources in the project root for `rbt-cc -O2`. Build recipes run
inside the container, not in the VM agent. Success writes `app.elf` to
the same grant and returns `built`, the ID, filename and size separated
by tabs. Compiler failures return `failed` and diagnostics without replacing
the previous artifact. The service never launches the result.

## Compile C programs

Single file:

```sh
podman run --rm -v "$PWD:/work" rbt-posix-sdk rbt-cc -O2 hello.c -o hello.elf
```

With `make`:

```sh
podman run --rm -v "$PWD:/work" rbt-posix-sdk make CC=rbt-cc
```

With `cmake`:

```sh
podman run --rm -v "$PWD:/work" rbt-posix-sdk sh -c '
  cmake -B build -DCMAKE_C_COMPILER=rbt-cc &&
  cmake --build build
'
```

## Verify strict W^X

```sh
readelf -l hello.elf
```

Expect `ET_EXEC` (`ELF64`, `EM_X86_64`) with only `R E` and `RW` `PT_LOAD`
segments — zero `RWE` segments.

## Local usage without a container

Point `RBT_SDK_DIR` at a staged directory containing `include/`, `dotnet-pal/rbt_pal.h`,
`lib/crt0.o`, `lib/librbt_posix.a`, and `rbt-posix.ld`, then invoke:

```sh
RBT_SDK_DIR=/path/to/stage ./tools/rbt-posix-sdk/rbt-cc -O2 app.c -o app.elf
```

Optional overrides: `RBT_CC` (compiler binary) and `RBT_LD` (linker binary).
