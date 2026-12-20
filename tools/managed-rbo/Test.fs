module ManagedRbo.Test

open System.Runtime.InteropServices
open Js.Runtime.NativeHostLayout
open Js.NativeHostBackend.NativeHeapHost
open ManagedRbo.Compile
open ManagedRbo.Image

let expect what expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" what expected actual

let withInstance (image: Image) run =
    image.Retain()
    try
        use heap = new NativeHeap(65536, permBytes = modules.Length * literalBytes)
        image.Initialize heap
        run heap
    finally
        image.Release()

let bind (heap: NativeHeap) provider =
    Marshal.WriteInt64(nativeint (heap.Read NativeHost.RootBase), 2 * 8, heap.Root provider)

let run folder =
    let image = Image(folder)
    let check (heap: NativeHeap) call provider input =
        let mask = if provider = 3 then 0x35L else 0x5AL
        let before, imported = heap.GcCount, heap.Root 2
        let result = image.Run(heap, input)
        expect "guest exception" 0L (heap.Read NativeHost.EntryThrew)
        expect "managed result" ((int64 call <<< 32) + (input ^^^ mask)) result
        expect "collections" (before + 3L) heap.GcCount
        if heap.Root 2 = imported then failwith "Import did not move"
        expect "moving import" (heap.Root provider) (heap.Root 2)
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
    | [| "export"; folder; directory |] ->
        let image = Image(folder)
        try image.Export directory
        finally image.Release()
    | _ -> failwith "Use tools/managed-rbo/run.sh"
    0
