# Erlang / BEAM on `rbt-os`

Design and Wave 1 implementation note for running Erlang/BEAM bytecode as an untrusted, capability-scoped ring-3 actor VM over [`UmSandbox`](../os/um_sandbox.fs) and the base [`user/dotnet-pal/rbt_pal.h`](../user/dotnet-pal/rbt_pal.h) syscall ABI (`0x1001..0x100D`).

## Why BEAM Fits `rbt-os`

- **Shared-nothing actors match capability isolation:** Erlang processes communicate exclusively by message passing (`send` / `receive`) with no mutable shared heap. Mapping that onto `rbt-os` means zero POSIX emulation, zero ambient filesystem paths, zero ambient sockets, and explicit capability grants only.
- **Zero BEAM code in ring-0:** The VM runs entirely in ring-3 as a freestanding ELF64 (`beam_guest.elf`) over the generic `UmSandbox` capability syscalls (`alloc_pages`, `free_pages`, `set_fs_base`, `clock_now_ns`, `get_random`, `pkg_open_asset`, `exit`).
- **Fail-closed authority:** Unknown external calls and ambient BIFs (`os:cmd/1`, `file:open/2`, `gen_tcp:connect/2`, `erlang:open_port/2`, etc.) cannot silently fail or fall back to host APIs — they immediately terminate the offending actor with exit reason `cap_denied` (and propagate cleanly to linked/monitoring supervisors).

## Wave 1 Architecture (`user/beam/`)

| File | Role |
|---|---|
| [`user/beam/beam.h`](../user/beam/beam.h) | Tagged term format, standard OTP opcode constants, IFF structures, per-process arena layout, capability & allocator callbacks, public VM API. |
| [`user/beam/beam_iff.c`](../user/beam/beam_iff.c) | Bounds-checked standard `FOR1`/`BEAM` IFF parser and compact-term operand decoder. Zero libc dependency, zero heap allocations. |
| [`user/beam/beam_vm.c`](../user/beam/beam_vm.c) | Cooperative reduction-counted actor VM with isolated per-process arenas, selective receive, links, monitors, `trap_exit`, capability-only `rbt_cap` BIFs, and strict ambient-BIF denial. |
| [`user/beam/mk_beam.py`](../user/beam/mk_beam.py) | Standard IFF `.beam` bytecode assembler & W1 test fixture generator (`ping_pong`, `selective_recv`, `supervision`, `caps`). |
| [`user/beam/beam_host_test.c`](../user/beam/beam_host_test.c) | Host test suite exercising positive fixtures, capability revocation, and malformed `.beam` negative tests. |
| [`user/beam/beam_guest.c`](../user/beam/beam_guest.c) | Freestanding ring-3 guest embedding the assembled `.beam` fixtures and binding directly to `rbt_pal_*`. |
| [`user/beam/build_host.sh`](../user/beam/build_host.sh) | Assembles `.beam` fixtures, builds host harness with `-Wall -Wextra -Werror -pedantic`, and runs all tests. |
| [`user/beam/build_rbt.sh`](../user/beam/build_rbt.sh) | Emits `beam_fixtures.h` and builds freestanding ELF64 `beam_guest.elf` linking read-only against `../dotnet-pal/rbt_pal.c` and `../dotnet-pal/pal.ld`. |

## Standard `.beam` IFF Parser (`beam_iff.c`)

- Validates outer `FOR1` container magic, big-endian `form_size` (exact match to input length), and `BEAM` form type.
- Walks 4-byte-padded chunks with overflow-safe bounds checks:
  - `AtU8` / `Atom` (1-based atom table, duplicate chunk rejection, bounded atom length/count).
  - `Code` (requires `instruction_set == 0`, pre-validates every opcode & operand, checks unique bounded label IDs, indexes `label_off[]`, requires terminating `int_code_end`).
  - `StrT` (bounded view).
  - `ImpT` and `ExpT` (overflow-checked 12-byte entries, atom index and export label cross-validation).
  - `LitT` (optional uncompressed literal table; zlib-compressed `LitT` is cleanly rejected with `BEAM_ERR_UNSUPPORTED` in freestanding W1).
- Decodes OTP compact-term operand tags `u`, `i`, `a`, `x`, `y`, `f`, `h`, and extended `z` (`z=1` list for `put_tuple2`, `z=2` floatreg, `z=3` alloc list, `z=4` literal index), including multi-byte signed two's complement sign extension and truncation/overflow checks.
- Interprets verified bytecode straight from the `Code` chunk byte slice using `label_off[]`.

## Isolated Per-Process Heaps & Mailboxes

- Every spawned actor owns a dedicated `BEAM_PROC_ARENA_BYTES` (3 × 4 KiB = 12 KiB) arena allocated via `rbt_pal_alloc_pages` (freestanding) or `calloc` (host) and freed immediately when a non-root actor exits (`beam_vm_reset` frees the root arena).
- `_Static_assert(sizeof(beam_proc_t) <= BEAM_PROC_ARENA_BYTES)` enforces the bound at compile time.
- **Zero raw pointers in terms or cross-process structures:**
  - Tagged 64-bit `beam_term_t`: `INT` (signed 61-bit small integer), `ATOM` (global VM atom ID), `NIL`, `PID` (slot + generation), `REF`, `TUPLE`, `LIST`, `BIN`.
  - Boxed terms (`TUPLE`, `LIST`, `BIN`) store **word offsets within the owning buffer**, never raw C pointers.
  - `send` and `spawn` deep-copy terms (with explicit recursion-depth cap `BEAM_COPY_MAX_DEPTH`) between isolated buffers.
  - Links and monitors reference `(slot, gen)` pairs only; stale PIDs cannot alias respawned actors.
- **Selective receive:** Each process has an intrusive doubly-linked mailbox queue with a save cursor (`mb_save`).
  - `loop_rec` copies the term at `mb_save` into the process heap without removing it.
  - `loop_rec_end` advances `mb_save` past a non-matching message so it stays preserved in FIFO order.
  - `remove_message` unlinks the matched slot and resets `mb_save` to `mb_head` for the next `receive`.
  - `wait` parks the process (`BEAM_PROC_WAITING`) leaving `mb_save` at end-of-queue so the next incoming message wakes directly into the `loop_rec` label.

## Supervision Semantics

- Cooperative round-robin reduction-counted scheduler (`BEAM_DEFAULT_REDUCTIONS = 64`).
- `erlang:link/1` and `erlang:spawn_link/3` create symmetric bidirectional links.
- `erlang:monitor/2` and `erlang:spawn_monitor/3` create unidirectional monitors returning unique `Ref`s (monitoring a dead PID immediately delivers `{'DOWN', Ref, process, Pid, noproc}`).
- `erlang:process_flag(trap_exit, true|false)` controls exit-signal handling:
  - When `trap_exit == true`, linked exits enqueue `{'EXIT', Pid, Reason}` (including `normal`).
  - When `trap_exit == false`, non-`normal` linked exits terminate the peer and propagate iteratively via a bounded work queue (zero C recursion risk).
- `erlang:exit/2` supports untrapable `kill` (propagated as `killed`).

## Capability-Only `rbt_cap` BIFs & Ambient Denial

Only explicit allowlisted `erlang:*` primitives, loaded user-module exports, and the three `rbt_cap` capability BIFs are permitted:

| BIF | Backing Syscall | Behavior |
|---|---|---|
| `rbt_cap:clock_ns/0` | `rbt_pal_clock_now_ns` | Returns monotonic clock nanoseconds (60-bit masked small int), or exits `cap_denied` if unavailable/revoked. |
| `rbt_cap:random/1` | `rbt_pal_get_random` | Allocates a binary of `0..64` entropy bytes on the caller's isolated heap, or exits `cap_denied`. |
| `rbt_cap:pkg_open/2` | `rbt_pal_pkg_open_asset` | Opens a content-addressed asset under the sandbox's `Packages/1` handle (no paths), returning `{ok, Handle, Size}` or exiting `cap_denied`. |

All ambient modules and functions (`os:cmd/1`, `file:open/2`, `gen_tcp:connect/2`, `erlang:open_port/2`, unknown imports) increment `vm->stats.cap_denials` and terminate the caller with exit reason `cap_denied`. Guard fail labels on `bif1`/`bif2`/`gc_bif*` cannot swallow `cap_denied`.

> **Wave 1 limitation:** `beam_make_int` tags signed 61-bit small integers (`-2^60 .. 2^60-1`), so `rbt_cap:pkg_open/2` takes 60-bit integer halves in Wave 1 rather than full 64-bit halves or a 16/32-byte binary hash.

## Build & Verification

Host test suite (assembles all 4 `.beam` fixtures, compiles with `-Wall -Wextra -Werror -pedantic`, verifies zero arena leaks):

```bash
bash user/beam/build_host.sh
```

Freestanding ring-3 ELF64 build (links read-only against `user/dotnet-pal/rbt_pal.c` and `user/dotnet-pal/pal.ld`):

```bash
bash user/beam/build_rbt.sh
readelf -h -l user/beam/beam_guest.elf
nm -u user/beam/beam_guest.elf
```

Expected ELF layout:
- `ET_EXEC`, `x86-64`, entry `_start` inside RX segment.
- `PT_LOAD` RX (`PF_R | PF_X`) at `0x8000010000` (`.text`, `.rodata`).
- `PT_LOAD` RW (`PF_R | PF_W`) at `0x8000020000` (`.bss`, `.lbss`).
- Zero `RWX` segments, zero undefined symbols.

## Recommended Wave 2 Increment

1. **In-guest `UmSandbox` execution test:** wire `beam_guest.elf` into the `os/um_sandbox.fs` test harness (with a scoped `Packages/1` capability handle) once integration branches merge.
2. **Real `erlc` `.beam` compatibility:** add zlib-compressed `LitT` decoding (or bounded freestanding inflate), `select_val`/`select_tuple_arity`, `move`/literal loads (`z=4`), `func_info` stack traces, and binary `pkg_open/1` taking full 16/32-byte content hashes.
3. **Multi-scheduler OS thread binding & memory growth:** map cooperative BEAM schedulers onto `rbt_pal_spawn_thread` + `rbt_pal_futex_wait`/`wake` with per-process copying GC and bounded dynamic arena growth.
