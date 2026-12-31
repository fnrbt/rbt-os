module LogDiagnostics

// Snapshots belong to the caller. No MMIO, descriptor walks, service RPCs or
// retained heap references; each owner publishes scalars on its normal edges.
[<Immutable>]
let sections : string[] =
    [| "Overview"; "Devices"; "Processes"; "Interrupts"; "Memory"
       "Graphics"; "Network"; "Storage"; "Power" |]

let private hex digits (value: int64) =
    let alphabet = "0123456789abcdef"
    let mutable text = ""
    for i = digits - 1 downto 0 do
        text <- text + string alphabet.[int (value >>> (4 * i)) &&& 15]
    text

let private bdfText (b: Bdf) =
    hex 2 (int64 (bdfBus b)) + ":" + hex 2 (int64 (bdfDev b)) + "." + string (bdfFn b)

let private idPair vendor device = hex 4 (int64 vendor) + ":" + hex 4 (int64 device)

let private processName pid =
    let mutable name = ""
    let mutable i = 0
    while i < 15 do
        let c = rtProcNameAt pid i
        if c = 0 then i <- 15
        else
            name <- name + (if c >= 32 && c < 127 then string (char c) else "?")
            i <- i + 1
    LogReader.redact name

let private ram () =
    let mutable pages = 0L
    for i = 0 to bootMemDescCount () - 1 do
        let t = bootMemDescType i
        if t = 7 || (t >= 1 && t <= 4) then pages <- pages + bootMemDescPages i
    "UEFI usable RAM: " + string (pages / 256L) + " MiB    Free kernel pages: " + string (pageFreeCount ())

let private overview (rows: ResizeArray<string>) =
    let struct (vendor, signature) = CpuInfo.bootCpuIdentity ()
    rows.Add ("Build: " + hex 16 (LogCrash.buildId ()) + hex 16 (LogCrash.buildIdHi ()))
    rows.Add ("Boot: " + string (LogReader.bootId LogReader.current) + "    Uptime: " + string (int64 (nowMs ()) / 1000L) + " s")
    rows.Add ("Startup: " + (if logStartupUs = 0L then "in progress" else string (logStartupUs / 1000L) + " ms"))
    rows.Add (vendor + " CPUID 0x" + hex 8 (int64 signature) + "    TSC: " + string tscPerUs + " MHz")
    rows.Add (ram ())
    rows.Add ("CPUs online: " + string rtOnlineCpus + "    ACPI processors: " + string acpiCpuCount)
    for cpu = 0 to rtOnlineCpus - 1 do
        let s = rtCpuSchedSnapshot cpu
        let scale = max 1L (int64 s.OnlineTicks / 100L)
        let busy = min 100L (int64 s.BusyTicks / scale)
        rows.Add ("CPU " + string cpu + "    " + string busy + "% busy since online    dispatches " + string s.Dispatches +
                  "    preemptions " + string (rtPreemptCount cpu))

let private processes (rows: ResizeArray<string>) =
    rows.Add "PID  Name  State  CPU  Run time  Stack + heap  Max ready delay"
    let running = Array.init rtOnlineCpus (fun i -> int (rtCpuSchedSnapshot i).RunningPid)
    for pid = 1 to maxProcs - 1 do
        let slot = pid * 1<pid>
        let s = rtProcSchedSnapshot slot
        if s.Serial > 0 then
            let name = processName pid
            let pages = rtProcWindowPages (procIdentityOf slot s.Serial)
            if ipcSerialOfPid pid = s.Serial then
                let state =
                    if s.Cpu >= 0 && s.Cpu < running.Length && running.[s.Cpu] = pid then "running"
                    elif s.Runnable then "ready"
                    else "blocked"
                let us = int64 s.RunTicks / int64 tscPerUs
                let delay = int64 (max s.MaxReadyTicks s.PendingTicks) / int64 tscPerUs
                rows.Add (string pid + "  " + name + "  " + state + "  cpu" + string s.Cpu + "  " +
                          string (us / 1000L) + " ms  " + string (pages * 4) + " KiB  " + string delay + " us")

let private memory (rows: ResizeArray<string>) =
    rows.Add (ram ())
    rows.Add ("Free in low pool: " + string (pageFreeCount () / 256) + " MiB (4 KiB pages)")
    rows.Add ("Free in guest-only high pool: " + string (pageGuestHighFree () * 2) + " MiB")
    let mutable pages = 0
    for pid = 1 to maxProcs - 1 do
        let serial = ipcSerialOfPid pid
        if serial > 0 then pages <- pages + rtProcWindowPages (procIdentityOf (pid * 1<pid>) serial)
    rows.Add ("Live stacks and heap windows: " + string (pages * 4) + " KiB (including guards and page tables)")
    rows.Add ("IPC messages: " + string (msgLiveCount ()) + " live, " + string (msgInvalidCount ()) + " invalid")
    rows.Add ("Invalid ring accesses: " + string ringBadCount)
    rows.Add ("Current log: " + string (logRingSize / 1024) + " KiB    Bytes published: " + string logRingPos)

let private irqSource (route: int64) =
    let kind = int (route >>> 32) &&& 255
    if kind = 3 then
        "INTx GSI " + string (int route &&& 0xFFFFFF) + " via vector " + string (int (route >>> 24) &&& 255) +
        " APIC " + string (int (route >>> 40) &&& 255)
    elif kind = 1 || kind = 2 then
        let b = (int route &&& 65535) * 1<bdf>
        let apic = int (route >>> 16) &&& 255
        (if kind = 1 then "MSI " else "MSI-X ") + bdfText b + "  APIC " + string apic
    else "IRQ wait"

let private interrupts (rows: ResizeArray<string>) =
    rows.Add "Vector  Source / destination  Deliveries  Armed consumer"
    if not (kIsNull procTimerCounter) then
        rows.Add ("48  LAPIC timers (all CPUs)  " + string (kRd64 procTimerCounter 0<bytes>))
    for vector = lyrVectorFirst to lyrVectorLast do
        if not (lyrVectorReserved vector) then
            let struct (owned, count, pid) = irqSnapshot (vector * 1<irqwait>)
            let route = irqRouteGet vector
            if owned || route <> 0L then
                let consumer =
                    if pid <= 0 || pid >= maxProcs || ipcSerialOfPid pid = 0 then ""
                    else "  " + processName pid + " cpu" + string (rtProcCpu (pid * 1<pid>))
                rows.Add (string vector + "  " + irqSource route + "  " + string count + consumer)

let private graphics (rows: ResizeArray<string>) =
    let struct (ready, uploads, peak) = gpuUploadStats ()
    let struct (submitted, last, worst) = displaySubmissionStats ()
    let renderer =
        if vgpuBound = 1 && vgpuUsesVirgl () then "Virgl available"
        elif ready then "CPU raster, Intel BCS uploads"
        else "CPU raster"
    let hz = displayRefreshMilliHz ()
    rows.Add ("Scanout: " + displayDriver () + "    Renderer: " + renderer)
    rows.Add (string gpuFbWidth + " x " + string gpuFbHeight + " x " + string gpuFbBpp + " bpp    pitch " + string gpuFbStride + " B")
    if hz > 0 then rows.Add ("Refresh: " + string hz + " mHz")
    elif intelFrameUs > 0L<us> then rows.Add ("Measured refresh: " + string (1000000L / int64 intelFrameUs) + " Hz")
    else rows.Add "Refresh not reported by backend"
    rows.Add ("Present submissions: " + string submitted + "    last " + string last + " us    peak " + string worst + " us")
    if intelDispOn = 1 then
        rows.Add ("Flips: " + string intelFlips + "    last wait " + string (int64 intelLastWaitUs) + " us    timeouts " + string intelFlipTimeouts)
        rows.Add ("GT uploads: " + string uploads + "    peak " + string peak + " us")

let private interfaceName kind =
    if kind = ndKindWifi then "Wi-Fi"
    elif kind = ndKindIgc then "igc"
    elif kind = ndKindVirtio then "virtio-net"
    elif kind = ndKindRtl8125 then "RTL8125"
    elif kind = ndKindVmNet then "vmnet"
    elif kind = ndKindE1000 then "e1000"
    elif kind = ndKindTg3 then "tg3"
    else "unknown"

let private radio () =
    if WifiMgr.radioFailed () then "driver stopped"
    elif WifiMgr.radioReady () then "firmware ready"
    elif wifiRadioPci () >= 0 || WifiMgr.hasAdapter () then "not ready"
    else "not detected"

let private network (rows: ResizeArray<string>) =
    for nd = 0 to ndMax - 1 do
        let struct (kind, up, dhcp, speed, _) = netInterfaceStatus nd
        if kind <> 0 then
            let link = if not up then "down" elif speed > 0 then "up " + string speed + " Mbps" else "up"
            let lease =
                if not up then "inactive"
                elif dhcp = 3 then "DHCP bound"
                elif dhcp = 4 then "static IPv4"
                elif dhcp = 1 || dhcp = 2 then "DHCP negotiating"
                else "unconfigured"
            rows.Add ("nd" + string nd + "  " + interfaceName kind + "  link " + link + "  " + lease)
    if rows.Count = 0 then rows.Add "No registered network interfaces"
    rows.Add ("Wi-Fi radio: " + radio ())
    if WifiMgr.hasAdapter () then
        rows.Add ("Wi-Fi: " + WifiMgr.stateName (WifiMgr.getState ()) + "    scan results: " + string (WifiMgr.getScanCount ()))
        if WifiMgr.getChannel () > 0 then
            rows.Add ("Channel " + string (WifiMgr.getChannel ()) + "    signal " + string (WifiMgr.getRssi ()) + " dBm")

let private diskName kind =
    if kind = BDEV_NVME then "NVMe"
    elif kind = BDEV_AHCI then "AHCI"
    elif kind = BDEV_VIRTIO then "virtio-blk"
    elif kind = BDEV_SCSI then "virtio-scsi"
    elif kind = BDEV_USB then "USB MSC"
    elif kind = BDEV_SDHCI then "SDHCI"
    else "block"

let private storage (rows: ResizeArray<string>) =
    rows.Add (string bdevCount + " registered block devices    " + string partCount + " partitions")
    for d = 0 to bdevCount - 1 do
        let struct (used, capacity, errors, timeouts, last, reader) = bdevDiagnostics d
        let mode = if bdevFlags d &&& BDEV_READ_ONLY <> 0 then "read-only" else "read/write"
        let state =
            if procSerialAlive reader <> 1 then " (driver offline)"
            elif bdevKind d = BDEV_USB && not (Blk.usbMediaPresent d) then " (media unavailable)"
            else ""
        rows.Add ("disk" + string d + "  " + diskName (bdevKind d) + "  unit " + string (bdevUnit d) + "  " + mode + state)
        rows.Add ("  " + string (bdevNumBlocks64 d) + " x " + string (bdevBlockSize d) + " B    queue " + string used + "/" + string capacity +
                  "    max " + string (bdevMaxBlk d) + " blocks/I/O")
        rows.Add ("  Errors " + string errors + "    timeouts " + string timeouts + (if errors > 0L then "    last status " + string last else ""))

let private usbKind kind cls =
    match kind with
    | 1 -> "HID keyboard"
    | 2 -> "HID mouse"
    | 3 -> "mass storage"
    | 4 -> "hub"
    | 5 -> "HID tablet"
    | 6 -> "class probe pending"
    | 7 -> if cls = 1 then "audio" elif cls = 14 then "video" elif cls = 224 then "Bluetooth" else "class bound"
    | 8 -> "CDC-NCM detected"
    | 9 -> "RTL815x detected"
    | 10 -> "failed or removed"
    | 11 -> "wired Xbox 360 gamepad"
    | 12 -> "HID touchscreen"
    | _ -> "unbound"

let private devices (rows: ResizeArray<string>) =
    let bindings = Array.create (pciCount ()) ""
    let bind b name =
        let i = pciIndexOf (bdfBus b) (bdfDev b) (bdfFn b)
        if i >= 0 then bindings.[i] <- name
    for d = 0 to bdevCount - 1 do
        let kind = bdevKind d
        let b = bdevPci d
        if b >= 0 then bind (b * 1<bdf>) (diskName kind + " registered")
        elif kind = BDEV_SDHCI then bind (pciEntBdf (bdevCtrl d)) "SDHCI registered"
    for nd = 0 to ndMax - 1 do
        let struct (kind, _, _, _, b) = netInterfaceStatus nd
        if kind <> 0 && kind <> ndKindVmNet && kind <> ndKindWifi then bind (b * 1<bdf>) (interfaceName kind + " registered")
    if wifiRadioPci () >= 0 then bind (wifiRadioPci () * 1<bdf>) ("Wi-Fi " + radio ())
    if displayPci () >= 0 then bind (displayPci () * 1<bdf>) (displayDriver ())
    usbInventory (fun b slot kind vid product port speed cls ->
        if slot = 0 then
            let state = if kind = 1 then "running" elif kind = 2 then "suspended" elif kind = 3 then "stopped" else "starting"
            bind b ("xHCI " + state)
            rows.Add ("USB host " + bdfText b + "  " + state)
        else
            rows.Add ("  port " + string port + " slot " + string slot + "  " + idPair vid product + "  " + usbKind kind cls +
                      "  class " + hex 2 (int64 cls) + "  speed ID " + string speed))
    if rows.Count = 0 then rows.Add "No xHCI host reported"
    rows.Add ("PCI: " + string (pciCount ()) + " functions    " + string pciTabFull + " omitted")
    for i = 0 to pciCount () - 1 do
        let sub = pciSubsysOf i
        let desc = if bindings.[i].Length > 0 then bindings.[i] elif pciHdrOf i = 1 then "bridge" else "no binding reported"
        rows.Add (bdfText (pciEntBdf i) + "  " + idPair (pciVendorOf i) (pciDeviceOf i) + "  rev " + hex 2 (int64 (pciRevOf i)) +
                  "  class " + hex 6 (int64 (pciClassOf i)) + "  " + desc)
        let mutable extra = if sub = 0 then "" else "  subsystem " + idPair (sub &&& 65535) (sub >>> 16)
        for bar = 0 to 5 do
            let raw = pciBootBar i bar
            if raw <> 0 then extra <- extra + "  BAR" + string bar + "=" + hex 8 (int64 raw)
        if extra.Length > 0 then rows.Add extra

let private power (rows: ResizeArray<string>) =
    let struct (packs, pct, flags, ac) = AcpiBattery.snapshot ()
    let struct (temp, asleep, wake) = AcpiSvc.powerSnapshot ()
    rows.Add ("AC: " + (if ac = 1 then "online" elif ac = 0 then "offline" else "not reported"))
    rows.Add ("Battery packs present: " + string packs)
    if packs > 0 then
        let status =
            if flags < 0 then "unknown"
            elif flags &&& 4 <> 0 then "critical"
            elif flags &&& 1 <> 0 then "discharging"
            elif flags &&& 2 <> 0 then "charging"
            else "idle"
        rows.Add ("First pack: " + (if pct < 0 then "unknown capacity" else string pct + "%") + "  " + status)
    let reading =
        if temp = -10000 then "not reported"
        else (if temp < 0 then "-" else "") + string (abs temp / 10) + "." + string (abs temp % 10) + " C"
    rows.Add ("Hottest ACPI zone: " + reading)
    rows.Add ("Sleep state: " + (if asleep then "S3 transition" else "S0 working"))
    rows.Add ("Last wake: " + (if wake = 3 then "S3 RTC alarm" elif wake = 1 then "C1 RTC alarm" else "none recorded"))

let snapshot (index: int) : string[] =
    let rows = ResizeArray<string>()
    match index with
    | 0 -> overview rows
    | 1 -> devices rows
    | 2 -> processes rows
    | 3 -> interrupts rows
    | 4 -> memory rows
    | 5 -> graphics rows
    | 6 -> network rows
    | 7 -> storage rows
    | 8 -> power rows
    | _ -> ()
    rows.ToArray()
