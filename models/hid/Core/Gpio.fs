namespace FakeHid

open System

/// Intel PCH GPIO community (Sunrise Point and later layout as driven by
/// Linux pinctrl-intel): Tiger Lake-LP / Alder Lake-P "INTC1055"
/// (pinctrl-tigerlake), Sunrise Point-LP "INT344B" (pinctrl-sunrisepoint) and
/// Cannon Point-LP "INT34BB" (pinctrl-cannonlake).
///
/// Per community (one MMIO window each):
///   0x000 REVID    revision in bits 31:16 (>= 0x92: 4 DWs per pad + debounce,
///                  older: 2 DWs per pad)
///   0x004 CAPLIST  capability list (0 = none)
///   0x00c PADBAR   offset of the pad configuration registers
///   PAD_OWN        4 bits per pad, 0 = host owns           (read-only)
///   PADCFGLOCK     2 DWs per group: LOCK, LOCKTX            (read-only to the host)
///   HOSTSW_OWN     1 bit per pad: 1 = GPIO driver mode, 0 = ACPI mode
///   GPI_IS         interrupt status, write 1 to clear
///   GPI_IE         interrupt enable
///   pad DW0..DW3   at PADBAR + pad * 16 (DW0..DW1 at pad * 8 before REVID 0x92)
/// The community's interrupt output (the PCH "GPIO" IRQ, shared by all
/// communities) is asserted while any GPI_IS & GPI_IE bit is set.
type GpioCommunityLayout =
    { Name: string
      Groups: int[]          // pads per group (each group <= 32 pads)
      PadOwn: int
      PadCfgLock: int
      HostSwOwn: int
      GpiIs: int
      GpiIe: int
      PadBar: int
      Size: int }            // MMIO window size

module GpioPad =
    let DW0_RXSTATE = 1u <<< 1
    let DW0_TXSTATE = 1u
    let DW0_TXDIS = 1u <<< 8
    let DW0_RXDIS = 1u <<< 9
    let DW0_PMODE_MASK = 0xfu <<< 10
    let DW0_RXINV = 1u <<< 23
    let DW0_RXEVCFG_SHIFT = 25
    let DW0_RXEVCFG_MASK = 3u <<< 25
    let DW0_ROUTE_MASK = 0xfu <<< 17   // NMI/SMI/SCI/IOxAPIC
    let DW1_INTSEL_MASK = 0xffu

/// What firmware left in a pad.
type GpioPadInit =
    { Dw0: uint32; Dw1: uint32; HostOwned: bool; Locked: bool; LockedTx: bool }

type GpioCommunity(layout: GpioCommunityLayout, revision: uint32, log: Logger, irqChanged: unit -> unit) =
    let npads = Array.sum layout.Groups
    let ngroups = layout.Groups.Length
    /// Bytes of configuration registers per pad (pinctrl-intel: 4 DWs from REVID 0x92 on, else 2).
    let padStride = if revision >= 0x92u then 16 else 8
    let groupOf = Array.zeroCreate<int * int> npads   // pad -> (group, bit)
    do
        let mutable p = 0
        layout.Groups |> Array.iteri (fun g n -> for b in 0 .. n - 1 do groupOf.[p] <- (g, b); p <- p + 1)
    let padownDw =
        // pinctrl-intel: padown_num += DIV_ROUND_UP(size * 4, 32) per group
        layout.Groups |> Array.map (fun n -> (n * 4 + 31) / 32) |> Array.sum
    let dw = Array.init npads (fun _ -> Array.zeroCreate<uint32> 4)
    let defaults = Array.init npads (fun _ -> { Dw0 = 0x44000400u; Dw1 = 0u; HostOwned = false; Locked = false; LockedTx = false })
    let hostOwn = Array.zeroCreate<uint32> ngroups
    let lock = Array.zeroCreate<uint32> ngroups
    let lockTx = Array.zeroCreate<uint32> ngroups
    let gpiIs = Array.zeroCreate<uint32> ngroups
    let gpiIe = Array.zeroCreate<uint32> ngroups
    let input = Array.create npads true            // electrical pad level (true = high)
    let lastSignal = Array.zeroCreate<bool> npads
    let mutable lockedWrites = 0
    let mutable events = 0

    let bit p = let (_, b) = groupOf.[p] in 1u <<< b
    let grp p = fst groupOf.[p]
    let driverMode p = hostOwn.[grp p] &&& bit p <> 0u
    let gpioMode p = dw.[p].[0] &&& GpioPad.DW0_PMODE_MASK = 0u
    let rxEnabled p = dw.[p].[0] &&& GpioPad.DW0_RXDIS = 0u
    /// Internal RX event signal: pad level through RXINV.
    let signal p =
        gpioMode p && rxEnabled p && (input.[p] <> (dw.[p].[0] &&& GpioPad.DW0_RXINV <> 0u))
    let refreshRx p =
        // GPIORXSTATE is the pad's RX state, not affected by PMODE or RXINV.
        let rx = rxEnabled p && input.[p]
        dw.[p].[0] <- (dw.[p].[0] &&& ~~~GpioPad.DW0_RXSTATE) ||| (if rx then GpioPad.DW0_RXSTATE else 0u)

    /// Evaluate the RX event logic of one pad (after an input or config change).
    let evaluate p =
        refreshRx p
        let s = signal p
        let prev = lastSignal.[p]
        lastSignal.[p] <- s
        if driverMode p then
            let ev =
                match (dw.[p].[0] &&& GpioPad.DW0_RXEVCFG_MASK) >>> GpioPad.DW0_RXEVCFG_SHIFT with
                | 0u -> s                       // level: status follows while asserted
                | 1u -> s && not prev           // edge (after RXINV: rising of the internal signal)
                | 3u -> s <> prev               // both edges
                | _ -> false                    // disabled
            if ev && gpiIs.[grp p] &&& bit p = 0u then
                gpiIs.[grp p] <- gpiIs.[grp p] ||| bit p
                events <- events + 1

    let reevaluateAll () = for p in 0 .. npads - 1 do evaluate p

    member _.Layout = layout
    member _.Pads = npads
    member _.Events = events
    member _.LockedWrites = lockedWrites

    member _.SetDefault(pad: int, init: GpioPadInit) = defaults.[pad] <- init

    /// Platform reset (PLTRST): back to the firmware's pad configuration.
    member _.Reset() =
        for p in 0 .. npads - 1 do
            let d = defaults.[p]
            dw.[p].[0] <- d.Dw0 &&& ~~~GpioPad.DW0_RXSTATE
            dw.[p].[1] <- d.Dw1
            dw.[p].[2] <- 0u
            dw.[p].[3] <- 0u
        for g in 0 .. ngroups - 1 do
            hostOwn.[g] <- 0u; lock.[g] <- 0u; lockTx.[g] <- 0u; gpiIs.[g] <- 0u; gpiIe.[g] <- 0u
        for p in 0 .. npads - 1 do
            let d = defaults.[p]
            if d.HostOwned then hostOwn.[grp p] <- hostOwn.[grp p] ||| bit p
            if d.Locked then lock.[grp p] <- lock.[grp p] ||| bit p
            if d.LockedTx then lockTx.[grp p] <- lockTx.[grp p] ||| bit p
            lastSignal.[p] <- false
        reevaluateAll ()
        irqChanged ()

    /// Drive the electrical level of a pad (true = high).
    member _.SetInput(pad: int, high: bool) =
        if input.[pad] <> high then
            input.[pad] <- high
            evaluate pad
            irqChanged ()

    member _.Pending =
        let mutable any = false
        for g in 0 .. ngroups - 1 do
            if gpiIs.[g] &&& gpiIe.[g] <> 0u then any <- true
        any

    member _.PadDw0(pad) = dw.[pad].[0]

    member _.Read(off: int) : uint32 =
        let inRange b n = off >= b && off < b + n * 4
        if off = 0x000 then revision <<< 16
        elif off = 0x004 then 0u
        elif off = 0x00c then uint32 layout.PadBar
        elif inRange layout.PadOwn padownDw then 0u
        elif inRange layout.PadCfgLock (ngroups * 2) then
            let i = (off - layout.PadCfgLock) / 4
            if i % 2 = 0 then lock.[i / 2] else lockTx.[i / 2]
        elif inRange layout.HostSwOwn ngroups then hostOwn.[(off - layout.HostSwOwn) / 4]
        elif inRange layout.GpiIs ngroups then gpiIs.[(off - layout.GpiIs) / 4]
        elif inRange layout.GpiIe ngroups then gpiIe.[(off - layout.GpiIe) / 4]
        elif off >= layout.PadBar && off < layout.PadBar + npads * padStride then
            let p = (off - layout.PadBar) / padStride
            dw.[p].[(off - layout.PadBar) % padStride / 4]
        else 0u

    member _.Write(off: int, v: uint32) =
        let inRange b n = off >= b && off < b + n * 4
        if inRange layout.HostSwOwn ngroups then
            let g = (off - layout.HostSwOwn) / 4
            hostOwn.[g] <- v &&& (if layout.Groups.[g] >= 32 then 0xffffffffu else (1u <<< layout.Groups.[g]) - 1u)
            reevaluateAll ()
            irqChanged ()
        elif inRange layout.GpiIs ngroups then
            let g = (off - layout.GpiIs) / 4
            gpiIs.[g] <- gpiIs.[g] &&& ~~~v
            // level-triggered pads whose signal is still asserted set it again at once
            for p in 0 .. npads - 1 do
                if grp p = g && driverMode p && (dw.[p].[0] &&& GpioPad.DW0_RXEVCFG_MASK) = 0u && signal p then
                    gpiIs.[g] <- gpiIs.[g] ||| bit p
            irqChanged ()
        elif inRange layout.GpiIe ngroups then
            let g = (off - layout.GpiIe) / 4
            gpiIe.[g] <- v &&& (if layout.Groups.[g] >= 32 then 0xffffffffu else (1u <<< layout.Groups.[g]) - 1u)
            irqChanged ()
        elif off >= layout.PadBar && off < layout.PadBar + npads * padStride then
            let p = (off - layout.PadBar) / padStride
            let r = (off - layout.PadBar) % padStride / 4
            let locked = lock.[grp p] &&& bit p <> 0u
            let lockedTx = lockTx.[grp p] &&& bit p <> 0u
            match r with
            | 0 ->
                let cur = dw.[p].[0]
                let nv =
                    if locked then
                        // only TX state stays writable on a LOCK-only pad
                        if lockedTx then cur else (cur &&& ~~~GpioPad.DW0_TXSTATE) ||| (v &&& GpioPad.DW0_TXSTATE)
                    else (v &&& ~~~GpioPad.DW0_RXSTATE) ||| (cur &&& GpioPad.DW0_RXSTATE)
                let wanted = (v &&& ~~~GpioPad.DW0_RXSTATE) ||| (cur &&& GpioPad.DW0_RXSTATE)
                if nv <> wanted then
                    lockedWrites <- lockedWrites + 1
                    log ($"""gpio {layout.Name}: write to locked pad {p} DW0 {v:x8} ignored""")
                dw.[p].[0] <- nv
                evaluate p
                irqChanged ()
            | 1 ->
                if locked then
                    lockedWrites <- lockedWrites + 1
                    log ($"""gpio {layout.Name}: write to locked pad {p} DW1 {v:x8} ignored""")
                else dw.[p].[1] <- (v &&& ~~~GpioPad.DW1_INTSEL_MASK) ||| (dw.[p].[1] &&& GpioPad.DW1_INTSEL_MASK)
            | 2 -> if not locked then dw.[p].[2] <- v &&& 0x1fu
            | _ -> ()
        // REVID/CAPLIST/PADBAR/PAD_OWN/PADCFGLOCK are read-only to the host
        else ()

/// A whole PCH GPIO controller: several communities, one shared interrupt.
type PchGpio(communities: GpioCommunityLayout list, revision: uint32, irq: IIrqLine, log: Logger) =
    let mutable level = false
    let mutable comms : GpioCommunity[] = [||]
    let update () =
        let l = comms |> Array.exists (fun c -> c.Pending)
        if l <> level then
            level <- l
            irq.Set l
    do comms <- communities |> List.map (fun l -> GpioCommunity(l, revision, log, (fun () -> update ()))) |> Array.ofList

    member _.Communities = comms
    member _.Level = level
    member _.Reset() =
        for c in comms do c.Reset()
        update ()
    member _.Read(community: int, off: int) = comms.[community].Read off
    member _.Write(community: int, off: int, v: uint32) = comms.[community].Write(off, v)
    member _.Events = comms |> Array.sumBy (fun c -> c.Events)
    member _.LockedWrites = comms |> Array.sumBy (fun c -> c.LockedWrites)

    /// An IIrqLine feeding a pad: level 1 = device asserts its interrupt.
    /// activeLow: the device pulls the pad low to assert (the usual case).
    member _.PadLine(community: int, pad: int, activeLow: bool) =
        IrqLine.ofFn (fun asserted -> comms.[community].SetInput(pad, (asserted <> activeLow)))

/// One PCH's GPIO controller and where its GPP_E7 touchpad interrupt pad is.
type PchGpioPlatform =
    { AcpiHid: string
      CommunityLayouts: GpioCommunityLayout list
      RevisionId: uint32
      TouchCommunity: int      // community index (_CRS order)
      TouchPad: int            // pad within the community
      TouchAcpiPin: int }      // ACPI GpioInt pin number

module PchGpioLayouts =
    let private tgllp name groups =
        { Name = name; Groups = groups; PadOwn = 0x020; PadCfgLock = 0x080; HostSwOwn = 0x0b0
          GpiIs = 0x100; GpiIe = 0x120; PadBar = 0x700; Size = 0x10000 }

    /// Tiger Lake-LP / Alder Lake-P (ACPI INTC1055): communities 0, 1, 4, 5 in _CRS order.
    let tglLp =
        [ tgllp "community0" [| 26; 16; 25 |]          // GPP_B GPP_T GPP_A
          tgllp "community1" [| 8; 24; 21; 24; 27 |]   // GPP_S GPP_H GPP_D GPP_U vGPIO
          tgllp "community4" [| 24; 25; 6; 25; 9 |]    // GPP_C GPP_F HVCMOS GPP_E JTAG
          tgllp "community5" [| 8; 9 |] ]              // GPP_R SPI

    /// GPP_E7 (touchpad interrupt on many ADL-P designs): community index 2
    /// (community 4), pad 24+25+6+7 = 62; ACPI GpioInt pin = gpio_base 320 + 7.
    let touchpadCommunity = 2
    let touchpadPad = 62
    let touchpadAcpiPin = 327

    let private sptlp name groups =
        { Name = name; Groups = groups; PadOwn = 0x020; PadCfgLock = 0x0a0; HostSwOwn = 0x0d0
          GpiIs = 0x100; GpiIe = 0x120; PadBar = 0x400; Size = 0x10000 }

    /// Sunrise Point-LP (ACPI INT344B): communities 0, 1, 2 (sptlp_communities).
    let sptLp =
        [ sptlp "community0" [| 24; 24 |]              // GPP_A GPP_B
          sptlp "community1" [| 24; 24; 24 |]          // GPP_C GPP_D GPP_E
          sptlp "community2" [| 24; 8 |] ]             // GPP_F GPP_G

    let private cnllp name groups =
        { Name = name; Groups = groups; PadOwn = 0x020; PadCfgLock = 0x080; HostSwOwn = 0x0b0
          GpiIs = 0x100; GpiIe = 0x120; PadBar = 0x600; Size = 0x10000 }

    /// Cannon Point-LP (ACPI INT34BB): communities 0, 1, 4 in _CRS order (cnllp_communities).
    let cnpLp =
        [ cnllp "community0" [| 25; 26; 8; 9 |]        // GPP_A GPP_B GPP_G SPI
          cnllp "community1" [| 25; 24; 24; 32; 8 |]   // GPP_D GPP_F GPP_H vGPIO vGPIO
          cnllp "community4" [| 24; 24; 9; 6 |] ]      // GPP_C GPP_E JTAG HVCMOS

    let tglLpPlatform =
        { AcpiHid = "INTC1055"; CommunityLayouts = tglLp; RevisionId = 0x0094u
          TouchCommunity = touchpadCommunity; TouchPad = touchpadPad; TouchAcpiPin = touchpadAcpiPin }

    /// GPP_E7: pad 24+24+7 = 55 of community 1; pins are numbered linearly (48 + 55).
    /// Any REVID below 0x92 selects the 2-DW pad layout.
    let sptLpPlatform =
        { AcpiHid = "INT344B"; CommunityLayouts = sptLp; RevisionId = 0x0080u
          TouchCommunity = 1; TouchPad = 55; TouchAcpiPin = 103 }

    /// GPP_E7: pad 24+7 = 31 of community 4 (index 2); ACPI pin = gpio_base 288 + 7.
    let cnpLpPlatform =
        { AcpiHid = "INT34BB"; CommunityLayouts = cnpLp; RevisionId = 0x0092u
          TouchCommunity = 2; TouchPad = 31; TouchAcpiPin = 295 }

    /// The PCH GPIO controller that goes with an LPSS I2C PCI device ID.
    let forLpssDevice (deviceId: uint16) =
        match deviceId with
        | d when d >= 0x9d60us && d <= 0x9d65us -> sptLpPlatform
        | d when (d >= 0x9de8us && d <= 0x9debus) || d = 0x9dc5us || d = 0x9dc6us -> cnpLpPlatform
        | _ -> tglLpPlatform
