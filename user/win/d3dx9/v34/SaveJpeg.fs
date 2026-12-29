/// A baseline JFIF encoder for D3DXSaveSurfaceToFileA of d3dx9_34.dll, without a heap or state: 4:4:4, with
/// the example quantization tables of ITU-T T.81 Annex K at quality 90, and Huffman codes of its own.
///
/// `s` is the address of the caller's scratch memory, ScratchFields int64. It starts like struct Text, so
/// that `emit` appends a byte to the file: nothing is written past the capacity, but the length still counts.
module SaveJpeg

open System.Runtime.InteropServices
open D3dx934
open Disassembly
open Surfaces
open Save

// --- scratch, all int64 ---------------------------------------------------------------------------

/// Bits that do not fill a byte yet, and their number
[<Literal>]
let PendingBits = 3L
[<Literal>]
let PendingCount = 4L
/// The previous DC level of each component
[<Literal>]
let Predictors = 5L
/// The 8x8 texels of a block as A8R8G8B8, for all components
[<Literal>]
let Colors = 8L
/// 8x8 samples of a component, and then their coefficients
[<Literal>]
let Samples = 72L
/// The position in a block of each coefficient in zigzag order
[<Literal>]
let ZigZag = 136L
/// 2^20 / quantization step, in zigzag order, for luma and then for chroma
[<Literal>]
let Reciprocals = 200L
/// code | length << 16 by symbol, for DC and then for AC
[<Literal>]
let Codes = 328L
[<Literal>]
let ScratchFields = 600L

/// Offsets of the tables at Codes, which are also their class << 4 in the file. DC symbols are below 12.
[<Literal>]
let DcTable = 0L
[<Literal>]
let AcTable = 16L

// --- output ---------------------------------------------------------------------------------------

/// Emit the lowest `count` bytes of `value`, at most 7, from the highest one down.
let emitBytes (s: int64) (value: int64) (count: int64) : unit =
    let mutable i = count - 1L
    while i >= 0L do
        emit s ((value >>> int (i * 8L)) &&& 255L)
        i <- i - 1L

/// Append `count` bits of entropy-coded data. A zero follows each byte 0xFF.
let putBits (s: int64) (value: int64) (count: int64) : unit =
    let pending = (field s PendingBits <<< int count) ||| value
    let mutable left = field s PendingCount + count
    while left >= 8L do
        left <- left - 8L
        let next = (pending >>> int left) &&& 255L
        emit s next
        if next = 255L then emit s 0L
    setField s PendingBits (pending &&& ((1L <<< int left) - 1L))
    setField s PendingCount left

// --- Huffman codes ----------------------------------------------------------------------------------

/// The length of the code of a symbol, or 0 if it has none. DC symbols are sizes; AC symbols are
/// run << 4 | size, 0 for the end of a block and 0xF0 for 16 zeros. The lengths approximate typical
/// frequencies. The sum of 2^-length is 0.88 for DC and 0.96 for AC, so that codes exist and none is all ones.
let codeLength (table: int64) (symbol: int64) : int64 =
    let run = symbol >>> 4
    let size = symbol &&& 15L
    if table = DcTable then (if symbol <= 11L then larger 3L (symbol - 2L) else 0L)
    elif symbol = 0L then 3L
    elif symbol = 0xF0L then 10L
    elif size = 0L || size > 10L then 0L
    elif run = 0L then size + 1L
    else smaller 16L (2L * size + 1L + ((run + 1L) >>> 1))

/// Assign the canonical codes of a table and emit its DHT segment, which has `symbols` symbols.
let emitCodes (s: int64) (table: int64) (symbols: int64) : unit =
    emitBytes s 0xFFC4L 2L
    emitBytes s (19L + symbols) 2L
    emit s table // Class 0 or 1, identifier 0
    let mutable length = 1L
    while length <= 16L do
        let mutable count = 0L
        let mutable symbol = 0L
        while symbol < 256L do
            if codeLength table symbol = length then count <- count + 1L
            symbol <- symbol + 1L
        emit s count
        length <- length + 1L
    let mutable code = 0L
    length <- 1L
    while length <= 16L do
        let mutable symbol = 0L
        while symbol < 256L do
            if codeLength table symbol = length then
                emit s symbol
                setField s (Codes + table + symbol) (code ||| (length <<< 16))
                code <- code + 1L
            symbol <- symbol + 1L
        code <- code <<< 1
        length <- length + 1L

let putSymbol (s: int64) (table: int64) (symbol: int64) : unit =
    let entry = field s (Codes + table + symbol)
    putBits s (entry &&& 0xFFFFL) (entry >>> 16)

/// Append a DC difference, or an AC level after `run` zeros.
let putLevel (s: int64) (table: int64) (run: int64) (level: int64) : unit =
    let magnitude = if level < 0L then 0L - level else level
    // fullChain counts the bits of a positive number.
    let size = if magnitude = 0L then 0L else fullChain magnitude
    putSymbol s table ((run <<< 4) ||| size)
    putBits s (if level < 0L then level + (1L <<< int size) - 1L else level) size

// --- quantization -----------------------------------------------------------------------------------

/// A row of quantization steps, the first in the lowest byte: (20 * step + 50) / 100 of Annex K
let stepRow (chroma: bool) (row: int64) : int64 =
    if chroma then
        if row = 0L then 0x1414141409050403L
        elif row = 1L then 0x141414140D050404L
        elif row = 2L then 0x14141414140B0505L
        elif row = 3L then 0x1414141414140D09L
        else 0x1414141414141414L
    elif row = 0L then 0x0C0A080503020203L
    elif row = 1L then 0x0B0C0C0504030202L
    elif row = 2L then 0x0B0E0B0805030303L
    elif row = 3L then 0x0C10110A06040303L
    elif row = 4L then 0x0F15160E0B070404L
    elif row = 5L then 0x121715100D0B0705L
    elif row = 6L then 0x1418181511100D0AL
    else 0x141514161413120EL

let fillZigZag (s: int64) : unit =
    let mutable row = 0L
    let mutable column = 0L
    let mutable k = 0L
    while k < 64L do
        setField s (ZigZag + k) (row * 8L + column)
        if ((row + column) &&& 1L) = 0L then
            // Up and to the right
            if column = 7L then row <- row + 1L
            else
                column <- column + 1L
                if row > 0L then row <- row - 1L
        else
            // Down and to the left
            if row = 7L then column <- column + 1L
            else
                row <- row + 1L
                if column > 0L then column <- column - 1L
        k <- k + 1L

/// Emit the DQT segment of table 0, luma, or 1, chroma, and keep the reciprocals.
let emitSteps (s: int64) (table: int64) : unit =
    emitBytes s 0xFFDB0043L 4L
    emit s table
    let mutable k = 0L
    while k < 64L do
        let position = field s (ZigZag + k)
        let step = (stepRow (table = 1L) (position >>> 3) >>> int ((position &&& 7L) * 8L)) &&& 255L
        emit s step
        setField s (Reciprocals + table * 64L + k) (floorDivide (0x100000L + (step >>> 1)) step)
        k <- k + 1L

/// Divide a coefficient, scaled by 2^46, by a step and round it to nearest.
let quantize (coefficient: int64) (reciprocal: int64) : int64 =
    let magnitude = if coefficient < 0L then 0L - coefficient else coefficient
    // 16 fractional bits remain, and the reciprocal has 20.
    let level = ((magnitude >>> 30) * reciprocal + (1L <<< 35)) >>> 36
    if coefficient < 0L then 0L - level else level

// --- blocks -----------------------------------------------------------------------------------------

/// Y - 128, Cb - 128 or Cr - 128 of a color, scaled by 2^16
let sampleOf (component: int64) (color: int64) : int64 =
    let r = (color >>> 16) &&& 255L
    let g = (color >>> 8) &&& 255L
    let b = color &&& 255L
    if component = 0L then 19595L * r + 38470L * g + 7471L * b - 0x800000L
    elif component = 1L then 32768L * b - 11059L * r - 21709L * g
    else 32768L * r - 27439L * g - 5329L * b

/// Load the colors of a block of a struct Image. The last column and row repeat outside of the image.
let loadColors (s: int64) (image: int64) (left: int64) (top: int64) : unit =
    let right = field image SourceWidth - 1L
    let bottom = field image SourceHeight - 1L
    let mutable y = 0L
    while y < 8L do
        let mutable x = 0L
        while x < 8L do
            setField s (Colors + y * 8L + x) (texelColor image (smaller (left + x) right) (smaller (top + y) bottom))
            x <- x + 1L
        y <- y + 1L

let loadSamples (s: int64) (component: int64) : unit =
    let mutable i = 0L
    while i < 64L do
        setField s (Samples + i) (sampleOf component (field s (Colors + i)))
        i <- i + 1L

/// Transform 8 values, `stride` fields apart. The factors are cos(k * pi / 16) * 2^14, and the usual 1/2 is
/// left out, so that this scales by 2^15. Two passes keep every bit: samples are below 2^24, results below 2^58.
let transform (s: int64) (first: int64) (stride: int64) : unit =
    let x0 = field s first
    let x1 = field s (first + stride)
    let x2 = field s (first + 2L * stride)
    let x3 = field s (first + 3L * stride)
    let x4 = field s (first + 4L * stride)
    let x5 = field s (first + 5L * stride)
    let x6 = field s (first + 6L * stride)
    let x7 = field s (first + 7L * stride)
    // Even coefficients depend on the sums of mirrored values, odd ones on the differences.
    let outer = x0 + x7 + x3 + x4
    let inner = x1 + x6 + x2 + x5
    let p = x0 + x7 - x3 - x4
    let q = x1 + x6 - x2 - x5
    let a = x0 - x7
    let b = x1 - x6
    let c = x2 - x5
    let d = x3 - x4
    setField s first ((outer + inner) * 11585L)
    setField s (first + stride) (a * 16069L + b * 13623L + c * 9102L + d * 3196L)
    setField s (first + 2L * stride) (p * 15137L + q * 6270L)
    setField s (first + 3L * stride) (a * 13623L - b * 3196L - c * 16069L - d * 9102L)
    setField s (first + 4L * stride) ((outer - inner) * 11585L)
    setField s (first + 5L * stride) (a * 9102L - b * 16069L + c * 3196L + d * 13623L)
    setField s (first + 6L * stride) (p * 6270L - q * 15137L)
    setField s (first + 7L * stride) (a * 3196L - b * 9102L + c * 13623L - d * 16069L)

/// The level of the coefficient at `k` in zigzag order
let levelAt (s: int64) (component: int64) (k: int64) : int64 =
    let reciprocals = if component = 0L then Reciprocals else Reciprocals + 64L
    quantize (field s (Samples + field s (ZigZag + k))) (field s (reciprocals + k))

/// Encode a component of the block at Colors.
let encodeBlock (s: int64) (component: int64) : unit =
    loadSamples s component
    let mutable i = 0L
    while i < 8L do
        transform s (Samples + i * 8L) 1L
        i <- i + 1L
    i <- 0L
    while i < 8L do
        transform s (Samples + i) 8L
        i <- i + 1L
    let dc = levelAt s component 0L
    putLevel s DcTable 0L (dc - field s (Predictors + component))
    setField s (Predictors + component) dc
    let mutable run = 0L
    let mutable k = 1L
    while k < 64L do
        let level = levelAt s component k
        if level = 0L then run <- run + 1L
        else
            while run >= 16L do
                putSymbol s AcTable 0xF0L
                run <- run - 16L
            putLevel s AcTable run level
            run <- 0L
        k <- k + 1L
    if run > 0L then putSymbol s AcTable 0L

// --- file ---------------------------------------------------------------------------------------------

let emitHeaders (s: int64) (width: int64) (height: int64) : unit =
    emitBytes s 0xFFD8FFE00010L 6L // SOI, APP0
    emitBytes s 0x4A46494600L 5L   // JFIF
    emitBytes s 0x01010000010001L 7L // Version 1.1, square pixels
    emitBytes s 0L 2L              // No thumbnail
    emitSteps s 0L
    emitSteps s 1L
    emitBytes s 0xFFC0001108L 5L   // SOF0, 8 bits per sample
    emitBytes s height 2L
    emitBytes s width 2L
    emit s 3L
    // Identifier, sampling factors, quantization table
    emitBytes s 0x011100L 3L
    emitBytes s 0x021101L 3L
    emitBytes s 0x031101L 3L
    emitCodes s DcTable 12L
    emitCodes s AcTable 162L
    emitBytes s 0xFFDA000C03L 5L   // SOS
    emitBytes s 0x010002000300L 6L // All components use the same codes.
    emitBytes s 0x003F00L 3L       // Every coefficient, in one scan

/// Encode the rectangle of a struct Image, ignoring alpha. Its format is one that saveConverts accepts, and its
/// sides are 1 to 65535. `scratch` is 8-byte aligned, has ScratchFields * 8 = 4800 bytes, and needs no
/// initialization. Returns the size of the file, or 0 if it exceeds `capacity`; `output` is then partly written.
/// A capacity of 416 + 1248 * ((width + 7) / 8) * ((height + 7) / 8) always suffices.
[<UnmanagedCallersOnly(EntryPoint = "DxSaveJpeg")>]
let saveJpeg (image: int64) (output: int64) (capacity: int64) (scratch: int64) : int64 =
    let s = scratch
    let width = field image SourceWidth
    let height = field image SourceHeight
    setField s TextOut output
    setField s TextCapacity capacity
    setField s TextLength 0L
    setField s PendingBits 0L
    setField s PendingCount 0L
    setField s Predictors 0L
    setField s (Predictors + 1L) 0L
    setField s (Predictors + 2L) 0L
    fillZigZag s
    emitHeaders s width height
    let mutable top = 0L
    // Stop early once the file does not fit.
    while top < height && field s TextLength <= capacity do
        let mutable left = 0L
        while left < width && field s TextLength <= capacity do
            loadColors s image left top
            encodeBlock s 0L
            encodeBlock s 1L
            encodeBlock s 2L
            left <- left + 8L
        top <- top + 8L
    putBits s 0x7FL 7L // Fill the last byte with ones. What remains is dropped.
    emitBytes s 0xFFD9L 2L // EOI
    if field s TextLength <= capacity then field s TextLength else 0L
