module NtRecordTest

open Units
open NtStatus
open NtRecord

let private packet (op: int) (flags: int) (name: byte[]) : byte[] =
    let source: byte[] = Array.zeroCreate (12 + name.Length)
    source.[0] <- byte op
    source.[1] <- byte flags
    source.[2] <- byte (name.Length &&& 255)
    source.[3] <- byte (name.Length >>> 8)
    let mutable i = 0
    while i < name.Length do
        source.[12 + i] <- name.[i]
        i <- i + 1
    source

let private whole (source: byte[]) : DecodedRecord =
    decode source 0<bytes> (source.Length * 1<bytes>)

let private rejected (source: byte[]) (start: int<bytes>) (length: int<bytes>) : bool =
    (decode source start length).Status = invalidParameter

let private rejectedWhole (source: byte[]) : bool =
    (whole source).Status = invalidParameter

let private checkBounds () : int =
    let source: byte[] =
        [| 255uy; 255uy; 2uy; 0uy; 4uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
           65uy; 0uy; 66uy; 0uy; 255uy |]
    if not (rejected source -1<bytes> 16<bytes>) then 1
    elif not (rejected source 2<bytes> -1<bytes>) then 2
    elif not (rejected source 2147483647<bytes> 16<bytes>) then 3
    elif not (rejected source 2<bytes> 2147483647<bytes>) then 4
    elif not (rejected source 2<bytes> 11<bytes>) then 5
    elif not (rejected source 2<bytes> 14<bytes>) then 6
    elif not (rejected source 2<bytes> 17<bytes>) then 7
    elif not (rejected source 2<bytes> 18<bytes>) then 8
    else 0

let private checkCopiedName () : int =
    let source: byte[] =
        [| 255uy; 255uy; 1uy; 7uy; 4uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0x78uy; 0x56uy; 0x34uy; 0xF2uy
           0x5Cuy; 1uy; 0uy; 0x5Cuy; 255uy |]
    let result = decode source 2<bytes> 16<bytes>
    source.[14] <- 0uy
    source.[17] <- 0uy
    if result.Status <> success || result.Op <> 1 || result.Flags <> 7 then 9
    elif result.Handle <> 0<handle> || int result.Rights <> -231451016 then 10
    elif result.Name.Length <> 4 then 11
    elif result.Name.[0] <> 0x5Cuy || result.Name.[1] <> 1uy
         || result.Name.[2] <> 0uy || result.Name.[3] <> 0x5Cuy then 12
    else 0

let private checkNames () : int =
    let longName: byte[] = Array.zeroCreate 514
    let mutable i = 0
    while i < longName.Length do
        longName.[i] <- 65uy
        i <- i + 2
    let maxName: byte[] = Array.zeroCreate 512
    i <- 0
    while i < maxName.Length do
        maxName.[i] <- 66uy
        i <- i + 2
    let namedHandle = packet 1 0 [|65uy; 0uy|]
    namedHandle.[7] <- 128uy
    let opened = whole (packet 2 0 maxName)
    let minimum = whole (packet 2 0 [|65uy; 0uy|])
    if opened.Status <> success || opened.Op <> 2 || opened.Name.Length <> 512 then 13
    elif opened.Name.[510] <> 66uy || opened.Name.[511] <> 0uy then 14
    elif minimum.Status <> success || minimum.Name.Length <> 2 then 15
    elif not (rejectedWhole (packet 2 0 longName)) then 16
    elif not (rejectedWhole (packet 1 0 [||])) then 17
    elif not (rejectedWhole (packet 2 0 [|65uy; 0uy; 66uy|])) then 18
    elif not (rejectedWhole (packet 2 0 [|65uy; 0uy; 0uy; 0uy|])) then 19
    elif not (rejectedWhole (packet 2 0 [|65uy; 0uy; 0x5Cuy; 0uy|])) then 20
    elif not (rejectedWhole (packet 1 8 [|65uy; 0uy|])) then 21
    elif not (rejectedWhole (packet 2 1 [|65uy; 0uy|])) then 22
    elif not (rejectedWhole namedHandle) then 23
    else 0

let private checkHandleOps () : int =
    let mutable op = 3
    let mutable failure = 0
    while failure = 0 && op <= 6 do
        let source = packet op 0 [||]
        let zero = whole source
        source.[4] <- 0xEFuy
        source.[5] <- 0xCDuy
        source.[6] <- 0xABuy
        source.[7] <- 0x89uy
        let nonzero = whole source
        if zero.Status <> success || zero.Handle <> 0<handle> then failure <- 24
        elif nonzero.Status <> success || nonzero.Op <> op || int nonzero.Handle <> -1985229329 then failure <- 25
        elif nonzero.Rights <> 0<access> || nonzero.Flags <> 0 || nonzero.Name.Length <> 0 then failure <- 26
        op <- op + 1
    let unusedRights = packet 5 0 [||]
    unusedRights.[11] <- 128uy
    if failure <> 0 then failure
    elif not (rejectedWhole unusedRights) then 27
    elif not (rejectedWhole (packet 6 1 [||])) then 28
    elif not (rejectedWhole (packet 3 0 [|65uy; 0uy|])) then 29
    elif not (rejectedWhole (packet 0 0 [||])) then 30
    elif not (rejectedWhole (packet 7 0 [||])) then 31
    else 0

let check () : int =
    let bounds = checkBounds ()
    if bounds <> 0 then bounds
    else
        let copy = checkCopiedName ()
        if copy <> 0 then copy
        else
            let names = checkNames ()
            if names <> 0 then names else checkHandleOps ()
