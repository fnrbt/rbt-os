# rbt-os Linux Guest Shims (`user/linux-guest/`)

Minimal, zero-dependency C11 daemons running inside the rbt-os Linux guest VM to
bridge Wayland, desktop portals, and allowlisted System Linux (Podman + Flatpak)
operations over `AF_VSOCK` (with `--host-unix <path>` fallback for loopback
testing).

## Files

| File | Purpose |
|------|---------|
| `rbt_vsock_proto.h` | Shared little-endian `RWL1` (Wayland) and `RCT1` (control RPC) 12-byte wire headers and SHM payload helpers. Pure C11, zero external dependencies. |
| `rbt_wl_shim.c` | Dumb `AF_UNIX <-> AF_VSOCK` Wayland transport shim. Forwards raw wire bytes (`RBT_WL_FRAME_WIRE`) and mirrors `wl_shm` pools (`SCM_RIGHTS` memfd/pipe, max 64 pools) as `SHM_CREATE`, dirty/chunked `SHM_DATA` (<= 64 KiB), `SHM_RESIZE`, and `SHM_CLOSE`. |
| `rbt_portal_shim.c` | Minimal `xdg-desktop-portal` bridge over `RCT1` JSON frames for `FileChooser` (open/save -> relative `virtio-fs` path), `OpenURI` (`http://` / `https://` only), and `Clipboard` (get/set <= 256 KiB). |
| `rbt_system_linux_agent.c` | `rbt-system-linux-agent`: allowlisted Podman and Flatpak operations, including [scoped SDK builds](../../tools/rbt-posix-sdk/README.md). |
| `test_linux_guest.c` | Standalone unit + `AF_UNIX` loopback integration test suite covering wire framing, SHM memfd/pipe lifecycle, portal policy, and System Linux injection rejections. |
| `Makefile` | Targets: `all`, `test`, `asan`, `clean` (compiled with `-std=c11 -Wall -Wextra -Werror -pedantic`). |

## Linux VM desktop sessions

System Linux, ephemeral Linux and component Linux use the same launcher.
Run `/bin/rbt-guest-launch -- PROGRAM [ARG...]` for Wayland, or add `--x11`
before `--` to expose a local `DISPLAY=:0`. The launcher waits for the
Wayland socket before starting the program. Only an X11 connection starts
[xwayland-satellite](https://github.com/Supreeeme/xwayland-satellite) and
rootless Xwayland. Native and translated windows both use RWL1 on port 5000.
The program must stay in the foreground for the lifetime of the session.

From the repository root, build an X11-capable guest with:

```sh
INCLUDE_XWAYLAND=1 LINUX_GUEST_ROOTFS=/path/to/rootfs scripts/build_linux_guest_initrd.sh
```

Use a trusted, host-ABI-compatible root filesystem with the applications and
an executable `/bin/rbt-guest-session` as the session program. It receives
`RBT_LINUX_KIND=system`, `ephemeral`, or `component`. Without that program,
only `rbt.kind=system` can start the System Linux agent; other sessions fail
closed. The base
image alone doesn't include Flatpak, Podman, or applications. X11 packaging
requires host `xwayland-satellite` with `-listenfd` support (tested with
0.8.3), `Xwayland`, `xkbcomp`, and `/usr/share/X11/xkb`.

Boot with `rbt.session=1 rbt.kind=system` (or `rbt.kind=component` or
`rbt.kind=ephemeral`, the default). Add `rbt.x11=1` for X11. Without
`rbt.session=1` the image runs the guest probe. To exercise real X11 startup
over Unix loopback, run `scripts/test_guest_xwayland.sh` with those host
packages, `xdpyinfo`, `xmessage`, GCC and the .NET SDK installed.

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
- bytes `4..5`: `uint16_t msg_type` (portal `0x0101..0x0105`, System Linux `0x0201`, responses `0x8001` OK / `0x8002` ERR)
- bytes `6..7`: `uint16_t flags` = `0`
- bytes `8..11`: `uint32_t payload_len` (`<= 1 * 1024 * 1024`)

Default `AF_VSOCK` ports (host CID `2`): Wayland `5000`, Portal `5001`, System Linux `5002`.

## Security Invariants

- **No compositor policy in the transport**: `rbt_wl_shim` tracks Wayland objects for input and buffer mirroring. Destroying a `wl_shm_pool` does not discard the mapping while any of its `wl_buffer` objects are live.
- **No shell execution**: zero calls to `system()`, `popen()`, or `/bin/sh -c`. `rbt-system-linux-agent` asserts `argv[0]` is strictly `"podman"` or `"flatpak"` immediately before `execvp()`.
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
