module WebMedia

open Rbt.Renderer.Types
open Rbt.Stdlib
open WebPlayback

// The two cursors share the same immutable input, not a decoded frame queue.
// Holding the next video credit must not block the 8-period HDA pre-roll.
type private Track = {
    Session: Media.Session
    mutable Pending: Media.Frame option
    mutable Eof: bool
    mutable LastUs: int64
    mutable EndUs: int64 }

type private Picture = { Id: int; Width: int; Height: int; Surface: Framebuffer }

[<Struct>]
type private Notice = { Name: string; Ready: int; Network: int; Error: int }

type private Player = {
    Events: Notice[]; mutable First: int; mutable Count: int
    mutable Notify: bool
    mutable Video: Track option; mutable Audio: Track option
    mutable Picture: Picture option; mutable Streaming: bool
    mutable Seek: int64; mutable Buffering: bool
    mutable Network: int; mutable Playing: bool; mutable Ended: bool; mutable Loop: bool
    mutable Gain: int; mutable Position: int64; mutable Duration: int64; mutable LastUpdate: int64
    mutable Origin: int64; mutable Pcm: int; mutable Written: int64 }

type Context = private {
    Gate: Ring3Gate; Decoder: FrozenBuf; mutable Port: WebAudio.Port option
    Players: Player option[]; Images: Picture option[]
    mutable Created: int; mutable Cached: int; mutable Pixels: int; mutable Handle: int
    mutable Active: bool; mutable Last: int64; mutable Output: WebAudio.Output option }

let create gate decoder audio =
    { Gate = gate; Decoder = decoder; Port = audio
      Players = Array.create 64 None; Images = Array.create 512 None
      Created = 0; Cached = 0; Pixels = 0; Handle = 512
      Active = true; Last = int64 (nowUs ()); Output = None }

let private player () =
    { Events = Array.zeroCreate 32; First = 0; Count = 0; Notify = false
      Video = None; Audio = None; Picture = None; Streaming = false
      Seek = -1L; Buffering = false
      Network = 0; Playing = false; Ended = false; Loop = false
      Gain = 32768; Position = 0L; Duration = -1L; LastUpdate = 0L
      Origin = 0L; Pcm = 0; Written = 0L }

let private enqueue p name ready error =
    if p.Count = p.Events.Length then
        p.First <- (p.First + 1) % p.Events.Length
        p.Count <- p.Count - 1
    p.Events.[(p.First + p.Count) % p.Events.Length] <-
        { Name = name; Ready = ready; Network = p.Network; Error = error }
    p.Count <- p.Count + 1
    p.Notify <- true

let private track session =
    { Session = session; Pending = None; Eof = false; LastUs = -1L; EndUs = 0L }

let private release t =
    match t.Pending with
    | Some frame -> Media.release frame; t.Pending <- None
    | None -> ()

let private dispose t =
    release t
    Media.close t.Session

let private stop ctx =
    match ctx.Output with
    | None -> ()
    | Some output ->
        WebAudio.stop output
        ctx.Output <- None
        ctx.Last <- int64 (nowUs ())

let private reset ctx p =
    if p.Playing && Option.isSome p.Audio then stop ctx
    Option.iter dispose p.Video
    Option.iter dispose p.Audio
    if p.Pcm <> 0 then bufRelease p.Pcm
    p.Video <- None
    p.Audio <- None
    p.Pcm <- 0
    p.Written <- 0L
    p.Picture <- None
    p.Notify <- false
    p.Network <- 0
    p.Playing <- false
    p.Ended <- false
    p.Streaming <- false
    p.Seek <- -1L
    p.Buffering <- false
    p.Position <- 0L
    p.Duration <- -1L
    p.LastUpdate <- 0L
    p.Count <- 0

let close ctx =
    stop ctx
    for i = 0 to ctx.Created - 1 do
        Option.iter (reset ctx) ctx.Players.[i]
        ctx.Players.[i] <- None
    for i = 0 to ctx.Cached - 1 do ctx.Images.[i] <- None
    ctx.Cached <- 0
    ctx.Pixels <- 0
    ctx.Created <- 0
    ctx.Active <- false

let private error ctx p code =
    let loading = p.Network = 2 && p.Count > 0 && p.Events.[p.First].Name = "loadstart"
    reset ctx p
    if loading then
        p.Network <- 2
        enqueue p "loadstart" 0 0
    p.Network <- 3
    enqueue p "error" 0 code

let private each ctx action =
    for i = 0 to ctx.Created - 1 do Option.iter action ctx.Players.[i]

let resolve ctx id =
    let mutable picture = None
    if id > 0 && id <= ctx.Cached then picture <- ctx.Images.[id - 1]
    elif id > ctx.Images.Length then
        each ctx (fun p ->
            match p.Picture with
            | Some image when image.Id = id -> picture <- p.Picture
            | _ -> ())
    match picture with
    | Some image -> Some (image.Width, image.Height, image.Surface)
    | None -> None

// Keep intrinsic dimensions separate from backing-store dimensions. At most
// 2 MiB of still rasters plus four 512 KiB video surfaces live in one tab.
let private picture id (frame: Media.Frame) budget =
    let struct (w, h, stride) = scale frame.Width frame.Height budget
    let pixels = Array.zeroCreate<uint32> (w * h)
    for y = 0 to h - 1 do
        let row = min (frame.Height - 1) (y * stride + stride / 2) * frame.Width
        for x = 0 to w - 1 do
            let col = min (frame.Width - 1) (x * stride + stride / 2)
            pixels.[y*w+x] <- premultiply (Media.read32 frame ((row + col) * 4))
        if y % 64 = 63 then procCheckpoint () |> ignore
    { Id = id; Width = frame.Width; Height = frame.Height; Surface = Framebuffer.ofArray pixels w h }

let private image ctx input =
    let room = 524288 - ctx.Pixels
    if ctx.Cached = ctx.Images.Length || room <= 0 || input = noFrozenBuf || ctx.Decoder = noFrozenBuf then None
    else
        match Media.image ctx.Gate ctx.Decoder input with
        | None -> None
        | Some frame ->
            let pic = picture (ctx.Cached + 1) frame (min room (max 4096 (room / 2)))
            Media.release frame
            ctx.Images.[ctx.Cached] <- Some pic
            ctx.Cached <- ctx.Cached + 1
            ctx.Pixels <- ctx.Pixels + pic.Surface.W * pic.Surface.H
            Some pic

// Bound arithmetic on times originating in an isolated decoder before
// converting to PCM sample offsets. Negative duration denotes unknown.
let private maxTime = 3155760000000000L
let private pull t =
    if not t.Eof && Option.isNone t.Pending && not (Media.needsInput t.Session) then
        t.Pending <- Media.next t.Session
        t.Eof <- Option.isNone t.Pending && not (Media.needsInput t.Session)
    match t.Pending with
    | Some f -> f.PtsUs >= 0L && f.PtsUs <= maxTime
    | None -> not (Media.failed t.Session)

let private validDuration t =
    let us = Media.durationUs t.Session
    if us >= 0L && us <= maxTime then us else -1L

let private video ctx p t force =
    let mutable ok = true
    let mutable more = true
    let mutable left = 3
    while ok && more && left > 0 do
        ok <- pull t
        match t.Pending with
        | Some f when ok && (force || f.PtsUs <= p.Position) ->
            let step = if t.LastUs < 0L then 33333L else max 1L (f.PtsUs - t.LastUs)
            t.LastUs <- f.PtsUs
            t.EndUs <- f.PtsUs + step
            left <- left - 1
            // At most one raster conversion per turn. When late, discard
            // superseded credits without blitting or allocating pixels.
            more <- not force && left > 0 && t.EndUs < p.Position && (p.Duration < 0L || t.EndUs < p.Duration)
            if not more then
                ctx.Handle <- ctx.Handle + 1
                p.Picture <- Some (picture ctx.Handle f 131072)
            release t
        | _ -> more <- false
    ok

// Keep a short, time-addressed PCM history, including samples already sent
// to the driver's *future* periods. Flush/re-prime can then pause exactly at
// the hardware playhead without needing to seek a live compressed stream.
let private capacity = 32768L
let private pcmOffset n = int (n % capacity) * pcmFrameSize

let private writeSamples p until (source: Media.Frame option) start =
    let data = bufAddrPtr p.Pcm
    let mutable ok = true
    while ok && p.Written < until do
        let count = int (min (until - p.Written) (capacity - p.Written % capacity))
        let dst = kAdd data (pcmOffset p.Written)
        match source with
        | None -> kZero dst (count * pcmFrameSize)
        | Some f -> ok <- Media.copy f (int (p.Written - start) * 4) dst (count * 4)
        if ok then p.Written <- p.Written + int64 count
    ok

let private fillAudio p t target =
    let mutable more = true
    let mutable ok = true
    let mutable budget = 24
    while ok && more && budget > 0 && p.Written < target && not t.Eof do
        ok <- pull t
        match t.Pending with
        | Some f when ok ->
            if t.LastUs <> f.PtsUs then
                t.LastUs <- f.PtsUs
                t.EndUs <- packetStart p.Written f.PtsUs + int64 f.Samples |> micros
            let finish = frames t.EndUs
            let start = finish - int64 f.Samples
            if p.Written < start then ok <- writeSamples p (min target start) None 0L
            if ok && p.Written < finish then ok <- writeSamples p (min target finish) t.Pending start
            if p.Written >= finish then
                release t
                budget <- budget - 1
        | _ -> more <- false
    ok

let private finished = function None -> true | Some t -> t.Eof
let private ending = function None -> 0L | Some t -> t.EndUs
let private pending = function None -> true | Some t -> Option.isSome t.Pending || t.Eof

let private prepare ctx p =
    // OPEN on a chunk-fed stream can finish asynchronously; a missing track
    // is not a decode error if the other cursor opened successfully.
    let probe candidate =
        match candidate with
        | Some t when not (pull t) || t.Eof -> dispose t; None
        | _ -> candidate
    p.Video <- probe p.Video
    p.Audio <- probe p.Audio
    if Option.isNone p.Video && Option.isNone p.Audio then error ctx p 4
    elif pending p.Video && pending p.Audio then
        let mutable ok = true
        match p.Video with
        | Some t ->
            p.Duration <- validDuration t
            ok <- video ctx p t true
        | None -> ()
        match p.Audio with
        | Some t ->
            p.Duration <- max p.Duration (validDuration t)
            p.Pcm <- bufAllocTry (int capacity * 4)
            ok <- ok && p.Pcm > 0
        | None -> ()
        if not ok then error ctx p 3
        else
            p.Network <- 1
            enqueue p "loadedmetadata" 1 0
            enqueue p "durationchange" 1 0
            enqueue p "loadeddata" 4 0
            enqueue p "canplay" 4 0
            enqueue p "canplaythrough" 4 0
            if p.Playing then
                stop ctx
                ctx.Last <- int64 (nowUs ())
                enqueue p "playing" 4 0

// A nonblocking HTTP transfer begins before there is a byte to decode.
// The first grant must not erase commands received during that interval.
let private waiting p =
    p.Network = 2 && Option.isNone p.Video && Option.isNone p.Audio

let private beginLoad ctx p loop =
    reset ctx p
    p.Loop <- loop
    p.Network <- 2
    enqueue p "loadstart" 0 0

let private load ctx p input loop streaming =
    if not (waiting p) then beginLoad ctx p loop
    p.Streaming <- streaming
    let mutable loaded = 0
    each ctx (fun other -> if Option.isSome other.Audio || Option.isSome other.Video then loaded <- loaded + 1)
    if input = noFrozenBuf || ctx.Decoder = noFrozenBuf || loaded >= 4 then error ctx p 4
    else
        let openTrack which =
            let session =
                if streaming then Media.openFeed ctx.Gate ctx.Decoder input which
                else Media.openStream ctx.Gate ctx.Decoder input which
            Option.map track session
        p.Video <- openTrack 1
        p.Audio <- openTrack 2
        prepare ctx p

let private reposition ctx p at =
    let seek = function
        | None -> true
        | Some t ->
            release t
            t.Eof <- false
            t.LastUs <- -1L
            t.EndUs <- at
            Media.seek t.Session at
    if Option.isSome p.Audio then stop ctx
    p.Position <- at
    p.LastUpdate <- at
    p.Ended <- false
    p.Buffering <- false
    p.Written <- frames at
    let mutable ok = seek p.Video && seek p.Audio
    match p.Video with
    | Some t when ok -> ok <- video ctx p t true
    | _ -> ()
    if not ok then error ctx p 3
    ok

let private applySeek ctx p =
    if p.Network = 1 && not p.Streaming && p.Seek >= 0L then
        let at = if p.Duration < 0L then p.Seek else min p.Seek p.Duration
        p.Seek <- -1L
        if reposition ctx p at then
            enqueue p "timeupdate" 4 0
            enqueue p "seeked" 4 0

let private running p =
    p.Playing && p.Network = 1 && p.Seek < 0L && not p.Buffering

let private clock ctx =
    if ctx.Active then
        let now = int64 (nowUs ())
        let elapsed = now - ctx.Last
        ctx.Last <- now
        let mutable status = 0
        match ctx.Output with
        | Some output ->
            status <- WebAudio.poll output
            let advanced = micros (WebAudio.played output)
            each ctx (fun p -> if running p then p.Position <- p.Origin + advanced)
        | None ->
            each ctx (fun p -> if running p then p.Position <- p.Position + elapsed)
        if status <> 0 then
            stop ctx
            if status < 0 then ctx.Port <- None

let setActive ctx active =
    if active <> ctx.Active then
        clock ctx
        stop ctx
        ctx.Last <- int64 (nowUs ())
        ctx.Active <- active
        if active then each ctx (fun p -> if running p then p.Notify <- true)

let private mix ctx output =
    let first = WebAudio.sent output
    let mutable ready = true
    each ctx (fun p ->
        if running p && p.Gain > 0 && not (finished p.Audio) &&
           frames p.Origin + first + int64 pcmPeriodFrames > p.Written then ready <- false)
    if not ready then false
    else
        let h = bufAllocTry audPeriodBytes
        if h = 0 then false
        else
            let data = bufAddrPtr h
            kZero data audPeriodSize
            each ctx (fun p ->
                if running p && p.Pcm <> 0 && p.Gain > 0 then
                    let src = bufAddrPtr p.Pcm
                    let index = frames p.Origin + first
                    let count = int (min (int64 pcmPeriodFrames) (p.Written - index))
                    for i = 0 to count - 1 do
                        let pair = kRd32 src (pcmOffset (index + int64 i))
                        let off = i * pcmFrameSize
                        let old = kRd32 data off
                        let l = sampleLeft old + sampleLeft pair * p.Gain / 32768
                        let r = sampleRight old + sampleRight pair * p.Gain / 32768
                        kWr32 data off (stereo l r))
            WebAudio.submit output h

let private advance ctx p publish =
    let mutable ok = true
    match p.Audio with
    | Some t ->
        let current = frames p.Position
        p.Written <- max current p.Written
        ok <- fillAudio p t (current + int64 (16 * pcmPeriodFrames))
    | None -> ()
    match p.Video with
    | Some t when ok && publish -> ok <- video ctx p t false
    | _ -> ()
    if not ok then error ctx p 3
    else
        // A suspended AVIO request isn't EOF. Freeze this element's clock
        // instead of dropping media to catch up with a stalled download.
        let starved candidate =
            match candidate with
            | Some t -> Media.needsInput t.Session
            | None -> false
        let videoLate = starved p.Video && p.Position >= ending p.Video
        let ahead = p.Written - frames p.Position
        let audioLate = starved p.Audio && ahead < int64 (audPeriods * pcmPeriodFrames)
        let buffering = videoLate || audioLate
        if buffering <> p.Buffering then
            stop ctx
            p.Buffering <- buffering
            if buffering then enqueue p "waiting" 2 0
            else enqueue p "playing" 4 0
        let doneDecoding = finished p.Audio && finished p.Video
        if doneDecoding && p.Duration < 0L then
            p.Duration <- max (ending p.Audio) (ending p.Video)
            enqueue p "durationchange" 4 0
        if doneDecoding && p.Position >= p.Duration then
            if p.Loop then reposition ctx p 0L |> ignore
            else
                p.Position <- p.Duration
                p.Ended <- true
                p.Playing <- false
                enqueue p "timeupdate" 4 0
                enqueue p "ended" 4 0
        elif p.Position - p.LastUpdate >= 250000L then
            p.LastUpdate <- p.Position
            enqueue p "timeupdate" 4 0

// Return true while a document needs media turns, including the last turn
// which publishes ended/error. Never wait for an HDA acknowledgement here.
let private pumpFor ctx resource =
    let mutable work = false
    if ctx.Active then
        clock ctx
        let mutable sound = false
        // Only the element being polled may publish a new handle. An audio
        // refill or another element's poll must not invalidate a display list
        // that the VM is still assembling.
        for i = 0 to ctx.Created - 1 do
            match ctx.Players.[i] with
            | Some p ->
                if p.Network = 2 && not (waiting p) then prepare ctx p
                if p.Playing && p.Network = 1 && p.Seek < 0L then
                    work <- true
                    advance ctx p (i + 1 = resource)
                    if running p && p.Gain > 0 && (not (finished p.Audio) || p.Written > frames p.Position) then
                        sound <- true
                if p.Count > 0 || p.Network = 2 || p.Streaming then work <- true
            | None -> ()
        if not sound then stop ctx
        else
            match ctx.Output, ctx.Port with
            | None, Some port ->
                ctx.Output <- WebAudio.start port
                each ctx (fun p -> p.Origin <- p.Position)
            | _ -> ()
            match ctx.Output with
            | Some output ->
                let mutable more = true
                while more && WebAudio.hungry output do more <- mix ctx output
            | None -> ()
    work

let pump ctx =
    let work = pumpFor ctx 0
    each ctx (fun p -> p.Notify <- false)
    work

let progressEvent ctx =
    match ctx.Output with
    | Some output -> WebAudio.progressEvent output
    | None -> Never

// DMA advances the audio master clock. Without it, schedule actual video
// presentation, timeupdate and end times. Downloads wake via WebNet; an
// empty stream or an ignored notification must not keep a tab running.
let nextWake ctx =
    let mutable due =
        match ctx.Output with
        | Some output -> WebAudio.progressDeadline output
        | None -> deadlineNever
    if ctx.Active then
        each ctx (fun p ->
            if p.Notify then due <- deadlineInUs 0L<us>
            elif running p && ctx.Output.IsNone then
                let mutable at = p.LastUpdate + 250000L
                if p.Duration >= 0L && p.Duration > p.Position then at <- min at p.Duration
                match p.Video with
                | Some t when not t.Eof && not (Media.needsInput t.Session) ->
                    let pts = match t.Pending with Some f -> f.PtsUs | None -> t.EndUs
                    if pts > p.Position then at <- min at pts
                | _ -> ()
                due <- deadlineEarliest due (deadlineAtUs ((ctx.Last + max 0L (at - p.Position)) * 1L<us>)))
    due

let private append ctx p chunk final =
    let feed = function
        | Some t -> Media.append t.Session chunk final
        | None -> true
    let promote candidate =
        match candidate with
        | None -> None
        | Some t ->
            release t
            if Media.promote t.Session then Some t
            else dispose t; None
    if p.Streaming then
        if p.Buffering then p.Notify <- true
        if not (feed p.Audio && feed p.Video) then error ctx p 2
        elif final then
            // The immutable pages are now complete, including any trailing
            // MP4 index. Reopen in place, restoring random access and loop.
            p.Streaming <- false
            let hadVideo = Option.isSome p.Video
            let hadAudio = Option.isSome p.Audio
            p.Video <- promote p.Video
            p.Audio <- promote p.Audio
            if p.Network = 1 && ((hadVideo && Option.isNone p.Video) || (hadAudio && Option.isNone p.Audio)) then
                error ctx p 3
            elif Option.isNone p.Audio && Option.isNone p.Video then error ctx p 4
            elif p.Network = 2 then prepare ctx p
            else
                let duration = function Some t -> validDuration t | None -> -1L
                let us = max (duration p.Audio) (duration p.Video)
                if us <> p.Duration then
                    p.Duration <- us
                    enqueue p "durationchange" 4 0
                if p.Seek < 0L && p.Position <> 0L then reposition ctx p p.Position |> ignore
        elif p.Network = 2 then prepare ctx p

let private putInt (data: byte[]) pos n =
    for i = 0 to 3 do data.[pos+i] <- byte (n >>> (i*8))

let private putTime (data: byte[]) pos us =
    let n = System.BitConverter.DoubleToInt64Bits (float (max 0L us) / 1000000.0)
    for i = 0 to 7 do data.[pos+i] <- byte (n >>> (i*8))

let private putText (data: byte[]) pos (s: string) =
    putInt data pos s.Length
    for i = 0 to s.Length - 1 do
        data.[pos+4+i*2] <- byte s.[i]
        data.[pos+5+i*2] <- 0uy
    pos + 4 + s.Length * 2

let private notice p (data: byte[]) =
    if p.Count = 0 then data.[0] <- 12uy; 1
    else
        let event = p.Events.[p.First]
        let message =
            match event.Error with
            | 2 -> "Media download failed"
            | 3 -> "Media decode failed"
            | 4 -> "Unsupported media source"
            | _ -> ""
        if data.Length < 21 + (event.Name.Length + message.Length) * 2 then -1
        else
            p.First <- (p.First + 1) % p.Events.Length
            p.Count <- p.Count - 1
            if p.Count > 0 then p.Notify <- true
            data.[0] <- 13uy
            let pos = putText data 1 event.Name
            putInt data pos event.Ready
            putInt data (pos+4) event.Network
            putInt data (pos+8) event.Error
            putText data (pos+12) message

let private progress p (data: byte[]) =
    let struct (id, w, h) =
        match p.Picture with
        | Some pic -> struct (pic.Id, pic.Width, pic.Height)
        | None -> struct (0, 0, 0)
    data.[0] <- 24uy
    // Keep a paused element on VmEntry's pending list until the transfer
    // settles: a late duration change or network error still belongs to it.
    putInt data 1 (if p.Streaming then 2 else p.Network)
    putInt data 5 w
    putInt data 9 h
    putTime data 13 (if p.Seek >= 0L then p.Seek else p.Position)
    putTime data 21 p.Duration
    data.[29] <- if p.Playing then 0uy else 1uy
    putInt data 30 id
    putInt data 34 w
    putInt data 38 h
    42

let private play ctx p =
    if p.Network = 0 || p.Network = 3 then error ctx p 4
    elif not p.Playing && (not p.Ended || reposition ctx p 0L) then
        clock ctx
        stop ctx
        p.Playing <- true
        p.LastUpdate <- p.Position
        if p.Network = 1 then enqueue p "playing" 4 0

let private pause ctx p =
    if p.Playing then
        clock ctx
        if Option.isSome p.Audio then stop ctx
        p.Playing <- false
        enqueue p "pause" (if p.Network = 1 then 4 else 0) 0

// Raw Browser.VmWire query and reply bytes. URL resolution and transfer
// happen in the browser, never in the decoder or this capability adapter.
let request ctx (data: byte[]) size input (response: byte[]) =
    let intAt i = BitConverter.ToInt32(data, i)
    let number i = System.BitConverter.Int64BitsToDouble (BitConverter.ToInt64(data, i))
    let success () = response.[0] <- 9uy; 1
    let failure (message: string) =
        if response.Length < 5 + 2 * message.Length then -1
        else
            response.[0] <- 2uy
            putText response 1 message
    let validUrl start tail =
        size >= start + 4 + tail && (size - start - 4 - tail) % 2 = 0 &&
        intAt start = (size - start - 4 - tail) / 2
    if size < 1 || size > data.Length || response.Length = 0 then -1
    else
        match int data.[0] with
        | 7 when response.Length >= 13 && (size = 1 || validUrl 1 0) ->
            match image ctx input with
            | None -> failure "Image decode failed"
            | Some pic ->
                response.[0] <- 7uy
                putInt response 1 pic.Id
                putInt response 5 pic.Width
                putInt response 9 pic.Height
                13
        | 10 when size = 1 && response.Length >= 5 ->
            if ctx.Created = ctx.Players.Length then failure "Media resource limit"
            else
                ctx.Players.[ctx.Created] <- Some (player ())
                ctx.Created <- ctx.Created + 1
                response.[0] <- 11uy
                putInt response 1 ctx.Created
                5
        | tag when size >= 5 ->
            let id = intAt 1
            match (if id > 0 && id <= ctx.Created then ctx.Players.[id-1] else None) with
            | None -> failure "Unknown media resource"
            | Some p ->
                match tag with
                | 11 when validUrl 5 1 && data.[size-1] <= 1uy ->
                    load ctx p input (data.[size-1] = 1uy) false
                    applySeek ctx p
                    success ()
                | 12 when size = 5 -> play ctx p; success ()
                | 13 when size = 5 -> pause ctx p; success ()
                | 14 when size = 9 -> error ctx p 4; success ()
                | 16 when size = 5 -> notice p response
                | 24 when size = 5 && response.Length >= 42 ->
                    pumpFor ctx id |> ignore
                    progress p response
                | 25 when size = 6 && data.[5] <= 1uy -> p.Loop <- data.[5] = 1uy; success ()
                | 26 when size = 5 -> reset ctx p; success ()
                | 207 when size = 13 ->
                    let seconds = number 5
                    if not (seconds >= 0.0 && seconds <= float maxTime / 1000000.0) then failure "Invalid media time"
                    else
                        if p.Network = 1 || p.Network = 2 then
                            clock ctx
                            if running p then stop ctx
                            p.Seek <- int64 (seconds * 1000000.0)
                            enqueue p "seeking" (if p.Network = 1 then 4 else 0) 0
                            applySeek ctx p
                        success ()
                | 208 when size = 14 && data.[5] <= 1uy ->
                    let volume = number 6
                    if not (volume >= 0.0 && volume <= 1.0) then failure "Invalid volume"
                    else
                        let gain = if data.[5] = 1uy then 0 else int (volume * 32768.0 + 0.5)
                        if gain <> p.Gain && p.Playing && Option.isSome p.Audio then
                            clock ctx
                            stop ctx
                        p.Gain <- gain
                        success ()
                | 209 when size = 6 && data.[5] <= 1uy ->
                    load ctx p input (data.[5] = 1uy) true
                    success ()
                | 210 when size = 6 && data.[5] <= 1uy ->
                    append ctx p input (data.[5] = 1uy)
                    applySeek ctx p
                    success ()
                | 211 when size = 5 -> error ctx p 2; success ()
                | 212 when size = 6 && data.[5] <= 1uy -> beginLoad ctx p (data.[5] = 1uy); success ()
                | _ -> -1
        | _ -> -1
