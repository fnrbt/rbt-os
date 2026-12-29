module Actor

open NvmeWire

// QID 1 doorbells must stay inside an 8 KiB BAR0.
let nvmeDoorbellStrideValid dstrd = dstrd >= 0 && dstrd <= 8

let private configure cap =
    let mqes = field cap 0 0xffff + 1
    let tov = field cap 24 255
    let dstrd = field cap 32 15
    if capFields cap <> cap || field cap 48 15 <> 0 || field cap 37 1 = 0 ||
       mqes < 2 || not (nvmeDoorbellStrideValid dstrd) then 0L
    else queuePlan (min mqes 64) (4 <<< dstrd) (max 1 tov * 500000)

// MDTS zero means unlimited. Saturate before shifting even on malformed input.
let nvmeMaxTransferBytes (mpsMinShift: int) (mdts: int) (limit: int) : int =
    if limit <= 0 || mpsMinShift < 0 || mpsMinShift > 15 || mdts < 0 then 0
    elif mdts = 0 || mdts >= 20 - mpsMinShift then limit
    else
        let mx = 4096L <<< (mpsMinShift + mdts)
        if mx > int64 limit then limit else int mx

let nvmeNsScanLimit (nn: int) (cap: int) =
    if cap <= 0 then 0 else int (min (int64 nn &&& 0xffffffffL) (int64 cap))

// NVMe 2.0 uses FLBAS bits 6:5 only when more than 16 formats exist.
let nvmeNsFmtIndex (flbas: int) (nlbaf: int) : int =
    let fmt = (flbas &&& 0xF) ||| (if nlbaf >= 16 then ((flbas >>> 5) &&& 3) <<< 4 else 0)
    if nlbaf < 0 || nlbaf > 63 || fmt > nlbaf then -1 else fmt

// Data-only PRPs; neither extended LBAs nor separate metadata are supported.
let nvmeLbafBlockSize (lbaf: int) : int =
    let ms = lbaf &&& 0xFFFF
    let lbads = (lbaf >>> 16) &&& 0xFF
    if lbads < 9 || lbads > 12 || ms <> 0 then 0 else 1 <<< lbads

let create () =
    let mutable configured = false
    let mutable maxBytes = 0
    let mutable pending = 0
    fun word ->
        let op = operation word
        let v = body word
        let slot = pending
        pending <- 0
        let result =
            if op = capabilities then
                let plan = configure v
                configured <- plan <> 0L
                maxBytes <- 0
                plan
            elif op = controller then
                maxBytes <- 0
                if not configured || v >>> 48 <> 0L then 0L
                else
                    maxBytes <- nvmeMaxTransferBytes 0 (field v 32 255) 131072
                    limits maxBytes (nvmeNsScanLimit (int v) 64) (field v 40 1)
            elif op = selectFormat && maxBytes > 0 && v <= 65535L then
                pending <- nvmeNsFmtIndex (field v 0 255) (field v 8 255) + 1
                int64 pending
            elif op = geometry && slot > 0 && v >>> 32 = int64 slot then
                let bs = nvmeLbafBlockSize (int v)
                if bs = 0 || bs > maxBytes then 0L else blocks bs (maxBytes / bs)
            else 0L
        message op result
