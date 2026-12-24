[<AutoOpen>]
module HvBoot

// The BSP snapshots boot media before dispatching any processes. A VMM can
// read only the files in its supplied grant; a reboot uses the same bytes.
[<Struct>]
type HvBootMedia = private {
    Bytes: FrozenBuf
    KernelSize: int<bytes>
    InitrdSize: int<bytes>
    CmdlineSize: int<bytes>
    InputSize: int<bytes>
    PayloadSize: int<bytes>
}

[<RequireQualifiedAccess>]
type HvBootFile = Kernel | Initrd | Cmdline | TestPayload

type HvBootInput = {
    Mode: int
    RamMiB: int
    CpuCount: int
    MaxBoots: int
    Repeats: int
    PciProfile: bool
    BridgeXhci: bool
    Viommu: bool
    Managed: int
    ManagedLifecycle: bool
    ManagerMiB: int
    ManagerCpus: int
    XhciTest: bool
    PauseTest: bool
    RingProbe: bool
    EduProbe: bool
    ConsoleSync: bool
    Agent: bool
    FbMode: int
    GpuMode: int
    Sound: int
    Media: HvBootMedia
}

// Both managed guests run concurrently, even with one manager. Repeated
// single-guest boots do not overlap.
let hvConcurrentVcpus (boot: HvBootInput) =
    if boot.Managed = 0 then boot.CpuCount else boot.CpuCount * 2

let hvShareBootMedia (media: HvBootMedia) identity = bufFrozenShare media.Bytes identity
let hvTakeBootMedia (media: HvBootMedia) = bufFrozenTake media.Bytes
let hvReleaseBootMedia (media: HvBootMedia) = bufFrozenRelease media.Bytes
let hvReclaimBootMedia (media: HvBootMedia) identity = bufFrozenReclaim media.Bytes identity

let hvHasTestPayload (media: HvBootMedia) = media.PayloadSize > 0<bytes>
let hvBootInputSize (media: HvBootMedia) = media.InputSize

/// Open the boot media snapshot as a zero-copy read-only Blob/1 view.
let hvBootMediaBlob (media: HvBootMedia) : Blob.BlobResult<Blob.Blob> =
    Blob.ofFrozenBuf media.Bytes "application/octet-stream"

/// Open the guest input payload as a zero-copy read-only Blob/1 sub-view.
let hvBootInputBlob (media: HvBootMedia) : Blob.BlobResult<Blob.Blob> =
    if media.InputSize = 0<bytes> then Blob.Ok (Blob.empty "application/octet-stream")
    else
        let start = media.KernelSize + media.InitrdSize + media.CmdlineSize
        Blob.ofFrozenRange media.Bytes start media.InputSize "application/octet-stream"

let hvBootFileSize (media: HvBootMedia) file =
    match file with
    | HvBootFile.Kernel -> media.KernelSize
    | HvBootFile.Initrd -> media.InitrdSize
    | HvBootFile.Cmdline -> media.CmdlineSize
    | HvBootFile.TestPayload -> media.PayloadSize

/// Open a specific boot media file as a zero-copy read-only Blob/1 sub-view.
/// Note: Blob/1 grants read-only bytes only; code-signing/seal verification
/// remains strictly separate from HvBoot/Blob.
let hvBootBlob (media: HvBootMedia) file : Blob.BlobResult<Blob.Blob> =
    let len = hvBootFileSize media file
    if len = 0<bytes> then Blob.Ok (Blob.empty "application/octet-stream")
    else
        let start =
            match file with
            | HvBootFile.Kernel -> 0<bytes>
            | HvBootFile.Initrd -> media.KernelSize
            | HvBootFile.Cmdline -> media.KernelSize + media.InitrdSize
            | HvBootFile.TestPayload -> media.KernelSize + media.InitrdSize + media.CmdlineSize + media.InputSize
        Blob.ofFrozenRange media.Bytes start len "application/octet-stream"

let hvBootInputByte (media: HvBootMedia) (pos: int<bytes>) =
    if pos < 0<bytes> || pos >= media.InputSize then -1
    else
        match hvBootInputBlob media with
        | Blob.Err _ -> -1
        | Blob.Ok blob ->
            match Blob.read blob (int64 (int pos)) 1 with
            | Blob.Ok b when b.Length = 1 -> int b.[0]
            | _ -> -1

let hvBootCopy (media: HvBootMedia) file (off: int<bytes>) (dst: KPtr) (n: int<bytes>) =
    if off < 0<bytes> || n < 0<bytes> || off > hvBootFileSize media file - n then false
    elif n = 0<bytes> then true
    else
        match hvBootBlob media file with
        | Blob.Err _ -> false
        | Blob.Ok blob ->
            match Blob.readIntoKPtr blob (int64 (int off)) dst n with
            | Blob.Ok copied -> copied = n
            | Blob.Err _ -> false

// fw_cfg helpers are restricted to the boot composer. Select, stream and
// DMA all share the device's cursor (including unrelated boot options).
let hvFwcfgFile (name: string) : int64 =
    if fwcfgPresent () = 0 then 0L
    else
        fwcfgSel 0x19
        let count = fwcfgBE 4
        let mutable found = 0L
        let mutable i = 0
        while i < count && i < 4096 && found = 0L do
            let size = fwcfgBE 4
            let sel = fwcfgBE 2
            let _ = fwcfgBE 2
            if fwcfgNameIs name = 1 then found <- int64 sel ||| ((int64 size &&& 0xFFFFFFFFL) <<< 16)
            i <- i + 1
        found

let private fwFileSize (file: int64) = file >>> 16
let private fwFileSel (file: int64) = int (file &&& 0xFFFFL)

// A grant is selected by the launch-plan index, not the guest's reported IP
// or the order in which network workers register. Other launches stay local.
let hvBootNetForward guestCount : (int * NdForward) option =
    let file = hvFwcfgFile "opt/fsc/hv/egress"
    if file = 0L then None
    else
        let grant =
            if fwFileSize file <> 12L then None
            else
                fwcfgSel (fwFileSel file)
                let version = fwcfgByte ()
                let launch = fwcfgByte ()
                let port = fwcfgBE 2
                let addr = fwcfgBE 4
                let dns = fwcfgBE 4
                let unicast ip =
                    let first = (ip >>> 24) &&& 255
                    first > 0 && first < 224 && first <> 127 &&
                    ip &&& 0xFFFF0000 <> 0xA9FE0000 &&
                    ip &&& 0xFFFFFC00 <> (ndVmHostIp 0 &&& 0xFFFFFC00)
                if version = 1 && launch < guestCount && port > 0 && unicast addr &&
                   (dns = 0 || unicast dns) then
                    Some (launch, { Address = addr; Port = port; Dns = dns })
                else None
        match grant with
        | Some _ -> ()
        | None -> putS "[NET] invalid VM egress grant; forwarding disabled\n"
        grant

let private fwNumber (name: string) =
    let f = hvFwcfgFile name
    let mutable value = 0
    if f <> 0L then
        fwcfgSel (fwFileSel f)
        let mutable i = 0
        let mutable digits = true
        while digits && i < 8 && int64 i < fwFileSize f do
            let c = fwcfgByte ()
            if c >= 48 && c <= 57 then value <- value * 10 + c - 48 else digits <- false
            i <- i + 1
    value

// Exact single decimal option, optionally followed by a newline / NUL.
let private fwSwitch (name: string) =
    let file = hvFwcfgFile name
    let size = fwFileSize file
    if size = 1L || size = 2L then
        fwcfgSel (fwFileSel file)
        let value = fwcfgByte () - 48
        let tail = if size = 2L then fwcfgByte () else 0
        if value >= 0 && value <= 9 && (tail = 0 || tail = 10) then value else 0
    else 0

let private fwRamMiB () =
    let file = hvFwcfgFile "opt/fsc/hv/ram-mib"
    let size = fwFileSize file
    if file = 0L then 512
    elif size < 2L || size > 5L then -1
    else
        fwcfgSel (fwFileSel file)
        let mutable value = 0
        let mutable valid = true
        for i = 0 to int size - 1 do
            let c = fwcfgByte ()
            if c >= 48 && c <= 57 && i < 4 then value <- value * 10 + c - 48
            elif (c <> 0 && c <> 10) || i <> int size - 1 then valid <- false
        if valid && value >= 64 && value <= 4096 && value % 2 = 0 then value else -1

let private fwSwap32 (x: int) =
    ((x &&& 0xFF) <<< 24) ||| ((x &&& 0xFF00) <<< 8) ||| ((x >>> 8) &&& 0xFF00) ||| ((x >>> 24) &&& 0xFF)

let private fwDma (desc: KPtr) (control: int) (len: int<bytes>) (dst: KPtr) =
    let dstDma = dmaOfKva dst
    let descDma = dmaOfKva desc
    kWr32 desc 0<bytes> (fwSwap32 control)
    kWr32 desc 4<bytes> (fwSwap32 (int len))
    kWr32 desc 8<bytes> (fwSwap32 (dmaHi32 dstDma))
    kWr32 desc 12<bytes> (fwSwap32 (dmaLo32 dstDma))
    cpuMfence ()
    portOut32 0x514 (fwSwap32 (dmaHi32 descDma))
    // QEMU completes the DMA synchronously on the low-address port write.
    portOut32 0x518 (fwSwap32 (dmaLo32 descDma))
    cpuMfence ()
    kRd32 desc 0<bytes> = 0

let private fwRead (desc: KPtr) h (start: int<bytes>) (size: int<bytes>) file =
    if size = 0<bytes> then true
    else
        let selector = fwFileSel file
        if kIsNull desc then fwcfgSel selector
        let mutable done_ = 0<bytes>
        let mutable ok = true
        while done_ < size && ok do
            let off = start + done_
            let n = min (size - done_) (bufSpan h (int off) * 1<bytes>)
            let dst = bufAtPtr h (int off) (int n)
            if n <= 0<bytes> || kIsNull dst then ok <- false
            elif kIsNull desc then
                for i = 0 to int n - 1 do kWr8 dst (i * 1<bytes>) (fwcfgByte ())
            else
                let ctl = if done_ = 0<bytes> then (selector <<< 16) ||| 8 ||| 2 else 2
                ok <- fwDma desc ctl n dst
            done_ <- done_ + n
        ok

// Boot composer only. Distinguish an absent optional grant from a damaged one.
let private fwBootFile name maximum pagesOnly =
    let file = hvFwcfgFile name
    let length = fwFileSize file
    if file = 0L then struct (noFrozenBuf, 0<bytes>)
    elif length <= 0L || length > maximum || (pagesOnly && (length < 8192L || length % int64 pageBytes <> 0L)) then
        struct (noFrozenBuf, -1<bytes>)
    else
        let size = int length * 1<bytes>
        let h = bufAlloc (int size)
        fwcfgSel 1
        let desc = if h <> 0 && fwcfgByte () &&& 2 <> 0 then pageAllocK () else kptrNull
        let media =
            if h <> 0 && fwRead desc h 0<bytes> size file then bufFreeze h
            else noFrozenBuf
        if not (kIsNull desc) then pageFreeK desc
        if media = noFrozenBuf && h <> 0 then bufRelease h
        struct (media, size)

let fwBootPages name (limit: int<pages>) =
    fwBootFile name (int64 limit * int64 pageBytes) true

let fwBootObject name (limit: int) =
    let struct (media, _) = fwBootFile name (int64 limit) false
    media

let private fwMedia linux =
    let payload = if linux then 0L else hvFwcfgFile "opt/fsc/hv/test-payload"
    let kernel = if linux then hvFwcfgFile "opt/fsc/hv/kernel" else 0L
    let initrd = if linux then hvFwcfgFile "opt/fsc/hv/initrd" else 0L
    let cmdline = if linux then hvFwcfgFile "opt/fsc/hv/cmdline" else 0L
    let input = if linux then hvFwcfgFile "opt/fsc/hv/input" else 0L
    let cn = if fwFileSize cmdline < 3000L then fwFileSize cmdline else 0L
    let total = fwFileSize kernel + fwFileSize initrd + cn + fwFileSize input + fwFileSize payload
    if linux && fwFileSize kernel < 0x264L then
        putS "[HV] missing or truncated opt/fsc/hv/kernel\n"
        None
    elif initrd <> 0L && fwFileSize initrd = 0L then
        putS "[HV] empty initrd\n"
        None
    elif payload <> 0L && (fwFileSize payload = 0L || fwFileSize payload > 65536L) then
        putS "[HV] invalid test payload\n"
        None
    elif total > int64 bufMaxBytes then
        putS "[HV] boot media exceeds buffer capacity\n"
        None
    else
        let ks = int (fwFileSize kernel) * 1<bytes>
        let rs = int (fwFileSize initrd) * 1<bytes>
        let cs = int cn * 1<bytes>
        let ins = int (fwFileSize input) * 1<bytes>
        let ps = int (fwFileSize payload) * 1<bytes>
        let bytes =
            if total = 0L then noFrozenBuf
            else
                let h = bufAlloc (int total)
                if h = 0 then noFrozenBuf
                else
                    fwcfgSel 1
                    let hasDma = fwcfgByte () &&& 2 <> 0
                    let desc = if hasDma then pageAllocK () else kptrNull
                    let ok = (not hasDma || not (kIsNull desc)) &&
                             fwRead desc h 0<bytes> ks kernel &&
                             fwRead desc h ks rs initrd &&
                             fwRead desc h (ks + rs) cs cmdline &&
                             fwRead desc h (ks + rs + cs) ins input &&
                             fwRead desc h (ks + rs + cs + ins) ps payload
                    if not (kIsNull desc) then pageFreeK desc
                    let media = if ok then bufFreeze h else noFrozenBuf
                    if media = noFrozenBuf then bufRelease h
                    media
        if total <> 0L && bytes = noFrozenBuf then
            putS "[HV] boot media capture failed\n"
            None
        else
            Some { Bytes = bytes; KernelSize = ks; InitrdSize = rs; CmdlineSize = cs; InputSize = ins; PayloadSize = ps }

// Kernel composition only, before the first proc dispatch. None never
// touches virtualization hardware. The result owns one media reference.
let hvBoot () =
    let f = hvFwcfgFile "opt/fsc/hv"
    if f = 0L then None
    else
        fwcfgSel (fwFileSel f)
        let linux = fwcfgByte () = 0x6C
        let mode = if linux then 2 else 1
        let sn = fwNumber "opt/fsc/hv/smp"
        let bn = fwNumber "opt/fsc/hv/boots"
        let repeats = if linux then 1 else fwNumber "opt/fsc/hv/instances"
        let mib = if linux then fwRamMiB () else 16
        let fb = if linux then hvFbReadMode (hvFwcfgFile "opt/fsc/hv/fb") else 0
        let gpu = if linux then hvFbReadMode (hvFwcfgFile "opt/fsc/hv/gpu") else 0
        let soundRequested = hvFwcfgFile "opt/fsc/hv/sound" <> 0L
        let sound = if soundRequested then fwSwitch "opt/fsc/hv/sound" else 0
        let managed = if linux then fwSwitch "opt/fsc/hv/managed" else 0
        let pci = linux && fwSwitch "opt/fsc/hv/pci" = 1
        let iommu = pci && fwSwitch "opt/fsc/hv/iommu" = 1
        if soundRequested && (not linux || sound < 1 || sound > 4 || managed <> 0 || iommu) then
            putS "[HV] sound requires a standalone Linux guest without virtio-IOMMU (1=play, 2=mix, 3=capture, 4=duplex)\n"
            None
        elif mib < 0 then
            putS "[HV] invalid guest RAM size\n"
            None
        elif fb < 0 then
            putS "[HV-FB] invalid mode; expected WIDTHxHEIGHT (1..2048)\n"
            None
        elif gpu < 0 || (gpu > 0 && fb > 0) then
            putS "[HV] invalid desktop configuration; select one WIDTHxHEIGHT display\n"
            None
        else
            let xhciTest = pci && fwSwitch "opt/fsc/hv/xhci-test" = 1
            let bridge = pci && fwSwitch "opt/fsc/hv/pci-bridge" = 1
            let pauseTest = linux && fwSwitch "opt/fsc/hv/pause-test" = 1
            let eduProbe = linux && hvFwcfgFile "opt/fsc/hv/edu-test" <> 0L
            let consoleSync = linux && hvFwcfgFile "opt/fsc/hv/input/sync" <> 0L
            let agent = linux && fwSwitch "opt/fsc/hv/agent" = 1
            match fwMedia linux with
            | None -> None
            | Some media ->
                // Install before AP heaps are copied. Managed and assigned
                // Linux guests use bounded idle by default; an explicit zero
                // keeps the polling scheduler available for comparisons.
                let idle = "opt/fsc/hv/idle"
                if linux && (managed <> 0 || hvFwcfgFile "opt/fsc/hv/edu" <> 0L) &&
                   (hvFwcfgFile idle = 0L || fwSwitch idle = 1) then
                    procEnableHaltIdle ()
                    rtEnableIdleWake ()
                    putS "[HV] bounded LAPIC idle enabled\n"
                Some { Mode = mode; RamMiB = mib
                       CpuCount = if sn >= 1 && sn <= 8 then sn else 1
                       MaxBoots = if bn >= 1 then bn else 4
                       Repeats = if repeats >= 1 && repeats <= 99 then repeats else 1
                       PciProfile = pci; BridgeXhci = bridge; Viommu = iommu
                       Managed = managed
                       ManagedLifecycle = (managed = 1 || managed = 2) && fwSwitch "opt/fsc/hv/managed-lifecycle" = 1
                       ManagerMiB = if managed = 1 then fwNumber "opt/fsc/hv/manager-mib" else 0
                       ManagerCpus = if managed = 1 then fwNumber "opt/fsc/hv/manager-cpus" else 0
                       XhciTest = xhciTest; PauseTest = pauseTest; RingProbe = fwSwitch "opt/fsc/hv/ring-test" = 1; EduProbe = eduProbe; ConsoleSync = consoleSync
                       Agent = agent; FbMode = fb; GpuMode = gpu; Sound = sound; Media = media }

// Read only in the boot composer; no worker can request a new label.
let hvDiskLabel name =
    let f = hvFwcfgFile name
    if f = 0L then -1
    else
        let n = int (fwFileSize f)
        let label = if n > 0 && n <= 37 then msgAlloc 37 else 0
        if label = 0 then
            putS "[HV] invalid or unavailable guest disk label\n"
            -2
        else
            let p = msgPayloadK label
            let mutable valid = true
            let mutable len = n
            fwcfgSel (fwFileSel f)
            for i = 0 to n - 1 do
                let c = fwcfgByte ()
                if c = 0 && i = n - 1 then len <- i
                elif c <= 32 || c >= 127 || c = 63 then valid <- false
                elif i < 36 then kWr8 p ((1 + i) * 1<bytes>) c
            if valid && len > 0 && len <= 36 then
                kWr8 p 0<bytes> len
                label
            else
                msgRelease label
                putS "[HV] invalid guest disk label\n"
                -2
