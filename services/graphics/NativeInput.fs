/// One adapter per directed native window lane. Only the adapter knows the
/// evdev layout and focus state; the optional IME gets normalized text keys.
module NativeInput

module Wire = WindowWire

type Session =
    private { Send: int64 -> int64
              Trace: bool
              mutable Source: int
              mutable Focused: bool
              mutable TextOnly: bool
              mutable Active: bool
              mutable Composing: bool
              mutable Lease: int64
              mutable Caret: int64
              mutable Panel: bool
              mutable Presented: bool
              mutable Dirty: bool
              mutable Serial: int
              mutable Actor: ActorInstance option }

let create send trace =
    { Send = send; Trace = trace; Source = 0; Focused = false; TextOnly = false
      Active = false; Composing = false; Actor = None; Lease = 0L; Caret = 0L
      Panel = false; Presented = false; Dirty = false; Serial = -1 }

let private live status = status = Wire.idle || status = Wire.redraw

let revoke session =
    if session.Active then
        Option.iter rtActorClose session.Actor
        session.Actor <- None
        session.Panel <- false
        session.Dirty <- session.Presented
        session.Composing <- false
        session.Active <- false
        if session.Trace then putS "[IME] revoke\n"

let focus session inside =
    if not inside then revoke session
    session.Focused <- inside
    session.Send (Wire.focus (if inside then 1 else 0))

let source session id lease status =
    if id < 0 || id > 4 then Wire.fault
    else
        if lease <> session.Lease || id <> session.Source then
            revoke session
            session.Lease <- lease
            session.Source <- id
            if session.Trace then
                putS "[IME] source "
                putd id
                nl ()
        status

// This rectangle is local to the granted window. Only the compositor can
// translate it to desktop coordinates or place a separate candidate raster.
let refresh session width height status =
    if not (live status) then status
    else
        let target = session.Send Wire.textTarget
        if target = Wire.idle && not session.TextOnly then status
        elif target = Wire.textInactive then
            session.TextOnly <- true
            revoke session
            status
        elif Wire.tag target <> Wire.caretTag || not session.Focused then Wire.fault
        else
            session.TextOnly <- true
            let w = Wire.width target
            let h = Wire.height target
            if w = 0 || h = 0 || Wire.x target + w > width || Wire.y target + h > height then
                revoke session
                status
            else
                if session.Caret <> target then
                    session.Caret <- target
                    if session.Panel then session.Dirty <- true
                if session.Active then status
                else
                    session.Active <- true
                    // An empty snapshot may change nothing. Its idle reply must
                    // not hide a redraw that is already pending.
                    let reply = session.Send Wire.textDone
                    if reply = Wire.idle then status else reply

let private invoke actor word =
    match rtActorCall actor word with
    | Some reply -> reply
    | None -> ImeWire.fault

let cancel session =
    if not session.Composing then Wire.idle
    else
        session.Composing <- false
        session.Panel <- false
        session.Dirty <- session.Presented
        match session.Actor with
        | Some actor when invoke actor ImeWire.reset = 0L -> session.Send Wire.textDone
        | _ -> Wire.fault

let private append session field value =
    let emit b = session.Send (Wire.textByte field b) = Wire.idle
    let tail shift = emit (128 ||| ((value >>> shift) &&& 63))
    if value < 128 then emit value
    elif value < 2048 then emit (192 ||| (value >>> 6)) && tail 0
    elif value < 65536 then emit (224 ||| (value >>> 12)) && tail 6 && tail 0
    else emit (240 ||| (value >>> 18)) && tail 12 && tail 6 && tail 0

let private publish session actor panel =
    let mutable run = 0
    let mutable bytes = 0
    let mutable first = 0
    let mutable last = 0
    let mutable ok = true
    let mutable word = invoke actor ImeWire.next
    session.Composing <- false
    while ok && word <> 0L do
        let next = ImeWire.field word
        let cp = int word
        if next < run || next > 3 || not (Wire.validScalar cp) then
            ok <- false
        else
            if next <> run then
                if next = 1 then first <- bytes
                if next = 3 then bytes <- 0
                run <- next
            bytes <- bytes + (if cp < 128 then 1 elif cp < 2048 then 2 elif cp < 65536 then 3 else 4)
            if run = 1 then last <- bytes
            if run < 3 then session.Composing <- true
            ok <- bytes <= 1024 && append session (if run = 3 then 1 else 0) cp
            if ok then word <- invoke actor ImeWire.next
    session.Panel <- panel
    session.Dirty <- session.Presented || panel
    if ok then session.Send (Wire.textRange first last) else Wire.fault

// Candidate control and frame acknowledgements share one reply lane. Keep
// only the latest desired panel until the application's frame credit returns.
let syncPanel session client sid serial paint status =
    if serial <> session.Serial then
        session.Serial <- serial
        if session.Panel then session.Dirty <- true
    if not session.Dirty || not (live status) || gpuFramePending client then status
    else
        session.Dirty <- false
        let submit w h buffer =
            gpuSetCandidate client sid serial session.Lease session.Caret w h buffer
        let present actor (maxW: int) (maxH: int) =
            let size = invoke actor (ImeWire.panel 1 maxW maxH)
            let w = Wire.width size
            let h = Wire.height size
            if Wire.tag size <> Wire.damageTag || w < 1 || w > maxW || h < 1 || h > maxH then -1
            else
                let buffer = bufAllocTry (w * h * 4)
                if buffer = 0 then -1
                else
                    let result = if paint actor buffer w h then submit w h buffer else -1
                    bufRelease buffer
                    result
        let reply =
            match session.Actor with
            | Some actor when session.Panel ->
                let first = present actor ImeWire.maxWidth ImeWire.maxHeight
                if first <= 1 then first
                else
                    // The compositor returned its limits: lay out again once.
                    let fitW = min ImeWire.maxWidth (first >>> 14)
                    let fitH = min ImeWire.maxHeight (first &&& 16383)
                    let second = present actor fitW fitH
                    if second <= 1 then second
                    // Geometry moved again; do not leave the previous raster up.
                    elif submit 0 0 0 < 0 then -1
                    else 0
            | _ -> submit 0 0 0
        session.Presented <- reply = 1 && session.Panel
        if reply < 0 then Wire.fault else status

let private feed session key =
    if session.Actor.IsNone then
        match rtActorOpen 14 with
        | Some actor ->
            if invoke actor (ImeWire.select session.Source) = 0L then session.Actor <- Some actor
            else rtActorClose actor
        | None -> ()
    match session.Actor with
    | None -> Wire.fault
    | Some actor ->
        let reply = invoke actor (int64 key)
        if reply = ImeWire.ignored then ImeWire.ignored
        elif reply = 0L || reply = 1L then publish session actor (reply = 1L)
        else Wire.fault

let private russian code shift =
    let row (lower: string) (upper: string) start =
        int ((if shift then upper else lower).[code - start])
    if code >= 2 && code <= 13 then row "1234567890-=" "!\"№;%:?*()_+" 2
    elif code >= 16 && code <= 27 then row "йцукенгшщзхъ" "ЙЦУКЕНГШЩЗХЪ" 16
    elif code >= 30 && code <= 41 then row "фывапролджэё" "ФЫВАПРОЛДЖЭЁ" 30
    elif code >= 44 && code <= 53 then row "ячсмитьбю." "ЯЧСМИТЬБЮ," 44
    elif code = 43 then (if shift then 47 else 92)
    elif code = 57 then 32
    else 0

let private translate source code shift =
    match code with
    | 1 -> 27
    | 14 -> 8
    | 15 -> Wire.editTab
    | 28 | 96 -> 13
    | 111 -> 127
    | 108 -> Wire.editDown
    | 103 -> Wire.editUp
    | 105 -> Wire.editLeft
    | 106 -> Wire.editRight
    | 102 -> Wire.editHome
    | 107 -> Wire.editEnd
    | _ when source = 4 -> russian code shift
    | _ ->
        match KeyMap.translate (code + 8) shift with
        | Some s when s.Length = 1 -> int s.[0]
        | _ -> 0

let key session code value mods =
    if not session.Focused then Wire.idle
    elif not session.TextOnly then session.Send (Wire.key code value mods)
    elif value = 0 || mods &&& 0xdd <> 0 then Wire.idle
    else
        let shift = mods &&& 0x22 <> 0
        let k = translate session.Source code shift
        let japanese = session.Source = 3 && session.Composing
        let imeKey =
            if japanese && code = 64 then 0x110008
            elif japanese && k = 13 && shift then 0x110007
            elif japanese && k = Wire.editLeft then (if shift then 0x110005 else 0x110003)
            elif japanese && k = Wire.editRight then (if shift then 0x110006 else 0x110004)
            elif session.Composing && k = Wire.editDown then 0x110001
            elif session.Composing && k = Wire.editUp then 0x110002
            else k
        if imeKey = 0 || (not session.Active && k <> Wire.editTab) then Wire.idle
        else
            let result =
                if session.Source >= 1 && session.Source <= 3 && imeKey <> 127 && imeKey < Wire.editLeft then feed session imeKey
                else ImeWire.ignored
            if result <> ImeWire.ignored then result
            else
                let cleared = cancel session
                if not (live cleared) then cleared
                elif k >= 32 && k <= 0x10ffff && k <> 127 then
                    if append session 1 k then session.Send Wire.textDone else Wire.fault
                else session.Send (Wire.edit k)
