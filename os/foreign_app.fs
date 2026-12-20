module ForeignApp

open UmSection
open CapRpc

// Dinah owns the model. Only the Wisp provider sees window events and
// writable pixels; its client receives activation, dismissal or idle.
let checkbox title surface =
    let mutable over = false
    let paint on handle length =
        let fb = bufAddrPtr handle
        if kIsNull fb then false
        else
            gpuFillSpanK fb (length / 4) 0x192333
            let ink y text = gpuDrawInk fb 1280 0 0 320 144 24 y 320 text 0xE4E6EA
            ink 20 title
            drawCheckbox (kAdd fb ((60 * 320 + 24) * 4<bytes>)) 1280<bytes> on
            gpuDrawInk fb 1280 0 0 320 144 52 60 320 "Use blue accent" 0xE4E6EA
            ink 106 "Space to toggle   Esc to quit"
            for y = 0 to 5 do
                gpuFillSpanK (kAdd fb (y * 1280<bytes>)) 320 (if on then 0x5C9AE8 else 0x526174)
            true
    service "Checkbox/1" [|
        methodOf 2 "show" wordKind wordKind (fun arg ->
            match arg with
            | Word n when n = 0L || n = 1L ->
                if RawSurface.presentWith surface (paint (n = 1L)) then Word n else Error closed
            | _ -> Error badType)
        methodOf 3 "next" wordKind wordKind (fun _ ->
            match (RawSurface.poll surface).Scalar with
            | -1 | 0x06000000 | 0x01010001 -> Word -1L
            | 0x01010039 -> Word 1L
            | 0x03010110 when over -> Word 1L
            | p when p >>> 24 = 2 ->
                over <- Wisp.Checkbox.contains ((p &&& 4095) - 24) (((p >>> 12) &&& 4095) - 60)
                Word 0L
            | _ -> Word 0L)
    |]

// The service heap owns all counter state. Only wire values cross to the VM.
let private provider (channel, (image, port)) =
    if not (boxTake image) then failwith "module provider grant"
    let counter () =
        let mutable value = 0L
        service "Counter/1" [|
            methodOf 17 "add" wordKind wordKind (fun arg ->
                match arg with
                | Word delta ->
                    gcCollect ()
                    value <- value + delta
                    Word value
                | _ -> Error badType)
        |]
    let modules = Box.registry [|
        Box.Managed ("counter", counter)
        Box.Scalar { Name = "rbt.renderer"; Image = image; Interface = "Renderer/1"; Method = "blend" }
    |]
    let surface = if gpuPortAvailable port then RawSurface.openClient port 320 144 else None
    let widget = Option.map (checkbox "Dinah + Wisp") surface
    match surface with Some _ -> putS "[WISP] configured\n" | None -> ()
    let names = if gpuPortAvailable port then [| "modules"; "wisp" |] else [| "modules" |]
    serve channel (environment names (fun name ->
        if name = "modules" then modules
        elif name = "wisp" && gpuPortAvailable port then
            match widget with Some value -> value | None -> Error closed
        else Error denied))
    Option.iter RawSurface.retire surface

let private arena = umUserWindowBase + 0x20000000L<userva>
let private ceiling = int64 umUserWindowBase + 0x40000000L
let private rw = umNx ||| 7L

// Only used while the guest is stopped. Never return an alias spanning pages.
let private address root va write =
    if va < int64 umUserWindowBase || va >= ceiling then kptrNull
    else
        let slot = umLeafSlot root (va * 1L<userva>)
        let pte = if kIsNull slot then 0L else kRd64 slot 0<bytes>
        let required = if write then rw else 5L
        if pte &&& (required ||| umLoan) <> required then kptrNull
        else kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) (int (va &&& 4095L) * 1<bytes>)

let private nameOut root dest text =
    let n = int (strByteLen text)
    let mutable ok = n < 64
    let mutable i = 0
    while ok && i <= n do
        let p = address root (dest + int64 i) true
        if kIsNull p then ok <- false
        else kWr8 p 0<bytes> (if i = n then 0 else strByteAt text i)
        i <- i + 1
    ok

// The stopped VM supplies a length, never a host pointer. Accept one
// contiguous page slice only, and finish copying before any blocking RPC.
let private textArg root dest length =
    if length <= 0L || length > 64L || (dest &&& 4095L) + length > 4096L then Error badType
    else
        let p = address root dest false
        if kIsNull p then Error badType else Text (strFromBytes p (int length * 1<bytes>))

// Tickets outlive slot reuse. Images remain in the host's grant table;
// ring 3 gets only the scalar ABI, never executable addresses.
let private bridge root serviceRoot tagged =
    let pipeline = newPipeline ()
    let imports = Array.create 64 Empty
    let tickets = Array.create 64 -1L
    let images = Array.create 64 None
    imports.[0] <- serviceRoot
    tickets.[0] <- 0L
    let mutable next = 1L
    let ok n = struct (n, 0L)
    let error code = struct (0L, int64 code)
    let drop i =
        let target = imports.[i]
        imports.[i] <- Empty
        tickets.[i] <- -1L
        match images.[i] with
        | Some image ->
            images.[i] <- None
            boxRelease image
            Empty
        | None -> release target
    let insert cap =
        let mutable i = 1
        while i < tickets.Length && tickets.[i] >= 0L do i <- i + 1
        if i = tickets.Length || next = 0x4000000000000000L then
            match cap with Image image -> boxRelease image | _ -> release cap |> ignore
            error exhausted
        else
            tickets.[i] <- next
            match cap with
            | Image image ->
                images.[i] <- Some image
                imports.[i] <- Box.export "Scalar/1" "call" (Box.local image)
            | _ -> imports.[i] <- cap
            next <- next + 1L
            ok tickets.[i]
    fun handle methodId arg dest ->
        let mutable i = 0
        if handle >= 0L then
            while i < tickets.Length && tickets.[i] <> handle do i <- i + 1
        let queued = methodId &&& 131072L <> 0L
        let finish = methodId = 262144L
        let cancel = methodId = 524288L
        let pipelineOp = queued || finish || cancel
        if methodId < 0L || (methodId > 262144L && not cancel) then error badType
        elif pending pipeline && not pipelineOp then error denied
        elif i = tickets.Length || (handle < 0L && not pipelineOp) then error closed
        elif methodId = 1L then
            if i = 0 then error denied
            else
                match drop i with Empty -> ok 0L | _ -> error closed
        else
            let id = int methodId &&& 65535
            let input = if methodId &&& 65536L <> 0L then textArg root dest arg else Word arg
            let result =
                match input with
                | Error _ -> input
                | _ when finish -> awaitAnswer pipeline handle
                | _ when cancel -> cancelAnswer pipeline handle
                | _ when queued ->
                    let receiver = if handle < 0L then Empty else imports.[i]
                    enqueue pipeline receiver handle id input
                | _ when id = 1 -> Error badType
                | _ -> invoke imports.[i] id input
            let output name bits =
                if nameOut root dest name then ok bits else error badType
            match result with
            | Empty when cancel -> ok 0L
            | Text name when id = 0 -> output name 0L
            | Description s -> output s.Name (int64 s.Id ||| (int64 s.Input <<< 16) ||| (int64 s.Output <<< 24))
            | Word n when not tagged || (n >= -0x4000000000000000L && n < 0x4000000000000000L) -> ok n
            | Remote _ | Image _ -> insert result
            | Bytes b -> bufFrozenRelease b; error badType
            | Error code -> error code
            | _ -> error badType

let private allocate root start finish =
    let mutable at = start
    let mutable ok = true
    while ok && at < finish do
        let page = umTryNewPage ()
        if kIsNull page then ok <- false
        elif umTryMapUserPage root (at * 1L<userva>) (paddrOfKva page) rw then at <- at + 4096L
        else
            pageFreeK page
            ok <- false
    ok

// Anonymous mapped pages only. Seal writable code to RX, or data to R;
// neither transition can make an immutable page writable again.
let private change root start finish protection =
    let mutable at = start
    let mutable ok = true
    while ok && at < finish do
        ok <- not (kIsNull (address root at (protection <> 0L)))
        at <- at + 4096L
    at <- start
    while ok && at < finish do
        let slot = umLeafSlot root (at * 1L<userva>)
        let frame = kRd64 slot 0<bytes> &&& umPageAddressMask
        if protection = 0L then
            kWr64 slot 0<bytes> 0L
            pageFreeK (kvaOfPaddr (paddrOf frame))
        else kWr64 slot 0<bytes> (frame ||| (if protection = 5L then 5L else umNx ||| 5L))
        at <- at + 4096L
    if ok then 0L else -1L

let private execute gate root entry input worker =
    let state = umNewTable ()
    let call = bridge root (remote worker) (input <> noFrozenBuf)
    let mutable cursor = 0
    let mutable next = int64 arena
    let mutable running = entry <> 0L<userva> && allocate root (ceiling - 1048576L) ceiling
    let mutable status = -1L
    umInitState state (paddrOfKva root) entry (ceiling - 16L) 0L
    let limit = deadlineInMs 15000L<ms>
    while running && not (deadlinePassed limit) do
        let reason = umResumeSlice gate root state 0L<userva>
        if reason = 2 then yield_ ()
        elif reason <> 1 then
            putS "[FOREIGN] fault rip="; putxL (kRd64 state 128<bytes>); nl ()
            running <- false
        else
            let nr = kRd64 state 0<bytes>
            let a = kRd64 state 40<bytes>
            let b = kRd64 state 32<bytes>
            let c = kRd64 state 24<bytes>
            let d = kRd64 state 80<bytes>
            let mutable result = -1L
            if nr = 60L then
                status <- a
                running <- false
            elif nr = 0xd0L then
                let struct (payload, code) = call a b c d
                result <- payload
                kWr64 state 24<bytes> code
            elif nr = 0L && a = 0L && c >= 0L && input <> noFrozenBuf then
                let n = min (bufFrozenLength input - cursor) (int (min c (4096L - (b &&& 4095L))))
                let dst = address root b true
                if n = 0 then result <- 0L
                elif not (kIsNull dst) && bufFrozenCopyOut input (cursor * 1<bytes>) dst (n * 1<bytes>) then
                    cursor <- cursor + n
                    result <- int64 n
            elif nr = 1L && (a = 1L || a = 2L) && c >= 0L then
                let src = address root b false
                if not (kIsNull src) then
                    let n = int (min c (4096L - (b &&& 4095L)))
                    for i = 0 to n - 1 do putcSerial (kRd8 src (i * 1<bytes>))
                    result <- int64 n
            elif b > 0L && b <= 0x10000000L then
                let size = (b + 4095L) &&& ~~~4095L
                if nr = 9L && a = 0L && c = 3L && d = 0x22L && next + size <= int64 arena + 0x10000000L then
                    if allocate root next (next + size) then
                        result <- next
                        next <- next + size
                    else running <- false
                elif a >= int64 arena && a <= next - size && a &&& 4095L = 0L then
                    if nr = 11L then result <- change root a (a + size) 0L
                    elif nr = 10L && (c = 1L || c = 5L) then result <- change root a (a + size) c
            kWr64 state 0<bytes> result
    pageFreeK state
    status

let private run (gate, root, entry, input, image, port) =
    bufCapStrict ()
    let mutable status = -1L
    if (input = noFrozenBuf || bufFrozenTake input) && boxTake image then
        match spawn "modules" 0 (heapSize 524288L<bytes>) 65536L<bytes>
                  (fun child ->
                      let bound = gpuBindPort port child
                      if (not (gpuPortAvailable port) || gpuPortAvailable bound) && boxShare image child then
                          Some (image, bound)
                      else None) (boxReclaim image) provider with
        | Some worker ->
            boxRelease image
            status <- execute gate root entry input worker
            stop worker |> ignore
        | None -> ()
        if input <> noFrozenBuf then bufFrozenRelease input
    umFreeUserTable root 4
    putS (if input = noFrozenBuf then "[C-CAPS] exit=" else "[DINAH] exit=")
    putd (int status); nl ()

let private read name =
    let file = hvFwcfgFile name
    let size = int (file >>> 16)
    if size <= 0 || size > 2097152 then failwith "foreign boot file size"
    let h = bufAllocPrivate (size * 1<bytes>)
    if h = 0 then failwith "foreign boot buffer"
    let p = bufAddrPtr h
    fwcfgSel (int (file &&& 65535L))
    for i = 0 to size - 1 do kWr8 p (i * 1<bytes>) (fwcfgByte ())
    h

let private prepare elf input =
    let root = umCreateAddressSpace ()
    let entry = umLoadElfBelow arena root (bufAddrPtr elf) (bufLen elf * 1<bytes>) rw
    bufRelease elf
    root, entry, input

let private runClient (gate, root, entry, input, worker) =
    bufCapStrict ()
    if not (bufFrozenTake input) then failwith "Dinah program grant"
    let status = execute gate root entry input worker
    stop worker |> ignore
    bufFrozenRelease input
    umFreeUserTable root 4
    putS "[DINAH] exit="; putd (int status); nl ()

let launch gate elf input worker =
    if input = noFrozenBuf then failwith "Dinah unit grant"
    let root, entry, input = prepare elf input
    let id = spawnWithWiring "dinah" 0 (heapSize 1048576L<bytes>) 131072L<bytes>
                 (fun child ->
                     if bufFrozenShare input child then
                         Some (gate, root, entry, input, wireClient worker child false)
                     else None)
                 runClient (fun child -> endpointAbort child; bufFrozenReclaim input child)
    bufFrozenRelease input
    if int64 id = 0L then
        umFreeUserTable root 4
        kernelPanic "Dinah environment wiring"
    id

let boot gate dinah port =
    let elf = read (if dinah then "opt/fsc/dinah" else "opt/fsc/caps")
    let input = if dinah then bufFreeze (read "opt/fsc/dinah-unit") else noFrozenBuf
    if dinah && input = noFrozenBuf then failwith "Dinah unit grant"
    let root, entry, input = prepare elf input
    let image =
        match boxSeal (read "opt/fsc/caps-box") with
        | Some image -> image
        | None -> failwith "foreign renderer image"
    let id = spawnWithWiring (if dinah then "dinah" else "c-caps") 0 (heapSize 1048576L<bytes>) 131072L<bytes>
                 (fun child ->
                     let moved = gpuMovePort port child
                     if (not (gpuPortAvailable port) || gpuPortAvailable moved) &&
                        (not dinah || bufFrozenShare input child) && boxShare image child then
                         Some (gate, root, entry, input, image, moved)
                     else None)
                 run (fun child -> endpointAbort child; bufFrozenReclaim input child; boxReclaim image child)
    if dinah then bufFrozenRelease input
    boxRelease image
    if int64 id = 0L then
        umFreeUserTable root 4
        kernelPanic "foreign process spawn"
