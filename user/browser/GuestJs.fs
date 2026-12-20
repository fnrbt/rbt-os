// A portable execution tier for a closed subset of Js.Compile.JsIR. The image
// contains data only: BLV4 import slots, CSS rules and fixed-width instructions.
// Each activation has a bounded stack and exclusively forward branches.
module GuestJs

open Rbt.Stdlib

let magic = 0x014A4252 // RBJ, version 1
let maxImage = 65536
let maxNodes = 64
let maxVariables = 64
let private maxStack = 64

// JS values: signed 16-bit exact integers, distinct singleton tags and interned
// strings. One-byte strings use their code unit as the atom index.
let undefined = 65532
let jsFalse = 65533
let jsTrue = 65534
let atom = 65536
let private boolean b = if b then jsTrue else jsFalse
let private truth v = v <> 0 && v <> undefined && v <> jsFalse && v <> atom

module Op =
    [<Literal>]
    let Push = 1
    [<Literal>]
    let Read = 2
    [<Literal>]
    let Write = 3
    [<Literal>]
    let Drop = 4
    [<Literal>]
    let Equal = 5
    [<Literal>]
    let Not = 6
    [<Literal>]
    let Plus = 7
    [<Literal>]
    let Minus = 8
    [<Literal>]
    let Times = 9
    [<Literal>]
    let Jump = 10
    [<Literal>]
    let BranchFalse = 11
    [<Literal>]
    let And = 12
    [<Literal>]
    let Or = 13
    [<Literal>]
    let Key = 14
    [<Literal>]
    let Shift = 15
    [<Literal>]
    let Prevent = 16
    [<Literal>]
    let Prevented = 17
    [<Literal>]
    let Contains = 18
    [<Literal>]
    let Toggle = 19
    [<Literal>]
    let Add = 20
    [<Literal>]
    let Remove = 21

// Same primitive ABI as App.BrowserDomBridge. No native function addresses
// cross the boundary. The relocation operands are the original snapshot slots.
let eventImports () =
    [| "managed:browser_vm_next_event"; "managed:browser_vm_finish_event"
       "managed:browser_event_current_type"; "managed:browser_event_i32"
       "managed:browser_event_u16"; "managed:browser_event_u8" |]

type private Events = {
    Slots: int[]
    Calls: int[]
    Payload: byte[]
    mutable Pending: bool
    mutable Current: int
}

let private invoke ev index offset =
    let data = ev.Payload
    match ev.Slots.[ev.Calls.[index]] with
    | 1 ->
        ev.Current <- if ev.Pending then 0x11 else 0 // NativeBridge.KeyboardEvent
        ev.Pending <- false
        ev.Current
    | 2 -> ev.Current <- 0; 1
    | 3 -> ev.Current
    | _ when ev.Current = 0 || offset < 0 -> 0
    | 4 when offset <= data.Length - 4 -> BitConverter.ToInt32(data, offset)
    | 5 when offset <= data.Length - 2 -> int data.[offset] ||| (int data.[offset+1] <<< 8)
    | 6 when offset < data.Length -> int data.[offset]
    | _ -> 0

// Restore the snapshot's actual key/slot section. Unneeded slots remain
// unbound: neither JS nor a package can name an arbitrary managed callback.
let private restore (image: byte[]) =
    let word i = BitConverter.ToInt32(image, i)
    let count = word 4
    let names = eventImports ()
    if count < names.Length || count > 8192 || count > image.Length / 9 then None
    else
        let slots = Array.zeroCreate<int> count
        let calls = Array.zeroCreate<int> names.Length
        let mutable valid = true
        let mutable cursor = 8
        let mutable i = 0
        while valid && i < count do
            let n = if cursor <= image.Length - 4 then word cursor else 0
            cursor <- cursor + 4
            if n < 1 || n > image.Length - cursor - 4 || word (cursor + n) <> i then valid <- false
            else
                for j = 0 to names.Length - 1 do
                    let name = names.[j]
                    if name.Length = n then
                        let mutable k = 0
                        while k < n && int image.[cursor+k] = int name.[k] do k <- k + 1
                        if k = n then
                            if calls.[j] <> 0 then valid <- false
                            slots.[i] <- j + 1
                            calls.[j] <- i + 1
                cursor <- cursor + n + 4
                i <- i + 1
        for j = 0 to calls.Length - 1 do
            if not valid || cursor > image.Length - 4 || calls.[j] = 0 || word cursor <> calls.[j] - 1 then valid <- false
            else
                calls.[j] <- calls.[j] - 1
                cursor <- cursor + 4
        if not valid then None
        else Some (cursor, { Slots = slots; Calls = calls; Payload = Array.zeroCreate 21; Pending = false; Current = 0 })

type Page = private {
    Image: byte[]
    Events: Events
    Classes: int[]
    Profile: int
    Styles: int
    Code: int
    Down: int
    Up: int
    Variables: int[]
    Stack: int[]
    mutable Key: int
    mutable Shift: bool
    mutable Prevented: bool
}

let private mask token = 1 <<< (token &&& 255)
let private contains page token = (page.Classes.[token >>> 8] &&& mask token) <> 0
let side page = if contains page page.Profile then 1 else 0
let private setClass page token on =
    let index = token >>> 8
    let bits = page.Classes.[index]
    page.Classes.[index] <- if on then bits ||| mask token else bits &&& ~~~(mask token)

let private validToken nodes token = token >= 0 && token >>> 8 < nodes && (token &&& 255) < 32

let private execute page start limit =
    let stack = page.Stack
    let mutable pc = start
    let mutable sp = 0
    let mutable ok = true
    while ok && pc < limit do
        let ins = BitConverter.ToInt32(page.Image, pc)
        let op = ins &&& 255
        let arg = ins >>> 8
        pc <- pc + 4
        let previous = if sp > 0 then stack.[sp-1] else undefined
        let push v =
            if sp = stack.Length then ok <- false
            else stack.[sp] <- v; sp <- sp + 1
        match op with
        | Op.Push -> push arg
        | Op.Read -> push page.Variables.[arg]
        | Op.Write when sp > 0 -> page.Variables.[arg] <- previous
        | Op.Drop when sp > 0 -> sp <- sp - 1
        | Op.Equal when sp >= 2 ->
            sp <- sp - 1
            stack.[sp-1] <- boolean (stack.[sp-1] = previous)
        | Op.Not when sp > 0 -> stack.[sp-1] <- boolean (not (truth previous))
        | Op.Plus | Op.Minus | Op.Times when sp >= 2 ->
            sp <- sp - 1
            let left = stack.[sp-1]
            if previous > 32767 || left > 32767 then ok <- false
            else
                let n = if op = Op.Plus then left + previous elif op = Op.Minus then left - previous else left * previous
                if n < -32768 || n > 32767 then ok <- false else stack.[sp-1] <- n
        | Op.Jump -> pc <- pc + arg * 4
        | Op.BranchFalse when sp > 0 ->
            sp <- sp - 1
            if not (truth previous) then pc <- pc + arg * 4
        | Op.Or | Op.And when sp > 0 ->
            if truth previous = (op = Op.Or) then pc <- pc + arg * 4 else sp <- sp - 1
        | Op.Key -> push (atom + page.Key)
        | Op.Shift -> push (boolean page.Shift)
        | Op.Prevent -> page.Prevented <- true; push undefined
        | Op.Prevented -> push (boolean page.Prevented)
        | Op.Contains -> push (boolean (contains page arg))
        | Op.Toggle ->
            let on = not (contains page arg)
            setClass page arg on
            push (boolean on)
        | Op.Add | Op.Remove -> setClass page arg (op = Op.Add); push undefined
        | _ -> ok <- false
    ok && sp = 0 && pc = limit

// Forward branches let us verify every possible stack depth at load time in
// one pass. An edge may not leave its function or disagree with another edge.
let private checkCode page start limit =
    let count = (limit - start) / 4
    let depth = Array.create (count + 1) 255uy
    depth.[0] <- 0uy
    let edge target n =
        if target < 0 || target > count || n < 0 || n > maxStack then false
        elif depth.[target] <> 255uy then int depth.[target] = n
        else depth.[target] <- byte n; true
    let mutable pc = 0
    let mutable valid = true
    while valid && pc < count do
        let ins = BitConverter.ToInt32(page.Image, start + pc * 4)
        let arg = ins >>> 8
        let n = int depth.[pc]
        pc <- pc + 1
        valid <-
            match ins &&& 255 with
            | Op.Push ->
                arg >= -32768 && (arg <= 32767 || arg = undefined || arg = jsTrue || arg = jsFalse || arg >= atom) &&
                edge pc (n+1)
            | Op.Read -> arg >= 0 && arg < page.Variables.Length && edge pc (n+1)
            | Op.Write -> arg >= 0 && arg < page.Variables.Length && n > 0 && edge pc n
            | Op.Jump -> arg >= 0 && edge (pc+arg) n
            | Op.BranchFalse -> arg >= 0 && edge (pc+arg) (n-1) && edge pc (n-1)
            | Op.Or | Op.And -> arg >= 0 && edge (pc+arg) n && edge pc (n-1)
            | Op.Contains | Op.Toggle | Op.Add | Op.Remove ->
                validToken page.Classes.Length arg && mask arg <> 1 && edge pc (n+1)
            | Op.Key | Op.Shift | Op.Prevent | Op.Prevented -> start >= page.Down && arg = 0 && edge pc (n+1)
            | Op.Drop -> arg = 0 && edge pc (n-1)
            | Op.Not -> arg = 0 && n > 0 && edge pc n
            | Op.Equal | Op.Plus | Op.Minus | Op.Times -> arg = 0 && n >= 2 && edge pc (n-1)
            | _ -> false
    valid && depth.[count] = 0uy

// Seven header words: node count, persisted class, rule count, variable count,
// script size, keydown size and total size (instruction counts).
let private decode (image: byte[]) =
    let word i = BitConverter.ToInt32(image, i)
    if image.Length < 8 || image.Length > maxImage || word 0 <> magic then None
    else
        match restore image with
        | Some (p, events) when p <= image.Length - 28 ->
            let nodes = word p
            let profile = word (p+4)
            let rules = word (p+8)
            let variables = word (p+12)
            let init = word (p+16)
            let down = word (p+20)
            let words = word (p+24)
            let styles = p + 28
            let code = styles + rules * 28
            if nodes < 1 || nodes > maxNodes || not (validToken nodes profile) || mask profile = 1 ||
               rules < 1 || rules > (image.Length - styles) / 28 || variables < 0 || variables > maxVariables ||
               (image.Length - code) % 4 <> 0 || words <> (image.Length-code) / 4 ||
               init < 0 || init > words || down < 0 || down > words - init then None
            else
                let page =
                    { Image = image; Events = events; Classes = Array.zeroCreate nodes; Profile = profile
                      Styles = styles; Code = code; Down = code + init * 4; Up = code + (init + down) * 4
                      Variables = Array.create variables undefined; Stack = Array.zeroCreate maxStack
                      Key = 0; Shift = false; Prevented = false }
                let mutable valid = true
                let mutable last = -1
                for i = 0 to rules - 1 do
                    let pos = styles + i * 28
                    let token = word pos
                    let props = word (pos+4)
                    if not (validToken nodes token) || token >>> 8 < last || props < 1 || props > 31 then valid <- false
                    last <- token >>> 8
                    for j = 2 to 5 do
                        let n = word (pos+j*4)
                        if n < 0 || n > 65535 then valid <- false
                if valid && checkCode page code page.Down && checkCode page page.Down page.Up &&
                   checkCode page page.Up image.Length then Some page
                else None
        | _ -> None

let validate image = (decode image).IsSome

let load image initialSide =
    match decode image with
    | Some page when execute page page.Code page.Down ->
        if initialSide = 1 then setClass page page.Profile true
        Some page
    | _ -> None

// NativeBridge.writeKeyboardPayload, one printable ASCII code unit. The event
// slot is occupied until finish_event even when executing a handler fails.
let private dispatch page kind key shift =
    let ev = page.Events
    let data = ev.Payload
    data.[0] <- byte kind
    data.[2] <- byte (int data.[2] % 255 + 1)
    data.[14] <- byte key
    data.[16] <- if shift then 2uy else 0uy
    data.[18] <- 1uy
    data.[20] <- byte key
    ev.Pending <- true
    let next = invoke ev 0 0
    let valid = next = 0x11 && invoke ev 2 0 = next && invoke ev 3 2 > 0 && invoke ev 4 18 = 1
    let sub = invoke ev 4 0
    page.Key <- invoke ev 5 20
    page.Shift <- invoke ev 4 16 &&& 2 <> 0
    page.Prevented <- false
    let ok = valid && (if sub = 1 then execute page page.Down page.Up else execute page page.Up page.Image.Length)
    invoke ev 1 0 = 1 && ok

let input page key shift =
    key >= 32 && key < 127 && dispatch page 1 key shift && dispatch page 2 key shift

// Select class-dependent CSS declarations on the live DOM, not a precomputed
// list of frames. Rules are sorted by node, specificity then source order.
let draw page fill =
    let word i = BitConverter.ToInt32(page.Image, i)
    let mutable pos = page.Styles
    while pos < page.Code do
        let node = word pos >>> 8
        let mutable x = 0
        let mutable y = 0
        let mutable w = 0
        let mutable h = 0
        let mutable rgba = 0u
        while pos < page.Code && word pos >>> 8 = node do
            let token = word pos
            if mask token = 1 || contains page token then
                let bits = word (pos + 4)
                if bits &&& 1 <> 0 then x <- word (pos+8)
                if bits &&& 2 <> 0 then y <- word (pos+12)
                if bits &&& 4 <> 0 then w <- word (pos+16)
                if bits &&& 8 <> 0 then h <- word (pos+20)
                if bits &&& 16 <> 0 then rgba <- uint32 (word (pos+24))
            pos <- pos + 28
        if w > 0 && h > 0 && rgba >>> 24 <> 0u then fill x y w h rgba
