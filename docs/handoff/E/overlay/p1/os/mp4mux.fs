[<AutoOpen>]
module Mp4Mux

// ============================================================================
// MP4 (ISO BMFF) muxer for one H.264 video track (track E's recorder).
// Pure byte building on caller memory (bufs); no GC allocation.
// Layout written by the recorder:
//   ftyp | mdat (samples, AVCC: 4-byte NAL lengths, SPS/PPS taken out) | moov
// The mdat size is patched at the end (a VFS write at its offset).  One
// chunk holds all samples, so stco has one entry; stts carries the real
// (variable) frame durations from the capture timestamps; stss lists IDRs;
// avcC holds the first SPS/PPS seen.
// State region st (MP4_STATE + 16 bytes per sample), raw kernel memory (KPtr).
// int32-clean (os/addr.fs): addresses are KPtr, timestamps int64.
// ============================================================================

let MP4_W = 0
let MP4_H = 8
let MP4_N = 16          // samples
let MP4_CAP = 24        // sample table capacity
let MP4_DATA = 32       // mdat payload bytes so far
let MP4_SPSLEN = 40
let MP4_PPSLEN = 48
let MP4_FPS = 56
let MP4_POS = 64        // box builder: write position
let MP4_BUF = 72        // box builder: base address
let MP4_SPS = 256       // up to 256 bytes
let MP4_PPS = 512       // up to 256 bytes
let MP4_STATE = 1024    // sample table: pts (8) | size (4) | sync (4)
let MP4_TIMESCALE = 90000

let mpG (st: KPtr) (o: int) : int = int (kRd64 st o)
let mpS (st: KPtr) (o: int) (v: int) = kWr64 st o (int64 v)
let mpBuf (st: KPtr) : KPtr = kRdPtr st MP4_BUF

let mp4StateBytes (maxSamples: int) = MP4_STATE + maxSamples * 16

let mp4Init (st: KPtr) (w: int) (h: int) (fps: int) (maxSamples: int) =
    mpS st MP4_W w
    mpS st MP4_H h
    mpS st MP4_N 0
    mpS st MP4_CAP maxSamples
    mpS st MP4_DATA 0
    mpS st MP4_SPSLEN 0
    mpS st MP4_PPSLEN 0
    mpS st MP4_FPS (if fps > 0 then fps else 30)

// --- Annex-B -> AVCC --------------------------------------------------------
// start of the next start code (00 00 01) at or after i, or n
let mp4NextSc (a: KPtr) (n: int) (i0: int) =
    let mutable i = i0
    let mutable r = n
    while i + 2 < n && r = n do
        if kRd8 a i = 0 && kRd8 a (i + 1) = 0 && kRd8 a (i + 2) = 1 then r <- i
        else i <- i + 1
    r

let mp4KeepPs (st: KPtr) (off: int) (lenOff: int) (nal: KPtr) (len: int) =
    if mpG st lenOff = 0 && len > 0 && len <= 256 then
        kCopy (kAdd st off) nal len
        mpS st lenOff len

// Convert one access unit; returns AVCC bytes written at dst (SPS/PPS are
// kept in the state for avcC and left out of the sample).
let mp4FromAnnexB (st: KPtr) (src: KPtr) (n: int) (dst: KPtr) =
    let mutable o = 0
    let mutable i = mp4NextSc src n 0
    while i < n do
        let s = i + 3
        let nx = mp4NextSc src n s
        // trailing zero bytes belong to the next start code (00 00 00 01)
        let mutable e = nx
        while e > s && nx < n && kRd8 src (e - 1) = 0 do
            e <- e - 1
        let len = e - s
        if len > 0 then
            let typ = kRd8 src s &&& 31
            if typ = 7 then mp4KeepPs st MP4_SPS MP4_SPSLEN (kAdd src s) len
            elif typ = 8 then mp4KeepPs st MP4_PPS MP4_PPSLEN (kAdd src s) len
            else
                kWr8 dst o ((len >>> 24) &&& 255)
                kWr8 dst (o + 1) ((len >>> 16) &&& 255)
                kWr8 dst (o + 2) ((len >>> 8) &&& 255)
                kWr8 dst (o + 3) (len &&& 255)
                kCopy (kAdd dst (o + 4)) (kAdd src s) len
                o <- o + 4 + len
        i <- nx
    o

let mp4AddSample (st: KPtr) (size: int) (ptsUs: int64) (sync: int) =
    let n = mpG st MP4_N
    if n < mpG st MP4_CAP then
        let e = MP4_STATE + n * 16
        kWr64 st e ptsUs
        kWr32 st (e + 8) size
        kWr32 st (e + 12) sync
        mpS st MP4_N (n + 1)
        mpS st MP4_DATA (mpG st MP4_DATA + size)

let mp4Pts (st: KPtr) (i: int) : int64 = kRd64 st (MP4_STATE + i * 16)
let mp4Size (st: KPtr) (i: int) = kRd32 st (MP4_STATE + i * 16 + 8)
let mp4Sync (st: KPtr) (i: int) = kRd32 st (MP4_STATE + i * 16 + 12)
// duration of sample i in MP4_TIMESCALE units (last: the nominal frame time)
let mp4Dur (st: KPtr) (i: int) =
    if i + 1 < mpG st MP4_N then int (((mp4Pts st (i + 1) - mp4Pts st i) * 9L) / 100L)
    else MP4_TIMESCALE / mpG st MP4_FPS

// --- box builder ----------------------------------------------------------------
let bw8 (st: KPtr) (v: int) =
    let p = mpG st MP4_POS
    kWr8 (mpBuf st) p (v &&& 255)
    mpS st MP4_POS (p + 1)
let bw16 (st: KPtr) (v: int) =
    bw8 st (v >>> 8)
    bw8 st v
let bw32 (st: KPtr) (v: int) =
    bw16 st (v >>> 16)
    bw16 st v
let bwZero (st: KPtr) (n: int) =
    let mutable i = 0
    while i < n do
        bw8 st 0
        i <- i + 1
// four-character codes, big-endian as written: 'f' 't' 'y' 'p' = 0x66747970
let bwTag (st: KPtr) (fourcc: int) = bw32 st fourcc
let bwBytes (st: KPtr) (a: KPtr) (n: int) =
    let mutable i = 0
    while i < n do
        bw8 st (kRd8 a i)
        i <- i + 1
// open a box: returns its start (size patched by boxEnd)
let boxBegin (st: KPtr) (tag: int) =
    let p = mpG st MP4_POS
    bw32 st 0
    bwTag st tag
    p
let boxFull (st: KPtr) (tag: int) (ver: int) (flags: int) =
    let p = boxBegin st tag
    bw32 st ((ver <<< 24) ||| flags)
    p
let boxEnd (st: KPtr) (p: int) =
    let n = mpG st MP4_POS - p
    let a = mpBuf st
    kWr8 a p ((n >>> 24) &&& 255)
    kWr8 a (p + 1) ((n >>> 16) &&& 255)
    kWr8 a (p + 2) ((n >>> 8) &&& 255)
    kWr8 a (p + 3) (n &&& 255)

let bwMatrix (st: KPtr) =
    bw32 st 0x10000
    bw32 st 0
    bw32 st 0
    bw32 st 0
    bw32 st 0x10000
    bw32 st 0
    bw32 st 0
    bw32 st 0
    bw32 st 0x40000000

// ftyp + mdat header at dst; returns bytes (32).  The mdat size word sits at
// offset 24 (patch it with mp4MdatSize after the last sample).
let mp4Head (st: KPtr) (dst: KPtr) =
    kWrPtr st MP4_BUF dst
    mpS st MP4_POS 0
    let f = boxBegin st 0x66747970
    bwTag st 0x69736F6D
    bw32 st 512
    bwTag st 0x69736F6D
    bwTag st 0x69736F32
    bwTag st 0x61766331
    bwTag st 0x6D703431
    boxEnd st f
    bw32 st 8
    bwTag st 0x6D646174
    mpG st MP4_POS

let MP4_MDAT_OFF = 32     // ftyp (8 + 8 + 4 brands) then the mdat size word
let mp4MdatSize (st: KPtr) = 8 + mpG st MP4_DATA

let mp4TotalDur (st: KPtr) =
    let mutable d = 0
    let mutable i = 0
    while i < mpG st MP4_N do
        d <- d + mp4Dur st i
        i <- i + 1
    d

let mp4Stbl (st: KPtr) (dataOff: int) =
    let stbl = boxBegin st 0x7374626C
    let stsd = boxFull st 0x73747364 0 0
    bw32 st 1
    let avc1 = boxBegin st 0x61766331
    bwZero st 6
    bw16 st 1
    bwZero st 16
    bw16 st (mpG st MP4_W)
    bw16 st (mpG st MP4_H)
    bw32 st 0x480000
    bw32 st 0x480000
    bw32 st 0
    bw16 st 1
    bwZero st 32
    bw16 st 0x18
    bw16 st 0xFFFF
    let avcc = boxBegin st 0x61766343
    bw8 st 1
    bw8 st (kRd8 st (MP4_SPS + 1))
    bw8 st (kRd8 st (MP4_SPS + 2))
    bw8 st (kRd8 st (MP4_SPS + 3))
    bw8 st 0xFF
    bw8 st 0xE1
    bw16 st (mpG st MP4_SPSLEN)
    bwBytes st (kAdd st MP4_SPS) (mpG st MP4_SPSLEN)
    bw8 st 1
    bw16 st (mpG st MP4_PPSLEN)
    bwBytes st (kAdd st MP4_PPS) (mpG st MP4_PPSLEN)
    boxEnd st avcc
    boxEnd st avc1
    boxEnd st stsd
    // stts: runs of equal durations
    let stts = boxFull st 0x73747473 0 0
    let cntPos = mpG st MP4_POS
    bw32 st 0
    let n = mpG st MP4_N
    let mutable runs = 0
    let mutable i = 0
    while i < n do
        let d = mp4Dur st i
        let mutable j = i + 1
        while j < n && mp4Dur st j = d do
            j <- j + 1
        bw32 st (j - i)
        bw32 st d
        runs <- runs + 1
        i <- j
    let save = mpG st MP4_POS
    mpS st MP4_POS cntPos
    bw32 st runs
    mpS st MP4_POS save
    boxEnd st stts
    // stss
    let stss = boxFull st 0x73747373 0 0
    let cp2 = mpG st MP4_POS
    bw32 st 0
    let mutable ns = 0
    i <- 0
    while i < n do
        if mp4Sync st i = 1 then
            bw32 st (i + 1)
            ns <- ns + 1
        i <- i + 1
    let save2 = mpG st MP4_POS
    mpS st MP4_POS cp2
    bw32 st ns
    mpS st MP4_POS save2
    boxEnd st stss
    let stsc = boxFull st 0x73747363 0 0
    bw32 st 1
    bw32 st 1
    bw32 st n
    bw32 st 1
    boxEnd st stsc
    let stsz = boxFull st 0x7374737A 0 0
    bw32 st 0
    bw32 st n
    i <- 0
    while i < n do
        bw32 st (mp4Size st i)
        i <- i + 1
    boxEnd st stsz
    let stco = boxFull st 0x7374636F 0 0
    bw32 st 1
    bw32 st dataOff
    boxEnd st stco
    boxEnd st stbl

// moov at dst; dataOff = file offset of the first sample byte.  Returns bytes.
let mp4Moov (st: KPtr) (dst: KPtr) (dataOff: int) =
    kWrPtr st MP4_BUF dst
    mpS st MP4_POS 0
    let durMs = int ((int64 (mp4TotalDur st) * 1000L) / int64 MP4_TIMESCALE)
    let moov = boxBegin st 0x6D6F6F76
    let mvhd = boxFull st 0x6D766864 0 0
    bw32 st 0
    bw32 st 0
    bw32 st 1000
    bw32 st durMs
    bw32 st 0x10000
    bw16 st 0x100
    bwZero st 10
    bwMatrix st
    bwZero st 24
    bw32 st 2
    boxEnd st mvhd
    let trak = boxBegin st 0x7472616B
    let tkhd = boxFull st 0x746B6864 0 3
    bw32 st 0
    bw32 st 0
    bw32 st 1
    bw32 st 0
    bw32 st durMs
    bwZero st 8
    bw16 st 0
    bw16 st 0
    bw16 st 0
    bw16 st 0
    bwMatrix st
    bw32 st (mpG st MP4_W <<< 16)
    bw32 st (mpG st MP4_H <<< 16)
    boxEnd st tkhd
    let mdia = boxBegin st 0x6D646961
    let mdhd = boxFull st 0x6D646864 0 0
    bw32 st 0
    bw32 st 0
    bw32 st MP4_TIMESCALE
    bw32 st (mp4TotalDur st)
    bw16 st 0x55C4
    bw16 st 0
    boxEnd st mdhd
    let hdlr = boxFull st 0x68646C72 0 0
    bw32 st 0
    bwTag st 0x76696465
    bwZero st 12
    bwTag st 0x56696465
    bw8 st 111
    bw8 st 0
    boxEnd st hdlr
    let minf = boxBegin st 0x6D696E66
    let vmhd = boxFull st 0x766D6864 0 1
    bwZero st 8
    boxEnd st vmhd
    let dinf = boxBegin st 0x64696E66
    let dref = boxFull st 0x64726566 0 0
    bw32 st 1
    let url = boxFull st 0x75726C20 0 1
    boxEnd st url
    boxEnd st dref
    boxEnd st dinf
    mp4Stbl st dataOff
    boxEnd st minf
    boxEnd st mdia
    boxEnd st trak
    boxEnd st moov
    mpG st MP4_POS

// upper bound for the moov size
let mp4MoovBytes (st: KPtr) = 2048 + mpG st MP4_N * 16 + mpG st MP4_SPSLEN + mpG st MP4_PPSLEN
