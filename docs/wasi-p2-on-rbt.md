# WASI Preview 1 & Preview 2 on rbt-os

`os/wasi_p2.fs` maps WASI Preview 1 (`wasi_snapshot_preview1`) and WASI Preview 2 (`wasi:*` + `rbt:cap/*`) capability interfaces directly onto `rbt-os` object capabilities — with **zero POSIX emulation**, **zero ambient authority**, and **zero global mutable state**.

## Capability Mapping Table

| WASI Interface | rbt-os Capability | Adapter / Backing | Enforcement |
| :--- | :--- | :--- | :--- |
| `wasi:cli/stdout` | `OutputSink` | `createCaptureSink` / `createCallbackSink` / `ioGetStdoutStream` | Bounded byte quota (`Err NoSpc`), explicit grant required (`Err NoSys` when omitted) |
| `wasi:cli/stderr` | `OutputSink` | `createCaptureSink` / `createCallbackSink` / `ioGetStderrStream` | Bounded byte quota (`Err NoSpc`), explicit grant required |
| `wasi:clocks/monotonic-clock` | `ClockCap` | `Time.nowUs () * 1000L` (`kernelClockCap`) or injected callback; `ioClockSubscribeDuration` / `ioClockSubscribeInstant` | Read-only monotonic nanoseconds and overflow-free timer pollables, zero raw `rdtsc` in guest or runtime |
| `wasi:clocks/wall-clock` | `ClockCap` | Explicit `wallBaseNs + monotonic` or injected callback | Explicit grant; no ambient RTC read |
| `wasi:io/poll` | `IoPollable` | `ioSubscribeStream`, `ioClockSubscribeDuration`, `ioClockSubscribeInstant`, `ioPollableReady`, `ioPoll` | Generation-tagged pollable handles, bounded non-blocking `poll` (`1..maxPollables`), rejects stale handles/closed streams (`Err BadF`) and empty/oversized lists (`Err Inval`), cascading revocation on `revokeAll` |
| `wasi:io/streams` | `IoInputStream` / `IoOutputStream` | `createMemInputStream`, `createSinkOutputStream`, `createRingPipe` | Generation-tagged stream handles, bounded chunk size (`maxStreamChunkBytes = 65536`), non-blocking read/write/skip/check-write/flush, stale use-after-close rejected (`Err BadF`), stream close invalidates derived pollables |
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

## Component-Model Binary Parser & Multi-Module Linker (Layer `0x0d`)

`os/wasi_p2.fs` detects, parses, links, and executes WebAssembly Component Model binaries directly without external dependencies or host recursion:

- **Preamble**: `0x00 0x61 0x73 0x6d 0x0d 0x00 0x01 0x00` (`isComponentBinary`).
- **Sections decoded (`0..11`)**:
  - `0` (`custom`): bounded skipping (`maxCustomSectionBytes = 65536`) with strict UTF-8 name validation.
  - `1` (`core:module`): validated via `parseWasmModule` (`maxComponentCoreModules = 8`).
  - `2` (`core:instance`): `instantiate` (`0x00 modidx args`, enforcing `0x12` instance sort) and `from-exports` (`0x01 exports`, validating every `core:sort`).
  - `3` (`core:type`): core functypes (`0x60`) and core moduletypes (`0x50`) parsed iteratively with an explicit bounded stack (`maxCoreTypeDepth = 4`, zero host recursion), validating `core:valtype`, `limits` (`max >= min`), and `mut` flags.
  - `4` (`component`): nested component binaries traversed with an explicit bounded stack (`maxComponentDepth = 4`, zero host recursion; deeper nesting fails closed with `Err Overflow`). Per-depth `start` tracking allows each component its own single `start` section while rejecting duplicates (`Err Inval`).
  - `5` (`instance`): component `instantiate` (`0x00 compidx args`) and `from-exports` (`0x01 exports`) with strict sort and UTF-8 validation.
  - `6` (`alias`): `export` (`0x00`), `core:export` (`0x01`), and `outer` (`0x02`, rejecting `outerCount > curDepth`), enforcing sort/target compatibility.
  - `7` (`type`): primitives, `func` (`0x40`), `list` (`0x70`), `option` (`0x6B`), `result` (`0x6A`), `own` (`0x69`), `borrow` (`0x68`), `tuple` (`0x6E`), `record` (`0x72`), `flags` (`0x6D`), `enum` (`0x6C`), `variant` (`0x71`), and `resource` (`0x3F`).
  - `8` (`canon`): `canon lift` (`0x00 0x00`), `canon lower` (`0x01 0x00`), `resource.new` (`0x02`), `resource.drop` (`0x03`), `resource.rep` (`0x04`), and canonical options (`utf8`, `utf16`, `compact-utf16`, `memory`, `realloc`, `post-return`). Rejects `post-return` on `canon lower`.
  - `9` (`start`): single start section per component (`funcIdx`, `vec(valueIdx)`, `resultCount`) with strict trailing-byte rejection.
  - `10` (`import`) & `11` (`export`): plain and interface names (with `@version` stripping during capability matching), strict UTF-8 and `core:sort` validation, and exact section boundary checks (trailing garbage rejected).
- **Multi-module linking, nested component instantiation & cross-module dispatch (`instantiateComponent`, `callComponentExport`, `callComponentExportTyped`, `callComponentInstanceExport`, `callComponentInstanceExportTyped`)**:
  - Walks declarations (`RootDecls`) in exact binary definition order across independent `core:module`, `core:instance`, `core:func`, `core:memory`, `core:type`, `type`, `func`, `instance`, `value`, and nested-component index spaces.
  - **Iterative nested component instantiation (`CompInstInstantiate`)**: executes depth-1+ section-4 nested components on an explicit bounded `LinkFrame` stack (zero host recursion, bounded by `maxComponentDepth`), including per-child `start` hooks and independent shared-nothing core Wasm instances.
  - **Outer-alias propagation (`AliasOuter`)**: `parseComponentAtDepth` tracks enclosing depth so `outer k` aliases inside nested components resolve iteratively across `ParentFrameIdx` chains for `core:type`, `core:module`, `type`, and `component` sorts (rejecting `outerCount > curDepth` with `Err Inval`). `AliasExport` also pulls functions, values, and instances directly out of instantiated nested components.
  - **Per-instance resource ownership tables & cascading revocation**: every `DescSlot` and `LinkedWasmInst` is tagged with a monotonic `OwnerId` (`0` = root `Host`, parent < child). `transferHandleOwner` / `activeOwnedHandleCount` / `isOwnerLive` / `revokeComponentInstance` / `revokeComponent` manage isolated ownership tables: revoking a child instance drops only its owned handles (and its descendants') and blocks future calls to its exports with `Err Perm`, while sibling, parent, and root host handles remain live and uncorrupted. Revoking a parent cascades iteratively in one forward pass to all descendants.
  - **Automatic typed `canon lift` / `canon lower` marshaling**: section-7 type definitions (`CompTypeDef`, `CompFuncSigDef`) are preserved and resolved eagerly in definition order. `CanonLift` and `CanonLower` enforce `CanonMemory` and `CanonRealloc` requirements (clean `Err Inval` on missing `memory`/`realloc` or wrong `cabi_realloc` signature). Cross-module typed bridges execute on an iterative trampoline (`runWithTypedBridges`, zero host recursion) with shared fuel budget, runtime re-entrancy cycle detection (`Err Loop`), `cabi_realloc` calls via strictly non-recursive `cabiAllocOfLinked`, and `CanonPostReturn` execution.
  - Supports **shared-nothing multi-instantiation**: instantiating the same `core:module` or nested `component` twice allocates independent linear memories, globals, and ownership tables.
  - Automatically runs section `9` (`start`) during `instantiateComponent` (and inside each instantiated nested component); any trap/error fails instantiation closed and rolls back the owner scope.
  - `runComponent` transparently dispatches components with linking sections (`2`/`5`/`6`/`9`) through `instantiateComponent` + `callComponentExport`, while keeping Wave 1 direct execution for simple single-module components.
- **Fail-closed pre-execution checks**:
  - Rejects malformed section lengths, overflowing LEB128 encodings (including 5th-byte `u32` overflow bits), truncation, invalid UTF-8 names, duplicate `start` sections, excessive nesting depth (`Err Overflow`), bad/forward indices (`Err Inval`), missing exports (`Err NoEnt`), signature mismatches (`Err Inval`), and ungranted/unknown imports (`Err NoSys`) *before* executing a single instruction.
  - Detects cycles statically (self-reference checks + iterative 3-color DFS across the `core:instance` call graph) and at runtime (re-entrant `canon lift`/`lower` frame guard), failing closed with `Err Loop`.

## Canonical ABI Memory Adapter

`os/wasi_p2.fs` implements a pure-F#, zero-host-recursion Canonical ABI memory adapter with overflow-free `int64` pointer arithmetic:

- **`cabi_realloc`**:
  - `cabiAllocOfInstance`: invokes a guest module's real exported `cabi_realloc(oldPtr, oldSize, align, newSize) -> ptr` via `instantiateModule` / `callInstanceFunc`, enforcing power-of-2 alignment (`1..16`), bounded fuel, and overflow-free slice validation (`cabiAllocValidatePtr`) on every returned pointer.
  - `createCabiBump` / `cabiBumpRealloc` / `cabiAllocOfBump`: explicit bounded bump-adapter inside a guest memory region with overflow-free `int64` checks and grow-and-copy semantics.
- **Strict RFC 3629 UTF-8** (`validateUtf8`, `decodeUtf8Strict`, `encodeUtf8Strict`):
  - Rejects overlong 2/3/4-byte encodings, UTF-16 surrogates (`U+D800..U+DFFF`), code points `> U+10FFFF`, stray continuation bytes, truncated sequences, and lone UTF-16 surrogates on encode.
- **Typed `char`, `tuple`, `list<T>`, `option<T>`, `result<T, E>`, `record`, `variant`, `enum`, `flags` & `retptr` multi-value lowering**:
  - `cabiLayout` computes `(align, byteSize)` iteratively using `O(depth)` accumulator frames (bounded by `maxCabiDepth = 8`, zero host recursion).
  - `CabiChar` / `cabiLiftChar` / `cabiLowerChar`: 4-byte aligned Unicode scalar value (`uint32`), strictly rejecting surrogates `U+D800..U+DFFF` and code points `> U+10FFFF` with `Err Inval` on both lift and lower (`isValidUnicodeScalar`).
  - `CabiTuple` / `cabiTupleLayout` / `cabiLiftTuple` / `cabiLowerTuple`: aligned multi-element tuples (`1..maxCabiRecordFields = 32`), rejecting empty tuples, mismatched element counts, unaligned offsets, and OOB ranges.
  - `cabiRecordLayout` / `cabiLiftRecord` / `cabiLowerRecord`: aligned multi-field records (`1..maxCabiRecordFields = 32`), rejecting empty records, mismatched field counts/names, unaligned offsets, and OOB ranges.
  - `cabiVariantLayout` / `cabiLiftVariant` / `cabiLowerVariant`: canonical 1-, 2-, and 4-byte discriminant widths (`<= 256`, `<= 65536`, `> 65536` cases), canonical payload alignment, strict out-of-range discriminant rejection (`Err Inval`), and payload presence validation.
  - `cabiLiftEnum` / `cabiLowerEnum`: canonical 1-, 2-, and 4-byte discriminants with strict invalid-discriminant rejection (`Err Inval`).
  - `cabiLiftFlags` / `cabiLowerFlags`: canonical 1-byte (`1..8`), 2-byte (`9..16`), 4-byte (`17..32`), and 8-byte two-`u32` (`33..64`) layouts, rejecting unused high bits on both lift and lower (`Err Inval`).
  - `cabiNeedsMem`, `cabiFlatType`, `cabiLiftFlatValue`, and `cabiLowerFlatValue` compute Canonical ABI memory requirements and flattened core signatures iteratively (zero host recursion) and marshal typed arguments/results across `canon lift`/`canon lower` boundaries.
  - `cabiLift` / `cabiLower` use explicit work stacks (bounded by `maxCabiWorkItems = 8192`) with strict discriminant validation, element alignment checks, `maxListElems = 4096`, and overflow-free `int64` bounds checks.
  - `cabiTupleLayout`, `cabiLowerRetPtr`, and `cabiLiftRetPtr` implement canonical aligned multi-value `retptr` lowering/lifting.

## `wasi:io/poll` & `wasi:io/streams` Resources

- `IoInputStream`, `IoOutputStream`, and `IoPollable` live inside the same monotonic generation-tagged `Host` descriptor table (`ResInputStream`, `ResOutputStream`, `ResPollable`).
- Backings include `createMemInputStream`, `createSinkOutputStream` (`ioGetStdoutStream` / `ioGetStderrStream`), and bounded non-blocking `createRingPipe`.
- `ioClockSubscribeInstant` and `ioClockSubscribeDuration` create monotonic timer pollables backed exclusively by `ClockCap` (zero raw `rdtsc`, overflow-free deadline clamping to `Int64.MaxValue`).
- `ioSubscribeStream` tracks the backing stream's generation token, so closing a stream immediately invalidates derived pollables even if the slot is later reused (`Err BadF`).
- `ioPoll` is bounded (`1..maxPollables = 32`), non-blocking, fail-closed on any revoked/stale/closed handle, and returns indices of all currently ready pollables. `revokeAll` closes and invalidates every stream and pollable immediately.

## Remaining Future Component-Model Work

1. **Canonical ABI `f32` / `f64` & full `resource.{new,drop,rep}` execution**: Add IEEE-754 float scalar types and wire `canon resource.new`/`resource.drop`/`resource.rep` opcodes directly to each instance's `OwnerId` resource table with guest destructor invocation.
2. **Async/kernel-event pollable backends**: Wire `IoPollable` / `IoInputStream` / `IoOutputStream` directly to `rbt-os` IPC rings and `Time.Deadline` wakeups without busy-polling or POSIX `select`/`epoll`.
3. **TCP kernel backend**: Wire `NetCap.Ops` to `os/tcp.fs` / `os/netsvc.fs` via scoped IPC channels once an app manifest grants explicit `host:port` rules.
4. **AOT compilation**: Lower validated core Wasm modules into native x86-64 RBO images (extending `user/wasm/lower.mjs`) for hot-path guests running inside ring-3 `UmSandbox` or ring-0 isolated `Box` slots.

## Verification

- Host test suite (`dotnet fsi --define:HOST_TEST --define:VFS_SCOPE_HOST --exec scripts/test_wasi_p2.fsx`): **307 passed, 0 failed**. Covers everything from Waves 1–2 plus Wave 3 nested component instantiation (`CompInstInstantiate` twice with isolated mutable state, child `start` hooks, depth-2 nesting, `outer 1`/`outer 2` alias propagation, `AliasExport` from child instances, bad `outer` depth rejection), per-instance resource ownership tables (child revocation drops only its own handles/pollables and blocks its exports with `Err Perm` while sibling/parent/host remain live; parent revocation cascades to descendants while root host `0` remains live), Canonical ABI `char` & `tuple` (BMP/non-BMP round-trips, surrogate `U+D800..U+DFFF` & `> U+10FFFF` rejection, mixed-alignment tuples, nested `list<tuple<char, option<record>>>`, `cabiNeedsMem`, `cabiFlatType`), and automatic typed `canon lift`/`canon lower` marshaling (`string`, `list<u32>`, `record`, `char`, `post-return`, cross-module `cabi_realloc` bridge round-trip reading `"WASM32"` back from caller memory, clean `Err Inval` on missing `memory`/`cabi_realloc`/bad `realloc` signature, caller OOB `Err Fault`, and invalid UTF-8 `Err Inval`).
- Architecture lint: `python3 scripts/check_architecture.py --report . os/wasi_p2.fs` reports `0 candidates`.
- Kernel-mode compile: isolated `rbtc --kernel --entry main --define ADDR64 --define RBT --define HOST_TEST` compile of `os/rbt_prelude.fs os/wasi_p2.fs` succeeded with `RBTC_EXIT=0` (291 functions, `text=1888794 rodata=4008 data=944 symbols=297`, `undefined:` empty). Full `os/files.txt` compile using the cached `rbtc/current` snapshot fails earlier on unrelated `os/raw.fs` (`2189` errors).
