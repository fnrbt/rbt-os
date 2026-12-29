module DatabaseAdapter

// Exercise real provider rights, revocation and failures without giving the
// database library any knowledge of capabilities, leases or shared memory.
let private convert result =
    match result with
    | BlockCap.Ok value -> Ok value
    | BlockCap.Err e ->
        match e with
        | BlockCap.Revoked -> Error BlockClient.Revoked
        | BlockCap.ReadOnly | BlockCap.Denied -> Error BlockClient.Denied
        | BlockCap.OutOfBounds -> Error BlockClient.OutOfBounds
        | BlockCap.InvalidArg -> Error BlockClient.InvalidArg
        | BlockCap.ShmError _ | BlockCap.IoError -> Error BlockClient.IoError

let withCap action cap =
    match convert (BlockCap.info cap) with
    | Error e -> Error (BlockTree.Storage e)
    | Ok struct (count, size, rights) ->
        let device: BlockClient.Device =
            { Capacity = count; BlockSize = size; Writable = rights = BlockCap.RightMaskAll
              IsLive = fun () -> BlockCap.isLive cap
              Read = fun i dst -> convert (BlockCap.readBlocks cap i 1 dst 0)
              Write = fun i src -> convert (BlockCap.writeBlocks cap i 1 src 0)
              Flush = fun () -> convert (BlockCap.flush cap) }
        action device

let withSession session action =
    match BlockLease.capacity session with
    | BlockLease.Err _ -> Error BlockTree.Closed
    | BlockLease.Ok count ->
        match convert (BlockCap.ofLease session 0L (int64 count) BlockCap.fullRights) with
        | Error e -> Error (BlockTree.Storage e)
        | Ok cap -> withCap action cap
