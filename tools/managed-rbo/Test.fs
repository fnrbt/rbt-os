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

let private interFaces () =
    let read name = System.IO.File.ReadAllBytes("../../assets/fonts/" + name)
    read "Inter-Regular.ttf", read "Inter-SemiBold.ttf"

// Send one face chunk through a loaned 4096-byte page.
let private sendFace op (page: nativeint) (call: int64 -> int64) role total offset count (data: byte[]) first length =
    [ role; total; offset; count ] |> List.iteri (fun i value -> Marshal.WriteInt32(page, i * 4, value))
    Marshal.Copy(data, first, page + nativeint ShellWire.FaceHeaderBytes, length)
    let reply = int (call (ShellWire.pack op (int64 page)))
    // The loan is over: a guest that kept the address would now read this.
    Marshal.Copy(Array.create 4096 0xA5uy, 0, page, 4096)
    reply

let private offerFaces op page call faces =
    ShellWire.offerFaces faces (fun role (data: byte[]) offset count ->
        sendFace op page call role data.Length offset count data offset count)

// Offer typefaces through ShellWire.offerFaces, the sender the OS uses. `fresh`
// runs its argument on a new guest heap; `render` starts that guest and returns
// a frame. Guests that adopt no faces must draw exactly as without the op.
let private exerciseFaces what op (fresh: ((int64 -> int64) -> (unit -> unit) -> int[]) -> int[])
                          (render: (int64 -> int64) -> (unit -> unit) -> int[]) =
    let regular, bold = interFaces ()
    let page = Marshal.AllocHGlobal 4096
    try
        let send = sendFace op page
        let offer = offerFaces op page
        let inter = Some (regular, bold)
        let chunk = ShellWire.FaceChunkBytes
        let first call = send call 0 regular.Length 0 chunk regular 0 chunk
        let plain = fresh render
        let adopted =
            fresh (fun call compact ->
                expect (what + " adopts Inter") true (offer call inter)
                compact ()
                expect (what + " refuses a repeated offer") false (offer call inter)
                let frame = render call compact
                expect (what + " refuses faces once started") false (offer call inter)
                frame)
        if adopted = plain then failwithf "%s ignored the delivered faces" what
        let fallsBack case prepare =
            let frame = fresh (fun call compact -> prepare call; compact (); render call compact)
            if frame <> plain then failwithf "%s: %s changed the embedded typeface" what case
        let refuses case faces =
            fallsBack case (fun call -> expect (what + ": " + case) false (offer call faces))
        refuses "no faces" None
        refuses "empty face" (Some (regular, [||]))
        refuses "oversized face" (Some (regular, Array.zeroCreate (ShellWire.MaxFaceBytes + 1)))
        refuses "truncated regular" (Some (Array.sub regular 0 (regular.Length / 2), bold))
        refuses "truncated semibold" (Some (regular, Array.sub bold 0 (bold.Length / 2)))
        // Valid tables, but every cmap record points just below 2^31.
        let hostile = Array.copy bold
        let be16 at = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(System.ReadOnlySpan<byte>(hostile, at, 2)) |> int
        let be32 at = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(System.ReadOnlySpan<byte>(hostile, at, 4))
        let cmap = Seq.init (be16 4) (fun i -> 12 + i * 16) |> Seq.find (fun at -> be32 at = 0x636D6170) |> fun at -> be32 (at + 8)
        for i = 0 to be16 (cmap + 2) - 1 do
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(System.Span<byte>(hostile, cmap + 8 + i * 8, 4), 0x7FFFFFF8 - cmap)
        refuses "hostile cmap" (Some (regular, hostile))
        fallsBack "unfinished offer" (fun call -> expect "first chunk" ShellWire.FaceMore (first call))
        fallsBack "bad chunk headers" (fun call ->
            for role, total, offset, count in
                [ 1, bold.Length, 0, chunk; 2, bold.Length, 0, chunk; -1, bold.Length, 0, chunk
                  0, 0, 0, 0; 0, -1, 0, -1; 0, ShellWire.MaxFaceBytes + 1, 0, chunk
                  0, regular.Length, 0, 0; 0, regular.Length, 0, chunk + 1; 0, regular.Length, 0, -1
                  0, regular.Length, chunk, chunk; 0, regular.Length, -1, chunk ] do
                expect (sprintf "%s chunk %d %d %d %d" what role total offset count) ShellWire.FaceRefused
                    (send call role total offset count regular 0 chunk))
        // A gap or a changed length ends an offer, but a new one can follow.
        let retried =
            fresh (fun call compact ->
                expect "first chunk" ShellWire.FaceMore (first call)
                expect "gap" ShellWire.FaceRefused (send call 0 regular.Length (2 * chunk) chunk regular (2 * chunk) chunk)
                expect "first chunk again" ShellWire.FaceMore (first call)
                expect "changed length" ShellWire.FaceRefused (send call 0 (regular.Length - 1) chunk chunk regular chunk chunk)
                expect (what + " adopts a new offer") true (offer call inter)
                render call compact)
        if retried <> adopted then failwithf "%s: a refused chunk affected the next offer" what
        // The optional code face. Neither guest draws with it, so whatever becomes
        // of it, the frame must be the one that the Inter pair alone produces.
        let mono = System.IO.File.ReadAllBytes "../../assets/fonts/JetBrainsMono-Regular.ttf"
        let chunksOf (data: byte[]) = (data.Length + chunk - 1) / chunk
        if chunksOf mono < 3 then failwith "Code face is too short for the chunk cases"
        let monoRole = ShellWire.FaceMonoRole
        // Whether the host reports adoption, and how many chunks it lent. `answer`
        // sees the chunk's number and the guest's reply, and gives the host's view.
        let offerMonoVia answer call face =
            let sent = ref 0
            let took =
                ShellWire.offerMono face (fun role (data: byte[]) offset count ->
                    sent.Value <- sent.Value + 1
                    answer sent.Value (send call role data.Length offset count data offset count))
            took, sent.Value
        let offerMono call face = offerMonoVia (fun _ reply -> reply) call face
        let monoChunk call total offset = send call monoRole total offset chunk mono offset chunk
        let adoptsMono call = expect (what + " adopts the code face") (true, chunksOf mono) (offerMono call (Some mono))
        let keepsPair case prepare =
            let frame =
                fresh (fun call compact ->
                    expect (what + " adopts Inter before " + case) true (offer call inter)
                    prepare call
                    compact ()
                    render call compact)
            if frame <> adopted then failwithf "%s: %s changed the adopted Inter pair" what case
        fallsBack "code face without UI faces" (fun call ->
            expect (what + " refuses a code face alone") (false, 1) (offerMono call (Some mono)))
        // A code face inside the UI offer ends that offer, but both can follow.
        let reordered =
            fresh (fun call compact ->
                expect "first chunk before code face" ShellWire.FaceMore (first call)
                expect (what + " refuses an early code face") (false, 1) (offerMono call (Some mono))
                expect "UI offer ended" ShellWire.FaceRefused (send call 0 regular.Length chunk chunk regular chunk chunk)
                expect (what + " adopts Inter after an early code face") true (offer call inter)
                adoptsMono call
                compact ()
                render call compact)
        if reordered <> adopted then failwithf "%s: an early code face affected the next offers" what
        keepsPair "absent code face" (fun call ->
            expect (what + ": absent code face") (false, 0) (offerMono call None))
        keepsPair "oversized code face" (fun call ->
            let oversized = Array.zeroCreate<byte> (ShellWire.MaxFaceBytes + 1)
            expect (what + ": oversized code face") (false, 0) (offerMono call (Some oversized))
            // The guest enforces the bound too, whatever its host admits.
            expect "oversized code face header" ShellWire.FaceRefused (monoChunk call oversized.Length 0))
        keepsPair "gap in code face" (fun call ->
            expect "first code chunk" ShellWire.FaceMore (monoChunk call mono.Length 0)
            expect "code face gap" ShellWire.FaceRefused (monoChunk call mono.Length (2 * chunk))
            expect "partial code face dropped" ShellWire.FaceRefused (monoChunk call mono.Length chunk))
        keepsPair "changed code face length" (fun call ->
            expect "first code chunk" ShellWire.FaceMore (monoChunk call mono.Length 0)
            expect "code face length" ShellWire.FaceRefused (monoChunk call (mono.Length - 1) chunk)
            expect "partial code face dropped" ShellWire.FaceRefused (monoChunk call mono.Length chunk))
        keepsPair "interrupted code face" (fun call ->
            expect "first code chunk" ShellWire.FaceMore (monoChunk call mono.Length 0)
            expect "second code chunk" ShellWire.FaceMore (monoChunk call mono.Length chunk))
        // A sound but proportional font is refused only once it is complete.
        let refusesProportional call =
            expect (what + ": proportional code face") (false, chunksOf regular) (offerMono call (Some regular))
        keepsPair "proportional code face" refusesProportional
        keepsPair "code face after a refused one" (fun call ->
            refusesProportional call
            adoptsMono call)
        // Ready before the last chunk is a protocol error: the host stops there and
        // reports no adoption, leaving the guest with an unfinished offer.
        for stop in [ 1; chunksOf mono - 1 ] do
            keepsPair (sprintf "early Ready on code chunk %d" stop) (fun call ->
                let answer sent reply =
                    expect "code chunk before early Ready" ShellWire.FaceMore reply
                    if sent = stop then ShellWire.FaceReady else reply
                expect (what + ": early Ready") (false, stop) (offerMonoVia answer call (Some mono)))
        let withMono =
            fresh (fun call compact ->
                expect (what + " adopts Inter before a code face") true (offer call inter)
                adoptsMono call
                expect (what + " refuses a second code face") (false, 1) (offerMono call (Some mono))
                compact ()
                expect (what + " refuses a second code face after a collection") (false, 1) (offerMono call (Some mono))
                expect (what + " refuses UI faces after a code face") false (offer call inter)
                let frame = render call compact
                expect (what + " refuses a code face once started") (false, 1) (offerMono call (Some mono))
                frame)
        if withMono <> adopted then failwithf "%s: the code face changed the adopted Inter pair" what
    finally
        Marshal.FreeHGlobal page

// A full-size classic desktop with its launcher open, drawn again after a collection.
let private shellFrameAt w h (call: int64 -> int64) (compact: unit -> unit) =
    let stride = w * 4
    let size = 4096 + stride * h
    let page = Marshal.AllocHGlobal size
    let pixels = page + 4096n
    let zero = Array.zeroCreate<byte> size
    let put offset (value: int) = Marshal.WriteInt32(page, offset, value)
    let send op arg = int (call (ShellWire.pack op arg))
    try
        Marshal.Copy(zero, 0, page, size)
        put 0 w
        put 4 h
        Marshal.WriteInt64(page, 8, 1700000000000L)
        put ShellWire.CatalogOffset 1
        let title = "Editor"B
        put (ShellWire.CatalogOffset + 4) title.Length
        Marshal.Copy(title, 0, page + nativeint (ShellWire.CatalogOffset + 8), title.Length)
        expect "start with faces" 1 (send ShellWire.Start (int64 page))
        send ShellWire.Launcher 0L |> ignore
        let draw () =
            Marshal.Copy(zero, 0, page, size)
            Marshal.WriteInt64(page, 0, int64 pixels)
            [ 8, stride; 12, w; 16, h; 28, w; 32, h; 36, 1 ] |> List.iter (fun (offset, value) -> put offset value)
            expect "frame with faces" 1 (send ShellWire.Blit (int64 page))
        draw ()
        compact ()
        draw ()
        let frame = Array.zeroCreate<int> (w * h)
        Marshal.Copy(pixels, frame, 0, frame.Length)
        frame
    finally
        Marshal.FreeHGlobal page

let private shellFrame call compact = shellFrameAt 1024 768 call compact

// The largest viewport on a fresh heap, after the query that precedes Start.
let private exerciseViewport (call: int64 -> int64) (compact: unit -> unit) =
    let query w h = call (CompositWire.request ShellWire.SupportsViewport w h)
    let maxW, maxH = ShellWire.MaxViewportWidth, ShellWire.MaxViewportHeight
    for w, h in [ 960, 600; 1216, 800; 1280, 600; 960, 800; maxW, maxH ] do
        expect (sprintf "supports %dx%d" w h) 1L (query w h)
    for w, h in [ 0, 0; 959, 600; 960, 599; maxW + 1, maxH; maxW, maxH + 1; -1, maxH; maxW, -1
                  System.Int32.MinValue, maxH; System.Int32.MaxValue, maxH; maxW, 0x7FFFFF ] do
        expect (sprintf "refuses %dx%d" w h) 0L (query w h)
    expect "negotiated viewport" (struct (maxW, maxH)) (ShellWire.negotiateViewport call maxW maxH)
    let frame = shellFrameAt maxW maxH call compact
    if not (Array.exists ((<>) 0) frame) then failwith "Missing pixels at the largest viewport"
    expect "no viewport query after start" 0L (query maxW maxH)
    frame

// The largest viewport again, with both Inter faces admitted before Start.
let private exerciseViewportFaces (plain: int[]) (call: int64 -> int64) (compact: unit -> unit) =
    let page = Marshal.AllocHGlobal 4096
    try expect "largest viewport adopts Inter" true (offerFaces ShellWire.Face page call (Some (interFaces ())))
    finally Marshal.FreeHGlobal page
    let frame = shellFrameAt ShellWire.MaxViewportWidth ShellWire.MaxViewportHeight call compact
    if frame = plain then failwith "Largest viewport ignored the delivered faces"

// A small desktop drawn at two dates. Only a panel with a wall clock may depend on
// the date. `fresh` runs its argument on a new guest heap.
let private exerciseWallClock (fresh: ((int64 -> int64) -> unit) -> unit) =
    let w, h = 720, 320
    let stride = w * 4
    let size = 4096 + stride * h
    let page = Marshal.AllocHGlobal size
    let zero = Array.zeroCreate<byte> size
    let put offset (value: int) = Marshal.WriteInt32(page, offset, value)
    let first = 1700000000000L
    let second = first + 40L * 86400000L + 5L * 3600000L // another day, month and hour
    let start (call: int64 -> int64) (spec: string) =
        if spec <> "" then
            let data = System.Text.Encoding.UTF8.GetBytes spec
            put 0 data.Length
            Marshal.Copy(data, 0, page + 4n, data.Length)
            expect "clock desktop theme" 1 (int (call (ShellWire.pack ShellWire.SetAppearance (int64 page))))
        Marshal.Copy(zero, 0, page, size)
        put 0 w
        put 4 h
        Marshal.WriteInt64(page, 8, first)
        expect "clock desktop start" 1 (int (call (ShellWire.pack ShellWire.Start (int64 page))))
    let frameAt (call: int64 -> int64) (time: int64) =
        call (ShellWire.pack ShellWire.Tick time) |> ignore
        Marshal.Copy(zero, 0, page, size)
        Marshal.WriteInt64(page, 0, int64 (page + 4096n))
        [ 8, stride; 12, w; 16, h; 28, w; 32, h; 36, 1 ] |> List.iter (fun (offset, value) -> put offset value)
        expect "clock desktop frame" 1 (int (call (ShellWire.pack ShellWire.Blit (int64 page))))
        let frame = Array.zeroCreate<int> (w * h)
        Marshal.Copy(page + 4096n, frame, 0, frame.Length)
        frame
    let press (call: int64 -> int64) x y = call (CompositWire.request ShellWire.Press x y) |> ignore
    let captured (call: int64 -> int64) = int (call (CompositWire.request ShellWire.Captures (w / 2) (h - 1)))
    try
        for name, spec in [ "classic", ""; "Prism", "prism" ] do
            let clocked = ref (Array.empty<int>)
            let bounds = ref (0, 0, 0, 0)
            fresh (fun call ->
                start call spec
                let before = frameAt call first
                let after = frameAt call second
                let changed = [| 0 .. before.Length - 1 |] |> Array.filter (fun i -> before.[i] <> after.[i])
                if changed.Length = 0 then failwithf "%s clock ignored the date" name
                let xs = changed |> Array.map (fun i -> i % w)
                let ys = changed |> Array.map (fun i -> i / w)
                let x0, y0, x1, y1 = Array.min xs, Array.min ys, Array.max xs, Array.max ys
                clocked.Value <- before
                bounds.Value <- (x0, y0, x1, y1)
                expect (name + " calendar starts closed") 0 (captured call)
                press call ((x0 + x1) / 2) ((y0 + y1) / 2)
                expect (name + " clock opens the calendar") 1 (captured call))
            fresh (fun call ->
                expect "no wall clock" 1 (int (call (ShellWire.pack ShellWire.NoWallClock 0L)))
                start call spec
                expect "clock grant is fixed at start" 0 (int (call (ShellWire.pack ShellWire.NoWallClock 0L)))
                let before = frameAt call first
                if before = clocked.Value then failwithf "%s panel kept its clock" name
                if frameAt call second <> before then failwithf "%s panel shows a date without a clock" name
                // The other controls close up into the space that the clock had.
                let x0, y0, x1, y1 = bounds.Value
                let gap = [| for y in y0 .. y1 do for x in x0 .. x1 -> before.[y * w + x] |]
                if (Array.distinct gap).Length < 2 then failwithf "%s panel left a gap for its clock" name
                // Whatever is there now, pressing it must not bring up a calendar.
                press call ((x0 + x1) / 2) ((y0 + y1) / 2)
                if frameAt call first <> frameAt call second then failwithf "%s opened a calendar without a clock" name
                // The denial ends with its desktop.
                expect "dispose clockless desktop" 1 (int (call (ShellWire.pack ShellWire.Dispose 0L)))
                start call spec
                if frameAt call first = before then failwithf "%s clock did not return after dispose" name)
    finally
        Marshal.FreeHGlobal page

// The input source menu of a nested desktop as GuestDesktop runs it: 960x600 and no
// wall clock. Positions are found by comparing frames, so no layout is fixed here.
let private exerciseSources (fresh: ((int64 -> int64) -> (unit -> unit) -> unit) -> unit) =
    let w, h = ShellWire.ViewportWidth, ShellWire.ViewportHeight
    let stride = w * 4
    let size = 4096 + stride * h
    let page = Marshal.AllocHGlobal size
    let zero = Array.zeroCreate<byte> size
    let put offset (value: int) = Marshal.WriteInt32(page, offset, value)
    let send (call: int64 -> int64) op arg = call (ShellWire.pack op arg)
    let poll call = send call ShellWire.Poll 0L
    let setSource call id = int (send call ShellWire.SetSource id)
    let captured (call: int64 -> int64) = int (call (CompositWire.request ShellWire.Captures (w / 2) (h - 1)))
    let key (call: int64 -> int64) code down = call (CompositWire.request ShellWire.Key code down)
    // `source` below zero is a host that never offers one.
    let start call (spec: string) source =
        if spec <> "" then
            let data = System.Text.Encoding.UTF8.GetBytes spec
            put 0 data.Length
            Marshal.Copy(data, 0, page + 4n, data.Length)
            expect "source desktop theme" 1 (int (send call ShellWire.SetAppearance (int64 page)))
        if source >= 0 then expect "source offered" 1 (setSource call (int64 source))
        expect "source desktop has no wall clock" 1 (int (send call ShellWire.NoWallClock 0L))
        Marshal.Copy(zero, 0, page, size)
        put 0 w
        put 4 h
        Marshal.WriteInt64(page, 8, 1000L)
        expect "source desktop start" 1 (int (send call ShellWire.Start (int64 page)))
    let tick call = int (send call ShellWire.Tick 1000L)
    let frame call =
        tick call |> ignore
        Marshal.Copy(zero, 0, page, size)
        Marshal.WriteInt64(page, 0, int64 (page + 4096n))
        [ 8, stride; 12, w; 16, h; 28, w; 32, h; 36, 1 ] |> List.iter (fun (offset, value) -> put offset value)
        expect "source desktop frame" 1 (int (send call ShellWire.Blit (int64 page)))
        let copy = Array.zeroCreate<int> (w * h)
        Marshal.Copy(page + 4096n, copy, 0, copy.Length)
        copy
    // Bounds of the pixels at or below row `top` that differ.
    let changed what top (a: int[]) (b: int[]) =
        let at = [| top * w .. w * h - 1 |] |> Array.filter (fun i -> a.[i] <> b.[i])
        if at.Length = 0 then failwithf "%s changed no pixels" what
        let xs, ys = at |> Array.map (fun i -> i % w), at |> Array.map (fun i -> i / w)
        Array.min xs, Array.min ys, Array.max xs, Array.max ys
    let press (call: int64 -> int64) x y = call (CompositWire.request ShellWire.Press x y)
    let click call x y =
        let reply = press call x y
        call (CompositWire.request ShellWire.Release x y) |> ignore
        reply
    // What the host decides: only a user's act may choose, and only a real source.
    let chosen = ShellWire.pack ShellWire.SelectSource
    let pressed = CompositWire.request ShellWire.Press 700 100
    let keyed = CompositWire.request ShellWire.Key 28 1
    for id in 0 .. ShellWire.SourceCount - 1 do
        for request in [ pressed; keyed ] do
            expect "host accepts a choice" id (ShellWire.selectedSource request (chosen (int64 id)))
        for request in [ CompositWire.request ShellWire.Key 28 0; CompositWire.request ShellWire.Move 700 100
                         ShellWire.pack ShellWire.Tick 1000L; ShellWire.pack ShellWire.SetSource 1L ] do
            expect "host refuses a choice without an act" -1 (ShellWire.selectedSource request (chosen (int64 id)))
    // The last ones are valid in their low 32 bits alone.
    let outOfRange = [ -1L; 5L; 0x7FFFFFFFL; 0x100000000L; 0x80000000000003L ]
    for id in outOfRange do
        expect "host refuses an unknown source" -1 (ShellWire.selectedSource pressed (chosen id))
    try
        for name, spec in [ "classic", ""; "Prism", "prism::::1:0:12"; "Spine", "prism::spine::1:0:12" ] do
            let expect what expected actual = expect (name + ": " + what) expected actual
            let without = ref (Array.empty<int>)
            fresh (fun call _ ->
                for id in outOfRange do expect "unknown source offers nothing" 0 (setSource call id)
                start call spec -1
                without.Value <- frame call
                expect "no source after start" 0 (setSource call 1L)
                if frame call <> without.Value then failwithf "%s: a refused source changed the panel" name)
            fresh (fun call compact ->
                start call spec 0
                let us = frame call
                if us = without.Value then failwithf "%s: missing source button" name
                expect "source change" 1 (setSource call 3L)
                expect "source change repaints" 1 (tick call)
                expect "host source is not echoed" 0L (poll call)
                let x0, y0, x1, y1 = changed "Source" 0 us (frame call)
                let reserved = int (send call ShellWire.ReservedTop 0L)
                if y1 >= reserved then failwithf "%s: source label outside the panel" name
                for id in outOfRange do expect "unknown source" 0 (setSource call id)
                expect "source restored" 1 (setSource call 0L)
                if frame call <> us then failwithf "%s: source label did not follow the host" name
                // Real clicks from here on. Opening the menu asks for nothing.
                let openMenu () =
                    expect "menu starts closed" 0 (captured call)
                    click call ((x0 + x1) / 2) ((y0 + y1) / 2) |> ignore
                    expect "menu open" 1 (captured call)
                    expect "opening chooses nothing" 0L (poll call)
                openMenu ()
                let opened = frame call
                let left, top, right, bottom = changed "Menu" reserved us opened
                if left < w / 2 || top < reserved || right >= w || bottom >= h - 1 || right - left >= 312 then
                    failwithf "%s: menu out of bounds: %d,%d %d,%d" name left top right bottom
                // Down moves the highlight by one row, which shows where the rows are.
                expect "Down is taken" 1 (int (key call 108 1))
                expect "Down release is taken" 1 (int (key call 108 0))
                let _, rowsTop, _, rowsEnd = changed "Highlight" reserved opened (frame call)
                let gap = 3
                let rowHeight = (rowsEnd - rowsTop + 1 - gap) / 2
                let rowX = (left + right) / 2
                let rowY row = rowsTop + rowHeight / 2 + row * (rowsEnd - rowsTop + 1 + gap) / 2
                if rowHeight < 16 || rowY 4 + rowHeight / 2 > bottom then
                    failwithf "%s: rows out of the menu: height %d from %d" name rowHeight rowsTop
                expect "Up is taken" 1 (int (key call 103 1))
                if frame call <> opened then failwithf "%s: Up did not undo Down" name
                // Text typed over the menu goes nowhere, nor do its releases.
                expect "typing is taken" 1 (int (key call 30 1))
                expect "moving chooses nothing" 0L (poll call)
                // Up from the first row wraps to the last, which Enter chooses once.
                key call 103 1 |> ignore
                let enter = key call 28 1
                expect "Enter pending" ShellWire.Pending (enter &&& ShellWire.Pending)
                expect "Enter chooses" (ShellWire.pack ShellWire.SelectSource 4L) (poll call)
                expect "Enter chooses once" 0L (poll call)
                expect "Enter closes the menu" 0 (captured call)
                expect "Enter repeat is taken" 1 (int (key call 28 1))
                expect "Enter repeat chooses nothing" 0L (poll call)
                for code in [ 28; 30; 103 ] do
                    expect "release after the menu is taken" 1 (int (key call code 0))
                expect "next key reaches the window" 0 (int (key call 30 1))
                expect "next release reaches the window" 0 (int (key call 30 0))
                // The label shows the host's source, which has not changed.
                if frame call <> us then failwithf "%s: the panel adopted a source by itself" name
                // Escape, a press outside and the host's loss of focus choose nothing.
                openMenu ()
                expect "Escape is taken" 1 (int (key call 1 1))
                expect "Escape closes the menu" 0 (captured call)
                expect "Escape release is taken" 1 (int (key call 1 0))
                openMenu ()
                expect "press outside is taken" 1 (int (press call (w / 4) (h - 40)))
                expect "press outside closes the menu" 0 (captured call)
                openMenu ()
                key call 42 1 |> ignore
                send call ShellWire.Dismiss 0L |> ignore
                expect "lost focus closes the menu" 0 (captured call)
                expect "lost focus forgets held keys" 0 (int (key call 42 0))
                expect "dismissing chooses nothing" 0L (poll call)
                // Every row, clicked. The host answers as gpu_comp does.
                let frames =
                    [ for row in 1 .. ShellWire.SourceCount do
                        let id = row % ShellWire.SourceCount
                        openMenu ()
                        compact ()
                        let y = rowY id
                        expect "click pending" ShellWire.Pending (click call rowX y &&& ShellWire.Pending)
                        let command = poll call
                        expect "clicked source" (ShellWire.pack ShellWire.SelectSource (int64 id)) command
                        expect "click chooses once" 0L (poll call)
                        expect "click closes the menu" 0 (captured call)
                        let accepted = ShellWire.selectedSource (CompositWire.request ShellWire.Press rowX y) command
                        expect "host adopts the click" 1 (setSource call (int64 accepted))
                        yield frame call ]
                if (List.distinct frames).Length <> frames.Length then failwithf "%s: sources share a label" name
                if List.last frames <> us then failwithf "%s: the first source did not return" name
                // The offer ends with its desktop.
                expect "dispose source desktop" 1 (int (send call ShellWire.Dispose 0L))
                start call spec -1
                if frame call <> without.Value then failwithf "%s: the source button outlived its desktop" name)
            // Two live desktops share code, but neither a source nor a menu.
            fresh (fun first _ ->
                fresh (fun second _ ->
                    start first spec 0
                    start second spec 3
                    let us, ja = frame first, frame second
                    let x0, y0, x1, y1 = changed "Sibling source" 0 us ja
                    click first ((x0 + x1) / 2) ((y0 + y1) / 2) |> ignore
                    expect "own menu" 1 (captured first)
                    expect "sibling menu stays closed" 0 (captured second)
                    expect "sibling keeps its keys" 0 (int (key second 108 1))
                    key first 108 1 |> ignore
                    key first 28 1 |> ignore
                    expect "no sibling choice" 0L (poll second)
                    expect "own choice" (ShellWire.pack ShellWire.SelectSource 1L) (poll first)
                    expect "own source" 1 (setSource first 1L)
                    if frame first = us then failwithf "%s: own source did not change" name
                    if frame second <> ja then failwithf "%s: sibling source changed" name))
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
    exerciseFaces "Desktop" ShellWire.Face (fun run -> desktop (fun call compact _ _ -> run call compact)) shellFrame
    let plain = desktop (fun call compact _ _ -> exerciseViewport call compact)
    desktop (fun call compact _ _ -> exerciseViewportFaces plain call compact)
    exerciseWallClock (fun run -> desktop (fun call _ _ _ -> run call))
    exerciseSources (fun run -> desktop (fun call compact _ _ -> run call compact))
    printfn "Composit.rbo: max sampled live with UI faces=%d" largestLive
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
        let fresh run =
            use heap = new NativeHeap(semispace, permBytes = valid.Layout.LiteralSize)
            image.Initialize heap
            let call word =
                let result = image.Run(heap, word)
                expect "app exception" 0L (heap.Read NativeHost.EntryThrew)
                result
            let compact () =
                let before = heap.GcCount
                let live = call (CompositWire.request CompositWire.Collect 0 0)
                expect "app collection" (before + 1L) heap.GcCount
                if live <= 0L || live >= int64 semispace then failwithf "Notes live bytes %d" live
            run call compact
        // First frame over a blank profile, drawn again after a collection.
        let firstFrame (call: int64 -> int64) (compact: unit -> unit) =
            let w, h = 540, 380
            let blank = Array.zeroCreate<byte> 4096
            let ctrl = Marshal.AllocHGlobal(8192 + w * h * 4)
            let scratch, fb = ctrl + 4096n, ctrl + 8192n
            try
                Marshal.Copy(blank, 0, ctrl, 4096)
                [ 0, w; 4, h; 8, 1; 12, 64 ] |> List.iter (fun (offset, value) -> Marshal.WriteInt32(ctrl, offset, value))
                Marshal.WriteInt64(ctrl, 88, int64 scratch)
                let mutable result = call (ShellWire.pack 1 (int64 ctrl))
                let mutable reads = 0
                while result > 1L do
                    reads <- reads + 1
                    if int (result >>> 32) <> 2 || reads > 32 then failwithf "unexpected blank profile request %x" result
                    Marshal.Copy(blank, 0, scratch, 4096)
                    result <- call (ShellWire.pack 4 1L)
                expect "init with faces" 1L result
                let paint () =
                    Marshal.WriteInt64(ctrl, 0, int64 fb)
                    [ 8, w * 4; 12, w; 16, h ] |> List.iter (fun (offset, value) -> Marshal.WriteInt32(ctrl, offset, value))
                    expect "paint with faces" 1L (call (ShellWire.pack 2 (int64 ctrl)))
                paint ()
                compact ()
                paint ()
                let frame = Array.zeroCreate<int> (w * h)
                Marshal.Copy(fb, frame, 0, frame.Length)
                frame
            finally
                Marshal.FreeHGlobal ctrl
        exerciseFaces "Notes" 5 fresh firstFrame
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
