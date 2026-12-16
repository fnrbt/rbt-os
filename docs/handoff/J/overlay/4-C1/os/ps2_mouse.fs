[<AutoOpen>]
module Ps2Mouse

// ============================================================================
// PS/2 mouse on the i8042 aux port (track J, for the desktop on stock QEMU
// until USB HID pointers are the default).  Polled: the mouse IRQ (12) stays
// off, a small proc drains aux bytes (status bit 5) every ps2mPollUs and
// posts 3-byte packets to the input rings (input.fs, track T) as a mouse
// device: INPUT_REL code 0 (x) / 1 (y, screen down = positive), INPUT_BTN
// code 0 left / 1 right / 2 middle (value 1 down, 0 up), then INPUT_SYN.
// Keyboard bytes (status bit 5 clear) are never touched here: those stay
// with the keyboard ISR / ps2Service (xhci.fs).
// ============================================================================
let ps2mPollUs = 4000
let mutable ps2mDev = 0
let mutable ps2mOn = 0
let mutable ps2mPackets = 0
let mutable ps2mResyncs = 0
let mutable ps2mBtns = 0
let ps2mPkt : int[] = Array.zeroCreate 3
let mutable ps2mN = 0

// next aux byte, or -1 (none within ~tries polls)
let ps2mRead (tries: int) =
    let mutable g = 0
    while (portIn8 0x64 &&& 0x21) <> 0x21 && g < tries do
        let _ = portIn8 0x80
        g <- g + 1
    if (portIn8 0x64 &&& 0x21) = 0x21 then portIn8 0x60 else -1

// command to the mouse (0xD4 prefix), returns its ACK (0xFA) or -1
let ps2mCmd (c: int) =
    ps2Cmd 0xD4
    ps2WaitIn ()
    portOut8 0x60 c
    ps2mRead 50000

let ps2mProbe () =
    if ps2Present = 0 then 0
    else
        ps2Cmd 0xA8                       // enable the aux port (IRQ12 stays off)
        let d = ps2mCmd 0xF6              // defaults
        let e = ps2mCmd 0xF4              // stream mode on
        putS "[PS2M] mouse defaults ack="
        putx16 d
        putS " enable ack="
        putx16 e
        nl ()
        if e = 0xFA then 1 else 0

let ps2mSigned (v: int) (sign: int) = if sign <> 0 then v - 256 else v

let ps2mPacket () =
    let b0 = ps2mPkt.[0]
    let dx = ps2mSigned ps2mPkt.[1] (b0 &&& 0x10)
    let dy = ps2mSigned ps2mPkt.[2] (b0 &&& 0x20)
    ps2mPackets <- ps2mPackets + 1
    if dx <> 0 then inputPost INPUT_REL ps2mDev 0 dx
    if dy <> 0 then inputPost INPUT_REL ps2mDev 1 (0 - dy)
    let btns = b0 &&& 7
    let mutable b = 0
    while b < 3 do
        let now = (btns >>> b) &&& 1
        if now <> ((ps2mBtns >>> b) &&& 1) then inputPost INPUT_BTN ps2mDev b now
        b <- b + 1
    ps2mBtns <- btns
    inputPost INPUT_SYN ps2mDev 0 0

let ps2mByte (v: int) =
    // byte 0 always has bit 3 set: resync on anything else
    if ps2mN = 0 && (v &&& 0x08) = 0 then ps2mResyncs <- ps2mResyncs + 1
    else
        ps2mPkt.[ps2mN] <- v
        ps2mN <- ps2mN + 1
        if ps2mN = 3 then
            ps2mN <- 0
            ps2mPacket ()

let rec ps2mProc () =
    let _ = sync Never (tscPerUs * ps2mPollUs)
    let mutable g = 0
    let mutable v = ps2mRead 0
    while v >= 0 && g < 96 do
        ps2mByte v
        g <- g + 1
        v <- ps2mRead 0
    ps2mProc ()

// kernel.fs, after ps2Init (the controller is set up, IRQ1 routed)
let ps2MouseStart () =
    if ps2mProbe () = 1 then
        ps2mDev <- inputDevRegister 3 0 0 0 0 0
        ps2mOn <- 1
        let pid = spawnWith 16384 0 50 (fun () -> ps2mProc ())
        putS "[PS2M] mouse ready dev="
        putd ps2mDev
        putS " pid="
        putd pid
        nl ()
    else putS "[PS2M] no PS/2 mouse\n"
