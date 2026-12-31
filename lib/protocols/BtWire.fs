module BtWire

// ============================================================================
// Shared Bluetooth Wire Constants, Capability Classes & SPSC PCM Ring Layout
// ============================================================================
// Zero kernel prelude dependencies so both kernel processes and separately
// compiled actors can share these definitions via Rbt.Contracts.fsproj.

// Magic tags for shared control pages (mirroring CameraPipe "CAM1" / MicPipe "MIC1").
let btAclPipeMagic = 0x42544131 // "BTA1"
let btIsoPipeMagic = 0x42544931 // "BTI1"
let btScoPipeMagic = 0x42545331 // "BTS1"
let audioOutPipeMagic = 0x414F5531 // "AOU1"

// Pipe header byte offsets (4096-byte shared control page).
let pipeOffMagic = 0
let pipeOffDepth = 4
let pipeOffMaxPayload = 8
let pipeOffRevoked = 12
let pipeOffWriteIdx = 16
let pipeOffReadIdx = 24
let pipeOffGeneration = 32
let pipeOffDropped = 40
let pipeOffBoundHandle = 48
let pipeOffFlags = 52
let pipeOffSlots = 64
let pipeSlotStride = 32

let pipeFlagEncryptedOnly = 1
let pipeFlagHeadroom4B = 2

// AudioOutPipe ("AOU1") contiguous SPSC PCM ring layout:
// Page 0: control header; Pages 1..4: 16 KiB PCM ring (4 x 4096 B periods @ 48kHz S16_LE stereo).
let audioOutOffMagic = 0
let audioOutOffRingBytes = 4
let audioOutOffPeriodBytes = 8
let audioOutOffRevoked = 12
let audioOutOffWritePos = 16
let audioOutOffReadPos = 24
let audioOutOffGeneration = 32
let audioOutOffUnderruns = 40
let audioOutOffSampleRate = 48
let audioOutOffChannels = 52
let audioOutOffFormat = 56
let audioOutDefaultRingBytes = 16384
let audioOutDefaultPeriodBytes = 4096

// Capability class bitmask approved by Powerbox pairing UI.
let btCapNone = 0
let btCapHidInput = 1          // Input/1 ONLY (bt-hogp)
let btCapAudioOut = 2          // AudioOut/1 ONLY (bt-le-audio / opt-in bt-a2dp)
let btCapMicIn = 4             // Powerbox-gated Mic/1 (bt-le-audio / opt-in bt-hfp)
let btCapOptInClassicA2dp = 8  // Explicit user opt-in for sandboxed Classic A2DP (AirPods)

// Minimum mandatory encryption key size (16 bytes = 128-bit) to block KNOB/downgrade attacks.
let btMinEncryptionKeyBytes = 16

// Standard L2CAP Fixed Channel IDs & HCI opcodes.
let l2capCidAtt = 0x0004
let l2capCidLeSig = 0x0005
let l2capCidSmp = 0x0006
let psmAvdtp = 0x0019
let psmRfcomm = 0x0003

let hciOpReset = 0x0C03
let hciOpReadBdAddr = 0x1009
let hciOpReadLocalVer = 0x1001
let hciOpReadEncKeySize = 0x1408
let hciOpLeSetScanEnable = 0x200C
let hciOpLeCreateConn = 0x200D
let hciOpRtkReadRomVer = 0xFC6D
let hciOpRtkDownload = 0xFC20
let hciOpIntelReadVer = 0xFC05
let hciOpIntelReset = 0xFC01
let hciOpMtkWmt = 0xFC6F

// Profile worker heap/stack budgets (tiny private Cheney copying heaps).
let btHciUsbHeapBytes = 131072L
let btHciUsbStackBytes = 24576L
let btLinkHeapBytes = 196608L
let btLinkStackBytes = 32768L
let btBondVaultHeapBytes = 65536L
let btBondVaultStackBytes = 16384L
let btHogpHeapBytes = 65536L
let btHogpStackBytes = 16384L
let btA2dpHeapBytes = 262144L
let btA2dpStackBytes = 24576L
let btLeAudioHeapBytes = 131072L
let btLeAudioStackBytes = 24576L
