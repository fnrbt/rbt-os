module NtServiceTest

open NtStatus
open NtObjects
open Units
open NtService

// Deliberately put the record inside a larger backing allocation.
let private put32 (data: byte[]) (at: int) (word: int) =
    for i = 0 to 3 do
        data.[at+i] <- byte ((word >>> (8*i)) &&& 255)

let private named (op: int) (rights: int<access>) =
    let data = Array.zeroCreate<byte> 20
    data.[2] <- byte op
    data.[4] <- 2uy
    put32 data 10 (int rights)
    data.[14] <- 65uy
    data

let private useHandle session (op: int) (h: int<handle>) =
    let data = Array.zeroCreate<byte> 12
    data.[0] <- byte op
    put32 data 4 (int h)
    let reply = dispatch session data 0<bytes> 12<bytes>
    reply.Status

let check () =
    let shared = newDirectory 2
    let owner = newSession true shared 2 eventRights
    let reader = newSession false shared 2 synchronize
    let privateView = newSession true (newDirectory 2) 2 eventRights
    let create = named 1 eventRights
    let lookup = named 2 synchronize
    let short = dispatch owner create 2<bytes> 13<bytes>
    let denied = dispatch reader (named 1 synchronize) 2<bytes> 14<bytes>
    let missing = dispatch reader lookup 2<bytes> 14<bytes>
    let a = dispatch owner create 2<bytes> 14<bytes>
    let foreign = useHandle reader 3 a.Handle
    let b = dispatch reader lookup 2<bytes> 14<bytes>
    let c = dispatch privateView create 2<bytes> 14<bytes>
    if short.Status <> invalidParameter || missing.Status <> nameNotFound then 1
    elif denied.Status <> accessDenied then 14
    elif a.Status <> success || b.Status <> success || c.Status <> success then 2
    elif foreign <> invalidHandle || useHandle reader 3 b.Handle <> accessDenied then 3
    elif useHandle owner 3 a.Handle <> success then 4
    elif useHandle privateView 5 c.Handle <> timeout then 5
    elif useHandle reader 5 b.Handle <> success || useHandle reader 5 b.Handle <> timeout then 6
    elif useHandle owner 3 a.Handle <> success || useHandle owner 4 a.Handle <> success then 7
    elif useHandle reader 5 b.Handle <> timeout then 8
    else
        rundown owner
        let late = newSession false shared 1 eventRights
        let stillLive = dispatch late lookup 2<bytes> 14<bytes>
        if stillLive.Status <> success then 9
        elif useHandle reader 6 b.Handle <> success then 10
        elif useHandle reader 5 b.Handle <> invalidHandle then 11
        else
            rundown late
            let gone = dispatch reader lookup 2<bytes> 14<bytes>
            if gone.Status <> nameNotFound then 12
            elif useHandle privateView 3 c.Handle <> success then 13
            else 0
