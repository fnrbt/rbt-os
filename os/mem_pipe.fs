module OsMemPipe

// ============================================================================
// OS-level zero-copy binding for Rbt.Ipc.MemPipe (RMP1) over UserProcess pages.
//
// Zero knowledge of JS, browser, or any specific guest runtime — maps directly
// onto the KPtr[] physical pages backing a PrivateRwNx UserProcess region.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Base
open Page
#endif
open Rbt.Ipc.MemPipe

[<Literal>]
let private pageBytes = 4096

[<Literal>]
let private pageMask = 4095

[<Literal>]
let private pageShift = 12

#if HOST_TEST
let createBackingFromPages
    (pages: byte[][])
    (totalBytes: int)
    (futexWait: int -> int -> int -> int)
    (futexWake: int -> int -> int)
    : MemPipeBacking =
    let readI32 (off: int) : int =
        let pg = pages.[off >>> pageShift]
        let p = off &&& pageMask
        (int pg.[p] &&& 0xFF)
        ||| ((int pg.[p + 1] &&& 0xFF) <<< 8)
        ||| ((int pg.[p + 2] &&& 0xFF) <<< 16)
        ||| ((int pg.[p + 3] &&& 0xFF) <<< 24)
    let writeI32 (off: int) (v: int) : unit =
        let pg = pages.[off >>> pageShift]
        let p = off &&& pageMask
        pg.[p] <- byte (v &&& 0xFF)
        pg.[p + 1] <- byte ((v >>> 8) &&& 0xFF)
        pg.[p + 2] <- byte ((v >>> 16) &&& 0xFF)
        pg.[p + 3] <- byte ((v >>> 24) &&& 0xFF)
    {
        TotalBytes = totalBytes
        ReadU32 = fun off -> uint32 (readI32 off)
        WriteU32 = fun off v -> writeI32 off (int v)
        ReadI32 = readI32
        WriteI32 = writeI32
        AddI32 = fun off delta ->
            let nv = readI32 off + delta
            writeI32 off nv
            nv
        ReadBytes = fun off dst dstOff count ->
            let mutable cur = off
            let mutable rem = count
            let mutable doff = dstOff
            while rem > 0 do
                let pg = pages.[cur >>> pageShift]
                let p = cur &&& pageMask
                let avail = pageBytes - p
                let n = if rem < avail then rem else avail
                Array.blit pg p dst doff n
                cur <- cur + n
                doff <- doff + n
                rem <- rem - n
        WriteBytes = fun off src srcOff count ->
            let mutable cur = off
            let mutable rem = count
            let mutable soff = srcOff
            while rem > 0 do
                let pg = pages.[cur >>> pageShift]
                let p = cur &&& pageMask
                let avail = pageBytes - p
                let n = if rem < avail then rem else avail
                Array.blit src soff pg p n
                cur <- cur + n
                soff <- soff + n
                rem <- rem - n
        MemoryBarrier = fun () -> System.Threading.Thread.MemoryBarrier()
        FutexWait = futexWait
        FutexWake = futexWake
    }
#else
let createBackingFromPages
    (pages: KPtr[])
    (totalBytes: int)
    (futexWait: int -> int -> int -> int)
    (futexWake: int -> int -> int)
    : MemPipeBacking =
    let inline readI32 (off: int) : int =
        let pg = pages.[off >>> pageShift]
        let p = (off &&& pageMask) * 1<bytes>
        kRd32 pg p
    let inline writeI32 (off: int) (v: int) : unit =
        let pg = pages.[off >>> pageShift]
        let p = (off &&& pageMask) * 1<bytes>
        kWr32 pg p v
    {
        TotalBytes = totalBytes
        ReadU32 = fun off -> uint32 (readI32 off)
        WriteU32 = fun off v -> writeI32 off (int v)
        ReadI32 = readI32
        WriteI32 = writeI32
        AddI32 = fun off delta ->
            let nv = readI32 off + delta
            writeI32 off nv
            nv
        ReadBytes = fun off dst dstOff count ->
            let mutable cur = off
            let mutable rem = count
            let mutable doff = dstOff
            while rem > 0 do
                let pg = pages.[cur >>> pageShift]
                let p = cur &&& pageMask
                let avail = pageBytes - p
                let n = if rem < avail then rem else avail
                let mutable k = 0
                while k < n do
                    dst.[doff + k] <- byte (kRd8 pg ((p + k) * 1<bytes>))
                    k <- k + 1
                cur <- cur + n
                doff <- doff + n
                rem <- rem - n
        WriteBytes = fun off src srcOff count ->
            let mutable cur = off
            let mutable rem = count
            let mutable soff = srcOff
            while rem > 0 do
                let pg = pages.[cur >>> pageShift]
                let p = cur &&& pageMask
                let avail = pageBytes - p
                let n = if rem < avail then rem else avail
                let mutable k = 0
                while k < n do
                    kWr8 pg ((p + k) * 1<bytes>) (int src.[soff + k])
                    k <- k + 1
                cur <- cur + n
                soff <- soff + n
                rem <- rem - n
        MemoryBarrier = fun () -> ()
        FutexWait = futexWait
        FutexWake = futexWake
    }
#endif
