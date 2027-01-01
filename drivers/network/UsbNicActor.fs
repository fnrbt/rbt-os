module Actor

open UsbNicWire

// On-demand Pure-PIC v4 driver actor for USB Ethernet NICs:
//   - Realtek RTL8152 / RTL8153 / RTL8156 (0bda:8152, 0bda:8153, 0bda:8156)
//   - USB CDC-NCM (class 0x02, subclass 0x0D)
// Compiles alongside drivers/network/usb_r8152.fs and drivers/network/usb_cdc_ncm.fs
// with zero kernel prelude and zero ambient hardware access.
let create () =
    let mutable activeChip : UsbR8152.ChipInfo option = None
    let mutable ncmBuf : byte[] = [||]
    let mutable ncmLen = 0
    let mutable ncmPos = 0
    let macScratch = Array.zeroCreate<byte> 6
    let familyCode (fam: UsbR8152.ChipFamily) : int =
        match fam with
        | UsbR8152.ChipRtl8152B -> 1
        | UsbR8152.ChipRtl8153 | UsbR8152.ChipRtl8153B | UsbR8152.ChipRtl8153C -> 2
        | UsbR8152.ChipRtl8156 | UsbR8152.ChipRtl8156B -> 3
    fun word ->
        let op = operation word
        let v = body word
        let mutable reply = 0L
        if op = opClassify then
            let vid = int (v &&& 0xFFFFL)
            let pid = int ((v >>> 16) &&& 0xFFFFL)
            let cls = int ((v >>> 32) &&& 0xFFL)
            let sub = int ((v >>> 40) &&& 0xFFL)
            let proto = int ((v >>> 48) &&& 0xFFL)
            if vid = int UsbR8152.VENDOR_REALTEK &&
               (pid = int UsbR8152.PID_RTL8152 || pid = int UsbR8152.PID_RTL8153 || pid = int UsbR8152.PID_RTL8156) then
                reply <- int64 kindR8152
            elif cls = int UsbCdcNcm.CDC_COMM_CLASS && sub = int UsbCdcNcm.CDC_SUBCLASS_NCM && proto = cdcProtoNcm then
                reply <- int64 kindCdcNcm
            else
                reply <- int64 kindNone
        elif op = opIdentifyR8152 then
            let tcr0 = uint32 (v &&& 0xFFFFFFFFL)
            match UsbR8152.identifyChip tcr0 with
            | UsbR8152.R8152Ok chip ->
                activeChip <- Some chip
                reply <- chipReply (familyCode chip.Family) chip.MaxMtu chip.MaxRxAgg
            | UsbR8152.R8152Err _ ->
                activeChip <- None
                reply <- 0L
        elif op = opDecodePhy then
            match activeChip with
            | Some chip ->
                let status16 = uint16 (v &&& 0xFFFFL)
                match UsbR8152.decodePhyStatus chip status16 with
                | UsbR8152.R8152Ok st ->
                    reply <- phyReply st.LinkUp st.FullDuplex st.SpeedMbps
                | UsbR8152.R8152Err _ -> reply <- 0L
            | None -> reply <- 0L
        elif op = opCheckMac then
            macScratch.[0] <- byte (v &&& 0xFFL)
            macScratch.[1] <- byte ((v >>> 8) &&& 0xFFL)
            macScratch.[2] <- byte ((v >>> 16) &&& 0xFFL)
            macScratch.[3] <- byte ((v >>> 24) &&& 0xFFL)
            macScratch.[4] <- byte ((v >>> 32) &&& 0xFFL)
            macScratch.[5] <- byte ((v >>> 40) &&& 0xFFL)
            if UsbR8152.isValidMac macScratch then reply <- 1L
        elif op = opNcmDescBegin then
            let total = int (v &&& 0xFFFFL)
            if total > 0 && total <= 4080 then
                ncmBuf <- Array.zeroCreate<byte> total
                ncmLen <- total
                ncmPos <- 0
                reply <- 1L
            else
                ncmBuf <- [||]
                ncmLen <- 0
                ncmPos <- 0
        elif op = opNcmDescWord then
            let count = int ((v >>> 32) &&& 0xFFL)
            if count >= 1 && count <= 4 && ncmPos + count <= ncmLen then
                let mutable i = 0
                while i < count do
                    ncmBuf.[ncmPos + i] <- byte ((v >>> (i * 8)) &&& 0xFFL)
                    i <- i + 1
                ncmPos <- ncmPos + count
                reply <- 1L
        elif op = opNcmDescFinish then
            if ncmLen > 0 && ncmPos = ncmLen then
                match UsbCdcNcm.parseConfigurationDescriptor ncmBuf with
                | UsbCdcNcm.NcmOk desc ->
                    reply <-
                        ncmReply
                            (int desc.ControlInterface.Number)
                            (int desc.DataInterface.Number)
                            (int desc.BulkInEp.Address)
                            (int desc.BulkOutEp.Address)
                | UsbCdcNcm.NcmErr _ -> reply <- 0L
            ncmBuf <- [||]
            ncmLen <- 0
            ncmPos <- 0
        message op reply
