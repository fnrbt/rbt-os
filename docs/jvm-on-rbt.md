# JVM on `rbt-os`

Design note for running a freestanding, capability-scoped JVM as an untrusted ring-3 sandbox guest over `rbt-os` (`UmSandbox` + base `RBT_SYS_*` PAL ABI).

## Principles

- **Zero JVM-specific kernel code:** ring-0 exposes only format-agnostic memory, thread, fault, clock, RNG, and content-addressed package capability syscalls (`0x1001..0x100D` in [`user/dotnet-pal/rbt_pal.h`](../user/dotnet-pal/rbt_pal.h)).
- **No ambient authority & no POSIX emulation:** ambient APIs (`java/io/*`, `java/net/*`, `java/nio/file/*`, `java/lang/Runtime`, `java/lang/ProcessBuilder`, `java/lang/System`, `java/lang/Thread`) are strictly denied with `java/lang/SecurityException` at both `new` and `invoke*`/`*static` dispatch sites.
- **Strict W^X:** Wave 1 executes pure bytecode interpretation over `R E` code/rodata (`0x8000010000`) and `RW` data/bss/arena (`0x8000020000`) segments. No `RWX` mappings exist.

## Architecture (`user/jvm/`, Wave 1 + Wave 2)

| File | Role |
|---|---|
| [`user/jvm/jvm.h`](../user/jvm/jvm.h) | Public ABI, hard bounds, constant pool/class/object/frame types, bounded free-list block metadata, capability callbacks |
| [`user/jvm/jvm_class.c`](../user/jvm/jvm_class.c) | Strict `0xCAFEBABE` `.class` parser & shared `jvm_validate_field_desc` (zero libc, zero hidden `malloc`) |
| [`user/jvm/jvm_vm.c`](../user/jvm/jvm_vm.c) | Stack-based bytecode interpreter, single-inheritance & covariant array subtyping, exception unwinding, coalescing free-list arena payload GC, `rbt/cap/*` dispatch |
| [`user/jvm/mk_class.py`](../user/jvm/mk_class.py) | Standard JVM `0xCAFEBABE` assembler emitting valid + malformed test `.class` fixtures (`Wave2Test`, `Wave2BadOps`) & `jvm_fixtures.h` |
| [`user/jvm/jvm_host_test.c`](../user/jvm/jvm_host_test.c) | Host unit tests (objects, arrays, reference arrays, `checkcast`/`instanceof`, `tableswitch`/`lookupswitch`, `swap`/`dup2`, recursion, exceptions, capability grants/revocations, ambient denials, malformed classes/ops, GC arena stress) |
| [`user/jvm/jvm_guest.c`](../user/jvm/jvm_guest.c) | Freestanding ring-3 ELF64 guest linked against `../dotnet-pal/rbt_pal.c` and `../dotnet-pal/pal.ld` |
| [`user/jvm/build_host.sh`](../user/jvm/build_host.sh) | Builds and runs host suite with `gcc -Wall -Wextra -Werror` |
| [`user/jvm/build_rbt.sh`](../user/jvm/build_rbt.sh) | Builds freestanding `jvm_guest.elf` (`-ffreestanding -nostdlib`) |

## `.class` Parser (`jvm_class.c`)

- Enforces `0xCAFEBABE` magic, major version `45..69`, class size cap (`256 KiB`), constant-pool count cap (`4096`), field/method/interface/exception-table caps, and `max_stack`/`max_locals` limits (`64`).
- Uses an overflow-safe big-endian cursor (`len - pos < n` checks) and validates modified UTF-8 byte sequences (rejecting raw `0x00` and `>= 0xF0` bytes and truncated multi-byte sequences).
- Handles two-slot `CONSTANT_Long` / `CONSTANT_Double` entries and performs a second validation pass verifying every symbolic index (`Class`, `String`, `NameAndType`, `Fieldref`, `Methodref`, `InterfaceMethodref`) and exact descriptor syntax (`jvm_validate_field_desc`, capped at 255 array dimensions).
- Validates exception table entries (`start_pc < end_pc <= code_length`, `handler_pc < code_length`, valid `catch_type` or `0`) and rejects trailing bytes past the end of the class file.

## Bounded Heap, Interpreter & Exception Model (`jvm_vm.c`)

- **Coalescing free-list arena + handle heap:** class metadata remains pinned in the caller-provided bump arena (`rbt_pal_alloc_pages` on guest, `malloc` on host). Variable-sized object payloads (instance fields, `int[]`, `byte[]`/`boolean[]`, reference arrays, and `String` bytes) are 8-byte aligned and tracked by `payload_offset` / `payload_size`. References are 1-based handles (`0` = `null`) into a bounded `JVM_MAX_OBJECTS` (`1024`) table. Stop-the-world mark-sweep (`jvm_vm_gc`) traces active frames' locals/operand stacks, static stores, `pending_ex`, and `JVM_OBJ_REF_ARRAY` elements, returning dead payloads to an offset-sorted bounded free-list (`JVM_MAX_FREE_BLOCKS = 1024`) with bidirectional coalescing and bump-tail rollback. Allocation automatically triggers GC and retries once on slot or arena exhaustion.
- **Core opcodes (Wave 1 + Wave 2):** `nop`, `aconst_null`, `iconst_*`, `lconst_*`, `bipush`, `sipush`, `ldc`, `ldc_w`, `ldc2_w`, `iload*`, `lload*`, `aload*`, `istore*`, `lstore*`, `astore*`, `pop`, `pop2`, `dup`, `dup2`, `swap`, `iadd`, `ladd`, `isub`, `lsub`, `imul`, `idiv`, `irem`, `ineg`, `iinc`, `lcmp`, `if*`, `if_icmp*`, `ifnull`, `ifnonnull`, `goto`, `tableswitch`, `lookupswitch`, `ireturn`, `lreturn`, `areturn`, `return`, `getstatic`, `putstatic`, `getfield`, `putfield`, `invokevirtual`, `invokespecial`, `invokestatic`, `new`, `newarray`, `anewarray`, `iaload`, `aaload`, `baload`, `iastore`, `aastore`, `bastore`, `arraylength`, `athrow`, `checkcast`, `instanceof`.
- **Wave 2 type & control-flow semantics:**
  - `anewarray` / `aaload` / `aastore`: validates component descriptors (rejecting bare primitives, malformed descriptors, and unknown classes), denies ambient classes including wrapped array descriptors (e.g. `[Ljava/net/Socket;`), checks null/bounds/negative-size, allows `null` stores, and enforces runtime covariance with `java/lang/ArrayStoreException` on mismatch.
  - `checkcast` / `instanceof`: walks single-inheritance user class chains and built-in exception/String/Object hierarchies, distinguishes primitive arrays (`[I`, `[B`, `[Z`), supports covariant reference arrays (`Derived[] <: Base[]`, `int[][] <: Object[]`, `Derived[][] <: Object[]`), passes `null` through `checkcast` and yields `0` on `instanceof`, and throws `java/lang/ClassCastException` on mismatch.
  - `tableswitch` / `lookupswitch`: enforces strict 4-byte zero padding, overflow-safe range/count validation (64-bit arithmetic catching `INT32_MIN..INT32_MAX` and negative `npairs`), strictly ascending `lookupswitch` keys with binary search lookup, and validates all jump targets (default and every case entry) against `[0, code_len)`.
  - `swap` / `dup2`: enforces JVMS computational type category rules (category-1 `swap`, category-1 pair and category-2 `long` `dup2`).
- **Safety checks:** null dereference (`NullPointerException`), divide-by-zero (`ArithmeticException`), JVMS wrapping semantics for `INT32_MIN / -1` and `INT32_MIN % -1`, array bounds (`ArrayIndexOutOfBoundsException`), negative array size (`NegativeArraySizeException`), incompatible store (`ArrayStoreException`), failed cast (`ClassCastException`), bytecode/branch bounds checks, stack/frame depth limits, and a configurable instruction step budget (`JVM_DEFAULT_MAX_STEPS = 1_000_000`).
- **Exception unwinding:** preserves each frame's `fault_pc` across calls and scans `exc_table` from top frame downward, matching `catch_type == 0` and delegating type checks to the unified `obj_is_assignable_to` hierarchy walker. Uncaught exceptions terminate cleanly with `JVM_ERR_UNCAUGHT_EX` and `vm->last_exception`.
- **Inheritance:** `resolve_instance_field` computes flat field offsets across superclass chains so subclass fields never collide with inherited fields; `invokevirtual` dispatches through the runtime object's class hierarchy.

## Capability Natives vs Denied Ambient APIs

### Granted via `rbt/cap/*` (backed by base `RBT_SYS_*` syscalls)

| JVM Method | PAL Syscall | Capability Flag |
|---|---|---|
| `rbt/cap/Clock.nowNs()J` | `RBT_SYS_CLOCK_NOW_NS` (`0x100A`) | `allow_clock` |
| `rbt/cap/Random.nextBytes([B)I` | `RBT_SYS_GET_RANDOM` (`0x100B`) | `allow_random` |
| `rbt/cap/Pkg.openAsset(JJ)J` | `RBT_SYS_PKG_OPEN_ASSET` (`0x100C`) | `allow_pkg` + `pkg_cap != 0` |
| `rbt/cap/Pkg.lastAssetSize()J` | (last opened asset metadata) | `allow_pkg` |

Missing/revoked flags or `NULL` callbacks cleanly throw `java/lang/SecurityException`. Unknown `rbt/cap/*` methods also throw `java/lang/SecurityException`.

### Strictly Denied Ambient APIs (`java/lang/SecurityException`)

- `java/io/*` (e.g. `java/io/File.<init>`)
- `java/net/*` (e.g. `java/net/Socket`)
- `java/nio/file/*`
- `java/lang/Runtime` (e.g. `Runtime.exec`)
- `java/lang/ProcessBuilder`
- `java/lang/System`
- `java/lang/Thread`

## Build & Verify

```bash
# Host test suite (-Wall -Wextra -Werror)
bash user/jvm/build_host.sh

# Freestanding ring-3 ELF64 guest (defaults to /tmp/jvm_guest.elf)
bash user/jvm/build_rbt.sh /tmp/jvm_guest.elf
readelf -h -l /tmp/jvm_guest.elf
```

## Path to Wave 3+ (UmSandbox Oracle, Packages/1 Loading, Native Image & W^X JIT)

- **Wave 2 (complete — core opcodes & GC reclamation):** added `anewarray`/`aastore`/`aaload`, `checkcast`/`instanceof`, `tableswitch`/`lookupswitch` (strict 4-byte zero padding, overflow-safe bounds, target validation), `swap`/`dup2`, unified single-inheritance + covariant array subtyping, bounded coalescing free-list arena payload reclamation with bump-tail rollback, and expanded host + guest tests.
- **Wave 3 — UmSandbox oracle, `Packages/1` classloading & interfaces:** wire `jvm_guest.elf` into a host `UmSandbox` test harness executing live syscalls, add `Packages/1` `.class`/JAR asset loading (zero ambient filesystem paths), add `invokeinterface`/`ldc` class literals/`wide`/`i2l`/`l2i`/bitwise shifts/masks, and add basic `String` helpers.
- **Wave 4 — GraalVM Native Image:** AOT-compile Java applications to freestanding ring-3 ELF64 binaries linking against the `rbt-os` capability PAL (`rbt_pal.h` + capability-backed `VfsScope`/`netsvc`/`Packages/1` substitutions, removing ambient JDK providers at build time).
- **Wave 5 — Dual-mapped W^X JIT:** add a tiered baseline/C1 JIT targeting `UmSandbox` dual-mapped code regions (`allocDualRegion` + `writeDualCode` + `sealRegionRx`) so JIT-emitted machine code is never mapped `RWX`.
