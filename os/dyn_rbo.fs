module DynRbo

// ============================================================================
// Runtime dynamic RBTAOTM1 (.rbo) loader for live moving-GC heaps.
//
// Supports Pure-PIC v4 `.rbo` modules (zero `.text` relocations, immutable
// shared `.text`/`.rodata` via `CodeImage`, per-instance private data-side
// `.got` sealed `R--` / RELRO before execution) as well as legacy v1..v3
// relocatable `.rbo` modules.
//
// Unlike ManagedLink (which freezes all guests + function table together at
// load time), DynRbo keeps:
//   - a live per-heap RW function table (`maxDynFuncs` slots),
//   - a reserved demand-paged permanent literal arena [PermStart, PermEnd),
//   - a live exported symbol table (flat arrays; zero Dictionary dependency),
//   - independent W^X code/rodata + RELRO `.got` instances per loaded module.
// ============================================================================

open Rbo
open ManagedLink

let maxDynFuncs = 4096
let maxDynSymbols = 2048
let maxDynModules = 32
let maxGotSlots = 4096
let defaultPermReserve = 262144
let maxModuleBytes = 8 * 1024 * 1024

let dynFuncBaseSym = "__rbt_dyn_func_base"
let dynLitBaseSym = "__rbt_dyn_lit_base"
let heapLiteralsSym = "__rbt_heap_literals"
let heapLiteralsSizeSym = "__rbt_heap_literals_size"

#if RBO_HOST
open System
open System.Runtime.InteropServices

[<DllImport("libc", SetLastError = true)>]
extern nativeint mmap(nativeint addr, unativeint length, int prot, int flags, int fd, int64 offset)
[<DllImport("libc", SetLastError = true)>]
extern int mprotect(nativeint addr, unativeint length, int prot)
[<DllImport("libc", SetLastError = true)>]
extern int munmap(nativeint addr, unativeint length)
[<DllImport("libc", SetLastError = true)>]
extern int memfd_create(string name, uint32 flags)
[<DllImport("libc", SetLastError = true)>]
extern int fcntl(int fd, int cmd, int arg)
[<DllImport("libc", SetLastError = true)>]
extern nativeint write(int fd, byte[] buf, unativeint count)
[<DllImport("libc", SetLastError = true)>]
extern int close(int fd)

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private HostMainDelegate = delegate of int64 -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private HostClosureDelegate = delegate of int64 * int64 * int64 -> int64

type CodeGrant = { Ptr: nativeint; Len: int; IsPrivateMap: bool }
let private noGrant = { Ptr = 0n; Len = 0; IsPrivateMap = false }

// Legacy v1..v3 host arena (only used by legacy rel32 non-PIC modules and
// Dinah root-getter trampolines; Pure-PIC v4 modules map independently at
// arbitrary 64-bit addresses with zero arena limit).
let private hostArenaSize = 32 * 1024 * 1024
let mutable private hostArenaBase = 0n
let mutable private hostArenaUsed = 0
let private hostArenaEnsure () =
    if hostArenaBase = 0n then
        let p = mmap(0n, unativeint hostArenaSize, 0, 0x22, -1, 0L) // PROT_NONE
        if p <> -1n then hostArenaBase <- p
let private allocCode (size: int) : (CodeGrant * int64) option =
    hostArenaEnsure ()
    let aligned = align (max 4096 size) 4096
    if hostArenaBase = 0n || hostArenaUsed + aligned > hostArenaSize then None
    else
        let p = hostArenaBase + nativeint hostArenaUsed
        if mprotect(p, unativeint aligned, 3) <> 0 then None // PROT_READ|PROT_WRITE
        else
            hostArenaUsed <- hostArenaUsed + aligned
            Some ({ Ptr = p; Len = aligned; IsPrivateMap = false }, int64 p)
let private sealCode (g: CodeGrant) (textEnd: int) : CodeGrant option =
    let rxEnd = align (max 1 textEnd) 4096
    let r1 = mprotect(g.Ptr, unativeint rxEnd, 5) // PROT_READ|PROT_EXEC
    let r2 = if rxEnd < g.Len then mprotect(g.Ptr + nativeint rxEnd, unativeint (g.Len - rxEnd), 1) else 0 // PROT_READ
    if r1 = 0 && r2 = 0 then Some g
    else
        if g.IsPrivateMap then munmap(g.Ptr, unativeint g.Len) |> ignore
        else mprotect(g.Ptr, unativeint g.Len, 0) |> ignore
        None
let private freeCode (g: CodeGrant) =
    if g.Ptr <> 0n && g.Len > 0 then
        if g.IsPrivateMap then munmap(g.Ptr, unativeint g.Len) |> ignore
        else mprotect(g.Ptr, unativeint g.Len, 0) |> ignore
let private allocRw (size: int) : int64 =
    let aligned = align (max 4096 size) 4096
    let p = mmap(0n, unativeint aligned, 3, 0x22, -1, 0L)
    if p = -1n then 0L else int64 p
let private freeRw (addr: int64) (size: int) =
    if addr <> 0L then
        let aligned = align (max 4096 size) 4096
        munmap(nativeint addr, unativeint aligned) |> ignore
let private rd16 (a: int64) = int (uint16 (Marshal.ReadInt16(nativeint a)))
let private wr16 (a: int64) (v: int) = Marshal.WriteInt16(nativeint a, int16 v)
let private rd64 (a: int64) = Marshal.ReadInt64(nativeint a)
let private rd8 (a: int64) = int (Marshal.ReadByte(nativeint a))

// Sealed immutable code/rodata backing store (memfd_create + F_ADD_SEALS).
// `.text` and `.rodata` are written ONCE to the memfd and sealed read-only;
// every instance maps `.text` strictly `PROT_READ|PROT_EXEC` and `.rodata`
// strictly `PROT_READ` via `MAP_SHARED|MAP_FIXED` — NEVER mapped writable!
type CodeImage =
    { Fd: int
      TextLen: int
      RoOff: int
      RoLen: int
      GotOff: int
      GotCount: int
      GotPos: int
      GcStart: int
      Object: Rbo.Object
      mutable Refs: int
      mutable Closed: bool }

let private writeAllFd (fd: int) (buf: byte[]) : bool =
    let mutable off = 0
    let mutable ok = true
    while ok && off < buf.Length do
        let slice = if off = 0 then buf else Array.sub buf off (buf.Length - off)
        let n = write(fd, slice, unativeint slice.Length)
        if n <= 0n then ok <- false
        else off <- off + int n
    ok

let private createSealedTextRo (m: Rbo.Object) (gotCount: int) (gotPos: int) (gc: int) : CodeImage option =
    let code = m.Parts.[0]
    let ro = m.Parts.[1]
    let imgBytes = Array.zeroCreate<byte> m.GotOffset
    Array.blit m.Bytes code.Start imgBytes 0 code.Length
    if ro.Length > 0 then
        Array.blit m.Bytes ro.Start imgBytes m.RoOffset ro.Length
    // MFD_CLOEXEC (1) | MFD_ALLOW_SEALING (2) = 3
    let fd = memfd_create("rbo_code_img", 3u)
    if fd < 0 then None
    elif not (writeAllFd fd imgBytes) then
        close(fd) |> ignore
        None
    else
        // F_ADD_SEALS (1033): F_SEAL_SEAL (1) | F_SEAL_SHRINK (2) | F_SEAL_GROW (4) | F_SEAL_WRITE (8) = 0x0F
        if fcntl(fd, 1033, 0x0F) <> 0 then
            close(fd) |> ignore
            None
        else
            Some
                { Fd = fd
                  TextLen = code.Length
                  RoOff = m.RoOffset
                  RoLen = ro.Length
                  GotOff = m.GotOffset
                  GotCount = gotCount
                  GotPos = gotPos
                  GcStart = gc
                  Object = m
                  Refs = 1
                  Closed = false }

let private retainCodeImage (img: CodeImage) =
    if not img.Closed then
        System.Threading.Interlocked.Increment(&img.Refs) |> ignore

let releaseCodeImage (img: CodeImage) =
    if not img.Closed then
        let rem = System.Threading.Interlocked.Decrement(&img.Refs)
        if rem <= 0 then
            img.Closed <- true
            if img.Fd >= 0 then close(img.Fd) |> ignore

let private mapPicInstance (img: CodeImage) (hintVa: int64) : (CodeGrant * int64 * int64 * int) option =
    if img.Closed || img.Fd < 0 then None
    else
        let gotBytes = if img.GotCount > 0 then align (img.GotCount * 8) 4096 else 0
        let totalLen = img.GotOff + gotBytes
        // Reserve contiguous virtual address window [p, p + totalLen) with PROT_NONE.
        let p = mmap(nativeint hintVa, unativeint totalLen, 0, 0x22, -1, 0L)
        if p = -1n then None
        else
            // Map .text strictly R-X from birth (MAP_SHARED|MAP_FIXED over sealed memfd; never writable).
            let pText = mmap(p, unativeint img.RoOff, 5, 0x11, img.Fd, 0L)
            if pText <> p then
                munmap(p, unativeint totalLen) |> ignore
                None
            else
                let roSize = img.GotOff - img.RoOff
                let roOk =
                    if roSize <= 0 then true
                    else
                        // Map .rodata strictly R-- from birth (MAP_SHARED|MAP_FIXED over sealed memfd).
                        let pRo = mmap(p + nativeint img.RoOff, unativeint roSize, 1, 0x11, img.Fd, int64 img.RoOff)
                        pRo = p + nativeint img.RoOff
                if not roOk then
                    munmap(p, unativeint totalLen) |> ignore
                    None
                else
                    let gotOk =
                        if gotBytes <= 0 then true
                        else
                            // Map per-instance private .got page(s) RW (filled then flipped to R-- RELRO).
                            let pGot = mmap(p + nativeint img.GotOff, unativeint gotBytes, 3, 0x32, -1, 0L)
                            pGot = p + nativeint img.GotOff
                    if not gotOk then
                        munmap(p, unativeint totalLen) |> ignore
                        None
                    else
                        let baseAddr = int64 p
                        let gotAddr = if gotBytes > 0 then baseAddr + int64 img.GotOff else 0L
                        Some ({ Ptr = p; Len = totalLen; IsPrivateMap = true }, baseAddr, gotAddr, gotBytes)

let private sealPicInstance (g: CodeGrant) (gotAddr: int64) (gotBytes: int) : CodeGrant option =
    if gotBytes <= 0 then Some g
    elif mprotect(nativeint gotAddr, unativeint gotBytes, 1) = 0 then Some g // PROT_READ (RELRO)
    else
        freeCode g
        None

let private hostCallMain (entry: int64) (ctx: int64) : bool =
    wr64 (ctx - 168L) 0L
    let d = Marshal.GetDelegateForFunctionPointer<HostMainDelegate>(nativeint entry)
    d.Invoke(ctx) |> ignore
    wr64 (ctx + 168L) 0L
    rd64 (ctx - 168L) = 0L
let private hostCallClosure (entry: int64) (record: int64) (arg1: int64) (arg2: int64) : int64 option =
    let d = Marshal.GetDelegateForFunctionPointer<HostClosureDelegate>(nativeint entry)
    let r = d.Invoke(record, arg1, arg2)
    let ctx = rd64 record
    if rd64 (ctx - 168L) <> 0L then None else Some r
let private hostGcCount (ctx: int64) = rd64 (ctx - 24L)
let private hostAllocHeapWindow (semispace: int) (permReserve: int) (cleaners: int) (roots: int) =
    let permAligned = (permReserve + 7) &&& ~~~7
    let total = 4096L + 8L + int64 permAligned + 2L * int64 semispace + int64 cleaners * 24L + int64 roots * 8L + 16L
    let aligned = align (int (total + 4095L)) 4096
    let p = mmap(0n, unativeint aligned, 3, 0x22, -1, 0L)
    if p = -1n then None
    else
        let baseAddr = int64 p
        let totalUse = int64 aligned - 16L
        let record = baseAddr + totalUse
        Some (baseAddr, totalUse, record, baseAddr + 4096L, baseAddr + 4096L + 8L, int64 permAligned, aligned)
let private hostFreeHeapWindow (baseAddr: int64) (aligned: int) =
    freeRw baseAddr aligned
let private hostInitWindow (baseAddr: int64) (totalUse: int64) (permCap: int64) (cleaners: int) (roots: int) : int64 =
    let hb = baseAddr + 4096L
    let ctx = hb - 1584L // RuntimeContextLayout.ContextSize
    let permStart = hb + 8L
    let permEnd = permStart + ((permCap + 7L) &&& ~~~7L)
    let tableBytes = int64 cleaners * 24L + int64 roots * 8L
    let tables = (baseAddr + totalUse - tableBytes) &&& ~~~7L
    let space = ((tables - permEnd) / 2L) &&& ~~~7L
    let spaceA = permEnd
    let spaceB = permEnd + space
    wr64 (ctx + 0L) spaceA                       // AllocPtr
    wr64 (ctx + 8L) (spaceA + space)             // AllocEnd
    wr64 (ctx + 48L) hb                          // HeapBase
    wr64 (ctx + 64L) spaceA                      // YoungFromBase
    wr64 (ctx + 72L) spaceB                      // YoungToBase
    wr64 (ctx + 80L) space                       // YoungSize
    wr64 (ctx + 384L) (spaceB + space - hb)      // YoungLimit
    wr64 (ctx - 8L) 0x3130424854425252L          // NativeHost.Magic ("RBTNHB01")
    wr64 (ctx - 40L) tables                      // CleanerBase
    wr64 (ctx - 56L) (int64 cleaners)            // CleanerCap
    wr64 (ctx - 64L) (tables + int64 cleaners * 16L) // FiredBase
    wr64 (ctx - 80L) (tables + int64 cleaners * 24L) // RootBase
    wr64 (ctx - 88L) (int64 roots)               // RootCount
    wr64 (ctx - 96L) permStart                   // PermStart
    wr64 (ctx - 104L) permEnd                    // PermEnd
    ctx
#else
open Units
open Base
open Ipc
open RtHeap

type CodeGrant =
    { Buf: int
      Frozen: FrozenBuf
      BaseAddr: int64
      TotalBytes: int
      IsPicSlot: bool
      GotBuf: int
      GotAddr: int64
      GotBytes: int }
let private noGrant =
    { Buf = 0; Frozen = noFrozenBuf; BaseAddr = 0L; TotalBytes = 0; IsPicSlot = false; GotBuf = 0; GotAddr = 0L; GotBytes = 0 }
let private allocCode (size: int) : (CodeGrant * int64) option =
    let aligned = align (max 4096 size) 4096
    let h = bufAllocPrivate (aligned * 1<bytes>)
    if h = 0 then None
    elif bufIsContig h <> 1 then
        bufRelease h
        None
    else
        let addr = int64 (bufAddrPtr h)
        if addr = 0L then
            bufRelease h
            None
        else
            Some ({ Buf = h; Frozen = noFrozenBuf; BaseAddr = addr; TotalBytes = aligned; IsPicSlot = false; GotBuf = 0; GotAddr = 0L; GotBytes = 0 }, addr)

/// Hardware PTE sealing for legacy v1..v3 code grants on freestanding rbt-os:
/// seals `[BaseAddr, BaseAddr + textEnd)` as `R-X` and `[BaseAddr + textEnd, BaseAddr + TotalBytes)`
/// as `R--` (NX) with cross-core TLB shootdown, in addition to `bufFreeze`.
let private sealCode (g: CodeGrant) (textEnd: int) : CodeGrant option =
    let tEnd = if textEnd > 0 && textEnd <= g.TotalBytes then align textEnd 4096 else g.TotalBytes
    let roLen = g.TotalBytes - tEnd
    let textOk = if tEnd > 0 then pageDynSealRange (kptrOf g.BaseAddr) tEnd true else true
    let roOk = if textOk && roLen > 0 then pageDynSealRange (kptrOf (g.BaseAddr + int64 tEnd)) roLen false else textOk
    if not roOk then
        pageRestoreIdentityRwRange (paddrOf g.BaseAddr) g.TotalBytes
        bufRelease g.Buf
        None
    else
        let f = bufFreeze g.Buf
        if f = noFrozenBuf then
            pageRestoreIdentityRwRange (paddrOf g.BaseAddr) g.TotalBytes
            bufRelease g.Buf
            None
        else
            Some { g with Buf = 0; Frozen = f }

let private freeCode (g: CodeGrant) =
    if g.IsPicSlot then
        // Unmap virtual Pure-PIC slot + shoot down remote TLBs BEFORE freeing private .got frames.
        if g.BaseAddr <> 0L && g.TotalBytes > 0 then
            pageDynUnmapSlot (kptrOf g.BaseAddr) g.TotalBytes
        if g.GotBuf <> 0 then bufRelease g.GotBuf
    else
        if g.BaseAddr <> 0L && g.TotalBytes > 0 then
            pageRestoreIdentityRwRange (paddrOf g.BaseAddr) g.TotalBytes
        if g.Frozen <> noFrozenBuf then bufFrozenRelease g.Frozen
        elif g.Buf <> 0 then bufRelease g.Buf
let private rd8 (a: int64) = rtDynRd8 a
let private rd16 (a: int64) = rtDynRd16 a
let private wr16 (a: int64) (v: int) = rtDynWr16 a v
let private rd64 (a: int64) = rtDynRd64 a

// Immutable hardware-sealed shared .text (R-X) + .rodata (R--) backing store on freestanding rbt-os.
type CodeImage =
    { FrozenTextRo: FrozenBuf
      TextRoAddr: int64
      TextLen: int
      RoOff: int
      RoLen: int
      GotOff: int
      GotCount: int
      GotPos: int
      GcStart: int
      Object: Rbo.Object
      mutable Refs: int
      mutable Closed: bool }

let private createSealedTextRo (m: Rbo.Object) (gotCount: int) (gotPos: int) (gc: int) : CodeImage option =
    let code = m.Parts.[0]
    let ro = m.Parts.[1]
    let h = bufAllocPrivate (m.GotOffset * 1<bytes>)
    if h = 0 || bufIsContig h <> 1 then
        if h <> 0 then bufRelease h
        None
    else
        let addr = int64 (bufAddrPtr h)
        if addr = 0L then
            bufRelease h
            None
        else
            copyTo m.Bytes code.Start code.Length addr
            if ro.Length > 0 then
                copyTo m.Bytes ro.Start ro.Length (addr + int64 m.RoOffset)
            // Seal backing physical pages at hardware PTE level: .text R-X, .rodata R-- (NX).
            let textOk = pageDynSealRange (kptrOf addr) m.RoOffset true
            let roSpan = m.GotOffset - m.RoOffset
            let roOk = if textOk && roSpan > 0 then pageDynSealRange (kptrOf (addr + int64 m.RoOffset)) roSpan false else textOk
            if not roOk then
                pageRestoreIdentityRwRange (paddrOf addr) m.GotOffset
                bufRelease h
                None
            else
                let frozen = bufFreeze h
                if frozen = noFrozenBuf then
                    pageRestoreIdentityRwRange (paddrOf addr) m.GotOffset
                    bufRelease h
                    None
                else
                    Some
                        { FrozenTextRo = frozen
                          TextRoAddr = addr
                          TextLen = code.Length
                          RoOff = m.RoOffset
                          RoLen = ro.Length
                          GotOff = m.GotOffset
                          GotCount = gotCount
                          GotPos = gotPos
                          GcStart = gc
                          Object = m
                          Refs = 1
                          Closed = false }

let private retainCodeImage (img: CodeImage) =
    if not img.Closed then img.Refs <- img.Refs + 1

let releaseCodeImage (img: CodeImage) =
    if not img.Closed then
        img.Refs <- img.Refs - 1
        if img.Refs <= 0 then
            img.Closed <- true
            if img.TextRoAddr <> 0L && img.GotOff > 0 then
                pageRestoreIdentityRwRange (paddrOf img.TextRoAddr) img.GotOff
            if img.FrozenTextRo <> noFrozenBuf then bufFrozenRelease img.FrozenTextRo

/// Map a Pure-PIC v4 instance sharing `img`'s immutable physical `.text` (R-X) and `.rodata` (R--)
/// frames into a fresh virtual slot in `pageDynCodeBase`, followed by a private `.got` page (RW-).
/// Zero `.text`/`.rodata` copying across DynHeaps.
let private mapPicInstance (img: CodeImage) (_hintVa: int64) : (CodeGrant * int64 * int64 * int) option =
    if img.Closed || img.FrozenTextRo = noFrozenBuf then None
    else
        let gotBytes = if img.GotCount > 0 then align (img.GotCount * 8) 4096 else 0
        let totalLen = img.GotOff + gotBytes
        let mutable gotBuf = 0
        let mutable gotPhys = 0L
        let gotAllocOk =
            if gotBytes <= 0 then true
            else
                let h = bufAllocPrivate (gotBytes * 1<bytes>)
                if h = 0 || bufIsContig h <> 1 then
                    if h <> 0 then bufRelease h
                    false
                else
                    let p = int64 (bufAddrPtr h)
                    if p = 0L then
                        bufRelease h
                        false
                    else
                        kZero (kptrOf p) (gotBytes * 1<bytes>)
                        gotBuf <- h
                        gotPhys <- p
                        true
        if not gotAllocOk then None
        else
            let vaPtr = pageDynMapPicInstance (paddrOf img.TextRoAddr) img.RoOff img.GotOff (paddrOf gotPhys) gotBytes
            if vaPtr = kptrNull then
                if gotBuf <> 0 then bufRelease gotBuf
                None
            else
                let baseAddr = int64 vaPtr
                let gotAddr = if gotBytes > 0 then baseAddr + int64 img.GotOff else 0L
                let grant =
                    { Buf = 0
                      Frozen = noFrozenBuf
                      BaseAddr = baseAddr
                      TotalBytes = totalLen
                      IsPicSlot = true
                      GotBuf = gotBuf
                      GotAddr = gotAddr
                      GotBytes = gotBytes }
                Some (grant, baseAddr, gotAddr, gotBytes)

/// Seal a Pure-PIC instance's private `.got` page(s) strictly `R--` (hardware RELRO + NX + TLB shootdown).
let private sealPicInstance (g: CodeGrant) (gotAddr: int64) (gotBytes: int) : CodeGrant option =
    if gotBytes <= 0 then Some g
    elif pageDynSealRange (kptrOf gotAddr) gotBytes false then Some g
    else
        freeCode g
        None
#endif

let private align64 (n: int64) (a: int64) =
    if a < 2L then n else (n + a - 1L) &&& -a

type DynModule =
    { Name: string
      Grant: CodeGrant
      TextBase: int64
      TextLen: int
      RodataBase: int64
      RodataLen: int
      GotBase: int64
      GotLen: int
      IsPurePic: bool
      EntryOff: int
      FuncBase: int
      FuncCount: int
      LitBase: int
      LitLen: int
      Object: Rbo.Object
      OwnedImage: CodeImage option }

type DynHeap =
    {
#if RBO_HOST
      BaseAddr: int64
      WindowBytes: int
      Record: int64
      Context: int64
      HeapBase: int64
      RootsBase: int64
      PermStart: int64
      PermCap: int64
#else
      Window: DynHeapWindow
      Context: int64
      HeapBase: int64
      PermStart: int64
      PermCap: int64
      FuncTableHandle: int
#endif
      FuncTableAddr: int64
      mutable PermUsed: int64
      mutable FuncUsed: int
      mutable ClosureEntryAddr: int64
      SymNames: string[]
      SymAddrs: int64[]
      mutable SymCount: int
      Modules: DynModule option[]
      mutable ModCount: int
      mutable Closed: bool }

let private findSymIndex (h: DynHeap) (name: string) : int =
    let mutable i = h.SymCount - 1
    let mutable found = -1
    while i >= 0 && found < 0 do
        if h.SymNames.[i] = name then found <- i
        i <- i - 1
    found

let findSymbol (h: DynHeap) (name: string) : int64 =
    let idx = findSymIndex h name
    if idx < 0 then 0L else h.SymAddrs.[idx]

/// Register a native/exported symbol. Refuses to overwrite an already-registered
/// symbol so a dynamically loaded module cannot hijack runtime stubs (`rt_closure_entry`, etc.).
let registerNativeSymbol (h: DynHeap) (name: string) (addr: int64) : bool =
    if h.Closed || name.Length = 0 || addr = 0L then false
    else
        let existing = findSymIndex h name
        if existing >= 0 then
            false
        elif h.SymCount >= h.SymNames.Length then false
        else
            let i = h.SymCount
            h.SymNames.[i] <- name
            h.SymAddrs.[i] <- addr
            h.SymCount <- i + 1
            true

let private lookupBytesSym (h: DynHeap) (src: byte[]) (p: int) : int64 =
    let n = wordAt src p
    let mutable i = h.SymCount - 1
    let mutable found = 0L
    while i >= 0 && found = 0L do
        let s = h.SymNames.[i]
        if s.Length = n then
            let mutable j = 0
            while j < n && int src.[p + 4 + j] = int s.[j] do j <- j + 1
            if j = n then found <- h.SymAddrs.[i]
        i <- i - 1
    found

/// Validate and create an immutable shared `CodeImage` from a Pure-PIC v4 `.rbo`.
/// Fails closed if the module is not v4 Pure-PIC, has non-zero `.text` relocations,
/// invalid `.rodata`/`.got` offsets, malformed GOT entries, or invalid GC metadata.
let createCodeImage (rboBytes: byte[]) : CodeImage option =
    if rboBytes.Length <= 0 || rboBytes.Length > maxModuleBytes then None
    else
        let maxData = maxDynFuncs * 8 + 8
        match parse rboBytes true maxData with
        | None -> None
        | Some m when not (isPurePic m) -> None
        | Some m ->
            let gc = gcStart m false
            if m.Parts.[0].Length <= 0 || gc < 0 then None
            else
                let r = relocations m
                let textRelocs = word r
                if r.Pos < 0 || textRelocs <> 0 then None
                else
                    let dataRelocs = word r
                    let expectSlots = if m.Parts.[2].Length >= 8 then m.Parts.[2].Length / 8 - 1 else 0
                    let mutable ok = r.Pos >= 0 && dataRelocs = expectSlots
                    let mutable di = 0
                    while ok && di < dataRelocs do
                        let sec = name r
                        let off = word r
                        let sym = name r
                        let add = addend r
                        if r.Pos < 0 || not (named m.Bytes sec ".data") || off < 0 || off % 8 <> 0 ||
                           off / 8 >= expectSlots || add <> 0L || lookup m m.Bytes sym = 0 then
                            ok <- false
                        di <- di + 1
                    if not ok then None
                    else
                        let gotPos = r.Pos
                        let gotCount = word r
                        if r.Pos < 0 || gotCount < 0 || gotCount > maxGotSlots then None
                        else
                            let mutable gi = 0
                            while ok && gi < gotCount do
                                let kind = octet r
                                let _sym = name r
                                let add = addend r
                                if r.Pos < 0 || kind > gotKindCallerSlot || (kind <> gotKindSymbolAddr && add <> 0L) then
                                    ok <- false
                                gi <- gi + 1
                            if not ok then None
                            else createSealedTextRo m gotCount gotPos gc

/// Populate a Pure-PIC module's private `.got` page(s) and per-heap closure
/// function-table slots (`DataRelocations`). Never writes to `.text` or `.rodata`.
let private populatePicGotAndData (h: DynHeap) (img: CodeImage) (textBase: int64) (gotAddr: int64) (funcBase: int) (expectSlots: int) (litOff: int) (extraGotValues: (string * int64) list) : bool =
    let m = img.Object
    let r = relocations m
    let textRelocs = word r
    if r.Pos < 0 || textRelocs <> 0 then false
    else
        let slots = word r
        if r.Pos < 0 || slots <> expectSlots then false
        else
            let seen = Array.zeroCreate<bool> (max 0 slots)
            let mutable ok = true
            let mutable j = 0
            while ok && j < slots do
                let sec = name r
                let off = word r
                let p = name r
                let delta = addend r
                if r.Pos < 0 || not (named m.Bytes sec ".data") || off < 0 || off % 8 <> 0 ||
                   off / 8 >= slots || delta <> 0L || seen.[off / 8] then
                    ok <- false
                else
                    let q = lookup m m.Bytes p
                    if q = 0 then ok <- false
                    else
                        let struct (k, offset, sz, _) = symbol m q
                        if k <> 0 || sz <= 0 then ok <- false
                        else
                            seen.[off / 8] <- true
                            wr64 (h.FuncTableAddr + int64 (funcBase + off / 8) * 8L) (textBase + int64 offset)
                j <- j + 1
            if not ok || r.Pos <> img.GotPos then false
            else
                let gotCount = word r
                if r.Pos < 0 || gotCount <> img.GotCount then false
                elif gotCount > 0 && gotAddr = 0L then false
                else
                    let extraUsed = Array.zeroCreate<bool> extraGotValues.Length
                    let mutable i = 0
                    while ok && i < gotCount do
                        let kind = octet r
                        let p = name r
                        let add = addend r
                        if r.Pos < 0 then ok <- false
                        elif kind = gotKindSymbolAddr then
                            let targetAddr =
                                if named m.Bytes p "__rbt_functable" then
                                    if add <> 0L then 0L else h.FuncTableAddr
                                elif add <> 0L then
                                    // Reject non-zero external addends (prevents arbitrary pointer arithmetic off imported symbols).
                                    0L
                                else
                                    lookupBytesSym h m.Bytes p
                            if targetAddr = 0L then
#if RBO_HOST
                                let sn =
                                    let n = wordAt m.Bytes p
                                    System.Text.Encoding.ASCII.GetString(m.Bytes, p + 4, n)
                                eprintfn "[dyn_rbo] unresolved GOT symbol: %s (slot=%d)" sn i
#endif
                                ok <- false
                            else
                                wr64 (gotAddr + int64 i * 8L) targetAddr
                        elif kind = gotKindDynFuncBase then
                            if add <> 0L then ok <- false
                            else wr64 (gotAddr + int64 i * 8L) (int64 funcBase <<< 3)
                        elif kind = gotKindDynLitBase then
                            if add <> 0L then ok <- false
                            else wr64 (gotAddr + int64 i * 8L) (8L + int64 litOff)
                        elif kind = gotKindCallerSlot then
                            if add <> 0L then ok <- false
                            else
                                let mutable found = false
                                let mutable foundVal = 0L
                                let mutable k = 0
                                for (symName, v) in extraGotValues do
                                    if not found && named m.Bytes p symName then
                                        found <- true
                                        foundVal <- v
                                        extraUsed.[k] <- true
                                    k <- k + 1
                                if not found then
#if RBO_HOST
                                    let sn =
                                        let n = wordAt m.Bytes p
                                        System.Text.Encoding.ASCII.GetString(m.Bytes, p + 4, n)
                                    eprintfn "[dyn_rbo] missing caller GOT slot: %s (slot=%d)" sn i
#endif
                                    ok <- false
                                else
                                    wr64 (gotAddr + int64 i * 8L) foundVal
                        else
                            ok <- false
                        i <- i + 1
                    if ok then
                        for k = 0 to extraUsed.Length - 1 do
                            if not extraUsed.[k] then ok <- false
                    ok

let private checkRelocs (h: DynHeap) (m: Rbo.Object) (textBase: int64) (roBase: int64) (mapBase: int64) (funcBase: int) (expectSlots: int) (requireSafepoints: bool) : bool =
    let r = relocations m
    let textLen = m.Parts.[0].Length
    let count = word r
    let mutable ok = r.Pos >= 0 && count >= 0 && count <= textLen
    let range : ManagedLink.Range = { Text = 0; Length = textLen; Rodata = 0; Map = 0 }
    let mutable i = 0
    while ok && i < count do
        let ins = word r
        let form = octet r
        let pos = word r
        let kind = octet r
        let p = name r
        let delta = addend r
        let width = if form = 0 then 1 elif form = 3 then 10 else 4
        if r.Pos < 0 || ins < 0 || ins > pos || pos > textLen - width || form > 3 ||
           (form < 2 && kind <> 0) || (form = 2 && kind <> 1) || (form = 3 && (kind <> 2 || ins <> pos)) then
#if RBO_HOST
            eprintfn "[dyn_rbo] reloc header check failed: i=%d pos=%d ins=%d form=%d kind=%d textLen=%d" i pos ins form kind textLen
#endif
            ok <- false
        else
            let targetAddr =
                if named m.Bytes p "__rbt_functable" then
                    if kind = 0 || delta <> 0L then 0L else h.FuncTableAddr
                else
                    let local = lookup m m.Bytes p
                    if local <> 0 then
                        let struct (k, off, sz, _) = symbol m local
                        if (k <> 0 && not (k = 1 && kind <> 0)) || sz <= 0 ||
                           delta < -(int64 off) || delta >= int64 (m.Parts.[k].Length - off) then 0L
                        else (if k = 0 then textBase else roBase) + int64 off + delta
                    else
                        // Reject non-zero external addends (prevents arbitrary pointer arithmetic off imported symbols).
                        if delta <> 0L then 0L
                        else lookupBytesSym h m.Bytes p
            if targetAddr = 0L then
#if RBO_HOST
                let sn =
                    let n = wordAt m.Bytes p
                    System.Text.Encoding.ASCII.GetString(m.Bytes, p + 4, n)
                eprintfn "[dyn_rbo] unresolved symbol: %s (kind=%d form=%d)" sn kind form
#endif
                ok <- false
            else
                if requireSafepoints && mapBase <> 0L && named m.Bytes p "gc_collect" then
                    let spOk = safepoint mapBase range (pos + width)
                    if not spOk then ok <- false
                if ok then
                    let siteAddr = textBase + int64 pos
                    let retAddr = siteAddr + int64 width
                    let disp = targetAddr - retAddr
                    if form = 3 then
                        wr64 (siteAddr + 2L) targetAddr
                    elif width = 4 then
                        if disp < -2147483648L || disp > 2147483647L then
#if RBO_HOST
                            eprintfn "[dyn_rbo] disp32 overflow: disp=0x%X site=0x%X target=0x%X" disp siteAddr targetAddr
#endif
                            ok <- false
                        else wr32 siteAddr (int disp)
                    else
                        if disp < -128L || disp > 127L then
#if RBO_HOST
                            eprintfn "[dyn_rbo] disp8 overflow: disp=%d site=0x%X target=0x%X" disp siteAddr targetAddr
#endif
                            ok <- false
                        else wr8 siteAddr (int disp &&& 255)
        i <- i + 1
    if not ok then false
    else
        let slots = word r
        if slots <> expectSlots then
#if RBO_HOST
            eprintfn "[dyn_rbo] slots mismatch: got=%d expect=%d" slots expectSlots
#endif
            false
        else
            let seen = Array.zeroCreate<bool> (max 0 slots)
            let mutable j = 0
            while ok && j < slots do
                let sec = name r
                let off = word r
                let p = name r
                let delta = addend r
                if r.Pos < 0 || not (named m.Bytes sec ".data") || off < 0 || off % 8 <> 0 ||
                   off / 8 >= slots || delta <> 0L || seen.[off / 8] then
                    ok <- false
                else
                    let q = lookup m m.Bytes p
                    if q = 0 then ok <- false
                    else
                        let struct (k, offset, sz, _) = symbol m q
                        if k <> 0 || sz <= 0 then ok <- false
                        else
                            seen.[off / 8] <- true
                            wr64 (h.FuncTableAddr + int64 (funcBase + off / 8) * 8L) (textBase + int64 offset)
                j <- j + 1
            ok && r.Pos >= 0

let private findObjSymOff (m: Rbo.Object) (symName: string) : (int * int * int) option =
    let p = find m symName
    if p = 0 then None
    else
        let struct (k, off, sz, _) = symbol m p
        Some (k, off, sz)

let private exportModuleSymbols (h: DynHeap) (m: Rbo.Object) (textBase: int64) (roBase: int64) (skipDynSlots: bool) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < m.Symbols.Length do
        let p = m.Symbols.[i]
        if p <> 0 then
            let struct (k, off, sz, exported) = symbol m p
            if exported && (k = 0 || k = 1) && sz > 0 then
                let sname = symbolName m p
                let skip =
                    sname = "<main>" ||
                    (skipDynSlots && (sname = dynFuncBaseSym || sname = dynLitBaseSym ||
                                      sname = heapLiteralsSym || sname = heapLiteralsSizeSym ||
                                      sname = "__rbt_dinah_meta" || sname = "__rbt_dinah_pic_base" ||
                                      sname = "__rbt_dinah_mod_ctx"))
                if not skip then
                    let addr = (if k = 0 then textBase else roBase) + int64 off
                    if not (registerNativeSymbol h sname addr) then ok <- false
        i <- i + 1
    ok

let rootsBaseAddr (h: DynHeap) : int64 =
#if RBO_HOST
    h.RootsBase
#else
    rtDynWindowRoots h.Window
#endif

let allocExecCode (size: int) : (CodeGrant * int64) option = allocCode size
let sealExecCode (g: CodeGrant) (textEnd: int) : CodeGrant option = sealCode g textEnd
let freeExecCode (g: CodeGrant) : unit = freeCode g

let getRoot (h: DynHeap) (slot: int) : int64 =
#if RBO_HOST
    rd64 (h.RootsBase + int64 slot * 8L)
#else
    rtDynWindowRoot h.Window slot
#endif

let setRoot (h: DynHeap) (slot: int) (v: int64) =
#if RBO_HOST
    wr64 (h.RootsBase + int64 slot * 8L) v
#else
    rtDynWindowSetRoot h.Window slot v
#endif

let gcCount (h: DynHeap) : int64 =
#if RBO_HOST
    hostGcCount h.Context
#else
    rtDynWindowGcCount h.Window
#endif

let heapBase (h: DynHeap) : int64 = h.HeapBase

let readBytes (addr: int64) (len: int) : byte[] =
    let out = Array.zeroCreate<byte> len
    for i = 0 to len - 1 do out.[i] <- byte (rd8 (addr + int64 i))
    out

let callMain (h: DynHeap) (entryAddr: int64) : bool =
    if h.Closed || entryAddr = 0L then false
    else
#if RBO_HOST
        hostCallMain entryAddr h.Context
#else
        rtDynCallMain h.Window entryAddr
#endif

let callClosure (h: DynHeap) (rootSlot: int) (arg1: int64) (arg2: int64) : int64 option =
    if h.Closed || h.ClosureEntryAddr = 0L then None
    else
#if RBO_HOST
        wr64 h.Record h.Context
        wr64 (h.Record + 8L) (int64 rootSlot)
        hostCallClosure h.ClosureEntryAddr h.Record arg1 arg2
#else
        rtDynCallClosure h.Window h.ClosureEntryAddr rootSlot arg1 arg2
#endif

let readRodataSymbol (modInfo: DynModule) (symName: string) : (int64 * int) option =
    match findObjSymOff modInfo.Object symName with
    | Some (1, off, sz) -> Some (modInfo.RodataBase + int64 off, sz)
    | _ -> None

let findTextSymbol (modInfo: DynModule) (symName: string) : int64 =
    match findObjSymOff modInfo.Object symName with
    | Some (0, off, sz) when sz > 0 -> modInfo.TextBase + int64 off
    | _ -> 0L

let private endsWithStr (s: string) (suffix: string) : bool =
    if s.Length < suffix.Length then false
    else
        let start = s.Length - suffix.Length
        let mutable ok = true
        let mutable i = 0
        while ok && i < suffix.Length do
            if s.[start + i] <> suffix.[i] then ok <- false
            i <- i + 1
        ok

let private stripMangledSuffix (s: string) : string =
    let mutable dollar = -1
    let mutable i = s.Length - 1
    while i > 0 && dollar < 0 do
        if s.[i] = '$' then dollar <- i
        i <- i - 1
    if dollar > 0 && dollar < s.Length - 1 then
        let mutable allDigits = true
        let mutable j = dollar + 1
        while allDigits && j < s.Length do
            let c = int s.[j]
            if c < 48 || c > 57 then allDigits <- false
            j <- j + 1
        if allDigits then s.Substring(0, dollar) else s
    else s

let findExportedTextSymbol (modInfo: DynModule) (bareName: string) : int64 =
    let exact = findTextSymbol modInfo bareName
    if exact <> 0L then exact
    else
        let m = modInfo.Object
        let dotSuffix = "." + bareName
        let underSuffix = "_" + bareName
        let mutable found = 0L
        let mutable i = 0
        while found = 0L && i < m.Symbols.Length do
            let p = m.Symbols.[i]
            if p <> 0 then
                let struct (k, off, sz, exported) = symbol m p
                if exported && k = 0 && sz > 0 then
                    let bare = stripMangledSuffix (symbolName m p)
                    if bare = bareName || endsWithStr bare dotSuffix || endsWithStr bare underSuffix then
                        found <- modInfo.TextBase + int64 off
            i <- i + 1
        found

let private openHeapPurePic (semispaceBytes: int) (permAligned: int) (sImg: CodeImage) (rImg: CodeImage) (hintVa: int64) : DynHeap option =
    let funcBytes = maxDynFuncs * 8
#if RBO_HOST
    let funcTable = allocRw funcBytes
    if funcTable = 0L then None
    else
        match mapPicInstance sImg hintVa with
        | None -> freeRw funcTable funcBytes; None
        | Some (sg, sBase, sGot, sGotBytes) ->
            let rHint = if hintVa <> 0L then align64 (sBase + int64 sg.Len) 4096L else 0L
            match mapPicInstance rImg rHint with
            | None -> freeCode sg; freeRw funcTable funcBytes; None
            | Some (rg, rBase, rGot, rGotBytes) ->
                match hostAllocHeapWindow semispaceBytes permAligned 64 16 with
                | None -> freeCode sg; freeCode rg; freeRw funcTable funcBytes; None
                | Some (winBase, totalUse, record, hb, permStart, permCap, winBytes) ->
                    let sRo = sBase + int64 sImg.RoOff
                    let rRo = rBase + int64 rImg.RoOff
                    let h =
                        { BaseAddr = winBase
                          WindowBytes = winBytes
                          Record = record
                          Context = hb - 1584L
                          HeapBase = hb
                          RootsBase = 0L
                          PermStart = permStart
                          PermCap = permCap
                          FuncTableAddr = funcTable
                          PermUsed = 0L
                          FuncUsed = 0
                          ClosureEntryAddr = 0L
                          SymNames = Array.create maxDynSymbols ""
                          SymAddrs = Array.zeroCreate<int64> maxDynSymbols
                          SymCount = 0
                          Modules = Array.create maxDynModules None
                          ModCount = 0
                          Closed = false }
                    registerNativeSymbol h heapLiteralsSym h.PermStart |> ignore
                    registerNativeSymbol h heapLiteralsSizeSym h.PermStart |> ignore
                    let okExp =
                        exportModuleSymbols h sImg.Object sBase sRo false &&
                        exportModuleSymbols h rImg.Object rBase rRo false
                    let okGot =
                        okExp &&
                        populatePicGotAndData h sImg sBase sGot 0 0 0 [] &&
                        populatePicGotAndData h rImg rBase rGot 0 0 0 []
                    if not okGot then
                        freeCode sg; freeCode rg; hostFreeHeapWindow winBase winBytes; freeRw funcTable funcBytes; None
                    else
                        match sealPicInstance sg sGot sGotBytes, sealPicInstance rg rGot rGotBytes with
                        | Some sgS, Some rgS ->
                            let entryAddr = findSymbol h "rt_closure_entry"
                            if entryAddr = 0L then
                                freeCode sgS; freeCode rgS; hostFreeHeapWindow winBase winBytes; freeRw funcTable funcBytes; None
                            else
                                retainCodeImage sImg
                                retainCodeImage rImg
                                let ctx = hostInitWindow winBase totalUse permCap 64 16
                                let h2 = { h with Context = ctx; RootsBase = rd64 (ctx - 80L); ClosureEntryAddr = entryAddr }
                                h2.Modules.[0] <- Some { Name = "stubs"; Grant = sgS; TextBase = sBase; TextLen = sImg.TextLen; RodataBase = sRo; RodataLen = sImg.RoLen; GotBase = sGot; GotLen = sGotBytes; IsPurePic = true; EntryOff = sImg.Object.Entry; FuncBase = 0; FuncCount = 0; LitBase = 0; LitLen = 0; Object = sImg.Object; OwnedImage = Some sImg }
                                h2.Modules.[1] <- Some { Name = "runtime"; Grant = rgS; TextBase = rBase; TextLen = rImg.TextLen; RodataBase = rRo; RodataLen = rImg.RoLen; GotBase = rGot; GotLen = rGotBytes; IsPurePic = true; EntryOff = rImg.Object.Entry; FuncBase = 0; FuncCount = 0; LitBase = 0; LitLen = 0; Object = rImg.Object; OwnedImage = Some rImg }
                                h2.ModCount <- 2
                                Some h2
                        | Some sgS, None ->
                            freeCode sgS; hostFreeHeapWindow winBase winBytes; freeRw funcTable funcBytes; None
                        | None, Some rgS ->
                            freeCode rgS; hostFreeHeapWindow winBase winBytes; freeRw funcTable funcBytes; None
                        | None, None ->
                            hostFreeHeapWindow winBase winBytes; freeRw funcTable funcBytes; None
#else
    let funcH = bufAllocPrivate (funcBytes * 1<bytes>)
    if funcH = 0 || bufIsContig funcH <> 1 then
        if funcH <> 0 then bufRelease funcH
        None
    else
        let funcTable = int64 (bufAddrPtr funcH)
        match mapPicInstance sImg hintVa, mapPicInstance rImg hintVa with
        | Some (sg, sBase, sGot, sGotBytes), Some (rg, rBase, rGot, rGotBytes) ->
            match rtDynWindowOpen semispaceBytes permAligned 64 16 with
            | None -> freeCode sg; freeCode rg; bufRelease funcH; None
            | Some win ->
                let sRo = sBase + int64 sImg.RoOff
                let rRo = rBase + int64 rImg.RoOff
                let h =
                    { Window = win
                      Context = rtDynWindowContext win
                      HeapBase = rtDynWindowHeapBase win
                      PermStart = rtDynWindowPermStart win
                      PermCap = rtDynWindowPermCap win
                      FuncTableHandle = funcH
                      FuncTableAddr = funcTable
                      PermUsed = 0L
                      FuncUsed = 0
                      ClosureEntryAddr = 0L
                      SymNames = Array.create maxDynSymbols ""
                      SymAddrs = Array.zeroCreate<int64> maxDynSymbols
                      SymCount = 0
                      Modules = Array.create maxDynModules None
                      ModCount = 0
                      Closed = false }
                registerNativeSymbol h heapLiteralsSym h.PermStart |> ignore
                registerNativeSymbol h heapLiteralsSizeSym h.PermStart |> ignore
                let okExp =
                    exportModuleSymbols h sImg.Object sBase sRo false &&
                    exportModuleSymbols h rImg.Object rBase rRo false
                let okGot =
                    okExp &&
                    populatePicGotAndData h sImg sBase sGot 0 0 0 [] &&
                    populatePicGotAndData h rImg rBase rGot 0 0 0 []
                if not okGot then
                    freeCode sg; freeCode rg; rtDynWindowClose win; bufRelease funcH; None
                else
                    match sealPicInstance sg sGot sGotBytes, sealPicInstance rg rGot rGotBytes with
                    | Some sgS, Some rgS ->
                        let entryAddr = findSymbol h "rt_closure_entry"
                        if entryAddr = 0L then
                            freeCode sgS; freeCode rgS; rtDynWindowClose win; bufRelease funcH; None
                        else
                            retainCodeImage sImg
                            retainCodeImage rImg
                            h.ClosureEntryAddr <- entryAddr
                            h.Modules.[0] <- Some { Name = "stubs"; Grant = sgS; TextBase = sBase; TextLen = sImg.TextLen; RodataBase = sRo; RodataLen = sImg.RoLen; GotBase = sGot; GotLen = sGotBytes; IsPurePic = true; EntryOff = sImg.Object.Entry; FuncBase = 0; FuncCount = 0; LitBase = 0; LitLen = 0; Object = sImg.Object; OwnedImage = Some sImg }
                            h.Modules.[1] <- Some { Name = "runtime"; Grant = rgS; TextBase = rBase; TextLen = rImg.TextLen; RodataBase = rRo; RodataLen = rImg.RoLen; GotBase = rGot; GotLen = rGotBytes; IsPurePic = true; EntryOff = rImg.Object.Entry; FuncBase = 0; FuncCount = 0; LitBase = 0; LitLen = 0; Object = rImg.Object; OwnedImage = Some rImg }
                            h.ModCount <- 2
                            Some h
                    | Some sgS, None ->
                        freeCode sgS; rtDynWindowClose win; bufRelease funcH; None
                    | None, Some rgS ->
                        freeCode rgS; rtDynWindowClose win; bufRelease funcH; None
                    | None, None ->
                        rtDynWindowClose win; bufRelease funcH; None
        | Some (sg, _, _, _), None -> freeCode sg; bufRelease funcH; None
        | None, Some (rg, _, _, _) -> freeCode rg; bufRelease funcH; None
        | None, None -> bufRelease funcH; None
#endif

let openHeapAt (semispaceBytes: int) (permReserveBytes: int) (stubsBytes: byte[]) (runtimeBytes: byte[]) (hintVa: int64) : DynHeap option =
    let permAligned = int (align64 (int64 (max 4096 permReserveBytes)) 8L)
    match createCodeImage stubsBytes, createCodeImage runtimeBytes with
    | Some sImg, Some rImg ->
        let res = openHeapPurePic semispaceBytes permAligned sImg rImg hintVa
        releaseCodeImage sImg
        releaseCodeImage rImg
        res
    | sOpt, rOpt ->
        match sOpt with Some img -> releaseCodeImage img | None -> ()
        match rOpt with Some img -> releaseCodeImage img | None -> ()
        let funcBytes = maxDynFuncs * 8
#if RBO_HOST
        let funcTable = allocRw funcBytes
        if funcTable = 0L then None
        else
            match parse stubsBytes true 0, parse runtimeBytes true 0 with
            | Some sm, Some rm when not (isPurePic sm) && not (isPurePic rm) ->
                let sGc = gcStart sm false
                let rGc = gcStart rm false
                if sGc < 0 || rGc < 0 then
                    freeRw funcTable funcBytes
                    None
                else
                    let sRoOff = align (max 1 sm.Parts.[0].Length) 4096
                    let sTotal = sRoOff + sm.Parts.[1].Length
                    let rRoOff = align (max 1 rm.Parts.[0].Length) 4096
                    let rTotal = rRoOff + rm.Parts.[1].Length
                    match allocCode sTotal, allocCode rTotal with
                    | Some (sg, sBase), Some (rg, rBase) ->
                        let sRo = sBase + int64 sRoOff
                        let rRo = rBase + int64 rRoOff
                        copyTo stubsBytes sm.Parts.[0].Start sm.Parts.[0].Length sBase
                        if sm.Parts.[1].Length > 0 then copyTo stubsBytes sm.Parts.[1].Start sm.Parts.[1].Length sRo
                        copyTo runtimeBytes rm.Parts.[0].Start rm.Parts.[0].Length rBase
                        if rm.Parts.[1].Length > 0 then copyTo runtimeBytes rm.Parts.[1].Start rm.Parts.[1].Length rRo
                        match hostAllocHeapWindow semispaceBytes permAligned 64 16 with
                        | None ->
                            freeCode sg; freeCode rg; freeRw funcTable funcBytes; None
                        | Some (winBase, totalUse, record, hb, permStart, permCap, winBytes) ->
                            let h =
                                { BaseAddr = winBase
                                  WindowBytes = winBytes
                                  Record = record
                                  Context = hb - 1584L
                                  HeapBase = hb
                                  RootsBase = 0L
                                  PermStart = permStart
                                  PermCap = permCap
                                  FuncTableAddr = funcTable
                                  PermUsed = 0L
                                  FuncUsed = 0
                                  ClosureEntryAddr = 0L
                                  SymNames = Array.create maxDynSymbols ""
                                  SymAddrs = Array.zeroCreate<int64> maxDynSymbols
                                  SymCount = 0
                                  Modules = Array.create maxDynModules None
                                  ModCount = 0
                                  Closed = false }
                            registerNativeSymbol h heapLiteralsSym h.PermStart |> ignore
                            registerNativeSymbol h heapLiteralsSizeSym h.PermStart |> ignore
                            let okExp = exportModuleSymbols h sm sBase sRo false && exportModuleSymbols h rm rBase rRo false
                            let okRel = okExp && checkRelocs h sm sBase sRo 0L 0 0 false && checkRelocs h rm rBase rRo 0L 0 0 false
                            if not okRel then
                                eprintfn "[dyn_rbo] openHeap: reloc failed (okExp=%b)" okExp
                                freeCode sg; freeCode rg; hostFreeHeapWindow winBase winBytes; freeRw funcTable funcBytes; None
                            else
                                match sealCode sg sRoOff, sealCode rg rRoOff with
                                | Some sgS, Some rgS ->
                                    let entryAddr = findSymbol h "rt_closure_entry"
                                    if entryAddr = 0L then
                                        freeCode sgS; freeCode rgS; hostFreeHeapWindow winBase winBytes; freeRw funcTable funcBytes; None
                                    else
                                        let ctx = hostInitWindow winBase totalUse permCap 64 16
                                        let h2 = { h with Context = ctx; RootsBase = rd64 (ctx - 80L); ClosureEntryAddr = entryAddr }
                                        h2.Modules.[0] <- Some { Name = "stubs"; Grant = sgS; TextBase = sBase; TextLen = sm.Parts.[0].Length; RodataBase = sRo; RodataLen = sm.Parts.[1].Length; GotBase = 0L; GotLen = 0; IsPurePic = false; EntryOff = sm.Entry; FuncBase = 0; FuncCount = 0; LitBase = 0; LitLen = 0; Object = sm; OwnedImage = None }
                                        h2.Modules.[1] <- Some { Name = "runtime"; Grant = rgS; TextBase = rBase; TextLen = rm.Parts.[0].Length; RodataBase = rRo; RodataLen = rm.Parts.[1].Length; GotBase = 0L; GotLen = 0; IsPurePic = false; EntryOff = rm.Entry; FuncBase = 0; FuncCount = 0; LitBase = 0; LitLen = 0; Object = rm; OwnedImage = None }
                                        h2.ModCount <- 2
                                        Some h2
                                | _ ->
                                    hostFreeHeapWindow winBase winBytes; freeRw funcTable funcBytes; None
                    | _ ->
                        freeRw funcTable funcBytes; None
            | _ ->
                freeRw funcTable funcBytes; None
#else
        let funcH = bufAllocPrivate (funcBytes * 1<bytes>)
        if funcH = 0 || bufIsContig funcH <> 1 then
            if funcH <> 0 then bufRelease funcH
            None
        else
            let funcTable = int64 (bufAddrPtr funcH)
            match parse stubsBytes true 0, parse runtimeBytes true 0 with
            | Some sm, Some rm when not (isPurePic sm) && not (isPurePic rm) ->
                let sGc = gcStart sm false
                let rGc = gcStart rm false
                if sGc < 0 || rGc < 0 then
                    bufRelease funcH
                    None
                else
                    let sRoOff = align (max 1 sm.Parts.[0].Length) 4096
                    let sTotal = sRoOff + sm.Parts.[1].Length
                    let rRoOff = align (max 1 rm.Parts.[0].Length) 4096
                    let rTotal = rRoOff + rm.Parts.[1].Length
                    match allocCode sTotal, allocCode rTotal with
                    | Some (sg, sBase), Some (rg, rBase) ->
                        let sRo = sBase + int64 sRoOff
                        let rRo = rBase + int64 rRoOff
                        copyTo stubsBytes sm.Parts.[0].Start sm.Parts.[0].Length sBase
                        if sm.Parts.[1].Length > 0 then copyTo stubsBytes sm.Parts.[1].Start sm.Parts.[1].Length sRo
                        copyTo runtimeBytes rm.Parts.[0].Start rm.Parts.[0].Length rBase
                        if rm.Parts.[1].Length > 0 then copyTo runtimeBytes rm.Parts.[1].Start rm.Parts.[1].Length rRo
                        match rtDynWindowOpen semispaceBytes permAligned 64 16 with
                        | None ->
                            freeCode sg; freeCode rg; bufRelease funcH; None
                        | Some win ->
                            let h =
                                { Window = win
                                  Context = rtDynWindowContext win
                                  HeapBase = rtDynWindowHeapBase win
                                  PermStart = rtDynWindowPermStart win
                                  PermCap = rtDynWindowPermCap win
                                  FuncTableHandle = funcH
                                  FuncTableAddr = funcTable
                                  PermUsed = 0L
                                  FuncUsed = 0
                                  ClosureEntryAddr = 0L
                                  SymNames = Array.create maxDynSymbols ""
                                  SymAddrs = Array.zeroCreate<int64> maxDynSymbols
                                  SymCount = 0
                                  Modules = Array.create maxDynModules None
                                  ModCount = 0
                                  Closed = false }
                            registerNativeSymbol h heapLiteralsSym h.PermStart |> ignore
                            registerNativeSymbol h heapLiteralsSizeSym h.PermStart |> ignore
                            let okExp = exportModuleSymbols h sm sBase sRo false && exportModuleSymbols h rm rBase rRo false
                            let okRel = okExp && checkRelocs h sm sBase sRo 0L 0 0 false && checkRelocs h rm rBase rRo 0L 0 0 false
                            if not okRel then
                                freeCode sg; freeCode rg; rtDynWindowClose win; bufRelease funcH; None
                            else
                                match sealCode sg sRoOff, sealCode rg rRoOff with
                                | Some sgS, Some rgS ->
                                    let entryAddr = findSymbol h "rt_closure_entry"
                                    if entryAddr = 0L then
                                        freeCode sgS; freeCode rgS; rtDynWindowClose win; bufRelease funcH; None
                                    else
                                        h.ClosureEntryAddr <- entryAddr
                                        h.Modules.[0] <- Some { Name = "stubs"; Grant = sgS; TextBase = sBase; TextLen = sm.Parts.[0].Length; RodataBase = sRo; RodataLen = sm.Parts.[1].Length; GotBase = 0L; GotLen = 0; IsPurePic = false; EntryOff = sm.Entry; FuncBase = 0; FuncCount = 0; LitBase = 0; LitLen = 0; Object = sm; OwnedImage = None }
                                        h.Modules.[1] <- Some { Name = "runtime"; Grant = rgS; TextBase = rBase; TextLen = rm.Parts.[0].Length; RodataBase = rRo; RodataLen = rm.Parts.[1].Length; GotBase = 0L; GotLen = 0; IsPurePic = false; EntryOff = rm.Entry; FuncBase = 0; FuncCount = 0; LitBase = 0; LitLen = 0; Object = rm; OwnedImage = None }
                                        h.ModCount <- 2
                                        Some h
                                | _ ->
                                    rtDynWindowClose win; bufRelease funcH; None
                    | _ ->
                        bufRelease funcH; None
            | _ ->
                bufRelease funcH; None
#endif

let openHeap (semispaceBytes: int) (permReserveBytes: int) (stubsBytes: byte[]) (runtimeBytes: byte[]) : DynHeap option =
    openHeapAt semispaceBytes permReserveBytes stubsBytes runtimeBytes 0L

/// Open a fresh Pure-PIC v4 DynHeap directly from already-sealed shared `CodeImage`s
/// for `stubs` and `runtime` (zero `.text`/`.rodata` copying across instances).
let openHeapFromImages (semispaceBytes: int) (permReserveBytes: int) (stubsImg: CodeImage) (runtimeImg: CodeImage) : DynHeap option =
    let permAligned = int (align64 (int64 (max 4096 permReserveBytes)) 8L)
    openHeapPurePic semispaceBytes permAligned stubsImg runtimeImg 0L

let codeImageRefs (img: CodeImage) : int = img.Refs
let codeImageTextLen (img: CodeImage) : int = img.TextLen
let codeImageRoLen (img: CodeImage) : int = img.RoLen
let codeImageGotCount (img: CodeImage) : int = img.GotCount
let codeImageBackingId (img: CodeImage) : int64 =
#if RBO_HOST
    int64 img.Fd
#else
    img.TextRoAddr
#endif

let heapRecordSlot (h: DynHeap) : int64 =
#if RBO_HOST
    h.Record
#else
    rtDynWindowRecord h.Window
#endif

let heapContextSlot (h: DynHeap) : int64 = h.Context

/// Instantiate a shared immutable Pure-PIC `CodeImage` into `h` (optionally at virtual address hint `hintVa`).
/// `.text` is mapped strictly `R-X` and `.rodata` strictly `R--` (zero writes to `.text`/`.rodata`);
/// a per-instance private `.got` is populated and sealed `R--` (RELRO) before execution.
let loadCodeImageAt (h: DynHeap) (name: string) (img: CodeImage) (hintVa: int64) (extraGotValues: (string * int64) list) (runInit: bool) : DynModule option =
    if h.Closed || img.Closed || h.ModCount >= h.Modules.Length then None
    else
        let m = img.Object
        let data = m.Parts.[2]
        let funcCount = if data.Length >= 8 then data.Length / 8 - 1 else 0
        if funcCount < 0 || h.FuncUsed + funcCount > maxDynFuncs then None
        else
            let litSpan =
                match findObjSymOff m heapLiteralsSym with
                | Some (1, off, sz) when sz >= 0 -> Some (off, sz)
                | _ -> None
            let litOff = int (align64 h.PermUsed 8L)
            let litLen = match litSpan with Some (_, sz) -> sz | None -> 0
            if int64 litOff + int64 litLen > h.PermCap then None
            else
                match mapPicInstance img hintVa with
                | None -> None
                | Some (grant, baseAddr, gotAddr, gotBytes) ->
                    let textBase = baseAddr
                    let roBase = baseAddr + int64 img.RoOff
                    let funcBase = h.FuncUsed
                    match litSpan with
                    | Some (off, sz) when sz > 0 ->
                        copyTo m.Bytes (m.Parts.[1].Start + off) sz (h.PermStart + int64 litOff)
                    | _ -> ()
                    if not (populatePicGotAndData h img textBase gotAddr funcBase funcCount litOff extraGotValues) then
#if RBO_HOST
                        eprintfn "[dyn_rbo] loadCodeImage %s: GOT/data population failed" name
#endif
                        freeCode grant
                        None
                    else
                        match sealPicInstance grant gotAddr gotBytes with
                        | None -> None
                        | Some sealedGrant ->
                            if not (exportModuleSymbols h m textBase roBase true) then
                                freeCode sealedGrant
                                None
                            else
                                retainCodeImage img
                                h.FuncUsed <- funcBase + funcCount
                                h.PermUsed <- align64 (int64 litOff + int64 litLen) 8L
                                let info =
                                    { Name = name
                                      Grant = sealedGrant
                                      TextBase = textBase
                                      TextLen = img.TextLen
                                      RodataBase = roBase
                                      RodataLen = img.RoLen
                                      GotBase = gotAddr
                                      GotLen = gotBytes
                                      IsPurePic = true
                                      EntryOff = m.Entry
                                      FuncBase = funcBase
                                      FuncCount = funcCount
                                      LitBase = litOff
                                      LitLen = litLen
                                      Object = m
                                      OwnedImage = Some img }
                                h.Modules.[h.ModCount] <- Some info
                                h.ModCount <- h.ModCount + 1
                                if runInit && m.Entry >= 0 then
                                    if callMain h (textBase + int64 m.Entry) then Some info
                                    else None
                                else
                                    Some info

let loadCodeImage (h: DynHeap) (name: string) (img: CodeImage) (extraGotValues: (string * int64) list) (runInit: bool) : DynModule option =
    loadCodeImageAt h name img 0L extraGotValues runInit

let loadModuleAt (h: DynHeap) (name: string) (rboBytes: byte[]) (hintVa: int64) (extraRodataPatches: (string * int64) list) (runInit: bool) : DynModule option =
    if h.Closed || rboBytes.Length <= 0 || rboBytes.Length > maxModuleBytes || h.ModCount >= h.Modules.Length then None
    else
        let maxData = maxDynFuncs * 8 + 8
        match parse rboBytes true maxData with
        | None -> None
        | Some m when isPurePic m ->
            match createCodeImage rboBytes with
            | None -> None
            | Some img ->
                let res = loadCodeImageAt h name img hintVa extraRodataPatches runInit
                releaseCodeImage img
                res
        | Some m ->
            let code = m.Parts.[0]
            let ro = m.Parts.[1]
            let data = m.Parts.[2]
            let gc = gcStart m false
            let funcCount = if data.Length >= 8 then data.Length / 8 - 1 else 0
            if code.Length <= 0 || gc < 0 || funcCount < 0 || h.FuncUsed + funcCount > maxDynFuncs then None
            else
                let litSpan =
                    match findObjSymOff m heapLiteralsSym with
                    | Some (1, off, sz) when sz >= 0 -> Some (off, sz)
                    | _ -> None
                let litOff = int (align64 h.PermUsed 8L)
                let litLen = match litSpan with Some (_, sz) -> sz | None -> 0
                if int64 litOff + int64 litLen > h.PermCap then None
                else
                    let textEnd = align (max 1 code.Length) 4096
                    let roOff = textEnd
                    let mapOff = align (roOff + ro.Length) 8
                    let mapLen = m.Limit - gc
                    let total = mapOff + mapLen
                    match allocCode total with
                    | None -> None
                    | Some (grant, baseAddr) ->
                        let textBase = baseAddr
                        let roBase = baseAddr + int64 roOff
                        let mapBase = if mapLen > 0 then baseAddr + int64 mapOff else 0L
                        let funcBase = h.FuncUsed
                        copyTo rboBytes code.Start code.Length textBase
                        if ro.Length > 0 then copyTo rboBytes ro.Start ro.Length roBase
                        if mapLen > 0 then copyTo rboBytes gc mapLen mapBase
                        match litSpan with
                        | Some (off, sz) when sz > 0 ->
                            copyTo rboBytes (ro.Start + off) sz (h.PermStart + int64 litOff)
                        | _ -> ()
                        match findObjSymOff m dynFuncBaseSym with
                        | Some (1, off, 8) -> wr64 (roBase + int64 off) (int64 funcBase <<< 3)
                        | _ -> ()
                        match findObjSymOff m dynLitBaseSym with
                        | Some (1, off, 8) -> wr64 (roBase + int64 off) (8L + int64 litOff)
                        | _ -> ()
                        let mutable patchOk = true
                        for (symName, value) in extraRodataPatches do
                            match findObjSymOff m symName with
                            | Some (1, off, 8) -> wr64 (roBase + int64 off) value
                            | _ -> patchOk <- false
                        if not patchOk || not (checkRelocs h m textBase roBase mapBase funcBase funcCount (gc <> m.Limit)) then
#if RBO_HOST
                            eprintfn "[dyn_rbo] loadModule %s: patchOk=%b reloc/safepoint failed" name patchOk
#endif
                            freeCode grant
                            None
                        else
                            match sealCode grant roOff with
                            | None -> None
                            | Some sealedGrant ->
                                if not (exportModuleSymbols h m textBase roBase true) then
                                    freeCode sealedGrant
                                    None
                                else
                                    h.FuncUsed <- funcBase + funcCount
                                    h.PermUsed <- align64 (int64 litOff + int64 litLen) 8L
                                    let info =
                                        { Name = name
                                          Grant = sealedGrant
                                          TextBase = textBase
                                          TextLen = code.Length
                                          RodataBase = roBase
                                          RodataLen = ro.Length
                                          GotBase = 0L
                                          GotLen = 0
                                          IsPurePic = false
                                          EntryOff = m.Entry
                                          FuncBase = funcBase
                                          FuncCount = funcCount
                                          LitBase = litOff
                                          LitLen = litLen
                                          Object = m
                                          OwnedImage = None }
                                    h.Modules.[h.ModCount] <- Some info
                                    h.ModCount <- h.ModCount + 1
                                    if runInit && m.Entry >= 0 then
                                        if callMain h (textBase + int64 m.Entry) then Some info
                                        else None
                                    else
                                        Some info

let loadModule (h: DynHeap) (name: string) (rboBytes: byte[]) (extraRodataPatches: (string * int64) list) (runInit: bool) : DynModule option =
    loadModuleAt h name rboBytes 0L extraRodataPatches runInit

#if !RBO_HOST
let loadTrustedModule (h: DynHeap) (name: string) (rbo: TrustedRbo) (extraRodataPatches: (string * int64) list) (runInit: bool) : DynModule option =
    match rboReadBytes rbo with
    | None -> None
    | Some bytes -> loadModule h name bytes extraRodataPatches runInit
#endif

let closeHeap (h: DynHeap) =
    if not h.Closed then
        h.Closed <- true
        // Close heap FIRST so no executing frame or root references module code.
#if RBO_HOST
        hostFreeHeapWindow h.BaseAddr h.WindowBytes
        freeRw h.FuncTableAddr (maxDynFuncs * 8)
#else
        rtDynWindowClose h.Window
        if h.FuncTableHandle <> 0 then bufRelease h.FuncTableHandle
#endif
        for i = 0 to h.ModCount - 1 do
            match h.Modules.[i] with
            | Some m ->
                freeCode m.Grant
                match m.OwnedImage with
                | Some img -> releaseCodeImage img
                | None -> ()
                h.Modules.[i] <- None
            | None -> ()
        h.ModCount <- 0
