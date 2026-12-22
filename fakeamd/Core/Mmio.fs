/// The MMIO register file (BAR5, dword addressed).  Every register defaults to
/// plain storage; IP blocks claim registers with read/write handlers.  Accesses
/// to registers no block claimed are logged once each with their header name,
/// so bring-up sees exactly which part of the hardware the driver reached.
namespace FakeAmd

open System
open System.Collections.Generic

type RegFile(dwords: int, log: int -> string -> unit) =
    let vals : uint32[] = Array.zeroCreate dwords
    let readers : (int -> uint32)[] = Array.zeroCreate dwords
    let writers : (int -> uint32 -> unit)[] = Array.zeroCreate dwords
    let claimed : bool[] = Array.zeroCreate dwords
    let reported = HashSet<int>()
    let mutable unclaimedCount = 0
    let mutable trace = false

    member _.Size = dwords
    member _.Trace with get () = trace and set v = trace <- v
    member _.UnclaimedCount = unclaimedCount

    /// Raw storage (no handlers).
    member _.Item with get (i: int) = vals.[i] and set (i: int) (v: uint32) = vals.[i] <- v

    /// Claim a plain storage register with a reset value.
    member _.Plain(addr: int, value: uint32) =
        claimed.[addr] <- true
        vals.[addr] <- value

    member _.OnRead(addr: int, f: int -> uint32) =
        claimed.[addr] <- true
        readers.[addr] <- f

    member _.OnWrite(addr: int, f: int -> uint32 -> unit) =
        claimed.[addr] <- true
        writers.[addr] <- f

    member this.Claim(addr: int) = claimed.[addr] <- true

    member _.Read(addr: int) : uint32 =
        if addr < 0 || addr >= dwords then 0u
        else
            let f = readers.[addr]
            let v = if obj.ReferenceEquals(f, null) then vals.[addr] else f addr
            if not claimed.[addr] && reported.Add addr then
                unclaimedCount <- unclaimedCount + 1
                log 2 ($"""unmodelled_reg read {RegNames.name addr} (0x{addr:x5}) = 0x{v:x8}""")
            if trace then log 0 ($"""R {RegNames.name addr} = 0x{v:x8}""")
            v

    member _.Write(addr: int, v: uint32) =
        if addr >= 0 && addr < dwords then
            if trace then log 0 ($"""W {RegNames.name addr} <- 0x{v:x8}""")
            let f = writers.[addr]
            if obj.ReferenceEquals(f, null) then
                if not claimed.[addr] && reported.Add addr then
                    unclaimedCount <- unclaimedCount + 1
                    log 2 ($"""unmodelled_reg write {RegNames.name addr} (0x{addr:x5}) <- 0x{v:x8}""")
                vals.[addr] <- v
            else f addr v

    member _.Reset() =
        System.Array.Clear vals
        System.Array.Clear readers
        System.Array.Clear writers
        System.Array.Clear claimed
        reported.Clear()
        unclaimedCount <- 0
