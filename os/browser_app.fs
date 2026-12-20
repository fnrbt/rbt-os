module BrowserApp

// Dedicated test transport, not the console. The producer is the browser's
// host-side engine VM; the guest never receives JS, native code or HTML.
let private read port (buffer: byte[]) count =
    let limit = deadlineInMs 15000L<ms>
    let mutable i = 0
    while i < count && not (deadlinePassed limit) do
        let status = ioRd8 port uartLsr
        if status &&& 0x1E <> 0 then i <- count + 1
        elif status &&& 1 = 0 then yield_ ()
        else
            buffer.[i] <- byte (ioRd8 port 0<regoff>)
            i <- i + 1
    i = count

let private frame port surface buffer request =
    ioWr8 port uartThr request
    if not (read port buffer 4) then false
    else
        let size = Rbt.Stdlib.BitConverter.ToInt32(buffer, 0)
        if size < 4 || size > buffer.Length || not (read port buffer size) then false
        else
            RawSurface.presentWith surface (fun handle length ->
                let fb = bufAddrPtr handle
                if kIsNull fb then false
                else
                    gpuFillSpanK fb (length / 4) 0xFFFFFF
                    BrowserPaint.draw buffer size (fun x y w h rgb ->
                        for row = y to y + h - 1 do
                            gpuFillSpanK (kAdd fb ((row * BrowserPaint.width + x) * 4<bytes>)) w rgb))

let private run port =
    match RawSurface.openClient port BrowserPaint.width BrowserPaint.height with
    | None -> putS "[WEB] FAIL window\n"
    | Some surface ->
        let serial = ioPortOf 0x2F8
        uartInitOn serial
        let buffer = Array.zeroCreate<byte> 4096
        let mutable ok = frame serial surface buffer 63
        if ok then putS "[WEB] ready\n"
        let mutable running = true
        while running && ok do
            let input = RawSurface.poll surface
            match input.Scalar with
            | -1 | 0x06000000 | 0x01010001 -> running <- false
            | key when key >>> 16 = 0x101 && input.Mods &&& 0xDD = 0 ->
                // Browser shell keycodes are evdev + 8. COM2 currently carries
                // printable ASCII key pairs, not arbitrary text or shortcuts.
                match App.KeyMap.translate ((key &&& 65535) + 8) (input.Mods &&& 0x22 <> 0) with
                | Some text when text.Length = 1 ->
                    let c = strByteAt text 0
                    if c >= 32 && c < 127 then ok <- frame serial surface buffer c
                | _ -> ()
            | _ -> ()
        RawSurface.retire surface
        putS (if ok then "[WEB] closed\n" else "[WEB] FAIL frame\n")

let start port =
    let id = spawnWithEndpointWiring "browser" 0 (heapSize 524288L<bytes>) 65536L<bytes>
                 (fun child ->
                     let bound = gpuBindPort port child
                     if gpuPortAvailable bound then Some bound else None) run
    if int64 id = 0L then
        gpuClosePort port
        putS "[WEB] FAIL wiring\n"
