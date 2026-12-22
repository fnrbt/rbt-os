/// RTL8852AE MAC power-on / reset state machine, EFUSE/EEPROM map with
/// R_AX_EFUSE_CTRL indirect read/write, DMAC/CMAC enable sequencing,
/// H2C/C2H register mailboxes, and indirect MAC/BB/RF register banks.
namespace FakeRtw89

open System
open System.Collections.Generic

/// Coarse power/enable lifecycle state of the AX MAC.
type Rtw89MacState =
    | PoweredOff
    | SysPowerReady
    | MacEnabled
    | DmacEnabled
    | CmacEnabled
    | Fault of string

/// Callback invoked when the host triggers the H2C register mailbox.
type H2cRegHandler = uint32 * uint32 * uint32 * uint32 -> (uint32 * uint32 * uint32 * uint32) option

/// Physical OTP image format shared by Realtek AX chips.
module Rtw89Efuse =
    /// Packs a logical map into physical OTP bytes. Each 8-byte logical block with
    /// programmed data becomes a 2-byte header (block index, active-low word enables)
    /// followed by only its programmed 16-bit words. Erased (0xFFFF) words are omitted,
    /// and the first erased header byte terminates the image.
    let encode (logical: byte[]) : byte[] =
        let out = List<byte>()
        for blk in 0 .. logical.Length / 8 - 1 do
            let programmed w = logical.[blk * 8 + w * 2] <> 0xFFuy || logical.[blk * 8 + w * 2 + 1] <> 0xFFuy
            let words = [| for w in 0 .. 3 do if programmed w then w |]
            if words.Length > 0 then
                let disabled = words |> Array.fold (fun m w -> m &&& ~~~(1 <<< w)) 0xF
                out.Add(byte (0x30 ||| ((blk >>> 4) &&& 0xF)))
                out.Add(byte (((blk &&& 0xF) <<< 4) ||| disabled))
                for w in words do
                    out.Add logical.[blk * 8 + w * 2]
                    out.Add logical.[blk * 8 + w * 2 + 1]
        out.ToArray()

type Rtw89Mac() =
    // Physical OTP cells and the logical map they are provisioned from.
    let phyEfuse = Array.create<byte> Rtw89Regs.EFUSE_PHY_SPACE 0xFFuy
    let logEfuse = Array.create<byte> Rtw89Regs.EFUSE_LOG_SIZE 0xFFuy
    // Flat identity map: model-only view read by os/rtw89.fs, not real OTP layout.
    let efuseSize = 1024
    let efuse = Array.create<byte> efuseSize 0xFFuy
    let bbRegs = Dictionary<uint32, uint32>()
    let rfRegs = Dictionary<int * int, uint32>()
    let macIndRegs = Dictionary<uint32, uint32>()

    let defaultMac = [| 0x02uy; 0xE0uy; 0x4Cuy; 0x88uy; 0x52uy; 0xAEuy |] // locally administered

    let mutable state = PoweredOff
    let mutable sysIsoCtrl = 0x00000002u // isolated at reset
    let mutable sysFuncEn = 0us
    let mutable sysPwCtrl = 0x00000600u  // WLSUS + HPDN asserted
    let mutable sysClkCtrl = 0u
    let mutable platformEnable = 0u
    let mutable hciOptCtrl = 0u
    let mutable sysCfg1 = 0x00001000u    // chip ver 1 (B-cut style)
    let mutable sysCfg2 = 0x00000000u
    let mutable dmacFuncEn = 0u
    let mutable dmacClkEn = 0u
    let mutable cmacFuncEn = 0u
    let mutable efuseCtrl = Rtw89Regs.B_AX_EF_RDY
    let mutable efuseCtrl1 = 0u
    let mutable autoloadCfg = Rtw89Regs.B_AX_AUTOLOAD_OK
    let mutable macIndCtrl = 0u
    let mutable macIndData = 0u
    let mutable rfIndCtrl = 0u
    let mutable rfIndData = 0u

    let h2cReg = Array.zeroCreate<uint32> 4
    let c2hReg = Array.zeroCreate<uint32> 4
    let mutable h2cRegCtrl = 0u
    let mutable c2hRegCtrl = 0u

    let mutable onC2hRegReady: (unit -> unit) = fun () -> ()
    let mutable onH2cRegAck: (unit -> unit) = fun () -> ()
    let mutable h2cRegHandler: H2cRegHandler =
        fun (d0, d1, d2, d3) ->
            // Default echo/ACK: tag opcode in C2H with bit 31 set as ACK.
            Some (d0 ||| 0x80000000u, d1, d2, d3)

    /// (Re)provisions the WiFi OTP image, leaving the security-control bytes and the
    /// phycap calibration area above it untouched.
    let programPhysicalEfuse () =
        let image = Rtw89Efuse.encode logEfuse
        let first = Rtw89Regs.EFUSE_SEC_CTRL_SIZE
        let limit = Rtw89Regs.EFUSE_PHY_SIZE - Rtw89Regs.EFUSE_SEC_CTRL_SIZE
        if first + image.Length > limit then
            invalidOp $"EFUSE image of {image.Length} bytes does not fit in physical OTP"
        Array.Fill(phyEfuse, 0xFFuy, first, limit - first)
        Array.blit image 0 phyEfuse first image.Length

    let setMac (macAddr: byte[]) =
        for i in 0 .. 5 do
            efuse.[0x0A + i] <- macAddr.[i]
            efuse.[0x10 + i] <- macAddr.[i]
            logEfuse.[Rtw89Regs.EFUSE_LOG_MAC_PCIE + i] <- macAddr.[i]
        programPhysicalEfuse ()

    let wifiBankSelected () = (autoloadCfg &&& Rtw89Regs.B_AX_EF_CELL_SEL_MASK) = 0u

    let initDefaultEfuse (macAddr: byte[]) =
        Array.Fill(logEfuse, 0xFFuy)
        logEfuse.[Rtw89Regs.EFUSE_LOG_XTAL_K] <- 0x40uy   // mid-range crystal trim
        logEfuse.[Rtw89Regs.EFUSE_LOG_RFE_TYPE] <- 0x01uy // internal PA/LNA, 2 antennas
        Array.Fill(efuse, 0xFFuy)
        // RTL8852AE logical EEPROM header signature and identity.
        efuse.[0x00] <- 0x29uy
        efuse.[0x01] <- 0x81uy
        // VID = 0x10EC, DID = 0x8852
        Le.put16 efuse 0x02 (int Rtw89Regs.PCI_VENDOR_ID_REALTEK)
        Le.put16 efuse 0x04 (int Rtw89Regs.PCI_DEVICE_ID_RTL8852AE)
        // SVID = 0x10EC, SDID = 0x8852
        Le.put16 efuse 0x06 (int Rtw89Regs.PCI_VENDOR_ID_REALTEK)
        Le.put16 efuse 0x08 (int Rtw89Regs.PCI_DEVICE_ID_RTL8852AE)
        // Permanent MAC address at offset 0x0A..0x0F (and mirrored at 0x10..0x15 for convenience),
        // plus the physical OTP image.
        setMac macAddr
        // Board/chip metadata.
        efuse.[0x20] <- 0x52uy // 8852AE board tag
        efuse.[0x21] <- 0xAEuy
        efuse.[0x22] <- 0x02uy // 2T2R

    let updateState () =
        match state with
        | Fault _ -> ()
        | _ ->
            let sysReady =
                (sysPwCtrl &&& (Rtw89Regs.B_AX_RDY_SYSPWR ||| 0x00020000u)) <> 0u
                && (sysIsoCtrl &&& Rtw89Regs.B_AX_ISO_EB2CORE) = 0u
            let macOk =
                sysReady
                && (uint32 sysFuncEn &&& Rtw89Regs.B_AX_FEN_CPUEN) <> 0u
                && (platformEnable &&& Rtw89Regs.B_AX_PLATFORM_EN) <> 0u
            let dmacRequired =
                Rtw89Regs.B_AX_MAC_FUNC_EN
                ||| Rtw89Regs.B_AX_DMAC_FUNC_EN
                ||| Rtw89Regs.B_AX_MPDU_PROC_EN
            let dmacOk = macOk && (dmacFuncEn &&& dmacRequired) = dmacRequired
            let cmacRequired =
                Rtw89Regs.B_AX_CMAC_EN
                ||| Rtw89Regs.B_AX_CMAC_TXEN
                ||| Rtw89Regs.B_AX_CMAC_RXEN
            let cmacOk = dmacOk && (cmacFuncEn &&& cmacRequired) = cmacRequired

            state <-
                if cmacOk then CmacEnabled
                elif dmacOk then DmacEnabled
                elif macOk then MacEnabled
                elif sysReady then SysPowerReady
                else PoweredOff

    do
        initDefaultEfuse defaultMac

    member _.State = state
    member _.SetFault(reason: string) = state <- Fault reason
    member _.ClearFault() =
        state <- PoweredOff
        updateState ()

    member _.SetC2hRegCallback(cb: unit -> unit) = onC2hRegReady <- cb
    member _.SetH2cRegAckCallback(cb: unit -> unit) = onH2cRegAck <- cb
    member _.SetH2cRegHandler(handler: H2cRegHandler) = h2cRegHandler <- handler

    member _.SetMacAddress(macAddr: byte[]) =
        if macAddr.Length <> 6 then invalidArg "macAddr" "MAC address must be 6 bytes"
        setMac macAddr

    member _.GetMacAddress() = efuse.[0x0A .. 0x0F]

    member _.ReadEfuseByte(addr: int) =
        if addr < 0 || addr >= efuseSize then 0xFFuy else efuse.[addr]

    member _.WriteEfuseByte(addr: int, value: byte) =
        if addr >= 0 && addr < efuseSize then
            efuse.[addr] <- value

    member _.DumpEfuse() = Array.copy efuse

    member _.ReadBb(offset: uint32) =
        match bbRegs.TryGetValue offset with
        | true, v -> v
        | _ -> 0u

    member _.WriteBb(offset: uint32, value: uint32) =
        bbRegs.[offset] <- value

    member _.ReadRf(path: int, addr: int) =
        match rfRegs.TryGetValue((path, addr)) with
        | true, v -> v
        | _ -> 0u

    member _.WriteRf(path: int, addr: int, value: uint32) =
        rfRegs.[(path, addr)] <- value &&& 0xFFFFFu

    member _.Reset() =
        state <- PoweredOff
        sysIsoCtrl <- 0x00000002u
        sysFuncEn <- 0us
        sysPwCtrl <- 0x00000600u
        sysClkCtrl <- 0u
        platformEnable <- 0u
        hciOptCtrl <- 0u
        dmacFuncEn <- 0u
        dmacClkEn <- 0u
        cmacFuncEn <- 0u
        efuseCtrl <- Rtw89Regs.B_AX_EF_RDY
        efuseCtrl1 <- 0u
        autoloadCfg <- Rtw89Regs.B_AX_AUTOLOAD_OK
        macIndCtrl <- 0u
        macIndData <- 0u
        rfIndCtrl <- 0u
        rfIndData <- 0u
        Array.Clear h2cReg
        Array.Clear c2hReg
        h2cRegCtrl <- 0u
        c2hRegCtrl <- 0u
        bbRegs.Clear()
        rfRegs.Clear()
        macIndRegs.Clear()

    /// Handles reads for MAC/power/EFUSE/mailbox/BB/RF registers.
    /// Returns None if the offset belongs to another subsystem (PCI DMA / FW).
    member _.Read32(offset: uint32) : uint32 option =
        match offset with
        | Rtw89Regs.R_AX_SYS_ISO_CTRL -> Some sysIsoCtrl
        | Rtw89Regs.R_AX_SYS_FUNC_EN -> Some (uint32 sysFuncEn)
        | Rtw89Regs.R_AX_SYS_PW_CTRL -> Some sysPwCtrl
        | Rtw89Regs.R_AX_SYS_CLK_CTRL -> Some (sysClkCtrl ||| (Rtw89Regs.B_AX_AUTOLOAD_SUS <<< 16))
        | Rtw89Regs.R_AX_SYS_STATUS1 ->
            let s =
                match state with
                | PoweredOff -> 0u
                | SysPowerReady -> 1u
                | MacEnabled -> 2u
                | DmacEnabled -> 3u
                | CmacEnabled -> 4u
                | Fault _ -> 0xDEADu
            Some s
        | Rtw89Regs.R_AX_PLATFORM_ENABLE -> Some platformEnable
        | Rtw89Regs.R_AX_EFUSE_CTRL -> Some efuseCtrl
        | Rtw89Regs.R_AX_EFUSE_CTRL_1 -> Some efuseCtrl1
        | Rtw89Regs.R_AX_AUTOLOAD_CFG -> Some autoloadCfg
        | Rtw89Regs.R_AX_HCI_OPT_CTRL -> Some hciOptCtrl
        | Rtw89Regs.R_AX_SYS_CFG1 -> Some sysCfg1
        | Rtw89Regs.R_AX_SYS_CFG2 -> Some sysCfg2
        | Rtw89Regs.R_AX_DMAC_FUNC_EN -> Some dmacFuncEn
        | Rtw89Regs.R_AX_DMAC_CLK_EN -> Some dmacClkEn
        | Rtw89Regs.R_AX_WDE_INI_STATUS ->
            Some (if (dmacFuncEn &&& Rtw89Regs.B_AX_DLE_WDE_EN) <> 0u then Rtw89Regs.B_AX_DLE_MGN_INI_RDY else 0u)
        | Rtw89Regs.R_AX_PLE_INI_STATUS ->
            Some (if (dmacFuncEn &&& Rtw89Regs.B_AX_DLE_WDE_EN) <> 0u then Rtw89Regs.B_AX_DLE_MGN_INI_RDY else 0u)
        | Rtw89Regs.R_AX_CMAC_FUNC_EN -> Some cmacFuncEn
        | Rtw89Regs.R_AX_H2CREG_DATA0 -> Some h2cReg.[0]
        | Rtw89Regs.R_AX_H2CREG_DATA1 -> Some h2cReg.[1]
        | Rtw89Regs.R_AX_H2CREG_DATA2 -> Some h2cReg.[2]
        | Rtw89Regs.R_AX_H2CREG_DATA3 -> Some h2cReg.[3]
        | Rtw89Regs.R_AX_C2HREG_DATA0 -> Some c2hReg.[0]
        | Rtw89Regs.R_AX_C2HREG_DATA1 -> Some c2hReg.[1]
        | Rtw89Regs.R_AX_C2HREG_DATA2 -> Some c2hReg.[2]
        | Rtw89Regs.R_AX_C2HREG_DATA3 -> Some c2hReg.[3]
        | Rtw89Regs.R_AX_H2CREG_CTRL -> Some h2cRegCtrl
        | Rtw89Regs.R_AX_C2HREG_CTRL -> Some c2hRegCtrl
        | Rtw89Regs.R_AX_MAC_IND_CTRL -> Some macIndCtrl
        | Rtw89Regs.R_AX_MAC_IND_DATA -> Some macIndData
        | Rtw89Regs.R_AX_RF_IND_CTRL -> Some rfIndCtrl
        | Rtw89Regs.R_AX_RF_IND_DATA -> Some rfIndData
        | o when o >= Rtw89Regs.BB_REG_BASE && o <= Rtw89Regs.BB_REG_END ->
            match bbRegs.TryGetValue(o - Rtw89Regs.BB_REG_BASE) with
            | true, v -> Some v
            | _ -> Some 0u
        | _ -> None

    /// Handles writes for MAC/power/EFUSE/mailbox/BB/RF registers.
    /// Returns true if handled.
    member _.Write32(offset: uint32, value: uint32) : bool =
        match offset with
        | Rtw89Regs.R_AX_SYS_ISO_CTRL ->
            sysIsoCtrl <- value
            updateState ()
            true
        | Rtw89Regs.R_AX_SYS_FUNC_EN ->
            sysFuncEn <- uint16 (value &&& 0xFFFFu)
            updateState ()
            true
        | Rtw89Regs.R_AX_SYS_PW_CTRL ->
            sysPwCtrl <- value
            // Real RTL8852AE power-on sequence (rtw8852a_pwron) performs byte writes
            // to 0x0005/0x0006 without setting B_AX_SOP_WLFW (0x0004 BIT(0)):
            //   - clearing HPDN (0x0005 BIT(2)) asserts hardware B_AX_RDY_SYSPWR (0x0006 BIT(1))
            //   - setting B_AX_APFN_ONMAC (0x0005 BIT(0)) self-clears to 0 when done.
            // Legacy repo driver/tests write full 32-bit SOP_WLFW and expect 0x100 asserted.
            let isLegacyFullWrite = (value &&& Rtw89Regs.B_AX_SOP_WLFW) <> 0u
            if (value &&& Rtw89Regs.B_AX_APDM_HPDN) = 0u then
                if isLegacyFullWrite then
                    sysPwCtrl <-
                        (sysPwCtrl &&& ~~~Rtw89Regs.B_AX_AFSM_WLSUS_EN)
                        ||| Rtw89Regs.B_AX_RDY_SYSPWR
                        ||| Rtw89Regs.B_AX_XCLK_VLD
                        ||| 0x00020000u
                else
                    sysPwCtrl <-
                        (sysPwCtrl &&& ~~~(Rtw89Regs.B_AX_AFSM_WLSUS_EN ||| Rtw89Regs.B_AX_RDY_SYSPWR))
                        ||| Rtw89Regs.B_AX_XCLK_VLD
                        ||| 0x00020000u
            else
                sysPwCtrl <- sysPwCtrl &&& ~~~(Rtw89Regs.B_AX_RDY_SYSPWR ||| 0x00020000u)
            updateState ()
            true
        | Rtw89Regs.R_AX_SYS_CLK_CTRL ->
            // The autoload status in the high half is read-only.
            sysClkCtrl <- value &&& 0xFFFFu
            true
        | Rtw89Regs.R_AX_PLATFORM_ENABLE ->
            platformEnable <- value
            updateState ()
            true
        | Rtw89Regs.R_AX_EFUSE_CTRL ->
            let mode = int ((value &&& Rtw89Regs.B_AX_EF_MODE_SEL_MASK) >>> Rtw89Regs.B_AX_EF_MODE_SEL_SHIFT)
            let flat = (value &&& Rtw89Regs.B_AX_EF_FLAT_SEL_MASK) <> 0u
            let addr =
                if flat then int ((value &&& Rtw89Regs.B_AX_EF_ADDR_MASK) >>> Rtw89Regs.B_AX_EF_ADDR_SHIFT)
                else int ((value &&& Rtw89Regs.B_AX_EF_PHY_ADDR_MASK) >>> Rtw89Regs.B_AX_EF_PHY_ADDR_SHIFT)
            let data = byte (value &&& Rtw89Regs.B_AX_EF_DATA_MASK)
            match mode with
            | 0 ->
                // Read mode: driver writes addr with B_AX_EF_RDY=0, hardware fills data & sets B_AX_EF_RDY=1.
                let readVal =
                    if flat then (if addr < efuseSize then efuse.[addr] else 0xFFuy)
                    elif wifiBankSelected () then phyEfuse.[addr]
                    else 0xFFuy // BT bank is not programmed
                efuseCtrl <-
                    (value &&& ~~~(Rtw89Regs.B_AX_EF_DATA_MASK ||| Rtw89Regs.B_AX_EF_RDY))
                    ||| uint32 readVal
                    ||| Rtw89Regs.B_AX_EF_RDY
                    ||| Rtw89Regs.B_AX_EF_COMP_RESULT
            | 1 ->
                // Write mode.
                if flat then
                    (if addr < efuseSize then efuse.[addr] <- data)
                elif wifiBankSelected () then
                    phyEfuse.[addr] <- phyEfuse.[addr] &&& data // OTP bits only burn 1 -> 0
                efuseCtrl <- value ||| Rtw89Regs.B_AX_EF_RDY ||| Rtw89Regs.B_AX_EF_COMP_RESULT
            | _ ->
                // Autoload / reserved mode: report ready + autoload ok.
                efuseCtrl <- value ||| Rtw89Regs.B_AX_EF_RDY ||| Rtw89Regs.B_AX_EF_COMP_RESULT
                autoloadCfg <- Rtw89Regs.B_AX_AUTOLOAD_OK
            true
        | Rtw89Regs.R_AX_EFUSE_CTRL_1 ->
            efuseCtrl1 <- value
            true
        | Rtw89Regs.R_AX_AUTOLOAD_CFG ->
            autoloadCfg <- value ||| Rtw89Regs.B_AX_AUTOLOAD_OK
            true
        | Rtw89Regs.R_AX_HCI_OPT_CTRL ->
            hciOptCtrl <- value
            true
        | Rtw89Regs.R_AX_DMAC_FUNC_EN ->
            dmacFuncEn <- value
            updateState ()
            true
        | Rtw89Regs.R_AX_DMAC_CLK_EN ->
            dmacClkEn <- value
            true
        | Rtw89Regs.R_AX_CMAC_FUNC_EN ->
            cmacFuncEn <- value
            updateState ()
            true
        | Rtw89Regs.R_AX_H2CREG_DATA0 -> h2cReg.[0] <- value; true
        | Rtw89Regs.R_AX_H2CREG_DATA1 -> h2cReg.[1] <- value; true
        | Rtw89Regs.R_AX_H2CREG_DATA2 -> h2cReg.[2] <- value; true
        | Rtw89Regs.R_AX_H2CREG_DATA3 -> h2cReg.[3] <- value; true
        | Rtw89Regs.R_AX_C2HREG_DATA0 -> c2hReg.[0] <- value; true
        | Rtw89Regs.R_AX_C2HREG_DATA1 -> c2hReg.[1] <- value; true
        | Rtw89Regs.R_AX_C2HREG_DATA2 -> c2hReg.[2] <- value; true
        | Rtw89Regs.R_AX_C2HREG_DATA3 -> c2hReg.[3] <- value; true
        | Rtw89Regs.R_AX_H2CREG_CTRL ->
            if (value &&& Rtw89Regs.B_AX_H2CREG_TRIGGER) <> 0u then
                // Consume immediately and invoke mailbox handler.
                h2cRegCtrl <- 0u
                onH2cRegAck ()
                match h2cRegHandler (h2cReg.[0], h2cReg.[1], h2cReg.[2], h2cReg.[3]) with
                | Some (r0, r1, r2, r3) ->
                    c2hReg.[0] <- r0
                    c2hReg.[1] <- r1
                    c2hReg.[2] <- r2
                    c2hReg.[3] <- r3
                    c2hRegCtrl <- Rtw89Regs.B_AX_C2HREG_TRIGGER
                    onC2hRegReady ()
                | None -> ()
            else
                h2cRegCtrl <- value
            true
        | Rtw89Regs.R_AX_C2HREG_CTRL ->
            // Host clears B_AX_C2HREG_TRIGGER (W1C or direct clear) after reading C2HREG_DATA*.
            if (value &&& Rtw89Regs.B_AX_C2HREG_TRIGGER) <> 0u then
                c2hRegCtrl <- c2hRegCtrl &&& ~~~Rtw89Regs.B_AX_C2HREG_TRIGGER
            else
                c2hRegCtrl <- 0u
            true
        | Rtw89Regs.R_AX_MAC_IND_CTRL ->
            let isWrite = (value &&& 0x80000000u) <> 0u
            let addr = value &&& 0x0000FFFFu
            if isWrite then
                macIndRegs.[addr] <- macIndData
            else
                macIndData <-
                    match macIndRegs.TryGetValue addr with
                    | true, v -> v
                    | _ -> 0u
            macIndCtrl <- value &&& 0x7FFFFFFFu
            true
        | Rtw89Regs.R_AX_MAC_IND_DATA ->
            macIndData <- value
            true
        | Rtw89Regs.R_AX_RF_IND_CTRL ->
            let path = int ((value >>> 20) &&& 0xFu)
            let addr = int ((value >>> 8) &&& 0xFFFu)
            let isWrite = (value &&& 0x2u) <> 0u
            if isWrite then
                rfRegs.[(path, addr)] <- rfIndData &&& 0xFFFFFu
            else
                rfIndData <-
                    match rfRegs.TryGetValue((path, addr)) with
                    | true, v -> v
                    | _ -> 0u
            // Self-clear busy/go bit 0.
            rfIndCtrl <- value &&& ~~~1u
            true
        | Rtw89Regs.R_AX_RF_IND_DATA ->
            rfIndData <- value &&& 0xFFFFFu
            true
        | o when o >= Rtw89Regs.BB_REG_BASE && o <= Rtw89Regs.BB_REG_END ->
            bbRegs.[o - Rtw89Regs.BB_REG_BASE] <- value
            true
        | _ -> false
