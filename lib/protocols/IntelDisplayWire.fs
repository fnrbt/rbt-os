module IntelDisplayWire

// One GPU owner, eight connector slots. Bits 63:59 are the operation, 58:56
// the slot. Replies echo both, so a runtime fault (raw zero) cannot succeed.
let message op slot (payload: int64) = (int64 op <<< 59) ||| (int64 slot <<< 56) ||| payload
let operation (word: int64) = int (word >>> 59) &&& 31
let connector (word: int64) = int (word >>> 56) &&& 7
let body (word: int64) = word &&& 0x00ffffffffffffffL
let field (word: int64) shift mask = int (word >>> shift) &&& mask

let horizontal = 1
let vertical = 2
let totals = 3
let addMode = 4
let selectMode = 5
let sst = 6
let edp = 7
let edpFallback = 8
let train = 9
let sample = 10
let status = 11
let comboDp = 12
let comboHdmi = 13

// Decoded DTD / DisplayID / VIC, never an EDID byte stream. The final word
// commits one descriptor against the host's current enumeration count.
let axis active start finish = int64 active ||| (int64 start <<< 18) ||| (int64 finish <<< 36)
let dimensions ht vt = int64 ht ||| (int64 vt <<< 18)
let timing clock flags count = int64 clock ||| (int64 flags <<< 32) ||| (int64 count <<< 35)
let maxModes = 24
let modeRequest limit lanes kind count eligible =
    int64 limit ||| (int64 lanes <<< 21) ||| (int64 kind <<< 24) |||
    (int64 count <<< 27) ||| (int64 eligible <<< 32)

// SST LINK_BW_SET codes are in units of 27 MHz. For eDP the rate may
// instead come from a panel-specific table; pass that full kHz limit.
let linkRequest clock limit lanes previousCode previousLanes =
    int64 clock ||| (int64 limit <<< 20) ||| (int64 lanes <<< 41) |||
    (int64 previousCode <<< 44) ||| (int64 previousLanes <<< 50)
let link rate lanes = rate ||| (lanes <<< 21)
let rateOf link = link &&& 0x1fffff
let lanesOf link = (link >>> 21) &&& 7

let training rate lanes revision tps3 tps4 =
    int64 (link rate lanes) ||| (int64 revision <<< 24) ||| (int64 tps3 <<< 32) ||| (int64 tps4 <<< 33)
// A single AUX observation: status, interlane align and both adjust bytes.
let observation s01 s23 align a01 a23 =
    int64 s01 ||| (int64 s23 <<< 8) ||| (int64 align <<< 16) ||| (int64 a01 <<< 24) ||| (int64 a23 <<< 32)
let adjust = 1
let equalize = 2
let trained = 3
let actionOf step = step &&& 3
let swingOf step = (step >>> 2) &&& 3
let emphasisOf step = (step >>> 4) &&& 3
let patternOf step = (step >>> 8) &&& 255
let sourceOf step = (step >>> 16) &&& 7
let pllRequest refKHz clock = int64 refKHz ||| (int64 clock <<< 16)
