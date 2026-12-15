/// The internal GPY211 2.5GBASE-T PHY of the I225/I226, reached through MDIC
/// (clause 22) and clause-45 MMDs through the MMD access registers 13/14.
/// Models autonegotiation against a simulated link partner, latching-low
/// link status, power down, PHY loopback and both PHY resets.
namespace FakeNic

open System.Collections.Generic
open IgcRegs

type Gpy211(clock: IDeviceClock, opts: NicOptions, log: string -> unit, onLinkChange: unit -> unit) =
    let regs = Array.zeroCreate<uint16> 32
    let mmd = Dictionary<int, uint16>()
    let mutable mmdDev = 0
    let mutable mmdFunc = 0
    let mmdAddr = Array.zeroCreate<int> 32
    let mutable hwReset = false
    let mutable cable = opts.Cable
    let mutable link = false
    let mutable anDone = false
    let mutable bmsrLinkLatch = false
    let mutable speed = 0
    let mutable fullDuplex = false
    let mutable linkUps = 0
    let mutable pause = (false, false)   // (lp pause, lp asym)

    let mmdKey dev reg = (dev <<< 16) ||| (reg &&& 0xFFFF)
    let mmdGet dev reg = match mmd.TryGetValue(mmdKey dev reg) with | true, v -> v | _ -> 0us
    let mmdSet dev reg v = mmd.[mmdKey dev reg] <- v

    let defaults () =
        Array.fill regs 0 32 0us
        mmd.Clear()
        regs.[phyBmcr] <- uint16 (bmcrAnEnable ||| bmcrFullDuplex ||| bmcrSpeed1000)
        regs.[phyId1] <- 0x67C9us                    // MaxLinear (Intel/Lantiq) OUI
        regs.[phyId2] <- 0xDC00us                    // GPY2xx, revision 0
        regs.[phyAnar] <- uint16 (anar10Hd ||| anar10Fd ||| anar100Hd ||| anar100Fd ||| 1)
        regs.[phyGbcr] <- uint16 gbcr1000Fd
        regs.[phyGbesr] <- 0x3000us                  // 1000BASE-T FD/HD capable
        regs.[phyGphyVersion] <- 0x888Dus             // gPHY firmware version (ethtool -i "2017:888d")
        mmdSet mmdAn mmdAnMgbtCtrl (uint16 mgbtCtrl2500Fd)
        mmdSet mmdAn mmdAnEeeAdv 0x0006us             // EEE 100TX + 1000T
        mmdSet mmdAn mmdAnEeeAdv2 0x0001us            // EEE 2.5GT
        mmdSet 1 0 0x2040us                           // PMA control 1
        mmdSet 1 0x15 0x00C0us                        // PMA extended: 2.5G/5G ability present
        mmdSet 3 0 0x2040us                           // PCS control 1
        mmdSet 7 0 0x3000us                           // AN control: enable + restart-capable
        mmdDev <- 0
        mmdFunc <- 0
        Array.fill mmdAddr 0 32 0

    let powerDown () = int regs.[phyBmcr] &&& bmcrPowerDown <> 0
    let loopback () = int regs.[phyBmcr] &&& bmcrLoopback <> 0
    let anEnabled () = int regs.[phyBmcr] &&& bmcrAnEnable <> 0

    /// Highest common speed/duplex between our advertisement and the partner.
    let resolve () =
        let lp = opts.LinkPartnerMbps
        let anar = int regs.[phyAnar]
        let adv2500 = int (mmdGet mmdAn mmdAnMgbtCtrl) &&& mgbtCtrl2500Fd <> 0
        let adv1000 = int regs.[phyGbcr] &&& gbcr1000Fd <> 0
        if adv2500 && lp >= 2500 then Some(2500, true)
        elif adv1000 && lp >= 1000 then Some(1000, true)
        elif anar &&& anar100Fd <> 0 && lp >= 100 then Some(100, true)
        elif anar &&& anar100Hd <> 0 && lp >= 100 then Some(100, false)
        elif anar &&& anar10Fd <> 0 then Some(10, true)
        elif anar &&& anar10Hd <> 0 then Some(10, false)
        else None

    let setLink (up: bool) =
        if up <> link then
            link <- up
            if not up then
                bmsrLinkLatch <- false
                anDone <- false
                speed <- 0
            else linkUps <- linkUps + 1
            if opts.Verbose then log ($"""phy: link {(if up then "up" else "down")} {speed} Mb/s {(if fullDuplex then "FD" else "HD")}""")
            onLinkChange ()

    let linkTimer = DeviceTimer(clock, fun () ->
        if loopback () then
            speed <-
                if int regs.[phyBmcr] &&& bmcrSpeed1000 <> 0 then 1000
                elif int regs.[phyBmcr] &&& bmcrSpeed100 <> 0 then 100
                else 10
            fullDuplex <- true
            setLink true
        elif anEnabled () then
            match resolve () with
            | Some(s, fd) ->
                speed <- s
                fullDuplex <- fd
                anDone <- true
                pause <- (opts.LinkPartnerPause, opts.LinkPartnerPause)
                setLink true
            | None -> anDone <- true        // AN completed without a common mode: no link
        else
            let sp = if int regs.[phyBmcr] &&& bmcrSpeed1000 <> 0 then 1000
                     elif int regs.[phyBmcr] &&& bmcrSpeed100 <> 0 then 100 else 10
            // A forced PHY only links at 10/100 (parallel detection) with an AN partner.
            if sp <= 100 && sp <= opts.LinkPartnerMbps then
                speed <- sp
                fullDuplex <- false          // parallel detection resolves half duplex
                setLink true)

    /// (Re)start link acquisition: drop the link and schedule link-up.
    let restartLink () =
        setLink false
        anDone <- false
        linkTimer.Cancel()
        if not hwReset && not (powerDown ()) then
            if loopback () then linkTimer.ArmAt(clock.NowNs() + 10_000L)
            elif cable then
                let t = if anEnabled () then opts.AutonegNs else opts.AutonegNs / 2L
                linkTimer.ArmAt(clock.NowNs() + t)

    let bmsr () =
        let mutable v = 0x7949                       // 100/10 FD/HD, ext status, preamble suppr., AN ability, ext caps
        if bmsrLinkLatch then v <- v ||| bmsrLinkStatus
        if anDone && anEnabled () then v <- v ||| bmsrAnComplete
        bmsrLinkLatch <- link                        // latching low: re-arm on read
        uint16 v

    do defaults ()

    member _.Link = link
    member _.Speed = speed
    member _.FullDuplex = fullDuplex
    member _.Loopback = loopback ()
    member _.LinkUps = linkUps
    member _.InHwReset = hwReset
    member _.Cable = cable
    member _.LinkPartnerPause = fst pause

    /// Power-on: defaults, then autonegotiation starts by itself.
    member _.PowerOn() =
        defaults ()
        restartLink ()

    /// CTRL.PHY_RST: assert holds the PHY in reset (link down, MDIO dead);
    /// deassert reloads defaults and restarts autonegotiation.
    member _.SetHwReset(asserted: bool) =
        if asserted && not hwReset then
            hwReset <- true
            linkTimer.Cancel()
            setLink false
        elif not asserted && hwReset then
            hwReset <- false
            defaults ()
            restartLink ()

    member _.SetCable(up: bool) =
        if up <> cable then
            cable <- up
            if up then restartLink ()
            elif not (loopback ()) then
                linkTimer.Cancel()
                setLink false

    member this.Read(reg: int) : uint16 option =
        if hwReset then None
        else
            match reg with
            | 0x01 -> Some(bmsr ())
            | 0x05 ->
                // Link partner base page: ack + NP + 10/100 + PAUSE/ASM_DIR.
                if anDone && anEnabled () then
                    let lpPause = if opts.LinkPartnerPause then anarPause ||| anarAsmDir else 0
                    let lp100 = if opts.LinkPartnerMbps >= 100 then anar100Fd ||| anar100Hd else 0
                    Some(uint16 (0xC000 ||| lpPause ||| lp100 ||| anar10Fd ||| anar10Hd ||| 1))
                else Some 0us
            | 0x06 -> Some(if anDone then 0x000Fus else 0x0004us)   // ANER: LP AN able, NP able
            | 0x0A ->
                let mutable v = 0
                if anDone && opts.LinkPartnerMbps >= 1000 then v <- v ||| gbsrLp1000Fd
                if link && speed >= 1000 then v <- v ||| gbsrLocalRxOk ||| gbsrRemoteRxOk
                Some(uint16 v)
            | 0x0D -> Some(uint16 ((mmdFunc <<< 14) ||| mmdDev))
            | 0x0E ->
                if mmdFunc = 0 then Some(uint16 mmdAddr.[mmdDev])
                else
                    let a = mmdAddr.[mmdDev]
                    if mmdFunc >= 2 then mmdAddr.[mmdDev] <- (a + 1) &&& 0xFFFF
                    Some(this.MmdRead(mmdDev, a))
            | r -> Some regs.[r &&& 31]

    member this.MmdRead(dev: int, reg: int) : uint16 =
        match dev, reg with
        | 7, 1 -> uint16 (0x0008 ||| (if anDone then 0x0020 else 0) ||| (if link then 0x0004 else 0))
        | 7, r when r = mmdAnMgbtStat ->
            let mutable v = 0
            if anDone && opts.LinkPartnerMbps >= 2500 then v <- v ||| mgbtStatLp2500
            if link && speed = 2500 then v <- v ||| 0x3000      // local/remote receiver status OK
            uint16 v
        | 7, r when r = mmdAnEeeLpAdv ->
            if anDone && opts.LinkPartnerEee then 0x0006us else 0us
        | 7, r when r = mmdAnEeeLpAdv2 ->
            if anDone && opts.LinkPartnerEee && opts.LinkPartnerMbps >= 2500 then 0x0001us else 0us
        | 1, 1 | 3, 1 -> uint16 (if link then 0x0004 else 0)      // PMA/PCS status 1: receive link
        | _ -> mmdGet dev reg

    member this.MmdWrite(dev: int, reg: int, v: uint16) =
        match dev, reg with
        | 7, 0 ->
            mmdSet 7 0 (v &&& ~~~0x0200us)
            if int v &&& 0x0200 <> 0 then restartLink ()
        | _ -> mmdSet dev reg v

    /// Returns false when the PHY does not answer (held in reset).
    member this.Write(reg: int, v: uint16) : bool =
        if hwReset then false
        else
            match reg with
            | 0x00 ->
                let old = regs.[0]
                if (int v >>> bmcrResetBit) &&& 1 = 1 then
                    // Software reset: defaults (self-clearing), then AN restarts.
                    defaults ()
                    restartLink ()
                else
                    regs.[0] <- v &&& ~~~(uint16 bmcrAnRestart)
                    let changed = (old ^^^ v) &&& uint16 (bmcrPowerDown ||| bmcrAnEnable ||| bmcrLoopback ||| bmcrSpeed100 ||| bmcrSpeed1000 ||| bmcrFullDuplex)
                    if int v &&& bmcrAnRestart <> 0 || changed <> 0us then
                        if powerDown () then
                            linkTimer.Cancel()
                            setLink false
                        else restartLink ()
                true
            | 0x01 | 0x02 | 0x03 | 0x05 | 0x06 | 0x0A | 0x0F | 0x1E -> true   // read-only
            | 0x0D ->
                mmdFunc <- (int v >>> 14) &&& 3
                mmdDev <- int v &&& 0x1F
                true
            | 0x0E ->
                if mmdFunc = 0 then mmdAddr.[mmdDev] <- int v
                else
                    let a = mmdAddr.[mmdDev]
                    this.MmdWrite(mmdDev, a, v)
                    if mmdFunc >= 2 then mmdAddr.[mmdDev] <- (a + 1) &&& 0xFFFF
                true
            | r ->
                regs.[r &&& 31] <- v
                true
