# JVM on `rbt-os`

Design note for running a freestanding, capability-scoped JVM as an untrusted ring-3 sandbox guest over `rbt-os` (`UmSandbox` + base `RBT_SYS_*` PAL ABI).

## Principles

- **Zero JVM-specific kernel code:** ring-0 exposes only format-agnostic memory, thread, fault, clock, RNG, and content-addressed package capability syscalls (`0x1001..0x100D` in [`user/dotnet-pal/rbt_pal.h`](../user/dotnet-pal/rbt_pal.h)).
- **No ambient authority & no POSIX emulation:** ambient APIs (`java/io/*`, `java/net/*`, `java/nio/file/*`, `java/lang/Runtime`, `java/lang/ProcessBuilder`, `java/lang/System`, `java/lang/Thread`) are strictly denied with `java/lang/SecurityException` at both `new` and `invoke*`/`*static` dispatch sites.
- **Strict W^X:** executes pure bytecode interpretation over a dedicated [`user/jvm/jvm.ld`](../user/jvm/jvm.ld) layout with `R E` code/rodata (`0x8000010000..0x8000040000`, 192 KiB window) and `RW` data/bss/arena (`0x8000040000+`). No `RWX` mappings exist.

## Architecture (`user/jvm/`, Wave 1–5)

| File | Role |
|---|---|
| [`user/jvm/jvm.h`](../user/jvm/jvm.h) | Public ABI, hard bounds (`JVM_MAX_STRINGBUILDER_CAP = 4096`), constant pool/class/object/frame types (`JVM_ACC_INTERFACE`, `JVM_OBJ_CLASS`, `JVM_OBJ_STRINGBUILDER`), `JVM_ERR_ACCESS_DENIED`, bounded free-list block metadata, capability callbacks & `jvm_load_class_from_cap` |
| [`user/jvm/jvm.ld`](../user/jvm/jvm.ld) | Dedicated freestanding x86-64 W^X linker script (`PT_LOAD` RX at `0x8000010000` with 192 KiB guard `ASSERT`, `PT_LOAD` RW at `0x8000040000` covering `.data*`/`.ldata*`/`.bss*`/`.lbss*`/`COMMON`, discards `.eh_frame*`/`.note*`/`.comment*`/`.gnu.hash*`/`.dynsym*`/`.dynstr*`) |
| [`user/jvm/jvm_class.c`](../user/jvm/jvm_class.c) | Strict `0xCAFEBABE` `.class` parser & shared `jvm_validate_field_desc`, `interfaces[]` & `InterfaceMethodref` validation (zero libc, zero hidden `malloc`) |
| [`user/jvm/jvm_vm.c`](../user/jvm/jvm_vm.c) | Stack-based bytecode interpreter, single-inheritance + interface hierarchy + covariant array subtyping, `invokeinterface`, `wide` prefix, long arithmetic/shifts, narrowing casts, `dup_x1`/`dup_x2`/strict `pop2`/`lcmp`, `multianewarray`, `if_acmp*`, `ldc` class literals, `String` (`length`/`charAt`/`substring`/`equals`/`indexOf`/`startsWith`/`endsWith`/`valueOf`)/`StringBuilder` (`append(String/I/J/C)`/`toString`/`length`)/`Class` helpers, `jvm_load_class_from_cap`, exception unwinding, coalescing free-list arena payload GC, `rbt/cap/*` dispatch |
| [`user/jvm/mk_class.py`](../user/jvm/mk_class.py) | Standard JVM `0xCAFEBABE` assembler emitting 27 valid + 23 malformed test `.class` fixtures (including `Wave2Test`, `Wave2BadOps`, `BaseIface`/`SubIface`/`ExtraIface`/`Impl*`, `Wave3Test`, `Wave3BadOps`, `Wave4Test`, `Wave4BadOps`, `Wave5Test`, `Wave5BadOps`, `CapLoadedDemo`, `EvilAmbient`) & `jvm_fixtures.h` |
| [`user/jvm/jvm_host_test.c`](../user/jvm/jvm_host_test.c) | Host unit tests (241 checks: Wave 1–4 plus Wave 5 `dup_x1`, `dup_x2`, strict `pop2`/`lcmp`, `multianewarray` + covariance/partial/ambient/GC stress, `String.indexOf`/`valueOf`/`startsWith`/`endsWith`, `StringBuilder.append(J/C)` + MUTF-8/OOM, negative tests) |
| [`user/jvm/jvm_guest.c`](../user/jvm/jvm_guest.c) | Freestanding ring-3 ELF64 guest linked against `../dotnet-pal/rbt_pal.c` (read-only) and local `jvm.ld` (Wave 1–5 smoke checks) |
| [`user/jvm/build_host.sh`](../user/jvm/build_host.sh) | Builds and runs host suite with `gcc -Wall -Wextra -Werror` |
| [`user/jvm/build_rbt.sh`](../user/jvm/build_rbt.sh) | Builds freestanding `jvm_guest.elf` (`-ffreestanding -Os -fno-jump-tables --gc-sections -T jvm.ld`) |

## `.class` Parser (`jvm_class.c`)

- Enforces `0xCAFEBABE` magic, major version `45..69`, class size cap (`256 KiB`), constant-pool count cap (`4096`), field/method/interface/exception-table caps, and `max_stack`/`max_locals` limits (`64`).
- Uses an overflow-safe big-endian cursor (`len - pos < n` checks) and validates modified UTF-8 byte sequences (rejecting raw `0x00` and `>= 0xF0` bytes and truncated multi-byte sequences).
- Handles two-slot `CONSTANT_Long` / `CONSTANT_Double` entries and performs a second validation pass verifying every symbolic index (`Class`, `String`, `NameAndType`, `Fieldref`, `Methodref`, `InterfaceMethodref`) and exact descriptor syntax (`jvm_validate_field_desc`, capped at 255 array dimensions).
- Validates `interfaces[]` entries (rejecting non-`Class` tags, out-of-bounds indices, self-implementation, duplicates by index or name, empty/array class names), `ACC_INTERFACE` flag consistency (`ACC_ABSTRACT` required, `ACC_FINAL` forbidden), `this_class`/`super_class` non-empty non-array names, and `InterfaceMethodref` (tag `11`) targets (valid method descriptor, non-array class name, method name not `<init>`/`<clinit>`).
- Validates exception table entries (`start_pc < end_pc <= code_length`, `handler_pc < code_length`, valid `catch_type` or `0`) and rejects trailing bytes past the end of the class file.

## Bounded Heap, Interpreter & Exception Model (`jvm_vm.c`)

- **Coalescing free-list arena + handle heap:** class metadata remains pinned in the caller-provided bump arena (`rbt_pal_alloc_pages` on guest, `malloc` on host). Variable-sized object payloads (instance fields, `int[]`, `byte[]`/`boolean[]`, reference arrays, and `String` bytes) are 8-byte aligned and tracked by `payload_offset` / `payload_size`. References are 1-based handles (`0` = `null`) into a bounded `JVM_MAX_OBJECTS` (`1024`) table. Stop-the-world mark-sweep (`jvm_vm_gc`) traces active frames' locals/operand stacks, static stores, `pending_ex`, and `JVM_OBJ_REF_ARRAY` elements, returning dead payloads to an offset-sorted bounded free-list (`JVM_MAX_FREE_BLOCKS = 1024`) with bidirectional coalescing and bump-tail rollback. Allocation automatically triggers GC and retries once on slot or arena exhaustion.
- **Core opcodes (Wave 1–5):** `nop`, `aconst_null`, `iconst_*`, `lconst_*`, `bipush`, `sipush`, `ldc` (int/String/Class), `ldc_w`, `ldc2_w`, `iload*`, `lload*`, `aload*`, `istore*`, `lstore*`, `astore*`, `pop`, `pop2`, `dup`, `dup_x1`, `dup_x2`, `dup2`, `swap`, `iadd`, `ladd`, `isub`, `lsub`, `imul`, `lmul`, `idiv`, `ldiv`, `irem`, `lrem`, `ineg`, `lneg`, `ishl`, `lshl`, `ishr`, `lshr`, `iushr`, `lushr`, `iand`, `land`, `ior`, `lor`, `ixor`, `lxor`, `iinc`, `i2l`, `l2i`, `i2b`, `i2c`, `i2s`, `lcmp`, `if*`, `if_icmp*`, `if_acmp*`, `ifnull`, `ifnonnull`, `goto`, `tableswitch`, `lookupswitch`, `ireturn`, `lreturn`, `areturn`, `return`, `getstatic`, `putstatic`, `getfield`, `putfield`, `invokevirtual`, `invokespecial`, `invokestatic`, `invokeinterface`, `new`, `newarray`, `anewarray`, `multianewarray`, `iaload`, `aaload`, `baload`, `iastore`, `aastore`, `bastore`, `arraylength`, `athrow`, `checkcast`, `instanceof`, `wide` (`iload`/`aload`/`istore`/`astore`/`iinc`).
- **Wave 2 type & control-flow semantics:**
  - `anewarray` / `aaload` / `aastore`: validates component descriptors (rejecting bare primitives, malformed descriptors, and unknown classes), denies ambient classes including wrapped array descriptors (e.g. `[Ljava/net/Socket;`), checks null/bounds/negative-size, allows `null` stores, and enforces runtime covariance with `java/lang/ArrayStoreException` on mismatch.
  - `checkcast` / `instanceof`: walks single-inheritance user class chains, transitive interface hierarchies, and built-in exception/`String`/`Class`/`Object` hierarchies, distinguishes primitive arrays (`[I`, `[B`, `[Z`), supports covariant reference and interface arrays (`Derived[] <: Base[]`, `ImplA[] <: BaseIface[]`, `int[][] <: Object[]`, `Derived[][] <: Object[]`), passes `null` through `checkcast` and yields `0` on `instanceof`, and throws `java/lang/ClassCastException` on mismatch.
  - `tableswitch` / `lookupswitch`: enforces strict 4-byte zero padding, overflow-safe range/count validation (64-bit arithmetic catching `INT32_MIN..INT32_MAX` and negative `npairs`), strictly ascending `lookupswitch` keys with binary search lookup, and validates all jump targets (default and every case entry) against `[0, code_len)`.
  - `swap` / `dup2`: enforces JVMS computational type category rules (category-1 `swap`, category-1 pair and category-2 `long` `dup2`).
- **Wave 3 interface, bitwise, class-literal & `String` semantics:**
  - `invokeinterface` (`0xB9`): enforces `JVM_CP_INTERFACE_METHODREF` (tag `11`), non-zero `count == arg_slots + 1`, zero 4th operand byte, non-`<init>`/`<clinit>`, ambient denial, `NullPointerException` on null receiver, `IncompatibleClassChangeError` when the target is not an interface or the receiver does not implement it (or resolves to a static method), class + superinterface hierarchy dispatch (including concrete default methods), and `AbstractMethodError` when unimplemented or abstract.
  - Bitwise/shift/conversion opcodes (`i2l`, `l2i`, `iand`, `ior`, `ixor`, `ishl`, `ishr`, `iushr`, `land`, `lor`, `lxor`): implemented using unsigned arithmetic with JVMS shift masking (`& 0x1F`) and UB-free sign-extending `ishr`.
  - `ldc` / `ldc_w` class literals (`JVM_CP_CLASS`): validates descriptor/class name, enforces ambient denial (`SecurityException`), allocates `JVM_OBJ_CLASS` instances with `Class.getName()Ljava/lang/String;` (`/` -> `.`) and `Class.equals(Ljava/lang/Object;)Z`.
  - Built-in `java/lang/String` native helpers: `length()I` (modified UTF-8 to UTF-16 code unit count), `charAt(I)C` (throwing `StringIndexOutOfBoundsException` on bounds errors), and `equals(Ljava/lang/Object;)Z` (including polymorphic dispatch via `Object.equals`).
- **Wave 4 long/narrowing/control ops, `String.substring`, `StringBuilder` & capability classloading:**
  - Long arithmetic/shifts (`lmul`, `ldiv`, `lrem`, `lneg`, `lshl`, `lshr`, `lushr`): UB-free unsigned wrapping arithmetic, `ArithmeticException` on `ldiv`/`lrem` by `0L`, JVMS wrapping for `INT64_MIN / -1` (`INT64_MIN`) and `INT64_MIN % -1` (`0`), JVMS 6-bit shift masking (`& 0x3F`), and UB-free sign-extending `lshr`.
  - Narrowing conversions & reference comparisons (`i2b`, `i2c`, `i2s`, `if_acmpeq`, `if_acmpne`): exact JVMS signed byte/short and unsigned 16-bit char truncation/extension, and reference-identity branching with `JVM_VAL_REF` verification.
  - `wide` prefix (`0xC4`): supports 16-bit local indices for `iload`/`aload`/`istore`/`astore` and 16-bit index + signed 16-bit increment for `iinc`, strictly bounds-checked against both `fr->max_locals` and `JVM_MAX_LOCALS`; unsupported sub-opcodes fail with `JVM_ERR_UNSUPPORTED_OP`.
  - `java/lang/String.substring(II)Ljava/lang/String;`: modified UTF-8 code-unit slicing with strict bounds checking (`StringIndexOutOfBoundsException`) and GC-root-safe allocation (receiver stays on `fr->stack` across allocation).
  - `java/lang/StringBuilder` (`<init>()V`, `append(Ljava/lang/String;)`, `append(I)`, `toString()Ljava/lang/String;`, `length()I`): lazy buffer allocation (`JVM_SB_INIT_CAP = 64`), doubling growth capped strictly at `JVM_MAX_STRINGBUILDER_CAP = 4096` (throwing `java/lang/OutOfMemoryError` on overflow), Java-standard `"null"` append for null `String` arguments, freestanding decimal formatting handling `INT32_MIN`, and GC-root-safe growth/conversion.
  - Capability-scoped classloading (`jvm_load_class_from_cap`): accepts explicit `pkg_cap`, 128-bit content hash `(hash_hi, hash_lo)`, and `jvm_pkg_read_fn` callback (falling back to `vm->caps.pkg_read_class`). Enforces `allow_pkg`, non-zero matching `pkg_cap`, ambient class name denial (`SecurityException` / `JVM_ERR_ACCESS_DENIED`), copies `.class` bytes and `jvm_class_t` metadata into `vm->arena` (preventing dangling callback/stack pointers), and rolls back `vm->arena.used` on any rejection or parse error.
- **Wave 5 linker headroom, stack/array ops & `String`/`StringBuilder` parity:**
  - Dedicated `user/jvm/jvm.ld` widens RX from 64 KiB (`pal.ld`) to a 192 KiB window (`0x8000010000..0x8000040000`) with a link-time `ASSERT`, and moves RW (`.data*`, `.ldata*`, `.bss*`, `.lbss*`, `COMMON`) to `0x8000040000` (`0x12b4f` B RX used, ~117 KiB headroom; zero `RWX`, zero undefined symbols).
  - Stack ops: `dup_x1` (`0x5A`, strictly category-1 operands), `dup_x2` (`0x5B`, JVMS form 1 for 3x cat-1 and form 2 for cat-2 `long` + cat-1), strict `pop2` (`0x58`, rejects `JVM_VAL_TOP`/`JVM_VAL_EMPTY` and mismatched `long`+cat-1 pairs), and strict `lcmp` (`0x94`, validates both operands are `JVM_VAL_LONG`).
  - `multianewarray` (`0xC5`): enforces array descriptor syntax (`[...`), `cnl < JVM_MAX_NAME_LEN`, `1 <= dims <= desc_dims <= JVM_MAX_STACK_DEPTH`, ambient type denial on wrapped descriptors (e.g. `[[Ljava/io/File;`, `[[[Ljava/net/Socket;`), loaded/built-in component validation, unsupported primitive leaf checks (`J`/`C`/`S`/`F`/`D` -> `JVM_ERR_UNSUPPORTED_OP`), JVMS `NegativeArraySizeException` if any dimension `< 0` (even when an outer dimension is `0`), partial multi-dim allocation, and GC-root-safe nested allocation (outer array is immediately pushed onto `fr->stack` and every child is linked into its rooted parent before the next allocation).
  - Built-in `java/lang/String` natives: `indexOf(I)I`, `indexOf(Ljava/lang/String;)I` (modified UTF-8 code-unit boundary aware, NPE on null arg, `0` for empty substring), `startsWith(Ljava/lang/String;)Z` and `endsWith(Ljava/lang/String;)Z` (NPE on null arg, `true` for empty arg), and static `valueOf(I)Ljava/lang/String;` / `valueOf(J)Ljava/lang/String;` (UB-free unsigned decimal formatting handling `INT32_MIN` and `INT64_MIN`). Note: `java/lang/System` remains strictly denied with `SecurityException` (so `System.arraycopy` is not exposed).
  - Built-in `java/lang/StringBuilder` additions: `append(J)Ljava/lang/StringBuilder;` (UB-free `fmt_i64_dec`) and `append(C)Ljava/lang/StringBuilder;` (full Modified UTF-8 encoding including `\u0000` -> `0xC0 0x80`, 1/2/3-byte sequences), both bounded by `JVM_MAX_STRINGBUILDER_CAP` (`4096`).
- **Safety checks:** null dereference (`NullPointerException`), divide-by-zero (`ArithmeticException`), JVMS wrapping semantics for `INT32_MIN / -1`, `INT32_MIN % -1`, `INT64_MIN / -1`, and `INT64_MIN % -1`, array/string bounds (`ArrayIndexOutOfBoundsException`, `StringIndexOutOfBoundsException`), negative array size (`NegativeArraySizeException`), incompatible store (`ArrayStoreException`), failed cast (`ClassCastException`), interface contract violations (`IncompatibleClassChangeError`, `AbstractMethodError`), capability denials (`SecurityException` / `JVM_ERR_ACCESS_DENIED`), bytecode/branch/`wide` local bounds checks, stack/frame depth limits, and a configurable instruction step budget (`JVM_DEFAULT_MAX_STEPS = 1_000_000`).
- **Exception unwinding:** preserves each frame's `fault_pc` across calls and scans `exc_table` from top frame downward, matching `catch_type == 0` and delegating type checks to the unified `obj_is_assignable_to` hierarchy walker (covering `AbstractMethodError <: IncompatibleClassChangeError <: LinkageError <: Error <: Throwable` and `StringIndexOutOfBoundsException <: IndexOutOfBoundsException <: RuntimeException <: Exception <: Throwable`). Uncaught exceptions terminate cleanly with `JVM_ERR_UNCAUGHT_EX` and `vm->last_exception`.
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

## Path to Wave 5+ (UmSandbox Oracle, Packages/1 Live Wiring, Native Image & W^X JIT)

- **Wave 2 (complete — core opcodes & GC reclamation):** added `anewarray`/`aastore`/`aaload`, `checkcast`/`instanceof`, `tableswitch`/`lookupswitch` (strict 4-byte zero padding, overflow-safe bounds, target validation), `swap`/`dup2`, unified single-inheritance + covariant array subtyping, bounded coalescing free-list arena payload reclamation with bump-tail rollback, and expanded host + guest tests.
- **Wave 3 (complete — interfaces, core opcodes & `String` helpers):** tightened `interfaces[]` and `InterfaceMethodref` (tag `11`) parser validation, added `invokeinterface` dispatch (class + interface hierarchy, default methods, `NullPointerException`, `IncompatibleClassChangeError`, `AbstractMethodError`), extended `checkcast`/`instanceof`/covariant arrays to interfaces, added `i2l`, `l2i`, bitwise ops & shifts (`iand`, `ior`, `ixor`, `ishl`, `ishr`, `iushr`, `land`, `lor`, `lxor`), `ldc` class literals (`JVM_OBJ_CLASS`, `Class.getName`/`equals`), and basic `java/lang/String` native helpers (`length()I`, `charAt(I)C`, `equals(Ljava/lang/Object;)Z`).
- **Wave 4 (complete — long/narrowing/`wide` ops, `String.substring`/`StringBuilder` & capability classloading):** added `lmul`/`ldiv`/`lrem`/`lneg`/`lshl`/`lshr`/`lushr`, `i2b`/`i2c`/`i2s`, `if_acmpeq`/`if_acmpne`, `wide` prefix (`iload`/`aload`/`istore`/`astore`/`iinc` strictly bounds-checked against `max_locals`), `String.substring(II)`, bounded `StringBuilder` (`<init>`, `append(String)`, `append(I)`, `toString`, `length`), and `jvm_load_class_from_cap` (explicit `pkg_cap` + 128-bit content hash callback, zero ambient paths). Switched `build_rbt.sh` to `-Os -fno-jump-tables --gc-sections` so `jvm_guest.elf` fits within `pal.ld`'s fixed 64 KiB RX segment (`0xfdcf` / `0x10000` bytes).
- **Wave 5 (complete — dedicated `jvm.ld`, stack/array ops & stdlib parity):** added `user/jvm/jvm.ld` (192 KiB RX window `0x8000010000..0x8000040000` with guard `ASSERT`, RW at `0x8000040000`), `dup_x1`, `dup_x2` (form 1 & form 2), strict `pop2`/`lcmp` checks, GC-root-safe `multianewarray`, `String.indexOf(I/String)`, `String.startsWith`/`endsWith`, `String.valueOf(I/J)`, and `StringBuilder.append(J/C)` while keeping `java/lang/System` strictly denied.
- **Wave 6 — UmSandbox live oracle & Packages/1 wiring:** wire `jvm_guest.elf` (with `jvm.ld` RX/RW layout) into a host `UmSandbox` / QEMU test harness executing live `RBT_SYS_PKG_OPEN_ASSET`/`READ_ASSET`/`CLOSE_ASSET` syscalls against `jvm_load_class_from_cap`, and consider a capability-free array copy helper (outside `java/lang/System`, e.g. `java/util/Arrays.copyOf`) plus `short`/`char`/`long` primitive arrays if needed by target bytecode workloads.
- **Wave 7 — GraalVM Native Image:** AOT-compile Java applications to freestanding ring-3 ELF64 binaries linking against the `rbt-os` capability PAL (`rbt_pal.h` + capability-backed `VfsScope`/`netsvc`/`Packages/1` substitutions, removing ambient JDK providers at build time).
- **Wave 8 — Dual-mapped W^X JIT:** add a tiered baseline/C1 JIT targeting `UmSandbox` dual-mapped code regions (`allocDualRegion` + `writeDualCode` + `sealRegionRx`) so JIT-emitted machine code is never mapped `RWX`.
