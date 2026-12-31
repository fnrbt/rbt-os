/// One virtio-net exchange with a private test peer on the QEMU arm64 `virt` machine: send a request,
/// verify the reply, acknowledge it. Nothing here may use the heap, strings or module state.
///
/// Runs with the MMU on (scratch identity-mapped as coherent Normal memory) or off. With it off,
/// unaligned access faults, so packets are only accessed bytewise.
module ArmNetwork

[<Literal>]
let private DtbLimit = 0x200000UL
[<Literal>]
let private NetDevice = 1UL
[<Literal>]
let private RxQueue = 0UL
[<Literal>]
let private TxQueue = 1UL

// Pages of the scratch area.
[<Literal>]
let private RxRing = 0x0000UL
[<Literal>]
let private TxRing = 0x1000UL
[<Literal>]
let private RxData = 0x2000UL
[<Literal>]
let private TxData = 0x3000UL

/// Each queue uses one descriptor, slot 0.
[<Literal>]
let private Head = 0UL
[<Literal>]
let private DeviceWrites = 2UL
/// At least 1530 bytes: virtio header plus the largest untagged or VLAN-tagged frame.
[<Literal>]
let private RxCapacity = 4096UL

// Byte offsets in a data page: virtio header, then a 60-byte frame without FCS.
[<Literal>]
let private Destination = 12
[<Literal>]
let private Source = 18
[<Literal>]
let private Payload = 26
[<Literal>]
let private PayloadSize = 46
[<Literal>]
let private PacketSize = 72UL

[<Literal>]
let private EtherType = 0x88B5
[<Literal>]
let private PeerMac = 0x020000000001UL

// ---- packets ------------------------------------------------------------------
// A MAC address is a number whose most significant of 48 bits is sent first.

let private get (packet: KPtr) (at: int) : int = kRd8 packet (at * 1<bytes>)
let private put (packet: KPtr) (at: int) (value: int) : unit = kWr8 packet (at * 1<bytes>) value

let private macByte (mac: uint64) (index: int) : int =
    int ((mac >>> (40 - 8 * index)) &&& 255UL)

let private putMac (packet: KPtr) (at: int) (mac: uint64) : unit =
    let mutable i = 0
    while i < 6 do
        put packet (at + i) (macByte mac i)
        i <- i + 1

let private hasMac (packet: KPtr) (at: int) (mac: uint64) : bool =
    let mutable i = 0
    while i < 6 && get packet (at + i) = macByte mac i do
        i <- i + 1
    i = 6

/// The request: an all-zero virtio header, a guest-to-peer frame and payload 0, 1, 2, ...
let private writeRequest (tx: KPtr) (guest: uint64) : unit =
    let mutable i = 0
    while i < Destination do
        put tx i 0
        i <- i + 1
    putMac tx Destination PeerMac
    putMac tx Source guest
    Mem.setBe16 tx 24<bytes> EtherType
    i <- 0
    while i < PayloadSize do
        put tx (Payload + i) i
        i <- i + 1

/// Turn the completed request into the acknowledgement: the complement of the reply's payload.
let private writeAck (tx: KPtr) (rx: KPtr) : unit =
    let mutable i = Payload
    while i < Payload + PayloadSize do
        put tx i (get rx i ^^^ 255)
        i <- i + 1

/// Payload byte i is nonce ^ i, for a nonce in 1..254.
let private replyPayloadValid (rx: KPtr) : bool =
    let nonce = get rx Payload
    let mutable i = 0
    while i < PayloadSize && get rx (Payload + i) = (nonce ^^^ i) do
        i <- i + 1
    nonce <> 0 && nonce <> 255 && i = PayloadSize

/// Without offloads the virtio header's flags (0) and gso_type (1) must be zero. num_buffers is not
/// checked: QEMU versions differ on setting it when mergeable buffers are not negotiated.
let private replyValid (rx: KPtr) (guest: uint64) : bool =
    get rx 0 = 0
    && get rx 1 = 0
    && hasMac rx Destination guest
    && hasMac rx Source PeerMac
    && Mem.be16 rx 24<bytes> = EtherType
    && replyPayloadValid rx

// ---- device -------------------------------------------------------------------

/// Config bytes 0..7, little endian: MAC, then the status word. 0UL if the generation keeps changing.
let private readConfig (dev: uint64) : uint64 =
    let mutable config = 0UL
    let mutable tries = 8
    while config = 0UL && tries > 0 do
        let before = ArmVirtio.generation dev
        let low = ArmVirtio.config32 dev 0UL
        let high = ArmVirtio.config32 dev 4UL
        if ArmVirtio.generation dev = before then config <- low ||| (high <<< 32)
        tries <- tries - 1
    config

/// The device's MAC address; 0UL unless the link is up and the address is a nonzero unicast one.
let private linkMac (dev: uint64) : uint64 =
    let config = readConfig dev
    let mutable mac = 0UL
    let mutable i = 0
    while i < 6 do
        mac <- (mac <<< 8) ||| ((config >>> (8 * i)) &&& 255UL)
        i <- i + 1
    let linkUp = (config &&& 0x1000000000000UL) <> 0UL
    let multicast = (mac &&& 0x010000000000UL) <> 0UL
    if linkUp && not multicast then mac else 0UL

let private startQueues (dev: uint64) (scratch: uint64) : bool =
    ArmVirtio.setup dev RxQueue (scratch + RxRing)
    && ArmVirtio.setup dev TxQueue (scratch + TxRing)
    && ArmVirtio.desc (scratch + RxRing) Head (scratch + RxData) RxCapacity DeviceWrites 0UL
    && ArmVirtio.desc (scratch + TxRing) Head (scratch + TxData) PacketSize 0UL 0UL
    && ArmVirtio.start dev

/// Send the packet in the TX page and wait until the device is done with it.
let private transmit (dev: uint64) (scratch: uint64) : bool =
    ArmVirtio.submit dev TxQueue (scratch + TxRing) Head
    && ArmVirtio.waitUsed dev (scratch + TxRing) Head 0UL 0UL = 0UL

let private receive (dev: uint64) (scratch: uint64) : bool =
    ArmVirtio.waitUsed dev (scratch + RxRing) Head PacketSize PacketSize = PacketSize

/// The receive buffer is posted before the request, so the reply cannot be dropped.
let private exchange (dev: uint64) (scratch: uint64) (guest: uint64) : bool =
    let rx = kptrOf (int64 (scratch + RxData))
    let tx = kptrOf (int64 (scratch + TxData))
    writeRequest tx guest
    if not (ArmVirtio.submit dev RxQueue (scratch + RxRing) Head
            && transmit dev scratch
            && receive dev scratch
            && replyValid rx guest) then false
    else
        writeAck tx rx
        transmit dev scratch

/// The device's MAC address, e.g. 0x525400123456UL, once the whole exchange has succeeded; 0UL on any
/// error. `scratch` is page-aligned, identity-mapped memory reserved for DMA; its first four pages are
/// used. The device is reset before returning so that it no longer uses them; a failed reset is an error too.
[<NoAllocSysV("arm_network")>]
let probe (dtb: uint64) (scratch: uint64) : uint64 =
    let dev = ArmVirtio.find dtb DtbLimit NetDevice
    if dev = 0UL then 0UL
    else
        // No offloads.
        let negotiated = ArmVirtio.negotiate dev (uint64 (VnetWire.mac ||| VnetWire.status))
        let mac = if negotiated then linkMac dev else 0UL
        let result =
            if mac <> 0UL && startQueues dev scratch && exchange dev scratch mac then mac
            else
                ArmVirtio.fail dev
                0UL
        if ArmVirtio.reset dev then result else 0UL
