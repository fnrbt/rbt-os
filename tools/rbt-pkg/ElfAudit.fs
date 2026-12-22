module RbtPkg.ElfAudit

open System
open System.Buffers.Binary

// ============================================================================
// Pure-F# ELF64 x86-64 static security auditor for rbt-os ring-3 binaries.
//
// Enforces strict W^X and freestanding loader constraints matching
// os/pal_probe.fs:parseElf64 and user/libc/rbt_musl_dl.c:
//   - ELF64 little-endian, EM_X86_64
//   - ET_DYN (shared object) or ET_EXEC (executable, when allowed)
//   - Zero PT_INTERP segments
//   - Zero PT_LOAD segments with both PF_W and PF_X (strict W^X)
//   - Zero executable PT_GNU_STACK segments
//   - Bounds-checked program header table and PT_LOAD file ranges
// ============================================================================

[<Literal>]
let private ElfClass64 = 2uy

[<Literal>]
let private ElfData2Lsb = 1uy

[<Literal>]
let EtExec = 2us

[<Literal>]
let EtDyn = 3us

[<Literal>]
let EmX86_64 = 62us

[<Literal>]
let private PtLoad = 1u

[<Literal>]
let private PtDynamic = 2u

[<Literal>]
let private PtInterp = 3u

[<Literal>]
let private PtGnuStack = 0x6474E551u

[<Literal>]
let private PfX = 1u

[<Literal>]
let private PfW = 2u

[<Literal>]
let private PfR = 4u

[<Literal>]
let private EhdrSize = 64

[<Literal>]
let private MinPhdrSize = 56

[<Literal>]
let private MaxPhnum = 128

type LoadSegment = {
    Index: int
    Vaddr: uint64
    Offset: uint64
    FileSize: uint64
    MemSize: uint64
    Align: uint64
    Readable: bool
    Writable: bool
    Executable: bool
}

type ElfAuditReport = {
    ElfType: uint16
    Machine: uint16
    Entry: uint64
    Phnum: int
    LoadSegments: LoadSegment[]
    HasDynamic: bool
    InterpCount: int
    RweCount: int
    ExecStack: bool
}

let formatFlags (seg: LoadSegment) : string =
    let r = if seg.Readable then "R" else "-"
    let w = if seg.Writable then "W" else "-"
    let x = if seg.Executable then "X" else "-"
    r + w + x

let formatElfType (t: uint16) : string =
    match t with
    | EtExec -> "ET_EXEC"
    | EtDyn -> "ET_DYN"
    | other -> sprintf "0x%x" other

/// Audit an ELF64 x86-64 binary buffer.
/// When requireSharedObject is true, only ET_DYN is accepted (for .so overlays).
/// When false, both ET_DYN and ET_EXEC are accepted (for .elf executables).
let auditElf64 (requireSharedObject: bool) (data: byte[]) : Result<ElfAuditReport, string> =
    if isNull data || data.Length < EhdrSize then
        Error (sprintf "ELF truncated (%d bytes < %d)" (if isNull data then 0 else data.Length) EhdrSize)
    elif data.[0] <> 0x7Fuy || data.[1] <> 0x45uy || data.[2] <> 0x4Cuy || data.[3] <> 0x46uy then
        Error "Bad ELF magic (expected 0x7F 'E' 'L' 'F')"
    elif data.[4] <> ElfClass64 then
        Error (sprintf "ELF must be 64-bit ELFCLASS64 (got class %d)" data.[4])
    elif data.[5] <> ElfData2Lsb then
        Error (sprintf "ELF must be little-endian ELFDATA2LSB (got data %d)" data.[5])
    else
        let eType = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(16, 2))
        let eMachine = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18, 2))
        let eEntry = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(24, 8))
        let ePhoff = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32, 8))
        let ePhentsize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(54, 2))
        let ePhnum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(56, 2))
        let fileLen = uint64 data.Length

        if eMachine <> EmX86_64 then
            Error (sprintf "ELF e_machine must be EM_X86_64 (62), got %u" eMachine)
        elif requireSharedObject && eType <> EtDyn then
            Error (sprintf "Shared object must be ET_DYN (3), got %s (%u)" (formatElfType eType) eType)
        elif not requireSharedObject && eType <> EtDyn && eType <> EtExec then
            Error (sprintf "ELF e_type must be ET_EXEC (2) or ET_DYN (3), got %u" eType)
        elif int ePhentsize < MinPhdrSize then
            Error (sprintf "ELF e_phentsize too small (%u < %d)" ePhentsize MinPhdrSize)
        elif ePhnum = 0us || int ePhnum > MaxPhnum then
            Error (sprintf "ELF e_phnum out of range (%u, valid 1..%d)" ePhnum MaxPhnum)
        elif ePhoff < uint64 EhdrSize || ePhoff > fileLen then
            Error (sprintf "ELF e_phoff out of bounds (0x%x, file len %d)" ePhoff data.Length)
        else
            let phTableBytes = uint64 ePhnum * uint64 ePhentsize
            if phTableBytes > fileLen - ePhoff then
                Error (sprintf "ELF program header table exceeds file length (off=0x%x, size=%d, len=%d)" ePhoff phTableBytes data.Length)
            else
                let loads = ResizeArray<LoadSegment>()
                let mutable hasDynamic = false
                let mutable interpCount = 0
                let mutable rweCount = 0
                let mutable execStack = false
                let mutable err: string option = None
                let mutable i = 0

                while err.IsNone && i < int ePhnum do
                    let off = int (ePhoff + uint64 i * uint64 ePhentsize)
                    let pType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4))
                    let pFlags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 4, 4))
                    let pOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(off + 8, 8))
                    let pVaddr = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(off + 16, 8))
                    let pFilesz = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(off + 32, 8))
                    let pMemsz = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(off + 40, 8))
                    let pAlign = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(off + 48, 8))

                    if pType = PtInterp then
                        interpCount <- interpCount + 1
                    elif pType = PtDynamic then
                        hasDynamic <- true
                    elif pType = PtGnuStack then
                        if (pFlags &&& PfX) <> 0u then
                            execStack <- true
                    elif pType = PtLoad then
                        let isR = (pFlags &&& PfR) <> 0u
                        let isW = (pFlags &&& PfW) <> 0u
                        let isX = (pFlags &&& PfX) <> 0u
                        if isW && isX then
                            rweCount <- rweCount + 1
                        if pFilesz > pMemsz then
                            err <- Some (sprintf "PT_LOAD[%d] filesz (%d) > memsz (%d)" i pFilesz pMemsz)
                        elif pOffset > fileLen || pFilesz > fileLen - pOffset then
                            err <- Some (sprintf "PT_LOAD[%d] file range out of bounds (off=0x%x, filesz=%d, fileLen=%d)" i pOffset pFilesz data.Length)
                        else
                            loads.Add {
                                Index = i
                                Vaddr = pVaddr
                                Offset = pOffset
                                FileSize = pFilesz
                                MemSize = pMemsz
                                Align = pAlign
                                Readable = isR
                                Writable = isW
                                Executable = isX
                            }
                    i <- i + 1

                match err with
                | Some msg -> Error msg
                | None when interpCount > 0 ->
                    Error (sprintf "ELF rejected: found %d PT_INTERP segment(s) (must be freestanding, zero PT_INTERP)" interpCount)
                | None when rweCount > 0 ->
                    Error (sprintf "ELF rejected: found %d PT_LOAD segment(s) violating strict W^X (PF_W|PF_X / RWE)" rweCount)
                | None when execStack ->
                    Error "ELF rejected: PT_GNU_STACK has PF_X set (executable stack violates W^X)"
                | None when loads.Count = 0 ->
                    Error "ELF rejected: no PT_LOAD segments present"
                | None ->
                    Ok {
                        ElfType = eType
                        Machine = eMachine
                        Entry = eEntry
                        Phnum = int ePhnum
                        LoadSegments = loads.ToArray()
                        HasDynamic = hasDynamic
                        InterpCount = interpCount
                        RweCount = rweCount
                        ExecStack = execStack
                    }

/// Audit a shared library (.so) overlay: must be ET_DYN, EM_X86_64, zero PT_INTERP, strict W^X.
let auditSharedObject (data: byte[]) : Result<ElfAuditReport, string> =
    auditElf64 true data

/// Audit an ELF binary based on its asset path extension (.so/.so.* require ET_DYN; .elf allows ET_EXEC or ET_DYN).
let auditForPath (path: string) (data: byte[]) : Result<ElfAuditReport, string> =
    let lower = path.ToLowerInvariant()
    let requireSo = lower.EndsWith(".so") || lower.Contains(".so.")
    auditElf64 requireSo data
