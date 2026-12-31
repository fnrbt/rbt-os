module VmAppleAdt

// ============================================================================
// Phase 2.1: Pure-F# Apple Device Tree (ADT) Binary Encoder, Decoder &
// Validator for macOS AVPBooter / XNU Guests + Shared Attenuated Bus Types.
//
// Faithful to Apple's little-endian ADT binary format (pexpert/device_tree.h):
//   NodeHeader  := u32 n_properties | u32 n_children
//   PropEntry   := byte[32] name (NUL-padded) | u32 size (low 31 bits) |
//                  byte[size] value | 0..3 zero pad bytes to 4-byte alignment
//   Children    := n_children recursive Node blocks (pre-order depth-first)
//
// Obeys os/ARCHITECTURE.md strictly:
//   - Idiomatic F# DUs & records, ZERO [<NoAlloc>], ZERO mutable globals.
//   - Shared attenuated bus capabilities (GuestIpa, GuestDma, IrqSink,
//     ClockSource) enforce typed guest addresses & zero ambient authority.
// ============================================================================

// ---- Shared Attenuated Bus Capability Types for vmapple & PVG Devices ------

[<Measure>]
type guestIpa

type GuestIpa = uint64<guestIpa>

let mkGuestIpa (raw: uint64) : GuestIpa = raw * 1UL<guestIpa>
let rawGuestIpa (ipa: GuestIpa) : uint64 = uint64 ipa
let addGuestIpa (ipa: GuestIpa) (delta: uint64) : GuestIpa = (uint64 ipa + delta) * 1UL<guestIpa>

/// Attenuated guest-RAM DMA capability granted explicitly to each virtual device.
/// Devices never touch host pointers or raw physical memory directly.
type GuestDma =
    { ReadBytes: GuestIpa -> byte[] -> int -> int -> bool
      WriteBytes: GuestIpa -> byte[] -> int -> int -> bool }

type IrqSink = unit -> unit
type ClockSource = unit -> uint64

// ---- ADT Constants & Standard vmapple Memory Map ---------------------------

[<Literal>]
let ADT_PROP_NAME_LEN = 32

[<Literal>]
let ADT_MAX_DEPTH = 32

[<Literal>]
let ADT_PROP_PLACEHOLDER_BIT = 0x80000000u

[<Literal>]
let VMAPPLE_REFCLK_HZ = 24000000u

// Canonical vmapple guest IPA layout (Apple Silicon 16K aligned)
[<Literal>]
let VMAPPLE_RAM_BASE = 0x800000000UL
[<Literal>]
let VMAPPLE_AIC_BASE = 0x23B100000UL
[<Literal>]
let VMAPPLE_AIC_SIZE = 0x000008000UL
[<Literal>]
let VMAPPLE_UART0_BASE = 0x020000000UL
[<Literal>]
let VMAPPLE_UART0_SIZE = 0x000004000UL
[<Literal>]
let VMAPPLE_CFG_BASE = 0x020010000UL
[<Literal>]
let VMAPPLE_CFG_SIZE = 0x000004000UL
[<Literal>]
let VMAPPLE_AES_BASE = 0x020020000UL
[<Literal>]
let VMAPPLE_AES_SIZE = 0x000004000UL
[<Literal>]
let VMAPPLE_BDIF_BASE = 0x020030000UL
[<Literal>]
let VMAPPLE_BDIF_SIZE = 0x000004000UL
[<Literal>]
let VMAPPLE_PVG_BASE = 0x020040000UL
[<Literal>]
let VMAPPLE_PVG_SIZE = 0x000010000UL
[<Literal>]
let VMAPPLE_VIRTIO_BASE = 0x020100000UL
[<Literal>]
let VMAPPLE_VIRTIO_STRIDE = 0x000004000UL
[<Literal>]
let VMAPPLE_PCIE_ECAM_BASE = 0x040000000UL
[<Literal>]
let VMAPPLE_PCIE_ECAM_SIZE = 0x010000000UL

// ---- ADT AST & Error DUs ---------------------------------------------------

type AdtProp =
    { Name: string
      Value: byte[] }

type AdtNode =
    { Props: AdtProp list
      Children: AdtNode list }

type AdtError =
    | TruncatedNodeHeader of offset: int
    | TruncatedPropHeader of offset: int
    | TruncatedPropValue of offset: int * expectedLen: int
    | InvalidPropName of offset: int
    | DepthLimitExceeded
    | TrailingBytes of remaining: int
    | MissingRequiredNode of path: string
    | MissingRequiredProp of path: string * propName: string
    | InvalidPropValue of path: string * propName: string

type AdtResult<'T> =
    | AdtOk of 'T
    | AdtErr of AdtError

type AdtSummary =
    { TotalNodes: int
      TotalProps: int
      CpuCount: int
      TimebaseHz: uint32
      ProductName: string
      HasAic: bool
      HasUart0: bool
      HasVmAppleCfg: bool
      HasVmAppleAes: bool
      HasVmAppleBdif: bool
      HasAppleGfxMmio: bool
      VirtioSlotCount: int }

// ---- Little-Endian & ASCII Byte Helpers ------------------------------------

let private putU32Le (buf: byte[]) (pos: int) (v: uint32) : unit =
    buf.[pos] <- byte (v &&& 0xFFu)
    buf.[pos + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[pos + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[pos + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private getU32Le (buf: byte[]) (pos: int) : uint32 =
    uint32 buf.[pos]
    ||| (uint32 buf.[pos + 1] <<< 8)
    ||| (uint32 buf.[pos + 2] <<< 16)
    ||| (uint32 buf.[pos + 3] <<< 24)

let private putU64Le (buf: byte[]) (pos: int) (v: uint64) : unit =
    putU32Le buf pos (uint32 (v &&& 0xFFFFFFFFUL))
    putU32Le buf (pos + 4) (uint32 (v >>> 32))

let private getU64Le (buf: byte[]) (pos: int) : uint64 =
    uint64 (getU32Le buf pos) ||| (uint64 (getU32Le buf (pos + 4)) <<< 32)

let private asciiToBytes (s: string) (withNul: bool) : byte[] =
    let len = if withNul then s.Length + 1 else s.Length
    let arr = Array.zeroCreate<byte> len
    let mutable i = 0
    while i < s.Length do
        arr.[i] <- byte s.[i]
        i <- i + 1
    arr

let private bytesToAsciiTrimNul (data: byte[]) (startOff: int) (maxLen: int) : string =
    let mutable n = 0
    while n < maxLen && startOff + n < data.Length && data.[startOff + n] <> 0uy do
        n <- n + 1
    let chars = Array.zeroCreate<char> n
    let mutable i = 0
    while i < n do
        chars.[i] <- char data.[startOff + i]
        i <- i + 1
    System.String(chars)

// ---- Typed ADT Property Builders -------------------------------------------

let propBytes (name: string) (value: byte[]) : AdtProp =
    { Name = name; Value = value }

let propEmpty (name: string) : AdtProp =
    { Name = name; Value = Array.zeroCreate 0 }

let propString (name: string) (s: string) : AdtProp =
    { Name = name; Value = asciiToBytes s true }

let propStringList (name: string) (items: string list) : AdtProp =
    let mutable total = 0
    let mutable cur = items
    while not (List.isEmpty cur) do
        total <- total + (List.head cur).Length + 1
        cur <- List.tail cur
    let buf = Array.zeroCreate<byte> total
    let mutable pos = 0
    cur <- items
    while not (List.isEmpty cur) do
        let s = List.head cur
        let mutable i = 0
        while i < s.Length do
            buf.[pos] <- byte s.[i]
            pos <- pos + 1
            i <- i + 1
        buf.[pos] <- 0uy
        pos <- pos + 1
        cur <- List.tail cur
    { Name = name; Value = buf }

let propU32 (name: string) (v: uint32) : AdtProp =
    let buf = Array.zeroCreate<byte> 4
    putU32Le buf 0 v
    { Name = name; Value = buf }

let propU32s (name: string) (vals: uint32[]) : AdtProp =
    let buf = Array.zeroCreate<byte> (vals.Length * 4)
    let mutable i = 0
    while i < vals.Length do
        putU32Le buf (i * 4) vals.[i]
        i <- i + 1
    { Name = name; Value = buf }

let propU64 (name: string) (v: uint64) : AdtProp =
    let buf = Array.zeroCreate<byte> 8
    putU64Le buf 0 v
    { Name = name; Value = buf }

let propU64s (name: string) (vals: uint64[]) : AdtProp =
    let buf = Array.zeroCreate<byte> (vals.Length * 8)
    let mutable i = 0
    while i < vals.Length do
        putU64Le buf (i * 8) vals.[i]
        i <- i + 1
    { Name = name; Value = buf }

let mkNode (name: string) (props: AdtProp list) (children: AdtNode list) : AdtNode =
    { Props = propString "name" name :: props
      Children = children }

// ---- Binary ADT Encoder ----------------------------------------------------

let private listLength (xs: 'T list) : int =
    let mutable n = 0
    let mutable cur = xs
    while not (List.isEmpty cur) do
        n <- n + 1
        cur <- List.tail cur
    n

let rec measureNode (node: AdtNode) : int =
    let mutable sz = 8 // n_properties (4) + n_children (4)
    let mutable pCur = node.Props
    while not (List.isEmpty pCur) do
        let p = List.head pCur
        let aligned = (p.Value.Length + 3) &&& ~~~3
        sz <- sz + ADT_PROP_NAME_LEN + 4 + aligned
        pCur <- List.tail pCur
    let mutable cCur = node.Children
    while not (List.isEmpty cCur) do
        sz <- sz + measureNode (List.head cCur)
        cCur <- List.tail cCur
    sz

let rec private writeNode (buf: byte[]) (startPos: int) (node: AdtNode) : int =
    let mutable pos = startPos
    putU32Le buf pos (uint32 (listLength node.Props))
    pos <- pos + 4
    putU32Le buf pos (uint32 (listLength node.Children))
    pos <- pos + 4

    let mutable pCur = node.Props
    while not (List.isEmpty pCur) do
        let p = List.head pCur
        // 32-byte NUL-padded property name (truncate safely at 31 chars)
        let nameLen = if p.Name.Length > 31 then 31 else p.Name.Length
        let mutable i = 0
        while i < nameLen do
            buf.[pos + i] <- byte p.Name.[i]
            i <- i + 1
        while i < ADT_PROP_NAME_LEN do
            buf.[pos + i] <- 0uy
            i <- i + 1
        pos <- pos + ADT_PROP_NAME_LEN
        putU32Le buf pos (uint32 p.Value.Length)
        pos <- pos + 4
        i <- 0
        while i < p.Value.Length do
            buf.[pos + i] <- p.Value.[i]
            i <- i + 1
        pos <- pos + p.Value.Length
        let pad = ((p.Value.Length + 3) &&& ~~~3) - p.Value.Length
        i <- 0
        while i < pad do
            buf.[pos + i] <- 0uy
            i <- i + 1
        pos <- pos + pad
        pCur <- List.tail pCur

    let mutable cCur = node.Children
    while not (List.isEmpty cCur) do
        pos <- writeNode buf pos (List.head cCur)
        cCur <- List.tail cCur
    pos

/// Encode an AdtNode tree into Apple's exact little-endian binary ADT format.
let encode (root: AdtNode) : byte[] =
    let total = measureNode root
    let buf = Array.zeroCreate<byte> total
    let _ = writeNode buf 0 root
    buf

// ---- Binary ADT Decoder ----------------------------------------------------

let private revList (xs: 'T list) : 'T list =
    let mutable acc = []
    let mutable cur = xs
    while not (List.isEmpty cur) do
        acc <- List.head cur :: acc
        cur <- List.tail cur
    acc

let rec private decodeNode (blob: byte[]) (startPos: int) (depth: int) : AdtResult<struct (AdtNode * int)> =
    if depth > ADT_MAX_DEPTH then AdtErr DepthLimitExceeded
    elif startPos + 8 > blob.Length then AdtErr (TruncatedNodeHeader startPos)
    else
        let nProps = int (getU32Le blob startPos)
        let nChildren = int (getU32Le blob (startPos + 4))
        let mutable pos = startPos + 8
        let mutable propsRev = []
        let mutable err : AdtError option = None
        let mutable i = 0
        while i < nProps && Option.isNone err do
            if pos + ADT_PROP_NAME_LEN + 4 > blob.Length then
                err <- Some (TruncatedPropHeader pos)
            else
                let name = bytesToAsciiTrimNul blob pos ADT_PROP_NAME_LEN
                if name.Length = 0 then
                    err <- Some (InvalidPropName pos)
                else
                    let rawLen = getU32Le blob (pos + ADT_PROP_NAME_LEN)
                    let valLen = int (rawLen &&& ~~~ADT_PROP_PLACEHOLDER_BIT)
                    let aligned = (valLen + 3) &&& ~~~3
                    let valStart = pos + ADT_PROP_NAME_LEN + 4
                    if valLen < 0 || valStart + aligned > blob.Length then
                        err <- Some (TruncatedPropValue (valStart, valLen))
                    else
                        let v = Array.zeroCreate<byte> valLen
                        let mutable k = 0
                        while k < valLen do
                            v.[k] <- blob.[valStart + k]
                            k <- k + 1
                        propsRev <- { Name = name; Value = v } :: propsRev
                        pos <- valStart + aligned
            i <- i + 1

        match err with
        | Some e -> AdtErr e
        | None ->
            let mutable childrenRev = []
            let mutable c = 0
            while c < nChildren && Option.isNone err do
                match decodeNode blob pos (depth + 1) with
                | AdtOk (struct (child, nextPos)) ->
                    childrenRev <- child :: childrenRev
                    pos <- nextPos
                | AdtErr e -> err <- Some e
                c <- c + 1
            match err with
            | Some e -> AdtErr e
            | None -> AdtOk (struct ({ Props = revList propsRev; Children = revList childrenRev }, pos))

/// Decode a little-endian Apple ADT binary blob into an AdtNode tree.
let decode (blob: byte[]) : AdtResult<AdtNode> =
    match decodeNode blob 0 0 with
    | AdtErr e -> AdtErr e
    | AdtOk (struct (root, nextPos)) ->
        if nextPos <> blob.Length then AdtErr (TrailingBytes (blob.Length - nextPos))
        else AdtOk root

// ---- Query & Inspection Helpers --------------------------------------------

let findProp (node: AdtNode) (propName: string) : AdtProp option =
    let mutable cur = node.Props
    let mutable found = None
    while not (List.isEmpty cur) && Option.isNone found do
        let p = List.head cur
        if p.Name = propName then found <- Some p
        cur <- List.tail cur
    found

let nodeName (node: AdtNode) : string =
    match findProp node "name" with
    | Some p -> bytesToAsciiTrimNul p.Value 0 p.Value.Length
    | None -> ""

let findChild (node: AdtNode) (childName: string) : AdtNode option =
    let mutable cur = node.Children
    let mutable found = None
    while not (List.isEmpty cur) && Option.isNone found do
        let ch = List.head cur
        if nodeName ch = childName then found <- Some ch
        cur <- List.tail cur
    found

let findPath (root: AdtNode) (segments: string list) : AdtNode option =
    let mutable curNode = Some root
    let mutable segs = segments
    while not (List.isEmpty segs) && Option.isSome curNode do
        let seg = List.head segs
        match curNode with
        | Some n -> curNode <- findChild n seg
        | None -> ()
        segs <- List.tail segs
    curNode

let readPropString (node: AdtNode) (propName: string) : string option =
    match findProp node propName with
    | Some p -> Some (bytesToAsciiTrimNul p.Value 0 p.Value.Length)
    | None -> None

let readPropU32 (node: AdtNode) (propName: string) : uint32 option =
    match findProp node propName with
    | Some p when p.Value.Length >= 4 -> Some (getU32Le p.Value 0)
    | _ -> None

let readPropU64 (node: AdtNode) (propName: string) : uint64 option =
    match findProp node propName with
    | Some p when p.Value.Length >= 8 -> Some (getU64Le p.Value 0)
    | _ -> None

let readPropU64s (node: AdtNode) (propName: string) : uint64[] option =
    match findProp node propName with
    | Some p when p.Value.Length >= 8 && (p.Value.Length &&& 7) = 0 ->
        let count = p.Value.Length >>> 3
        let out = Array.zeroCreate<uint64> count
        let mutable i = 0
        while i < count do
            out.[i] <- getU64Le p.Value (i * 8)
            i <- i + 1
        Some out
    | _ -> None

// ---- macOS AVPBooter / XNU vmapple ADT Builder -----------------------------

type VmAppleAdtConfig =
    { ProductName: string
      Model: string
      SocName: string
      SerialNumber: string
      BootArgs: string
      Ecid: uint64
      BoardId: uint32
      ChipId: uint32
      RamBase: GuestIpa
      RamSize: uint64
      NumCpus: int
      PerformanceCores: int
      AicBase: GuestIpa
      AicSize: uint64
      AicVersion: uint32
      Uart0Base: GuestIpa
      CfgBase: GuestIpa
      AesBase: GuestIpa
      BdifBase: GuestIpa
      PvgBase: GuestIpa
      PvgSize: uint64
      VirtioMmioBase: GuestIpa
      VirtioMmioSlots: int
      PcieEcamBase: GuestIpa
      PcieEcamSize: uint64
      KernelIpa: GuestIpa
      KernelSize: uint64
      DeviceTreeIpa: GuestIpa
      DeviceTreeSize: uint64
      TrustCacheIpa: GuestIpa
      TrustCacheSize: uint64
      RandomSeed: byte[] }

let defaultConfig () : VmAppleAdtConfig =
    let seed = Array.zeroCreate<byte> 64
    let mutable i = 0
    while i < 64 do
        seed.[i] <- byte ((i * 37 + 0x5A) &&& 0xFF)
        i <- i + 1
    { ProductName = "VirtualMac2,1"
      Model = "VirtualMac2,1"
      SocName = "Apple M1 (Virtual)"
      SerialNumber = "RBT0VMAPPLE01"
      BootArgs = "serial=3 debug=0x14e -v keepsyms=1"
      Ecid = 0x0011223344556677UL
      BoardId = 0x90u
      ChipId = 0xFE00u
      RamBase = mkGuestIpa VMAPPLE_RAM_BASE
      RamSize = 0x100000000UL // 4 GiB default
      NumCpus = 4
      PerformanceCores = 2
      AicBase = mkGuestIpa VMAPPLE_AIC_BASE
      AicSize = VMAPPLE_AIC_SIZE
      AicVersion = 1u
      Uart0Base = mkGuestIpa VMAPPLE_UART0_BASE
      CfgBase = mkGuestIpa VMAPPLE_CFG_BASE
      AesBase = mkGuestIpa VMAPPLE_AES_BASE
      BdifBase = mkGuestIpa VMAPPLE_BDIF_BASE
      PvgBase = mkGuestIpa VMAPPLE_PVG_BASE
      PvgSize = VMAPPLE_PVG_SIZE
      VirtioMmioBase = mkGuestIpa VMAPPLE_VIRTIO_BASE
      VirtioMmioSlots = 4
      PcieEcamBase = mkGuestIpa VMAPPLE_PCIE_ECAM_BASE
      PcieEcamSize = VMAPPLE_PCIE_ECAM_SIZE
      KernelIpa = mkGuestIpa (VMAPPLE_RAM_BASE + 0x00200000UL)
      KernelSize = 0x02000000UL
      DeviceTreeIpa = mkGuestIpa (VMAPPLE_RAM_BASE + 0x04000000UL)
      DeviceTreeSize = 0x00010000UL
      TrustCacheIpa = mkGuestIpa (VMAPPLE_RAM_BASE + 0x04100000UL)
      TrustCacheSize = 0x00040000UL
      RandomSeed = seed }

let private makeCpuName (idx: int) : string =
    let buf = Array.zeroCreate<char> 16
    buf.[0] <- 'c'; buf.[1] <- 'p'; buf.[2] <- 'u'
    if idx < 10 then
        buf.[3] <- char (int '0' + idx)
        System.String([| buf.[0]; buf.[1]; buf.[2]; buf.[3] |])
    else
        buf.[3] <- char (int '0' + (idx / 10))
        buf.[4] <- char (int '0' + (idx % 10))
        System.String([| buf.[0]; buf.[1]; buf.[2]; buf.[3]; buf.[4] |])

let private makeVirtioName (idx: int) : string =
    let digit = char (int '0' + (idx % 10))
    System.String([| 'v'; 'i'; 'r'; 't'; 'i'; 'o'; '-'; 'm'; 'm'; 'i'; 'o'; '@'; digit |])

/// Build a complete Apple Device Tree for macOS AVPBooter / XNU vmapple guests.
let buildMacOsGuestAdt (cfg: VmAppleAdtConfig) : AdtNode =
    let nCpus = if cfg.NumCpus < 1 then 1 elif cfg.NumCpus > 16 then 16 else cfg.NumCpus
    let pCores = if cfg.PerformanceCores < 0 then 0 elif cfg.PerformanceCores > nCpus then nCpus else cfg.PerformanceCores

    // /chosen/memory-map
    let memMapNode =
        mkNode "memory-map"
            [ propU64s "Kernel" [| rawGuestIpa cfg.KernelIpa; cfg.KernelSize |]
              propU64s "DeviceTree" [| rawGuestIpa cfg.DeviceTreeIpa; cfg.DeviceTreeSize |]
              propU64s "TrustCache" [| rawGuestIpa cfg.TrustCacheIpa; cfg.TrustCacheSize |]
              propU64s "RAM" [| rawGuestIpa cfg.RamBase; cfg.RamSize |] ]
            []

    // /chosen
    let chosenNode =
        mkNode "chosen"
            [ propString "boot-args" cfg.BootArgs
              propU64 "unique-chip-id" cfg.Ecid
              propU32 "board-id" cfg.BoardId
              propU32 "chip-id" cfg.ChipId
              propU32 "debug-enabled" 1u
              propU32 "nvram-total-size" 4096u
              propU32 "nvram-bank-size" 2048u
              propBytes "random-seed" cfg.RandomSeed ]
            [ memMapNode ]

    // /product & /defaults
    let productNode =
        mkNode "product"
            [ propString "product-name" cfg.ProductName
              propString "product-description" "RBT-OS EL2 Virtual Apple Silicon Mac"
              propString "product-soc-name" cfg.SocName ]
            []

    let defaultsNode =
        mkNode "defaults"
            [ propString "platform-name" "vmapple"
              propString "compatible" "apple,vmapple" ]
            []

    // /cpus (Apple Firestorm P-cores + Icestorm E-cores, 24 MHz timebase)
    let mutable cpuNodesRev = []
    let mutable c = 0
    while c < nCpus do
        let isPerf = c < pCores
        let compat = if isPerf then "apple,firestorm" else "apple,icestorm"
        let clusterType = if isPerf then "P" else "E"
        let clockHz = if isPerf then 3200000000u else 2064000000u
        let l2Size = if isPerf then 0xC00000u else 0x400000u
        let cpuNode =
            mkNode (makeCpuName c)
                [ propString "device_type" "cpu"
                  propStringList "compatible" [ compat; "ARM,v8" ]
                  propU32 "reg" (uint32 c)
                  propU32 "cpu-id" (uint32 c)
                  propString "cluster-type" clusterType
                  propString "state" "running"
                  propU32 "timebase-frequency" VMAPPLE_REFCLK_HZ
                  propU32 "fixed-frequency" VMAPPLE_REFCLK_HZ
                  propU32 "clock-frequency" clockHz
                  propU32 "icache-size" (if isPerf then 196608u else 131072u)
                  propU32 "dcache-size" (if isPerf then 131072u else 65536u)
                  propU32 "l2-cache-size" l2Size
                  propString "enable-method" "psci" ]
                []
        cpuNodesRev <- cpuNode :: cpuNodesRev
        c <- c + 1

    let cpusNode =
        mkNode "cpus"
            [ propU32 "#address-cells" 1u
              propU32 "#size-cells" 0u
              propU32 "timebase-frequency" VMAPPLE_REFCLK_HZ ]
            (revList cpuNodesRev)

    // /arm-io children: aic, uart0, vmapple-cfg, vmapple-aes, vmapple-bdif, apple-gfx-mmio, virtio-mmio, apcie
    let aicNode =
        mkNode "aic"
            [ propStringList "compatible"
                (if cfg.AicVersion = 2u then [ "apple,aic2"; "aic,2" ] else [ "apple,aic"; "aic,1" ])
              propU64s "reg" [| rawGuestIpa cfg.AicBase; cfg.AicSize |]
              propU32 "#interrupt-cells" 3u
              propEmpty "interrupt-controller"
              propU32 "aic-version" cfg.AicVersion
              propU32 "afi-fast-ipi" 1u ]
            []

    let uart0Node =
        mkNode "uart0"
            [ propStringList "compatible" [ "arm,pl011"; "uart-1,samsung" ]
              propU64s "reg" [| rawGuestIpa cfg.Uart0Base; VMAPPLE_UART0_SIZE |]
              propU32s "interrupts" [| 0u; 1u; 4u |]
              propU32 "clock-frequency" VMAPPLE_REFCLK_HZ ]
            []

    let cfgNode =
        mkNode "vmapple-cfg"
            [ propString "compatible" "apple,vmapple-cfg"
              propU64s "reg" [| rawGuestIpa cfg.CfgBase; VMAPPLE_CFG_SIZE |]
              propU32s "interrupts" [| 0u; 2u; 4u |] ]
            []

    let aesNode =
        mkNode "vmapple-aes"
            [ propStringList "compatible" [ "apple,vmapple-aes"; "aes,s8000" ]
              propU64s "reg" [| rawGuestIpa cfg.AesBase; VMAPPLE_AES_SIZE |]
              propU32s "interrupts" [| 0u; 3u; 4u |] ]
            []

    let bdifNode =
        mkNode "vmapple-bdif"
            [ propString "compatible" "apple,vmapple-bdif"
              propU64s "reg" [| rawGuestIpa cfg.BdifBase; VMAPPLE_BDIF_SIZE |]
              propU32s "interrupts" [| 0u; 4u; 4u |] ]
            []

    let pvgNode =
        mkNode "apple-gfx-mmio"
            [ propStringList "compatible" [ "apple,paravirt-gfx"; "apple,gfx-mmio" ]
              propU64s "reg" [| rawGuestIpa cfg.PvgBase; cfg.PvgSize |]
              propU32s "interrupts" [| 0u; 5u; 4u |]
              propU32 "pg-api-version" 0x00010002u ]
            []

    let pcieNode =
        mkNode "apcie"
            [ propStringList "compatible" [ "apple,vmapple-pcie"; "pci-host-ecam-generic" ]
              propString "device_type" "pci"
              propU32 "#address-cells" 3u
              propU32 "#size-cells" 2u
              propU64s "reg" [| rawGuestIpa cfg.PcieEcamBase; cfg.PcieEcamSize |]
              propU32s "bus-range" [| 0u; 15u |] ]
            []

    let mutable armIoRev =
        [ pcieNode; pvgNode; bdifNode; aesNode; cfgNode; uart0Node; aicNode ]
    let vSlots = if cfg.VirtioMmioSlots < 0 then 0 elif cfg.VirtioMmioSlots > 8 then 8 else cfg.VirtioMmioSlots
    let mutable s = 0
    while s < vSlots do
        let slotBase = addGuestIpa cfg.VirtioMmioBase (uint64 s * VMAPPLE_VIRTIO_STRIDE)
        let vNode =
            mkNode (makeVirtioName s)
                [ propString "compatible" "virtio,mmio"
                  propU64s "reg" [| rawGuestIpa slotBase; VMAPPLE_VIRTIO_STRIDE |]
                  propU32s "interrupts" [| 0u; uint32 (16 + s); 4u |] ]
                []
        armIoRev <- vNode :: armIoRev
        s <- s + 1

    let armIoNode =
        mkNode "arm-io"
            [ propString "compatible" "arm-io,vmapple"
              propU32 "#address-cells" 2u
              propU32 "#size-cells" 2u ]
            (revList armIoRev)

    // Root node: device-tree
    mkNode "device-tree"
        [ propStringList "compatible" [ cfg.ProductName; "AppleARM" ]
          propString "model" cfg.Model
          propString "manufacturer" "Apple Inc."
          propString "serial-number" cfg.SerialNumber
          propString "target-type" "VMA2MACOS"
          propU32 "#address-cells" 2u
          propU32 "#size-cells" 2u
          propU32 "clock-frequency" VMAPPLE_REFCLK_HZ
          propU32 "timebase-frequency" VMAPPLE_REFCLK_HZ ]
        [ chosenNode; productNode; defaultsNode; cpusNode; armIoNode ]

// ---- Strict Validator for AVPBooter / XNU ADT Trees ------------------------

let rec private countNodesAndProps (node: AdtNode) : struct (int * int) =
    let mutable nodes = 1
    let mutable props = listLength node.Props
    let mutable cur = node.Children
    while not (List.isEmpty cur) do
        let struct (cn, cp) = countNodesAndProps (List.head cur)
        nodes <- nodes + cn
        props <- props + cp
        cur <- List.tail cur
    struct (nodes, props)

let private startsWithPrefix (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while i < prefix.Length && ok do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

/// Validate that a decoded ADT contains all required AVPBooter/XNU nodes and properties.
let validateMacOsGuestAdt (root: AdtNode) : AdtResult<AdtSummary> =
    if nodeName root <> "device-tree" then
        AdtErr (MissingRequiredNode "/device-tree")
    else
        match findPath root [ "chosen" ], findPath root [ "chosen"; "memory-map" ], findPath root [ "cpus" ], findPath root [ "arm-io" ], findPath root [ "product" ] with
        | None, _, _, _, _ -> AdtErr (MissingRequiredNode "/chosen")
        | _, None, _, _, _ -> AdtErr (MissingRequiredNode "/chosen/memory-map")
        | _, _, None, _, _ -> AdtErr (MissingRequiredNode "/cpus")
        | _, _, _, None, _ -> AdtErr (MissingRequiredNode "/arm-io")
        | _, _, _, _, None -> AdtErr (MissingRequiredNode "/product")
        | Some chosen, Some _memMap, Some cpus, Some armIo, Some product ->
            match readPropU32 cpus "timebase-frequency" with
            | None -> AdtErr (MissingRequiredProp ("/cpus", "timebase-frequency"))
            | Some tb when tb <> VMAPPLE_REFCLK_HZ ->
                AdtErr (InvalidPropValue ("/cpus", "timebase-frequency"))
            | Some tb ->
                match readPropString chosen "boot-args" with
                | None -> AdtErr (MissingRequiredProp ("/chosen", "boot-args"))
                | Some _ ->
                    match readPropString product "product-name" with
                    | None -> AdtErr (MissingRequiredProp ("/product", "product-name"))
                    | Some prodName ->
                        let cpuCount = listLength cpus.Children
                        if cpuCount < 1 then
                            AdtErr (MissingRequiredNode "/cpus/cpu0")
                        else
                            let hasAic = Option.isSome (findChild armIo "aic")
                            let hasUart = Option.isSome (findChild armIo "uart0")
                            let hasCfg = Option.isSome (findChild armIo "vmapple-cfg")
                            let hasAes = Option.isSome (findChild armIo "vmapple-aes")
                            let hasBdif = Option.isSome (findChild armIo "vmapple-bdif")
                            let hasPvg = Option.isSome (findChild armIo "apple-gfx-mmio")
                            if not hasAic then AdtErr (MissingRequiredNode "/arm-io/aic")
                            elif not hasUart then AdtErr (MissingRequiredNode "/arm-io/uart0")
                            elif not hasCfg then AdtErr (MissingRequiredNode "/arm-io/vmapple-cfg")
                            elif not hasAes then AdtErr (MissingRequiredNode "/arm-io/vmapple-aes")
                            elif not hasBdif then AdtErr (MissingRequiredNode "/arm-io/vmapple-bdif")
                            elif not hasPvg then AdtErr (MissingRequiredNode "/arm-io/apple-gfx-mmio")
                            else
                                let mutable virtioCount = 0
                                let mutable cur = armIo.Children
                                while not (List.isEmpty cur) do
                                    let ch = List.head cur
                                    if startsWithPrefix (nodeName ch) "virtio-mmio@" then
                                        virtioCount <- virtioCount + 1
                                    cur <- List.tail cur
                                let struct (totalNodes, totalProps) = countNodesAndProps root
                                AdtOk
                                    { TotalNodes = totalNodes
                                      TotalProps = totalProps
                                      CpuCount = cpuCount
                                      TimebaseHz = tb
                                      ProductName = prodName
                                      HasAic = hasAic
                                      HasUart0 = hasUart
                                      HasVmAppleCfg = hasCfg
                                      HasVmAppleAes = hasAes
                                      HasVmAppleBdif = hasBdif
                                      HasAppleGfxMmio = hasPvg
                                      VirtioSlotCount = virtioCount }
