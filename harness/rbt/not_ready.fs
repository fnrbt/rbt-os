// Keep the allocator definitions before the union and sentinel, as in the
// original repro. Byte offsets into a word array replace kernel addresses.
let arenaStart = 8
let arenaEnd = 80
let mutable arenaOff = arenaStart
let arena = Array.zeroCreate<int> (arenaEnd / 4)
let freeLists = Array.zeroCreate<int> 32

let align8 (n: int) = (n + 7) &&& ~~~7
let readWord (addr: int) = arena.[addr / 4]
let writeWord (addr: int) (value: int) = arena.[addr / 4] <- value

let allocMessage (payloadSize: int) =
    let totalSize = align8 (8 + payloadSize)
    if totalSize <= 256 then
        let idx = totalSize / 8 - 1
        let head = freeLists.[idx]
        if head <> 0 then
            freeLists.[idx] <- readWord head
            writeWord head 1
            writeWord (head + 4) payloadSize
            head
        else
            if arenaOff + totalSize > arenaEnd then 0
            else
                let addr = arenaOff
                arenaOff <- addr + totalSize
                writeWord addr 1
                writeWord (addr + 4) payloadSize
                addr
    else 0

let payload (msg: int) = msg + 8
let size (msg: int) = readWord (msg + 4)
let refCount (msg: int) = readWord msg
let addRef (msg: int) = writeWord msg (refCount msg + 1)

let release (msg: int) =
    let rc = refCount msg - 1
    if rc <= 0 then
        let totalSize = align8 (8 + size msg)
        if totalSize <= 256 then
            let idx = totalSize / 8 - 1
            writeWord msg freeLists.[idx]
            freeLists.[idx] <- msg
    else writeWord msg rc

let writeI32 (msg: int) (off: int) (value: int) =
    writeWord (payload msg + off) value

let readI32 (msg: int) (off: int) = readWord (payload msg + off)

let writeI64 (msg: int) (off: int) (value: int64) =
    writeI32 msg off (int value)
    writeI32 msg (off + 4) (int (value >>> 32))

let readI64 (msg: int) (off: int) =
    let lo = int64 (uint32 (readI32 msg off))
    let hi = int64 (readI32 msg (off + 4))
    (hi <<< 32) ||| lo

type Event =
    | Recv of int
    | Send of int * int
    | Always of int
    | Never
    | Choose of Event * Event
    | Wrap of Event * (int -> int)

let NOT_READY = -1

let rec trySync (evt: Event) : int =
    match evt with
    | Always v -> v
    | Never -> NOT_READY
    | Recv _ | Send _ -> 0
    | Choose (first, second) ->
        let r = trySync first
        if r <> NOT_READY then r
        else trySync second
    | Wrap (inner, f) ->
        let r = trySync inner
        if r <> NOT_READY then f r
        else NOT_READY

let main (_: int) =
    let mutable calls = 0
    let transform (value: int) =
        calls <- calls + 1
        value + 10
    if trySync (Always 42) <> 42 || NOT_READY <> -1 || trySync Never <> -1 then 1
    elif trySync (Choose (Never, Always 99)) <> 99 then 2
    elif trySync (Wrap (Never, transform)) <> -1 || calls <> 0 then 3
    elif trySync (Choose (Recv 7, Wrap (Always 99, transform))) <> 0 || calls <> 0 then 4
    elif trySync (Wrap (Choose (Never, Send (7, 11)), transform)) <> 10 || calls <> 1 then 5
    else
        let msg = allocMessage 16
        let next = allocMessage 16
        if msg <> 8 || next <> 32 || allocMessage 32 <> 0 || allocMessage 256 <> 0 then 6
        elif payload msg <> 16 || size msg <> 16 || refCount msg <> 1 then 7
        else
            writeI32 msg 0 -15
            writeI64 msg 4 0x1234567880000001L
            if readI32 msg 0 <> -15 || readI64 msg 4 <> 0x1234567880000001L then 8
            else
                addRef msg
                if refCount msg <> 2 then 9
                else
                    release msg
                    if refCount msg <> 1 then 10
                    else
                        release msg
                        release next
                        let firstReuse = allocMessage 15
                        let secondReuse = allocMessage 16
                        if firstReuse = next && secondReuse = msg && size firstReuse = 15 && refCount secondReuse = 1 then 0
                        else 11
