module BlockDevices

// A synchronous backend owns its handle and one DMA buffer. Raw disk caps
// expose native blocks; leases aggregate whole device blocks into 4 KiB.
let openBackend (h: int) (bytesPerBlock: int) (writable: bool) =
    let dma = bdevBufAlloc bytesPerBlock
    if dma = 0 then
        bdevClose h
        None
    else
        let ptr = bufAddrPtr dma
        let count = bytesPerBlock / hBs h
        let blocks = hBlocks64 h / int64 count
        let mutable closed = false
        let close () =
            if not closed then
                closed <- true
                bdevBufFree dma
                bdevClose h
        let valid lba (buf: byte[]) off =
            not closed && lba >= 0L && lba < blocks && off >= 0 && off <= buf.Length - bytesPerBlock
        let backend : BlockCap.BlockBackend =
            { BlockSize = bytesPerBlock
              TotalBlocks = blocks
              ReadBlock = fun lba dst off ->
                  if not (valid lba dst off) || bdevIo64 h BDEV_READ (lba * int64 count) count dma 0 <> 0 then false
                  else
                      let mutable i = 0
                      while i < bytesPerBlock do
                          dst.[off + i] <- byte (kRd8 ptr (i * 1<bytes>))
                          i <- i + 1
                      true
              WriteBlock = fun lba src off ->
                  if not writable || not (valid lba src off) then false
                  else
                      let mutable i = 0
                      while i < bytesPerBlock do
                          kWr8 ptr (i * 1<bytes>) (int src.[off + i])
                          i <- i + 1
                      bdevIo64 h BDEV_WRITE (lba * int64 count) count dma 0 = 0
              Flush = fun () -> writable && not closed && bdevFlush h = 0 }
        Some (backend, close)

/// Only a trusted composer resolves a boot label. Consumers receive the
/// narrowed capability, not the handle or access to partition discovery.
let openPartition name waitMs =
    let ready = partWaitScan (deadlineInMs (waitMs * 1L<ms>))
    let pi = if ready then partFindName name else -1
    if pi < 0 then None
    else
        let h = bdevOpen pi
        if h = 0 then None
        elif hBs h <> 512 && hBs h <> BlockCap.DefaultBlockSize then
            bdevClose h
            None
        else
            let writable = partWritable pi = 1
            match openBackend h BlockCap.DefaultBlockSize writable with
            | None -> None
            | Some (backend, close) ->
                let rights = if writable then BlockCap.fullRights else BlockCap.readOnlyRights
                match BlockCap.create backend rights with
                | BlockCap.Err _ ->
                    close ()
                    None
                | BlockCap.Ok cap ->
                    putS "[BLOCK-CAP] attached partition "; putS name
                    putS " pi="; putd pi; putS " bs="; putd (hBs h)
                    putS " blocks4k="; putd (int backend.TotalBlocks)
                    putS " wr="; putd (if writable then 1 else 0); nl ()
                    Some (cap, fun () -> BlockCap.revoke cap; close ())

/// Takes ownership of a private writable handle; 0 means it was refused.
let private openLease (h: int) : (BlockLease.BlockBackend * (unit -> unit)) option =
    if h = 0 then None
    else
        match openBackend h BlockLease.BlockSize true with
        | None -> None
        | Some (backend, close) ->
            let lease : BlockLease.BlockBackend =
                { TotalBlocks = backend.TotalBlocks
                  ReadBlock = backend.ReadBlock
                  WriteBlock = backend.WriteBlock
                  Flush = backend.Flush }
            Some (lease, close)

/// Installed GPT entry 2-7 (1-based). Only a trusted composer calls this.
let openInstalled (index: int) : (BlockLease.BlockBackend * (unit -> unit)) option =
    if not bdevInstalledMode || not (partWaitScan (deadlineInMs 10000L<ms>)) then None
    else
        cpuMfence ()
        openLease (bdevOpenInstalled index)

/// Require a unique match even if one candidate has invalid geometry.
let openDedicated (matches: int -> bool) (paddingBytes: int64) (blocks: int64) =
    let mutable found = -1
    let mutable pi = 0
    while pi < partCount && found <> -2 do
        if matches pi then found <- if found = -1 then pi else -2
        pi <- pi + 1
    if found < 0 then None
    else
        let d = partDev found
        let bs = bdevBlockSize d
        if bs <> 512 && bs <> BlockLease.BlockSize then None
        else
            let padding = paddingBytes / int64 bs
            let length = blocks * int64 (BlockLease.BlockSize / bs)
            if partStart64 found <> padding || partLen64 found <> length ||
               bdevNumBlocks64 d <> length + 2L * padding then None
            else openLease (bdevOpenDedicated found)
