# WASI Preview 1 & Preview 2 on rbt-os

`os/wasi_p2.fs` maps WASI Preview 1 (`wasi_snapshot_preview1`) and WASI Preview 2 (`wasi:*` + `rbt:cap/*`) capability interfaces directly onto `rbt-os` object capabilities — with **zero POSIX emulation**, **zero ambient authority**, and **zero global mutable state**.

## Capability Mapping Table

| WASI Interface | rbt-os Capability | Adapter / Backing | Enforcement |
| :--- | :--- | :--- | :--- |
| `wasi:cli/stdout` | `OutputSink` | `createCaptureSink` / `createCallbackSink` / `ioGetStdoutStream` | Bounded byte quota (`Err NoSpc`), explicit grant required (`Err NoSys` when omitted) |
| `wasi:cli/stderr` | `OutputSink` | `createCaptureSink` / `createCallbackSink` / `ioGetStderrStream` | Bounded byte quota (`Err NoSpc`), explicit grant required |
| `wasi:clocks/monotonic-clock` | `MonotonicClockCap` (or legacy `ClockCap`) | `createMonotonicClockCap` / `createMonotonicClockCapChecked` / `ungrantedMonotonicClockCap` stub; `kernelClockCap`; `ioClockSubscribeDuration` / `ioClockSubscribeInstant` | Independently gated behind explicit `AllowMonotonicClock` grant on `Host` (defaulting to safe ungranted stub returning `Err Perm` on direct calls and `Err NoSys` on ungranted `.wasm` imports); supports `now`, `resolution`, `subscribe-duration`, `subscribe-instant`; `revokeClocks` immediately denies reads and invalidates timer pollables |
| `wasi:clocks/wall-clock` | `WallClockCap` (or legacy `ClockCap`) | `createWallClockCap` / `createWallClockCapChecked` / `ungrantedWallClockCap` stub; explicit `wallBaseNs + monotonic` | Independently gated behind explicit `AllowWallClock` grant on `Host` (zero ambient RTC read; `Err Perm` when ungranted, `Err NoSys` on ungranted `.wasm` imports); supports `now` and `resolution` |
| `wasi:io/poll` | `IoPollable` | `ioSubscribeStream`, `ioClockSubscribeDuration`, `ioClockSubscribeInstant`, `ioPollableReady`, `ioPoll` | Generation-tagged pollable handles, bounded non-blocking `poll` (`1..maxPollables`), rejects stale handles/closed streams (`Err BadF`) and empty/oversized lists (`Err Inval`), cascading revocation on `revokeAll` |
| `wasi:io/streams` | `IoInputStream` / `IoOutputStream` | `createMemInputStream`, `createSinkOutputStream`, `createRingPipe` | Generation-tagged stream handles, bounded chunk size (`maxStreamChunkBytes = 65536`), non-blocking read/write/skip/check-write/flush, stale use-after-close rejected (`Err BadF`), stream close invalidates derived pollables |
| `wasi:random/random` | `RngCap` | Injected callback, explicit `deterministicRng seed` (SplitMix64), or `ungrantedRngCap` stub | Gated behind explicit `AllowRandom` grant on `Host` (`Err Perm` when ungranted/revoked, `Err NoSys` on ungranted `.wasm` imports); single-request cap (`maxRandomRequestBytes = 65536`, `Err Inval` above limit); zero global entropy state; supports `get-random-bytes` and `get-random-u64`; `revokeRandom` immediately denies subsequent calls |
| `wasi:filesystem/types` | `FsCap` | `fsCapOfVfsScope` (`VfsScope.Grant`) or `createMemFsCap` | Strict subtree containment, rejects `..` / leading `/` / trailing `/` / `//` / `\` / NUL / control chars / segment > 56B / depth > 32, rejects symlinks (`Err Loop`), read-only attenuation (`Err Rofs`), byte + entry quotas (`Err NoSpc`), generation revocation (`Err Perm`) |
| `wasi:sockets/tcp` | `NetCap` | Explicit `TcpSocketOps` + `TcpAllowRule[]` | Exact case-insensitive `host:port` allowlist checked *before* connect (`Err ConnRefused`), connection count + TX/RX byte quotas (`Err NoSpc`), cleanup callback on close/revoke |
| `rbt:cap/fonts` | `FontsCap` | `fontsCapOfView` (`Fonts.View`) or `createMemFontsCap` | Attenuated `Fonts/1` policy (`allowedFamilies`, `maxWeight`, `allowItalic`), unauthorized handle read denied (`Err Access`) |
| `rbt:cap/kv` | `KvCap` | `createKvCap` | Strict key validation (`1..64` printable ASCII, no `/`, `\`, `..`, NUL), key & byte quotas, monotonic `AttenuateReadOnly ()`, parent revocation cascades to derived RO views |
| `wasi_snapshot_preview1` | Same `Host` | `p1FdWrite`, `p1FdRead`, `p1FdClose`, `p1ClockTimeGet`, `p1RandomGet`, `proc_exit` | Overflow-free linear-memory slice checks (`EFAULT = 21`), preopen compatibility FDs (`1` stdout, `2` stderr, `3` FS root) |

## Security Invariants

1. **Zero ambient authority**: A `Host` starts with only what is passed in `Capabilities`. `AllowMonotonicClock`, `AllowWallClock`, and `AllowRandom` are tracked independently and default to safe ungranted stubs (`ungrantedMonotonicClockCap`, `ungrantedWallClockCap`, `ungrantedRngCap` returning `Err Perm`). `instantiateModule` checks `isGrantedCoreImport` (not just `isKnownImport`), so any ungranted import in a core `.wasm` module or component fails closed with `Err NoSys` (`52`) *before* executing a single instruction. `revokeClocks` and `revokeRandom` allow independent revocation without tearing down the rest of the host.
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
  - **Per-instance resource ownership tables, `canon resource.{new,drop,rep}`, `own<T>`/`borrow<T>` transfer & cascading destructors**: every `DescSlot` and `LinkedWasmInst` is tagged with a monotonic `OwnerId` (`0` = root `Host`, parent < child). Guest-defined resource types (`0x3F`) allocate nominal monotonic `ResourceTypeId`s and preserve optional `dtor` core function indices (signature-checked as `(i32) -> ()`). `canon resource.new` / `resource.drop` / `resource.rep` (`LCoreFuncResourceOp`, `BindResourceOp`) are backed by a bounded per-`Host` table (`maxGuestResources = 256`) keyed by `(OwnerId, ResourceTypeId)` with strictly monotonic non-reused `i32` handles:
    - Enforces cross-owner and cross-type isolation (`Err Perm`), rejects double-drop and use-after-drop (`Err BadF`), and rejects revoked owners (`Err Perm`).
    - Supports `own<T>` handle transfer (`CabiOwn` / `CValOwn` / `guestResourceTransferOwn`) across typed `canon lift` / `canon lower` bridges and host <-> component calls: atomically invalidates the source handle, allocates a fresh destination handle owned by the callee, and preserves `rep`, `ResourceTypeId`, and `DtorOwnerId` (so dropping a transferred handle via `guestResourceDrop`, `canon resource.drop`, or `revokeOwner` still invokes the original creator's destructor even across `A -> Host -> B`).
    - Supports scoped `borrow<T>` handles (`CabiBorrow` / `CValBorrow` / `guestResourceBorrowBegin` / `guestResourceBorrowEnd`) with `LendCount` tracking: rejects `resource.drop` and `own<T>` transfer while borrowed (`Err Busy`), rejects returning a `borrow<T>` statically at link time via `cabiHasBorrow` / `CompFuncSig.ResultHasBorrow` on `canon lift`, `canon lower`, and `CompExtFunc` imports (including inside `list`/`option`/`result`/`variant`/`tuple`/`record`, with runtime `allowBorrow = false` retained as defense-in-depth), releases borrow handles cleanly on callee return AND on trap/error unwinding (including `ExecTrap` and borrower owner revocation), and rejects use-after-return (`Err BadF`). Explicitly dropping a borrow handle ends the borrow early without invoking the destructor.
    - Deactivates the handle *before* invoking the optional destructor (preventing double-drop / re-entrant corruption).
    - Executes guest Wasm destructors via the iterative `TrampolineFrame` (`TfResourceDtor` / `ExecYieldResourceDrop`) stack on `runWithTypedBridgesWithMode` with shared fuel budget and zero host recursion — including chained `outer.drop -> outer dtor -> inner.drop -> inner dtor` cleanup.
    - Executes callback destructors iteratively via an explicit queue (`drainCallbackDtors`).
    - `AliasExport` for sort `0x03` forwards exported `CompTypeEntry` records from `LCompInstNested` and `LCompInstFromExports` so sibling nested components can share nominal resource types cleanly.
    - `revokeOwner` / `revokeComponentInstance` / `revokeComponent` mark all transitive descendants revoked in one forward pass, deactivate all owned handles and guest resources (decrementing `LendCount` on any surviving non-revoked source handle when a borrower is revoked), and drain registered guest Wasm destructors iteratively via per-owner `OwnerDtorHooks` (zero host recursion), while sibling, parent, and root host handles remain live and uncorrupted.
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
- **Typed `f32`, `f64`, `char`, `tuple`, `list<T>`, `option<T>`, `result<T, E>`, `record`, `variant`, `enum`, `flags`, `own<T>`, `borrow<T>` & `retptr` multi-value lowering**:
  - `cabiPrimTagToType` decodes Component Model binary primitive valtype tags in exact spec order: `0x7F=bool`, `0x7E=s8`, `0x7D=u8`, `0x7C=s16`, `0x7B=u16`, `0x7A=s32`, `0x79=u32`, `0x78=s64`, `0x77=u64`, `0x76=f32`, `0x75=f64`, `0x74=char`, `0x73=string` (fixing the pre-Wave-6 swapped `s`/`u` pairs on `0x7E..0x77`).
  - `cabiLayout` computes `(align, byteSize)` iteratively using `O(depth)` accumulator frames (bounded by `maxCabiDepth = 8`, zero host recursion).
  - `CabiF32` / `CValF32 of uint32` / `cabiLiftF32` / `cabiLowerF32` and `CabiF64` / `CValF64 of uint64` / `cabiLiftF64` / `cabiLowerF64`: 4-byte / 8-byte aligned bit-pattern representations (zero floating-point instructions under `rbtc --kernel`), preserving `-0.0`, `+0.0`, `±inf`, and subnormals bit-exact while deterministically normalizing all NaN bit patterns to canonical quiet NaN (`0x7FC00000u` / `0x7FF8000000000000UL`) via `canonicalizeF32Bits` / `canonicalizeF64Bits` on both lift and lower. Mapped to Component Model binary tags `0x76` (`f32`) / `0x75` (`f64`) and core Wasm flat types `0x7D` (`f32`) / `0x7C` (`f64`) with spec-exact `joinFlatValType` (`(i32, f32) -> i32`, otherwise `i64`).
  - `CabiOwn` / `CValOwn` and `CabiBorrow` / `CValBorrow`: 4-byte aligned `i32` handles; `cabiHasHandle` marks signatures requiring typed bridge marshaling even without linear memory; `cabiHasBorrow` uses an O(depth) `BorrowScan` variant cursor (fail-closed on depth/stack overflow) to reject returning `borrow<T>` statically at link time across `canon lift`, `canon lower`, and `CompExtFunc` imports; iterative `transferHandlesInValue` / `transferHandlesInValueWithUndo` handles nested compounds (`list<own<T>>`, `option<own<T>>`, `result<own<T>, E>`, `tuple`, `record`, `variant`) with zero host recursion, early rejection of `CValVariant (ci, None)` when the case expects a payload or `ci` is out of range (`Err Inval`), and atomic `rollbackOwnTransfers` on any mid-transfer error (e.g., duplicate handle `[h, h]` failing closed with `Err BadF` without leaking ownership into the callee).
  - `CabiChar` / `cabiLiftChar` / `cabiLowerChar`: 4-byte aligned Unicode scalar value (`uint32`), strictly rejecting surrogates `U+D800..U+DFFF` and code points `> U+10FFFF` with `Err Inval` on both lift and lower (`isValidUnicodeScalar`).
  - `CabiTuple` / `cabiTupleLayout` / `cabiLiftTuple` / `cabiLowerTuple`: aligned multi-element tuples (`1..maxCabiRecordFields = 32`), rejecting empty tuples, mismatched element counts, unaligned offsets, and OOB ranges.
  - `cabiRecordLayout` / `cabiLiftRecord` / `cabiLowerRecord`: aligned multi-field records (`1..maxCabiRecordFields = 32`), rejecting empty records, mismatched field counts/names, unaligned offsets, and OOB ranges.
  - `cabiVariantLayout` / `cabiLiftVariant` / `cabiLowerVariant`: canonical 1-, 2-, and 4-byte discriminant widths (`<= 256`, `<= 65536`, `> 65536` cases), canonical payload alignment, strict out-of-range discriminant rejection (`Err Inval`), and payload presence validation.
  - `cabiLiftEnum` / `cabiLowerEnum`: canonical 1-, 2-, and 4-byte discriminants with strict invalid-discriminant rejection (`Err Inval`).
  - `cabiLiftFlags` / `cabiLowerFlags`: canonical 1-byte (`1..8`), 2-byte (`9..16`), 4-byte (`17..32`), and 8-byte two-`u32` (`33..64`) layouts, rejecting unused high bits on both lift and lower (`Err Inval`).
  - `cabiNeedsMem`, `cabiFlatType`, `cabiLiftFlatValue`, and `cabiLowerFlatValue` compute Canonical ABI memory requirements and flattened core signatures iteratively in O(depth) stack space (zero host recursion) and marshal typed arguments/results across `canon lift`/`canon lower` boundaries — including nested `option`/`result`/`variant` inside `CabiTuple`/`CabiRecord` (aligned identically across `cabiFlatType`, `cabiLiftFlatValue`, and `cabiLowerFlatValue` with no conservative `retptr` fallback), large `CabiVariant` flattening up to the full `maxCabiVariantCases = 65540` bound via in-place `FwJoinFold`/`FwJoinNext` folding, exact flat-slot payload advancement (`FlSetPos`), zero-padding (`FlwPadTo`), and strict discriminant/payload validation (`cabiVariantMaxFlatLen`, `FlWrapVariant`). `CanonLift` validates `wasmTypesMatch (expectedCoreSig fs false)` unconditionally (including flat-only signatures where `fs.NeedsMarshal = false`). `cabiLiftFlatValue` covers all `CabiType` cases exhaustively with zero warnings.
  - `cabiLift` / `cabiLower` use explicit work stacks (bounded by `maxCabiWorkItems = 8192`) with strict discriminant validation, element alignment checks, `maxListElems = 4096`, and overflow-free `int64` bounds checks.
  - `cabiTupleLayout`, `cabiLowerRetPtr`, and `cabiLiftRetPtr` implement canonical aligned multi-value `retptr` lowering/lifting.

## `wasi:io/poll` & `wasi:io/streams` Resources

- `IoInputStream`, `IoOutputStream`, and `IoPollable` live inside the same monotonic generation-tagged `Host` descriptor table (`ResInputStream`, `ResOutputStream`, `ResPollable`).
- Backings include `createMemInputStream`, `createSinkOutputStream` (`ioGetStdoutStream` / `ioGetStderrStream`), and bounded non-blocking `createRingPipe`.
- `ioClockSubscribeInstant` and `ioClockSubscribeDuration` create monotonic timer pollables backed exclusively by `ClockCap` (zero raw `rdtsc`, overflow-free deadline clamping to `Int64.MaxValue`).
- `ioSubscribeStream` tracks the backing stream's generation token, so closing a stream immediately invalidates derived pollables even if the slot is later reused (`Err BadF`).
- `ioPoll` is bounded (`1..maxPollables = 32`), non-blocking, fail-closed on any revoked/stale/closed handle, and returns indices of all currently ready pollables. `revokeAll` closes and invalidates every stream and pollable immediately.

## Remaining Future Component-Model Work

1. **Core Wasm IEEE-754 arithmetic & `f32`/`f64` globals/const/load/store opcodes**: Extend the core Wasm interpreter beyond pass-through/bit-pattern float transport once `rbtc --kernel` float codegen is exercised end-to-end.
2. **Async/kernel-event pollable backends**: Wire `IoPollable` / `IoInputStream` / `IoOutputStream` directly to `rbt-os` IPC rings and `Time.Deadline` wakeups without busy-polling or POSIX `select`/`epoll`.
3. **TCP kernel backend**: Wire `NetCap.Ops` to `os/tcp.fs` / `os/netsvc.fs` via scoped IPC channels once an app manifest grants explicit `host:port` rules.
4. **AOT compilation**: Lower validated core Wasm modules into native x86-64 RBO images (extending `user/wasm/lower.mjs`) for hot-path guests running inside ring-3 `UmSandbox` or ring-0 isolated `Box` slots.

## Verification

- Host test suite (`dotnet fsi --define:HOST_TEST --define:VFS_SCOPE_HOST --exec scripts/test_wasi_p2.fsx`): **643 passed, 0 failed** (zero compiler warnings). Covers Waves 1–7 plus Wave 8 `cabiHasBorrow` direct & 300-case variant cursor tests, static link-time rejection of `borrow<R>` returns on `canon lift` (direct, `list`, `option`, `result` ok/err, `variant`, `tuple`, `record`, deeply nested) and `CompExtFunc` imports (with `own<R>` return positive control and runtime `allowBorrow = false` kept as defense-in-depth), aligned `cabiFlatType` for nested `option`/`result`/`variant` inside `CabiTuple`/`CabiRecord` with exact-buffer round-trips, large `CabiVariant` flattening up to `maxCabiVariantCases = 65540` (plus `maxCabiVariantCases + 1` rejection and `> 128` flat tuple overflow rejection), unconditional `CanonLift` core signature validation on flat-only `tuple<option<u64>, u32>` (including fixing a latent `bump` signature mismatch in the Wave 2 nested-component test), and `transferHandlesInValueWithUndo` early rejection + atomic `own<R>` rollback for `CValVariant (ci, None)` on payload-bearing and out-of-range variant cases.
- Architecture lint: `python3 scripts/check_architecture.py --report . os/wasi_p2.fs` reports `0 candidates`.
- Kernel-mode compile: isolated `rbtc --kernel --entry main --define ADDR64 --define RBT --define HOST_TEST` compile of `os/rbt_prelude.fs os/wasi_p2.fs entry_host.fs` succeeded with `RBTC_EXIT=0` (322 functions, `text=2169517 rodata=4032 data=1032 symbols=328 relocs=716 datarelocs=128`, `undefined:` empty).
