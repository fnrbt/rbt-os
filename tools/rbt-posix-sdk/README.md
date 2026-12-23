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
