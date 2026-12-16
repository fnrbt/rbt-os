# Drop the raw intelBar0 mirror (apply on top of set 7, in a tree that has J3j: gt_* read intelMmio).
R = [
("""// (os/addr.fs) every register access goes through; intelBar0 is the same
// value as a raw int, kept only for readers not yet ported to int32
// (gt_intel.fs, gt_proc.fs, gt_test.fs, the ISR stub emitter, page mapping).
let mutable intelMmio : MmioBase = mmioOf 0L
let mutable intelBar0 = 0
""",
"""// (os/addr.fs) every register access goes through.
let mutable intelMmio : MmioBase = mmioOf 0L
"""),
("""let intelSetBar0 (raw: int) =
    intelBar0 <- raw
    intelMmio <- mmioOf (int64 raw)
let intelSetBar0P (p: PAddr) =
    intelMmio <- mmioOf (int64 p)
    intelBar0 <- int (int64 p)     // raw mirror for gt_* (J3) until they move to intelMmio
""",
"""let intelSetBar0P (p: PAddr) =
    intelMmio <- mmioOf (int64 p)
"""),
("""    putS "[GPU-INTEL] Bound bar0="
    putx intelBar0
""",
"""    putS "[GPU-INTEL] Bound bar0="
    intelPutxL (int64 intelMmio)      // same 16-digit format as putx
"""),
]
