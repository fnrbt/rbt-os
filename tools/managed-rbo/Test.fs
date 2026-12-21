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

// Drive the real guest through the same transient, unshared control page
// that the OS uses. Only the XRGB destination and command words escape.
let private exerciseShell outer inner compact =
    let width, height = 1024, 768
    let stride = width * 4
    let page = Marshal.AllocHGlobal(4096 + stride * height)
    let pixels = page + 4096n
    let put offset (value: int) = Marshal.WriteInt32(page, offset, value)
    let send call op arg = CompositImage.shell call (ShellWire.pack op arg)
    let start call w h =
        put 0 w
        put 4 h
        Marshal.WriteInt64(page, 8, 1700000000000L)
        for i = 16 to ShellWire.CatalogOffset - 1 do Marshal.WriteByte(page, i, 0uy)
        put ShellWire.CatalogOffset 2
        let mutable offset = ShellWire.CatalogOffset + 4
        for title in [ "Editor"; "Browser" ] do
            let data = System.Text.Encoding.UTF8.GetBytes title
            put offset data.Length
            Marshal.Copy(data, 0, page + nativeint (offset + 4), data.Length)
            offset <- ShellWire.nextString offset data.Length
        expect "shell start" 1 (int (send call ShellWire.Start (int64 page)))
    let draw () =
        Marshal.WriteInt64(page, 0, int64 pixels)
        put 8 stride
        put 12 width
        put 16 height
        put 20 0
        put 24 0
        put 28 width
        put 32 height
        put 36 1
        expect "shell frame" 1 (int (send outer ShellWire.Blit (int64 page)))
    try
        start outer width height
        start inner 720 512
        let top = int (send outer ShellWire.ReservedTop 0L)
        if top <= 0 || top >= height then failwithf "Invalid panel height %d" top
        let menu = stride * (top + 24) + 24 * 4
        Marshal.WriteInt32(pixels, 0, 0)
        Marshal.WriteInt32(pixels, menu, 0)
        draw ()
        if Marshal.ReadInt32(pixels) = 0 then failwith "Missing panel pixels"
        expect "transparent desktop" 0 (Marshal.ReadInt32(pixels, menu))
        send outer ShellWire.Launcher 0L |> ignore
        compact ()
        draw ()
        if Marshal.ReadInt32(pixels, menu) = 0 then failwith "Missing launcher pixels"
        let key call code = CompositImage.shell call (CompositWire.request ShellWire.Key code 1)
        expect "sibling keyboard isolation" 0 (int (key inner 28))
        expect "launcher search" 1 (int (key outer 48)) // b
        expect "pending launch" ShellWire.Pending (key outer 28 &&& ShellWire.Pending)
        compact ()
        expect "filtered launch" (ShellWire.pack ShellWire.Launch 1L) (send outer ShellWire.Poll 0L)
        expect "launch consumed" 0L (send outer ShellWire.Poll 0L)
        expect "no sibling command" 0L (send inner ShellWire.Poll 0L)
        expect "toggle help" 1 (int (send outer ShellWire.Help 0L))
        draw ()
        compact ()
        expect "dismiss help" 1 (int (key outer 1))
        for call in [ inner; outer ] do
            expect "dispose shell" 1 (int (send call ShellWire.Dispose 0L))
    finally
        Marshal.FreeHGlobal page

let runCompositor file =
    let bytes = System.IO.File.ReadAllBytes file
    let valid =
        match CompositImage.plan bytes with
        | Some plan -> plan
        | None -> failwith "Rejected Composit.rbo"
    // A guest on the same root slot is not interchangeable with another
    // interface. The provider rejects it before any initializers execute.
    let lengths = Array.init 3 (fun i -> Rbo.wordAt bytes (4 + i * 4))
    match prepareSingle (identity 0) bytes 16 lengths with
    | None -> ()
    | Some _ -> failwith "Compositor accepted as generic managed application"
    bytes.[4] <- bytes.[4] ^^^ 1uy
    if (CompositImage.plan bytes).IsSome then failwith "Accepted inconsistent RMC1 object lengths"
    // Keep the total valid but move one byte from the first object to the
    // second. No parser may borrow that byte from the adjacent object.
    let length i value = System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(System.Span<byte>(bytes, 4 + i * 4, 4), value)
    length 0 (lengths.[0] - 1)
    length 1 (lengths.[1] + 1)
    if (CompositImage.plan bytes).IsSome then failwith "Accepted overlapping object reads"
    length 0 lengths.[0]
    length 1 lengths.[1]
    let image = Image(valid)
    let mutable largestLive = 0L
    let desktop run =
        image.Retain()
        try
            use heap = new NativeHeap(CompositImage.semispace, permBytes = valid.Layout.LiteralSize)
            image.Initialize heap
            if heap.Root 0 = 0L then failwith "Missing compositor entry"
            let call word =
                let result = image.Run(heap, word)
                expect "server exception" 0L (heap.Read NativeHost.EntryThrew)
                result
            let compact () =
                let before, root = heap.GcCount, heap.Root 0
                let live = call (CompositWire.request CompositWire.Collect 0 0)
                largestLive <- max largestLive live
                expect "collection" (before + 1L) heap.GcCount
                if live <= 0L || root = heap.Root 0 then failwith "Server root did not move"
            run call compact (image.CodeAddress(heap, 0)) heap
        finally image.Release()
    desktop (fun outer collectOuter code _ ->
        desktop (fun inner collectInner innerCode heap ->
            expect "shared code" code innerCode
            image.Release()
            exerciseShell outer inner collectOuter
            for sid = 0 to CompositWire.capacity - 1 do CompositImage.map outer sid
            CompositImage.raiseWindow outer 2
            CompositImage.focus outer 2 |> ignore
            CompositImage.moveToWorkspace outer 7 1
            CompositImage.selectWorkspace inner 3 |> ignore
            CompositImage.map inner 2
            CompositImage.focus inner 2 |> ignore
            let first = CompositImage.place outer 1024 768
            collectOuter ()
            collectInner ()
            expect "nested placement" first (CompositImage.place inner 1024 768)
            let next = CompositImage.place outer 1024 768
            if next = first then failwith "Placement cursor reset"
            expect "placement retained" next (CompositImage.place inner 1024 768)
            expect "focus retained" 2 (CompositImage.focused outer)
            expect "stack retained" 2 (CompositImage.item outer 0)
            expect "unfiltered front" 2 (CompositImage.top outer 255)
            expect "hidden and masked skipped" 5 (CompositImage.replacement outer 2 (255 - 64))
            expect "remote assignment" 1 (CompositImage.workspaceOf outer 7)
            expect "inner workspace" 3 (CompositImage.workspace inner)
            expect "inner surface" 3 (CompositImage.workspaceOf inner 2)
            // Reuse a surface ID in a non-default workspace through allocator
            // slow paths as well as explicit collections. Keep a sibling live.
            let before = heap.GcCount
            let mutable n = 0
            while heap.GcCount = before && n < 262144 do
                n <- n + 1
                CompositImage.map inner 5
                CompositImage.remove inner 5
            if heap.GcCount <= before then failwith "Allocation pressure did not collect"
            expect "live sibling after churn" 2 (CompositImage.top inner 255)
            CompositImage.remove inner 2
            expect "nested removal" 0 (CompositImage.count inner))
        expect "surviving desktop" 1 image.References
        collectOuter ()
        expect "isolated stack" CompositWire.capacity (CompositImage.count outer)
        expect "workspace switch" true (CompositImage.selectWorkspace outer 1)
        expect "visibility" false (CompositImage.isVisible outer 2)
        expect "restored surface" 7 (CompositImage.top outer 255)
        CompositImage.remove outer 7
        CompositImage.focus outer -1 |> ignore
        expect "no focus" -1 (CompositImage.focused outer)
        expect "empty workspace" -1 (CompositImage.top outer 255))
    expect "compositor released" 0 image.References
    printfn "Composit.rbo: linked=%d max sampled live=%d semispace=%d" valid.Layout.Size largestLive CompositImage.semispace
    printfn "PASS managed compositor: shared code, independent moving heaps, Wisp panel, launcher, workspace and focus transitions"

let runApp file =
    let bytes = System.IO.File.ReadAllBytes file
    let magic = Rbo.wordAt bytes 0
    if bytes.Length < 16 || magic <> appPkgMagic then failwith "Bad RBP1 magic"
    let lengths = Array.init 3 (fun i -> Rbo.wordAt bytes (4 + i * 4))
    let valid =
        match prepareSingle appPkgEntry bytes 16 lengths with
        | Some plan -> plan
        | None -> failwith "Rejected AppPkg.rbo"
    let image = Image(valid)
    let semispace = 8 * 1024 * 1024
    try
        use heap = new NativeHeap(semispace, permBytes = valid.Layout.LiteralSize)
        image.Initialize heap
        if heap.Root 0 = 0L then failwith "Missing app package entry"
        let call word =
            let result = image.Run(heap, word)
            expect "app exception" 0L (heap.Read NativeHost.EntryThrew)
            result
        let ctrl = Marshal.AllocHGlobal 4096
        let w, h = 540, 380
        let fb = Marshal.AllocHGlobal (w * h * 4)
        try
            let digest = System.Text.Encoding.ASCII.GetBytes "deadbeef1234"
            Marshal.WriteInt32(ctrl, 0, w)
            Marshal.WriteInt32(ctrl, 4, h)
            Marshal.WriteInt32(ctrl, 8, 1)
            Marshal.WriteInt32(ctrl, 12, 4)
            Marshal.WriteInt32(ctrl, 16, 0)
            Marshal.WriteInt32(ctrl, 20, digest.Length)
            Marshal.Copy(digest, 0, ctrl + 24n, digest.Length)
            expect "app init" 1L (call (ShellWire.pack 1 (int64 ctrl)))
            Marshal.WriteInt64(ctrl, 0, int64 fb)
            Marshal.WriteInt32(ctrl, 8, w * 4)
            Marshal.WriteInt32(ctrl, 12, w)
            Marshal.WriteInt32(ctrl, 16, h)
            expect "app paint" 1L (call (ShellWire.pack 2 (int64 ctrl)))
            let mutable nonZero = 0
            for i = 0 to (w * h) - 1 do
                if Marshal.ReadInt32(fb, i * 4) <> 0 then nonZero <- nonZero + 1
            if nonZero < w * h / 2 then failwithf "Too few painted pixels: %d" nonZero
            // Click [+1 Save to Blocks] at (120, 310)
            let clickPayload = int64 120 ||| (int64 310 <<< 16)
            expect "app click +1" ((1L <<< 32) ||| 1L) (call (ShellWire.pack 3 clickPayload))
            printfn "AppPkg.rbo: linked=%d pixels=%d semispace=%d" valid.Layout.Size nonZero semispace
            printfn "PASS managed app package: Init, Paint, Click(+1 -> 1)"
        finally
            Marshal.FreeHGlobal fb
            Marshal.FreeHGlobal ctrl
    finally
        image.Release()
    expect "app released" 0 image.References

[<EntryPoint>]
let main args =
    match args with
    | [| "emit"; folder; stdlib; id |] -> emit folder stdlib (int id)
    | [| "run"; folder |] -> run folder
    | [| "emit-scene"; output |] -> emitScene output
    | [| "link-scene"; vm; rbo; output |] -> linkScene vm rbo output
    | [| "runtime"; folder |] -> emitRuntime folder
    | _ when args.Length > 2 && args.[0] = "emit-compositor" -> emitCompositor args.[1] (List.ofArray args.[2..])
    | [| "run-compositor"; file |] -> runCompositor file
    | _ when args.Length > 2 && args.[0] = "emit-app" -> emitApp args.[1] (List.ofArray args.[2..])
    | [| "run-app"; file |] -> runApp file
    | _ -> failwith "Use tools/managed-rbo/run.sh"
    0
