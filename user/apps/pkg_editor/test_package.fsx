// Runs the linked package from build.sh on native heaps, over in-memory disks.
// Compiled by EditorChecks.fsproj, not a script. In bash, from the repo root:
//   compiler=$(dirname "$(realpath -e "${RBTC:-$(tools/build/b path rbtc)}")")
//   work=$(mktemp -d)
//   bash user/apps/pkg_editor/build.sh "$work/Editor.rbo"
//   dotnet build tools/managed-rbo/ManagedRbo.fsproj -c Release --artifacts-path "$work/host-obj" -o "$work/host" -p:CompilerDir="$compiler"
//   dotnet build user/apps/pkg_editor/EditorChecks.fsproj -c Release --artifacts-path "$work/checks-obj" -o "$work/checks" -p:CompilerDir="$compiler" -p:HostDir="$work/host"
//   dotnet "$work/checks/EditorChecks.dll" "$work/Editor.rbo" assets/fonts ["$work/output.ppm"]
// The host must be a Release build. It is an executable, so its computed module
// values are only initialized by its own entry point, unless folded to constants.
module EditorChecks

open System
open System.IO
open System.Runtime.InteropServices
open Js.Runtime.NativeHostLayout
open Js.NativeHostBackend.NativeHeapHost
open ManagedRbo.Image

let check what ok = if not ok then failwithf "FAIL: %s" what
let expect what expected actual =
    if actual <> expected then failwithf "FAIL: %s: expected %A, got %A" what expected actual

type Package =
    { Plan: ManagedLink.Plan
      Image: Image
      Code: byte[]
      Body: byte[]
      Strong: byte[] }

let load (file: string) (fonts: string) =
    check "ManagedRbo host loaded"
        (appPkgMagic = 0x31504252 && ManagedRbo.Compile.appPkgEntry = "__managed_v1_app_pkg_1")
    let bytes = File.ReadAllBytes file
    let word i = BitConverter.ToInt32(bytes, i * 4)
    check "RBP1 magic" (bytes.Length >= 16 && word 0 = appPkgMagic)
    let plan =
        match ManagedLink.prepareSingle ManagedRbo.Compile.appPkgEntry bytes 16 (Array.init 3 (fun i -> word (i + 1))) with
        | Some plan -> plan
        | None -> failwith "FAIL: the linker rejected the package (is ManagedRbo.dll a Release build?)"
    let font name = File.ReadAllBytes(Path.Combine(fonts, name + ".ttf"))
    { Code = font "JetBrainsMono-Regular"; Body = font "Inter-Regular"; Strong = font "Inter-SemiBold"
      Plan = plan; Image = Image(plan: ManagedLink.Plan) }

type Disk =
    { Blocks: byte[][]
      mutable Writes: int
      mutable Flushes: int
      mutable Unflushed: int
      mutable Broken: bool } // refuses writes
let disk blocks = { Blocks = blocks; Writes = 0; Flushes = 0; Unflushed = 0; Broken = false }
let blank () = disk (Array.init 256 (fun _ -> Array.zeroCreate<byte> 4096))
let copyOf d = d.Blocks |> Array.map Array.copy

let semispace = 16 * 1024 * 1024
let w, h = 960, 620

/// One guest on its own heap, with a control page, a block page and a frame.
type App(package: Package, disk: Disk) =
    let image = package.Image
    let heap = new NativeHeap(semispace, permBytes = package.Plan.Layout.LiteralSize)
    let page = Marshal.AllocHGlobal(8192 + 1280 * 960 * 4)
    let mutable width = w
    let mutable height = h
    let scratch, pixels = page + 4096n, page + 8192n
    do image.Initialize heap
    let put offset (value: int) = Marshal.WriteInt32(page, offset, value)
    let send word =
        let result = image.Run(heap, word)
        expect "guest exception" 0L (heap.Read NativeHost.EntryThrew)
        result
    // Carry out block requests, as the OS does, until the event has a result.
    let event op =
        let mutable result = send (ShellWire.pack op (int64 page))
        let mutable requests = 0
        while result > 1L do
            requests <- requests + 1
            check "bounded block I/O" (requests <= 64)
            let id = int result
            let ok =
                match int (result >>> 32) with
                | 2 -> Marshal.Copy(disk.Blocks.[id], 0, scratch, 4096); true
                | 3 when disk.Broken -> false
                | 3 ->
                    Marshal.Copy(scratch, disk.Blocks.[id], 0, 4096)
                    disk.Writes <- disk.Writes + 1
                    disk.Unflushed <- disk.Unflushed + 1
                    true
                | 4 when id = 0 ->
                    disk.Flushes <- disk.Flushes + 1
                    disk.Unflushed <- 0
                    true
                | _ -> failwithf "FAIL: unexpected block request %x" result
            result <- send (ShellWire.pack 4 (if ok then 1L else 0L))
        result
    let chunk role (data: byte[]) offset count =
        [ role; data.Length; offset; count ] |> List.iteri (fun i value -> put (i * 4) value)
        Marshal.Copy(data, offset, page + nativeint ShellWire.FaceHeaderBytes, count)
        int (send (ShellWire.pack 5 (int64 page))) // FaceReady is 2, not a block request
    /// Whether roles 0 and 1, and then role 2, each ended in FaceReady.
    member _.OfferFaces (code: byte[] option) =
        let pair = ShellWire.offerFaces (Some (package.Body, package.Strong)) chunk
        let mono = ShellWire.offerMono code chunk
        struct (pair, mono)
    member _.Init () =
        Marshal.Copy(Array.zeroCreate<byte> 4096, 0, page, 4096)
        [ 0, w; 4, h; 8, 1; 12, disk.Blocks.Length ] |> List.iter (fun (offset, value) -> put offset value)
        Marshal.WriteInt64(page, 88, int64 scratch)
        event 1
    /// The payload of Resize as is. The reply is never a block request.
    member _.ResizeWord (payload: int64) : int64 = send (ShellWire.pack 10 payload)
    member app.Resize (newWidth: int, newHeight: int) =
        expect "resize" 1L (app.ResizeWord (int64 newWidth ||| (int64 newHeight <<< 16)))
        width <- newWidth
        height <- newHeight
    /// The reply to a Paint of any size, and whether it wrote the first pixel.
    member _.TryPaint (paintWidth: int, paintHeight: int) : int64 * bool =
        Marshal.WriteInt64(page, 0, int64 pixels)
        Marshal.WriteInt32(pixels, 0x12345678)
        [ 8, paintWidth * 4; 12, paintWidth; 16, paintHeight ] |> List.iter (fun (offset, value) -> put offset value)
        let reply = send (ShellWire.pack 2 (int64 page))
        reply, Marshal.ReadInt32 pixels <> 0x12345678
    member app.Frame () =
        expect "paint" (1L, true) (app.TryPaint (width, height))
        let frame = Array.zeroCreate<int> (width * height)
        Marshal.Copy(pixels, frame, 0, frame.Length)
        frame |> Array.map (fun p -> p &&& 0xFFFFFF)
    member _.Key code mods =
        [ 0x01010000 ||| code; 0; 0; mods ] |> List.iteri (fun i value -> put (i * 4) value)
        event 6
    member _.Collect () =
        let before = heap.GcCount
        let live = send (CompositWire.request CompositWire.Collect 0 0)
        expect "collection" (before + 1L) heap.GcCount
        check (sprintf "live bytes %d" live) (live > 0L && live < int64 semispace)
        live
    interface IDisposable with
        member _.Dispose () =
            Marshal.FreeHGlobal page
            (heap :> IDisposable).Dispose ()

let startWith package disk code adopted =
    let app = new App(package, disk)
    expect "faces adopted" (struct (true, adopted)) (app.OfferFaces code)
    expect "init" 1L (app.Init ())
    app

let screenshot (path: string) (frame: int[]) =
    let header = System.Text.Encoding.ASCII.GetBytes(sprintf "P6\n%d %d\n255\n" w h)
    let data = Array.zeroCreate<byte> (header.Length + frame.Length * 3)
    Array.blit header 0 data 0 header.Length
    for i = 0 to frame.Length - 1 do
        let at = header.Length + i * 3
        data.[at] <- byte (frame.[i] >>> 16)
        data.[at + 1] <- byte (frame.[i] >>> 8)
        data.[at + 2] <- byte frame.[i]
    File.WriteAllBytes(path, data)

let bar (frame: int[]) = Array.sub frame 0 (w * 40)
// Everything below the toolbar: code, gutter, caret and footer.
let codeArea (frame: int[]) = Array.sub frame (w * 40) (w * (h - 40))
let keyA, keyS, keyD, keyLeft = 30, 31, 32, 105

let test (package: Package) output =
    let start disk = startWith package disk (Some package.Code) true
    let mine, other = blank (), blank ()
    use sibling = start other
    let untouched = sibling.Frame ()

    // Without a usable code face, code is drawn in Inter and the UI is unchanged.
    let fallback code =
        use app = startWith package (blank ()) code false
        app.Frame ()
    let omitted = fallback None
    let malformed = fallback (Some (Array.sub package.Code 0 (package.Code.Length / 2)))
    check "toolbar without a code face" (bar omitted = bar untouched)
    check "toolbar with a malformed code face" (bar malformed = bar untouched)
    check "same fallback code" (codeArea omitted = codeArea malformed)
    check "fallback differs from JetBrains Mono" (codeArea omitted <> codeArea untouched)

    let saved =
        use app = start mine
        let first = app.Frame ()
        output |> Option.iter (fun path -> screenshot path first)
        expect "XRGB toolbar pixel" 0x0D1520 first.[0]
        check "antialiased, highlighted text" ((Array.distinct first).Length > 100)
        check "blank profiles look alike" (first = untouched)
        expect "late faces are refused" (struct (false, false)) (app.OfferFaces (Some package.Code))
        printfn "live after the first frame: %d bytes" (app.Collect ())
        check "same frame after a collection" (app.Frame () = first)

        expect "Ctrl+A" 1L (app.Key keyA 1)
        check "selection is drawn" (codeArea (app.Frame ()) <> codeArea first)
        for key in [ keyA; keyS; keyD ] do expect "typing" 1L (app.Key key 0)
        for _ in 1 .. 3 do expect "Left" 1L (app.Key keyLeft 0)
        let edited = app.Frame ()
        check "typing replaces the document" (codeArea edited <> codeArea first)
        expect "nothing is written before saving" 0 mine.Writes

        mine.Broken <- true
        expect "failed save" 1L (app.Key keyS 1)
        let failed = app.Frame ()
        check "failure is shown" (bar failed <> bar edited && codeArea failed = codeArea edited)
        mine.Broken <- false
        expect "Ctrl+S" 1L (app.Key keyS 1)
        check "blocks are written and flushed" (mine.Writes > 0 && mine.Flushes > 0 && mine.Unflushed = 0)
        let saved = app.Frame ()
        check "success is shown" (bar saved <> bar failed && bar saved <> bar edited)
        check "saving keeps the code" (codeArea saved = codeArea edited)
        codeArea saved

    // The same disk on a new heap gives the same code, and reading writes nothing.
    let writes = mine.Writes
    let reopen () =
        use app = start mine
        codeArea (app.Frame ())
    check "reopened code" (reopen () = saved)
    expect "reopening writes nothing" writes mine.Writes

    // The live sibling shares only the image, and its own disk is still blank.
    sibling.Collect () |> ignore
    check "sibling frame" (sibling.Frame () = untouched)
    check "sibling disk" (other.Writes = 0 && other.Blocks |> Array.forall (Array.forall ((=) 0uy)))

    // An unreadable store opens no editor, so there is nothing to overwrite it with.
    let damaged = disk (copyOf mine)
    for i in 0 .. 1 do damaged.Blocks.[i].[0] <- damaged.Blocks.[i].[0] ^^^ 1uy
    let before = copyOf damaged
    use app = new App(package, damaged)
    expect "damaged store" 0L (app.Init ())
    expect "Ctrl+S without a document" 0L (app.Key keyS 1)
    check "damaged store is not overwritten" (damaged.Writes = 0 && damaged.Blocks = before)

let resizing (package: Package) =
    let keyZ, keyHome, keyRight = 44, 102, 106
    let mine = blank ()
    let pack width height = int64 width ||| (int64 height <<< 16)
    let badSizes =
        [ pack 0 620; pack 960 0; pack 1281 620; pack 960 961; pack 1920 1080; pack 65535 65535
          (1L <<< 32) ||| pack 960 620; -1L ]
    let below (frame: int[]) = Array.skip (600 * 40) frame // the toolbar, at a width of 600
    let saved =
        use app = new App(package, mine)
        expect "can resize" 1L (app.ResizeWord 0L)
        expect "size accepted before Init" 1L (app.ResizeWord (pack 600 710))
        expect "size refused before Init" 0L (app.ResizeWord (pack 1281 710))
        expect "faces adopted" (struct (true, true)) (app.OfferFaces (Some package.Code))
        expect "init" 1L (app.Init ())
        // An older host changes the size with Paint alone.
        expect "resize by painting" (1L, true) (app.TryPaint (600, 710))
        expect "Ctrl+A" 1L (app.Key keyA 1)
        for key in [ keyA; keyS; keyD ] do expect "typing" 1L (app.Key key 0)
        for _ in 1 .. 2 do expect "Left" 1L (app.Key keyLeft 0)
        let unselected = app.Frame ()
        expect "Shift+Right" 1L (app.Key keyRight 2)
        let before = app.Frame ()
        check "selection is drawn" (before <> unselected)
        let mutable oldW = w
        let mutable oldH = h
        for _ in 1 .. 3 do
            let mutable spine: int[] = [||] // the 550x720 frame from before 24x24
            for newW, newH in [ 600, 710; 320, 240; 1280, 960; 240, 180; 550, 720; 24, 24; 550, 720; 600, 710; w, h ] do
                let what = sprintf "%dx%d: " newW newH
                app.Resize (newW, newH)
                expect (what + "late frame") (0L, false) (app.TryPaint (oldW, oldH))
                for bad in badSizes do expect (what + "bad size") 0L (app.ResizeWord bad)
                expect (what + "still resizable") 1L (app.ResizeWord 0L)
                let frame = app.Frame ()
                if newW >= 240 then
                    let edge y = frame.[y * newW] = 0x0D1520 && frame.[y * newW + newW - 1] = 0x0D1520
                    check (what + "toolbar reaches both sides") (Array.forall edge [| 0 .. 38 |])
                if newW = 550 then
                    // EditorApp's aqua caret is a solid bar, 2px wide; its selection is 0x24506A.
                    let caretAt at =
                        Array.forall (fun i -> frame.[at + i * newW] = 0x74D3D4 && frame.[at + i * newW + 1] = 0x74D3D4) [| 0 .. 11 |]
                    check (what + "visible caret") (Array.exists caretAt [| 40 * newW .. (newH - 12) * newW |])
                    check (what + "visible selection") (Array.contains 0x24506A frame)
                    if spine.Length = 0 then spine <- frame
                    else check (what + "same frame after 24x24") (frame = spine)
                oldW <- newW
                oldH <- newH
            app.Collect () |> ignore
            check "restored text, caret and selection" (app.Frame () = before)
        app.Resize (600, 710)
        let selected = below (app.Frame ())
        expect "typing over the selection" 1L (app.Key keyA 0)
        check "typing changes the text" (below (app.Frame ()) <> selected)
        expect "Ctrl+Z" 1L (app.Key keyZ 1)
        check "undo restores text and selection" (below (app.Frame ()) = selected)
        check "resizing stores nothing" (mine.Writes = 0 && mine.Flushes = 0)
        expect "Home" 1L (app.Key keyHome 0)
        expect "Ctrl+S" 1L (app.Key keyS 1)
        check "blocks are written and flushed" (mine.Writes > 0 && mine.Flushes > 0 && mine.Unflushed = 0)
        below (app.Frame ())
    let writes = mine.Writes
    use reopened = startWith package mine (Some package.Code) true
    reopened.Resize (600, 710)
    check "reopened at the new size" (below (reopened.Frame ()) = saved)
    expect "reopening writes nothing" writes mine.Writes

[<EntryPoint>]
let main args =
    let file, fonts, output =
        match args with
        | [| file; fonts |] -> file, fonts, None
        | [| file; fonts; output |] -> file, fonts, Some output
        | _ -> failwith "Usage: EditorChecks APP.rbo FONTDIR [output.ppm]"
    let package = load file fonts
    test package output
    resizing package
    package.Image.Release ()
    expect "image released" 0 package.Image.References
    printfn "PASS: linked editor package: faces, fallback, typing, save, failure, reopen, isolation and resizing (%d bytes linked)" package.Plan.Layout.Size
    0
