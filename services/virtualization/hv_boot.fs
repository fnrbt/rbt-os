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
    // Packages admitted for a native guest (hvNativeNotes, hvNativeCompositor)
    // and its app catalog (hvNativeCatalog), all from the one signed OS
    // generation; zero means none. Scalars, so a copy shares nothing mutable. A
    // digest is four little-endian words in byte order; all zero means absent.
    NativeGeneration: int64
    Notes0: int64
    Notes1: int64
    Notes2: int64
    Notes3: int64
    Compositor0: int64
    Compositor1: int64
    Compositor2: int64
    Compositor3: int64
    Catalog0: int64
    Catalog1: int64
    Catalog2: int64
    Catalog3: int64
    // Desktop size hint for a native guest (ShellWire.encodeViewport); zero means none.
    NativeViewport: int64
}

[<RequireQualifiedAccess>]
type HvBootFile = Kernel | Initrd | Cmdline | TestPayload

type HvLinuxKind = SystemLinux | ComponentLinux | EphemeralLinux

type HvBootInput = {
    Mode: int
    LinuxKind: HvLinuxKind
    LinuxSession: bool
    LinuxX11: bool
    // One isolated component VM for the root Home (opt/fsc/home-appliance).
    HomeAppliance: bool
    // Wave M6 Crostini VirtIO 1.2 PCI profile: virtio-gpu (CONTEXT_INIT +
    // RESOURCE_BLOB + Venus capset=4 + cross-domain capset=5) + virtio-balloon
    // (FREE_PAGE_REPORTING) + virtio-pmem (RO-DAX) + virtio-rng + virtio-vsock
    // (hv_portal.fs garcon port 5001) + virtio-fs.
    // VirGL (capset=2) is strictly an optional attenuated compat flag on GpuCap.
    VenusGpu: bool
    AllowVirglCompat: bool
    // That appliance alone may opt in to legacy VirGL (opt/fsc/hv/virgl).
    // The one-use worker port is added by the boot composer, never read from
    // options. Either one without the other is refused (hvVirglAdmits).
    Virgl: bool
    VirglWorker: DirectVirgl.Port option
    // The host asserts that ComponentId is an isolated single-application image
    // (opt/fsc/hv/component-exchange). Never inferred from guest metadata.
    ComponentExchange: bool
    ComponentId: string
    // Which of an appliance's untrusted surfaces to display. A filter only: it
    // grants nothing. Empty except in the boot value of an appliance's one start
    // (HvCompose.homeAppliance), and never read from fw_cfg or a guest.
    PresentationId: string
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

let hvLinuxTransport (boot: HvBootInput) =
    boot.Mode = 2 && (not boot.PciProfile || boot.VenusGpu) && not boot.PauseTest && not boot.EduProbe && not boot.Viommu

// The guest image also supports a standalone probe. A session is selected
// by the host, not inferred from the presence of a vsock device.
let hvLinuxSessionArgs (boot: HvBootInput) =
    let baseArgs =
        match boot.LinuxKind with
        | SystemLinux -> " rbt.session=1 rbt.kind=system"
        | ComponentLinux when boot.ComponentExchange -> " rbt.session=1 rbt.kind=component rbt.component-exchange=1"
        | ComponentLinux -> " rbt.session=1 rbt.kind=component"
        | EphemeralLinux -> " rbt.session=1 rbt.kind=ephemeral"
    if boot.VenusGpu then baseArgs + " rbt.gpu=venus" else baseArgs

// Only kernel and initrd configuration are common to sibling VMs. The
// standalone console script and desktop exchange belong to System Linux.
let hvLinuxSibling (boot: HvBootInput) kind =
    { boot with LinuxKind = kind; GpuMode = 0; FbMode = 0; Agent = false
                ComponentExchange = false; ConsoleSync = false
                Virgl = false; VirglWorker = None
                Media = { boot.Media with InputSize = 0<bytes> } }

let hvShareBootMedia (media: HvBootMedia) identity = bufFrozenShare media.Bytes identity
let hvTakeBootMedia (media: HvBootMedia) = bufFrozenTake media.Bytes
let hvReleaseBootMedia (media: HvBootMedia) = bufFrozenRelease media.Bytes
let hvReclaimBootMedia (media: HvBootMedia) identity = bufFrozenReclaim media.Bytes identity

let hvHasTestPayload (media: HvBootMedia) = media.PayloadSize > 0<bytes>
let hvBootInputSize (media: HvBootMedia) = media.InputSize

/// Does the acceleration opt-in match the worker, on the one kind of boot that may
/// have either? True of a boot with neither. Admission and the VMM both ask.
let hvVirglAdmits (boot: HvBootInput) : bool =
    if not boot.Virgl then Option.isNone boot.VirglWorker
    else
        Option.isSome boot.VirglWorker && boot.HomeAppliance && not boot.ComponentExchange &&
        boot.LinuxKind = ComponentLinux && boot.ComponentId.Length <> 0 && boot.LinuxSession &&
        hvLinuxTransport boot && boot.MaxBoots = 1 && boot.Repeats = 1 &&
        boot.Managed = 0 && not boot.ManagedLifecycle && not boot.LinuxX11 && not boot.Agent &&
        not boot.BridgeXhci && not boot.XhciTest && not boot.RingProbe && not boot.ConsoleSync &&
        boot.GpuMode = 0 && boot.FbMode = 0 && boot.Sound = 0 &&
        hvBootInputSize boot.Media = 0<bytes> && not (hvHasTestPayload boot.Media)

/// Move the worker port, if any, to the next process of its one launch. Use only
/// the returned boot from then on. False means that the launch must fail. A boot
/// without a worker comes back as it is.
let hvMoveVirgl (boot: HvBootInput) (child: ProcIdentity) : struct (bool * HvBootInput) =
    match boot.VirglWorker with
    | None -> struct (not boot.Virgl, boot)
    | Some port ->
        match DirectVirgl.move child true port with
        | Some moved -> struct (true, { boot with VirglWorker = Some moved })
        | None -> struct (false, boot)

/// Close a direct VirGL port still held here. Does nothing once it has moved on.
let hvCloseVirgl (boot: HvBootInput) : unit =
    match boot.VirglWorker with
    | Some port -> DirectVirgl.close port
    | None -> ()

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
    if file = 0L then
        if guestCount > 0 && fwcfgFind "opt/fsc/hv/egress-any" <> 0 then
            putS "[NET] VM egress-any NAT enabled (DNS 10.0.2.3)\n"
            Some (0, { Address = 0; Port = 0; Dns = 0x0A000203 })
        else None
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

// A component identity, or "" if malformed.
let private fwComponentName (name: string) absent =
    let file = hvFwcfgFile name
    let size = fwFileSize file
    if file = 0L then absent
    elif size < 1L || size > 49L then ""
    else
        fwcfgSel (fwFileSel file)
        let chars = Array.zeroCreate<char> (int size)
        let mutable n = 0
        let mutable valid = true
        for i = 0 to chars.Length - 1 do
            let c = fwcfgByte ()
            if i = chars.Length - 1 && (c = 0 || c = 10) then ()
            elif (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122) ||
                 (i > 0 && (c = 45 || c = 95)) then
                chars.[i] <- char c
                n <- n + 1
            else valid <- false
        if not valid || n > 48 then ""
        elif n = chars.Length then System.String(chars)
        else System.String(Array.init n (fun i -> chars.[i]))

// A persistent grant must be bound before the first request. Otherwise
// whichever component starts first could claim another installation's data.
let private fwComponentId () = fwComponentName "opt/fsc/hv/component-id" "dev-work"

let private fwRamMiB (name: string) fallback =
    let file = hvFwcfgFile name
    let size = fwFileSize file
    if file = 0L then fallback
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
    ArchBoot.fwcfgDmaWrite descDma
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

// The prefix selects one installation's files. Only the hv installation can
// supply scripted console input.
let private fwMedia (prefix: string) linux scripted =
    let payload = if linux then 0L else hvFwcfgFile (prefix + "test-payload")
    let kernel = if linux then hvFwcfgFile (prefix + "kernel") else 0L
    let initrd = if linux then hvFwcfgFile (prefix + "initrd") else 0L
    let cmdline = if linux then hvFwcfgFile (prefix + "cmdline") else 0L
    let input = if linux && scripted then hvFwcfgFile (prefix + "input") else 0L
    let cn = if fwFileSize cmdline < 3000L then fwFileSize cmdline else 0L
    let total = fwFileSize kernel + fwFileSize initrd + cn + fwFileSize input + fwFileSize payload
    if linux && fwFileSize kernel < 0x264L then
        putS "[HV] missing or truncated "; putS prefix; putS "kernel\n"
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
            Some { Bytes = bytes; KernelSize = ks; InitrdSize = rs; CmdlineSize = cs; InputSize = ins; PayloadSize = ps
                   NativeGeneration = 0L; Notes0 = 0L; Notes1 = 0L; Notes2 = 0L; Notes3 = 0L
                   Compositor0 = 0L; Compositor1 = 0L; Compositor2 = 0L; Compositor3 = 0L
                   Catalog0 = 0L; Catalog1 = 0L; Catalog2 = 0L; Catalog3 = 0L
                   NativeViewport = 0L }

let private fwNameStarts (name: int[]) (text: string) =
    let mutable same = text.Length <= name.Length
    let mutable i = 0
    while same && i < text.Length do
        if name.[i] <> int text.[i] then same <- false
        i <- i + 1
    same

let private fwNameEquals (name: int[]) (text: string) =
    fwNameStarts name text && (text.Length = name.Length || name.[text.Length] = 0)

// An appliance accepts a closed set of options, so an option it does not know,
// including one added later, is refused instead of silently granting something.
let private fwApplianceFilesOnly () =
    let allowed =
        [| "opt/fsc/home"; "opt/fsc/home-linux"; "opt/fsc/home-appliance"; "opt/fsc/home-network"
           "opt/fsc/hv/linux-kind"; "opt/fsc/hv/component-id"; "opt/fsc/hv/boots"
           "opt/fsc/hv/smp"; "opt/fsc/hv/ram-mib"; "opt/fsc/hv/kernel"
           "opt/fsc/hv/initrd"; "opt/fsc/hv/cmdline"; "opt/fsc/hv/disk"; "opt/fsc/hv/virgl"
           "opt/fsc/hv/egress-any" |]
    fwcfgSel 0x19
    let count = fwcfgBE 4
    let name = Array.zeroCreate<int> 56
    let mutable ok = count > 0 && count <= 4096
    let mutable i = 0
    while ok && i < count do
        let _ = fwcfgBE 4
        let _ = fwcfgBE 2
        let _ = fwcfgBE 2
        for j = 0 to name.Length - 1 do name.[j] <- fwcfgByte ()
        if fwNameStarts name "opt/fsc/hv/" || fwNameStarts name "opt/fsc/vm/" || fwNameStarts name "opt/fsc/home" then
            let mutable known = false
            for j = 0 to allowed.Length - 1 do
                if fwNameEquals name allowed.[j] then known <- true
            if not known then ok <- false
        i <- i + 1
    ok

// "" if the requested appliance is well formed, otherwise the reason to refuse
// it. Reads options only. The usual checks in hvBoot still apply afterwards.
let private fwApplianceFault linux =
    let size name = fwFileSize (hvFwcfgFile name)
    let absent name = hvFwcfgFile name = 0L
    let disk = size "opt/fsc/hv/disk"
    let cpus = fwSwitch "opt/fsc/hv/smp"
    let virgl = fwSwitch "opt/fsc/hv/virgl" = 1
    if fwSwitch "opt/fsc/home-appliance" <> 1 then "home-appliance must be 1"
    elif not (absent "opt/fsc/hv/virgl") && not virgl then "virgl must be 1 if present"
    elif not linux then "hv=linux is required"
    elif absent "opt/fsc/home" || absent "opt/fsc/home-linux" then "home and home-linux are required"
    elif fwSwitch "opt/fsc/hv/linux-kind" <> 2 then "linux-kind=2 is required"
    elif absent "opt/fsc/hv/component-id" then "component-id is required"
    elif fwSwitch "opt/fsc/hv/boots" <> 1 then "boots=1 is required"
    elif size "opt/fsc/hv/kernel" < 0x264L || size "opt/fsc/hv/initrd" = 0L then "kernel and initrd are required"
    // Only an accelerated appliance may omit the disk. An empty label is a mistake.
    elif not (virgl && absent "opt/fsc/hv/disk") && (disk < 1L || disk > 37L) then "one disk label is required"
    elif not (absent "opt/fsc/hv/smp") && (cpus < 1 || cpus > 8) then "smp must be 1..8"
    // fwMedia drops an oversized command line. Do not boot without it.
    elif size "opt/fsc/hv/cmdline" >= 3000L then "cmdline is too long"
    elif not (fwApplianceFilesOnly ()) then "an unrelated hv, vm or home option is present"
    else ""

// The exchange profile has its own closed set. It excludes home-appliance, a
// second or COW disk, PCI, managed guests, networking, sound, console and probes.
let private fwExchangeFilesOnly () =
    let allowed =
        [| "opt/fsc/home"; "opt/fsc/home-linux"; "opt/fsc/home-document"; "opt/fsc/home-clipboard"
           "opt/fsc/hv/component-exchange"; "opt/fsc/hv/component-id"; "opt/fsc/hv/linux-kind"
           "opt/fsc/hv/boots"; "opt/fsc/hv/smp"; "opt/fsc/hv/ram-mib"; "opt/fsc/hv/gpu"
           "opt/fsc/hv/x11"; "opt/fsc/hv/agent"; "opt/fsc/hv/kernel"; "opt/fsc/hv/initrd"
           "opt/fsc/hv/cmdline"; "opt/fsc/hv/disk" |]
    fwcfgSel 0x19
    let count = fwcfgBE 4
    let name = Array.zeroCreate<int> 56
    let mutable ok = count > 0 && count <= 4096
    let mutable i = 0
    while ok && i < count do
        let _ = fwcfgBE 4
        let _ = fwcfgBE 2
        let _ = fwcfgBE 2
        for j = 0 to name.Length - 1 do name.[j] <- fwcfgByte ()
        if fwNameStarts name "opt/fsc/hv/" || fwNameStarts name "opt/fsc/vm/" || fwNameStarts name "opt/fsc/home" then
            let mutable known = false
            for j = 0 to allowed.Length - 1 do
                if fwNameEquals name allowed.[j] then known <- true
            if not known then ok <- false
        i <- i + 1
    ok

// "" if the requested exchange profile is well formed, otherwise the reason to
// refuse it. Like fwApplianceFault, it adds to the usual checks in hvBoot.
// With a gpu option the guest has a virtual display, and X11 exactly when it has
// an agent. Without one it shows a single Wayland window, and may have neither.
let private fwExchangeFault linux gpu =
    let size name = fwFileSize (hvFwcfgFile name)
    let absent name = hvFwcfgFile name = 0L
    let disk = size "opt/fsc/hv/disk"
    let cpus = fwSwitch "opt/fsc/hv/smp"
    let id = fwComponentName "opt/fsc/hv/component-id" ""
    let x11 = fwSwitch "opt/fsc/hv/x11" = 1
    if not linux then "hv=linux is required"
    elif id.Length = 0 then "a valid component-id is required"
    elif fwComponentName "opt/fsc/hv/component-exchange" "" <> id then "component-exchange must equal component-id"
    elif absent "opt/fsc/home" || absent "opt/fsc/home-linux" then "home and home-linux are required"
    // Either one takes the guest away from Home (see mixedDesktop in kernel.fs).
    elif not (absent "opt/fsc/engine-screen") || not (absent "opt/fsc/win-probe") then "another desktop is requested"
    elif fwSwitch "opt/fsc/hv/linux-kind" <> 2 then "linux-kind=2 is required"
    elif fwSwitch "opt/fsc/hv/boots" <> 1 then "boots=1 is required"
    // Present but empty, zero or malformed is a mistake, not the Wayland variant.
    elif not (absent "opt/fsc/hv/gpu") && gpu <= 0 then "gpu must be a valid mode if present"
    elif absent "opt/fsc/hv/gpu" && (not (absent "opt/fsc/hv/x11") || not (absent "opt/fsc/hv/agent")) then
        "x11 and agent require a gpu mode"
    elif disk < 1L || disk > 37L then "one disk label is required"
    elif not (absent "opt/fsc/hv/smp") && (cpus < 1 || cpus > 8) then "smp must be 1..8"
    elif not (absent "opt/fsc/hv/x11") && not x11 then "x11 must be 1 if present"
    elif not (absent "opt/fsc/hv/agent") && fwSwitch "opt/fsc/hv/agent" <> 1 then "agent must be 1 if present"
    elif absent "opt/fsc/hv/x11" <> absent "opt/fsc/hv/agent" then "x11 and agent require each other"
    // fwMedia drops an oversized command line. Do not boot without it.
    elif size "opt/fsc/hv/cmdline" >= 3000L then "cmdline is too long"
    elif not (fwExchangeFilesOnly ()) then "an unrelated hv, vm or home option is present"
    else ""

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
        let mib = if linux then fwRamMiB "opt/fsc/hv/ram-mib" 512 else 16
        let fb = if linux then hvFbReadMode (hvFwcfgFile "opt/fsc/hv/fb") else 0
        let gpu = if linux then hvFbReadMode (hvFwcfgFile "opt/fsc/hv/gpu") else 0
        let soundRequested = hvFwcfgFile "opt/fsc/hv/sound" <> 0L
        let sound = if soundRequested then fwSwitch "opt/fsc/hv/sound" else 0
        let managed = if linux then fwSwitch "opt/fsc/hv/managed" else 0
        // The managed pair is two component VMs, never two System Linux
        // service instances. Invalid explicit choices must not gain authority.
        let kindFile = "opt/fsc/hv/linux-kind"
        let explicitKind = linux && hvFwcfgFile kindFile <> 0L
        let kind = if explicitKind then fwSwitch kindFile elif managed = 0 then 1 else 2
        let x11 = linux && fwSwitch "opt/fsc/hv/x11" = 1
        let componentId = if linux then fwComponentId () else ""
        let venusRequested = linux && fwSwitch "opt/fsc/hv/venus" = 1
        let allowVirglCompat = linux && fwSwitch "opt/fsc/hv/virgl-compat" = 1
        let pci = linux && (fwSwitch "opt/fsc/hv/pci" = 1 || venusRequested)
        let iommu = pci && fwSwitch "opt/fsc/hv/iommu" = 1
        let appliance = hvFwcfgFile "opt/fsc/home-appliance" <> 0L
        let applianceFault = if appliance then fwApplianceFault linux else ""
        let virglRequested = hvFwcfgFile "opt/fsc/hv/virgl" <> 0L
        let virgl = virglRequested && appliance && applianceFault = ""
        let venusGpu =
            linux && not virgl && not appliance && not iommu && fb = 0 &&
            (venusRequested || (pci && explicitKind && managed = 0))
        let componentExchange = hvFwcfgFile "opt/fsc/hv/component-exchange" <> 0L
        let exchangeFault = if componentExchange then fwExchangeFault linux gpu else ""
        if applianceFault <> "" then
            // Nothing runs instead: a refused appliance is not another role.
            putS "[HV] home appliance refused: "; putS applianceFault; nl ()
            None
        elif virglRequested && not virgl then
            putS "[HV] virgl refused: a home appliance is required\n"
            None
        elif exchangeFault <> "" then
            // Likewise, never fall back to a component without the exchange.
            putS "[HV] component exchange refused: "; putS exchangeFault; nl ()
            None
        elif kind < 1 || kind > 3 || (managed <> 0 && kind <> 2) then
            putS "[HV] linux-kind: 1=System Linux, 2=component, 3=ephemeral; managed requires components\n"
            None
        elif linux && componentId.Length = 0 then
            putS "[HV] invalid component-id\n"
            None
        elif kind = 2 && managed = 0 && not virgl && hvFwcfgFile "opt/fsc/hv/disk" = 0L then
            putS "[HV] component Linux requires a persistent disk\n"
            None
        elif kind = 3 && (hvFwcfgFile "opt/fsc/hv/disk" <> 0L || hvFwcfgFile "opt/fsc/hv/disk2" <> 0L ||
                          hvFwcfgFile "opt/fsc/hv/cow-base" <> 0L) then
            putS "[HV] ephemeral Linux requires private RAM storage\n"
            None
        elif (explicitKind || x11) && ((pci && not venusGpu) || fwSwitch "opt/fsc/hv/pause-test" = 1 || hvFwcfgFile "opt/fsc/hv/edu-test" <> 0L) then
            putS "[HV] Linux sessions require virtio-MMIO or Wave M6 Crostini VirtIO 1.2 PCI Venus profile\n"
            None
        elif soundRequested && (not linux || sound < 1 || sound > 4 || managed <> 0 || iommu) then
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
            let agent = linux && (kind = 1 || managed <> 0 || (componentExchange && x11)) && fwSwitch "opt/fsc/hv/agent" = 1
            match fwMedia "opt/fsc/hv/" linux true with
            | None -> None
            | Some media ->
                procEnableHaltIdle ()
                putS "[HV] tickless LAPIC idle enabled\n"
                Some { Mode = mode; RamMiB = mib
                       LinuxKind = if kind = 1 then SystemLinux elif kind = 2 then ComponentLinux else EphemeralLinux
                       LinuxSession = explicitKind || x11; LinuxX11 = x11
                       HomeAppliance = appliance; VenusGpu = venusGpu; AllowVirglCompat = allowVirglCompat
                       Virgl = virgl; VirglWorker = None
                       ComponentExchange = componentExchange
                       ComponentId = componentId; PresentationId = ""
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

// An independent graphical guest for Machines, not a Linux session. It uses
// the Linux boot protocol over virtio-pci, so hvLinuxTransport is false and no
// vsock, filesystem or Wayland bridge is ever created. ComponentLinux is only
// metadata here. Same rules as hvBoot: boot composer only, before the first
// dispatch, and the result owns one media reference. No kernel is no request.
let hvConsoleBoot () : HvBootInput option =
    if hvFwcfgFile "opt/fsc/vm/kernel" = 0L then None
    else
        let cpus = if hvFwcfgFile "opt/fsc/vm/smp" = 0L then 1 else fwSwitch "opt/fsc/vm/smp"
        let mib = fwRamMiB "opt/fsc/vm/ram-mib" 256
        let requested = hvFbReadMode (hvFwcfgFile "opt/fsc/vm/gpu")
        let gpu = if requested = 0 then 800 ||| (600 <<< 16) else requested
        let width = gpu &&& 0xFFFF
        let height = gpu >>> 16
        if cpus < 1 || cpus > 8 then
            putS "[VM] invalid smp; expected 1..8\n"
            None
        elif mib < 0 then
            putS "[VM] invalid ram-mib; expected an even size, 64..4096\n"
            None
        // The range vmAddDesktop accepts. Refuse here, before any worker runs.
        elif gpu < 0 || width < 320 || width > 1920 || height < 200 || height > 1080 then
            putS "[VM] invalid gpu; expected WIDTHxHEIGHT, 320x200..1920x1080\n"
            None
        // fwMedia drops an oversized command line. Do not boot without it.
        elif fwFileSize (hvFwcfgFile "opt/fsc/vm/cmdline") >= 3000L then
            putS "[VM] cmdline is too long\n"
            None
        else
            match fwMedia "opt/fsc/vm/" true false with
            | None -> None
            | Some media ->
                Some { Mode = 2; LinuxKind = ComponentLinux; LinuxSession = false; LinuxX11 = false
                       HomeAppliance = false; VenusGpu = false; AllowVirglCompat = false
                       Virgl = false; VirglWorker = None
                       ComponentExchange = false; ComponentId = "machine-console"; PresentationId = ""
                       RamMiB = mib; CpuCount = cpus
                       MaxBoots = 4; Repeats = 1
                       PciProfile = true; BridgeXhci = false; Viommu = false
                       Managed = 0; ManagedLifecycle = false; ManagerMiB = 0; ManagerCpus = 0
                       XhciTest = false; PauseTest = false; RingProbe = false; EduProbe = false
                       ConsoleSync = false; Agent = false; FbMode = 0; GpuMode = gpu; Sound = 0
                       Media = media }

// A native rbt-os guest: one vCPU, no devices, one boot. The image is the
// authenticated EFI file itself; HvNative parses it before any guest runs.
let hvNativeMaxImage = 256 * 1024 * 1024

// The upper bound ends RAM exactly at the MMIO hole, which holds the aperture.
let private hvNativeLimits (length: int) (ramMiB: int) =
    length >= 512 && length <= hvNativeMaxImage &&
    ramMiB >= 512 && ramMiB <= 3072 && ramMiB % 2 = 0

/// Wrap an already frozen image. Some takes over the caller's reference
/// (release it with hvReleaseBootMedia); None leaves it with the caller.
let hvNativeBoot (image: FrozenBuf) (length: int<bytes>) (ramMiB: int) : HvBootInput option =
    if not (hvNativeLimits (int length) ramMiB) || image = noFrozenBuf || bufFrozenLength image < int length then None
    else
        Some { Mode = 3; LinuxKind = EphemeralLinux; LinuxSession = false; LinuxX11 = false
               HomeAppliance = false; VenusGpu = false; AllowVirglCompat = false
               Virgl = false; VirglWorker = None
               ComponentExchange = false; ComponentId = ""; PresentationId = ""; RamMiB = ramMiB; CpuCount = 1
               MaxBoots = 1; Repeats = 1
               PciProfile = false; BridgeXhci = false; Viommu = false
               Managed = 0; ManagedLifecycle = false; ManagerMiB = 0; ManagerCpus = 0
               XhciTest = false; PauseTest = false; RingProbe = false; EduProbe = false
               ConsoleSync = false; Agent = false; FbMode = 0; GpuMode = 0; Sound = 0
               Media = { Bytes = image; KernelSize = length; InitrdSize = 0<bytes>; CmdlineSize = 0<bytes>
                         InputSize = 0<bytes>; PayloadSize = 0<bytes>
                         NativeGeneration = 0L; Notes0 = 0L; Notes1 = 0L; Notes2 = 0L; Notes3 = 0L
                         Compositor0 = 0L; Compositor1 = 0L; Compositor2 = 0L; Compositor3 = 0L
                         Catalog0 = 0L; Catalog1 = 0L; Catalog2 = 0L; Catalog3 = 0L
                         NativeViewport = 0L } }

let private digestHexDigit (c: char) =
    let v = int c
    if v >= 48 && v <= 57 then v - 48
    elif v >= 97 && v <= 102 then v - 87
    elif v >= 65 && v <= 70 then v - 55
    else -1

// Digest bytes [8 * index, 8 * index + 8) as a little-endian word. The caller
// has already checked every digit.
let private digestWord (hex: string) index =
    let mutable word = 0L
    for i = 0 to 7 do
        let at = 16 * index + 2 * i
        let value = (digestHexDigit hex.[at] <<< 4) ||| digestHexDigit hex.[at + 1]
        word <- word ||| (int64 value <<< (8 * i))
    word

// Exactly 64 hex digits, not all zero (zero means absent), and the same
// generation as any package already attached.
let private nativeAdmits (boot: HvBootInput) (generation: int64) (digestHex: string) =
    let bound = boot.Media.NativeGeneration
    if boot.Mode <> 3 || generation <= 0L || (bound <> 0L && bound <> generation) ||
       isNull digestHex || digestHex.Length <> 64 then false
    else
        let mutable valid = true
        let mutable any = 0
        for i = 0 to 63 do
            let digit = digestHexDigit digestHex.[i]
            if digit < 0 then valid <- false
            any <- any ||| digit
        valid && any <> 0

/// Attach the admitted Notes package to a native boot. Trusted composer only:
/// digestHex must be the PackageRef.DigestHex that GenerationLoader.notes
/// returned for the selected signed OS generation, never a value a guest sent.
/// This checks the form, not the signature. The result shares the input's one
/// media reference: release either value, not both. None changes nothing.
/// Notes and Compositor are independent and attach in either order, but only
/// at one generation.
let hvNativeNotes (boot: HvBootInput) (generation: int64) (digestHex: string) : HvBootInput option =
    if not (nativeAdmits boot generation digestHex) then None
    else
        Some { boot with
                Media = { boot.Media with
                            NativeGeneration = generation
                            Notes0 = digestWord digestHex 0
                            Notes1 = digestWord digestHex 1
                            Notes2 = digestWord digestHex 2
                            Notes3 = digestWord digestHex 3 } }

/// Attach the admitted Compositor package (Composit.rbo). digestHex must come
/// from GenerationLoader.compositor; otherwise the same rules, ownership and
/// limits as hvNativeNotes.
let hvNativeCompositor (boot: HvBootInput) (generation: int64) (digestHex: string) : HvBootInput option =
    if not (nativeAdmits boot generation digestHex) then None
    else
        Some { boot with
                Media = { boot.Media with
                            NativeGeneration = generation
                            Compositor0 = digestWord digestHex 0
                            Compositor1 = digestWord digestHex 1
                            Compositor2 = digestWord digestHex 2
                            Compositor3 = digestWord digestHex 3 } }

/// Attach the app catalog. digestHex must be GenerationLoader.catalogDigest of the
/// apps admitted from that generation; otherwise the same rules, ownership and
/// limits as hvNativeNotes.
let hvNativeCatalog (boot: HvBootInput) (generation: int64) (digestHex: string) : HvBootInput option =
    if not (nativeAdmits boot generation digestHex) then None
    else
        Some { boot with
                Media = { boot.Media with
                            NativeGeneration = generation
                            Catalog0 = digestWord digestHex 0
                            Catalog1 = digestWord digestHex 1
                            Catalog2 = digestWord digestHex 2
                            Catalog3 = digestWord digestHex 3 } }

/// Attach a desktop size hint (ShellWire.encodeViewport), which the guest validates.
/// It grants nothing. Ownership is as for hvNativeNotes.
let hvNativeViewport (boot: HvBootInput) (hint: int64) : HvBootInput =
    { boot with Media = { boot.Media with NativeViewport = hint } }

let internal hvNativeViewportHint (media: HvBootMedia) : int64 = media.NativeViewport

/// Write the package extension: Notes digest at p+0, generation at p+0x20,
/// Compositor digest at p+0x28, app catalog digest at p+0x50. An absent digest is
/// zero. The viewport hint at p+0x48 is the caller's.
let internal hvNativeWritePackages (media: HvBootMedia) (p: KPtr) =
    kWr64 p 0<bytes> media.Notes0
    kWr64 p 8<bytes> media.Notes1
    kWr64 p 16<bytes> media.Notes2
    kWr64 p 24<bytes> media.Notes3
    kWr64 p 32<bytes> media.NativeGeneration
    kWr64 p 40<bytes> media.Compositor0
    kWr64 p 48<bytes> media.Compositor1
    kWr64 p 56<bytes> media.Compositor2
    kWr64 p 64<bytes> media.Compositor3
    kWr64 p 80<bytes> media.Catalog0
    kWr64 p 88<bytes> media.Catalog1
    kWr64 p 96<bytes> media.Catalog2
    kWr64 p 104<bytes> media.Catalog3

/// Capture an image through `read offset count`, which must return exactly
/// count bytes (at most 64 KiB). Nothing stays allocated on None. The caller
/// releases a result's media with hvReleaseBootMedia.
let hvNativeRead (read: int -> int -> byte[] option) (length: int) (ramMiB: int) : HvBootInput option =
    let h = if hvNativeLimits length ramMiB then bufAlloc length else 0
    if h = 0 then None
    else
        let mutable at = 0
        let mutable ok = true
        while ok && at < length do
            let count = min 65536 (length - at)
            match read at count with
            | Some chunk when chunk.Length = count ->
                let mutable copied = 0
                while ok && copied < count do
                    let n = min (count - copied) (bufSpan h (at + copied))
                    let dst = if n <= 0 then kptrNull else bufAtPtr h (at + copied) n
                    if kIsNull dst then ok <- false
                    else
                        kCopyArrayBytes dst chunk copied n
                        copied <- copied + n
                at <- at + count
            | _ -> ok <- false
        let image = if ok then bufFreeze h else noFrozenBuf
        if image = noFrozenBuf then
            bufRelease h
            None
        else
            match hvNativeBoot image (length * 1<bytes>) ramMiB with
            | Some boot -> Some boot
            | None ->
                bufFrozenRelease image
                None

/// Bulk copy of image bytes. Unlike hvBootCopy it needs no intermediate
/// arrays, and it reports a failed copy.
let internal hvNativeCopy (media: HvBootMedia) (off: int<bytes>) (dst: KPtr) (n: int<bytes>) =
    not (kIsNull dst) && off >= 0<bytes> && n >= 0<bytes> && off <= media.KernelSize - n &&
    bufFrozenCopyOut media.Bytes off dst n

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
