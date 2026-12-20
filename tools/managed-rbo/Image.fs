// Linux x64 host for trusted, locally produced modules. Keep each .text intact:
// intra-module branches may have been resolved before writing the RBO.
module ManagedRbo.Image

open System
open System.IO
open System.Runtime.InteropServices
open Js.Asm.AotObject
open Js.Native.AotFrontDoor
open Js.NativeHostBackend
open Js.NativeHostBackend.NativeHeapHost
open ManagedRbo.Compile

[<DllImport("libc", SetLastError=true)>]
extern nativeint private mmap(nativeint addr, unativeint length, int prot, int flags, int fd, int64 offset)
[<DllImport("libc", SetLastError=true)>]
extern int private mprotect(nativeint addr, unativeint length, int prot)
[<DllImport("libc", SetLastError=true)>]
extern int private munmap(nativeint addr, unativeint length)
[<DllImport("libc")>]
extern nativeint private memcpy(nativeint dst, nativeint src, unativeint length)

let private check result =
    if result <> 0 then raise (ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()))

let private readModules folder =
    let guests = Array.init modules.Length (fun id -> readModule (File.ReadAllBytes(artifact folder id)))
    let stubs =
        Stubs.compileAot [ "rt_closure_entry", Stubs.closureEntry (Stubs.Symbol FunctionTableSymbol)
                           "rt_gc", Stubs.gcGlue (Stubs.Symbol "rt_gc_collect")
                           "rt_oom", Stubs.oomStub ]
    let runtime = runtimeBuiltinsForAll (defaultOptions [] "main") (stubs :: Array.toList guests) |> Option.get
    Array.append guests [| stubs; runtime |]

let private symbol (m: AotModule) name = m.Symbols |> Array.find (fun s -> s.Name = name)

let private layout (objects: AotModule[]) =
    let mutable size = 0
    let reserve alignment n =
        let offset = (size + alignment - 1) / alignment * alignment
        size <- offset + n
        offset
    let text = objects |> Array.map (fun m -> reserve 16 m.Text.Length)
    let table = reserve Environment.SystemPageSize (modules.Length * functions * 8)
    let rodata = objects |> Array.map (fun m -> reserve 16 m.Rodata.Length)
    text, table, rodata, reserve Environment.SystemPageSize 0

let private load (objects: AotModule[]) (text: int[]) table (rodata: int[]) (baseAddr: nativeint) =
    let at (offset: int) = baseAddr + nativeint offset
    let local i (s: SymbolDef) =
        match s.Section with
        | ".text" -> at (text.[i] + s.Offset)
        | ".rodata" -> at (rodata.[i] + s.Offset)
        | _ -> failwithf "Unsupported shared writable symbol: %s" s.Name
    // Never publish a guest's symbols into another guest's namespace. In
    // particular, the two policy objects can have identical private labels.
    let exports = Collections.Generic.Dictionary<string, nativeint>()
    exports.Add(FunctionTableSymbol, at table)
    for i in modules.Length .. objects.Length - 1 do
        for s in objects.[i].Symbols do
            if s.IsExported then exports.Add(s.Name, local i s)
    for i = 0 to objects.Length - 1 do
        let m = objects.[i]
        let resolve name =
            if name = FunctionTableSymbol then at table
            else
                match m.Symbols |> Array.tryFind (fun s -> s.Name = name) with
                | Some s -> local i s
                | None -> exports.[name]
        let masm = Js.Asm.Masm.forTarget m.Arch
        let start = at text.[i]
        for r in m.Relocations do
            let target = int64 (resolve r.Symbol) + r.Addend
            masm.PatchSite(m.Text, 0, r.Site, int64 start + int64 r.Site.Pos, target)
        Marshal.Copy(m.Text, 0, start, m.Text.Length)
        Marshal.Copy(m.Rodata, 0, at rodata.[i], m.Rodata.Length)
        // Only the compiler's function table is admitted from .data. The
        // absolute slots are immutable, not the per-heap import bindings.
        for r in m.DataRelocations do
            let t = symbol m FunctionTableSymbol
            let slot = r.Offset - t.Offset
            if r.Section <> ".data" || i >= modules.Length || slot < 0 || slot % 8 <> 0 || slot + 8 > min t.Size (functions * 8) then
                failwithf "Bad function table relocation: %A" r
            Marshal.WriteInt64(at (table + i * functions * 8 + slot), int64 (resolve r.Symbol) + r.Addend)
    exports.["rt_closure_entry"]

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Initializer = delegate of nativeint -> int64
// NativeHostBackend.Stubs.ClosureRecord, borrowed only for the duration of entry.
[<Struct; StructLayout(LayoutKind.Sequential)>]
type EntryRecord = { Context: int64; RootIndex: int64 }

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Entry = delegate of byref<EntryRecord> * int64 * int64 -> int64

// The owner keeps a reference during loading. Each live instance retains this
// same mapping until after its heap and all its callable roots have gone away.
type Image(folder: string) =
    let objects = readModules folder
    let text, table, rodata, length = layout objects
    let address = mmap(0n, unativeint length, 3, 0x22, -1, 0L) // anonymous private RW
    do if address = -1n then check -1
    let entry, initializers =
        try
            let addr = load objects text table rodata address
            check (mprotect(address, unativeint table, 5)) // RX
            check (mprotect(address + nativeint table, unativeint (length - table), 1)) // R
            let init = Array.init modules.Length (fun i ->
                let blob = symbol objects.[i] HeapLiteralsSymbol
                let main = symbol objects.[i] EntrySymbol
                let fn = Marshal.GetDelegateForFunctionPointer<Initializer>(address + nativeint (text.[i] + main.Offset))
                fn, address + nativeint (rodata.[i] + blob.Offset), unativeint blob.Size)
            Marshal.GetDelegateForFunctionPointer<Entry>(addr), init
        with _ ->
            check (munmap(address, unativeint length))
            reraise ()
    let mutable refs = 1
    member _.Retain() =
        if refs = 0 then invalidOp "Image already released"
        refs <- refs + 1
    member _.Release() =
        if refs = 0 then invalidOp "Image already released"
        refs <- refs - 1
        if refs = 0 then check (munmap(address, unativeint length))
    member _.References = refs
    // RBM1 is a host link product, never a compiler contract. Preserve RIP
    // displacements; serialize table targets as offsets, not host pointers.
    member _.Export(directory: string) =
        let patches =
            [| for i = 0 to objects.Length - 1 do
                   for r in objects.[i].Relocations do
                       if r.Kind = Abs64 then
                           if r.Site.Kind <> Js.Asm.BackendInterface.SiteKind.Imm64 then failwith "Expected x64 immediate"
                           yield text.[i] + r.Site.Pos + 2 |] |> Array.sort
        let patchStart = 64 + length + modules.Length * literalBytes
        let bytes = Array.zeroCreate<byte> (patchStart + 4 * patches.Length)
        let put i (value: int) = System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i, 4), value)
        let relative (p: int64) =
            let offset = p - int64 address
            if offset < 0L || offset >= int64 table then failwith "Non-code table target"
            int offset
        put 0 0x314D4252
        put 4 bytes.Length
        put 8 length
        put 12 table
        put 16 (functions * modules.Length)
        put 20 (relative (int64 (Marshal.GetFunctionPointerForDelegate entry)))
        Marshal.Copy(address, bytes, 64, length)
        put 40 patches.Length
        for i = 0 to patches.Length - 1 do
            let pos = patches.[i]
            let offset = Marshal.ReadInt64(address, pos) - int64 address
            if offset < 0L || offset >= int64 length then failwith "Absolute target outside image"
            put (patchStart + 4 * i) pos
            put (64 + pos) (int offset)
            put (68 + pos) 0
        for i = 0 to functions * modules.Length - 1 do
            let pos = table + 8 * i
            let ptr = Marshal.ReadInt64(address, pos)
            if ptr <> 0L then
                put (64 + pos) (relative ptr + 1)
                put (68 + pos) 0
        for i = 0 to modules.Length - 1 do
            let _, src, size = initializers.[i]
            put (24 + i * 4) (text.[i] + (symbol objects.[i] EntrySymbol).Offset)
            Marshal.Copy(src, bytes, 64 + length + i * literalBytes, int size)
        if bytes.Length > 65536 then failwith "Managed image exceeds root object limit"
        use output = new FileStream(Path.Combine(directory, "managed.0"), FileMode.CreateNew)
        output.Write bytes
        printfn "RBM1: %d bytes" bytes.Length
    member _.Run(heap: NativeHeap, value) =
        let mutable record = { Context = heap.Context; RootIndex = 0L }
        entry.Invoke(&record, value, 0L)
    member _.CodeAddress(heap: NativeHeap, slot) =
        let closure = heap.HeapBase + heap.Root slot
        let offset = Marshal.ReadInt32(nativeint (closure + Js.IR.LowerToLowIR.ClosureLayout.FuncIdxOffset)) &&& ~~~7
        Marshal.ReadInt64(address, table + offset)
    member _.Initialize(heap: NativeHeap) =
        // Native Cheney walks the compiler's linked bitmap frames and the root
        // table; this runtime does not need a global RBTGCTB1 PC registry.
        for i = 0 to initializers.Length - 1 do
            let init, src, length = initializers.[i]
            memcpy(nativeint (heap.HeapBase + literalOffset i), src, length) |> ignore
            init.Invoke(nativeint heap.Context) |> ignore
            // <main> is the outer native entry, not a nested closure call.
            heap.Write(Js.IR.JitConvention.Context.EntryRBP, 0L)
