// Linux x64 harness for the guest linker, plus Dinah's ELF staging adapter.
module ManagedRbo.Image

open System
open System.IO
open System.Runtime.InteropServices
open Js.Asm.AotObject
open Js.Native.AotFrontDoor
open Js.NativeHostBackend
open Js.NativeHostBackend.NativeHeapHost
open ManagedRbo.Compile
open ManagedLink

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

// Select the needed builtins, but emit their unresolved relocations. No guest
// code, absolute addresses or function slots are patched during provisioning.
let private support (guests: AotModule[]) =
    let stubs =
        Stubs.compileAot [ "rt_closure_entry", Stubs.closureEntry (Stubs.Symbol FunctionTableSymbol)
                           "rt_gc", Stubs.gcGlue (Stubs.Symbol "rt_gc_collect")
                           "rt_oom", Stubs.oomStub ]
    let runtime = runtimeBuiltinsForAll (defaultOptions [] "main") (stubs :: Array.toList guests) |> Option.get
    [| writeModule stubs; writeModule runtime |]

let readObjects folder = Array.init names.Length (fun i -> File.ReadAllBytes(artifact folder i))

let emitRuntime folder =
    let guests = Array.init guestCount (fun i -> readModule (File.ReadAllBytes(artifact folder i)))
    support guests |> Array.iteri (fun i bytes -> File.WriteAllBytes(artifact folder (guestCount + i), bytes))

let appPkgMagic = 0x31504252 // "RBP1"

let emitApp output sources =
    let guest = appPkg sources
    let objects = Array.append [| writeModule guest |] (support [| guest |])
    let size = 16 + Array.sumBy Array.length objects
    if size > singleBytes then failwithf "App package bundle (%d bytes) exceeds %d bytes" size singleBytes
    use file = File.Open(output, FileMode.Create)
    use writer = new BinaryWriter(file)
    writer.Write appPkgMagic
    for bytes in objects do writer.Write bytes.Length
    for bytes in objects do writer.Write bytes
    printfn "AppPkg.rbo: %d bytes" size

let emitCompositor output sources =
    let guest = compositor sources
    let objects = Array.append [| writeModule guest |] (support [| guest |])
    let size = 16 + Array.sumBy Array.length objects
    if size > CompositImage.maxBytes then failwithf "Compositor bundle (%d bytes) exceeds %d bytes" size CompositImage.maxBytes
    use file = File.Open(output, FileMode.CreateNew)
    use writer = new BinaryWriter(file)
    writer.Write CompositImage.magic
    for bytes in objects do writer.Write bytes.Length
    for bytes in objects do writer.Write bytes
    printfn "Composit.rbo: %d bytes" size

let private planFor inputs =
    match prepare inputs with
    | Some plan -> plan
    | None -> failwith "Rejected managed RBO layout"

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Initializer = delegate of nativeint -> int64
// NativeHostBackend.Stubs.ClosureRecord, borrowed only for the duration of entry.
[<Struct; StructLayout(LayoutKind.Sequential)>]
type EntryRecord = { Context: int64; RootIndex: int64 }

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Entry = delegate of byref<EntryRecord> * int64 * int64 -> int64

// Link the trusted library into Dinah's RX mapping. Each exec receives its
// own zero-filled RW window, not a snapshot of a running host heap.
let linkScene vmFile rboFile output =
    let vm = File.ReadAllBytes vmFile
    let word pos = BitConverter.ToInt64(vm, pos)
    let rx, rw = 64, 120 // native/image.dinah: ELF64, two LOADs and GNU_STACK
    let code = word (rx + 16)
    let data = word (rw + 16)
    if word 32 <> int64 rx || BitConverter.ToUInt16(vm, 54) <> 56us ||
       word rx <> 0x500000001L || word (rx + 8) <> 0L || word (rx + 32) <> vm.LongLength ||
       word (rx + 40) <> vm.LongLength || word rw <> 0x600000001L || word (rw + 32) <> 0L ||
       code <> 0x8000400000L || data <> 0x8010000000L then failwith "Unexpected Dinah ELF layout"
    let guest = File.ReadAllBytes rboFile
    let plan = planFor (Array.append [| guest |] (support [| readModule guest |]))
    let image = plan.Layout
    let offset = (vm.Length + 4095) &&& ~~~4095
    let writable = offset + image.Size
    // scene-platform.dinah uses the first words of the header page for
    // ClosureRecord, initializer, entry and initialized flag. No VM roots.
    let reserve = 0x100000L
    let start = data - reserve
    let w = Js.Runtime.NativeHostLayout.NativeHeapWindow.layout start 4096L (int64 literalBytes) 262144L
    if w.End + 8L > data || code + int64 writable > start then failwith "Dinah scene layout"
    let header = int (w.PermEnd - start)
    let elf = Array.zeroCreate<byte> (writable + header)
    Buffer.BlockCopy(vm, 0, elf, 0, vm.Length)
    let put pos n = Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(elf.AsSpan(pos, 8), n)
    put (rx + 32) (int64 writable)
    put (rx + 40) (int64 writable)
    put (rw + 8) (int64 writable)
    put (rw + 16) start
    put (rw + 24) start
    put (rw + 32) (int64 header)
    put (rw + 40) (word (rw + 40) + reserve)
    let pin = GCHandle.Alloc(elf, GCHandleType.Pinned)
    try
        let baseAddr = code + int64 offset
        let dest = pin.AddrOfPinnedObject()
        if not (link plan baseAddr (int64 dest + int64 offset)) then failwith "Rejected scene relocations"
        put writable w.Context
        put (writable + 16) (baseAddr + int64 image.Initializers.[0])
        put (writable + 24) (baseAddr + int64 image.Entry)
        // initWindow writes relative to Context; all embedded pointers must
        // still name guest addresses, including the single strong root.
        initWindow { w with Context = int64 dest + int64 writable + w.Context - start } w.End w.End 0 w.End 1
        Buffer.BlockCopy(elf, offset + image.Literals, elf, writable + int (w.PermStart - start), literalBytes)
    finally
        pin.Free()
    use file = new FileStream(output, FileMode.CreateNew)
    file.Write elf

// The owner keeps a reference during loading. Each live instance retains this
// same mapping until after its heap and all its callable roots have gone away.
type Image(plan: Plan) =
    let layout = plan.Layout
    let length = unativeint layout.Size
    let address = mmap(0n, length, 3, 0x22, -1, 0L) // anonymous private RW
    do if address = -1n then check -1
    let entry, initializers =
        try
            if not (link plan (int64 address) (int64 address)) then failwith "Rejected managed RBO relocations"
            let table = layout.Table
            check (mprotect(address, unativeint table, 5)) // RX
            check (mprotect(address + nativeint table, unativeint (layout.Size - table), 1)) // R
            let init = layout.Initializers |> Array.map (fun offset ->
                Marshal.GetDelegateForFunctionPointer<Initializer>(address + nativeint offset))
            Marshal.GetDelegateForFunctionPointer<Entry>(address + nativeint layout.Entry), init
        with _ ->
            check (munmap(address, length))
            reraise ()
    let mutable refs = 1
    new(inputs: byte[][]) = Image(planFor inputs)
    member _.Retain() =
        if refs = 0 then invalidOp "Image already released"
        refs <- refs + 1
    member _.Release() =
        if refs = 0 then invalidOp "Image already released"
        refs <- refs - 1
        if refs = 0 then check (munmap(address, length))
    member _.References = refs
    member _.Run(heap: NativeHeap, value) =
        let mutable record = { Context = heap.Context; RootIndex = 0L }
        entry.Invoke(&record, value, 0L)
    member _.CodeAddress(heap: NativeHeap, slot) =
        let closure = heap.HeapBase + heap.Root slot
        let offset = Marshal.ReadInt32(nativeint (closure + Js.IR.LowerToLowIR.ClosureLayout.FuncIdxOffset)) &&& ~~~7
        Marshal.ReadInt64(address, layout.Table + offset)
    member _.Initialize(heap: NativeHeap) =
        memcpy(nativeint (heap.HeapBase + literalOffset 0), address + nativeint layout.Literals,
               unativeint layout.LiteralSize) |> ignore
        for init in initializers do
            init.Invoke(nativeint heap.Context) |> ignore
            if heap.Read Js.Runtime.NativeHostLayout.NativeHost.EntryThrew <> 0L then failwith "Managed initializer threw"
            // <main> is the outer native entry, not a nested closure call.
            heap.Write(Js.IR.JitConvention.Context.EntryRBP, 0L)
