module HvNative

// ============================================================================
// Loader for a native rbt-os guest. It takes the same EFI bytes firmware
// boots, but skips the UEFI stub: metadata that osimg leaves at the end of the
// PE headers (tools/osimg/Link.fs) names the runtime entry points, and this file builds
// the boot-info page (tools/osimg/UefiStub.fs, version 3) itself.
//
// Only the layout osimg writes is accepted: adjacent ordered sections, one
// ordered DIR64 table, no imports. The headers, metadata and relocation table
// are checked before the first guest write; relocated values are checked as
// they are applied. After false the VM must be discarded, never entered.
//
// Guest-physical layout:
//   0x10000 boot info   0x11000 memory map   0x12000 trampoline
//   below 0x80000 initial stack
//   16 MiB image without .reloc, then the boot window, then conventional RAM
// The VMM owns long mode and must keep its page tables, GDT and so on in the
// other low pages. All of the low 16 MiB is reserved in the memory map.
// ============================================================================

let bootInfoGpa = 0x10000L
let memoryMapGpa = 0x11000L
/// Initial RIP and RSP. The trampoline expects 64-bit mode, identity mapped.
let entryGpa = 0x12000L
let stackGpa = 0x80000L
let imageGpa = 0x1000000L

/// Reserved bootstrap aperture, just above the largest permitted RAM.
let apertureGpa = 0xC0000000L
let apertureBytes = 0x200000L

let private chunkSpan = 0x200000
let private minConventional = 0x4000000L

// Loaded = file-backed bytes in memory; the rest of Virtual is zero.
type private Section = { Rva: int; Virtual: int; Loaded: int; File: int; Exec: bool; Write: bool }

type private Plan = {
    ImageBase: int64
    Headers: int
    Size: int               // SizeOfImage, page aligned
    End: int                // without .reloc
    Sections: Section[]
    RelocFile: int
    RelocBytes: int
    Start: int
    Entry: int
    TextBase: int
    GcTable: int
    GcTableEnd: int
    Actors: int
    ActorBytes: int
    Asset: int
    AssetBytes: int
    Window: int64
}

let private alignUp (a: int) (v: int) = (v + a - 1) / a * a
let private rd16 (p: KPtr) (at: int) = kRd16 p (at * 1<bytes>)
let private rd32 (p: KPtr) (at: int) = kRd32 p (at * 1<bytes>)

// The section whose file-backed bytes contain [rva, rva + bytes), or -1.
let private sectionOf (sections: Section[]) rva bytes =
    let mutable found = -1
    if bytes >= 0 then
        for i = 0 to sections.Length - 1 do
            let s = sections.[i]
            if rva >= s.Rva && bytes <= s.Loaded && rva - s.Rva <= s.Loaded - bytes then found <- i
    found

let private inText (sections: Section[]) rva =
    let i = sectionOf sections rva 1
    i >= 0 && sections.[i].Exec

let private inReadOnly (sections: Section[]) limit rva bytes =
    let i = sectionOf sections rva bytes
    i >= 0 && not sections.[i].Exec && not sections.[i].Write && sections.[i].Rva < limit

// Visit every DIR64 slot in order. `page` is scratch that visit must not use.
let private walkRelocs media (page: KPtr) file bytes (visit: int -> bool) =
    let mutable at = 0
    let mutable lastPage = 0
    let mutable nextSlot = 0
    let mutable ok = true
    while ok && at < bytes do
        if bytes - at < 12 || not (hvNativeCopy media ((file + at) * 1<bytes>) page 8<bytes>) then ok <- false
        else
            let rva = rd32 page 0
            let size = rd32 page 4
            // Slots cannot overlap, so one page holds at most 512 of them.
            if rva <= lastPage || rva % 4096 <> 0 || size < 12 || size > 8 + 2 * 512 || size % 4 <> 0 ||
               size > bytes - at || not (hvNativeCopy media ((file + at + 8) * 1<bytes>) page ((size - 8) * 1<bytes>)) then
                ok <- false
            else
                let count = (size - 8) / 2
                let mutable i = 0
                while ok && i < count do
                    let entry = rd16 page (i * 2)
                    // One zero entry may pad an odd count to four bytes.
                    if entry = 0 && i = count - 1 then ()
                    elif entry >>> 12 <> 10 then ok <- false
                    else
                        let slot = rva + (entry &&& 0xFFF)
                        if slot < nextSlot || not (visit slot) then ok <- false
                        nextSlot <- slot + 8
                    i <- i + 1
                lastPage <- rva
                at <- at + size
    ok

// Section table. Fills `sections`; returns the end RVA, or -1.
let private readSections (page: KPtr) length headers (sections: Section[]) =
    let mutable nextRva = 4096
    let mutable nextFile = headers
    let mutable ok = true
    let mutable i = 0
    while ok && i < sections.Length do
        let at = 392 + 40 * i
        let size = rd32 page (at + 8)
        let rva = rd32 page (at + 12)
        let raw = rd32 page (at + 16)
        let file = rd32 page (at + 20)
        let flags = rd32 page (at + 36)
        let exec = flags &&& 0x20000000 <> 0
        let write = flags < 0
        if rva <> nextRva || size <= 0 || size > hvNativeMaxImage - rva ||
           raw < 0 || raw % 512 <> 0 || raw > alignUp 512 size || raw > length ||
           (raw = 0 && file <> 0) ||
           (raw > 0 && (file % 512 <> 0 || file < nextFile || file > length - raw)) ||
           flags &&& 0x40000000 = 0 || (exec && write) then ok <- false
        else
            sections.[i] <- { Rva = rva; Virtual = size; Loaded = min raw size; File = file; Exec = exec; Write = write }
            nextRva <- alignUp 4096 (rva + size)
            if raw > 0 then nextFile <- file + raw
        i <- i + 1
    if not ok || nextRva > hvNativeMaxImage then struct (-1, 0) else struct (nextRva, nextFile)

// Only base relocations, and a signature appended after the last section.
let private directoriesOk (page: KPtr) length fileEnd =
    let mutable ok = true
    for i = 0 to 15 do
        let at = rd32 page (264 + 8 * i)
        let size = rd32 page (268 + 8 * i)
        if i = 5 then ()
        elif i = 4 && size <> 0 then
            if size < 0 || size > length || at < fileEnd || at > length - size then ok <- false
        elif at <> 0 || size <> 0 then ok <- false
    ok

// Tables whose contents must agree with the metadata.
let private tablesOk media (page: KPtr) (plan: Plan) =
    let read rva bytes =
        let i = sectionOf plan.Sections rva bytes
        i >= 0 && hvNativeCopy media ((plan.Sections.[i].File + rva - plan.Sections.[i].Rva) * 1<bytes>) page (bytes * 1<bytes>)
    // "RBTGCTB1"
    read plan.GcTable 8 && rd32 page 0 = 0x47544252 && rd32 page 4 = 0x31425443 &&
    (plan.ActorBytes = 0 ||
     (read plan.Actors 8 && kRd64 page 0<bytes> = int64 ((plan.ActorBytes - 8) / 32)))

let private parseWith (media: HvBootMedia) (page: KPtr) : Plan option =
    let length = int (hvBootFileSize media HvBootFile.Kernel)
    kZero page pageBytes
    if length < 512 || length > hvNativeMaxImage ||
       not (hvNativeCopy media 0<bytes> page ((min 4096 length) * 1<bytes>)) then None
    else
        let count = rd16 page 134
        let headers = rd32 page 212
        let imageBase = kRd64 page 176<bytes>
        if rd16 page 0 <> 0x5A4D || rd32 page 60 <> 128 || rd32 page 128 <> 0x4550 ||
           rd16 page 132 <> 0x8664 || count < 1 || count > 90 ||
           rd16 page 148 <> 240 || rd16 page 150 &&& 0x2003 <> 2 ||
           rd16 page 152 <> 0x20B || rd32 page 184 <> 4096 || rd32 page 188 <> 512 ||
           rd16 page 220 <> 10 || rd32 page 260 <> 16 || imageBase &&& 0xFFFL <> 0L ||
           headers < 392 + 40 * count + 64 || headers > 4096 || headers > length || headers % 512 <> 0 then None
        else
            let sections = Array.create count { Rva = 0; Virtual = 0; Loaded = 0; File = 0; Exec = false; Write = false }
            let struct (size, fileEnd) = readSections page length headers sections
            if size < 0 || rd32 page 208 <> size || not (directoriesOk page length fileEnd) then None
            else
                // Last 64 header bytes; bounded above to follow the section table.
                let meta = headers - 64
                let relocRva = rd32 page 304
                let relocBytes = rd32 page 308
                let last = sections.[count - 1]
                let hasReloc = relocRva <> 0 || relocBytes <> 0
                let limit = if hasReloc then relocRva else size
                let plan =
                    { ImageBase = imageBase; Headers = headers; Size = size; End = rd32 page (meta + 44)
                      Sections = sections
                      RelocFile = last.File; RelocBytes = relocBytes
                      Start = rd32 page (meta + 8); Entry = rd32 page (meta + 12); TextBase = rd32 page (meta + 16)
                      GcTable = rd32 page (meta + 20); GcTableEnd = rd32 page (meta + 24)
                      Actors = rd32 page (meta + 28); ActorBytes = rd32 page (meta + 32)
                      Asset = rd32 page (meta + 36); AssetBytes = rd32 page (meta + 40)
                      Window = kRd64 page ((meta + 48) * 1<bytes>) }
                let relocOk =
                    not hasReloc ||
                    (relocRva = last.Rva && relocBytes = last.Virtual && relocBytes = last.Loaded &&
                     not last.Exec && not last.Write)
                let metadataOk =
                    rd32 page meta = 0x4E544252 && rd32 page (meta + 4) = 0x00400002 && kRd64 page ((meta + 56) * 1<bytes>) = 0L &&
                    plan.End = limit &&
                    inText sections plan.TextBase && inText sections plan.Start && inText sections plan.Entry &&
                    plan.Start >= plan.TextBase && plan.Entry >= plan.TextBase &&
                    plan.GcTable > 0 && plan.GcTableEnd > plan.GcTable &&
                    plan.GcTableEnd - plan.GcTable >= 28 &&
                    inReadOnly sections limit plan.GcTable (plan.GcTableEnd - plan.GcTable) &&
                    (if plan.ActorBytes = 0 then plan.Actors = 0
                     else
                        plan.ActorBytes >= 40 && (plan.ActorBytes - 8) % 32 = 0 && plan.Actors % 8 = 0 &&
                        inReadOnly sections limit plan.Actors plan.ActorBytes) &&
                    (if plan.AssetBytes = 0 then plan.Asset = 0
                     else inReadOnly sections limit plan.Asset plan.AssetBytes) &&
                    // The runtime needs a 1 MiB stack plus two semispaces.
                    plan.Window >= 0x200000L && plan.Window <= 0xC0000000L && plan.Window &&& 0xFFFL = 0L
                // `page` is reused from here on.
                let slotOk slot = slot < limit && sectionOf sections slot 8 >= 0
                if relocOk && metadataOk && tablesOk media page plan &&
                   walkRelocs media page plan.RelocFile plan.RelocBytes slotOk then Some plan
                else None

let private parse media =
    let page = pageAllocK ()
    if kIsNull page then None
    else
        let plan = parseWith media page
        pageFreeK page
        plan

// host is contiguous only up to the next 2 MiB boundary.
let private spanAt (gpa: int64) = chunkSpan - int (gpa &&& 0x1FFFFFL)

// file < 0 clears the range instead.
let private fill (host: int64 -> KPtr) media (file: int) (gpa: int64) (bytes: int) =
    let mutable done_ = 0
    let mutable ok = true
    while ok && done_ < bytes do
        let at = gpa + int64 done_
        let n = min (min 65536 (bytes - done_)) (spanAt at)
        let dst = host at
        if kIsNull dst then ok <- false
        elif file < 0 then kZero dst (n * 1<bytes>)
        else ok <- hvNativeCopy media ((file + done_) * 1<bytes>) dst (n * 1<bytes>)
        done_ <- done_ + n
        // As in vmCreate: do not monopolize the CPU during a large copy.
        if (at + int64 n) &&& 0x7FFFFFL = 0L then yield_ ()
    ok

// A slot has no alignment guarantee, so it may straddle two host chunks.
let private relocate (host: int64 -> KPtr) (imageBase: int64) limit (gpa: int64) =
    let room = spanAt gpa
    let lo = host gpa
    let hi = if room >= 8 then lo else host (gpa + int64 room)
    if kIsNull lo || kIsNull hi then false
    else
        let mutable value = 0L
        if room >= 8 then value <- kRd64 lo 0<bytes>
        else
            for i = 0 to 7 do
                let b = if i < room then kRd8 lo (i * 1<bytes>) else kRd8 hi ((i - room) * 1<bytes>)
                value <- value ||| (int64 b <<< (8 * i))
        let rva = value - imageBase
        // An end symbol may name the first byte past the image.
        if rva < 0L || rva > int64 limit then false
        else
            let target = imageGpa + rva
            if room >= 8 then kWr64 lo 0<bytes> target
            else
                for i = 0 to 7 do
                    let b = int ((target >>> (8 * i)) &&& 0xFFL)
                    if i < room then kWr8 lo (i * 1<bytes>) b else kWr8 hi ((i - room) * 1<bytes>) b
            true

let private loadImage host media (plan: Plan) =
    let mutable ok =
        fill host media 0 imageGpa plan.Headers &&
        fill host media -1 (imageGpa + int64 plan.Headers) (4096 - plan.Headers)
    let mutable i = 0
    // .reloc is read from the media, and the boot window starts at its RVA.
    while ok && i < plan.Sections.Length && plan.Sections.[i].Rva < plan.End do
        let s = plan.Sections.[i]
        let gpa = imageGpa + int64 s.Rva
        ok <- fill host media s.File gpa s.Loaded &&
              fill host media -1 (gpa + int64 s.Loaded) (alignUp 4096 s.Virtual - s.Loaded)
        i <- i + 1
    if not ok then false
    else
        let page = pageAllocK ()
        if kIsNull page then false
        else
            let applied =
                walkRelocs media page plan.RelocFile plan.RelocBytes (fun slot ->
                    relocate host plan.ImageBase plan.End (imageGpa + int64 slot))
            pageFreeK page
            applied

// EFI_MEMORY_DESCRIPTOR, 48 bytes as firmware reports it.
let private describe (map: KPtr) index kind (first: int64) (limit: int64) =
    let d = kAdd map (index * 48<bytes>)
    kWr32 d 0<bytes> kind
    kWr64 d 8<bytes> first
    kWr64 d 24<bytes> ((limit - first) / 4096L)
    kWr64 d 32<bytes> 0xFL

// Boot info, memory map and trampoline are three adjacent pages in one chunk.
let private writeBoot (low: KPtr) media (plan: Plan) (ram: int64) (tscHz: int64) =
    kZero low (3 * pageBytes)
    let at rva = imageGpa + int64 rva
    // bootNativeFault requires the window right after the size at +0x88.
    // End is page aligned: it is the .reloc RVA, or SizeOfImage without one.
    let imageLimit = imageGpa + int64 plan.End
    let windowLimit = imageLimit + plan.Window
    // Firmware tables (+0x28, +0x30) and the GOP fields stay zero.
    kWr64 low 0x38<bytes> 3L
    kWr64 low 0x48<bytes> (at plan.TextBase)
    kWr64 low 0x50<bytes> memoryMapGpa
    kWr64 low 0x58<bytes> 4L
    kWr64 low 0x60<bytes> 48L
    kWr64 low 0x68<bytes> (at plan.Entry)
    kWr64 low 0x70<bytes> (at plan.GcTable)
    kWr64 low 0x78<bytes> (at plan.GcTableEnd)
    kWr64 low 0x80<bytes> imageGpa
    kWr64 low 0x88<bytes> (int64 plan.End)
    kWr64 low 0x90<bytes> imageLimit
    kWr64 low 0x98<bytes> plan.Window
    if plan.ActorBytes > 0 then kWr64 low 0xA0<bytes> (at plan.Actors)
    if plan.AssetBytes > 0 then
        kWr64 low 0xA8<bytes> (at plan.Asset)
        kWr64 low 0xB0<bytes> (int64 plan.AssetBytes)
    // Native guest extension: valid only when +0xE0 is "RBT1".
    kWr64 low 0xB8<bytes> 1L
    kWr64 low 0xC0<bytes> tscHz
    kWr64 low 0xC8<bytes> apertureGpa
    kWr64 low 0xD0<bytes> apertureBytes
    kWr64 low 0xD8<bytes> ram
    kWr64 low 0xE0<bytes> 0x31544252L
    // +0xF0 Notes digest (32 bytes), +0x110 OS generation of both packages,
    // +0x118 Compositor digest (32 bytes).
    hvNativeWritePackages media (kAdd low 0xF0<bytes>)
    // +0x138 desktop size hint; zero means none.
    kWr64 low 0x138<bytes> (hvNativeViewportHint media)

    // The aperture lies outside RAM and is deliberately not described.
    let map = kAdd low 0x1000<bytes>
    describe map 0 0 0L imageGpa                 // reserved
    describe map 1 1 imageGpa imageLimit         // loader code
    describe map 2 2 imageLimit windowLimit      // loader data
    describe map 3 7 windowLimit ram             // conventional

    // The call leaves RSP = 8 mod 16 and RBP = 0, as rt_kernel_start expects.
    let code = kAdd low 0x2000<bytes>
    kWr16 code 0<bytes> 0xBF48                   // mov rdi, boot info
    kWr64 code 2<bytes> bootInfoGpa
    kWr16 code 10<bytes> 0xBE48                  // mov rsi, entry
    kWr64 code 12<bytes> (at plan.Entry)
    kWr16 code 20<bytes> 0xB848                  // mov rax, start
    kWr64 code 22<bytes> (at plan.Start)
    kWr16 code 30<bytes> 0xED31                  // xor ebp, ebp
    kWr16 code 32<bytes> 0xD0FF                  // call rax
    kWr8 code 34<bytes> 0xFA                     // cli
    kWr8 code 35<bytes> 0xF4                     // hlt
    kWr16 code 36<bytes> 0xFDEB                  // jmp hlt

/// Place the image and its boot state in private guest RAM. host maps a
/// guest-physical address to memory contiguous up to the next 2 MiB boundary,
/// or kptrNull. On true, start the vCPU at entryGpa with RSP = stackGpa.
let load (boot: HvBootInput) (host: int64 -> KPtr) (tscHz: int64) : bool =
    let ram = int64 boot.RamMiB * 0x100000L
    let loaded =
        // The TSC and RAM limits are those of the guest's bootNativeFault.
        if boot.Mode <> 3 || boot.CpuCount <> 1 || tscHz < 100000000L || tscHz > 10000000000L ||
           ram < 0x20000000L || ram > apertureGpa || ram % 0x200000L <> 0L then false
        else
            match parse boot.Media with
            | None -> false
            | Some plan ->
                if imageGpa + int64 plan.End + plan.Window + minConventional > ram ||
                   not (loadImage host boot.Media plan) then false
                else
                    let low = host bootInfoGpa
                    if kIsNull low then false
                    else
                        writeBoot low boot.Media plan ram tscHz
                        true
    if not loaded then putS "[HV] native guest image rejected\n"
    loaded

// ---- malformed-input check ----

let private put32 (b: byte[]) at (v: int) =
    for i = 0 to 3 do b.[at + i] <- byte ((v >>> (8 * i)) &&& 0xFF)

// The smallest image the parser accepts, in the shape Pe.build writes.
let private sampleImage () =
    let b = Array.zeroCreate<byte> 3072
    let section i rva size file flags =
        let at = 392 + 40 * i
        put32 b (at + 8) size
        put32 b (at + 12) rva
        put32 b (at + 16) 512
        put32 b (at + 20) file
        put32 b (at + 36) flags
    put32 b 0 0x00905A4D
    put32 b 60 128
    // The build ID osimg seals into the DOS stub must not matter here.
    for i = 64 to 95 do b.[i] <- 0xA5uy
    // Metadata: the last 64 of the 1024 header bytes
    put32 b 960 0x4E544252
    put32 b 964 0x00400002
    put32 b 968 0x1000
    put32 b 972 0x1010
    put32 b 976 0x1000
    put32 b 980 0x2000
    put32 b 984 0x2020
    put32 b 996 0x2100
    put32 b 1000 16
    put32 b 1004 0x4000
    put32 b 1008 0x200000
    // COFF and optional headers
    put32 b 128 0x4550
    put32 b 132 0x00048664
    put32 b 148 0x002200F0
    put32 b 152 0x20B
    put32 b 176 0x40000000
    put32 b 180 1
    put32 b 184 4096
    put32 b 188 512
    put32 b 208 0x5000
    put32 b 212 1024
    put32 b 220 10
    put32 b 260 16
    put32 b 304 0x4000
    put32 b 308 12
    section 0 0x1000 512 1024 0x60000020
    section 1 0x2000 512 1536 0x40000040
    section 2 0x3000 4096 2048 0xC0000040
    section 3 0x4000 12 2560 0x42000040
    put32 b 1536 0x47544252
    put32 b 1540 0x31425443
    // Two DIR64 slots at the start of .data
    put32 b 2560 0x3000
    put32 b 2564 12
    put32 b 2568 0xA008A000
    b

// One corrupted 32-bit field per case: file offset, value.
let private corruptions =
    [| struct (0, 0); struct (60, 0x7FFFFFFF); struct (128, 0)       // signatures
       struct (132, 0x0004014C); struct (132, 0x00008664); struct (132, 0x005D8664)
       struct (152, 0x10B); struct (176, 1); struct (184, 512)
       struct (208, 0x6000); struct (212, 512); struct (212, 0x2000)
       struct (272, 0x2000)                                          // import table
       struct (440, 0x7FFFFFFF); struct (440, 0)                     // .rdata size
       struct (444, 0x1000); struct (444, 0x3000)                    // .rdata RVA: overlap, gap
       struct (448, 0x40000000); struct (448, 511)                   // .rdata raw size
       struct (452, 1024); struct (452, 3072); struct (452, -512)    // .rdata file offset
       struct (428, 0xE0000020)                                      // writable code
       struct (304, 0x3000); struct (308, 16); struct (308, -4)      // relocation directory
       struct (2560, 0x5000); struct (2560, 0); struct (2560, 0x3004)
       struct (2564, 0); struct (2564, 8); struct (2564, 0x400)
       struct (2568, 0xA000A008); struct (2568, 0xA004A000)          // unordered, overlapping
       struct (2568, 0x3008A000); struct (2568, 0xA1FCA000)          // wrong type, past the data
       struct (960, 0); struct (964, 0x00400001); struct (1016, 1)      // metadata header
       struct (968, 0x2000); struct (968, 0x1200); struct (972, 0x7FFFFFFF); struct (972, -1)
       struct (976, 0x1100)
       struct (980, 0x3000); struct (980, 0x2008); struct (984, 0x2000); struct (984, 0x2400)
       struct (988, 0x2000); struct (992, 40)
       struct (996, 0); struct (1000, 0x200); struct (1000, -1)
       struct (1004, 0x5000)
       struct (1008, 0); struct (1008, 0x200001); struct (1012, 1)
       struct (1536, 0) |]                                           // GC table magic

/// Run the real capture and parser on a valid sample, then on corrupted
/// copies. 0 = every one was handled correctly, -1 = the valid sample was
/// refused, -2 = a truncated file or invalid capture was accepted, otherwise
/// the 1-based index of the failing corruption. Needs a process heap and free
/// pages, but no virtualization hardware. It does not write guest memory.
let verifyMalformed () : int =
    let sample = sampleImage ()
    let capture (b: byte[]) length =
        hvNativeRead (fun off n -> if off > b.Length - n then None else Some (Array.sub b off n)) length 512
    // 1 accepted, 0 rejected by the parser, -1 not captured at all.
    let outcome b length =
        match capture b length with
        | None -> -1
        | Some boot ->
            let accepted = (parse boot.Media).IsSome
            hvReleaseBootMedia boot.Media
            if accepted then 1 else 0
    let refused read length ram =
        match hvNativeRead read length ram with
        | None -> true
        | Some boot ->
            hvReleaseBootMedia boot.Media
            false
    let whole (_: int) (_: int) = Some sample
    if outcome sample sample.Length <> 1 then -1
    elif outcome sample 2560 <> 0 || outcome sample 1024 <> 0 ||
         not (refused (fun _ _ -> None) sample.Length 512) ||
         not (refused whole (sample.Length - 1) 512) ||
         not (refused whole 0 512) || not (refused whole -1 512) ||
         not (refused whole sample.Length 510) || not (refused whole sample.Length 513) ||
         not (refused whole sample.Length 3074) then -2
    else
        let mutable failed = 0
        let mutable i = 0
        while failed = 0 && i < corruptions.Length do
            let struct (at, value) = corruptions.[i]
            let bad = Array.copy sample
            put32 bad at value
            if outcome bad bad.Length <> 0 then failed <- i + 1
            i <- i + 1
        failed
