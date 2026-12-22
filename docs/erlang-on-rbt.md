# Erlang / BEAM on `rbt-os`

Design and Wave 1–2 implementation note for running Erlang/BEAM bytecode as an untrusted, capability-scoped ring-3 actor VM over [`UmSandbox`](../os/um_sandbox.fs) and the base [`user/dotnet-pal/rbt_pal.h`](../user/dotnet-pal/rbt_pal.h) syscall ABI (`0x1001..0x100D`).

## Why BEAM Fits `rbt-os`

- **Shared-nothing actors match capability isolation:** Erlang processes communicate exclusively by message passing (`send` / `receive`) with no mutable shared heap. Mapping that onto `rbt-os` means zero POSIX emulation, zero ambient filesystem paths, zero ambient sockets, and explicit capability grants only.
- **Zero BEAM code in ring-0:** The VM runs entirely in ring-3 as a freestanding ELF64 (`beam_guest.elf`) over the generic `UmSandbox` capability syscalls (`alloc_pages`, `free_pages`, `set_fs_base`, `clock_now_ns`, `get_random`, `pkg_open_asset`, `exit`).
- **Fail-closed authority:** Unknown external calls and ambient BIFs (`os:cmd/1`, `file:open/2`, `gen_tcp:connect/2`, `erlang:open_port/2`, etc.) cannot silently fail or fall back to host APIs — they immediately terminate the offending actor with exit reason `cap_denied` (and propagate cleanly to linked/monitoring supervisors).

## Architecture (`user/beam/`)

| File | Role |
|---|---|
| [`user/beam/beam.h`](../user/beam/beam.h) | Tagged term format, standard OTP opcode constants (including `select_val`/`select_tuple_arity`), IFF & `func_info` structures, per-process arena & CP-bitmap layout, GC scratch buffers, capability & allocator callbacks, public VM API. |
| [`user/beam/beam_iff.c`](../user/beam/beam_iff.c) | Bounds-checked standard `FOR1`/`BEAM` IFF parser, compact-term operand decoder (`u`, `i`, `a`, `x`, `y`, `f`, `h`, `z=1..4`), `LitT` uncompressed ETF validator + compressed inflate-cap rejection, and `func_info` table indexer. Zero libc dependency, zero heap allocations. |
| [`user/beam/beam_vm.c`](../user/beam/beam_vm.c) | Cooperative reduction-counted actor VM with isolated per-process arenas, bounded stop-the-copy GC (Cheney work queue, zero cross-process tracing), `LitT` ETF decoder, `select_val`/`select_tuple_arity` dispatch, `func_info` MFA crash stack traces, selective receive, links, monitors, `trap_exit`, capability-only `rbt_cap` BIFs (including 128-bit `pkg_open_bin/1`), and strict ambient-BIF denial. |
| [`user/beam/mk_beam.py`](../user/beam/mk_beam.py) | Standard IFF `.beam` bytecode assembler, ETF encoder, and W1/W2 test fixture generator (`ping_pong`, `selective_recv`, `supervision`, `caps`, `w2_features`, `gc_stress`). |
| [`user/beam/beam_host_test.c`](../user/beam/beam_host_test.c) | Host test suite exercising positive W1/W2 fixtures, capability revocation, malformed `.beam`/`LitT` negative tests, MFA crash traces, 128-bit `pkg_open_bin/1`, and per-process copying GC stress. |
| [`user/beam/beam_guest.c`](../user/beam/beam_guest.c) | Freestanding ring-3 guest embedding the assembled `.beam` fixtures (including W2 `w2_features` and `gc_stress`) and binding directly to `rbt_pal_*`. |
| [`user/beam/build_host.sh`](../user/beam/build_host.sh) | Assembles `.beam` fixtures, builds host harness with `-Wall -Wextra -Werror -pedantic`, and runs all tests. |
| [`user/beam/build_rbt.sh`](../user/beam/build_rbt.sh) | Emits `beam_fixtures.h` and builds freestanding ELF64 `beam_guest.elf` linking read-only against `../dotnet-pal/rbt_pal.c` and `../dotnet-pal/pal.ld`. |

## Standard `.beam` IFF Parser (`beam_iff.c`)

- Validates outer `FOR1` container magic, big-endian `form_size` (exact match to input length), and `BEAM` form type.
- Walks 4-byte-padded chunks with overflow-safe bounds checks:
  - `AtU8` / `Atom` (1-based atom table, duplicate chunk rejection, bounded atom length/count).
  - `Code` (requires `instruction_set == 0`, pre-validates every opcode & operand, checks unique bounded label IDs, indexes `label_off[]`, indexes `func_info` entries into `funcs[]` for MFA stack traces, validates `select_val`/`select_tuple_arity` extended jump-table lists, requires terminating `int_code_end`).
  - `StrT` (bounded view).
  - `ImpT` and `ExpT` (overflow-checked 12-byte entries, atom index and export label cross-validation).
  - `LitT` (optional uncompressed literal table, duplicate chunk rejection, bounded entry count/size, full OTP ETF validation for version `131` tags `97`, `98`, `100`, `104`, `105`, `106`, `107`, `108`, `109`, `110`, `115`, `118`, `119`). Compressed `LitT` chunks return `BEAM_ERR_OVERFLOW` if `uncomp_size > BEAM_MAX_LITT_INFLATE_BYTES` (8 KiB) or `BEAM_ERR_UNSUPPORTED` otherwise.
  - Cross-validates `func_info` atom indices and every `z=4` extended literal reference against `mod->lit_count` regardless of whether `LitT` appears before or after `Code`.
- Decodes OTP compact-term operand tags `u`, `i`, `a`, `x`, `y`, `f`, `h`, and extended `z` (`z=1` list for `put_tuple2`/`select_val`/`select_tuple_arity`, `z=2` floatreg, `z=3` alloc list, `z=4` literal index), including multi-byte signed two's complement sign extension and truncation/overflow checks.
- Supports `select_val` (opcode 59) and `select_tuple_arity` (opcode 60) jump-table dispatch, including zero-allocation comparisons against `z=4` literal keys.
- Interprets verified bytecode straight from the `Code` chunk byte slice using `label_off[]`; `jump_label` rejects undefined label slots (`label_off[lbl] == 0`).

## Isolated Per-Process Heaps & Mailboxes

- Every spawned actor owns a dedicated `BEAM_PROC_ARENA_BYTES` (3 × 4 KiB = 12 KiB) arena allocated via `rbt_pal_alloc_pages` (freestanding) or `calloc` (host) and freed immediately when a non-root actor exits (`beam_vm_reset` frees the root arena).
- `_Static_assert(sizeof(beam_proc_t) <= BEAM_PROC_ARENA_BYTES)` enforces the bound at compile time.
- **Zero raw pointers in terms or cross-process structures:**
  - Tagged 64-bit `beam_term_t`: `INT` (signed 61-bit small integer), `ATOM` (global VM atom ID), `NIL`, `PID` (slot + generation), `REF`, `TUPLE`, `LIST`, `BIN`.
  - Boxed terms (`TUPLE`, `LIST`, `BIN`) store **word offsets within the owning buffer**, never raw C pointers.
  - `send` and `spawn` deep-copy terms (with explicit recursion-depth cap `BEAM_COPY_MAX_DEPTH`) between isolated buffers.
  - Links and monitors reference `(slot, gen)` pairs only; stale PIDs cannot alias respawned actors.
- **Isolated mailbox & bounded stop-the-copy GC (Wave 2):**
  - Each process tracks saved continuation-pointer stack slots in a 128-bit `stack_is_cp[]` bitmap, cleanly separating saved CPs from live Y registers.
  - When a process's private 512-word heap lacks space for `put_tuple2`, `put_list`, `move` (boxed `z=4` literal), `loop_rec`, `test_heap`, `allocate_heap`, `random/1`, `pkg_open/2`, `pkg_open_bin/1`, or `spawn_monitor/3`, `gc_collect_proc` runs an iterative Cheney work-queue stop-the-copy collector over **only that process's private heap**.
  - Forwarding offsets live in a VM scratch table (`gc_fwd[]`), eliminating sentinel collisions (e.g., `beam_make_int(-1) == 0xFFFFFFFFFFFFFFF8`), preserving DAG sharing, avoiding C recursion, and wiping dead heap tails with zero cross-process pointer tracing.
  - In `gc_stress`, a single actor allocates ~4,800 words of short-lived tuples, lists, and 16-byte binaries inside one 3-page (12 KiB) arena across 9 GC cycles (4,464 words reclaimed) while preserving a live DAG sentinel and an isolated sibling mailbox.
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
- **`func_info` MFA stack-trace capture (Wave 2):**
  - Falling into `func_info` produces `{function_clause, [{Mod, Fun, Arity} | Callers]}`; runtime crashes (`badmatch`, `if_clause`, `case_clause`, `badarg`, `badarith`, `undef`, `erlang:error/1`) capture `{Reason, [{Mod, Fun, Arity} | Callers]}` by walking `cp_mod`/`cp_pc` and the `stack_is_cp[]` bitmap (bounded to `BEAM_MAX_TRACE_DEPTH = 3` so `'DOWN'`/`'EXIT'` always fit inside `BEAM_MSG_MAX_WORDS = 32`).
  - Explicit `erlang:exit(Reason)` and fail-closed `cap_denied` preserve their bare reason terms for clean supervision and security assertions.
  - `beam_vm_copy_exit_reason` exports the saved crash reason & stack trace for root-process inspection.

## Capability-Only `rbt_cap` BIFs & Ambient Denial

Only explicit allowlisted `erlang:*` primitives, loaded user-module exports, and the three `rbt_cap` capability BIFs are permitted:

| BIF | Backing Syscall | Behavior |
|---|---|---|
| `rbt_cap:clock_ns/0` | `rbt_pal_clock_now_ns` | Returns monotonic clock nanoseconds (60-bit masked small int), or exits `cap_denied` if unavailable/revoked. |
| `rbt_cap:random/1` | `rbt_pal_get_random` | Allocates a binary of `0..64` entropy bytes on the caller's isolated heap, or exits `cap_denied`. |
| `rbt_cap:pkg_open/2` | `rbt_pal_pkg_open_asset` | Opens a content-addressed asset using 60-bit integer halves under the sandbox's `Packages/1` handle (no paths), returning `{ok, Handle, Size}` or exiting `cap_denied`. |
| `rbt_cap:pkg_open_bin/1` | `rbt_pal_pkg_open_asset` | Opens a content-addressed asset using a full 16-byte (128-bit) big-endian binary hash literal/value, returning `{ok, Handle, Size}`, exiting `badarg` (with MFA trace) on non-binary or length `!= 16`, or exiting `cap_denied` if revoked/missing. |

All ambient modules and functions (`os:cmd/1`, `file:open/2`, `gen_tcp:connect/2`, `erlang:open_port/2`, unknown imports) increment `vm->stats.cap_denials` and terminate the caller with exit reason `cap_denied`. Guard fail labels on `bif1`/`bif2`/`gc_bif*` cannot swallow `cap_denied`.

## Build & Verification

Host test suite (assembles all 6 `.beam` fixtures, compiles with `-Wall -Wextra -Werror -pedantic`, verifies zero arena leaks):

```bash
bash user/beam/build_host.sh
```

Freestanding ring-3 ELF64 build (links read-only against `user/dotnet-pal/rbt_pal.c` and `user/dotnet-pal/pal.ld`):

```bash
bash user/beam/build_rbt.sh
readelf -h -l user/beam/beam_guest.elf
nm -u user/beam/beam_guest.elf
```

Expected ELF layout (Wave 2):
- `ET_EXEC`, `x86-64`, entry `_start` inside RX segment (`0x8000010cb0`).
- `PT_LOAD` RX (`PF_R | PF_X`) at `0x8000010000` (`0xdb10` bytes: `.text`, `.rodata`).
- `PT_LOAD` RW (`PF_R | PF_W`) at `0x8000020000` (`0x21a50` memsz, `0` filesz: `.bss`, `.lbss`).
- Zero `RWX` segments, zero undefined symbols.

## Recommended Wave 3 Increment

1. **In-guest `UmSandbox` execution test:** wire `beam_guest.elf` into the `os/um_sandbox.fs` test harness (with a scoped `Packages/1` capability handle and asset-read verification via W2 `rbt_pal_pkg_read_asset`/`close_asset` once merged).
2. **Bounded freestanding zlib inflate for `LitT` + real `erlc` `.beam` smoke test:** add a strict cap-checked freestanding RFC 1950/1951 inflate decoder (`<= BEAM_MAX_LITT_INFLATE_BYTES`) plus remaining common `erlc` opcodes (`swap`, `make_fun3`/`call_fun`, `bs_*` binary matching) and run a genuine `erlc`-compiled OTP module.
3. **Bounded dynamic arena growth & multi-scheduler OS threads:** allow per-process heap growth up to a strict capability page cap and map cooperative BEAM schedulers onto `rbt_pal_spawn_thread` + `rbt_pal_futex_wait`/`wake`.
