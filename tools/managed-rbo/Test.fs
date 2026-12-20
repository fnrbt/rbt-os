module ManagedRbo.Test

open System.Runtime.InteropServices
open Js.Runtime.NativeHostLayout
open Js.NativeHostBackend.NativeHeapHost
open ManagedRbo.Compile
open ManagedRbo.Image
open Js.Asm.AotObject
open ManagedLink

let expect what expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" what expected actual

let withInstance (image: Image) run =
    image.Retain()
    try
        use heap = new NativeHeap(65536, permBytes = guestCount * literalBytes)
        image.Initialize heap
        Marshal.WriteInt64(nativeint (heap.Read NativeHost.RootBase), 8, heap.Root stdlibRoot)
        run heap
    finally
        image.Release()

let bind (heap: NativeHeap) provider =
    Marshal.WriteInt64(nativeint (heap.Read NativeHost.RootBase), 2 * 8, heap.Root provider)

let rejectInvalid (inputs: byte[][]) =
    let reject what id bytes =
        let altered = Array.copy inputs
        altered.[id] <- bytes
        match prepare altered with
        | None -> ()
        | Some plan ->
            let address = Marshal.AllocHGlobal plan.Layout.Size
            try
                if link plan (int64 address) (int64 address) then failwithf "Accepted %s" what
            finally Marshal.FreeHGlobal address
    let app = readModule inputs.[0]
    let bad reason m = reject reason 0 (writeModule m)
    let change name f =
        app.Relocations |> Array.map (fun r -> if r.Symbol = name then f r else r)
    reject "truncated map" 0 inputs.[0].[0..inputs.[0].Length-2]
    reject "wrong module range" 2 inputs.[3]
    let old = readModule inputs.[1]
    let symbols = old.Symbols |> Array.map (fun s ->
        if s.Name = identity 1 then { s with Name = "__managed_v1_1" } else s)
    reject "incompatible stdlib publication slot" 1 (writeModule { old with Symbols = symbols })
    reject "missing entry stubs" guestCount inputs.[guestCount+1]
    bad "unresolved import" { app with Relocations = change "gc_collect" (fun r -> { r with Symbol = "not_exported" }) }
    bad "sibling guest export" { app with Relocations = change "gc_collect" (fun r -> { r with Symbol = identity 1 }) }
    bad "out-of-range table address" { app with Relocations = change "__rbt_functable" (fun r -> { r with Addend = 8L }) }
    let truncated = change "__rbt_functable" (fun r ->
        { r with Offset = app.Text.Length-9; Site = { r.Site with Pos = app.Text.Length-9 } })
    bad "truncated imm64" { app with Relocations = truncated }
    let slot = app.DataRelocations.[0]
    bad "duplicate function slot" { app with DataRelocations = [|slot; slot|] }
    bad "slot into statics" { app with DataRelocations = [|{slot with Offset = 8}|] }
    bad "nonlocal function slot" { app with DataRelocations = [|{slot with Symbol = "rt_gc"}|] }
    bad "missing GC map" { app with GcTable = [||] }
    let call = app.Relocations |> Array.find (fun r -> r.Symbol = "gc_collect")
    let maps = app.GcTable |> Array.map (fun g ->
        { g with Safepoints = g.Safepoints |> Array.filter (fun s -> s.CodeOffset <> call.Site.Pos + 4) })
    bad "unmapped collector call" { app with GcTable = maps }
    let damaged = Array.copy app.GcTable
    damaged.[0] <- { damaged.[0] with CodeSize = app.Text.Length + 1 }
    bad "GC range outside text" { app with GcTable = damaged }

let run folder =
    let inputs = readObjects folder
    rejectInvalid inputs
    let image = Image(inputs)
    let check (heap: NativeHeap) call provider input =
        let mask = if provider = 3 then 0x35L else 0x5AL
        let before, imported = heap.GcCount, heap.Root 2
        let result = image.Run(heap, input)
        expect "guest exception" 0L (heap.Read NativeHost.EntryThrew)
        expect "managed result" ((int64 call <<< 32) + (input ^^^ mask)) result
        expect "collections" (before + 3L) heap.GcCount
        if heap.Root 2 = imported then failwith "Import did not move"
        expect "moving import" (heap.Root provider) (heap.Root 2)
        expect "moving stdlib" (heap.Root stdlibRoot) (heap.Root 1)
    withInstance image (fun b ->
        withInstance image (fun a ->
            image.Release() // no loader reference remains
            expect "live image references" 2 image.References
            if a.HeapBase = b.HeapBase then failwith "Heaps alias"
            bind a 3
            bind b 4
            expect "stdlib address" (image.CodeAddress(a, 1)) (image.CodeAddress(b, 1))
            if image.CodeAddress(a, 2) = image.CodeAddress(b, 2) then failwith "Policy target alias"
            for i in 1 .. 12 do
                let input = int64 i * 0x1020304L
                check a i 3 input
                check b i 4 input
            bind b 3
            bind a 4
            check b 13 3 -1729L
            check a 13 4 17L
            printfn "shared stdlib: A gc=%d B gc=%d, private bindings and counters OK" a.GcCount b.GcCount)
        expect "surviving image reference" 1 image.References
        check b 14 3 2026L
        printfn "survivor B gc=%d after releasing A" b.GcCount)
    expect "image released" 0 image.References
    printfn "PASS managed RBO"

[<EntryPoint>]
let main args =
    match args with
    | [| "emit"; folder; stdlib; id |] -> emit folder stdlib (int id)
    | [| "run"; folder |] -> run folder
    | [| "emit-scene"; output |] -> emitScene output
    | [| "link-scene"; vm; rbo; output |] -> linkScene vm rbo output
    | [| "runtime"; folder |] -> emitRuntime folder
    | _ -> failwith "Use tools/managed-rbo/run.sh"
    0
