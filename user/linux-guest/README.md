# rbt-os Linux Guest Shims (`user/linux-guest/`)

Minimal, zero-dependency C11 daemons running inside the rbt-os Linux guest VM to
bridge Wayland, desktop portals, and allowlisted co-kernel (Podman + Flatpak)
operations over `AF_VSOCK` (with `--host-unix <path>` fallback for loopback
testing).

## Files

| File | Purpose |
|------|---------|
| `rbt_vsock_proto.h` | Shared little-endian `RWL1` (Wayland) and `RCT1` (control RPC) 12-byte wire headers and SHM payload helpers. Pure C11, zero external dependencies. |
| `rbt_wl_shim.c` | Dumb `AF_UNIX <-> AF_VSOCK` Wayland transport shim. Forwards raw wire bytes (`RBT_WL_FRAME_WIRE`) and mirrors `wl_shm` pools (`SCM_RIGHTS` memfd/pipe, max 64 pools) as `SHM_CREATE`, dirty/chunked `SHM_DATA` (<= 64 KiB), `SHM_RESIZE`, and `SHM_CLOSE`. |
| `rbt_portal_shim.c` | Minimal `xdg-desktop-portal` bridge over `RCT1` JSON frames for `FileChooser` (open/save -> relative `virtio-fs` path), `OpenURI` (`http://` / `https://` only), and `Clipboard` (get/set <= 256 KiB). |
| `rbt_cokernel_agent.c` | Tightly scoped co-kernel agent strictly allowlisted to Podman + Flatpak verbs (`health`, `podman-ps`, `podman-logs`, `podman-restart`, `podman-nix-fetch`, `flatpak-list`, `flatpak-info`, `flatpak-run`). Uses `fork()` + `execvp()` only (zero `system()`/`popen()`/shell). |
| `test_linux_guest.c` | Standalone unit + `AF_UNIX` loopback integration test suite covering wire framing, SHM memfd/pipe lifecycle, portal policy, and co-kernel injection rejections. |
| `Makefile` | Targets: `all`, `test`, `asan`, `clean` (compiled with `-std=c11 -Wall -Wextra -Werror -pedantic`). |

## Wire Protocol (`RWL1` — Wayland Transport)

Exact 12-byte little-endian header matching `../rbt-composit/src/VsockWaylandTransport.fs`:

- bytes `0..3`: `uint32_t magic` = `0x52574C31u` (`"RWL1"`, LE wire bytes `31 4C 57 52`)
- bytes `4..5`: `uint16_t frame_type`:
  - `1` = `RBT_WL_FRAME_WIRE` (raw Wayland protocol bytes)
  - `2` = `RBT_WL_FRAME_SHM_CREATE` (`u32 pool_id`, `u32 size`)
  - `3` = `RBT_WL_FRAME_SHM_DATA` (`u32 pool_id`, `u32 offset`, `u32 length`, raw bytes)
  - `4` = `RBT_WL_FRAME_SHM_RESIZE` (`u32 pool_id`, `u32 new_size`)
  - `5` = `RBT_WL_FRAME_SHM_CLOSE` (`u32 pool_id`)
- bytes `6..7`: `uint16_t flags` = `0`
- bytes `8..11`: `uint32_t payload_len` (`<= 16 * 1024 * 1024`)

## Wire Protocol (`RCT1` — Control RPC)

Exact 12-byte little-endian header carrying UTF-8 JSON payloads (line-free):

- bytes `0..3`: `uint32_t magic` = `0x52435431u` (`"RCT1"`, LE wire bytes `31 54 43 52`)
- bytes `4..5`: `uint16_t msg_type` (portal `0x0101..0x0105`, cokernel `0x0201`, responses `0x8001` OK / `0x8002` ERR)
- bytes `6..7`: `uint16_t flags` = `0`
- bytes `8..11`: `uint32_t payload_len` (`<= 1 * 1024 * 1024`)

Default `AF_VSOCK` ports (host CID `2`): Wayland `5000`, Portal `5001`, Co-kernel `5002`.

## Security Invariants

- **Zero compositor policy in guest**: `rbt_wl_shim` only tracks `wl_display.get_registry`, `wl_registry.bind` (`wl_shm`/`wl_compositor`), `wl_compositor.create_surface`, `wl_surface.commit`/`destroy`, and `wl_shm`/`wl_shm_pool` lifecycle for buffer mirroring.
- **No shell execution**: zero calls to `system()`, `popen()`, or `/bin/sh -c`. `rbt_cokernel_agent` asserts `argv[0]` is strictly `"podman"` or `"flatpak"` immediately before `execvp()`.
- **Strict input/output validation**:
  - Granted `FileChooser` paths must be relative `virtio-fs` paths (no leading `/`, `\`, `..`, empty segments, or control chars) and are checked on both request and host response.
  - `OpenURI` accepts only `http://` or `https://` with non-empty host and no shell metacharacters, whitespace, control chars, or DEL/non-ASCII bytes.
  - `Clipboard` payloads are strictly bounded to `<= 256 KiB` decoded bytes.
  - Container names match `^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$` without `..`; Flatpak IDs require >= 3 reverse-DNS segments; Nix closure hashes match `^[0-9a-zA-Z._-]{1,128}$` without leading `-`/`.` or `..`.
- **No `..` or unexpected JSON keys**: strict flat JSON parsers reject unknown/duplicate keys and malformed syntax.

## Build & Verify

```sh
make -C user/linux-guest all test
make -C user/linux-guest asan
```

Note on `podman-nix-fetch`: currently dispatches `["podman", "pull", <validated-ref>]` so the daemon never executes binaries outside `podman` or `flatpak`.
