// Surface lifecycle seen by a real libwayland client, through the unmodified
// guest shim, against the real RWL1 Wayland server. Linux x86-64/arm64 only.
//
//   out=$(mktemp -d)
//   cc -std=gnu11 -O2 -o "$out/rbt_wl_shim" user/linux-guest/rbt_wl_shim.c
//   env -u WAYLAND_SOCKET timeout 120 dotnet fsi scripts/test_guest_wayland_lifecycle.fsx "$out/rbt_wl_shim"
//
// Needs libwayland-client.so.0 >= 1.20. Sockets and the SHM file live in a private
// directory under TMPDIR, whose path must fit sun_path (108 bytes). No display,
// network or sleep; one 30 s deadline only bounds a hang.
//
// There are deliberately no top-level values: the server runs on its own thread
// and must not wait for this script's static initialisation.
#load "../lib/wayland/wire.fs"
#load "../lib/wayland/wayland.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../services/virtualization/hv_wayland.fs"

open System
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open HvVsock
open WaylandWire
open Wayland
open HvWayland

module Native =
    [<Literal>]
    let Library = "libwayland-client.so.0"

    [<Literal>]
    let MarshalFlagDestroy = 1u

    // implementation, target proxy, opcode, wl_message, wl_argument array
    [<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
    type Dispatcher = delegate of nativeint * nativeint * uint32 * nativeint * nativeint -> int

    [<DllImport(Library)>]
    extern nativeint wl_display_connect(string name)

    [<DllImport(Library)>]
    extern void wl_display_disconnect(nativeint display)

    [<DllImport(Library)>]
    extern int wl_display_roundtrip(nativeint display)

    [<DllImport(Library)>]
    extern int wl_display_get_error(nativeint display)

    // Every wl_argument is one 8-byte word on 64-bit Linux.
    [<DllImport(Library)>]
    extern nativeint wl_proxy_marshal_array_flags(nativeint proxy, uint32 opcode, nativeint iface, uint32 version, uint32 flags, nativeint[] args)

    [<DllImport(Library)>]
    extern int wl_proxy_add_dispatcher(nativeint proxy, Dispatcher dispatcher, nativeint implementation, nativeint data)

    [<DllImport(Library)>]
    extern uint32 wl_proxy_get_id(nativeint proxy)

    [<DllImport(Library)>]
    extern uint32 wl_proxy_get_version(nativeint proxy)

    [<DllImport(Library)>]
    extern nativeint wl_proxy_get_class(nativeint proxy)

    [<DllImport(Library)>]
    extern void wl_proxy_destroy(nativeint proxy)

type Checks() =
    let mutable passed = 0
    let mutable failed = 0
    member _.Passed = passed
    member _.Failed = failed

    member _.Equal<'T when 'T: equality>(name: string, expected: 'T, actual: 'T) =
        if expected = actual then
            passed <- passed + 1
        else
            failed <- failed + 1
            printfn "FAIL: %s\n  expected %A\n  got      %A" name expected actual

let pattern (seed: int) : byte[] = Array.init 64 (fun i -> byte (i * 3 + seed)) // 4x4, 4 bytes per pixel

// ============================================================================
// Server side. One thread owns the session; its log is read only once it ends.
// ============================================================================

type ServerLog =
    { Delivered: CommittedFrame[]
      // Every delete_id that does not directly follow its own callback's done.
      Cancelled: uint32[]
      Fault: string option }

// Enter each new mapping, not each new image. A client can recycle surface IDs.
let interact (server: WaylandServer) (frame: CommittedFrame) (previous: ResizeArray<CommittedFrame>) =
    let pointer = (server.Objects |> Array.find (fun o -> o.InUse && o.Kind = ObjPointer)).Id
    let click x y serial time =
        [ encodePointerMotion pointer time (toWlFixed x) (toWlFixed y)
          encodePointerButton pointer serial (time + 1u) 272u 1u
          encodePointerButton pointer (serial + 1u) (time + 2u) 272u 0u
          encodePointerFrame pointer ]
    let index = previous.Count
    let serial = 1000u + 3u * uint32 index
    let time = 2000u + 1000u * uint32 index
    let events =
        if index = 0 || previous.[index - 1].Generation <> frame.Generation then
            encodePointerEnter pointer serial frame.SurfaceId (toWlFixed 2) (toWlFixed 1)
            :: click 3 2 (serial + 1u) time
        else click 1 3 serial time
    for event in events do
        if not (server.TrySendEvent event) then failwith "input was not queued"

// Reads until data, EOF or a requested stop, which counts as EOF. The stop token is
// linked to the hard deadline, whose expiry stays an error.
let receive (stream: NetworkStream) (chunk: byte[]) (token: CancellationToken) (stop: CancellationToken) : int =
    try
        stream.ReadAsync(chunk, 0, chunk.Length, stop).GetAwaiter().GetResult()
    with :? OperationCanceledException when stop.IsCancellationRequested && not token.IsCancellationRequested -> 0

// A stop only ends a wait for more requests: accepting and writing obey the hard
// deadline alone, so every queued event is sent before the stream closes.
let serve (listener: Socket) (token: CancellationToken) (stop: CancellationToken) : ServerLog =
    let delivered = ResizeArray<CommittedFrame>()
    let cancelled = ResizeArray<uint32>()
    let mutable fault = None
    try
        use stream = new NetworkStream(listener.AcceptAsync(token).AsTask().GetAwaiter().GetResult(), true)
        let session = createDefaultServer { Label = "lifecycle"; AccentRgb = 0x3A82F6u; ForceSsd = true }
        let chunk = Array.zeroCreate<byte> 61 // Small and odd, so reads split headers and payloads.
        let mutable completed = 0u // The callback whose done was the previous event.
        let mutable count = receive stream chunk token stop
        while count > 0 do
            let fed = feedRwl1Bytes session chunk 0 count
            for frame in drainCommittedFrames session.Protocol do
                interact session.Protocol frame delivered
                delivered.Add frame
            let outgoing = drainOutFrames session
            for event in outgoing do
                let struct (id, size, opcode) = readHeader event RWL1_HEADER_SIZE
                if id = WL_DISPLAY_ID && opcode = WL_DISPLAY_EV_DELETE_ID then
                    let deleted = readU32Le event (RWL1_HEADER_SIZE + 8)
                    if deleted <> completed then cancelled.Add deleted
                completed <- if opcode = WL_CALLBACK_EV_DONE && size = 12 then id else 0u
            // One write per frame: a done and its delete_id are never atomic.
            for event in outgoing do
                stream.WriteAsync(event, 0, event.Length, token).GetAwaiter().GetResult()
            match fed with
            | Ok () -> count <- receive stream chunk token stop
            | Error reason ->
                fault <- Some reason
                count <- 0
    with e ->
        fault <- Some e.Message
    { Delivered = delivered.ToArray(); Cancelled = cancelled.ToArray(); Fault = fault }

// ============================================================================
// Client side: libwayland, called from the main thread only.
// ============================================================================

type ClientEvent =
    | Global of name: uint32 * iface: string * version: uint32
    | Capabilities of uint32
    | Released of buffer: uint32
    | Done of callback: uint32
    | Enter of serial: uint32 * surface: uint32 * x: int * y: int
    | Motion of time: uint32 * x: int * y: int
    | Button of serial: uint32 * time: uint32 * button: uint32 * state: uint32
    | PointerFrame
    | Other of iface: string * opcode: uint32
    | Broken of string

let decode (proxy: nativeint) (opcode: uint32) (args: nativeint) : ClientEvent =
    let int i = Marshal.ReadInt32(args, 8 * i)
    let uint i = uint32 (int i)
    let pointer i = Marshal.ReadIntPtr(args, 8 * i)
    let id = Native.wl_proxy_get_id proxy
    match Marshal.PtrToStringUTF8(Native.wl_proxy_get_class proxy), opcode with
    | "wl_registry", 0u -> Global(uint 0, Marshal.PtrToStringUTF8(pointer 1), uint 2)
    | "wl_seat", 0u -> Capabilities(uint 0)
    | "wl_buffer", 0u -> Released id
    | "wl_callback", 0u -> Done id
    | "wl_pointer", 0u ->
        let surface = pointer 1
        Enter(uint 0, (if surface = 0n then 0u else Native.wl_proxy_get_id surface), int 2, int 3)
    | "wl_pointer", 2u -> Motion(uint 0, int 1, int 2)
    | "wl_pointer", 3u -> Button(uint 0, uint 1, uint 2, uint 3)
    | "wl_pointer", 5u -> PointerFrame
    | iface, _ -> Other(iface, opcode)

// Record one ID per mapping and one per object given up without a done event.
let runClient (t: Checks) (display: nativeint) (shmPath: string) =
    let events = ResizeArray<ClientEvent>()
    let retired = ResizeArray<uint32>()
    let dispatcher =
        Native.Dispatcher(fun _ target opcode _ args ->
            // An exception must not unwind through libwayland.
            let event = try decode target opcode args with e -> Broken e.Message
            events.Add event
            0)
    let library = NativeLibrary.Load Native.Library
    let descriptor name = NativeLibrary.GetExport(library, name + "_interface")
    let idOf proxy = Native.wl_proxy_get_id proxy

    let invoke proxy (opcode: uint16) iface version flags args =
        Native.wl_proxy_marshal_array_flags (proxy, uint32 opcode, iface, version, flags, List.toArray args)
    let request proxy opcode args =
        invoke proxy opcode 0n (Native.wl_proxy_get_version proxy) 0u args |> ignore
    let retire proxy opcode =
        retired.Add(idOf proxy)
        invoke proxy opcode 0n (Native.wl_proxy_get_version proxy) Native.MarshalFlagDestroy [] |> ignore
    let construct name version parent opcode args =
        let proxy = invoke parent opcode (descriptor name) version 0u args
        if proxy = 0n || Native.wl_proxy_add_dispatcher (proxy, dispatcher, 0n, 0n) <> 0 then
            failwithf "%s was not created" name
        proxy
    let create name parent opcode args =
        construct name (Native.wl_proxy_get_version parent) parent opcode args

    let roundtrip () =
        if Native.wl_display_roundtrip display < 0 then
            failwithf "roundtrip failed, wl_display_get_error = %d" (Native.wl_display_get_error display)
    let take () =
        let seen = List.ofSeq events
        events.Clear()
        seen
    // The server queues input while handling the commit, possibly after the first
    // sync's done, but always before it can read a second sync.
    let settle () =
        roundtrip ()
        roundtrip ()
        take ()

    let registry = create "wl_registry" display WL_DISPLAY_OP_GET_REGISTRY [ 0n ]
    let globals = settle ()
    let bind name (version: uint32) =
        let offered =
            globals |> List.tryPick (fun event ->
                match event with
                | Global(number, iface, latest) when iface = name && latest >= version -> Some number
                | _ -> None)
        match offered with
        | None -> failwithf "%s v%d is not advertised" name version
        | Some number ->
            // wl_interface starts with its name.
            construct name version registry WL_REGISTRY_OP_BIND
                [ nativeint number; Marshal.ReadIntPtr(descriptor name); nativeint version; 0n ]
    let compositor = bind "wl_compositor" 4u
    let shm = bind "wl_shm" 1u
    let seat = bind "wl_seat" 5u
    let hasPointer event =
        match event with
        | Capabilities caps -> (caps &&& WL_SEAT_CAP_POINTER) <> 0u
        | _ -> false
    t.Equal("seat offers a pointer", true, settle () |> List.exists hasPointer)

    let pointer = create "wl_pointer" seat WL_SEAT_OP_GET_POINTER [ 0n ]
    let createSurface () = create "wl_surface" compositor WL_COMPOSITOR_OP_CREATE_SURFACE [ 0n ]
    let surface = createSurface ()

    use file = File.OpenHandle(shmPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite)
    let paint (pixels: byte[]) = RandomAccess.Write(file, ReadOnlySpan<byte>(pixels), 0L)
    paint (pattern 1)
    let pool = create "wl_shm_pool" shm WL_SHM_OP_CREATE_POOL [ 0n; file.DangerousGetHandle(); 64n ]
    let buffer =
        create "wl_buffer" pool WL_SHM_POOL_OP_CREATE_BUFFER [ 0n; 0n; 4n; 4n; 16n; nativeint WL_SHM_FORMAT_ARGB8888 ]
    retire pool WL_SHM_POOL_OP_DESTROY // The buffer keeps the memory alive.
    t.Equal("no input or release before content", [], settle ())

    let requestFrame target = create "wl_callback" target WL_SURFACE_OP_FRAME [ 0n ]
    let stage target =
        request target WL_SURFACE_OP_ATTACH [ buffer; 0n; 0n ]
        request target WL_SURFACE_OP_DAMAGE [ 0n; 0n; 4n; 4n ]
    // Commits with a frame callback; returns its ID and everything that followed.
    let commit target =
        let callback = requestFrame target
        request target WL_SURFACE_OP_COMMIT []
        let seen = settle ()
        let id = idOf callback
        Native.wl_proxy_destroy callback
        id, seen
    // Mirrors the click in interact.
    let click x y serial time =
        [ Motion(time, x * 256, y * 256)
          Button(serial, time + 1u, 272u, 1u)
          Button(serial + 1u, time + 2u, 272u, 0u)
          PointerFrame ]
    let split (seen: ClientEvent list) = List.splitAt (min 2 seen.Length) seen

    // First content: one release, one done, and only then the input for this surface.
    stage surface
    let first, mapped = commit surface
    let completion, input = split mapped
    t.Equal("first commit releases and completes once", [ Released(idOf buffer); Done first ], completion)
    t.Equal("input reaches the mapped surface",
            Enter(1000u, idOf surface, 2 * 256, 1 * 256) :: click 3 2 1001u 2000u, input)

    let idle, seen = commit surface
    t.Equal("frame-only commit completes without a second release", [ Done idle ], seen)

    // The buffer is released, so it may be repainted and attached again.
    paint (pattern 101)
    stage surface
    let second, updated = commit surface
    let completion, input = split updated
    t.Equal("same buffer releases and completes once more", [ Released(idOf buffer); Done second ], completion)
    t.Equal("updated surface gets a click at new coordinates without a new enter", click 1 3 1003u 3000u, input)

    // Close with a redraw still pending. No done is due, but only delete_id lets
    // libwayland hand the callback IDs out again.
    let cycles, perCycle = 4, 3
    let abandoned =
        [ for _ in 1 .. cycles do
              let doomed = createSurface ()
              stage doomed
              let callbacks = List.init perCycle (fun _ -> requestFrame doomed)
              let ids = List.map idOf callbacks
              retire doomed WL_SURFACE_OP_DESTROY
              for callback in callbacks do
                  Native.wl_proxy_destroy callback
              roundtrip ()
              yield! ids ]
    retired.AddRange abandoned
    t.Equal("abandoned redraws deliver nothing", [], take ())
    // libwayland's free list is a stack, so distinct IDs cannot exceed the most in
    // use at once: the callbacks, their surface, this roundtrip's sync, and the
    // previous sync, whose delete_id follows the done that ended its roundtrip.
    let distinct = abandoned |> List.distinct |> List.length
    t.Equal(sprintf "callback IDs are recycled (%d distinct of %d)" distinct abandoned.Length,
            true, distinct <= perCycle + 3)

    // Close a *mapped* surface mid-redraw. Keep the callback proxies alive
    // through the next commit so a stray done would reach the dispatcher.
    // Reuse the released buffer without a roundtrip between close and reopen.
    let mutable current = surface
    let mappings = Array.zeroCreate<uint32> 4
    mappings.[0] <- idOf current
    for cycle in 1 .. mappings.Length - 1 do
        stage current
        let pending = [ requestFrame current; requestFrame current ]
        retired.AddRange(List.map idOf pending)
        retire current WL_SURFACE_OP_DESTROY
        current <- createSurface ()
        mappings.[cycle] <- idOf current
        paint (pattern (101 + cycle))
        stage current
        let callback, seen = commit current
        let completion, input = split seen
        t.Equal(sprintf "reopen %d completes only the new redraw" cycle,
                [ Released(idOf buffer); Done callback ], completion)
        let serial = 1003u + 3u * uint32 cycle
        t.Equal(sprintf "reopen %d gets fresh pointer focus and a click" cycle,
                Enter(serial, idOf current, 2 * 256, 1 * 256)
                :: click 3 2 (serial + 1u) (3000u + 1000u * uint32 cycle), input)
        for proxy in pending do Native.wl_proxy_destroy proxy

    retire buffer WL_BUFFER_OP_DESTROY
    retire current WL_SURFACE_OP_DESTROY
    retire pointer WL_POINTER_OP_RELEASE
    retire seat WL_SEAT_OP_RELEASE
    t.Equal("teardown is silent", [], settle ())
    for proxy in [ shm; compositor; registry ] do
        Native.wl_proxy_destroy proxy
    // libwayland held only the native thunk. It calls it only from a roundtrip, and
    // the caller makes none before disconnecting.
    GC.KeepAlive dispatcher
    mappings, List.ofSeq retired

// ============================================================================
// Harness
// ============================================================================

let startShim (binary: string) (listen: string) (host: string) : Process =
    let info = ProcessStartInfo(binary, RedirectStandardOutput = true)
    info.Environment.Clear()
    for argument in [ "--listen"; listen; "--host-unix"; host; "--ready-stdout"; "--once" ] do
        info.ArgumentList.Add argument
    Process.Start info

let checkServer (t: Checks) (mappings: uint32[], retired: uint32 list) (server: ServerLog) =
    t.Equal("server saw no error", None, server.Fault)
    // Every snapshot has the same backing file; later writes cannot change it.
    let expected index seed =
        mappings.[index], (4, 4, 16), WL_SHM_FORMAT_ARGB8888, pattern seed
    t.Equal("repaints survive buffer reuse across fresh mappings",
            [| expected 0 1; expected 0 101; expected 1 102; expected 2 103; expected 3 104 |],
            server.Delivered |> Array.map (fun f ->
                f.SurfaceId, (f.Width, f.Height, f.Stride), f.Format, f.Pixels))
    // Only the first two images belong to one mapping. Object IDs, unlike
    // mapping generations, may have been recycled by libwayland.
    let generations = server.Delivered |> Array.map (fun f -> f.Generation)
    t.Equal("only a repaint retains the original mapping", true,
            match generations with
            | [| 1L; 1L; a; b; c |] ->
                a > 0L && b > 0L && c > 0L && (Array.distinct generations).Length = mappings.Length
            | _ -> false)
    t.Equal("one delete_id per destroyed object", List.sort retired, List.sort (List.ofArray server.Cancelled))

let run (t: Checks) (binary: string) =
    // libwayland prefers an inherited connection to the path it is given.
    if not (isNull (Environment.GetEnvironmentVariable "WAYLAND_SOCKET")) then
        failwith "unset WAYLAND_SOCKET first"
    let directory = Directory.CreateTempSubdirectory "rbt-wl-"
    try
        let path name = Path.Combine(directory.FullName, name)
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
        use listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        listener.Bind(UnixDomainSocketEndPoint(path "host"))
        listener.Listen 1
        let token = deadline.Token
        use finish = CancellationTokenSource.CreateLinkedTokenSource token
        let stop = finish.Token
        let server =
            Task.Factory.StartNew<ServerLog>(
                Func<ServerLog>(fun () -> serve listener token stop),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
        try
            use shim = startShim binary (path "wayland") (path "host")
            // Killing the shim also unblocks a client stuck in a roundtrip. Kill
            // does nothing once it has exited.
            use _ = token.Register(Action(fun () -> shim.Kill()))
            try
                let ready = Array.zeroCreate<char> 1
                let count = shim.StandardOutput.ReadAsync(ready, 0, 1).WaitAsync(token).GetAwaiter().GetResult()
                if count <> 1 || ready.[0] <> '1' then failwith "the shim did not become ready"
                let display = Native.wl_display_connect (path "wayland")
                if display = 0n then failwith "wl_display_connect failed"
                try
                    let client = runClient t display (path "pixels")
                    // The last roundtrip proves the server has read every request, but
                    // its delete_id may still be on the way. So close from the host end:
                    // the server sends what is queued and hangs up, the shim forwards it
                    // and exits on EOF, and only then does the client disconnect.
                    finish.Cancel()
                    checkServer t client (server.GetAwaiter().GetResult())
                    let exited = shim.WaitForExit 5000
                    t.Equal("shim exits cleanly", Some 0, (if exited then Some shim.ExitCode else None))
                finally
                    Native.wl_display_disconnect display
            finally
                shim.Kill()
                shim.WaitForExit()
        finally
            deadline.Cancel()
            server.Result.Fault |> Option.iter (eprintfn "server stopped: %s")
    finally
        directory.Delete true

let main (args: string[]) : int =
    if args.Length <> 2 then
        eprintfn "usage: dotnet fsi scripts/test_guest_wayland_lifecycle.fsx PATH_TO_RBT_WL_SHIM"
        2
    else
        let t = Checks()
        run t (Path.GetFullPath args.[1])
        printfn "Guest Wayland lifecycle: %d passed, %d failed" t.Passed t.Failed
        if t.Failed > 0 then 1 else 0

exit (main fsi.CommandLineArgs)
