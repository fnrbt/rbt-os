module Seat

open SeatWire

type private Source =
    { mutable Dx: int
      mutable Dy: int
      mutable AbsX: int
      mutable AbsY: int
      mutable Mods: int
      mutable EatKey: int }

let private clamp maximum n = min maximum (max 0 n)

let private coordinate limit previous relative absolute =
    if absolute < 0 then clamp (limit - 1) (previous + relative)
    else int ((int64 absolute * int64 (limit - 1) + 16383L) / 32767L)

let private pending s =
    if s.Dx <> 0 || s.Dy <> 0 || s.AbsX >= 0 || s.AbsY >= 0 then 1L else 0L

let private suppress s code phase =
    if s.EatKey <> 0 && code = s.EatKey then
        if phase = 0 then s.EatKey <- 0
        true
    else false

let private updateMods mods modifier phase =
    if phase = 0 then mods &&& (~~~modifier) else mods ||| modifier

// Super, optionally with Shift. Ctrl or Alt leaves the chord to the seat.
let private shellChord mods = mods &&& 0x88 <> 0 && mods &&& 0x55 = 0

let private physicalKey s usage phase target shellSpace =
    if suppress s usage phase then Suppress
    elif target = 2 && usage <= 255 then Console
    elif shellSpace && target = 1 && phase = 1 && usage = 0x2c && shellChord s.Mods then Forward
    elif phase = 1 && usage = 0x2c &&
         (s.Mods &&& 0x88 <> 0 || (s.Mods &&& 0x11 <> 0 && s.Mods &&& 0x22 <> 0)) then
        s.EatKey <- usage
        CycleSource
    elif target <> 1 then Suppress
    elif phase = 1 && s.Mods &&& 0x44 <> 0 &&
         (usage = 0x28 || (usage = 0x29 && s.Mods &&& 0x11 <> 0)) then
        s.EatKey <- usage
        if usage = 0x28 then Fullscreen else Unfocus
    else Forward

// The shell has first refusal after suppression. Only a shortcut actually
// accepted by the host is armed for repeat/release suppression (Handled).
let private hostedKey s code phase mods =
    if suppress s code phase then Suppress
    elif phase <> 1 then Forward
    elif code = 15 && mods &&& 0x44 <> 0 then Cycle
    elif mods &&& 0x88 <> 0 then
        if mods &&& 0x22 <> 0 then ShiftShortcut else Shortcut
    else Forward

let create () =
    let mutable sources: Source[] = [||]
    let mutable consoleMods = 0
    let mutable width = 0
    let mutable height = 0
    let mutable x = 0
    let mutable y = 0
    let position () = (int64 y <<< 32) ||| int64 x
    let dispatch op arg data =
        if op = Sources && data >= 0 && data <= 0x1000000 then
            sources <- Array.zeroCreate data
            for i = 0 to data - 1 do
                sources.[i] <- { Dx = 0; Dy = 0; AbsX = -1; AbsY = -1; Mods = 0; EatKey = 0 }
            consoleMods <- 0
            0L
        elif op = Screen then
            let w = arg
            let h = data &&& 0x3fffffff
            if w = 0 || h = 0 then -1L
            else
                x <- if width = 0 then w / 2 else min x (w - 1)
                y <- if height = 0 then h / 2 else min y (h - 1)
                width <- w
                height <- h
                position ()
        elif op = ReleaseConsole then
            let mods = consoleMods
            consoleMods <- 0
            int64 mods
        elif op = ParentKey && sources.Length = 1 then
            int64 (hostedKey sources.[0] data (arg >>> 8) (arg &&& 255))
        elif op = ParentPointer && sources.Length = 1 && width > 0 then
            let s = sources.[0]
            s.Dx <- clamp (width - 1) ((arg <<< 8) >>> 8) - x
            s.Dy <- clamp (height - 1) (data >>> 8) - y
            pending s
        elif arg >= sources.Length then -1L
        else
            let s = sources.[arg]
            match op with
            | RelativeX -> s.Dx <- s.Dx + data; pending s
            | RelativeY -> s.Dy <- s.Dy + data; pending s
            | AbsoluteX -> s.AbsX <- clamp 32767 data; pending s
            | AbsoluteY -> s.AbsY <- clamp 32767 data; pending s
            | Apply when width > 0 ->
                x <- coordinate width x s.Dx s.AbsX
                y <- coordinate height y s.Dy s.AbsY
                s.Dx <- 0
                s.Dy <- 0
                s.AbsX <- -1
                s.AbsY <- -1
                position ()
            | Key ->
                let usage = data &&& 65535
                let phase = (data >>> 16) &&& 3
                let modifier = if usage >= 0xe0 && usage <= 0xe7 then 1 <<< (usage - 0xe0) else 0
                s.Mods <- updateMods s.Mods modifier phase
                let result = physicalKey s usage phase ((data >>> 18) &&& 3) (data &&& ShellSpace <> 0)
                if result = Console then consoleMods <- updateMods consoleMods modifier phase
                int64 ((s.Mods <<< 8) ||| result)
            | Handled -> s.EatKey <- data; 0L
            | Blur ->
                s.EatKey <- 0
                s.Mods <- 0
                0L
            | _ -> -1L
    struct (dispatch, position)
