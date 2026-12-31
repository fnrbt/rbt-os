namespace FakeApple

open System

type SocProfile =
    | M1_T8103 = 0
    | M2_T8112 = 1

module DevId =
    [<Literal>]
    let Uart0     = 0
    [<Literal>]
    let Aic       = 1
    [<Literal>]
    let Aic2Event = 2
    [<Literal>]
    let Pmgr      = 3
    [<Literal>]
    let Wdt       = 4
    [<Literal>]
    let Smc       = 5
    [<Literal>]
    let SmcSram   = 6
    [<Literal>]
    let SmcMbox   = 7
    [<Literal>]
    let AnsCoproc = 8
    [<Literal>]
    let AnsMbox   = 9
    [<Literal>]
    let Sart      = 10
    [<Literal>]
    let AnsNvme   = 11
    [<Literal>]
    let Dart      = 12
    [<Literal>]
    let PmgrMini  = 13

module SysRegId =
    [<Literal>]
    let IpiRrLocal  = 1u
    [<Literal>]
    let IpiRrGlobal = 2u
    [<Literal>]
    let IpiSr       = 3u
    [<Literal>]
    let VmTmrFiq    = 4u
    [<Literal>]
    let IpiCr       = 5u
    [<Literal>]
    let Pmcr0       = 6u
    [<Literal>]
    let Upmcr0      = 7u
    [<Literal>]
    let Upmsr       = 8u

module IrqMap =
    [<Literal>]
    let Wdt           = 338
    [<Literal>]
    let SmcMboxSendE  = 400
    [<Literal>]
    let SmcMboxSendNE = 401
    [<Literal>]
    let SmcMboxRecvE  = 402
    [<Literal>]
    let SmcMboxRecvNE = 403
    [<Literal>]
    let AnsMboxSendE  = 583
    [<Literal>]
    let AnsMboxSendNE = 584
    [<Literal>]
    let AnsMboxRecvE  = 585
    [<Literal>]
    let AnsMboxRecvNE = 586
    [<Literal>]
    let AnsNvme       = 590
    [<Literal>]
    let DartFault     = 604
    [<Literal>]
    let Uart0         = 605

module MemMap =
    [<Literal>]
    let SmcSramBase = 0x23fe00000UL
    [<Literal>]
    let SmcSramSize = 0x000100000UL

type IHost =
    abstract member DmaRead: paddr: uint64 * buf: byte[] * offset: int * len: int -> bool
    abstract member DmaWrite: paddr: uint64 * buf: byte[] * offset: int * len: int -> bool
    abstract member SetCpuIrq: cpu: int * level: bool -> unit
    abstract member SetCpuFiq: cpu: int * level: bool -> unit
    abstract member UartTx: ch: byte -> unit
    abstract member PowerOff: isReboot: bool -> unit
    abstract member StartCpu: cpu: int * rvbar: uint64 -> unit
    abstract member CurrentCpu: unit -> int
    abstract member DiskRead: offset: uint64 * buf: byte[] * len: int -> bool
    abstract member DiskWrite: offset: uint64 * buf: byte[] * len: int -> bool
    abstract member DiskSize: uint64
    abstract member NumCpus: int
    abstract member Profile: SocProfile

module Bytes =
    let inline rdU16 (b: byte[]) (o: int) : uint16 =
        uint16 b.[o] ||| (uint16 b.[o + 1] <<< 8)

    let inline rdU32 (b: byte[]) (o: int) : uint32 =
        uint32 b.[o]
        ||| (uint32 b.[o + 1] <<< 8)
        ||| (uint32 b.[o + 2] <<< 16)
        ||| (uint32 b.[o + 3] <<< 24)

    let inline rdU64 (b: byte[]) (o: int) : uint64 =
        uint64 (rdU32 b o) ||| (uint64 (rdU32 b (o + 4)) <<< 32)

    let inline wrU16 (b: byte[]) (o: int) (v: uint16) : unit =
        b.[o] <- byte (v &&& 0xFFus)
        b.[o + 1] <- byte ((v >>> 8) &&& 0xFFus)

    let inline wrU32 (b: byte[]) (o: int) (v: uint32) : unit =
        b.[o] <- byte (v &&& 0xFFu)
        b.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
        b.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
        b.[o + 3] <- byte ((v >>> 24) &&& 0xFFu)

    let inline wrU64 (b: byte[]) (o: int) (v: uint64) : unit =
        wrU32 b o (uint32 (v &&& 0xFFFFFFFFUL))
        wrU32 b (o + 4) (uint32 (v >>> 32))

    let inline swap32 (v: uint32) : uint32 =
        ((v &&& 0x000000FFu) <<< 24)
        ||| ((v &&& 0x0000FF00u) <<< 8)
        ||| ((v &&& 0x00FF0000u) >>> 8)
        ||| ((v &&& 0xFF000000u) >>> 24)

    let inline fourCC (a: char) (b: char) (c: char) (d: char) : uint32 =
        (uint32 (byte a) <<< 24) ||| (uint32 (byte b) <<< 16) ||| (uint32 (byte c) <<< 8) ||| uint32 (byte d)
