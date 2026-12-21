# WASI Preview 1 & Preview 2 on rbt-os

`os/wasi_p2.fs` maps WASI Preview 1 (`wasi_snapshot_preview1`) and WASI Preview 2 (`wasi:*` + `rbt:cap/*`) capability interfaces directly onto `rbt-os` object capabilities — with **zero POSIX emulation**, **zero ambient authority**, and **zero global mutable state**.

## Capability Mapping Table

| WASI Interface | rbt-os Capability | Adapter / Backing | Enforcement |
| :--- | :--- | :--- | :--- |
| `wasi:cli/stdout` | `OutputSink` | `createCaptureSink` / `createCallbackSink` | Bounded byte quota (`Err NoSpc`), explicit grant required (`Err NoSys` when omitted) |
| `wasi:cli/stderr` | `OutputSink` | `createCaptureSink` / `createCallbackSink` | Bounded byte quota (`Err NoSpc`), explicit grant required |
| `wasi:clocks/monotonic-clock` | `ClockCap` | `Time.nowUs () * 1000L` (`kernelClockCap`) or injected callback | Read-only monotonic nanoseconds, zero raw `rdtsc` in guest or runtime |
| `wasi:clocks/wall-clock` | `ClockCap` | Explicit `wallBaseNs + monotonic` or injected callback | Explicit grant; no ambient RTC read |
| `wasi:random/random` | `RngCap` | Injected callback or explicit `deterministicRng seed` (SplitMix64) | Single-request cap (`maxRandomRequestBytes = 65536`), zero global entropy state |
| `wasi:filesystem/types` | `FsCap` | `fsCapOfVfsScope` (`VfsScope.Grant`) or `createMemFsCap` | Strict subtree containment, rejects `..` / leading `/` / trailing `/` / `//` / `\` / NUL / control chars / segment > 56B / depth > 32, rejects symlinks (`Err Loop`), read-only attenuation (`Err Rofs`), byte + entry quotas (`Err NoSpc`), generation revocation (`Err Perm`) |
| `wasi:sockets/tcp` | `NetCap` | Explicit `TcpSocketOps` + `TcpAllowRule[]` | Exact case-insensitive `host:port` allowlist checked *before* connect (`Err ConnRefused`), connection count + TX/RX byte quotas (`Err NoSpc`), cleanup callback on close/revoke |
| `rbt:cap/fonts` | `FontsCap` | `fontsCapOfView` (`Fonts.View`) or `createMemFontsCap` | Attenuated `Fonts/1` policy (`allowedFamilies`, `maxWeight`, `allowItalic`), unauthorized handle read denied (`Err Access`) |
| `rbt:cap/kv` | `KvCap` | `createKvCap` | Strict key validation (`1..64` printable ASCII, no `/`, `\`, `..`, NUL), key & byte quotas, monotonic `AttenuateReadOnly ()`, parent revocation cascades to derived RO views |
| `wasi_snapshot_preview1` | Same `Host` | `p1FdWrite`, `p1FdRead`, `p1FdClose`, `p1ClockTimeGet`, `p1RandomGet`, `proc_exit` | Overflow-free linear-memory slice checks (`EFAULT = 21`), preopen compatibility FDs (`1` stdout, `2` stderr, `3` FS root) |

## Security Invariants

1. **Zero ambient authority**: A `Host` starts with only what is passed in `Capabilities`. Any omitted interface returns `Err NoSys` (`52`); any ungranted import in a `.wasm` module causes instantiation to fail closed *before* executing a single instruction.
2. **Generation-tagged WIT descriptor table**:
   - Handles are `{ Id: int; Generation: int64 }`, packable into a single 64-bit word (`low 16 bits = slot`, `high 48 bits = monotonic generation`).
   - Closing a handle increments its slot's generation token, clears the resource payload, and runs any registered cleanup callback (e.g., closing the backing TCP socket).
   - Reallocating a closed slot assigns a higher generation, so **stale handle use-after-close is always rejected with `Err BadF` (`8`)**.
3. **Instant recursive revocation**: `revokeAll host` marks the host revoked, bumps the generation of every slot, runs all cleanup callbacks, and revokes every attached `FsCap`, `NetCap`, `FontsCap`, and `KvCap`. Calling `VfsScope.revoke` or `Fonts.revoke` externally also immediately takes effect.
4. **No POSIX path semantics**: There is no global root `/`, no `cwd`, no `chdir`, no `open("/etc/passwd")`, no `chmod`/`chown`, no `fork`/`exec`, no signals, no environment inheritance, and no symlink following.
5. **Bounded execution & memory safety**:
   - Pure-F# Wasm v1 stack-machine interpreter (`runModule`) has zero host recursion, bounded call depth (`32`), control depth (`32`), operand stack (`256`), locals (`64`), linear memory page cap (`defaultMaxWasmPages = 4`), and explicit step fuel (`defaultMaxFuel = 1_000_000`).
   - Every linear-memory load/store and host buffer slice is checked with overflow-free `int64` arithmetic (`memRangeOk`).
   - Division by zero traps with `Err Inval`; signed `INT32_MIN / -1` traps with `Err Overflow`; fuel exhaustion returns `Err NoSpc`.

## Existing rbt-os Wasm Runtime Adapters

Under `#if !HOST_TEST`, `os/wasi_p2.fs` integrates directly with the existing Wasm runtime modules in `user/boxes/`:

- **`runWasmProgramWithFs`**: backs `WasmProgram.run`'s unary `rbt.read(index) -> byte option` import with a capability-scoped `FsCap` file read. Returning `None` on revocation/denial traps the guest immediately before subsequent effects (matching `WasmQr.run`).
- **`runWasmMemoryWithHost`**: backs `WasmMemory.run`'s `call(word) -> int64 option` import with capability-scoped dispatch (`op 0` = monotonic ms, `op 1` = random u32, `op 2` = stdout byte).

## Running Rust / Go / Zig / C# `wasm32-wasip2` Components Without POSIX

Modern toolchains increasingly target WASI Preview 2 directly because Preview 2 models OS resources as explicit typed capabilities (WIT resources) rather than POSIX syscalls:

- **Rust** (`cargo build --target wasm32-wasip2` or `wasm32-wasip1`): Rust `std` delegates I/O, clocks, randomness, and sockets to `wasi:cli`, `wasi:clocks`, `wasi:random`, `wasi:filesystem`, and `wasi:sockets`. Only explicitly linked preopened directories (`fsPreopenDir`) and allowlisted TCP rules are reachable on `rbt-os`.
- **Go** (`GOOS=wasip1 GOARCH=wasm` / TinyGo `-target=wasip2`): Go's `os`, `time`, `crypto/rand`, and `net` layers map directly onto `FsCap`, `ClockCap`, `RngCap`, and `NetCap` without a POSIX emulation layer.
- **Zig** (`-Dtarget=wasm32-wasi`): Zig's `std.fs.Dir` is already capability-oriented (`dir.openFile(...)` relative to a preopened handle), matching `fsOpen` 1-to-1.
- **C# / NativeAOT-LLVM** (`wasi-wasm`): .NET's BCL WASI PAL maps `Console.Out`, `Stopwatch`, `RandomNumberGenerator`, and `FileStream` onto the same `Host` capabilities, while `rbt:cap/fonts` and `rbt:cap/kv` expose native `rbt-os` services cleanly without smuggling them through fake `/dev/*` files.

## Future WIT Component-Model Canonical ABI Work

The current `os/wasi_p2.fs` implements a direct core-Wasm ABI (packed 64-bit generation handles, explicit `(offset, len)` slices, and `i32`/`i64` scalar returns) suitable for freestanding bare-metal execution in `rbtc --kernel`. Planned next steps for full `wasm32-wasip2` component binaries:

1. **Component binary parser (layer `0x0d`)**: Decode nested core modules, component type/instance sections, and `canon lift` / `canon lower` declarations.
2. **Canonical ABI memory adapter**: Support guest-exported `cabi_realloc`, `retptr` multi-value lowering, UTF-8 string validation, and typed `list<T>` / `result<T, E>` / `variant` lifting/lowering.
3. **`wasi:io/poll` & streams**: Connect `input-stream` / `output-stream` / `pollable` resources directly to `rbt-os` ring events and `Time.Deadline` without busy-polling or POSIX `select`/`epoll`.
4. **TCP kernel backend**: Wire `NetCap.Ops` to `os/tcp.fs` / `os/netsvc.fs` via scoped IPC channels once an app manifest grants explicit `host:port` rules.
5. **AOT compilation**: Lower validated core Wasm modules into native x86-64 RBO images (extending `user/wasm/lower.mjs`) for hot-path guests running inside ring-3 `UmSandbox` or ring-0 isolated `Box` slots.

## Verification

- Host test suite (`dotnet fsi --define:HOST_TEST --define:VFS_SCOPE_HOST --exec scripts/test_wasi_p2.fsx`): executes real assembled `.wasm` v1 bytecode modules exercising CLI stdout/stderr, clocks, RNG, filesystem R/W + traversal/symlink/RO/quota/revoke + `VfsScope.Grant` bridge, TCP allowlist + quotas + revoke, stale handle rejection across slot reuse, `rbt:cap/fonts` attenuation, `rbt:cap/kv` RO attenuation + parent revocation, WASI P1 linear-memory shims, fail-closed import rejection, fuel exhaustion, OOB/div0 traps, `WasmMemory.run` adapter, and `bootProbe ()`.
- Architecture lint: `python3 scripts/check_architecture.py --report . os/wasi_p2.fs` reports `0 candidates`.
- Kernel-mode compile: `rbtc --kernel --define ADDR64 --define RBT` compiles `os/wasi_p2.fs` + `WasiP2.bootProbe ()` cleanly.
