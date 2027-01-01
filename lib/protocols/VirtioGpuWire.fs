module VirtioGpuWire

// A transaction holds the control-page lease from the first argument through
// the last reply. No shared heap, device addresses, descriptors or grants.
let message (key: int) (value: int) = (int64 key <<< 32) ||| (int64 value &&& 0xffffffffL)
let key (word: int64) = int (word >>> 32)
let value (word: int64) = int word
let reply value = message 1 value // raw zero is a runtime fault
let arg = 1 // six consecutive argument slots
let read = 7
let features = 8
let descriptor = 9
let complete = 10
let validMode = 11
let configure = 12
let resize = 13
let present = 14
let discover = 15
let capabilities = 16
let resume = 17
let checkDisplay = 18
let version = 19
let displayInfo = 20
let createSurface = 21
let attach = 22
let scanout = 23
let release = 24
let transfer = 25
let flush = 26
let capsetInfo = 27
let capset = 28
let createContext = 29
let destroyContext = 30
let createResource = 31
let bind = 32
let unbind = 33
let upload = 34
let readback = 35
let submit = 36
let createBlob = 37
let mapBlob = 38
let unmapBlob = 39
let venusVersion = 40
let flushRegion = 41
let scanResource = 42
let render = 43
let detachBacking = 44 // encoded for the host only; no driver action may request it
let command op = DriverDevice.action 8 op
let resourceCommand op index = command ((index <<< 8) ||| op)
let allocate mode = DriverDevice.action 9 mode
let publish mode = DriverDevice.action 10 mode
let capability index = DriverDevice.action 11 index
let getCapset id version = DriverDevice.action 12 ((version <<< 8) ||| id)
let clearReply = 0xd0000000
let readReply = 0xe0000000
let createMode mode = DriverDevice.action 15 mode
let blobId = 0x7ffffffe
let deviceConfig = 0
let ok = 0x1100
let displayReply = 0x1101
let mode w h = w ||| (h <<< 14)
let modeWidth value = value &&& 16383
let modeHeight value = value >>> 14

// The response describes a fixed-size command prefix. Only the host may
// append an approved render stream or fill the unique backing-address slot.
let header opcode bytes flags context = opcode ||| (bytes <<< 12) ||| (flags <<< 20) ||| (context <<< 24)
let opcode h = h &&& 0xfff
let size h = (h >>> 12) &&& 255
let flags h = (h >>> 20) &&& 15
let context h = h >>> 24

// Every device context the host may create. Venus exists only during the boot
// probe and never carries a render stream or a transfer.
let legacyContext = 1 // one submission, then destroyed
let venusContext = 2
let desktopContext = 3 // trusted compositor
let firstContext = 4 // retained, one per granted render client
let contextSlots = 64
let renderContext id =
    id = legacyContext || id = desktopContext || (id >= firstContext && id < firstContext + contextSlots)

// Header authority is specific to the requested operation. A provider may
// not substitute a context, elide a fence, or turn a transfer into a release.
// id is the context the host chose, for the operations that name one.
let permits op h id =
    if op = displayInfo then h = header 0x100 24 0 0
    elif op = createSurface then h = header 0x101 40 0 0
    elif op = attach then h = header 0x106 48 0 0
    elif op = detachBacking then h = header 0x107 32 0 0
    elif op = scanout then h = header 0x103 48 0 0
    elif op = release then h = header 0x102 32 0 0
    elif op = transfer then h = header 0x105 56 1 0
    elif op = flush then h = header 0x104 48 0 0
    elif op = capsetInfo then h = header 0x108 32 0 0
    elif op = capset then h = header 0x109 32 0 0
    elif op = createContext then h = header 0x200 96 0 id
    elif op = destroyContext then h = header 0x201 24 0 id
    elif op = createResource then h = header 0x204 72 0 0
    elif op = bind then h = header 0x202 32 0 id
    elif op = unbind then h = header 0x203 32 0 id
    elif op = upload then renderContext id && h = header 0x205 72 0 id
    elif op = readback then renderContext id && h = header 0x206 72 1 id
    elif op = submit then renderContext id && h = header 0x207 32 0 id
    elif op = createBlob then h = header 0x10c 56 0 2
    elif op = mapBlob then h = header 0x208 40 0 0
    elif op = unmapBlob then h = header 0x209 32 0 0
    elif op = venusVersion then h = header 0x207 84 3 2
    else false

// A host-visible blob may only be mapped within the advertised BAR.
let vgpuShmWindowValid (barSize: int64) (offset: int64) (length: int64) =
    offset >= 0L && offset &&& 4095L = 0L && length >= 4096L &&
    length <= barSize && offset <= barSize - length
