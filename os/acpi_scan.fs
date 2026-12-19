[<AutoOpen>]
module AcpiScan

// Static ACPI namespace scanning without an AML interpreter: find devices
// and their resource templates in the DSDT and SSDTs.

let tpdTables : KPtr[] = Array.zeroCreate 32
let mutable tpdTableCount = 0

let tpdAddTable (t: PAddr) =
    if t <> acpiNone && tpdTableCount < 32 then
        tpdTables.[tpdTableCount] <- kvaOfPaddr t
        tpdTableCount <- tpdTableCount + 1

let tpdNoteSdt (t: PAddr) =
    if t <> acpiNone && kRd32 (kvaOfPaddr t) 0<bytes> = 0x54445353 then tpdAddTable t

let tpdCollectTables () =
    tpdTableCount <- 0
    tpdAddTable acpiDsdt
    if acpiRsdp <> acpiNone then
        let rsdp = kvaOfPaddr acpiRsdp
        let rev = kRd8 rsdp 15<bytes>
        let xsdt = if rev >= 2 then kRd64 rsdp 24<bytes> else 0L
        let sdtRaw = if xsdt <> 0L then xsdt else int64 (kRd32 rsdp 16<bytes>) &&& 0xFFFFFFFFL
        let esz = if xsdt <> 0L then 8<bytes> else 4<bytes>
        if sdtRaw <> 0L then
            let sdt = kvaOfPaddr (paddrOf sdtRaw)
            let count = (kRd32 sdt 4<bytes> * 1<bytes> - 36<bytes>) / esz
            let mutable i = 0
            while i < count do
                let off = 36<bytes> + i * esz
                let t = if esz = 8<bytes> then kRd64 sdt off else int64 (kRd32 sdt off) &&& 0xFFFFFFFFL
                tpdNoteSdt (paddrOf t)
                i <- i + 1

let pnp0c50 : int[] = [| 0x50; 0x4E; 0x50; 0x30; 0x43; 0x35; 0x30; 0x00 |]

let amlMatch (p: KPtr) (pat: int[]) =
    let mutable ok = 1
    let mutable i = 0
    while ok = 1 && i < Array.length pat do
        if kRd8 p (i * 1<bytes>) <> pat.[i] then ok <- 0
        i <- i + 1
    ok

// PkgLength at p: value; amlPkgBytes = its encoded size
let mutable amlPkgBytes = 1<bytes>
let amlPkgLen (p: KPtr) =
    let b0 = kRd8 p 0<bytes>
    let n = (b0 >>> 6) &&& 3
    amlPkgBytes <- (n + 1) * 1<bytes>
    if n = 0 then b0 &&& 0x3F
    else
        let mutable v = b0 &&& 0x0F
        let mutable i = 1
        while i <= n do
            v <- v ||| (kRd8 p (i * 1<bytes>) <<< (4 + 8 * (i - 1)))
            i <- i + 1
        v

// The device body (DeviceOp 5B 82) enclosing position p: start / end
let mutable devStart = kptrNull
let mutable devEnd = kptrNull
let amlEnclosingDevice (tbl: KPtr) (p: KPtr) =
    devStart <- kptrNull
    devEnd <- kptrNull
    let mutable q = kAdd p (-2<bytes>)
    while devStart = kptrNull && q > kAdd tbl 36<bytes> do
        if kRd8 q 0<bytes> = 0x5B && kRd8 q 1<bytes> = 0x82 then
            let len = amlPkgLen (kAdd q 2<bytes>)
            let finish = kAdd q (2<bytes> + len * 1<bytes>)
            if finish > p then
                devStart <- q
                devEnd <- finish
        q <- kAdd q (-1<bytes>)
