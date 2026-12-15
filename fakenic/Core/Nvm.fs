/// NVM: the flash image and the shadow RAM the MAC serves through EERD /
/// SRWR.  On power-up the shadow RAM is loaded from flash; SRWR writes the
/// shadow RAM; EECD.FLUPD commits the shadow RAM to flash.
namespace FakeNic

open IgcRegs

type Nvm(opts: NicOptions, mac: byte[]) =
    /// EECD.SIZE_EX (bits 14:11): word size = 2^(SIZE_EX + 6) = 4096 words (8 KiB shadow RAM).
    static member SizeEx = 6
    static member Words = 1 <<< (Nvm.SizeEx + nvmWordSizeBaseShift)
    member val Flash : uint16[] = Array.zeroCreate Nvm.Words with get, set
    member val Shadow : uint16[] = Array.zeroCreate Nvm.Words with get, set
    member val FlashUpdates = 0 with get, set

    /// Factory image: MAC, IDs, init control words, version words, checksum.
    member this.Build() =
        let w = Array.create Nvm.Words 0xFFFFus
        for i in 0 .. 0x3F do w.[i] <- 0us
        w.[0] <- uint16 mac.[0] ||| (uint16 mac.[1] <<< 8)
        w.[1] <- uint16 mac.[2] ||| (uint16 mac.[3] <<< 8)
        w.[2] <- uint16 mac.[4] ||| (uint16 mac.[5] <<< 8)
        w.[nvmWordDevStarter] <- 0x2017us              // NVM image version 2.17 (ethtool -i "2017:888d")
        w.[0x0A] <- 0x4A0Bus                            // Initialization Control Word 1
        w.[0x0B] <- uint16 opts.SubsysDevice            // Subsystem ID
        w.[0x0C] <- uint16 opts.SubsysVendor            // Subsystem Vendor ID
        w.[0x0D] <- uint16 opts.DeviceId                // Device ID
        w.[0x0E] <- uint16 igcPciVendor                 // Vendor ID
        w.[0x0F] <- 0x1003us                            // Initialization Control Word 2
        w.[0x42] <- 0x888Dus                            // ETrack ID low
        w.[0x43] <- 0x8000us                            // ETrack ID high
        let mutable sum = 0
        for i in 0 .. nvmWordChecksum - 1 do sum <- sum + int w.[i]
        w.[nvmWordChecksum] <- uint16 ((nvmSum - sum) &&& 0xFFFF)
        if opts.BadChecksum then w.[nvmWordChecksum] <- w.[nvmWordChecksum] ^^^ 0x5555us
        this.Flash <- w
        this.Shadow <- Array.copy w

    /// Power-up: shadow RAM reloaded from flash.
    member this.Reload() = this.Shadow <- Array.copy this.Flash
    member this.CommitShadow() =
        this.Flash <- Array.copy this.Shadow
        this.FlashUpdates <- this.FlashUpdates + 1
    member this.MacFromShadow() =
        let s = this.Shadow
        [| byte s.[0]; byte (s.[0] >>> 8); byte s.[1]; byte (s.[1] >>> 8); byte s.[2]; byte (s.[2] >>> 8) |]
