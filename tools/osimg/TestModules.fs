/// Hand-assembled RBTAOTM1 modules for osimg's self-test (no rbt needed).
/// `hello` exercises every relocation kind osimg applies: CallRel and LeaRel
/// across symbols, an Abs64 Imm64 site (code loads __rbt_functable), a .data
/// Abs64 slot (function table entry), the boot-info page contract and the
/// entry handoff. It prints on COM1:
///   "osimg: hello from rt_kernel_start" ... "OSIMG HELLO PASS" (or ... FAIL <n>)
module OsImg.TestModules

open System
open System.Collections.Generic
open System.Text
open OsImg.AotFile

type private Asm() =
    let code = ResizeArray<byte>()
    let labels = Dictionary<string, int>()
    let local = ResizeArray<int * int * string>() // pos, width, label
    let relocs = ResizeArray<TextReloc>()
    let syms = ResizeArray<string * int>()
    member _.Pos = code.Count
    member _.B([<ParamArray>] bs: byte[]) = code.AddRange bs
    member this.Sym(name: string) = syms.Add((name, this.Pos)); labels.[name] <- this.Pos
    member this.Label(name: string) = labels.[name] <- this.Pos
    /// Pad with int3 to a multiple of n.
    member this.AlignTo(n: int) = while this.Pos % n <> 0 do this.B 0xCCuy
    /// rel32 to a local label (last 4 bytes of the instruction just started).
    member this.Rel32Local(label: string) = local.Add((this.Pos, 4, label)); this.B(0uy, 0uy, 0uy, 0uy)
    member this.Rel8Local(label: string) = local.Add((this.Pos, 1, label)); this.B 0uy
    member this.Reloc(start: int, kind: RelocKind, site: SiteKind, sitePos: int, sym: string) =
        relocs.Add { Offset = start; SiteKind = site; SitePos = sitePos; Kind = kind; Symbol = sym; Addend = 0L }
    /// call sym (E8 rel32)
    member this.Call(sym: string) =
        let s = this.Pos
        this.B 0xE8uy
        this.Reloc(s, CallRel, LongBranch, this.Pos, sym)
        this.B(0uy, 0uy, 0uy, 0uy)
    /// lea rsi, [rip + sym]
    member this.LeaRsi(sym: string) =
        let s = this.Pos
        this.B(0x48uy, 0x8Duy, 0x35uy)
        this.Reloc(s, LeaRel, AddressOf, this.Pos, sym)
        this.B(0uy, 0uy, 0uy, 0uy)
    /// lea rdi, [rip + sym]
    member this.LeaRdi(sym: string) =
        let s = this.Pos
        this.B(0x48uy, 0x8Duy, 0x3Duy)
        this.Reloc(s, LeaRel, AddressOf, this.Pos, sym)
        this.B(0uy, 0uy, 0uy, 0uy)
    /// mov rax, imm64 = address of sym
    member this.MovRaxAbs(sym: string) =
        let s = this.Pos
        this.Reloc(s, Abs64, Imm64, s, sym)
        this.B(0x48uy, 0xB8uy)
        this.B(Array.zeroCreate 8)
    member _.Finish() =
        let bytes = code.ToArray()
        for pos, width, label in local do
            let rel = labels.[label] - (pos + width)
            if width = 1 then bytes.[pos] <- byte (sbyte rel)
            else BitConverter.TryWriteBytes(Span<byte>(bytes, pos, 4), rel) |> ignore
        let names = syms |> Seq.sortBy snd |> Seq.toArray
        let defs =
            names |> Array.mapi (fun i (n, off) ->
                let e = if i + 1 < names.Length then snd names.[i + 1] else bytes.Length
                n, off, e - off)
        bytes, defs, relocs.ToArray()

/// Entry symbol of the hello module (pass as --entry).
let helloEntry = "osimg_test.entry"

let hello () : AotModule =
    let a = Asm()
    // ---- rt_kernel_start(rdi = boot info, rsi = entry) ----
    a.Sym "rt_kernel_start"
    a.B 0xFAuy                          // cli
    a.B(0x48uy, 0x89uy, 0xFBuy)         // mov rbx, rdi
    a.B(0x49uy, 0x89uy, 0xF4uy)         // mov r12, rsi
    a.LeaRsi "osimg_test.msg_hello"
    a.Call "osimg_test.puts"
    // check 1: boot-info page present, version 3
    a.B(0xB1uy, 1uy)                    // mov cl, 1
    a.B(0x48uy, 0x85uy, 0xDBuy)         // test rbx, rbx
    a.B(0x0Fuy, 0x84uy); a.Rel32Local "fail"
    a.B(0x48uy, 0x83uy, 0x7Buy, 0x38uy, 0x03uy) // cmp qword [rbx+0x38], 3
    a.B(0x0Fuy, 0x85uy); a.Rel32Local "fail"
    // check 2: entry argument = boot info +0x68
    a.B(0xB1uy, 2uy)
    a.B(0x4Cuy, 0x3Buy, 0x63uy, 0x68uy) // cmp r12, [rbx+0x68]
    a.B(0x0Fuy, 0x85uy); a.Rel32Local "fail"
    // check 3: gctable <= gctable_end, image base below the text base
    a.B(0xB1uy, 3uy)
    a.B(0x48uy, 0x8Buy, 0x43uy, 0x70uy) // mov rax, [rbx+0x70]
    a.B(0x48uy, 0x3Buy, 0x43uy, 0x78uy) // cmp rax, [rbx+0x78]
    a.B(0x0Fuy, 0x87uy); a.Rel32Local "fail" // ja
    a.B(0x48uy, 0x8Buy, 0x83uy, 0x80uy, 0uy, 0uy, 0uy) // mov rax, [rbx+0x80]
    a.B(0x48uy, 0x3Buy, 0x43uy, 0x48uy) // cmp rax, [rbx+0x48]
    a.B(0x0Fuy, 0x83uy); a.Rel32Local "fail" // jae
    // check 4: function table slot 0 (Abs64 Imm64 + .data Abs64) -> returns 0x4F4B
    a.B(0xB1uy, 4uy)
    a.MovRaxAbs "__rbt_functable"
    a.B(0x51uy)                         // push rcx
    a.B(0xFFuy, 0x10uy)                 // call [rax]
    a.B(0x59uy)                         // pop rcx
    a.B(0x48uy, 0x3Duy, 0x4Buy, 0x4Fuy, 0uy, 0uy) // cmp rax, 0x4F4B
    a.B(0x0Fuy, 0x85uy); a.Rel32Local "fail"
    // check 5: memory map present
    a.B(0xB1uy, 5uy)
    a.B(0x48uy, 0x83uy, 0x7Buy, 0x58uy, 0x00uy) // cmp qword [rbx+0x58], 0
    a.B(0x0Fuy, 0x84uy); a.Rel32Local "fail"
    // check 6: boot window allocated (8 MiB default)
    a.B(0xB1uy, 6uy)
    a.B(0x48uy, 0x83uy, 0xBBuy, 0x90uy, 0uy, 0uy, 0uy, 0x00uy) // cmp qword [rbx+0x90], 0
    a.B(0x0Fuy, 0x84uy); a.Rel32Local "fail"
    a.B(0x48uy, 0x83uy, 0xBBuy, 0x98uy, 0uy, 0uy, 0uy, 0x00uy) // cmp qword [rbx+0x98], 0
    a.B(0x0Fuy, 0x84uy); a.Rel32Local "fail"
    // call the entry, then report
    a.B(0x41uy, 0xFFuy, 0xD4uy)         // call r12
    a.LeaRsi "osimg_test.msg_pass"
    a.Call "osimg_test.puts"
    a.Label "halt"
    a.B(0xFAuy, 0xF4uy)                 // cli; hlt
    a.B 0xEBuy; a.Rel8Local "halt"
    a.Label "fail"
    a.B(0x51uy)                         // push rcx (check number)
    a.LeaRsi "osimg_test.msg_fail"
    a.Call "osimg_test.puts"
    a.B(0x58uy)                         // pop rax
    a.B(0x04uy, 0x30uy)                 // add al, '0'
    a.B(0xBAuy, 0xF8uy, 0x03uy, 0uy, 0uy) // mov edx, 0x3f8
    a.B 0xEEuy                          // out dx, al
    a.B(0xB0uy, 0x0Auy, 0xEEuy)         // mov al, 10; out dx, al
    a.B 0xEBuy; a.Rel8Local "halt"
    // ---- puts(rsi = NUL-terminated string) -> COM1 ----
    a.Sym "osimg_test.puts"
    a.Label "puts_loop"
    a.B(0x0Fuy, 0xB6uy, 0x06uy)         // movzx eax, byte [rsi]
    a.B(0x84uy, 0xC0uy)                 // test al, al
    a.B 0x74uy; a.Rel8Local "puts_done"
    a.B(0xBAuy, 0xF8uy, 0x03uy, 0uy, 0uy) // mov edx, 0x3f8
    a.B 0xEEuy                          // out dx, al
    a.B(0x48uy, 0xFFuy, 0xC6uy)         // inc rsi
    a.B 0xEBuy; a.Rel8Local "puts_loop"
    a.Label "puts_done"
    a.B 0xC3uy
    // ---- function table target: returns 0x4F4B (Align 64: tests unit alignment) ----
    a.AlignTo 64
    a.Sym "osimg_test.ft_target"
    a.B(0xB8uy, 0x4Buy, 0x4Fuy, 0uy, 0uy) // mov eax, 0x4F4B
    a.B 0xC3uy
    // ---- the kernel entry ----
    a.Sym helloEntry
    a.LeaRsi "osimg_test.msg_entry"
    a.Call "osimg_test.puts"
    a.B 0xC3uy
    let text, defs, relocs = a.Finish()
    // .rodata strings
    let ro = ResizeArray<byte>()
    let roSyms = ResizeArray<SymbolDef>()
    for name, s in [ "osimg_test.msg_hello", "osimg: hello from rt_kernel_start\n"
                     "osimg_test.msg_entry", "osimg: entry called\n"
                     "osimg_test.msg_pass", "OSIMG HELLO PASS\n"
                     "osimg_test.msg_fail", "OSIMG HELLO FAIL " ] do
        let b = Encoding.ASCII.GetBytes(s + "\000")
        roSyms.Add { Name = name; Section = ".rodata"; Offset = ro.Count; Size = b.Length; IsExported = false; Align = 0 }
        ro.AddRange b
    { empty with
        Text = text
        TextAlign = 64
        Rodata = ro.ToArray()
        Data = Array.zeroCreate 8
        Symbols =
            [| for n, off, size in defs ->
                 { Name = n; Section = ".text"; Offset = off; Size = size
                   IsExported = (n = "rt_kernel_start" || n = helloEntry)
                   Align = (if n = "osimg_test.ft_target" then 64 else 0) }
               yield! roSyms
               yield { Name = "__rbt_functable"; Section = ".data"; Offset = 0; Size = 8; IsExported = true; Align = 0 } |]
        Relocations = relocs
        DataRelocations = [| { Section = ".data"; Offset = 0; Symbol = "osimg_test.ft_target"; Addend = 0L } |] }

/// rbt's RuntimeContext size (rbt IR/RuntimeContextLayout.fs ContextSize) and
/// the fields an entry-convention `<main>` loads (JitConvention.fs Context).
let rbtContextSize = 1584
let private ctxAllocPtr, ctxAllocEnd, ctxHeapBase = 0, 8, 48
let minirtHeapBytes = 65536

/// A stand-in for RB3's runtime: rt_kernel_start(bootInfo, entry) puts an rbt
/// context + a 64 KiB heap in .data, calls the entry-convention `<main>` with
/// arg0 = ctx and prints "OSIMG MINIRT PASS rax=<n>" (n in hex) when it returns.
/// rt_gc / rt_oom print "OSIMG MINIRT FAIL" and halt.
let minirt () : AotModule =
    let a = Asm()
    a.Sym "rt_kernel_start"
    a.B 0xFAuy                          // cli
    a.B(0x49uy, 0x89uy, 0xF4uy)         // mov r12, rsi (entry)
    a.B 0x53uy                          // push rbx: RSP = 0 mod 16 for the call below
    a.LeaRsi "minirt.msg_call"
    a.Call "minirt.puts"
    a.LeaRdi "minirt.ctx"
    // heapBase = ctx + ContextSize; AllocPtr = heapBase + 16 (offset 0 is null)
    a.B(0x48uy, 0x8Duy, 0x87uy); a.B(BitConverter.GetBytes(int32 rbtContextSize)) // lea rax, [rdi+size]
    a.B(0x48uy, 0x89uy, 0x47uy, byte ctxHeapBase)                                 // mov [rdi+48], rax
    a.B(0x48uy, 0x8Duy, 0x48uy, 0x10uy)                                           // lea rcx, [rax+16]
    a.B(0x48uy, 0x89uy, 0x4Fuy, byte ctxAllocPtr)                                 // mov [rdi+0], rcx
    a.B(0x48uy, 0x8Duy, 0x88uy); a.B(BitConverter.GetBytes(int32 minirtHeapBytes)) // lea rcx, [rax+heap]
    a.B(0x48uy, 0x89uy, 0x4Fuy, byte ctxAllocEnd)                                 // mov [rdi+8], rcx
    a.B(0x41uy, 0xFFuy, 0xD4uy)         // call r12
    a.B(0x48uy, 0x89uy, 0xC3uy)         // mov rbx, rax
    a.LeaRsi "minirt.msg_pass"
    a.Call "minirt.puts"
    // print rbx in hex (16 digits)
    a.B(0xB9uy, 16uy, 0uy, 0uy, 0uy)    // mov ecx, 16
    a.Label "hex"
    a.B(0x48uy, 0xC1uy, 0xC3uy, 4uy)    // rol rbx, 4
    a.B(0x89uy, 0xD8uy)                 // mov eax, ebx
    a.B(0x24uy, 0x0Fuy)                 // and al, 15
    a.B(0x3Cuy, 10uy)                   // cmp al, 10
    a.B 0x72uy; a.Rel8Local "digit"     // jb
    a.B(0x04uy, 39uy)                   // add al, 'a'-'0'-10
    a.Label "digit"
    a.B(0x04uy, 0x30uy)                 // add al, '0'
    a.B(0xBAuy, 0xF8uy, 0x03uy, 0uy, 0uy) // mov edx, 0x3f8
    a.B 0xEEuy                          // out dx, al
    a.B(0xFFuy, 0xC9uy)                 // dec ecx
    a.B 0x75uy; a.Rel8Local "hex"       // jnz
    a.B(0xB0uy, 0x0Auy, 0xEEuy)         // mov al, 10; out dx, al
    a.Label "halt"
    a.B(0xFAuy, 0xF4uy)
    a.B 0xEBuy; a.Rel8Local "halt"
    for name in [ "rt_gc"; "rt_oom" ] do
        a.Sym name
        a.LeaRsi "minirt.msg_fail"
        a.Call "minirt.puts"
        a.B 0xEBuy; a.Rel8Local "halt"
    a.Sym "minirt.puts"
    a.Label "puts_loop"
    a.B(0x0Fuy, 0xB6uy, 0x06uy)
    a.B(0x84uy, 0xC0uy)
    a.B 0x74uy; a.Rel8Local "puts_done"
    a.B(0xBAuy, 0xF8uy, 0x03uy, 0uy, 0uy)
    a.B 0xEEuy
    a.B(0x48uy, 0xFFuy, 0xC6uy)
    a.B 0xEBuy; a.Rel8Local "puts_loop"
    a.Label "puts_done"
    a.B 0xC3uy
    let text, defs, relocs = a.Finish()
    let ro = ResizeArray<byte>()
    let roSyms = ResizeArray<SymbolDef>()
    for name, s in [ "minirt.msg_call", "osimg: minirt calling the entry\n"
                     "minirt.msg_pass", "OSIMG MINIRT PASS rax="
                     "minirt.msg_fail", "OSIMG MINIRT FAIL (rt_gc/rt_oom called)\n" ] do
        let b = Encoding.ASCII.GetBytes(s + "\000")
        roSyms.Add { Name = name; Section = ".rodata"; Offset = ro.Count; Size = b.Length; IsExported = false; Align = 0 }
        ro.AddRange b
    let dataSize = rbtContextSize + minirtHeapBytes
    { empty with
        Text = text
        Rodata = ro.ToArray()
        Data = Array.zeroCreate dataSize
        Symbols =
            [| for n, off, size in defs ->
                 { Name = n; Section = ".text"; Offset = off; Size = size
                   IsExported = (n = "rt_kernel_start" || n = "rt_gc" || n = "rt_oom")
                   Align = 0 }
               yield! roSyms
               yield { Name = "minirt.ctx"; Section = ".data"; Offset = 0; Size = dataSize; IsExported = false; Align = 0 } |]
        Relocations = relocs }
