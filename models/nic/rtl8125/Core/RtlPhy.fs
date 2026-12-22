/// The integrated PHY of the RTL8168H or RTL8125B, reached
/// only through the MAC's GPHY_OCP register as a 16-bit OCP address space:
/// clause-22 registers at 0xA400 + 2*reg, vendor pages above, the MMD_VEND2
/// registers (2.5G advertisement/status, EEE, PMA speed, thermal sensor) at
/// their OCP addresses.  Models autonegotiation against a simulated link
/// partner (2500/1000/100/10), latching-low BMSR link, power down, soft
/// reset, the vendor PHYSR speed register and the PHY MCU patch protocol
/// the r8169 firmware (rtl8125b-2.fw) drives: patch request (0xB820 bit 4)
/// -> MCU halted (0xB800 bit 6) -> patch key 0x3701 at SRAM 0x8024 ->
/// patch RAM / breakpoint / SRAM writes -> release -> MCU runs the patch.
namespace FakeNic.Rtl

open System
open System.Collections.Generic
open FakeNic
open Rtl8125Regs

type RtlPhy(clock: IDeviceClock, opts: RtlOptions, log: string -> unit,
            lint: string -> string -> unit, onLinkChange: unit -> unit) =
    let regs = Dictionary<int, uint16>()
    let sram = Array.zeroCreate<byte> 0x10000
    let mutable paramAddr = 0
    let mutable sramAddr = 0
    let mutable cable = opts.Cable
    let mutable link = false
    let mutable anDone = false
    let mutable bmsrLinkLatch = false
    let mutable speed = 0
    let mutable fullDuplex = false
    let mutable master = false
    let mutable pauseResolved = false
    let mutable linkUps = 0
    let mutable resetUntil = 0L
    // PHY MCU patch state
    let mutable patchReq = false
    let mutable patchReady = false
    let mutable patchRamPtr = 0
    let patchRam = Dictionary<int, uint16>()      // (bank << 16) | index
    let mutable patchWrites = 0
    let mutable sramWrites = 0
    let mutable patched = false
    let mutable patchVersion = -1
    let mutable patchCount = 0

    let get a = match regs.TryGetValue a with | true, v -> v | _ -> 0us
    let set a (v: uint16) = regs.[a] <- v
    let bmcr () = int (get phyOcpBmcr)
    let powerDown () = bmcr () &&& miiBmcrPowerDown <> 0
    let anEnabled () = bmcr () &&& miiBmcrAnEnable <> 0
    let loopback () = bmcr () &&& miiBmcrLoopback <> 0
    let inReset () = clock.NowNs() < resetUntil

    // The partner advertises its capabilities, not the negotiated line rate.
    // EEE ability word 1 bits 1/2 are 100TX/1000T; 2.5GT is in word 2.
    let lpEee =
        if not opts.LinkPartnerEee || opts.LinkPartnerMbps < 100 then 0us
        elif opts.LinkPartnerMbps < 1000 then 0x0002us
        else 0x0006us
    let lpEee2 = if not opts.Is8168 && opts.LinkPartnerEee && opts.LinkPartnerMbps >= 2500 then 0x0001us else 0us

    let sramWord a = (uint16 sram.[a &&& 0xFFFF] <<< 8) ||| uint16 sram.[(a + 1) &&& 0xFFFF]
    let sramPut a (v: uint16) =
        sram.[a &&& 0xFFFF] <- byte (v >>> 8)
        sram.[(a + 1) &&& 0xFFFF] <- byte v
        sramWrites <- sramWrites + 1

    let stdDefaults () =
        set phyOcpBmcr (uint16 (miiBmcrAnEnable ||| miiBmcrSpeed1000 ||| (if opts.PhyDownAtBoot then miiBmcrPowerDown else 0)))
        set phyOcpId1 (uint16 phyIdHi)
        set phyOcpId2 (uint16 (if opts.Is8168 then phyIdLo8168 else phyIdLo))
        set phyOcpAnar (uint16 (miiAnarAsym ||| miiAnarPause ||| miiAnar100Fd ||| miiAnar100Hd ||| miiAnar10Fd ||| miiAnar10Hd ||| 1))
        set phyOcpGbcr (uint16 miiGbcr1000Fd)
        set phyOcpEstatus 0x2000us                   // 1000BASE-T full duplex only
        if not opts.Is8168 then set phyOcp10gbtCtrl (uint16 an10gbtAdv2500)

    let powerOnDefaults () =
        regs.Clear()
        Array.Clear sram
        stdDefaults ()
        let gigabit = pmaSpeed1000 ||| pmaSpeed100 ||| pmaSpeed10
        set phyOcpPmaSpeed (uint16 (if opts.Is8168 then gigabit else gigabit ||| pmaSpeed2500))
        set phyOcpEeeAble 0x0006us                   // EEE 100TX + 1000T
        set phyOcpEeeAdv 0x0006us
        if not opts.Is8168 then
            set phyOcpEeeAble2 0x0001us              // EEE 2.5GT
            set phyOcpEeeAdv2 0x0001us
        set 0xA430 0x0004us                          // page 0xA43 reg 0x10: ALDPS enabled from strap
        set phyOcpTsRr 90us                          // 45.0 C
        set phyOcpTsSr (uint16 (240 <<< 6))          // 120.0 C over-temperature threshold
        sramWrites <- 0
        paramAddr <- 0
        sramAddr <- 0
        patchReq <- false
        patchReady <- false
        patchRam.Clear()
        patchRamPtr <- 0

    /// Highest common speed/duplex between our advertisement and the partner.
    let resolve () =
        let lp = opts.LinkPartnerMbps
        let anar = int (get phyOcpAnar)
        let adv2500 = int (get phyOcp10gbtCtrl) &&& an10gbtAdv2500 <> 0
        let adv1000 = int (get phyOcpGbcr) &&& miiGbcr1000Fd <> 0
        if adv2500 && lp >= 2500 then Some(2500, true)
        elif adv1000 && lp >= 1000 then Some(1000, true)
        elif anar &&& miiAnar100Fd <> 0 && lp >= 100 then Some(100, true)
        elif anar &&& miiAnar100Hd <> 0 && lp >= 100 then Some(100, false)
        elif anar &&& miiAnar10Fd <> 0 then Some(10, true)
        elif anar &&& miiAnar10Hd <> 0 then Some(10, false)
        else None

    let setLink (up: bool) =
        if up <> link then
            link <- up
            if not up then
                bmsrLinkLatch <- false
                speed <- 0
                master <- false
                pauseResolved <- false
            else linkUps <- linkUps + 1
            if opts.Verbose then log ($"""phy: link {(if up then "up" else "down")} {speed} Mb/s {(if fullDuplex then "FD" else "HD")}""")
            onLinkChange ()

    let linkTimer = DeviceTimer(clock, fun () ->
        if patchReq || powerDown () || inReset () then ()
        elif loopback () then
            speed <- (if bmcr () &&& miiBmcrSpeed1000 <> 0 then 1000 elif bmcr () &&& miiBmcrSpeed100 <> 0 then 100 else 10)
            fullDuplex <- true
            setLink true
        elif anEnabled () then
            match resolve () with
            | Some(s, fd) ->
                speed <- s
                fullDuplex <- fd
                // The auto-configured, single-port partner wins equal-preference
                // ties. Latch the result until link loss, not on GBCR writes.
                let gbcr = int (get phyOcpGbcr)
                let roleBit = if gbcr &&& miiGbcrForceRole <> 0 then miiGbcrAsMaster else miiGbcrPreferMaster
                master <- s >= 1000 && gbcr &&& roleBit <> 0
                pauseResolved <- fd && opts.LinkPartnerPause && int (get phyOcpAnar) &&& miiAnarPause <> 0
                anDone <- true
                setLink true
            | None -> anDone <- true
        else
            let sp = if bmcr () &&& miiBmcrSpeed1000 <> 0 then 1000 elif bmcr () &&& miiBmcrSpeed100 <> 0 then 100 else 10
            // Only the autonegotiating partner falls back to half duplex
            // via parallel detection. Our local duplex is forced by BMCR.
            if sp <= 100 && sp <= opts.LinkPartnerMbps then
                speed <- sp
                fullDuplex <- bmcr () &&& miiBmcrFullDuplex <> 0
                setLink true)

    let restartLink () =
        setLink false
        anDone <- false
        linkTimer.Cancel()
        if not (powerDown ()) && not patchReq then
            let start = max (clock.NowNs()) resetUntil
            if loopback () then linkTimer.ArmAt(start + 10_000L)
            elif cable then
                linkTimer.ArmAt(start + (if anEnabled () then opts.AutonegNs else opts.AutonegNs / 2L))

    let readyTimer = DeviceTimer(clock, fun () ->
        if patchReq then
            patchReady <- true
            if opts.Verbose then log "phy: MCU halted, patch RAM ready")

    let bmsr () =
        let mutable v = 0x7949                       // 100/10 FD/HD, ext status, preamble suppr., AN ability, ext caps
        if bmsrLinkLatch then v <- v ||| miiBmsrLink
        if anDone && anEnabled () then v <- v ||| miiBmsrAnComplete
        bmsrLinkLatch <- link
        uint16 v

    let patchWriteOk (what: string) =
        if not (patchReq && patchReady) then
            lint "phy-patch" (what + " written while the PHY MCU is not halted (no 0xB820 patch request / 0xB800 ready)")
        else
            // rtl8168h-2.fw and rtl8125b-2.fw unlock different SRAM slots.
            let addr, key = if opts.Is8168 then 0x8028, 0x6201us else phyPatchKeyAddr, uint16 phyPatchKey
            if sramWord addr <> key then lint "phy-patch" $"{what} written without the patch key at SRAM 0x{addr:x4}"

    let rec writeOcp (a: int) (v: uint16) =
        match a with
        | x when x = phyOcpBmcr ->
            if int v &&& (1 <<< miiBmcrResetBit) <> 0 then
                // soft reset: BMCR back to defaults (self clearing), AN restarts after reset
                let keep = int v &&& miiBmcrPowerDown
                set phyOcpBmcr (uint16 (miiBmcrAnEnable ||| miiBmcrSpeed1000 ||| keep))
                resetUntil <- clock.NowNs() + opts.PhyResetNs
                restartLink ()
            else
                let old = get phyOcpBmcr
                set phyOcpBmcr (v &&& ~~~(uint16 miiBmcrAnRestart))
                let changed = (old ^^^ v) &&& uint16 (miiBmcrPowerDown ||| miiBmcrAnEnable ||| miiBmcrLoopback ||| miiBmcrSpeed100 ||| miiBmcrSpeed1000 ||| miiBmcrFullDuplex ||| miiBmcrIsolate)
                if int v &&& miiBmcrAnRestart <> 0 || changed <> 0us then
                    restartLink ()
        | x when x = phyOcpBmsr || x = phyOcpId1 || x = phyOcpId2 || x = phyOcpAnlpar || x = phyOcpAner
                 || x = phyOcpGbsr || x = phyOcpEstatus || x = phyOcpPhysr || x = phyOcp10gbtStat
                 || x = phyOcpEeeLpAble || x = phyOcpEeeLpAble2 || x = phyOcpPmaSpeed || x = phyOcpEeeAble
                 || x = phyOcpEeeAble2 || x = phyOcpTsRr || x = phyOcpPatchReady -> ()   // read-only
        | x when opts.Is8168 && (x = phyOcp10gbtCtrl || x = phyOcpEeeAdv2) -> ()
        | x when x = phyOcpMmdCtrl || x = phyOcpMmdData -> ()   // no C22 MMD access on the internal PHY
        | x when x = phyOcpTsAlarm -> set x (v &&& 0xFFFCus)    // over-temperature alarm bits are W1C
        | x when x = phyOcpParamAddr -> paramAddr <- int v
        | x when x = phyOcpParamData ->
            if paramAddr >= 0xA000 then writeOcp paramAddr v       // MCU register window, no auto-increment
            else
                sramPut paramAddr v
                paramAddr <- (paramAddr + 2) &&& 0xFFFF
        | x when x = phyOcpSramAddr -> sramAddr <- int v
        | x when x = phyOcpSramData ->
            if patchReq && sramAddr >= 0x8600 && sramAddr < 0x8F00 then patchWriteOk "PHY SRAM code"
            sramPut sramAddr v
            sramAddr <- (sramAddr + 2) &&& 0xFFFF
        | x when x = phyOcpPatchReq ->
            let was = int (get x) &&& phyPatchReqBit <> 0
            let now' = int v &&& phyPatchReqBit <> 0
            set x v
            if now' && not was then
                patchReq <- true
                patchReady <- false
                restartLink ()
                readyTimer.ArmAt(clock.NowNs() + opts.PatchReadyNs)
            elif was && not now' then
                patchReq <- false
                patchReady <- false
                readyTimer.Cancel()
                if patchWrites > 0 then
                    patched <- true
                    patchCount <- patchCount + 1
                    log ($"""phy: MCU restarted with patch: {patchWrites} patch-RAM words in {patchRam.Count} slots, SRAM writes {sramWrites}""")
                    patchWrites <- 0
                restartLink ()
        | 0xA012 -> set 0xA012 v; patchRamPtr <- 0
        | 0xA014 ->
            patchWriteOk "PHY patch RAM (0xA014)"
            let bank = int (get 0xA016)
            patchRam.[(bank <<< 16) ||| (int (get 0xA012) + patchRamPtr)] <- v
            patchRamPtr <- patchRamPtr + 1
            patchWrites <- patchWrites + 1
        | x when x >= 0xA000 && x <= 0xA110 && x <> 0xA016 ->
            // MCU breakpoint registers (0xA000-0xA026, 0xA080-0xA090, 0xA100-0xA110)
            if patchReq then patchWriteOk ($"""PHY breakpoint 0x{x:x4}""")
            set x v
        | x when x = phyOcp10gbtCtrl || x = phyOcpAnar || x = phyOcpGbcr ->
            set x v    // takes effect at the next AN restart, as on real PHYs
        | x -> set x v

    let readOcp (a: int) : uint16 =
        match a with
        | x when x = phyOcpBmcr ->
            let v = get x
            if inReset () then v ||| uint16 (1 <<< miiBmcrResetBit) else v
        | x when x = phyOcpBmsr -> bmsr ()
        | x when x = phyOcpAnlpar ->
            if anDone && anEnabled () && cable then
                let lpPause = if opts.LinkPartnerPause then miiAnarPause ||| miiAnarAsym else 0
                let lp100 = if opts.LinkPartnerMbps >= 100 then miiAnar100Fd ||| miiAnar100Hd else 0
                let np = if opts.LinkPartnerMbps >= 1000 then 0x8000 else 0
                uint16 (0x4000 ||| np ||| lpPause ||| lp100 ||| miiAnar10Fd ||| miiAnar10Hd ||| 1)
            else 0us
        | x when x = phyOcpAner -> if anDone then 0x000Fus else 0x0004us
        | x when x = phyOcpGbsr ->
            let mutable v = 0
            if anDone && opts.LinkPartnerMbps >= 1000 then v <- v ||| miiGbsr1000Fd
            if link && speed >= 1000 then v <- v ||| miiGbsrLocalOk ||| miiGbsrRemoteOk
            if master then v <- v ||| miiGbsrMaster
            uint16 v
        | x when x = phyOcp10gbtStat ->
            let mutable v = 0
            if not opts.Is8168 && anDone && opts.LinkPartnerMbps >= 2500 then v <- v ||| an10gbtLp2500
            if link && speed = 2500 then v <- v ||| an10gbtLocOk ||| an10gbtRemOk
            if master && speed = 2500 then v <- v ||| an10gbtMaster
            uint16 v
        | x when x = phyOcpPhysr ->
            if not link then 0us
            else
                let sp =
                    match speed with
                    | 2500 -> 0x0210
                    | 1000 -> 0x0020
                    | 100 -> 0x0010
                    | _ -> 0
                uint16 (physrLink ||| sp ||| (if fullDuplex then physrDuplex else 0) ||| (if master then physrMaster else 0))
        | x when x = phyOcpEeeLpAble -> if anDone then lpEee else 0us
        | x when x = phyOcpEeeLpAble2 -> if anDone then lpEee2 else 0us
        | x when x = phyOcpMmdCtrl || x = phyOcpMmdData -> 0us
        | x when x = phyOcpParamAddr -> uint16 paramAddr
        | x when x = phyOcpParamData ->
            if paramAddr >= 0xA000 then get paramAddr else sramWord paramAddr
        | x when x = phyOcpSramAddr -> uint16 sramAddr
        | x when x = phyOcpSramData -> sramWord sramAddr
        | x when x = phyOcpPatchReady ->
            (get x &&& ~~~(uint16 phyPatchReadyBit)) ||| (if patchReady then uint16 phyPatchReadyBit else 0us)
        | x -> get x

    do powerOnDefaults ()

    member _.Link = link
    member _.Speed = speed
    member _.FullDuplex = fullDuplex
    member _.LinkUps = linkUps
    member _.Cable = cable
    member _.Patched = patched
    /// Patch version the loader records at SRAM 0x801E (written after the release)
    member _.PatchVersion = if patched then int (sramWord phyPatchVerAddr) else -1
    member _.PatchCount = patchCount
    member _.Loopback = loopback ()
    member _.PowerDown = powerDown ()
    /// Symmetric pause is resolved only at successful autonegotiation.
    member _.PauseResolved = pauseResolved

    /// Power-on: defaults (patch lost: it lives in volatile RAM), then AN starts.
    member _.PowerOn() =
        linkTimer.Cancel()
        readyTimer.Cancel()
        setLink false
        anDone <- false
        patched <- false
        patchVersion <- -1
        powerOnDefaults ()
        restartLink ()

    member _.SetCable(up: bool) =
        if up <> cable then
            cable <- up
            if up then restartLink ()
            elif not (loopback ()) then
                linkTimer.Cancel()
                anDone <- false
                setLink false

    member _.Read(addr: int) : uint16 = readOcp (addr &&& 0xFFFF)
    member _.Write(addr: int, v: uint16) = writeOcp (addr &&& 0xFFFF) v
