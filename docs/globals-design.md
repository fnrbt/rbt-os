# Per-proc globals, `[<Shared>]` and `[<Message(kind)>]`: fsc design

Status: approved; implemented in stages behind `FSC_PERPROC_GLOBALS=1` (Track K).
Owner: K (compiler). Runtime/OS side (spawn, reap, PID 0, APs): M.

## Problem

Module-level `let mutable` values are heap boxes that every proc shares, and
they live in whatever heap ran the initializer. A proc that stores one of its
own GC objects into a global leaves the global dangling after that proc's next
collection, because the global is not a root of that proc's heap. J, J3, P and
M have each hit this.

## Rules (the target model)

1. **Every module-level value is per-proc.** Each proc has its own globals
   block, so a proc's own objects stored in its own globals are GC roots of its
   own heap.
2. **Cross-proc data goes only through messages on rings, plus refcounted buf
   handles.** This is the architecture rule. No pointer into one proc's heap
   ever appears in another proc's memory.
3. **`[<Shared>]`** marks a global that really is one machine-wide value: one
   static, rip-relative slot shared by all procs.
   - Allowed only on scalars: int types, bool, char, enums, nativeint.
   - Reference types are a compile error.
   - Typical uses: lock words, counters, physical addresses, feature flags.
4. **Immutable module values** (`let x = ...` with no `mutable`) also become
   per-proc.
   - Scalars and literals are copied into the block.
   - Reference values are rebuilt in each proc by re-running their (pure)
     initializer.
   - If an initializer is not pure (it calls a function, allocates through a
     side effect, or reads mutable state), it is a compile error under
     FSC_PERPROC_GLOBALS. The fix is to make it a function or `[<Shared>]`.

## Per-proc globals block

- **Location.** The block pointer is at ctx offset **1024** (`CtxOff.Globals`).
  Globals are stored inline in the block (no boxes), and code addresses them as
  `[ctx+1024] + off`.
- **Layout.** fsc emits `$rt_globalsSize` and `$rt_globalsPtrMap`, a bitmap of
  which 8-byte slots hold GC pointers.
- **GC.** cheneyCollect scans the block's pointer slots as roots of the current
  ctx's heap.
- **Spawn** (M's hooks):
  - `$rt_globalsSeed(childCtx, block)` runs in the **parent**, right after
    procMakeCtx. It copies scalar globals from the spawner and zeroes the
    pointer slots. The block comes from pageAlloc (outside any GC heap) and is
    freed in procReapSlot.
  - `$rt_globalsInitRefs()` runs in the **child**'s wrapper before `f ()`. It
    re-runs the pure initializers of the reference globals in the child's own
    heap.
- **PID 0** uses the image's static block. **APs** share the kernel block.
- **x86 / Win32** (`--emit-win32`) keeps the old lowering (single process, no
  R14 ctx in the same form), so the test_*.fsx and Win32 tests are unaffected.

## Other attributes and intrinsics

- **`[<Unsafe>]`.** `objAddr` (turning a heap object into a raw address) is
  allowed only inside `[<Unsafe>]` functions. Raw addresses of GC objects must
  not escape into globals or messages.
- **`[<NoRef>]` on a parameter.** The callee promises not to retain the argument
  in a global, a closure or a message; this is checked.
- **`codeAddr f` / `callCode addr args`.** These replace calling another proc's
  closures. They are allowed only within one proc, e.g. for dispatch tables.
- **`typeIdOf<'T> ()`** (from K4). It returns the typeId carried in the header of
  every object of record type 'T. The id is stable within one image, not across
  builds.
- **Debug check `FSC_XHEAP=1`** (from K4).
  - Every assignment of a reference value to a module-level mutable is checked.
    If the current ctx can collect (ctx[160] GcActive == 0) and the value lies
    in its from- or to-space, the program's `xheapCheck (addr: int) (name:
    string)` is called. If the program defines none, the store traps with UD2.
  - PID 0 sets GcActive = 1 permanently, so it is exempt.

## Message structs: `[<Message(kind)>]`

A message type is a `[<Struct>]` record with `[<Message(kind)>]`. It is laid out
in ring or buf memory exactly like other struct records (`structAt` access, no
heap allocation).

```fsharp
[<Struct; Message(0x0301)>]
type GtExec = {
    mutable Ctx: int
    mutable BatchBuf: int64      // buf handle (refcounted), never a pointer
    mutable BatchLen: int
    [<Bits 4>] mutable Engine: int
    [<Bits 1>] mutable Fence: int
}
```

**Header.** Every message starts with an 8-byte header, which fsc writes:

| bits  | field                                           |
|-------|-------------------------------------------------|
| 0-15  | kind (from the attribute)                       |
| 16-31 | total size in bytes (header + fields)           |
| 32-63 | layout hash (below)                             |

Fields start at offset 8.

**Allowed field types.** Fields may only be values that mean the same thing in
every proc:

- `byte`, `sbyte`, `int16`, `uint16`, `int`, `uint32`, `int64`, `uint64` and
  `nativeint`, including abbreviations of these (`type Foo = int64` is fine);
- `bool` (1 byte) and `char` (2 bytes);
- enums with an integral base type;
- `[<Bits N>]` bitfields (1..32 bits) on int fields, packed as for struct
  records;
- other `[<Struct>]` records whose fields follow these same rules (nested
  inline);
- buf handles, as `int64` (or a struct wrapping one). The receiver takes its
  own reference through the buf API.

Not allowed, and a compile error: string, arrays, lists, options, records,
unions, classes, closures, tuples and `obj`. These are heap references and
would dangle in another proc.

**Layout.** This is the same algorithm as struct records:

- fields are sequential with natural alignment (field width);
- adjacent bitfields share a 32-bit container;
- the total size is rounded up to 8;
- size must be ≤ 65535.

**Layout hash.** FNV-1a 32 over a canonical string:

```
"<kind>|" + for each field in order:
    "<name>:<type>:<offset>:<width>:<bitOffset>:<bitWidth>;"
```

- `<type>` is the field's type after abbreviation stripping, as its full .NET
  name (e.g. `System.Int64`), or the enum's or nested struct's full name.
- Nested structs contribute their own fields with offsets relative to the
  message.
- Any change to the kind, a field name, a type, an order, a width, an offset or
  a bitfield position changes the hash.

**Trailing arrays.** `[<Message(kind, Tail = typeof<Elem>)>]` declares a
variable-length tail of `Elem` structs.

- `Elem` is a plain `[<Struct>]` with message-safe fields.
- The tail starts at the fixed part's size rounded up to 8.
- The header size field covers header + fixed fields + n × sizeof<Elem>.
- The hash also covers Elem's layout.
- `msgAs` checks size >= fixed and (size - fixed) % sizeof<Elem> = 0.
- Access is through `msgTailCount m` and `msgTail<Elem> m i`.
- Messages larger than 65535 bytes carry their payload in a buf instead.

**Kinds.** Each message type has exactly one kind, and a kind must be unique
within an image; a duplicate is a compile error that names both types. To use
one layout for two operations, either define two types or add an `Op` field. Assign kind ranges per subsystem: high byte =
subsystem (agree new ranges with K), low byte = message.

**API (intrinsics):**

- `msgInit<'T> (addr: int) : 'T`: writes the header (kind, size, hash) at
  `addr` and returns the struct view.
- `msgSend<'T> (ring) (m: 'T)`: enqueues `size` bytes.
- `msgPeekKind (addr: int) : int`.
- `msgAs<'T> (addr: int) : 'T`: checks kind **and** hash and panics on a
  mismatch (a stale sender or a layout skew between builds). It returns the
  struct view.
- `msgSize<'T> ()`, `msgKind<'T> ()` and `msgHash<'T> ()` are compile-time
  constants.

## Message kind registry

High byte = subsystem. To claim a range, add a row here in your set and tell K.
A kind is never reused once it has shipped.

| range         | owner | subsystem                                        |
|---------------|-------|--------------------------------------------------|
| 0x0000-0x00FF | K     | reserved (runtime/test)                          |
| 0x0300-0x03FF | J3    | GT (GPU) service: 0x0301-0x0306 requests, 0x0380 reply |
| 0x0400-0x04FF | J     | compositor (lib/protocols/comp_proto.fs): 0x0401.., 0x0410.., 0x0440.. |
| 0x0D00-0x0DFF | E     | encoder service 0x0D01.. req, 0x0D40.. events, 0x0D80 reply; recorder control 0x0D20.., events 0x0D60.. |
| 0x0E00-0x0EFF | WF    | Wi-Fi: 0x0E01.. driver hw-ops, 0x0E40.. driver events, 0x0E80.. wlan<->supplicant, 0x0EC0.. user API |
| 0x0F00-0x0FFF | V     | storage: firmware service (services/storage/fwsvc.fs) 0x0F01 FwReq, 0x0F80 FwResp; 0x0F10.. reserved for the bdev REQ protocol |

## Staged rollout

All stages are behind `FSC_PERPROC_GLOBALS=1` until the flip.

| stage | content | status |
|-------|---------|--------|
| 0 | FSC_XHEAP debug check, typeIdOf, torture GcActive guard | K4 / K3 |
| 1 | `[<Shared>]` attribute, its type check, XHEAP coverage | next |
| 2 | per-proc block at ctx+1024, `$rt_globalsSize`/`PtrMap`/`Seed`/`InitRefs`, cheneyCollect root scan; Win32 keeps the old lowering | next (the real fix) |
| 3 | `[<Unsafe>]` objAddr restriction, `[<NoRef>]`, codeAddr/callCode | after 2 |
| 4 | `[<Message(kind)>]`, header and hash, msg* intrinsics, kind uniqueness | after 2; can be used before the flip |
| 5 | lint: writes into immutable module arrays | last |

**Flip to default-on.** This is a coordinated wave: M's OS migration set and
K's flip go together with `--after`. It is announced to all tracks one wave
ahead. Until then, OS code should already follow rules 1-4: no own-heap objects
in globals, `[<Shared>]` only on scalars, and cross-proc data only by messages
and bufs. FSC_XHEAP=1 finds violations now.
