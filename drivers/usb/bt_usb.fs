module BtUsb

// Bluetooth USB HCI (legacy transport): commands on EP0, events on the
// interrupt pipe. Intel ROM Secure Send alone uses bulk OUT/IN for HCI.
// The class process owns all protocol state; xHCI only sees IPC handles.
let private ctrlOp = 10
let private altOp = 11
let private bulkInOp = 12
let private intrInOp = 13
let private isoInOp = 14
let private stopOp = 15
let private bulkOutOp = 16
let private isoOutOp = 17
let private depth = 4
let private maxEvent = 257<bytes>
let private maxCommand = 258<bytes>
let private voiceBytes = 48<bytes>
let private voiceFrame = voiceBytes + 3<bytes>

// Round an IN transfer TRB length up to a clean multiple of wMaxPacketSize so xHCI
// never hits BABBLE DETECTED (CC=3) when a device returns a full packet on Bulk/Intr IN.
let btAlignTrbLen (minBytes: int) (mps: int) : int =
    let step = if mps > 0 then mps else 64
    if minBytes <= 0 then step
    else ((minBytes + step - 1) / step) * step

// Pure HCI event, command, ACL, L2CAP, and SCO framing helpers.
let btHciEventLen (paramLen: int) : int =
    if paramLen < 0 || paramLen > 255 then -1 else 2 + paramLen

let btHciCmdLenValid (paramLen: int) (maxCmdBytes: int) : bool =
    paramLen >= 0 && paramLen <= 255 && 3 + paramLen <= maxCmdBytes

let btHciCmdReplyValid (code: int) (n: int) : bool =
    if code = 0x0E then n >= 5 && n <= 257
    elif code = 0x0F then n = 6
    else true

let btAclFrameLen (aclLen: int) (maxBytes: int) : int =
    if aclLen < 0 then -1
    else
        let total = 4 + aclLen
        if total > maxBytes then -1 else total

let btAclHandleMatch (rawHandle: int) (expected: int) : bool =
    expected <> 0 && (rawHandle &&& 0xDFFF) = (expected &&& 0xFFF)

let btL2capFrameValid (totalLen: int) (l2capLen: int) : bool =
    totalLen >= 8 && l2capLen >= 0 && l2capLen = totalLen - 8

let btL2capSigAdvance (pos: int) (sigLen: int) (totalLen: int) : int =
    if pos < 8 || sigLen < 0 || pos + 4 > totalLen then -1
    elif sigLen > totalLen - (pos + 4) then -1
    else pos + 4 + sigLen

let btVoiceFrameValid (payloadLen: int) (maxVoiceBytes: int) : bool =
    payloadLen >= 0 && payloadLen <= maxVoiceBytes

// Pure Intel TLV / image / DDC and MTK WMT / image validation helpers.
let btIntelTlvAdvance (pos: int) (size: int) (total: int) : int =
    if pos < 1 || size < 0 || total < 2 || pos > total - 2 then -1
    elif size > total - (pos + 2) then -1
    else pos + 2 + size

let btIntelVersionResult (valid: bool) (pos: int) (total: int) (cnvi: int) (cnvr: int) (mode: int) (secure: int) : int =
    if not valid || pos <> total then USB_EPROTO
    elif (cnvi &&& 0x0FFF) <> 0x0400 || (cnvr &&& 0x0FFF) <> 0x0410 then -95
    elif mode = 3 || (mode = 1 && secure = 0) then mode
    else -95

let btIntelImageHeaderValid (size: int) (rsaType: int) (ecdsaVer: int) (ecdsaType: int) : bool =
    size > 964 && rsaType = 0x00010000 && ecdsaVer = 6 && ecdsaType = 0x00020000

let btIntelImageCmdLen (pos: int) (head: int) (paramLen: int) (size: int) : int =
    if pos < 964 || head < 964 || head > pos || pos >= size || size - pos < 3 then -1
    elif paramLen < 0 || paramLen > 255 then -1
    else
        let len = 3 + paramLen
        if len > size - pos || pos - head > 252 - len then -1
        else len

let btIntelDdcEntryLen (lenByte: int) (pos: int) (size: int) : int =
    if pos < 0 || pos >= size || lenByte < 0 || lenByte > 255 then -1
    else
        let n = 1 + lenByte
        if n < 3 || n > 255 || n > size - pos then -1
        else n

let btMtkWmtExpectedLen (op: int) : int =
    if op = 6 then 9 else 7

let btMtkWmtReplyStatus (op: int) (n: int) (evt: int) (evtLen: int) (wmtFlag: int) (wmtOp: int) (wmtLen: int) (b6: int) (b7: int) (b8: int) : int =
    let expected = btMtkWmtExpectedLen op
    if n = 0 then USB_ETIMEDOUT
    elif n < 0 then n
    elif n <> expected || evt <> 0xE4 || wmtFlag <> 2 || wmtOp <> op || evtLen <> n - 2 || wmtLen <> n - 6 then USB_EPROTO
    elif op = 6 then
        if b7 = 4 && b8 = 4 then 0 else USB_EPROTO
    else b6

let btMtkImageSectionsValid (size: int) (sections: int) : bool =
    size >= 96 && sections > 0 && sections <= (size - 96) / 64

let btMtkImageSectionValid (size: int) (sections: int) (off: int) (count: int) : bool =
    if not (btMtkImageSectionsValid size sections) || count < 0 then false
    elif count = 0 then true
    else
        let dataStart = 96 + sections * 64
        off >= dataStart && off <= size && count <= size - off

let btMtkImageChunkFlag (pos: int) (chunkLen: int) (count: int) : int =
    if pos = 0 then 1
    elif chunkLen = count - pos then 3
    else 2
let private audioOpen = 1
let private audioClose = 2
let private audioFrame = 3

// Playback and capture are point-to-point grants for a single peer.
// Messages: kind, session generation, transferred BufH (audioFrame only).
// Frames are 48 host audio octets for the narrowband synchronous link.
// Both directions use the same protocol; only the provider allocates
// generations. The client can close or reopen the audio link without HID.
type AudioPort =
    { Playback: RecvEndpoint; Capture: SendEndpoint }

type PeerBinding =
    { RootPort: int; Device: int; Desktop: SendEndpoint; Witness: SendEndpoint; Audio: AudioPort option }

type private BondPort = { Request: SendEndpoint; Reply: RecvEndpoint }

type private BoundPeer =
    { Ports: PeerBinding; Relative: InputRelative; mutable Generation: int; mutable Closed: bool; mutable Slot: int }

type private Voice =
    { Port: AudioPort; Interface: int; InDci: int; OutDci: int; Packet: int<bytes>
      Frame: BufH; OutData: BufH; OutResults: BufH; Results: BufH array
      Data: BufH array; Pending: MsgH array
      mutable Generation: int; mutable Handle: int; mutable Status: int
      mutable Used: int<bytes>; mutable Active: bool; mutable Published: bool; mutable Retired: int }

let private read (m: MsgH) (off: int<bytes>) = int (kRd64 (msgPayloadK (int m)) off)
let private wr (m: MsgH) (off: int<bytes>) (value: int64) = kWr64 (msgPayloadK (int m)) off value
let private alloc (n: int<bytes>) = bufH (bufAlloc (int n))
let private release (b: BufH) = if b <> 0<bufh> then bufRelease (bufRaw b)
let private slotOf m = (read m 8<bytes> >>> 8) &&& 127

type private Pipe =
    { Dci: int; Op: int; Packet: int<bytes>; Frame: BufH
      Data: BufH array; Pending: MsgH array
      mutable Armed: bool; mutable Used: int<bytes> }

type private Channel =
    { Psm: int; Local: int; ConnId: int; ConfigId: int
      mutable Remote: int; mutable PendingConfig: int; mutable Configured: bool }

type private Hid =
    { Control: Channel; Interrupt: Channel
      mutable KeyLo: int64; mutable KeyHi: int64; mutable KeyType: int
      mutable NewKey: bool; mutable UsedKey: bool; mutable Encrypted: bool
      mutable Running: bool; mutable Reconnect: bool; mutable Protocol: int
      Ports: PeerBinding; Pointer: InputRelative; mutable Down: int64; mutable Buttons: int; mutable Consumer: int }

type private Controller =
    { Slot: int; Request: RingH; Completion: RingH; Serial: int
      Io: BufH; Reply: BufH; Intr: Pipe; OutDci: int
      mutable BootIn: Pipe option
      BulkIn: int; BulkInPacket: int<bytes>; Hid: Hid option; Peer: BoundPeer option; Voice: Voice option
      mutable Address: int64
      mutable UsbId: int; mutable Error: int; mutable Cancelled: int; mutable LastOp: int
      mutable Expected: int; mutable ReplyPipe: int
      mutable Received: int<bytes>; mutable Status: int; mutable Credits: int
      mutable Booted: bool; mutable SecureResult: int
      mutable AsyncStatus: bool; mutable Handle: int; mutable PairEvents: int
      mutable AuthStatus: int; mutable Echo: bool }

type private Driver =
    { Class: RecvEndpoint; Firmware: FwClient; Bond: BondPort option
      mutable Done: Event; mutable Rebuild: bool; mutable ScanReconnect: bool
      Peers: BoundPeer array; Slots: Controller option array }

let private channel psm local connId configId =
    { Psm = psm; Local = local; ConnId = connId; ConfigId = configId
      Remote = 0; PendingConfig = 0; Configured = false }

let private keyboard ports pointer =
    { Control = channel 0x11 0x40 0x48 0x4A; Interrupt = channel 0x13 0x41 0x49 0x4B
      KeyLo = 0L; KeyHi = 0L; KeyType = -1; NewKey = false; UsedKey = false; Encrypted = false
      Running = false; Reconnect = false; Protocol = -1; Ports = ports; Pointer = pointer; Down = 0L
      Buttons = 0; Consumer = 0 }

let private peerAddress = 0x001BDC0F0001L
let private addrAt a off =
    u32ToI64 (kRd32 a off) ||| (int64 (kRd16 a (off + 4<bytes>)) <<< 32)

let private putAddr a off adr =
    kWr32 a off (sx32 adr)
    kWr16 a (off + 4<bytes>) (int (adr >>> 32))

let private keyAt (report: int64) i = int ((report >>> ((i + 2) * 8)) &&& 255L)

let private keyIn report usage =
    let mutable i = 0
    while i < 6 && keyAt report i <> usage do i <- i + 1
    i

// The desktop must learn of the attachment before any X/Y movement. A report
// can share a transfer with the protocol handshake, ahead of Running.
let private post (h: Hid) kind code value =
    if kind <> INPUT_REL || code > 1 || (h.Pointer.RelativeAttached && inputRelativeFlush h.Pointer) then
        inputSend h.Ports.Desktop kind h.Ports.Device code value
    inputSend h.Ports.Witness kind h.Ports.Device code value

let private postBits h kind baseCode oldValue newValue =
    let diff = oldValue ^^^ newValue
    for bit = 0 to 2 do
        if (diff >>> bit) &&& 1 <> 0 then
            let code = if kind = INPUT_BTN then baseCode + bit
                       elif bit = 0 then 0x0CE2 else 0x0CE8 + bit
            post h kind code ((newValue >>> bit) &&& 1)

let private postPointer (h: Hid) buttons x y wheel =
    if h.Buttons <> buttons || x <> 0 || y <> 0 || wheel <> 0 then
        postBits h INPUT_BTN 0 h.Buttons buttons
        h.Buttons <- buttons
        if x <> 0 then post h INPUT_REL 0 x
        if y <> 0 then post h INPUT_REL 1 y
        if wheel <> 0 then post h INPUT_REL 8 wheel
        post h INPUT_SYN 0 0

let private postConsumer (h: Hid) bits =
    if bits <> h.Consumer then
        postBits h INPUT_KEY 0 h.Consumer bits
        h.Consumer <- bits
        post h INPUT_SYN 0 0

let private signedByte a off =
    let x = kRd8 a off
    if x < 128 then x else x - 256

let private postKeyboard (h: Hid) (report: int64) =
    let previous = h.Down
    if report <> previous then
        let mutable valid = true
        let mutable i = 0
        while i < 6 && valid do
            let usage = keyAt report i
            valid <- usage = 0 || (usage >= 4 && usage <= 0x65)
            i <- i + 1
        if valid then
            let mods = int (report &&& 255L)
            let diff = int ((report ^^^ previous) &&& 255L)
            let mutable changed = diff <> 0
            for bit = 0 to 7 do
                if (diff >>> bit) &&& 1 <> 0 then
                    post h INPUT_KEY (0xE0 + bit) ((mods >>> bit) &&& 1)
            for i = 0 to 5 do
                let usage = keyAt previous i
                if usage <> 0 && keyIn previous usage = i && keyIn report usage = 6 then
                    post h INPUT_KEY usage 0
                    changed <- true
            for i = 0 to 5 do
                let usage = keyAt report i
                if usage <> 0 && keyIn report usage = i && keyIn previous usage = 6 then
                    post h INPUT_KEY usage 1
                    changed <- true
            h.Down <- report
            if changed then post h INPUT_SYN 0 0

// Every caller has lost the peer. A detach without queue room stays pending in
// the binding, and completionEvent retries it once the desktop makes room.
let private releaseInput (h: Hid) =
    postKeyboard h 0L
    postPointer h 0 0 0 0
    postConsumer h 0
    inputRelativeSet h.Pointer false |> ignore

let private voicePort port iface inDci outDci packet =
    let size = voiceFrame
    { Port = port; Interface = iface; InDci = inDci; OutDci = outDci; Packet = packet
      Frame = alloc voiceFrame; OutData = alloc size; OutResults = alloc 24<bytes>
      Data = Array.init depth (fun _ -> alloc size); Results = Array.init depth (fun _ -> alloc 24<bytes>)
      Pending = Array.zeroCreate<MsgH> depth; Generation = 0; Handle = 0; Status = -1
      Used = 0<bytes>; Active = false; Published = false; Retired = 0 }

let private disposeVoice (v: Voice) =
    release v.Frame
    release v.OutData
    release v.OutResults
    for i = 0 to depth - 1 do
        release v.Data.[i]
        release v.Results.[i]

let private voiceReady (v: Voice) =
    let mutable ok = v.Frame <> 0<bufh> && v.OutData <> 0<bufh> && v.OutResults <> 0<bufh>
    for i = 0 to depth - 1 do
        ok <- ok && v.Data.[i] <> 0<bufh> && v.Results.[i] <> 0<bufh>
    ok

// Share a buffer only with the authenticated recipient of this record.
// The sender retains its original reference.
let private sendRecord tx tag first second (b: BufH) =
    let dest = endpointReceiverForSend tx
    if dest <= 0 then false
    elif b <> 0<bufh> && bufShareTo (bufRaw b) dest <> 1 then false
    elif endpointTrySend4To tx dest tag first second (bufRaw b) = 1 then true
    else
        if b <> 0<bufh> then bufCancelGrant (bufRaw b) dest
        false

let private audioSend tx kind generation b = sendRecord tx kind generation 0 b

let private makePipe dci op packet =
    { Dci = dci; Op = op; Packet = packet; Frame = alloc (max maxEvent packet)
      Data = Array.init depth (fun _ -> alloc packet); Pending = Array.zeroCreate<MsgH> depth
      Armed = false; Used = 0<bytes> }

let private pipeReady (p: Pipe) =
    let mutable ok = p.Frame <> 0<bufh>
    for i = 0 to depth - 1 do ok <- ok && p.Data.[i] <> 0<bufh>
    ok

let private disposePipe (p: Pipe) =
    for i = 0 to depth - 1 do release p.Data.[i]
    release p.Frame

let private submit (d: Controller) (op: int) (dci: int) (setup: int64) (n: int<bytes>) (b: BufH) (results: BufH) =
    let m = usbClassAlloc () * 1<msgh>
    if m = 0<msgh> then 0<msgh>
    else
        wr m 0<bytes> (int64 op)
        wr m 8<bytes> (int64 ((d.Slot <<< 8) ||| dci))
        wr m 16<bytes> setup
        wr m 24<bytes> (int64 n)
        wr m 32<bytes> (int64 b)
        wr m 40<bytes> (int64 d.Completion)
        wr m 48<bytes> 0L
        wr m 56<bytes> 0L
        wr m 64<bytes> (int64 results)
        if b <> 0<bufh> && bufShareTo (bufRaw b) d.Serial <> 1 then
            msgRelease (int m)
            0<msgh>
        else
            let resultGrant = results = 0<bufh> || bufShareTo (bufRaw results) d.Serial = 1
            if resultGrant && usbClassSend (int d.Request) (int m) = 1 then m
            else
                if b <> 0<bufh> then bufCancelGrant (bufRaw b) d.Serial
                if resultGrant && results <> 0<bufh> then bufCancelGrant (bufRaw results) d.Serial
                msgRelease (int m)
                0<msgh>

let private send d op dci setup n b =
    submit d op dci setup n b 0<bufh>

let private arm d (p: Pipe) i =
    let arg = int64 p.Packet
    let m = send d p.Op p.Dci arg 0<bytes> p.Data.[i]
    p.Pending.[i] <- m
    if m = 0<msgh> then d.Error <- USB_EAGAIN

let private onEvent (d: Controller) (p: Pipe) (a: KPtr) (n: int<bytes>) =
    if n < 2<bytes> || n > maxEvent then
        d.Error <- USB_EPROTO
    else
    let code = kRd8 a 0<bytes>
    match d.Voice with
    | Some v when code = 0x2C && n = 19<bytes> && addrAt a 5<bytes> = peerAddress && v.Status = -1 ->
        v.Status <- kRd8 a 2<bytes>
        if v.Status = 0 then
            v.Handle <- kRd16 a 3<bytes> &&& 0xFFF
            if v.Handle = 0 || kRd8 a 11<bytes> <> 2 || kRd8 a 18<bytes> <> 2 then
                v.Status <- USB_EPROTO
    | Some v when code = 0x05 && n = 6<bytes> && v.Handle <> 0 && kRd8 a 2<bytes> = 0 && (kRd16 a 3<bytes> &&& 0xFFF) = v.Handle ->
        v.Handle <- 0
    | _ -> ()
    if code >= 0x03 && code <= 0x59 then
        match d.Hid with
        | Some h ->
            if code = 0x03 && n = 13<bytes> && addrAt a 5<bytes> = peerAddress then
                if kRd8 a 2<bytes> = 0 && kRd8 a 11<bytes> = 1 then d.Handle <- kRd16 a 3<bytes> &&& 0xFFF
                else d.Error <- USB_EPROTO
            elif d.Handle <> 0 then
                if code = 0x05 && n = 6<bytes> && (kRd16 a 3<bytes> &&& 0xFFF) = d.Handle && kRd8 a 2<bytes> = 0 then
                    d.Handle <- 0
                    releaseInput h
                    h.Encrypted <- false
                    h.Reconnect <- h.Running
                    h.Running <- false
                elif code = 0x06 && n = 5<bytes> && (kRd16 a 3<bytes> &&& 0xFFF) = d.Handle then
                    d.AuthStatus <- kRd8 a 2<bytes>
                elif (code = 0x08 || code = 0x59) && n >= 6<bytes> && (kRd16 a 3<bytes> &&& 0xFFF) = d.Handle then
                    h.Encrypted <- kRd8 a 2<bytes> = 0 && kRd8 a 5<bytes> <> 0
                    if not h.Encrypted then
                        releaseInput h
                        d.Error <- USB_EPROTO
                elif code = 0x17 && n = 8<bytes> && addrAt a 2<bytes> = peerAddress then
                    d.PairEvents <- d.PairEvents ||| 1
                elif code = 0x31 && n = 8<bytes> && addrAt a 2<bytes> = peerAddress then
                    d.PairEvents <- d.PairEvents ||| 2
                elif code = 0x33 && n = 12<bytes> && addrAt a 2<bytes> = peerAddress then
                    d.PairEvents <- d.PairEvents ||| 4
                elif code = 0x18 && n = 25<bytes> && addrAt a 2<bytes> = peerAddress then
                    let kind = kRd8 a 24<bytes>
                    if h.KeyType < 0 && (kind = 4 || kind = 5 || kind = 7 || kind = 8) then
                        h.KeyLo <- kRd64 a 8<bytes>
                        h.KeyHi <- kRd64 a 16<bytes>
                        h.KeyType <- kind
                        h.NewKey <- true
                    else d.Error <- USB_EPROTO
        | None -> ()
    if code = 0x10 then d.Error <- USB_EPROTO // Hardware Error
    elif code = 0xFF && n > 2<bytes> then
        let sub = kRd8 a 2<bytes>
        if p.Op = bulkInOp && sub = 6 && n = 7<bytes> && kRd16 a 4<bytes> = 0xFC09 then
            let result = kRd8 a 3<bytes>
            let status = kRd8 a 6<bytes>
            d.SecureResult <- result ||| status
        elif p.Op = intrInOp && sub = 2 && n = 9<bytes> then
            d.Booted <- true
            d.Credits <- kRd8 a 4<bytes>
    elif p.Op = d.ReplyPipe then
        if not (btHciCmdReplyValid code (int n)) then
            d.Error <- USB_EPROTO
        elif code = 0x0E && n >= 5<bytes> then
            d.Credits <- kRd8 a 2<bytes>
            if d.Expected <> 0 && d.Expected = kRd16 a 3<bytes> then
                if n < 6<bytes> then d.Error <- USB_EPROTO
                else
                    d.Status <- kRd8 a 5<bytes>
                    d.Received <- n - 5<bytes>
                    kCopy (bufAddrK d.Reply) (kAdd a 5<bytes>) d.Received
                d.Expected <- 0
        elif code = 0x0F && n = 6<bytes> then
            d.Credits <- kRd8 a 3<bytes>
            let status = kRd8 a 2<bytes>
            if d.Expected <> 0 && d.Expected = kRd16 a 4<bytes> && (status <> 0 || d.AsyncStatus) then
                d.Status <- status
                d.Expected <- 0

// The event header and body may span multiple interrupt packets (notably
// Read Local Supported Commands on both devices). Keep framing per endpoint.
let private consume (d: Controller) (p: Pipe) (src: KPtr) (n: int<bytes>) =
    let a = bufAddrK p.Frame
    let mutable pos = 0<bytes>
    if p.Used < 0<bytes> || p.Used >= maxEvent || n < 0<bytes> then
        p.Used <- 0<bytes>
        d.Error <- USB_EPROTO
    while pos < n && d.Error = 0 do
        let head = kAdd src pos
        let complete =
            if p.Used = 0<bytes> && n - pos >= 2<bytes> then btHciEventLen (kRd8 head 1<bytes>) * 1<bytes>
            else maxEvent + 1<bytes>
        if complete < 0<bytes> then
            p.Used <- 0<bytes>
            d.Error <- USB_EPROTO
        elif complete <= n - pos then
            onEvent d p head complete
            pos <- pos + complete
        else
            let target = if p.Used < 2<bytes> then 2<bytes> else btHciEventLen (kRd8 a 1<bytes>) * 1<bytes>
            if target < 0<bytes> || p.Used >= target || target > maxEvent then
                p.Used <- 0<bytes>
                d.Error <- USB_EPROTO
            else
                let take = min (n - pos) (target - p.Used)
                kCopy (kAdd a p.Used) head take
                p.Used <- p.Used + take
                pos <- pos + take
                if p.Used >= 2<bytes> then
                    let total = btHciEventLen (kRd8 a 1<bytes>) * 1<bytes>
                    if total < 0<bytes> then
                        p.Used <- 0<bytes>
                        d.Error <- USB_EPROTO
                    elif p.Used = total then
                        onEvent d p a p.Used
                        p.Used <- 0<bytes>

let private signalChannel (d: Controller) (ch: Channel) a n code id =
    if code = 3 && id = ch.ConnId && n = 8<bytes> && kRd16 a 2<bytes> = ch.Local then
        let result = kRd16 a 4<bytes>
        if result = 0 && kRd16 a 0<bytes> >= 0x40 then ch.Remote <- kRd16 a 0<bytes>
        elif result <> 1 then d.Error <- USB_EPROTO // 1 = pending
    elif code = 4 && n >= 4<bytes> && kRd16 a 0<bytes> = ch.Local then
        // The known HID peer uses basic mode and an optional MTU hint.
        if kRd16 a 2<bytes> = 0 &&
           (n = 4<bytes> || (n = 8<bytes> && kRd16 a 4<bytes> = 0x0201 && kRd16 a 6<bytes> >= 48)) then
            ch.PendingConfig <- id
        else d.Error <- USB_EPROTO
    elif code = 5 && id = ch.ConfigId && n >= 6<bytes> && kRd16 a 0<bytes> = ch.Local then
        ch.Configured <- kRd16 a 2<bytes> = 0 && kRd16 a 4<bytes> = 0
        if not ch.Configured then d.Error <- USB_EPROTO

let private onAcl (d: Controller) a (n: int<bytes>) =
    if d.Error <> 0 then ()
    else
    match d.Hid with
    | Some h when d.Handle <> 0 && h.Encrypted && n >= 8<bytes> && n <= maxEvent &&
                  btAclHandleMatch (kRd16 a 0<bytes>) d.Handle &&
                  btL2capFrameValid (int n) (kRd16 a 4<bytes>) ->
        let cid = kRd16 a 6<bytes>
        if cid = 1 then
            let mutable pos = 8<bytes>
            while pos + 4<bytes> <= n && d.Error = 0 do
                let code = kRd8 a pos
                let id = kRd8 a (pos + 1<bytes>)
                let len = kRd16 a (pos + 2<bytes>) * 1<bytes>
                let nextPos = btL2capSigAdvance (int pos) (int len) (int n) * 1<bytes>
                if nextPos < 0<bytes> then d.Error <- USB_EPROTO
                else
                    pos <- pos + 4<bytes>
                    if id <> 0 then
                        let p = kAdd a pos
                        if code = 9 && id = 0x47 && len = 4<bytes> && kRd32 p 0<bytes> = 0x13579BDF then
                            d.Echo <- true
                        else
                            signalChannel d h.Control p len code id
                            signalChannel d h.Interrupt p len code id
                    pos <- nextPos
        elif cid = h.Control.Local && n = 9<bytes> && h.Protocol = -1 then
            h.Protocol <- kRd8 a 8<bytes>
        elif cid = h.Interrupt.Local && n >= 10<bytes> && h.Protocol = 0 && kRd8 a 8<bytes> = 0xA1 then
            match kRd8 a 9<bytes> with
            | 1 when n = 18<bytes> && kRd8 a 11<bytes> = 0 -> postKeyboard h (kRd64 a 10<bytes>)
            | 2 when n = 14<bytes> && kRd8 a 10<bytes> <= 7 ->
                postPointer h (kRd8 a 10<bytes>) (signedByte a 11<bytes>) (signedByte a 12<bytes>) (signedByte a 13<bytes>)
            | 3 when n = 11<bytes> && kRd8 a 10<bytes> <= 7 -> postConsumer h (kRd8 a 10<bytes>)
            | _ -> ()
    | _ -> ()

// Bulk IN is a USB byte stream; a short transfer may split the HCI packet.
let private consumeAcl (d: Controller) (p: Pipe) (src: KPtr) (n: int<bytes>) =
    let a = bufAddrK p.Frame
    let mutable pos = 0<bytes>
    if p.Used < 0<bytes> || p.Used >= maxEvent || n < 0<bytes> then
        p.Used <- 0<bytes>
        d.Error <- USB_EPROTO
    while pos < n && d.Error = 0 do
        let target =
            if p.Used < 4<bytes> then 4<bytes>
            else btAclFrameLen (kRd16 a 2<bytes>) (int maxEvent) * 1<bytes>
        if target < 0<bytes> || p.Used >= target then
            p.Used <- 0<bytes>
            d.Error <- USB_EPROTO
        else
            let take = min (n - pos) (target - p.Used)
            kCopy (kAdd a p.Used) (kAdd src pos) take
            p.Used <- p.Used + take
            pos <- pos + take
            if p.Used >= 4<bytes> then
                let total = btAclFrameLen (kRd16 a 2<bytes>) (int maxEvent) * 1<bytes>
                if total < 0<bytes> then
                    p.Used <- 0<bytes>
                    d.Error <- USB_EPROTO
                elif p.Used = total then
                    onAcl d a p.Used
                    p.Used <- 0<bytes>

let private completionEvent (s: Driver) =
    let mutable ready = Never
    for item in s.Slots do
        match item with
        | Some d when d.Error <> USB_EGONE ->
            let arrived v =
                // Losing the writer is not evidence that DMA retired. Keep
                // all device buffers until the owner confirms DETACH.
                if v = RING_CLOSED then
                    d.Error <- USB_EGONE
                    s.Rebuild <- true
                    s.ScanReconnect <- true
                    0
                else v
            ready <- Choose(ready, Wrap(Recv (int d.Completion), arrived))
        | _ -> ()
    for peer in s.Peers do
        if not (inputRelativeFlush peer.Relative) then
            // Zero makes a nested wait come back here; Rebuild does so for run.
            let writable (_: int) =
                s.Rebuild <- true
                0
            ready <- Choose(ready, Wrap(EndpointWritable(peer.Relative.RelativeOutput, 4), writable))
    s.Done <- ready

// Arm the retry if an attachment change did not fit, also for nested waits.
let private settleRelative (s: Driver) =
    if Array.exists (fun (peer: BoundPeer) -> not (inputRelativeFlush peer.Relative)) s.Peers then
        s.Rebuild <- true
        completionEvent s

let private receive s d (p: Pipe) (m: MsgH) =
    let mutable i = 0
    while i < depth && p.Pending.[i] <> m do i <- i + 1
    if i < depth then
        p.Pending.[i] <- 0<msgh>
        let status = read m 48<bytes>
        let n = read m 24<bytes> * 1<bytes>
        if status = USB_EGONE then
            d.Cancelled <- d.Cancelled + 1
            d.Error <- status
        elif p.Armed && d.Error = 0 then
            if status <> 0 then d.Error <- status
            elif n < 0<bytes> || n > p.Packet then d.Error <- USB_EPROTO
            elif n > 0<bytes> then
                if p.Op = bulkInOp && d.Booted then consumeAcl d p (bufAddrK p.Data.[i]) n
                else consume d p (bufAddrK p.Data.[i]) n
                settleRelative s
            if d.Error <> 0 && d.Error <> USB_EGONE then s.ScanReconnect <- true
            else
                match d.Hid with
                | Some h when h.Reconnect -> s.ScanReconnect <- true
                | _ ->
                    match d.Voice with
                    | Some v when v.Active && v.Handle = 0 -> s.ScanReconnect <- true
                    | _ -> ()
        elif p.Armed && d.Error <> USB_EGONE then
            s.ScanReconnect <- true
        // Release the returned message before allocating its replacement.
        msgRelease (int m)
        if p.Armed && d.Error = 0 then
            arm d p i
            if d.Error <> 0 && d.Error <> USB_EGONE then s.ScanReconnect <- true
    else msgRelease (int m)

let private armVoice d (v: Voice) i =
    let m = submit d isoInOp v.InDci 3L v.Packet v.Data.[i] v.Results.[i]
    v.Pending.[i] <- m
    if m = 0<msgh> then d.Error <- USB_EAGAIN

let private consumeVoice (v: Voice) a n =
    let frame = bufAddrK v.Frame
    let mutable pos = 0<bytes>
    while pos < n do
        let target = if v.Used < 3<bytes> then 3<bytes> else (3 + kRd8 frame 2<bytes>) * 1<bytes>
        let count = min (target - v.Used) (n - pos)
        kCopy (kAdd frame v.Used) (kAdd a pos) count
        v.Used <- v.Used + count
        pos <- pos + count
        if v.Used >= 3<bytes> then
            let len = kRd8 frame 2<bytes> * 1<bytes>
            if not (btVoiceFrameValid (int len) (int voiceBytes)) then
                v.Used <- 0<bytes>
                pos <- n
            elif v.Used = len + 3<bytes> then
                if len = voiceBytes && kRd16 frame 0<bytes> = v.Handle && v.Published &&
                   endpointSendRoom v.Port.Capture >= 12 then
                    let b = alloc len
                    if b <> 0<bufh> then
                        kCopy (bufAddrK b) (kAdd frame 3<bytes>) len
                        bufSetLen (bufRaw b) (int len)
                        audioSend v.Port.Capture audioFrame v.Generation b |> ignore
                        release b
                v.Used <- 0<bytes>

let private receiveVoice s (d: Controller) (v: Voice) (m: MsgH) =
    let mutable i = 0
    while i < depth && v.Pending.[i] <> m do i <- i + 1
    if i < depth then
        v.Pending.[i] <- 0<msgh>
        let status = read m 48<bytes>
        if status = USB_EGONE then
            d.Cancelled <- d.Cancelled + 1
            v.Retired <- v.Retired + 1
            d.Error <- status
        elif status = USB_ECANCELED then v.Retired <- v.Retired + 1
        elif status <> 0 then
            d.Error <- status
            if status <> USB_EGONE then s.ScanReconnect <- true
        elif v.Active && v.Handle <> 0 && d.Handle <> 0 && d.Error = 0 then
            let actual = bufAddrK v.Results.[i]
            for td = 0 to 2 do
                let off = td * 8<bytes>
                let cc = kRd32 actual (off + 4<bytes>)
                let n = kRd32 actual off * 1<bytes>
                if (cc = CC_SUCCESS || cc = CC_SHORT_PACKET) && n >= 0<bytes> && n <= v.Packet then
                    if n > 0<bytes> then consumeVoice v (kAdd (bufAddrK v.Data.[i]) (td * v.Packet)) n
                else v.Used <- 0<bytes>
        msgRelease (int m)
        if v.Active && v.Handle <> 0 && d.Handle <> 0 && d.Error = 0 then
            armVoice d v i
            if d.Error <> 0 && d.Error <> USB_EGONE then s.ScanReconnect <- true
        elif v.Active then s.ScanReconnect <- true
    else msgRelease (int m)

let private dispatch (s: Driver) (m: MsgH) =
    match s.Slots.[slotOf m] with
    | Some d when read m 0<bytes> = intrInOp -> receive s d d.Intr m
    | Some d when read m 0<bytes> = bulkInOp ->
        match d.BootIn with
        | Some p -> receive s d p m
        | None -> msgRelease (int m)
    | Some d when read m 0<bytes> = isoInOp ->
        match d.Voice with
        | Some v -> receiveVoice s d v m
        | None -> msgRelease (int m)
    | _ -> msgRelease (int m) // timed-out request or retired slot

let private completeTransfer s (d: Controller) (m: MsgH) =
    if m = 0<msgh> then USB_EAGAIN
    else
        let dl = deadlineInMs 3000L<ms>
        let mutable waiting = true
        let mutable result = USB_ETIMEDOUT
        while waiting do
            let word = syncUntil s.Done dl
            let v = usbClassDecode word
            if word = 0 then
                completionEvent s
                if d.Error = USB_EGONE then
                    result <- USB_EGONE
                    waiting <- false
            elif v <= 0 then waiting <- false
            elif v = int m then
                let status = read m 48<bytes>
                result <- if status = 0 then read m 24<bytes> else status
                msgRelease v
                waiting <- false
            else dispatch s (v * 1<msgh>)
        // If we timed out xHCI still holds its grant; the caller abandons
        // this I/O buffer rather than reusing it while the TD is outstanding.
        result

let private transfer s d op dci setup n b =
    completeTransfer s d (send d op dci setup n b)

let private control s d bm req value index (n: int<bytes>) =
    if d.Error <> 0 then d.Error
    else
        let setup = int64 bm ||| (int64 req <<< 8) ||| (int64 value <<< 16) ||| (int64 index <<< 32)
        transfer s d ctrlOp 0 setup n d.Io

let private sendCommand s d bulk op (n: int<bytes>) =
    if d.Error <> 0 then d.Error
    elif not (btHciCmdLenValid (int n) (int maxCommand)) then USB_EPROTO
    else
        d.LastOp <- op
        let a = bufAddrK d.Io
        kWr16 a 0<bytes> op
        kWr8 a 2<bytes> (int n)
        let total = n + 3<bytes>
        let rc =
            if bulk then transfer s d bulkOutOp d.OutDci (int64 total) 0<bytes> d.Io
            else control s d 0x20 0 0 0 total
        if rc < 0 then rc elif rc <> int total then USB_EPROTO else 0

let private waitEvent s d what dl =
    let mutable pending = true
    while pending && d.Error = 0 do
        pending <- if what = 0 then d.Expected <> 0 elif what = 1 then d.SecureResult < 0 else not d.Booted
        if pending then
            let word = syncUntil s.Done dl
            let v = usbClassDecode word
            if word = 0 then completionEvent s
            elif v <= 0 then d.Error <- USB_ETIMEDOUT
            else dispatch s (v * 1<msgh>)
    d.Error

let private command s d bulk op (n: int<bytes>) =
    if d.Error <> 0 then d.Error
    elif d.Credits = 0 then USB_EPROTO
    else
        d.Credits <- d.Credits - 1
        d.ReplyPipe <- if bulk then bulkInOp else intrInOp
        d.Expected <- op
        d.Status <- 0
        d.Received <- 0<bytes>
        let rc = sendCommand s d bulk op n
        if rc < 0 then
            d.Expected <- 0
            rc
        else
            let status = waitEvent s d 0 (deadlineInMs 3000L<ms>)
            if status <> 0 then status
            elif d.Status <> 0 then -256 - d.Status
            else int d.Received

let private checkedCommand s d op (n: int<bytes>) (expected: int<bytes>) =
    let rc = command s d false op n
    if rc = int expected then 0
    elif rc < 0 then rc
    else USB_EPROTO

let private startPipe (d: Controller) (p: Pipe) =
    p.Armed <- true
    let mutable i = 0
    while i < depth && d.Error = 0 do
        arm d p i
        i <- i + 1
    d.Error

let private stopPipe s d (p: Pipe) =
    if not p.Armed then 0
    else
        p.Armed <- false
        if d.Error = USB_EGONE then USB_EGONE
        else transfer s d stopOp p.Dci 0L 0<bytes> 0<bufh>

// Intel AX211 (8087:0033): btintel TLV version, RSA CSS/command image,
// Secure Send Result on bulk, then operational bootup on interrupt.
let private intelVersion s d =
    kWr8 (bufAddrK d.Io) 3<bytes> 0xFF
    let n = command s d false 0xFC05 1<bytes>
    if n < 0 then n
    else
        let a = bufAddrK d.Reply
        let mutable pos = 1<bytes>
        let mutable mode = 0
        let mutable cnvi = 0
        let mutable cnvr = 0
        let mutable secure = -1
        let mutable valid = true
        let total = n * 1<bytes>
        while pos + 2<bytes> <= total && valid do
            let kind = kRd8 a pos
            let size = kRd8 a (pos + 1<bytes>) * 1<bytes>
            let nextPos = btIntelTlvAdvance (int pos) (int size) (int total) * 1<bytes>
            if nextPos < 0<bytes> then valid <- false
            else
                pos <- pos + 2<bytes>
                if kind = 0x10 && size = 4<bytes> then cnvi <- kRd32 a pos
                elif kind = 0x11 && size = 4<bytes> then cnvr <- kRd32 a pos
                elif kind = 0x1C && size = 1<bytes> then mode <- kRd8 a pos
                elif kind = 0x2F && size = 1<bytes> then secure <- kRd8 a pos
                pos <- nextPos
        // This USB ID/path supports the 0040-0041 RSA image.
        btIntelVersionResult valid (int pos) (int total) cnvi cnvr mode secure

let private intelFragment s d kind (src: KPtr) (n: int<bytes>) =
    let a = bufAddrK d.Io
    kWr8 a 3<bytes> kind
    kCopy (kAdd a 4<bytes>) src n
    let rc = command s d true 0xFC09 (n + 1<bytes>)
    if rc = 1 then 0 elif rc < 0 then rc else USB_EPROTO

let private intelImage s d bulkIn (b: BufH) =
    let size = bufLen (bufRaw b) * 1<bytes>
    let a = bufAddrK b
    // AX211 images carry both a 644-byte RSA and 320-byte ECDSA
    // header. This bootloader uses RSA, but the command data follows both.
    let payload = 964<bytes>
    if not (btIntelImageHeaderValid (int size) (kRd32 a 8<bytes>) (kRd8 a 644<bytes>) (kRd32 a 652<bytes>)) then USB_EPROTO
    else
        let bulkTrb = btAlignTrbLen (int maxEvent) (int d.BulkInPacket) * 1<bytes>
        let pipe = makePipe bulkIn bulkInOp bulkTrb
        d.BootIn <- Some pipe
        let mutable rc = if pipeReady pipe then startPipe d pipe else -12
        if rc = 0 then rc <- intelFragment s d 0 a 128<bytes>
        if rc = 0 then rc <- intelFragment s d 3 (kAdd a 128<bytes>) 252<bytes>
        if rc = 0 then rc <- intelFragment s d 3 (kAdd a 380<bytes>) 4<bytes>
        if rc = 0 then rc <- intelFragment s d 2 (kAdd a 388<bytes>) 252<bytes>
        if rc = 0 then rc <- intelFragment s d 2 (kAdd a 640<bytes>) 4<bytes>
        let mutable pos = payload
        let mutable head = pos
        let mutable bootAddr = 0
        let mutable hasBootAddr = false
        while rc = 0 && pos < size do
            let len =
                if size - pos < 3<bytes> then -1<bytes>
                else btIntelImageCmdLen (int pos) (int head) (kRd8 a (pos + 2<bytes>)) (int size) * 1<bytes>
            if len < 0<bytes> then rc <- USB_EPROTO
            else
                let count = pos + len - head
                if kRd16 a pos = 0xFC0E && len = 10<bytes> then
                    bootAddr <- kRd32 a (pos + 3<bytes>)
                    hasBootAddr <- true
                pos <- pos + len
                if int count % 4 = 0 then
                    rc <- intelFragment s d 1 (kAdd a head) count
                    head <- pos
        if rc = 0 then
            if head <> size || not hasBootAddr then rc <- USB_EPROTO
            else
                rc <- waitEvent s d 1 (deadlineInMs 5000L<ms>)
                if rc = 0 && d.SecureResult <> 0 then rc <- USB_EPROTO
        let stopped = stopPipe s d pipe
        if stopped = 0 then
            d.BootIn <- None
            disposePipe pipe
        elif rc = 0 then rc <- stopped
        if rc <> 0 then rc
        else
            let io = bufAddrK d.Io
            kWr32 io 3<bytes> 0x01000100
            kWr32 io 7<bytes> bootAddr
            // No Command Complete in ROM. The operational boot event
            // carries the first command credit, as in btusb/btintel.
            let sent = sendCommand s d false 0xFC01 8<bytes>
            if sent <> 0 then sent else waitEvent s d 2 (deadlineInMs 5000L<ms>)

let private intelDdc s d (b: BufH) =
    let size = bufLen (bufRaw b) * 1<bytes>
    let a = bufAddrK b
    let mutable pos = 0<bytes>
    let mutable rc = 0
    while rc = 0 && pos < size do
        let n = btIntelDdcEntryLen (kRd8 a pos) (int pos) (int size) * 1<bytes>
        if n < 0<bytes> then rc <- USB_EPROTO
        else
            kCopy (kAdd (bufAddrK d.Io) 3<bytes>) (kAdd a pos) n
            rc <- checkedCommand s d 0xFC8B n 1<bytes>
            pos <- pos + n
    rc

let private initIntel s d bulkIn =
    let mode = intelVersion s d
    let mutable rc = if mode < 0 then mode else 0
    if mode = 1 then
        let fw = fwLoad s.Firmware "intel/ibt-0040-0041.sfi" 10000000
        if fw <= 0 then rc <- fw
        else
            rc <- intelImage s d bulkIn (bufH fw)
            bufRelease fw
            if rc = 0 then
                let version = intelVersion s d
                rc <- if version = 3 then 0 elif version < 0 then version else USB_EPROTO
    if rc = 0 then
        let ddc = fwLoad s.Firmware "intel/ibt-0040-0041.ddc" 10000000
        if ddc <= 0 then rc <- ddc
        else
            rc <- intelDdc s d (bufH ddc)
            bufRelease ddc
    if rc = 0 then
        kWr64 (bufAddrK d.Io) 3<bytes> 0x0C87L
        rc <- checkedCommand s d 0xFC52 8<bytes> 1<bytes>
    rc

// MT7922 (13d3:3584): WMT commands share EP0 with HCI, but their
// replies are 0xe4 events polled through vendor control IN, not IRQ.
let private mtkWmt s d op flag (size: int<bytes>) =
    let a = bufAddrK d.Io
    kWr8 a 3<bytes> 1
    kWr8 a 4<bytes> op
    kWr16 a 5<bytes> (int size + 1)
    kWr8 a 7<bytes> flag
    let sent = sendCommand s d false 0xFC6F (5<bytes> + size)
    if sent <> 0 then sent
    else
        let dl = deadlineInMs 3000L<ms>
        let size = btMtkWmtExpectedLen op * 1<bytes>
        let mutable n = 0
        while n = 0 && not (deadlinePassed dl) do
            // EP0's status stage can succeed even if the data stage is
            // short. Request exactly this event's wire size, and check the
            // cleared header to recognize the zero-length (not ready) poll.
            kZero a size
            n <- control s d 0xC0 1 48 0 size
            if n > 0 && kRd8 a 0<bytes> = 0 then n <- 0
            if n = 0 then
                let _ = syncUntil Never (deadlineInUs 500L<us>)
                ()
        btMtkWmtReplyStatus op n (kRd8 a 0<bytes>) (kRd8 a 1<bytes>) (kRd8 a 2<bytes>) (kRd8 a 3<bytes>) (kRd16 a 4<bytes>) (kRd8 a 6<bytes>) (if op = 6 then kRd8 a 7<bytes> else 0) (if op = 6 then kRd8 a 8<bytes> else 0)

let private mtkImage s d (b: BufH) =
    let size = bufLen (bufRaw b) * 1<bytes>
    let a = bufAddrK b
    let io = bufAddrK d.Io
    let sections = if size >= 96<bytes> then kRd32 a 44<bytes> else 0
    if not (btMtkImageSectionsValid (int size) sections) then USB_EPROTO
    else
        let mutable rc = 0
        let mutable section = 0
        let mutable used = false
        while rc = 0 && section < sections do
            let head = 96<bytes> + section * 64<bytes>
            let off = kRd32 a (head + 4<bytes>) * 1<bytes>
            let count = kRd32 a (head + 16<bytes>) * 1<bytes>
            if not (btMtkImageSectionValid (int size) sections (int off) (int count)) then
                rc <- USB_EPROTO
            elif count > 0<bytes> then
                used <- true
                let dl = deadlineInMs 2000L<ms>
                let mutable status = 1
                while status = 1 && not (deadlinePassed dl) do
                    kWr8 io 8<bytes> 0 // legacy download mode
                    kCopy (kAdd io 9<bytes>) (kAdd a (head + 12<bytes>)) 52<bytes>
                    status <- mtkWmt s d 1 0 53<bytes>
                    if status = 1 then
                        let _ = syncUntil Never (deadlineInMs 100L<ms>)
                        ()
                if status = 0 then
                    let mutable pos = 0<bytes>
                    while rc = 0 && pos < count do
                        let n = min 250<bytes> (count - pos)
                        let flag = btMtkImageChunkFlag (int pos) (int n) (int count)
                        kCopy (kAdd io 8<bytes>) (kAdd a (off + pos)) n
                        let st = mtkWmt s d 1 flag n
                        rc <- if st <= 0 then st else USB_EPROTO
                        pos <- pos + n
                elif status <> 2 then rc <- if status < 0 then status elif status = 1 then USB_ETIMEDOUT else USB_EPROTO
            section <- section + 1
        if rc = 0 && not used then USB_EPROTO else rc

let private initMtk s d =
    let a = bufAddrK d.Io
    let id = control s d 0xC0 0x63 0x7001 0x0200 4<bytes>
    if id < 0 then id
    elif id <> 4 || kRd32 a 0<bytes> <> 0x7922 then -95
    else
        let version = control s d 0xC0 0x63 0x8002 0x1004 4<bytes>
        if version < 0 then version
        elif version <> 4 || kRd8 a 0<bytes> <> 0 then -95
        else
            let fw = fwLoad s.Firmware "mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin" 10000000
            if fw <= 0 then fw
            else
                let rc = mtkImage s d (bufH fw)
                bufRelease fw
                if rc <> 0 then rc
                else
                    // Allow the patch to activate before enabling Bluetooth.
                    let _ = syncUntil Never (deadlineInMs 100L<ms>)
                    kWr32 a 0<bytes> 0x00010001
                    let set = control s d 0x5E 2 0x7401 0x1890 4<bytes>
                    if set < 0 then set
                    elif set <> 4 then USB_EPROTO
                    else
                        kWr8 a 8<bytes> 1
                        mtkWmt s d 6 0 1<bytes>

let private prefix (d: Controller) (action: string) =
    putS "[BT] "; putS action; putS " slot="; putd d.Slot

let private initHci s d =
    let reply = bufAddrK d.Reply
    let mutable rc = checkedCommand s d 0x0C03 0<bytes> 1<bytes> // Reset
    if rc = 0 then rc <- checkedCommand s d 0x1001 0<bytes> 9<bytes> // Local Version
    let version = if rc = 0 then kRd8 reply 1<bytes> else 0
    let vendor = if rc = 0 then kRd16 reply 5<bytes> else 0
    if rc = 0 then rc <- checkedCommand s d 0x1002 0<bytes> 65<bytes> // Local Supported Commands
    if rc = 0 then rc <- checkedCommand s d 0x1003 0<bytes> 9<bytes> // Local Supported Features
    if rc = 0 && kRd8 reply 5<bytes> &&& 0x40 = 0 then rc <- -95 // LE not supported
    if rc = 0 then rc <- checkedCommand s d 0x2003 0<bytes> 9<bytes> // LE Features
    if rc = 0 then rc <- checkedCommand s d 0x1009 0<bytes> 7<bytes> // BD_ADDR
    if rc = 0 then
        let lo = kRd32 reply 1<bytes>
        let hi = kRd16 reply 5<bytes>
        d.Address <- addrAt reply 1<bytes>
        if d.Address = 0L || d.Address = 0xFFFFFFFFFFFFL then rc <- USB_EPROTO
        else
            prefix d "ready"
            putS " usb="; putx16 (d.UsbId >>> 16); putc 58; putx16 (d.UsbId &&& 65535)
            putS " hci="; putx8 version; putS " mfr="; putx16 vendor
            putS " addr="; putx16 hi; putxFrom (int64 lo) 28; nl ()
    rc

// Root-only test VFS. A file is scoped to both local and remote BD_ADDR;
// the only data in it is the HCI key type and 16-byte key (never printed).
let private keyNameBytes = 32
let private keyBytes = 17
let private copyKeyName address m off =
    let p = kAdd (msgPayloadK m) off
    kWr8 p 0<bytes> 98
    kWr8 p 1<bytes> 116
    kWr8 p 2<bytes> 45
    let hex adr start =
        for i = 0 to 11 do
            let nibble = int ((adr >>> (44 - i * 4)) &&& 15L)
            kWr8 p (start + i * 1<bytes>) (if nibble < 10 then 48 + nibble else 87 + nibble)
    hex address 3<bytes>
    kWr8 p 15<bytes> 45
    hex peerAddress 16<bytes>
    strCopyBytes ".key" (kAdd p 28<bytes>) 4<bytes> |> ignore

let private readKeyFile req reply address =
    let m = msgAlloc (12 + keyNameBytes)
    if m = 0 then -12
    else
        msgWriteI32 m 0 1 // VFS_LOOKUP
        msgWriteI32 m 4 0
        msgWriteI32 m 8 keyNameBytes
        copyKeyName address m 12<bytes>
        let r = vfsCall req reply m
        if r <= 0 then USB_EPROTO
        else
            let ino = if msgReadI32 r 0 = 1 then msgReadI32 r 4 else 0
            msgRelease r
            if ino = 0 then 0
            else
                let m = msgAlloc 24
                if m = 0 then -12
                else
                    vfsRangeHeader m 2 0 ino 0L (keyBytes + 1)
                    let r = vfsCall req reply m
                    if r <= 0 then USB_EPROTO
                    else
                        let b =
                            if msgReadI32 r 0 = 1 && msgReadI32 r 4 = keyBytes then
                                let b = alloc (keyBytes * 1<bytes>)
                                if b = 0<bufh> then -12
                                else
                                    kCopy (bufAddrK b) (kAdd (msgPayloadK r) 8<bytes>) (keyBytes * 1<bytes>)
                                    bufSetLen (bufRaw b) keyBytes
                                    bufRaw b
                            else USB_EPROTO
                        msgRelease r
                        b

let private writeKeyFile req reply address key =
    let m = msgAlloc (20 + keyNameBytes)
    if m = 0 then -12
    else
        msgWriteI32 m 0 4 // VFS_CREATE
        msgWriteI32 m 4 0
        msgWriteI32 m 8 1
        msgWriteI32 m 12 keyNameBytes
        msgWriteI32 m 16 VFS_TYPE_FILE
        copyKeyName address m 20<bytes>
        let r = vfsCall req reply m
        let ino = if r > 0 && msgReadI32 r 0 = 1 then msgReadI32 r 4 else 0
        if r > 0 then msgRelease r
        if ino <= 0 then USB_EPROTO
        else
            let m = msgAlloc (24 + keyBytes)
            if m = 0 then -12
            else
                vfsRangeHeader m 3 0 ino 0L keyBytes
                kCopy (kAdd (msgPayloadK m) 24<bytes>) (bufAddrK key) (keyBytes * 1<bytes>)
                let r = vfsCall req reply m
                let ok = r > 0 && msgReadI32 r 0 = 1 && msgReadI32 r 4 = keyBytes
                if r > 0 then msgRelease r
                if ok then 0 else USB_EPROTO

// Only the bond block receives the test volume's VFS authority. Its client
// names a local address; filenames, inode numbers and the remote peer are
// never under the client's control.
let private bondService (storage: RingH, commands: RecvEndpoint, answers: SendEndpoint) =
    bufCapStrict ()
    let req = sync (Recv (int storage)) 0
    let reply = sync (Recv (int storage)) 0
    let mutable live = true
    while live do
        let op = sync (endpointRecvEvent commands) 0
        if op = ENDPOINT_CLOSED then live <- false
        elif op > 0 then
            let struct (received, lo, hi, raw) = endpointTryRead3 commands
            let address = (int64 hi <<< 32) ||| u32ToI64 lo
            let sender = endpointSenderForRecv commands
            let key = bufH raw
            let granted = received = 1 && raw <> 0 && sender > 0 && bufTakeFrom raw sender = 1
            let result =
                if received <> 1 || address <= 0L || address >= 0xFFFFFFFFFFFFL then USB_EPROTO
                elif req <= 0 || reply <= 0 then USB_EGONE
                elif op = 1 && raw = 0 then readKeyFile req reply address
                elif op = 2 && granted && bufLen raw = keyBytes then writeKeyFile req reply address key
                else USB_EPROTO
            if granted then release key
            let b = if result > 0 then bufH result else 0<bufh>
            let status = if result > 0 then 1 else result
            sendRecord answers (status + 256) lo hi b |> ignore
            release b

let private keyExchange (port: BondPort) op address payload (h: Hid) =
    let lo = sx32 address
    let hi = int (address >>> 32)
    if not (sendRecord port.Request op lo hi payload) then USB_EGONE
    else
        let status = sync (endpointRecvEvent port.Reply) 0
        if status < 0 then USB_EGONE
        else
            let struct (received, fromLo, fromHi, raw) = endpointTryRead3 port.Reply
            let sender = endpointSenderForRecv port.Reply
            let granted = raw <> 0 && sender > 0 && bufTakeFrom raw sender = 1
            let b = bufH raw
            let rc =
                if received <> 1 || fromLo <> lo || fromHi <> hi then USB_EPROTO
                elif status = 257 && op = 1 && granted && bufLen raw = keyBytes then
                    let p = bufAddrK b
                    let kind = kRd8 p 0<bytes>
                    if kind <> 4 && kind <> 5 && kind <> 7 && kind <> 8 then USB_EPROTO
                    else
                        h.KeyType <- kind
                        h.KeyLo <- kRd64 p 1<bytes>
                        h.KeyHi <- kRd64 p 9<bytes>
                        0
                elif status <= 256 && raw = 0 then status - 256
                else USB_EPROTO
            if granted then release b
            rc

let private savedKey (s: Driver) (d: Controller) h =
    match s.Bond with
    | Some port -> keyExchange port 1 d.Address 0<bufh> h
    | None -> USB_EGONE

let private storeKey (s: Driver) (d: Controller) (h: Hid) =
    match s.Bond with
    | None -> USB_EGONE
    | Some port ->
        let b = alloc (keyBytes * 1<bytes>)
        if b = 0<bufh> then -12
        else
            let p = bufAddrK b
            kWr8 p 0<bytes> h.KeyType
            kWr64 p 1<bytes> h.KeyLo
            kWr64 p 9<bytes> h.KeyHi
            bufSetLen (bufRaw b) keyBytes
            let rc = keyExchange port 2 d.Address b h
            release b
            rc

let rec private pump s (d: Controller) dl =
    if d.Error <> 0 then d.Error
    else
        let word = syncUntil s.Done dl
        let v = usbClassDecode word
        if word = 0 then
            completionEvent s
            pump s d dl
        elif v <= 0 then USB_ETIMEDOUT
        else
            dispatch s (v * 1<msgh>)
            d.Error

let private awaitPeer s (d: Controller) ready dl =
    let mutable rc = 0
    while rc = 0 && d.Handle <> 0 && not (ready ()) do
        rc <- pump s d dl
    if rc = 0 && d.Handle = 0 then USB_EGONE else rc

let private asyncCommand s d op n =
    d.AsyncStatus <- true
    let r = command s d false op n
    d.AsyncStatus <- false
    if r < 0 then r else 0

let private authenticate s (d: Controller) (h: Hid) =
    let io = bufAddrK d.Io
    let bonded = h.KeyType >= 0
    d.AuthStatus <- -1
    d.PairEvents <- 0
    h.NewKey <- false
    h.UsedKey <- false
    kWr16 io 3<bytes> d.Handle
    let mutable rc = asyncCommand s d 0x0411 2<bytes>
    let dl = deadlineInMs 15000L<ms>
    while rc = 0 && d.Handle <> 0 && d.AuthStatus <= 0 &&
          (d.AuthStatus < 0 || (if bonded then not h.UsedKey else not h.NewKey)) do
        if d.PairEvents &&& 1 <> 0 then
            d.PairEvents <- d.PairEvents &&& ~~~1
            putAddr io 3<bytes> peerAddress
            if bonded then
                kWr64 io 9<bytes> h.KeyLo
                kWr64 io 17<bytes> h.KeyHi
                rc <- checkedCommand s d 0x040B 22<bytes> 7<bytes>
                h.UsedKey <- rc = 0
            else rc <- checkedCommand s d 0x040C 6<bytes> 7<bytes>
        elif d.PairEvents &&& 2 <> 0 then
            d.PairEvents <- d.PairEvents &&& ~~~2
            if bonded then rc <- USB_EPROTO
            else
                putAddr io 3<bytes> peerAddress
                kWr8 io 9<bytes> 3 // NoInputNoOutput, Just Works, dedicated bonding
                kWr8 io 10<bytes> 0
                kWr8 io 11<bytes> 2
                rc <- checkedCommand s d 0x042B 9<bytes> 7<bytes>
        elif d.PairEvents &&& 4 <> 0 then
            d.PairEvents <- d.PairEvents &&& ~~~4
            if bonded then rc <- USB_EPROTO
            else
                putAddr io 3<bytes> peerAddress
                rc <- checkedCommand s d 0x042C 6<bytes> 7<bytes>
        else rc <- pump s d dl
    if rc = 0 && d.AuthStatus <> 0 then USB_EPROTO else rc

let private aclSend s (d: Controller) cid (n: int<bytes>) =
    if d.Error <> 0 then d.Error
    elif d.Handle = 0 then USB_EGONE
    elif n < 0<bytes> || n > maxCommand - 8<bytes> then USB_EPROTO
    else
        let io = bufAddrK d.Io
        kWr16 io 0<bytes> (d.Handle ||| 0x2000)
        kWr16 io 2<bytes> (int n + 4)
        kWr16 io 4<bytes> (int n)
        kWr16 io 6<bytes> cid
        let total = n + 8<bytes>
        let sent = transfer s d bulkOutOp d.OutDci (int64 total) 0<bytes> d.Io
        if sent = int total then 0 elif sent < 0 then sent else USB_EPROTO

let private sigSend s d code ident (n: int<bytes>) =
    let io = bufAddrK d.Io
    kWr8 io 8<bytes> code
    kWr8 io 9<bytes> ident
    kWr16 io 10<bytes> (int n)
    aclSend s d 1 (n + 4<bytes>)

let private openChannel s d (ch: Channel) =
    let io = bufAddrK d.Io
    let dl = deadlineInMs 5000L<ms>
    ch.Remote <- 0
    ch.PendingConfig <- 0
    ch.Configured <- false
    kWr16 io 12<bytes> ch.Psm
    kWr16 io 14<bytes> ch.Local
    let mutable rc = sigSend s d 2 ch.ConnId 4<bytes>
    if rc = 0 then rc <- awaitPeer s d (fun () -> ch.Remote <> 0) dl
    if rc = 0 then
        kWr16 io 12<bytes> ch.Remote
        kWr16 io 14<bytes> 0
        rc <- sigSend s d 4 ch.ConfigId 4<bytes>
    if rc = 0 then rc <- awaitPeer s d (fun () -> ch.PendingConfig <> 0) dl
    if rc = 0 then
        kWr16 io 12<bytes> ch.Remote
        kWr16 io 14<bytes> 0
        kWr16 io 16<bytes> 0
        rc <- sigSend s d 5 ch.PendingConfig 6<bytes>
    if rc = 0 then rc <- awaitPeer s d (fun () -> ch.Configured) dl
    rc

let private closeVoice s (d: Controller) (v: Voice) =
    let active = v.Active
    v.Active <- false
    v.Used <- 0<bytes>
    if v.Published then
        audioSend v.Port.Capture audioClose v.Generation 0<bufh> |> ignore
        v.Published <- false
    if d.Error <> USB_EGONE then
        if v.Handle <> 0 && d.Handle <> 0 && d.Error = 0 then
            let io = bufAddrK d.Io
            kWr16 io 3<bytes> v.Handle
            kWr8 io 5<bytes> 0x13
            let rc = asyncCommand s d 0x0406 3<bytes>
            if rc <> 0 && d.Handle <> 0 && v.Handle <> 0 then d.Error <- rc
            if rc = 0 && v.Handle <> 0 then
                let dl = deadlineInMs 3000L<ms>
                while d.Error = 0 && d.Handle <> 0 && v.Handle <> 0 do
                    d.Error <- pump s d dl
        if active && d.Error <> USB_EGONE then
            let rc = transfer s d altOp 0 (int64 v.Interface) 0<bytes> 0<bufh>
            if rc < 0 then d.Error <- rc
    if active then
        prefix d "audio retired"
        putS " generation="; putd v.Generation
        putS " cancelled="; putd v.Retired; nl ()

let private startVoice s (d: Controller) (peer: BoundPeer) (v: Voice) =
    if peer.Closed || d.Handle = 0 || v.Active || endpointReceiverForSend v.Port.Capture <= 0 then 0
    elif Array.exists ((<>) 0<msgh>) v.Pending then USB_EAGAIN
    elif not (voiceReady v) then -12
    else
        let io = bufAddrK d.Io
        v.Status <- -1
        v.Handle <- 0
        v.Retired <- 0
        kWr16 io 3<bytes> d.Handle
        kWr32 io 5<bytes> 8000
        kWr32 io 9<bytes> 8000
        kWr16 io 13<bytes> 13
        kWr16 io 15<bytes> 0x0060
        kWr8 io 17<bytes> 2
        kWr16 io 18<bytes> 0x0388
        let mutable rc = asyncCommand s d 0x0428 17<bytes>
        if rc = 0 then rc <- awaitPeer s d (fun () -> v.Status <> -1) (deadlineInMs 3000L<ms>)
        if rc = 0 && v.Status <> 0 then rc <- USB_EPROTO
        if rc = 0 then
            rc <- transfer s d altOp 0 (int64 (v.Interface ||| (2 <<< 8))) 0<bytes> 0<bufh>
            if rc >= 0 then
                v.Active <- true
                rc <- 0
                let mutable i = 0
                while i < depth && d.Error = 0 do
                    armVoice d v i
                    i <- i + 1
                if d.Error <> 0 then rc <- d.Error
        if rc = 0 then
            peer.Generation <- peer.Generation + 1
            v.Generation <- peer.Generation
            v.Published <- audioSend v.Port.Capture audioOpen v.Generation 0<bufh>
            if not v.Published then closeVoice s d v
        else closeVoice s d v
        rc

let private playVoice s (d: Controller) (v: Voice) b =
    let a = bufAddrK v.OutData
    kWr16 a 0<bytes> v.Handle
    kWr8 a 2<bytes> (int voiceBytes)
    kCopy (kAdd a 3<bytes>) (bufAddrK b) voiceBytes
    let result = bufAddrK v.OutResults
    for i = 0 to 2 do kWr64 result (i * 8<bytes>) (int64 v.Packet)
    let rc = completeTransfer s d (submit d isoOutOp v.OutDci 3L v.Packet v.OutData v.OutResults)
    if rc < 0 then d.Error <- rc
    elif v.Handle <> 0 && d.Handle <> 0 && d.Error = 0 then
        for i = 0 to 2 do
            let off = i * 8<bytes>
            if kRd32 result (off + 4<bytes>) <> CC_SUCCESS || kRd32 result off <> int v.Packet then
                d.Error <- USB_EPROTO

// This is an explicit known-peer profile, not general HID discovery.
let private connectPeer s (d: Controller) (h: Hid) =
    let io = bufAddrK d.Io
    h.Reconnect <- false
    h.Protocol <- -1
    h.Encrypted <- false
    d.Echo <- false
    putAddr io 3<bytes> peerAddress
    kWr16 io 9<bytes> 0xCC18
    kWr8 io 11<bytes> 1
    kWr8 io 12<bytes> 0
    kWr16 io 13<bytes> 0
    kWr8 io 15<bytes> 1
    let mutable rc = asyncCommand s d 0x0405 13<bytes>
    let dl = deadlineInMs 10000L<ms>
    while rc = 0 && d.Handle = 0 do rc <- pump s d dl
    if rc = 0 then rc <- authenticate s d h
    if rc = 0 then
        kWr16 io 3<bytes> d.Handle
        kWr8 io 5<bytes> 1
        rc <- asyncCommand s d 0x0413 3<bytes> // Set Connection Encryption
        if rc = 0 then rc <- awaitPeer s d (fun () -> h.Encrypted) dl
    if rc = 0 && h.NewKey then rc <- storeKey s d h
    if rc = 0 then
        kWr32 io 12<bytes> 0x13579BDF
        rc <- sigSend s d 8 0x47 4<bytes>
        if rc = 0 then rc <- awaitPeer s d (fun () -> d.Echo) (deadlineInMs 5000L<ms>)
    if rc = 0 then rc <- openChannel s d h.Control
    if rc = 0 then rc <- openChannel s d h.Interrupt
    if rc = 0 then
        match d.Peer, d.Voice with
        | Some peer, Some v -> rc <- startVoice s d peer v
        | _ -> ()
    if rc = 0 then
        kWr8 io 8<bytes> 0x71 // HIDP SET_PROTOCOL (report protocol)
        rc <- aclSend s d h.Control.Remote 1<bytes>
        if rc = 0 then rc <- awaitPeer s d (fun () -> h.Protocol >= 0) (deadlineInMs 5000L<ms>)
        if rc = 0 && h.Protocol <> 0 then rc <- USB_EPROTO
    if rc = 0 then
        h.Running <- true
        inputRelativeSet h.Pointer true |> ignore
        settleRelative s
        prefix d (if h.UsedKey then "reconnected HID" else "bonded HID")
        putS " input="; putd h.Ports.Device; nl ()
    rc

let private startPeer s (d: Controller) (h: Hid) =
    let mutable rc = savedKey s d h
    let io = bufAddrK d.Io
    if rc = 0 then
        kWr64 io 3<bytes> 0x3DBFFFFFFFFFFFFFL
        rc <- checkedCommand s d 0x0C01 8<bytes> 1<bytes>
    if rc = 0 then
        kWr8 io 3<bytes> 1
        rc <- checkedCommand s d 0x0C56 1<bytes> 1<bytes>
    if rc = 0 then
        let bulkTrb = btAlignTrbLen (int maxEvent) (int d.BulkInPacket) * 1<bytes>
        let pipe = makePipe d.BulkIn bulkInOp bulkTrb
        d.BootIn <- Some pipe
        d.Booted <- true
        rc <- if pipeReady pipe then startPipe d pipe else -12
    if rc = 0 then connectPeer s d h else rc

let private endpoints (p: KPtr) (n: int<bytes>) iface =
    let mutable pos = 0<bytes>
    let mutable chosen = false
    let mutable irq = 0
    let mutable packet = 0<bytes>
    let mutable bulkIn = 0
    let mutable bulkInPacket = 64<bytes>
    let mutable bulkOut = 0
    let mutable valid = true
    while pos + 2<bytes> <= n && valid do
        let a = kAdd p pos
        let len = kRd8 a 0<bytes> * 1<bytes>
        let kind = kRd8 a 1<bytes>
        if len < 2<bytes> || len > n - pos then valid <- false
        elif kind = 4 then
            chosen <- len >= 9<bytes> && kRd8 a 2<bytes> = iface && kRd8 a 3<bytes> = 0
        elif chosen && kind = 5 && len >= 7<bytes> then
            let ep = kRd8 a 2<bytes>
            let num = ep &&& 15
            if num > 0 then
                let dir = ep >>> 7
                let xfer = kRd8 a 3<bytes> &&& 3
                let mps = kRd16 a 4<bytes> &&& 0x7FF
                if xfer = 3 && dir = 1 then
                    irq <- num * 2 + 1
                    packet <- (if mps > 0 then mps else 16) * 1<bytes>
                elif xfer = 2 then
                    if dir = 1 then
                        bulkIn <- num * 2 + 1
                        bulkInPacket <- (if mps > 0 then mps else 64) * 1<bytes>
                    else bulkOut <- num * 2
        pos <- pos + len
    if valid && pos = n then struct (irq, packet, bulkIn, bulkInPacket, bulkOut)
    else struct (0, 0<bytes>, 0, 0<bytes>, 0)

let private voiceEndpoints (p: KPtr) n iface =
    let mutable pos = 0<bytes>
    let mutable chosen = false
    let mutable inDci = 0
    let mutable outDci = 0
    while pos < n do // endpoints already validated the descriptor walk
        let a = kAdd p pos
        let kind = kRd8 a 1<bytes>
        let len = kRd8 a 0<bytes> * 1<bytes>
        if kind = 4 then
            chosen <- len >= 9<bytes> && kRd8 a 2<bytes> = iface && kRd8 a 3<bytes> = 2 &&
                      kRd8 a 5<bytes> = 0xE0 && kRd8 a 6<bytes> = 1 && kRd8 a 7<bytes> = 1
        elif chosen && kind = 5 && len >= 7<bytes> && kRd8 a 3<bytes> &&& 3 = 1 &&
             kRd16 a 4<bytes> = 17 then
            let ep = kRd8 a 2<bytes>
            let num = ep &&& 15
            if num > 0 then
                if ep &&& 0x80 <> 0 then inDci <- num * 2 + 1
                else outDci <- num * 2
        pos <- pos + len
    struct (inDci, outDci)

let private stopController s d rc =
    d.Expected <- 0
    match d.Hid with
    | Some h ->
        h.Running <- false
        releaseInput h
        settleRelative s
    | None -> ()
    match d.Voice with
    | Some v -> closeVoice s d v
    | None -> ()
    if d.Error = 0 then d.Error <- rc
    stopPipe s d d.Intr |> ignore
    match d.BootIn with
    | Some p -> stopPipe s d p |> ignore
    | None -> ()
    if rc <> USB_EGONE || d.Error <> USB_EGONE then
        prefix d "init failed"; putS " op="; putx16 d.LastOp; putS " status="; putd rc; nl ()

let private attach s (notice: UsbClassNotice) =
    let b = notice.Buffer
    let n = notice.Length * 1<bytes>
    let iface = notice.Interface
    let port = notice.Root
    let slot = (notice.Unit >>> 8) &&& 127
    let rq = notice.Request * 1<ringh>
    let owner = ringBoundReaderIdentity notice.Request
    let serial = int (int64 owner >>> 32)
    if owner = 0L<procidentity> || slot = 0 || Option.isSome s.Slots.[slot] then release b
    else
        let p = bufAtK b 0 (int n)
        let struct (irq, packet, bulkIn, bulkInPacket, bulkOut) =
            if kIsNull p then struct (0, 0<bytes>, 0, 0<bytes>, 0) else endpoints p n iface
        if irq <> 0 && packet > 0<bytes> && bulkIn <> 0 && bulkOut <> 0 then
            let peer = Array.tryFind (fun (w: BoundPeer) -> w.Ports.RootPort = port && w.Slot = 0) s.Peers
            let hid = Option.map (fun (w: BoundPeer) -> keyboard w.Ports w.Relative) peer
            let voice =
                match peer with
                | Some w ->
                    match w.Ports.Audio with
                    | Some a ->
                        let struct (input, output) = voiceEndpoints p n (iface + 1)
                        if input = 0 || output = 0 then None
                        else Some (voicePort a (iface + 1) input output 17<bytes>)
                    | None -> None
                | None -> None
            release b
            let completion = ringCreateBoundMessages 64 owner (currentProcIdentity ()) * 1<ringh>
            if completion = 0<ringh> then kernelPanic "bt: device completion ring"
            let d =
                { Slot = slot; Request = rq; Completion = completion; Serial = serial; Io = alloc maxCommand; Reply = alloc maxEvent
                  Intr = makePipe irq intrInOp packet; BootIn = None
                  BulkIn = bulkIn; BulkInPacket = bulkInPacket; Hid = hid; Peer = peer; Voice = voice
                  Address = 0L
                  OutDci = bulkOut; UsbId = 0; Error = 0; Cancelled = 0; LastOp = 0; Expected = 0
                  ReplyPipe = intrInOp; Received = 0<bytes>; Status = 0; Credits = 1
                  Booted = false; SecureResult = -1; AsyncStatus = false
                  Handle = 0; PairEvents = 0; AuthStatus = -1; Echo = false }
            s.Slots.[slot] <- Some d
            completionEvent s
            s.Rebuild <- true
            match peer with
            | Some w -> w.Slot <- slot
            | None -> ()
            let mutable rc = -12
            if d.Io <> 0<bufh> && d.Reply <> 0<bufh> && pipeReady d.Intr then
                let n = control s d 0x80 6 0x0100 0 18<bytes>
                if n = 18 then
                    let a = bufAddrK d.Io
                    let vid = kRd16 a 8<bytes>
                    let pid = kRd16 a 10<bytes>
                    d.UsbId <- (vid <<< 16) ||| pid
                    rc <- startPipe d d.Intr
                    if rc = 0 then
                        if vid = 0x8087 && pid = 0x0033 then rc <- initIntel s d bulkIn
                        elif vid = 0x13D3 && pid = 0x3584 then rc <- initMtk s d
                    if rc = 0 then rc <- initHci s d
                    if rc = 0 then
                        match d.Hid with
                        | Some h -> rc <- startPeer s d h
                        | None -> ()
                else rc <- if n < 0 then n else USB_EPROTO
            if rc <> 0 then stopController s d rc
        else
            release b
            putS "[BT] invalid HCI endpoints slot="; putd slot; nl ()

let private serveAudio s (peer: BoundPeer) kind =
    let d = s.Slots.[peer.Slot]
    if kind = ENDPOINT_CLOSED then
        peer.Closed <- true
        match d with
        | Some d ->
            match d.Voice with
            | Some v -> closeVoice s d v
            | None -> ()
        | None -> ()
    elif kind >= 0 then
        let audio = Option.get peer.Ports.Audio
        let struct (received, generation, reserved, raw) = endpointTryRead3 audio.Playback
        let b = bufH raw
        // A numeric buffer ID never authorizes playback. Consume only
        // one fresh grant, and release it even for a retired generation.
        let sender = endpointSenderForRecv audio.Playback
        let granted = received = 1 && b <> 0<bufh> && sender > 0 && bufTakeFrom (bufRaw b) sender = 1
        match d with
        | Some d when received = 1 && sender > 0 && procSerialAlive sender = 1 && reserved = 0 && d.Error = 0 ->
            match d.Voice with
            | Some v when kind = audioOpen && generation = 0 && b = 0<bufh> ->
                let rc = startVoice s d peer v
                if rc <> 0 && d.Handle <> 0 then
                    d.Error <- rc
                    if rc <> USB_EGONE then s.ScanReconnect <- true
            | Some v when v.Active && generation = v.Generation ->
                if kind = audioClose && b = 0<bufh> then closeVoice s d v
                elif kind = audioFrame && granted && v.Handle <> 0 && d.Handle <> 0 &&
                     bufLen (bufRaw b) = int voiceBytes then playVoice s d v b
            | _ -> ()
        | _ -> ()
        if granted then release b

let private run (classPort: RecvEndpoint, bond, firmware, bindings: PeerBinding list) =
    bufCapStrict ()
    let s = { Class = classPort; Firmware = fwClientOpen firmware; Bond = bond
              Done = Never; Rebuild = false; ScanReconnect = false
              Peers = bindings |> List.map (fun p -> { Ports = p; Relative = inputRelative p.Desktop p.Device; Generation = 0; Closed = false; Slot = 0 }) |> List.toArray
              Slots = Array.zeroCreate<Controller option> 128 }
    let mutable selected = -1
    let mutable notices = endpointRecvEvent s.Class
    let audioEvents () =
        let mutable ready = notices
        for i = s.Peers.Length - 1 downto 0 do
            let w = s.Peers.[i]
            match w.Ports.Audio with
            | Some a when not w.Closed ->
                let receive v = selected <- i; v
                ready <- Choose(Wrap(endpointRecvEvent a.Playback, receive), ready)
            | _ -> ()
        Choose(s.Done, ready)
    let mutable ready = audioEvents ()
    while true do
        selected <- -1
        let v = sync ready 0
        if selected >= 0 then
            serveAudio s s.Peers.[selected] v
            if v = ENDPOINT_CLOSED then ready <- audioEvents ()
        elif v = ENDPOINT_CLOSED then
            // The notice sender is also the USB request reader. No trusted
            // detach can follow writer death; retain DMA allocations.
            notices <- Never
            for item in s.Slots do
                match item with
                | Some d ->
                    d.Error <- USB_EGONE
                    match d.Hid with
                    | Some h -> releaseInput h
                    | None -> ()
                | _ -> ()
            s.Rebuild <- true
            s.ScanReconnect <- true
        elif v < ENDPOINT_CLOSED then
            let m = usbClassDecode v
            if m > 0 then dispatch s (m * 1<msgh>)
        elif v > 0 then
            match usbClassNotice s.Class v with
            | Some n when n.Kind = 1 -> attach s n
            | Some n when n.Kind = 2 ->
                let slot = (n.Unit >>> 8) &&& 127
                match s.Slots.[slot] with
                | Some d when int d.Request = n.Request ->
                    // The owner publishes cancellation completions before
                    // DETACH. Account for them even if both rings were ready.
                    d.Error <- USB_EGONE
                    let mutable r = usbClassDecode (ringTryRead (int d.Completion))
                    while r > 0 do
                        dispatch s (r * 1<msgh>)
                        r <- usbClassDecode (ringTryRead (int d.Completion))
                    ringFree (int d.Completion)
                    match d.Hid with
                    | Some h -> releaseInput h
                    | None -> ()
                    match d.Voice with
                    | Some p -> closeVoice s d p; disposeVoice p
                    | None -> ()
                    match d.Peer with
                    | Some w -> w.Slot <- 0
                    | None -> ()
                    release d.Io
                    release d.Reply
                    disposePipe d.Intr
                    match d.BootIn with
                    | Some p -> disposePipe p
                    | None -> ()
                    s.Slots.[slot] <- None
                    s.Rebuild <- true
                    prefix d "detached"; putS " cancelled="; putd d.Cancelled; nl ()
                | _ -> ()
            | _ -> ()
        if selected >= 0 || s.ScanReconnect then
            s.ScanReconnect <- false
            for slot = 1 to s.Slots.Length - 1 do
                match s.Slots.[slot] with
                | Some d ->
                    match d.Voice with
                    | Some p when p.Active && (p.Handle = 0 || d.Handle = 0 || d.Error <> 0) -> closeVoice s d p
                    | _ -> ()
                    if d.Error = 0 then
                        match d.Hid with
                        | Some h when h.Reconnect ->
                            let rc = connectPeer s d h
                            if rc <> 0 then stopController s d rc
                        | _ -> ()
                    elif d.Error <> USB_EGONE &&
                         (d.Intr.Armed || (match d.BootIn with Some p -> p.Armed | None -> false)) then
                        stopController s d d.Error
                | None -> ()
        if s.Rebuild then
            s.Rebuild <- false
            completionEvent s
            ready <- audioEvents ()

let private observeInput input =
    let ev = { Header = 0; Value = 0; Timestamp = 0L<tsc> }
    let mutable alive = true
    while alive do
        let rc = inputRead input ev deadlineNever
        if rc = 1 then
            putS "[BT-INPUT] "; putd (inputDev ev.Header)
            putc 32; putd (inputKind ev.Header); putc 32; putd (inputCode ev.Header)
            putc 32; putd ev.Value; nl ()
        elif rc = ENDPOINT_CLOSED then alive <- false

let private witnessByte device generation offset =
    (13 * device + 61 * generation + 11 * offset) &&& 255

let private witnessVoice (device, play: SendEndpoint, capture: RecvEndpoint) =
    bufCapStrict ()
    let mutable live = true
    let mutable opened = 0
    let incoming = endpointRecvEvent capture
    let mutebuf = alloc voiceBytes
    if mutebuf = 0<bufh> then kernelPanic "bt witness: denial buffer"
    while live do
        let op = sync incoming 0
        if op = ENDPOINT_CLOSED then live <- false
        elif op > 0 then
            let struct (received, generation, reserved, raw) = endpointTryRead3 capture
            if received <> 1 || reserved <> 0 then kernelPanic "bt witness: invalid audio message"
            let b = bufH raw
            if op = audioOpen && generation > opened && b = 0<bufh> then
                opened <- generation
                let data = alloc voiceBytes
                if data = 0<bufh> then kernelPanic "bt witness: playback memory"
                for i = 0 to int voiceBytes - 1 do
                    kWr8 (bufAddrK data) (i * 1<bytes>) (witnessByte device generation i)
                bufSetLen (bufRaw data) (int voiceBytes)
                if generation = 2 then
                    // Missing grant and real grant for a stale generation:
                    // neither may be played; the subsequent valid frame must work.
                    if endpointTrySend4 play audioFrame generation 0 (bufRaw mutebuf) <> 1 ||
                       not (audioSend play audioFrame (generation - 1) data) then kernelPanic "bt witness: denial enqueue"
                if not (audioSend play audioFrame generation data) then kernelPanic "bt witness: playback enqueue"
                release data
            elif op = audioClose && generation = opened && b = 0<bufh> then
                if generation = 2 && not (audioSend play audioOpen 0 0<bufh>) then kernelPanic "bt witness: reopen"
            elif op = audioFrame && generation = opened && b <> 0<bufh> then
                let sender = endpointSenderForRecv capture
                if sender <= 0 || bufTakeFrom (bufRaw b) sender <> 1 then kernelPanic "bt witness: capture grant"
                let mutable equal = bufLen (bufRaw b) = int voiceBytes
                let mutable i = 0
                while equal && i < int voiceBytes do
                    equal <- kRd8 (bufAddrK b) (i * 1<bytes>) = witnessByte device generation i
                    i <- i + 1
                release b
                if not equal then kernelPanic "bt witness: audio payload"
                putS "[BT-AUDIO] "; putd device; putc 32; putd generation; nl ()
                if generation = 2 && not (audioSend play audioClose generation 0<bufh>) then kernelPanic "bt witness: cancel"
            else kernelPanic "bt witness: unexpected audio message"
    release mutebuf

let private testBinding port device desktop withAudio =
    let struct (tx, rx) = inputOpen ()
    let inputPid = spawnWithEndpointWiring "bt-input-witness" 0 (heapSize 0L<bytes>) 0L<bytes>
                       (fun id -> Some (inputMoveRecv rx id)) observeInput
    if procIdentityPid inputPid = 0<pid> then kernelPanic "bt: input witness"
    let audio =
        if not withAudio then None
        else
            let struct (pc, pt, pr) = endpointCreate 16
            let struct (cc, ct, cr) = endpointCreate 16
            if pc = 0L<endpointctl> || cc = 0L<endpointctl> then kernelPanic "bt: audio channels"
            let audioPid = spawnWithEndpointWiring "bt-audio-witness" 0 (heapSize 0L<bytes>) 0L<bytes>
                               (fun id ->
                                   let play = endpointMoveSend pt id false
                                   let capture = endpointMoveRecv cr id false
                                   if play = 0L<sendendpoint> || capture = 0L<recvendpoint> then None
                                   else Some (device, play, capture)) witnessVoice
            if procIdentityPid audioPid = 0<pid> then kernelPanic "bt: audio witness"
            Some { Playback = pr; Capture = ct }
    { RootPort = port; Device = device; Desktop = desktop; Witness = tx; Audio = audio }

let testBindings port1 port2 desktop1 desktop2 withAudio =
    [testBinding port1 7 desktop1 withAudio; testBinding port2 8 desktop2 withAudio]

let private bootBond () =
    let storage = ringCreate 4 * 1<ringh>
    let struct (dctl, request, commands) = endpointCreate 8
    let struct (rctl, answers, reply) = endpointCreate 8
    if storage = 0<ringh> || dctl = 0L<endpointctl> || rctl = 0L<endpointctl> then kernelPanic "bt: bond service ports"
    let owner = spawnWithEndpointWiring "bt-bond-storage" 0 (heapSize 0L<bytes>) 0L<bytes>
                    (fun identity ->
                        let rx = endpointMoveRecv commands identity false
                        let tx = endpointMoveSend answers identity false
                        if rx = 0L<recvendpoint> || tx = 0L<sendendpoint> then None
                        else
                            ringSetReaderSerial (int storage) (ipcSerialOfPid (int (procIdentityPid identity)))
                            Some (storage, rx, tx)) bondService
    if procIdentityPid owner = 0<pid> then kernelPanic "bt: bond service"
    struct (storage, Some { Request = request; Reply = reply })

// Wire the class notices port into the USB owner before enumeration.
let boot (notices: RecvEndpoint) (firmware: FwPort) (bindings: PeerBinding list) =
    let struct (store, bond) = if List.isEmpty bindings then struct (0<ringh>, None) else bootBond ()
    let id = spawnWithEndpointWiring "usb-bluetooth" 0 (heapSize 1048576L<bytes>) 0L<bytes>
                 (fun identity ->
                    let noticeRx = endpointMoveRecv notices identity false
                    if noticeRx = 0L<recvendpoint> then kernelPanic "bt: notices wiring"
                    let client =
                        match bond with
                        | None -> None
                        | Some p ->
                            let q = endpointMoveSend p.Request identity false
                            let r = endpointMoveRecv p.Reply identity false
                            if q = 0L<sendendpoint> || r = 0L<recvendpoint> then kernelPanic "bt: bond client wiring"
                            Some { Request = q; Reply = r }
                    let ports =
                        bindings |> List.map (fun w ->
                            let audio =
                                match w.Audio with
                                | Some a ->
                                    let rx = endpointMoveRecv a.Playback identity false
                                    let tx = endpointMoveSend a.Capture identity false
                                    if rx = 0L<recvendpoint> || tx = 0L<sendendpoint> then kernelPanic "bt: audio wiring"
                                    Some { Playback = rx; Capture = tx }
                                | None -> None
                            { w with Desktop = inputMoveSend w.Desktop identity
                                     Witness = inputMoveSend w.Witness identity; Audio = audio })
                    match fwMovePort firmware identity false with
                    | Some fw -> Some (noticeRx, client, fw, ports)
                    | None -> None) run
    if procIdentityPid id = 0<pid> then kernelPanic "bt: class process"
    store

// Give the bond block a dedicated VFS pair before handing the bootstrap
// pair to Recorder. The Bluetooth driver never receives the VFS rings.
let private shareStorage (from: int, recorder: int, bt: RingH) =
    let req = sync (Recv from) 0
    let resp = sync (Recv from) 0
    let mutable btReq = 0
    let mutable btResp = 0
    if req > 0 && resp > 0 then
        ringSetReader resp
        let m = msgAlloc 4
        if m > 0 then
            msgWriteI32 m 0 14 // VFS_CONNECT
            let r = vfsCall req resp m
            if r > 0 then
                if msgReadI32 r 0 = 1 then
                    btReq <- int (msgReadI64 r 8)
                    btResp <- int (msgReadI64 r 16)
                msgRelease r
    storageVfsOut (int bt) btReq btResp
    storageVfsOut recorder req resp

let storageHandoff recorder bt =
    if bt = 0<ringh> then recorder
    else
        let from = ringCreate 4
        if from = 0 then kernelPanic "bt: storage handoff ring"
        let p = Rt.spawnWith "bt-storage-handoff" 0 (heapSize 0L<bytes>) 0L<bytes> (from, recorder, bt) shareStorage
        if p = 0<pid> then kernelPanic "bt: storage handoff"
        ringSetReaderSerial from (ipcSerialOfPid (int p))
        from
