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
let private exerciseShell outer inner compact compactInner =
    let width, height = 1024, 768
    let stride = width * 4
    let page = Marshal.AllocHGlobal(4096 + stride * height)
    let pixels = page + 4096n
    let put offset (value: int) = Marshal.WriteInt32(page, offset, value)
    let send call op arg = CompositImage.invoke call (ShellWire.pack op arg)
    let epoch = 1700000000000L
    // Appearance specs travel as one length-prefixed string at the page start.
    let setAppearance call (spec: string) =
        let data = System.Text.Encoding.UTF8.GetBytes spec
        put 0 data.Length
        Marshal.Copy(data, 0, page + 4n, data.Length)
        send call ShellWire.SetAppearance (int64 page)
    let appearance call =
        put 0 -1
        expect "read appearance" 1 (int (send call ShellWire.ReadAppearance (int64 page)))
        let n = Marshal.ReadInt32(page, 0)
        if n <= 0 || n > ShellWire.MaxAppearanceBytes then failwithf "Bad appearance length %d" n
        let data = Array.zeroCreate<byte> n
        Marshal.Copy(page + 4n, data, 0, n)
        System.Text.Encoding.UTF8.GetString data
    // An empty spec sends nothing and leaves the classic panel's defaults.
    let start call w h spec =
        if spec <> "" then expect "initial appearance" 1 (int (setAppearance call spec))
        put 0 w
        put 4 h
        Marshal.WriteInt64(page, 8, epoch)
        for i = 16 to ShellWire.CatalogOffset - 1 do Marshal.WriteByte(page, i, 0uy)
        put ShellWire.CatalogOffset 2
        let mutable offset = ShellWire.CatalogOffset + 4
        for title in [ "Editor"; "Browser" ] do
            let data = System.Text.Encoding.UTF8.GetBytes title
            put offset data.Length
            Marshal.Copy(data, 0, page + nativeint (offset + 4), data.Length)
            offset <- ShellWire.nextString offset data.Length
        expect "shell start" 1 (int (send call ShellWire.Start (int64 page)))
    let drawOn call w h =
        Marshal.WriteInt64(page, 0, int64 pixels)
        put 8 stride
        put 12 w
        put 16 h
        put 20 0
        put 24 0
        put 28 w
        put 32 h
        put 36 1
        expect "shell frame" 1 (int (send call ShellWire.Blit (int64 page)))
    let draw () = drawOn outer width height
    let clear () = Marshal.Copy(Array.zeroCreate<byte> (stride * height), 0, pixels, stride * height)
    let pixel x y = Marshal.ReadInt32(pixels, y * stride + x * 4)
    let key call code = CompositImage.invoke call (CompositWire.request ShellWire.Key code 1)
    // The inner desktop alone opted in to Prism. Its header floats at y 12..51
    // with popups from y 60 (PanelCore), over a wallpaper only the host draws.
    let exercisePrism outerTop =
        let w, h = 720, 512
        clear ()
        draw ()
        let outerCorner = pixel 0 0
        expect "reduce motion" 1 (int (send inner ShellWire.SetReducedMotion 1L))
        send inner ShellWire.Tick (epoch + 1000L) |> ignore
        expect "reduced motion is still" 0 (int (send inner ShellWire.IsAnimating 0L))
        expect "classic desktop is still" 0 (int (send outer ShellWire.IsAnimating 0L))
        clear ()
        drawOn inner w h
        expect "transparent Prism corner" 0 (pixel 0 0)
        expect "no managed wallpaper" 0 (pixel (w / 2) (h - 1))
        let header = [| for y in 12 .. 51 do for x in 12 .. w - 13 -> pixel x y |]
        let painted = header |> Array.filter (fun p -> p <> 0)
        if painted.Length < header.Length / 2 then failwithf "Missing Prism header: %d pixels" painted.Length
        if (Array.distinct painted).Length < 8 then failwith "Prism header has no content"
        let reserved = int (send inner ShellWire.ReservedTop 0L)
        if reserved < 52 || reserved >= h then failwithf "Prism header is not reserved: %d" reserved
        expect "independent reserve" outerTop (int (send outer ShellWire.ReservedTop 0L))
        expect "closed Prism launcher" 0 (pixel 60 120)
        send inner ShellWire.Launcher 0L |> ignore
        compactInner ()
        clear ()
        drawOn inner w h
        if pixel 60 120 = 0 then failwith "Missing Prism launcher pixels"
        expect "outer launcher stays closed" 0 (int (key outer 18))
        expect "Prism search e" 1 (int (key inner 18))
        expect "Prism search d" 1 (int (key inner 32))
        expect "Prism pending launch" ShellWire.Pending (key inner 28 &&& ShellWire.Pending)
        expect "no outer command" 0L (send outer ShellWire.Poll 0L)
        expect "Prism launch" (ShellWire.pack ShellWire.Launch 0L) (send inner ShellWire.Poll 0L)
        expect "Prism launch consumed" 0L (send inner ShellWire.Poll 0L)
        expect "restore motion" 1 (int (send inner ShellWire.SetReducedMotion 0L))
        clear ()
        draw ()
        expect "outer theme unchanged" outerCorner (pixel 0 0)
    // Restyle the inner desktop live, from the host and then from its own
    // settings popup, while the outer one keeps its classic panel throughout.
    let exerciseAppearance outerTop =
        let w, h = 720, 512
        let frame call fw fh =
            clear ()
            drawOn call fw fh
            let copy = Array.zeroCreate<int> (width * height)
            Marshal.Copy(pixels, copy, 0, copy.Length)
            copy
        let outerFrame = frame outer width height
        let outerSpec = appearance outer
        let captured call = int (CompositImage.invoke call (CompositWire.request ShellWire.Captures (w / 2) (h - 1)))
        let hostSet spec expected =
            let reply = setAppearance inner spec
            expect "host appearance accepted" 1 (int reply)
            expect "host appearance repaints" ShellWire.Repaint (reply &&& ShellWire.Repaint)
            expect "host appearance is not echoed" 0L (reply &&& ShellWire.Pending)
            expect "host appearance queues nothing" 0L (send inner ShellWire.Poll 0L)
            expect "appearance round trip" expected (appearance inner)
            expect "repeated appearance is free" 1L (setAppearance inner spec)
            compactInner ()
            frame inner w h
        expect "Prism spec" "Prism" (appearance inner)
        let prism = frame inner w h
        let sumi = hostSet "sumi" "Sumi"
        let solstice = hostSet "Solstice" "Solstice"
        if prism = sumi || sumi = solstice || prism = solstice then failwith "Panel themes draw alike"
        for name, image in [ "Sumi", sumi; "Solstice", solstice ] do
            if (Array.distinct image).Length < 8 then failwithf "%s panel has no content" name
            expect (name + " leaves the wallpaper to the host") 0 image.[(h - 1) * width + w / 2]
        let mixed = hostSet "prism:sumi:solstice:prism:1:0:12" "p:s:l:p:1:0:12"
        if mixed = prism then failwith "Mixed panel ignored its own theme"
        for bad in [ "nonsense"; "prism:sumi:solstice:prism:1:0:12:9"; "prism::::2" ] do
            expect "malformed appearance" 0L (setAppearance inner bad)
        for length in [ -1; 0; ShellWire.MaxAppearanceBytes + 1 ] do
            put 0 length
            expect "appearance length out of range" 0L (send inner ShellWire.SetAppearance (int64 page))
        expect "rejected appearance changes nothing" "p:s:l:p:1:0:12" (appearance inner)
        // The launcher still works after live restyling: "ed" finds Editor.
        send inner ShellWire.Launcher 0L |> ignore
        if frame inner w h = mixed then failwith "Missing mixed launcher pixels"
        expect "mixed search e" 1 (int (key inner 18))
        expect "mixed search d" 1 (int (key inner 32))
        expect "mixed pending launch" ShellWire.Pending (key inner 28 &&& ShellWire.Pending)
        expect "mixed launch" (ShellWire.pack ShellWire.Launch 0L) (send inner ShellWire.Poll 0L)
        expect "mixed launch consumed" 0L (send inner ShellWire.Poll 0L)
        // A choice in the popup reaches only its own host, exactly once.
        hostSet "prism" "Prism" |> ignore
        expect "closed settings" 0 (captured inner)
        expect "toggle settings" 1 (int (send inner ShellWire.ToggleAppearance 0L))
        expect "open settings" 1 (captured inner)
        expect "outer settings stay closed" 0 (captured outer)
        expect "opening settings queues nothing" 0L (send inner ShellWire.Poll 0L)
        if frame inner w h = prism then failwith "Missing settings pixels"
        let step = key inner 106 // Right on the Preset row
        expect "user choice consumed" 1 (int step)
        expect "user choice pending" ShellWire.Pending (step &&& ShellWire.Pending)
        expect "user choice" (ShellWire.pack ShellWire.AppearanceChanged 0L) (send inner ShellWire.Poll 0L)
        expect "user choice reported once" 0L (send inner ShellWire.Poll 0L)
        expect "user choice applied" "Sumi" (appearance inner)
        expect "host echo is ignored" 1L (setAppearance inner "sumi")
        compactInner ()
        key inner 1 |> ignore // Escape
        expect "dismissed settings" 0 (captured inner)
        expect "no outer appearance command" 0L (send outer ShellWire.Poll 0L)
        expect "outer appearance unchanged" outerSpec (appearance outer)
        expect "outer reserve unchanged" outerTop (int (send outer ShellWire.ReservedTop 0L))
        if frame outer width height <> outerFrame then failwith "Outer panel changed with its sibling"
    try
        start outer width height ""
        start inner 720 512 "prism"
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
        expect "sibling keyboard isolation" 0 (int (key inner 28))
        expect "launcher search" 1 (int (key outer 48)) // b
        expect "pending launch" ShellWire.Pending (key outer 28 &&& ShellWire.Pending)
        compact ()
        expect "filtered launch" (ShellWire.pack ShellWire.Launch 1L) (send outer ShellWire.Poll 0L)
        expect "launch consumed" 0L (send outer ShellWire.Poll 0L)
        expect "no sibling command" 0L (send inner ShellWire.Poll 0L)
        exercisePrism top
        exerciseAppearance top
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
            let version = CompositWire.request CompositWire.SceneVersion 0 0
            expect "scene ABI" CompositWire.sceneAbi (outer version)
            SceneClient.beginFrame inner
            inner (CompositWire.request LoopWire.Bind 8 (LoopWire.Hosted ||| 1)) |> ignore
            let drain = inner (LoopWire.wake 8 32 false false)
            expect "nested drain" (int64 (LoopWire.Drain ||| (128 <<< 8) ||| (LoopWire.PlanWork <<< 16))) drain
            let work = inner (CompositWire.request LoopWire.Work 1 LoopWire.Dirty)
            expect "nested present" (int64 (LoopWire.Flush ||| (LoopWire.Checkpoint <<< 8) ||| (LoopWire.PlanWait <<< 16))) work
            let slot = LeaseClient.allocate outer
            let stale = LeaseClient.token outer slot
            LeaseClient.release outer slot
            expect "reuse" slot (LeaseClient.allocate outer)
            expect "new generation" -1 (LeaseClient.resolve outer stale)
            expect "independent lease" slot (LeaseClient.allocate inner)
            FrameClient.notify outer 10L FrameWire.Submitted |> ignore
            SceneClient.project outer 2 -1 1 101 100 101 100 DrawWire.Opaque
            let desktopFacts = CompositWire.Desktop ||| CompositWire.Framed
            let workArea = struct (4, 28, 1017, 736)
            let window actor action mode =
                SceneClient.planWindow actor action 2 mode desktopFacts 1025 768 workArea 0 0
            expect "maximize into work area" (struct (CompositWire.EndDrag ||| 2, 4, 28, 1017, 736))
                (window outer CompositWire.SnapMaximize 0)
            expect "tile odd remainder without replacing restore bounds" (struct (2, 512, 28, 509, 736))
                (window outer CompositWire.SnapRight 2)
            expect "marked guest needs visible frame" (struct (-1, 0, 0, 0, 0))
                (SceneClient.planOpen inner -1 (desktopFacts ||| CompositWire.Marked) 1025 768 workArea 0 0 0 0 1025 768)
            expect "scanout guest starts full" (struct (1, 0, 0, 1025, 768))
                (SceneClient.planOpen inner -1 desktopFacts 1025 768 workArea 0 0 0 0 1025 768)
            let lane actor offset width height =
                SceneClient.planOpen actor -1 desktopFacts 1600 900 (struct (4, 28, 1592, 868))
                    offset 0 96 96 width height
            lane outer 0 800 600 |> ignore
            expect "failed allocation leaves lanes untouched" (struct (0, 544, 96, 320, 200))
                (lane outer 448 320 200)
            lane outer 0 800 600 |> ignore
            SceneClient.opened outer |> ignore
            expect "wide primary leaves room for compact sibling" (struct (0, 1040, 96, 320, 200))
                (lane outer 448 320 200)
            expect "launch lanes are display local" (struct (0, 544, 96, 320, 200))
                (lane inner 448 320 200)
            let send op = CompositImage.invoke outer op
            send (SeatWire.request SeatWire.Sources 0 1) |> ignore
            send (SeatWire.screen 101 81) |> ignore
            send (SeatWire.request SeatWire.RelativeX 0 -7) |> ignore
            send (DeliveryWire.request DeliveryWire.Configure 2 false -17) |> ignore
            expect "outer still pending" true (SceneClient.pending outer)
            image.Release()
            exerciseShell outer inner collectOuter collectInner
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
            expect "independent frame across GC" false (SceneClient.pending inner)
            expect "pending after GC" 11999999L (FrameClient.poll outer 11L true)
            expect "independent presentation" 0L (FrameClient.poll inner 11L true)
            expect "outer opaque cutoff" 3L (SceneClient.paint outer 0 0 0 1 100 101)
            expect "inner uncovered" (CompositWire.background ||| 3L) (SceneClient.paint inner 0 0 0 1 100 101)
            expect "draw retained projection" (DrawWire.instruction DrawWire.Copy 2) (send (DrawWire.request DrawWire.Next 0 0))
            expect "independent drawing" (DrawWire.instruction DrawWire.Clear 0 ||| 0x1E2430L) (inner (DrawWire.request DrawWire.Next 0 0))
            expect "seat motion after shell and GC" (DrawWire.pair 43 40) (send (SeatWire.request SeatWire.Apply 0 0))
            let retry = DeliveryWire.request DeliveryWire.Retry 2 false 0
            expect "nested guest has no outer restore history" (struct (CompositWire.EndDrag, 4, 28, 1017, 736))
                (window inner CompositWire.SnapRestore 1)
            SceneClient.project outer 2 512 28 509 736 101 100 DrawWire.Opaque
            expect "restore across GC clamps old bounds" (struct (CompositWire.EndDrag, 4, 28, 101, 100))
                (window outer CompositWire.SnapRestore 2)
            expect "pending configure after GC" -17 (DeliveryWire.serial (send retry))
            expect "independent delivery" 0L (inner retry)
            expect "hidden front skipped" 6 (SceneClient.pick outer (255 - 4))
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
            CompositImage.remove outer 2
            expect "removal retires pending control" 0L (send retry)
            CompositImage.map outer 2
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
        let scratch = Marshal.AllocHGlobal 4096
        let w, h = 540, 380
        let fb = Marshal.AllocHGlobal (w * h * 4)
        try
            let disk = Array.init 64 (fun _ -> Array.zeroCreate<byte> 4096)
            let device: BlockClient.Device =
                { Capacity = int64 disk.Length; BlockSize = 4096; Writable = true; IsLive = fun () -> true
                  Read = fun i dst -> Array.blit disk.[int i] 0 dst 0 4096; Ok ()
                  Write = fun i src -> Array.blit src 0 disk.[int i] 0 4096; Ok ()
                  Flush = fun () -> Ok () }
            let event word failAt expected =
                let mutable result = call word
                let mutable requests = 0
                let mutable trace = ""
                while result > 1L do
                    requests <- requests + 1
                    if requests > 32 then failwith "excessive profile I/O"
                    let id = int result
                    let ok = requests <> failAt
                    match int (result >>> 32) with
                    | 2 ->
                        trace <- trace + "R"
                        if ok then Marshal.Copy(disk.[id], 0, scratch, 4096)
                    | 3 ->
                        trace <- trace + "W"
                        if ok then Marshal.Copy(scratch, disk.[id], 0, 4096)
                    | 4 when id = 0 -> trace <- trace + "F"
                    | _ -> failwithf "unexpected guest block request %x" result
                    result <- call (ShellWire.pack 4 (if ok then 1L else 0L))
                expect "ordered block requests" expected trace
                result
            // An empty version models a legacy host: zero length, +96 untouched.
            let initVersion (version: string) trace =
                let digest = System.Text.Encoding.ASCII.GetBytes "deadbeef1234"
                let release = System.Text.Encoding.ASCII.GetBytes version
                Marshal.WriteInt32(ctrl, 0, w)
                Marshal.WriteInt32(ctrl, 4, h)
                Marshal.WriteInt32(ctrl, 8, 1)
                Marshal.WriteInt32(ctrl, 12, disk.Length)
                Marshal.WriteInt32(ctrl, 16, release.Length)
                Marshal.WriteInt32(ctrl, 20, digest.Length)
                Marshal.Copy(digest, 0, ctrl + 24n, digest.Length)
                Marshal.WriteInt64(ctrl, 88, int64 scratch)
                Marshal.Copy(release, 0, ctrl + 96n, release.Length)
                event (ShellWire.pack 1 (int64 ctrl)) 0 trace
            let init trace = initVersion "" trace
            // Init and Paint share the control page, so rewrite every Paint input.
            let paint what =
                Marshal.WriteInt64(ctrl, 0, int64 fb)
                Marshal.WriteInt32(ctrl, 8, w * 4)
                Marshal.WriteInt32(ctrl, 12, w)
                Marshal.WriteInt32(ctrl, 16, h)
                expect what 1L (call (ShellWire.pack 2 (int64 ctrl)))
            expect "blank init" 1L (init "RR")
            paint "app paint"
            let mutable nonZero = 0
            for i = 0 to (w * h) - 1 do
                if Marshal.ReadInt32(fb, i * 4) <> 0 then nonZero <- nonZero + 1
            if nonZero < w * h / 2 then failwithf "Too few painted pixels: %d" nonZero
            let paintedValue () =
                expect "repaint" 1L (call (ShellWire.pack 2 (int64 ctrl)))
                let pixels = Array.zeroCreate<int> (w * 38)
                Marshal.Copy(fb + nativeint (w * 226 * 4), pixels, 0, pixels.Length)
                pixels
            let click x = ShellWire.pack 3 (int64 x ||| (310L <<< 16))
            let check n = expect "reopened counter" (Ok n) (ProfileDatabase.run device ProfileDatabase.Load)
            expect "first save" 1L (event (click 120) 0 "RRWFWFWF")
            check 1
            expect "failed write" 1L (event (click 120) 5 "RRRFW")
            check 1
            expect "failed data fence" 1L (event (click 120) 6 "RRRFWF")
            check 1
            let before = paintedValue ()
            expect "failed publication fence" 1L (event (click 120) 8 "RRRFWFWF")
            // The new root may already be visible on a warm remount. The UI
            // must not acknowledge that counter without a successful fence.
            check 2
            if before <> paintedValue () then failwith "displayed unconfirmed value"
            expect "retry after remount" 1L (event (click 120) 0 "RRRFWFWF")
            check 3
            if before = paintedValue () then failwith "did not display confirmed value"
            expect "external update" (Ok 73) (ProfileDatabase.run device (ProfileDatabase.Set 73))
            expect "fresh increment" 1L (event (click 120) 0 "RRRFWFWF")
            check 74
            // Same profile, counter, digest and generation: only the release
            // label may change the title rows (between card top and digest row).
            let header () =
                paint "header paint"
                let pixels = Array.zeroCreate<int> (w * 28)
                Marshal.Copy(fb + nativeint (w * 30 * 4), pixels, 0, pixels.Length)
                pixels
            let unversioned = header ()
            let release last = "2026.12.29-release.candidate.00" + last
            expect "maximum version length" 32 (release "2").Length
            expect "newer release init" 1L (initVersion (release "2") "RRR")
            let newer = header ()
            expect "rollback init" 1L (initVersion (release "1") "RRR")
            let older = header ()
            if newer = older then failwith "rollback did not change the displayed release"
            expect "upgrade init" 1L (initVersion (release "2") "RRR")
            if newer <> header () then failwith "upgrade did not restore the displayed release"
            expect "legacy host init" 1L (init "RRR")
            let legacy = header ()
            if legacy = newer || legacy = older then failwith "legacy Init kept a stale release"
            if legacy <> unversioned then failwith "legacy header changed"
            check 74
            expect "reopen" 1L (init "RRR")
            expect "reset" 1L (event (click 310) 0 "RRRFWFWF")
            check 0
            for i = 0 to 1 do disk.[i].[0] <- disk.[i].[0] ^^^ 1uy
            expect "reject corrupt profile" 0L (init "RR")
            printfn "AppPkg.rbo: linked=%d pixels=%d semispace=%d" valid.Layout.Size nonZero semispace
            printfn "PASS managed Notes: Paint, durable increment, failed I/O, shared profile, release label, reset, corruption"
        finally
            Marshal.FreeHGlobal scratch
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
