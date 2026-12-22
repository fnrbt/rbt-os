# Erlang / BEAM on `rbt-os`

Design and Wave 1–11 implementation note for running Erlang/BEAM bytecode as an untrusted, capability-scoped ring-3 actor VM over [`UmSandbox`](../os/um_sandbox.fs) and the [`user/dotnet-pal/rbt_pal.h`](../user/dotnet-pal/rbt_pal.h) syscall ABI (`0x1001..0x1013`).

## Why BEAM Fits `rbt-os`

- **Shared-nothing actors match capability isolation:** Erlang processes communicate exclusively by message passing (`send` / `receive`) with no mutable shared heap. Mapping that onto `rbt-os` means zero POSIX emulation, zero ambient filesystem paths, zero ambient sockets, and explicit capability grants only.
- **Zero BEAM code in ring-0:** The VM runs entirely in ring-3 as a freestanding ELF64 (`beam_guest.elf`) over the generic `UmSandbox` capability syscalls (`alloc_pages`, `free_pages`, `set_fs_base`, `clock_now_ns`, `get_random`, `pkg_open_asset`, `exit`).
- **Fail-closed authority:** Unknown external calls and ambient BIFs (`os:cmd/1`, `file:open/2`, `gen_tcp:connect/2`, `erlang:open_port/2`, etc.) cannot silently fail or fall back to host APIs — they immediately terminate the offending actor with exit reason `cap_denied` (and propagate cleanly to linked/monitoring supervisors).

## Architecture (`user/beam/`)

| File | Role |
|---|---|
| [`user/beam/beam.ld`](../user/beam/beam.ld) | Dedicated strictly W^X freestanding linker script (zero `RWX`): RX (`PF_R \| PF_X`) at `0x8000010000` with link-time `ASSERT(. <= 0x8000100000)` (960 KiB headroom), RW (`PF_R \| PF_W`) at `0x8000100000` folding `.data`/`.ldata`/`.bss`/`.lbss`/`COMMON`. |
| [`user/beam/beam.h`](../user/beam/beam.h) | Tagged term format, standard OTP opcode constants (including `select_*`, `swap`, `make_fun3`, `call_fun`/`call_fun2`, `is_function`/`is_function2`, `get_hd`/`get_tl`, `trim`, `init_yregs`, `put_map_assoc`, `put_map_exact`, `is_map`, `get_map_elements`, `has_map_fields`, `bs_start_match2..4`, `bs_get_integer2`, `bs_get_binary2`, `bs_skip_bits2`, `bs_test_tail2`, `bs_match`, `bs_create_bin`), IFF/`FunT`/`func_info` structures, closure/match-context/map header magics, flexible trailing-heap `beam_proc_t` with `arena_pages`/`heap_cap` (`3..BEAM_MAX_PROC_PAGES=6`), GC scratch buffers, capability (`BEAM_CAP_ERR_*`, `pkg_read_asset`, `pkg_close_asset`, `write_log`) & allocator callbacks, public VM API (`beam_vm_set_max_proc_pages`, `beam_buf_map_size`, `beam_buf_map_get`). |
| [`user/beam/beam_iff.c`](../user/beam/beam_iff.c) | Bounds-checked standard `FOR1`/`BEAM` IFF parser, compact-term operand decoder (`u`, `i`, `a`, `x`, `y`, `f`, `h`, `z=1..4`), freestanding zero-`malloc` RFC 1950/1951 zlib inflate for `LitT` (stored, fixed, dynamic Huffman + Adler-32 verify, capped at 8 KiB), `FunT` lambda table parser, `init_yregs`/`bs_create_bin`/map extended list validators (including strict `put_map_exact` 155 and `has_map_fields` 158 operand/label/list checks), ETF validator (including `MAP_EXT` tag `116`), and `func_info` table indexer. Zero libc dependency, zero heap allocations. |
| [`user/beam/beam_vm.c`](../user/beam/beam_vm.c) | Cooperative reduction-counted actor VM with isolated per-process arenas and capability-capped dynamic heap growth (`3p` → `4p` → `5p` → `6p` / `512` → `2048` words, shrinking root back to `3p` and freeing non-root arenas immediately on exit, enforcing `{heap_limit, MFA}` when cap is exceeded), bounded stop-the-copy GC (Cheney work queue tracing tuples, lists, binaries, closure environments, match-context backing binaries, and maps), `LitT` ETF decoder (including `MAP_EXT`), `select_val`/`select_tuple_arity`, `swap`, `make_fun3`/`call_fun`/`call_fun2`, `is_function`/`is_function2`, `get_hd`/`get_tl`, `trim`/`init_yregs`, small immutable maps (`put_map_assoc` 154, `put_map_exact` 155, `is_map` 156, `get_map_elements` 157, `has_map_fields` 158, `erlang:is_map/1`, `erlang:map_size/1`, `maps:{get/2,get/3,find/2,is_key/2,put/3,update/3,remove/2,take/2,with/2,without/2,keys/1,values/1,merge/2,to_list/1,from_list/1,size/1}` with `{{badkey, K}, Trace}` / `{{badmap, M}, Trace}` / `{badarg, Trace}` / `{system_limit, Trace}` semantics), core `lists` helpers (`lists:{reverse/1,reverse/2,member/2,keyfind/3,keymember/3,keyreplace/4,keystore/4,append/2,flatten/1}` with OTP immutability, improper-list & `Pos >= 1` semantics, iterative explicit-stack flatten with cycle/depth bounds, and zero host recursion), GC/growth-safe stack-root saving for `gc_bif1`/`gc_bif2`/`gc_bif3`, fail-closed denial of unknown `maps:*` / `lists:*`, binary matching (`bs_start_match*`, `bs_get_*`, `bs_skip_bits2`, `bs_test_tail2`, OTP 27+ atomic `bs_match`), 2-pass GC/growth-safe `bs_create_bin` (`integer`, `binary`, `utf8`, `append`/`private_append`), `func_info` MFA stack traces (with top-frame preservation for detail tuples), selective receive, links, monitors, `trap_exit`, capability-only `rbt_cap` BIFs (including streaming `pkg_read/3`, `pkg_close/1`, bounded printable `log/1`), and strict ambient-BIF denial. |
| [`user/beam/mk_beam.py`](../user/beam/mk_beam.py) | Standard IFF `.beam` bytecode assembler, ETF encoder (including `MAP_EXT`), `FunT` emitter, optional zlib-compressed `LitT` emitter (asserting exact RFC 1951 block type), and W1–W11 fixture generator (`ping_pong`, `selective_recv`, `supervision`, `caps`, `w2_features`, `gc_stress`, `w3_litt_stored`, `w3_litt_fixed`, `w3_litt_dynamic`, `w3_features`, `w4_features`, `w4_arena_grow`, `w5_maps`, `w5_caps`, `w6_maps`, `w7_maps_stdlib`, `w9_maps_extra`, `w10_maps_lists`, `w11_lists_extra`), aligned to the real kernel `Packages/1` `pal-test` `hello.txt` SHA-256 prefix. |
| [`user/beam/beam_host_test.c`](../user/beam/beam_host_test.c) | Host test suite exercising positive W1–W11 fixtures against a mock store seeded with the real `pal-test` `hello.txt` hash and `"from-packages-1"` bytes, capability revocation, unknown-hash `cap_denied`, malformed `.beam`/`LitT` negative tests, 10 zlib inflate negative tests, closures + GC survival, `badarity`/`badfun`/`badmap`/`badkey`/`badarg`/`system_limit` traces, binary matching + rollback, `get_hd`/`get_tl`, `trim`/`init_yregs`, `is_function`/`is_function2`, `bs_create_bin` round-trip (`integer`/`binary`/`utf8`/`private_append`) + surrogate UTF-8 rejection + short-slice fail label, dynamic arena growth (`3p→4p`, `3p→4p→5p`), exit shrink-to-`3p`, `heap_limit` supervision & tightened cap enforcement, MFA crash traces, 128-bit `pkg_open_bin/1`, maps (`put_map_assoc`, `put_map_exact`, `has_map_fields`, `get_map_elements`, `is_map`, `MAP_EXT`, `maps:{get/2,get/3,find/2,is_key/2,put/3,update/3,remove/2,take/2,with/2,without/2,keys/1,values/1,merge/2,to_list/1,from_list/1,size/1}`, unknown `maps:*` `cap_denied`, immutability, empty-map fast paths, matching `keys`/`values`/`to_list` order, `from_list` duplicate last-wins & `badarg`/`system_limit` precedence, `merge/2` conflict precedence & `BEAM_MAP_MAX_PAIRS` exact-32/overflow checks, `with`/`without` proper-list validation even on `#{}`, atomic fail non-clobber, GC & growth survival, `gc_bif1`/`gc_bif2`/`gc_bif3` `live=0` stack-root safety, strict IFF rejection for 154/155/158, buffer helpers), lists (`reverse/1`, `reverse/2`, `member/2`, `keyfind/3`, `keymember/3`, `keyreplace/4`, `keystore/4`, `append/2`, `flatten/1` on heap & `z=4` literals, immutability, improper tails, early-match semantics, `Pos < 1`/non-int/non-tuple `badarg`, crafted head/tail cycles, depth bounds, exponential-DAG `heap_limit`, unknown `lists:*` `cap_denied`), streaming `pkg_read/3`/`pkg_close/1` + EOF + stale `enoent` + bounded printable `log/1` (binary/iodata/non-printable/oversized/revoked/missing/`badarg`), and GC stress. |
| [`user/beam/beam_guest.c`](../user/beam/beam_guest.c) | Freestanding ring-3 guest embedding the assembled `.beam` fixtures (W1–W11 including `caps:main/0` verifying real `pal-test` `hello.txt` via `pkg_open_bin/1` → `pkg_read/3` → `pkg_close/1`, `w5_maps`, `w5_caps:smoke/0` streaming `hello.txt` + EOF + stale `enoent` + `log/1`, `w6_maps:main/0`, `w7_maps_stdlib:main/0`, `w9_maps_extra:main/0`, `w10_maps_lists:main/0`, and `w11_lists_extra:main/0`) and binding directly to `rbt_pal_*` (including `rbt_pal_pkg_read_asset`, `rbt_pal_pkg_close_asset`, `rbt_pal_write_log` with `RBT_PAL_LOG_CAP_DEFAULT`). |
| [`user/beam/build_host.sh`](../user/beam/build_host.sh) | Assembles `.beam` fixtures, builds host harness with `-Wall -Wextra -Werror -pedantic`, and runs all tests. |
| [`user/beam/build_rbt.sh`](../user/beam/build_rbt.sh) | Emits `beam_fixtures.h` and builds freestanding ELF64 `beam_guest.elf` (`-Os`) linking read-only against `../dotnet-pal/rbt_pal.c` using BEAM's `beam.ld`. |

## Standard `.beam` IFF Parser (`beam_iff.c`)

- Validates outer `FOR1` container magic, big-endian `form_size` (exact match to input length), and `BEAM` form type.
- Walks 4-byte-padded chunks with overflow-safe bounds checks:
  - `AtU8` / `Atom` (1-based atom table, duplicate chunk rejection, bounded atom length/count).
  - `Code` (requires `instruction_set == 0`, pre-validates every opcode & operand, checks unique bounded label IDs, indexes `label_off[]`, indexes `func_info` entries into `funcs[]` for MFA stack traces, validates `select_val`/`select_tuple_arity` extended jump-table lists, requires terminating `int_code_end`).
  - `StrT` (bounded view).
  - `ImpT`, `ExpT`, and `FunT` (overflow-checked 12-byte/24-byte entries, atom index, export/lambda label, arity, and `num_free` cross-validation).
  - `LitT` (optional literal table, duplicate chunk rejection, bounded entry count/size, full OTP ETF validation for version `131` tags `97`, `98`, `100`, `104`, `105`, `106`, `107`, `108`, `109`, `110`, `115`, `118`, `119`). Compressed `LitT` chunks (Wave 3) are inflated in-place into `mod->lit_inflated[BEAM_MAX_LITT_INFLATE_BYTES]` via a freestanding zero-`malloc` RFC 1950 (zlib header + Adler-32 verify, rejecting `FDICT=1` with `BEAM_ERR_UNSUPPORTED`) + RFC 1951 (stored `btype=0`, fixed Huffman `btype=1`, dynamic Huffman `btype=2`) decoder. Decompression bombs exceeding `uncomp_size` or `BEAM_MAX_LITT_INFLATE_BYTES` (8 KiB) fail with `BEAM_ERR_OVERFLOW`; bad headers, bad Adler-32, oversubscribed/invalid Huffman trees, bad back-reference distances, reserved block types, and trailing garbage fail with `BEAM_ERR_CORRUPT`.
  - Cross-validates `func_info` atom indices, `FunT`/`make_fun3` indices & env arities, and every `z=4` extended literal reference against `mod->lit_count` regardless of chunk order.
- Decodes OTP compact-term operand tags `u`, `i`, `a`, `x`, `y`, `f`, `h`, and extended `z` (`z=1` list for `put_tuple2`/`select_val`/`select_tuple_arity`/`make_fun3`/`bs_match`, `z=2` floatreg, `z=3` alloc list, `z=4` literal index), including multi-byte signed two's complement sign extension and truncation/overflow checks.
- Supports `select_val` (59), `select_tuple_arity` (60), `is_function` (53), `is_function2` (153), `trim` (136), `get_hd` (162), `get_tl` (163), `swap` (169), `init_yregs` (172), small immutable maps (`put_map_assoc` 154, `put_map_exact` 155, `is_map` 156, `get_map_elements` 157, `has_map_fields` 158), closures (`make_fun3` 171, `call_fun` 75, `call_fun2` 178), binary matching (`bs_start_match2` 116, `bs_get_integer2` 117, `bs_get_binary2` 119, `bs_skip_bits2` 120, `bs_test_tail2` 121, `bs_start_match3` 166, `bs_start_match4` 170, OTP 27+ atomic `bs_match` 182), and OTP 25+ binary construction (`bs_create_bin` 179).
- Closures, binary match contexts, and small immutable maps (`<= 32` key/value pairs) live on the process's isolated heap using dedicated internal magic headers (`BEAM_HDR_FUN_MAGIC`, `BEAM_HDR_MS_MAGIC`, `BEAM_HDR_MAP_MAGIC`) inside `BEAM_TT_TUPLE`-tagged offset slots — keeping signed 61-bit integers intact, returning `false` from `is_tuple`/`tuple_size`/`element`/`test_arity`, supporting deep `term_copy` across messages/spawns, order-independent `term_eq` for maps, and allowing the Cheney copying GC to trace & relocate captured closure environments, match-context backing binaries, and map keys/values with zero raw pointers.
- Interprets verified bytecode straight from the `Code` chunk byte slice using `label_off[]`; `jump_label` rejects undefined label slots (`label_off[lbl] == 0`).

## Isolated Per-Process Heaps & Mailboxes

- Every spawned actor starts with a dedicated `BEAM_PROC_ARENA_BYTES` (3 × 4 KiB = 12 KiB, 512-word heap) arena allocated via `rbt_pal_alloc_pages` (freestanding) or `calloc` (host). `beam_proc_t` uses a standard C11 flexible array member (`beam_term_t heap[]`) so all accesses stay strictly within the allocated page count with zero UB.
- `_Static_assert(offsetof(beam_proc_t, heap) + BEAM_PROC_HEAP_WORDS * sizeof(beam_term_t) <= BEAM_PROC_ARENA_BYTES)` enforces the base bound at compile time.
- **Capability-capped dynamic arena growth (Wave 4):**
  - When `ensure_heap_space` runs, it always performs a full per-process Cheney stop-the-copy GC first. Only if the live root set genuinely exceeds current `heap_cap` after GC does `grow_proc_arena` reallocate a larger contiguous arena (`3p → 4p → 5p → 6p`, adding 512 words per 4 KiB page up to `vm->max_proc_pages`, defaulting to `BEAM_MAX_PROC_PAGES = 6` / 2,048 words and configurable downward via `beam_vm_set_max_proc_pages`).
  - Because `beam_term_t` holds only word offsets and zero raw pointers, relocating a process arena leaves every register, stack slot, mailbox message, link, and monitor valid; `step_proc`/`dispatch_bif`/`beam_vm_run` refresh their local `beam_proc_t *` immediately.
  - Non-root actors free their entire grown arena immediately on exit; exited root actors shrink back to base 3 pages immediately on exit (preserving `exit_reason_buf`/`result_buf` for inspection) and free completely on `beam_vm_reset`.
  - Exceeding `vm->max_proc_pages` (or allocator denial) terminates only the offending actor cleanly with `{heap_limit, [{Mod, Fun, Arity} | Callers]}`, leaving siblings and supervisors intact.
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

Only explicit allowlisted `erlang:*` primitives, loaded user-module exports, and the seven `rbt_cap` capability BIFs are permitted:

| BIF | Backing Syscall | Behavior |
|---|---|---|
| `rbt_cap:clock_ns/0` | `rbt_pal_clock_now_ns` (`0x100A`) | Returns monotonic clock nanoseconds (60-bit masked small int), or exits `cap_denied` if unavailable/revoked. |
| `rbt_cap:random/1` | `rbt_pal_get_random` (`0x100B`) | Allocates a binary of `0..64` entropy bytes on the caller's isolated heap, or exits `cap_denied`. |
| `rbt_cap:pkg_open/2` | `rbt_pal_pkg_open_asset` (`0x100C`) | Opens a content-addressed asset using 60-bit integer halves under the sandbox's `Packages/1` handle (no paths), returning `{ok, Handle, Size}` or exiting `cap_denied`. |
| `rbt_cap:pkg_open_bin/1` | `rbt_pal_pkg_open_asset` (`0x100C`) | Opens a content-addressed asset using a full 16-byte (128-bit) big-endian binary hash literal/value, returning `{ok, Handle, Size}`, exiting `badarg` (with MFA trace) on non-binary or length `!= 16`, or exiting `cap_denied` if revoked/missing. |
| `rbt_cap:pkg_read/3` | `rbt_pal_pkg_read_asset` (`0x1011`) | Reads up to `BEAM_CAP_READ_MAX_BYTES` (256) bytes from `(Handle, Offset, MaxLen)` into a binary on the caller's heap (`<<>>` at EOF). Bad handles/ranges return `{error, einval}`, stale handles return `{error, enoent}`, revoked/missing caps return `{error, revoked}`/`{error, cap_denied}` without crashing the scheduler; non-integer arguments crash `badarg`. |
| `rbt_cap:pkg_close/1` | `rbt_pal_pkg_close_asset` (`0x1012`) | Closes an opened `Packages/1` asset handle, returning `ok`, `{error, einval}` for non-positive handles, `{error, enoent}` for stale handles, or `{error, revoked}`/`{error, cap_denied}` when revoked/missing; non-integer arguments crash `badarg`. |
| `rbt_cap:log/1` | `rbt_pal_write_log` (`0x1013`) | Flattens a binary or printable iodata (ASCII `0x20..0x7E`, `\t`, `\n`, `\r`, bounded to `BEAM_CAP_LOG_MAX_BYTES` = 256 bytes) and writes via `RBT_PAL_LOG_CAP_DEFAULT` (2), returning `ok`, `{error, too_large}`, `{error, einval}`, or `{error, revoked}`/`{error, cap_denied}` without crashing; non-iodata crashes `badarg`. |

All ambient modules and functions (`os:cmd/1`, `file:open/2`, `gen_tcp:connect/2`, `erlang:open_port/2`, unknown imports) increment `vm->stats.cap_denials` and terminate the caller with exit reason `cap_denied`. Guard fail labels on `bif1`/`bif2`/`gc_bif*` cannot swallow `cap_denied`.

## Wave 8: `pal-test` `hello.txt` Alignment & Live `pal-probe` Readiness

Previously, live `vst` KVM runs of `beam_guest.elf` passed Tests 1–3 and exited with `code=13` in Test 4 (`caps:main/0`) because `caps`, `w2_features`, and `w5_caps` used synthetic package hashes absent from the real kernel-provisioned `pal-test` store in [`os/pal_probe.fs`](../os/pal_probe.fs).

All `Packages/1` asset checks in `mk_beam.py`, `beam_guest.c`, and `beam_host_test.c` are now aligned to the real `pal-test` `hello.txt` entry:
- **Asset:** `hello.txt` → `"from-packages-1"` (`15` bytes)
- **SHA-256 prefix (128-bit big-endian):** `F694CE8DD5ED305769B458AD8C5C2657` (`hi = 0xF694CE8DD5ED3057ULL`, `lo = 0x69B458AD8C5C2657ULL`, MSB set)
- **`caps:main/0` (Test 4):** opens `hello.txt` via `rbt_cap:pkg_open_bin/1`, checks size `15`, stream-reads `"from-packages-1"` via `rbt_cap:pkg_read/3`, closes via `rbt_cap:pkg_close/1`, verifies `cap_clock_calls == 1`, `cap_random_calls == 1`, `cap_pkg_bin_calls == 1`, `cap_pkg_read_calls == 1`, `cap_pkg_close_calls == 1`, and `cap_denials == 3` for the three denied ambient BIFs (`os:cmd/1`, `file:open/2`, `gen_tcp:connect/2`).
- **`w2_features:pkg_bin_ok/0`:** aligned to the same `hello.txt` 128-bit hash (preserving the MSB-set check) and size `15`.
- **`w5_caps:main/0` & `w5_caps:smoke/0` (Test 12):** opens `hello.txt` via `rbt_cap:pkg_open_bin/1`, stream-reads `"from-pac"` (`0, 8`) and `"kages-1"` (`8, 16`), verifies EOF (`15, 8` → `<<>>`), closes handle, verifies stale read/close return `{error, enoent}`, writes `"beam w5 ok\n"` via `rbt_cap:log/1` (`RBT_PAL_LOG_CAP_DEFAULT = 2` matching `logCapHandle = 2L` in `os/pal_probe.fs`), and checks `cap_pkg_bin_calls == 1`, `cap_pkg_read_calls == 3`, `cap_pkg_close_calls == 1`, `cap_log_calls == 1` in Test 12.
- **Host mock store (`beam_host_test.c`):** seeded with `k_pal_hello_hi`/`k_pal_hello_lo`/`k_pal_hello_size`/`k_pal_hello_bytes` while keeping unknown-hash `cap_denied`, revoked-cap, missing-callback, stale-handle `enoent`, and ambient-BIF denial checks intact.
- **Syscall & pool audit (Tests 1–14 vs `os/pal_probe.fs`):** all error codes (`BEAM_CAP_ERR_*` vs `err*` in `pal_probe.fs`), `logCapHandle = 2L`, `maxLogWriteBytes = 256L`, EOF returning `0L`, stale handles returning `-2L` (`ENOENT`), and memory budgets match. Peak concurrent actor footprint across Tests 1–14 is 2 actors (6 pages) or 1 growing actor during `3p→4p` copy (7 pages), fitting within both the current 16-page (64 KiB) pool and PAL W4's raised 128-page (512 KiB) pool.

## Wave 9: Extra `maps` Stdlib Helpers (`to_list/1`, `from_list/1`, `take/2`, `get/3`)

Added four OTP-compatible, immutable, GC/arena-growth-safe `maps` BIFs to `dispatch_bif` in `beam_vm.c` (with pre-interned atoms `a_to_list`, `a_from_list`, `a_take` in `beam.h`):
- **`maps:to_list/1`:** emits a proper list of `{K, V}` 2-tuples matching `maps:keys/1` and `maps:values/1` order (`[]` for `#{}`); raises `{{badmap, M}, Trace}` on non-maps; allocates `5 * cnt` words upfront via `bif_ensure_heap_saving_args`.
- **`maps:from_list/1`:** validates the entire proper list of `{K, V}` 2-tuples via `map_from_list_collect` (cycle-bounded by `heap_len / 2 + 1`, rejecting maps/closures/match states via `beam_buf_tuple_arity`). Last duplicate key wins. Invalid structure/element anywhere raises `{badarg, Trace}` (even after 32+ unique pairs); valid lists exceeding `BEAM_MAP_MAX_PAIRS` (32) unique keys raise `{system_limit, Trace}`; re-collects after GC/growth so offsets remain valid.
- **`maps:take/2`:** returns `{V, MapWithoutK}` (fresh immutable map) or `error` on miss; raises `{{badmap, M}, Trace}` on non-maps; allocates `4 + 2 * out_cnt` words upfront via `bif_ensure_heap_saving_args`.
- **`maps:get/3`:** returns `V` if found or `Default` on miss (zero allocation); raises `{{badmap, M}, Trace}` on non-maps.
- Unknown `maps:*` calls continue to fail closed with `cap_denied`.
- Verified by new fixture `w9_maps_extra` (`test_w9_maps_extra` in `beam_host_test.c`, Test 15 in `beam_guest.c` returning `{ok, 690}`) covering heap and `z=4` literal maps, immutability, duplicates, `badarg`/`system_limit` precedence, exact-32 + duplicates, `{badmap, M}` traces, Cheney GC survival (`GC=3`), `3p→4p` growth + exit shrink, and `gc_bif1`/`gc_bif2`/`gc_bif3` `live=0` stack-root safety. All `pal-test` `hello.txt` checks remain unchanged against `os/pal_probe.fs`.

## Wave 10: Expanded `maps` & `lists` Stdlib Helpers

Added seven OTP-compatible, immutable, GC/arena-growth-safe BIFs to `dispatch_bif` in `beam_vm.c` (with pre-interned atoms `a_lists`, `a_update`, `a_with`, `a_without`, `a_reverse`, `a_member`, `a_keyfind` in `beam.h`):
- **`maps:update/3`:** returns a fresh immutable map replacing an existing key's value; raises `{{badmap, M}, Trace}` on non-maps and `{{badkey, K}, Trace}` on missing keys; allocates `1 + 2 * cnt` words upfront via `bif_ensure_heap_saving_args`.
- **`maps:with/2` & `maps:without/2`:** check `is_map(Map)` first (`{{badmap, M}, Trace}` on non-maps), then validate the entire proper `Keys` list via cycle-bounded `map_filter_keys_collect` (even when `Map` is `#{}`, raising `{badarg, Trace}` on non-list/improper/cyclic key lists). Duplicates and absent keys are handled cleanly; original maps remain immutable; identity fast paths return `Map` directly when all keys are retained.
- **`lists:reverse/1` & `lists:reverse/2`:** validate the entire proper input list (cycle-bounded, raising `{badarg, Trace}` on non-list/improper/cyclic input), reserve `2 * len` words upfront via `bif_ensure_heap_saving_args`, and reverse iteratively in O(N) time / O(1) extra C stack space. `lists:reverse/2` permits any term as `Tail` (including non-list tails) and returns `Tail` directly when `List == []`.
- **`lists:member/2`:** zero-allocation cycle-bounded traversal matching elements with `term_eq` (returning `true` on early match before an improper tail, `false` at `[]`, `{badarg, Trace}` on non-list/improper tail before match/cycle).
- **`lists:keyfind/3`:** validates `Pos` is an integer `>= 1` first (`{badarg, Trace}` even on `[]`), skips non-tuples (including maps/closures/match states via `beam_buf_tuple_arity`) and tuples with `arity < Pos`, returns the first matching tuple using safe 64-bit bounds checking (including early match before an improper tail), `false` at `[]`, or `{badarg, Trace}` on non-list/improper tail before match/cycle.
- Unknown `maps:*` and unknown `lists:*` calls fail closed with `cap_denied`.
- Verified by new fixture `w10_maps_lists` (`test_w10_maps_lists` in `beam_host_test.c`, Test 16 in `beam_guest.c` returning `{ok, 932}`) covering heap and `z=4` literal inputs, immutability, duplicates, empty-map proper-list validation, early-match improper tails, `{badmap, M}` / `{badkey, K}` / `{badarg, Trace}` traces, unknown `maps:*`/`lists:*` `cap_denied`, Cheney GC survival (`GC=1`), `3p→4p` growth + exit shrink, and `gc_bif1`/`gc_bif2`/`gc_bif3` `live=0` stack-root safety. All `pal-test` `hello.txt` checks remain unchanged against `os/pal_probe.fs`.

## Wave 11: Expanded `lists` Stdlib Helpers

Added five OTP-compatible, immutable, GC/arena-growth-safe `lists` BIFs to `dispatch_bif` in `beam_vm.c` (with pre-interned atoms `a_keymember`, `a_keyreplace`, `a_keystore`, `a_append`, `a_flatten` in `beam.h`, plus shared `lists_parse_keypos`, `lists_key_search`, `lists_keyscan`, and iterative `lists_flatten_pass` helpers):
- **`lists:keymember/3`:** shares `lists_parse_keypos`/`lists_key_search` with `lists:keyfind/3`; requires `Pos >= 1` (`{badarg, Trace}` on invalid `Pos` or improper list reached before match); skips non-tuples (including maps/closures/match states via `beam_buf_tuple_arity`) and short tuples; returns `true` or `false` with zero heap allocation.
- **`lists:keyreplace/4`:** validates `Pos >= 1`, `is_tuple(NewTuple)`, and properness of the entire input list (`{badarg, Trace}` before allocating on any invalid `Pos`, non-tuple `NewTuple`, or improper list before/after a match); returns the original list unchanged when absent, or allocates `2 * (match_idx + 1)` contiguous cons cells replacing only the first matching tuple and sharing the immutable tail.
- **`lists:keystore/4`:** shares validation and contiguous prefix construction with `lists:keyreplace/4`; replaces the first matching tuple when present or appends `NewTuple` at the end when absent (including `[]` → `[NewTuple]`).
- **`lists:append/2`:** validates `Left` is a proper list (`{badarg, Trace}` on non-list/improper left), permits any term as `Right` (returning `Right` directly when `Left == []`), and copies `Left` into `2 * len` contiguous cons cells linked directly to `Right`.
- **`lists:flatten/1`:** 2-pass iterative explicit-stack flatten (zero host recursion, zero GC scratch aliasing, 272-byte stack frame); preserves non-list leaf terms (including tuples/maps/binaries containing lists) and shared DAGs (`[S, S]`), drops empty nested lists, enforces nesting depth `<= BEAM_COPY_MAX_DEPTH` (`0..16`), per-spine cycle bound, and visit bound (`{badarg, Trace}` on improper list, cycle, or depth overflow), and maps output exceeding `BEAM_MAX_PROC_HEAP_WORDS / 2` (e.g. exponential DAGs) to `{heap_limit, Trace}`.
- Unknown `lists:*` calls continue to fail closed with `cap_denied`.
- Verified by new fixture `w11_lists_extra` (`test_w11_lists_extra` in `beam_host_test.c`, Test 17 in `beam_guest.c` returning `{ok, 351}`) covering heap and `z=4` literal inputs, immutability, 0-tuple `NewTuple`, shared DAGs, depth 16 ok / depth 17 fail, forged heap head (`[self]`) and tail (`[1 | self]`) cycles, exponential-DAG `heap_limit`, all 25 `{badarg, Trace}` cases (including improper tails before and after match), unknown `lists:*` `cap_denied`, Cheney GC survival (`GC=3`), and `3p→4p` dynamic arena growth + exit shrink. All `pal-test` `hello.txt` checks remain unchanged against `os/pal_probe.fs`.

## Build & Verification

Host test suite (assembles all 19 `.beam` fixtures, compiles with `-Wall -Wextra -Werror -pedantic`, verifies zero arena leaks):

```bash
bash user/beam/build_host.sh
```

Freestanding ring-3 ELF64 build (links read-only against `user/dotnet-pal/rbt_pal.c` using BEAM's `user/beam/beam.ld`):

```bash
bash user/beam/build_rbt.sh
readelf -h -S -l user/beam/beam_guest.elf
nm -u user/beam/beam_guest.elf
```

Expected ELF layout (Wave 11, `-Os`):
- `ET_EXEC`, `x86-64`, entry `_start` inside RX segment (`0x8000011947`).
- `PT_LOAD` RX (`PF_R | PF_X`) at `0x8000010000` (`0x1d3f8` bytes: `.text` `0x153e9`, `.rodata` `0x73f8`; ~843 KiB headroom before `0x8000100000`).
- `PT_LOAD` RW (`PF_R | PF_W`) at `0x8000100000` (`0x38318` memsz, `0` filesz: `.bss`/`.lbss` folded cleanly into `.bss`, ending at `0x8000138318`).
- Zero `RWX` segments, zero undefined symbols.

## Recommended Wave 12 Increment

1. **Live `vst` KVM run of `beam_guest.elf` (Tests 1–17):** boot the rebuilt `beam_guest.elf` under `pal-probe` on real KVM with PAL W4's 128-page pool and verify all 17 tests exit `0`, plus verify `config.txt` (`FB7E1B4715060B78BAF03003C07846C4`, 17 bytes) multi-asset lookup.
2. **Real `erlc`-compiled OTP module smoke test:** compile a small Erlang module with real `erlc` (exercising compressed `LitT`, closures, maps, `put_map_exact`, `has_map_fields`, `maps:{get/2,get/3,find/2,is_key/2,put/3,update/3,remove/2,take/2,with/2,without/2,keys/1,values/1,merge/2,to_list/1,from_list/1,size/1}`, `lists:{reverse/1,reverse/2,member/2,keyfind/3,keymember/3,keyreplace/4,keystore/4,append/2,flatten/1}`, `bs_create_bin`, `bs_match`, `trim`/`init_yregs`, `is_function2`, `get_hd`/`get_tl`).
3. **Additional `lists` / `maps` stdlib helpers (as needed by `erlc`):** e.g., fun-taking helpers (`lists:{map/2,filter/2,foldl/3}`, `maps:{fold/3,map/2}`) via trampoline/closure dispatch with reduction accounting, preserving strict immutability and OTP exception traces.
4. **Explicit `log_cap` argument & multi-scheduler OS threads:** pass explicit `log_cap` into `beam_main(pkg_cap, log_cap)` from `UmSandbox` (instead of defaulting to `RBT_PAL_LOG_CAP_DEFAULT`), and map cooperative BEAM schedulers onto `rbt_pal_spawn_thread` + `rbt_pal_futex_wait`/`wake` with per-scheduler work-stealing queues and zero shared mutable Erlang heaps.
