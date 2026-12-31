// Unit test suite for ARM64 EL2 hardware hypervisor (os/arch/arm64/el2_hv.fs):
//   - 4 KiB (QEMU virt / Pi 5 / RK3588) AND 16 KiB (Apple Silicon M1-M3) Stage-2 MMU
//   - VTCR_EL2 / VTTBR_EL2 / S2AP / XN / MemAttr / L2 block split / unmap / VMID pool
//   - ESR_EL2 exit decode (Data Abort + HPFAR/FAR IPA, Instruction Abort, HVC/SMC, WFI/WFE, Sysreg)
//   - vGICv3 GICD + GICR MMIO & ICH_LR0..3_EL2 hardware injection
//   - vAIC Apple Silicon M1-M3 virtual interrupt hook
//   - vPL011 UART MMIO + AMBA PrimeCell IDs + line buffering
//   - PSCI v1.0 & SMCCC v1.1
//   - GuestFdt builder validated with ArmPlatform FDT parser
//
// Run: dotnet fsi --define:HOST_TEST scripts/test_arm64_el2_hv.fsx

#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/platform.fs" "../os/arch/arm64/FdtRanges.fs" "../os/arch/arm64/hal.fs" "../os/arch/arm64/hw.fs" "../os/arch/arm64/el2_hv.fs"

open System
open HostLayer
open ArchHv

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected=%A actual=%A)" name expected actual

let alloc4K () : uint64 = uint64 (HostMem.allocPhys 4096L)
let alloc16K () : uint64 =
    // Allocate 4 contiguous 4 KiB pages aligned to 16 KiB in HostMem
    let mutable p = uint64 (HostMem.allocPhys 16384L)
    while (p &&& 0x3FFFUL) <> 0UL do
        let _ = HostMem.allocPhys 4096L
        p <- uint64 (HostMem.allocPhys 16384L)
    p

// ---- 1. Stage-2 4 KiB Granule Tests (QEMU virt / Pi 5 / RK3588) ------------
HostMem.reset ()

checkEq "4K pageSize" 4096UL (S2Mmu.pageSize S2Mmu.Granule4K)
checkEq "4K l2BlockSize" 0x200000UL (S2Mmu.l2BlockSize S2Mmu.Granule4K)
checkEq "4K startLevel 39-bit" 1 (S2Mmu.startLevel S2Mmu.Granule4K 39)
checkEq "4K startLevel 48-bit" 0 (S2Mmu.startLevel S2Mmu.Granule4K 48)
checkEq "4K startLevel 30-bit" 2 (S2Mmu.startLevel S2Mmu.Granule4K 30)

let vtcr4k = S2Mmu.encodeVtcr S2Mmu.Granule4K 39 2UL false
checkEq "VTCR 4K T0SZ=25" 25UL (vtcr4k &&& 0x3FUL)
checkEq "VTCR 4K SL0=1 (L1)" 1UL ((vtcr4k >>> 6) &&& 3UL)
checkEq "VTCR 4K IRGN0=WBWA" 1UL ((vtcr4k >>> 8) &&& 3UL)
checkEq "VTCR 4K ORGN0=WBWA" 1UL ((vtcr4k >>> 10) &&& 3UL)
checkEq "VTCR 4K SH0=ISH" 3UL ((vtcr4k >>> 12) &&& 3UL)
checkEq "VTCR 4K TG0=4K(0)" 0UL ((vtcr4k >>> 14) &&& 3UL)
checkEq "VTCR 4K PS=40b(2)" 2UL ((vtcr4k >>> 16) &&& 7UL)
checkEq "VTCR 4K RES1 bit 31" 1UL ((vtcr4k >>> 31) &&& 1UL)

let vttbr1 = S2Mmu.encodeVttbr 7 0x41234000UL false
checkEq "VTTBR VMID=7" 7UL ((vttbr1 >>> 48) &&& 0xFFUL)
checkEq "VTTBR root PA" 0x41234000UL (vttbr1 &&& 0x0000FFFFFFFFFFFFUL)

let root4k = alloc4K ()
let ramHpa0 = 0x50000000UL
let blkDesc4k = S2Mmu.leafRamBlockL2 ramHpa0 true true S2Mmu.Granule4K
check "4K mapBlockL2 0x40000000 -> 0x50000000"
    (S2Mmu.mapBlockL2 S2Mmu.Granule4K 39 root4k 0x40000000UL ramHpa0 blkDesc4k alloc4K)

let struct (f0, h0, d0, l0) = S2Mmu.walk S2Mmu.Granule4K 39 root4k 0x40123456UL
check "4K walk inside 2M block found" f0
checkEq "4K walk 2M block HPA" 0x50123456UL h0
checkEq "4K walk 2M block level" 2 l0
checkEq "4K walk 2M block MemAttr=WB" S2Mmu.MemAttrNormalWB ((d0 >>> 2) &&& 0xFUL)
checkEq "4K walk 2M block S2AP=RW" S2Mmu.S2ApRW ((d0 >>> 6) &&& 3UL)
checkEq "4K walk 2M block XN=0" 0UL ((d0 >>> 54) &&& 1UL)

// Unmapped IPA must NOT translate (strict isolation!)
let struct (fUnmap, _, _, _) = S2Mmu.walk S2Mmu.Granule4K 39 root4k 0x40200000UL
check "4K unmapped host PA 0x40200000 isolated" (not fUnmap)
let struct (fMmio, _, _, _) = S2Mmu.walk S2Mmu.Granule4K 39 root4k 0x09000000UL
check "4K unmapped PL011 traps to EL2" (not fMmio)

// Split 2 MiB block by remapping one 4 KiB page inside it as Read-Only + XN!
let roHpa = 0x60004000UL
let roDesc = S2Mmu.leafRamPage roHpa false false S2Mmu.Granule4K
check "4K split 2M block via mapPage RO+XN"
    (S2Mmu.mapPage S2Mmu.Granule4K 39 root4k 0x40004000UL roHpa roDesc alloc4K)
let struct (fSplit, hSplit, dSplit, lSplit) = S2Mmu.walk S2Mmu.Granule4K 39 root4k 0x40004123UL
check "4K split target found" fSplit
checkEq "4K split target HPA" 0x60004123UL hSplit
checkEq "4K split target level=3" 3 lSplit
checkEq "4K split target S2AP=RO" S2Mmu.S2ApRO ((dSplit >>> 6) &&& 3UL)
checkEq "4K split target XN=1" 1UL ((dSplit >>> 54) &&& 1UL)

// Neighboring page inside split block must keep original HPA + RWX!
let struct (fNbr, hNbr, dNbr, lNbr) = S2Mmu.walk S2Mmu.Granule4K 39 root4k 0x40005000UL
check "4K split neighbor preserved" fNbr
checkEq "4K split neighbor HPA" 0x50005000UL hNbr
checkEq "4K split neighbor level=3" 3 lNbr
checkEq "4K split neighbor S2AP=RW" S2Mmu.S2ApRW ((dNbr >>> 6) &&& 3UL)

// Device MMIO leaf attributes (Device-nGnRE, OSH, RW, XN=1)
let devDesc = S2Mmu.leafDevicePage 0x0A000000UL S2Mmu.Granule4K
check "4K mapPage Device-nGnRE" (S2Mmu.mapPage S2Mmu.Granule4K 39 root4k 0x0A000000UL 0x0A000000UL devDesc alloc4K)
let struct (fDev, hDev, dDev, _) = S2Mmu.walk S2Mmu.Granule4K 39 root4k 0x0A000040UL
check "4K device page found" fDev
checkEq "4K device HPA" 0x0A000040UL hDev
checkEq "4K device MemAttr=Device-nGnRE" S2Mmu.MemAttrDevice_nGnRE ((dDev >>> 2) &&& 0xFUL)
checkEq "4K device SH=Outer" S2Mmu.ShOuter ((dDev >>> 8) &&& 3UL)
checkEq "4K device XN=1" 1UL ((dDev >>> 54) &&& 1UL)

// Unmap & verify fault
check "4K unmapPage succeeds" (S2Mmu.unmapPage S2Mmu.Granule4K 39 root4k 0x0A000000UL)
let struct (fAfterUnmap, _, _, _) = S2Mmu.walk S2Mmu.Granule4K 39 root4k 0x0A000000UL
check "4K unmapped page faults" (not fAfterUnmap)

// hostRangePa single-leaf vs cross-leaf check
checkEq "4K hostRangePa within leaf" 0x60004F00UL (S2Mmu.hostRangePa S2Mmu.Granule4K 39 root4k 0x40004F00UL 256UL)
checkEq "4K hostRangePa crossing leaf rejected" 0UL (S2Mmu.hostRangePa S2Mmu.Granule4K 39 root4k 0x40004F00UL 512UL)

// 4-level 48-bit IPA Stage-2 walk
let root4k48 = alloc4K ()
let desc48 = S2Mmu.leafRamPage 0x800001000UL true true S2Mmu.Granule4K
check "4K 48-bit mapPage" (S2Mmu.mapPage S2Mmu.Granule4K 48 root4k48 0xF00000001000UL 0x800001000UL desc48 alloc4K)
let struct (f48, h48, _, l48) = S2Mmu.walk S2Mmu.Granule4K 48 root4k48 0xF00000001ABCUL
check "4K 48-bit walk found" f48
checkEq "4K 48-bit walk HPA" 0x800001ABCUL h48
checkEq "4K 48-bit walk level=3" 3 l48

// ---- 2. Stage-2 16 KiB Granule Tests (Apple Silicon M1-M3!) ----------------
checkEq "16K pageSize" 16384UL (S2Mmu.pageSize S2Mmu.Granule16K)
checkEq "16K entriesPerTable" 2048 (S2Mmu.entriesPerTable S2Mmu.Granule16K)
checkEq "16K l2BlockSize (32 MiB)" 0x2000000UL (S2Mmu.l2BlockSize S2Mmu.Granule16K)
checkEq "16K startLevel 36-bit" 2 (S2Mmu.startLevel S2Mmu.Granule16K 36)
checkEq "16K startLevel 42-bit (Apple M1)" 1 (S2Mmu.startLevel S2Mmu.Granule16K 42)
checkEq "16K startLevel 47-bit" 1 (S2Mmu.startLevel S2Mmu.Granule16K 47)
checkEq "16K startLevel 48-bit" 0 (S2Mmu.startLevel S2Mmu.Granule16K 48)

let vtcr16k = S2Mmu.encodeVtcr S2Mmu.Granule16K 42 3UL true
checkEq "VTCR 16K Apple M1 T0SZ=22" 22UL (vtcr16k &&& 0x3FUL)
checkEq "VTCR 16K Apple M1 SL0=1 (L1)" 1UL ((vtcr16k >>> 6) &&& 3UL)
checkEq "VTCR 16K Apple M1 TG0=16K(2)" 2UL ((vtcr16k >>> 14) &&& 3UL)
checkEq "VTCR 16K Apple M1 PS=42b(3)" 3UL ((vtcr16k >>> 16) &&& 7UL)
checkEq "VTCR 16K Apple M1 VS=16-bit VMID" 1UL ((vtcr16k >>> 19) &&& 1UL)
checkEq "VTCR 16K Apple M1 RES1 bit 31" 1UL ((vtcr16k >>> 31) &&& 1UL)

let root16k = alloc16K ()
// Apple Silicon RAM base = 0x800000000 (32 MiB aligned!) -> map 32 MiB Stage-2 block
let m1RamIpa = 0x800000000UL
let m1RamHpa = 0x820000000UL
let blkDesc16k = S2Mmu.leafRamBlockL2 m1RamHpa true true S2Mmu.Granule16K
check "16K mapBlockL2 32 MiB Apple M1 RAM"
    (S2Mmu.mapBlockL2 S2Mmu.Granule16K 42 root16k m1RamIpa m1RamHpa blkDesc16k alloc16K)

let struct (fm1, hm1, dm1, lm1) = S2Mmu.walk S2Mmu.Granule16K 42 root16k 0x801234567UL
check "16K walk inside 32 MiB Apple M1 block" fm1
checkEq "16K walk Apple M1 HPA" 0x821234567UL hm1
checkEq "16K walk Apple M1 level=2" 2 lm1
checkEq "16K walk Apple M1 WB" S2Mmu.MemAttrNormalWB ((dm1 >>> 2) &&& 0xFUL)

// Split 32 MiB block into 2048 x 16 KiB L3 pages by mapping a specific 16 KiB page RO!
let m1SubIpa = 0x800004000UL
let m1SubHpa = 0x840008000UL
let m1SubDesc = S2Mmu.leafRamPage m1SubHpa false false S2Mmu.Granule16K
check "16K split 32 MiB block into 16 KiB L3 pages"
    (S2Mmu.mapPage S2Mmu.Granule16K 42 root16k m1SubIpa m1SubHpa m1SubDesc alloc16K)
let struct (fm1s, hm1s, dm1s, lm1s) = S2Mmu.walk S2Mmu.Granule16K 42 root16k 0x800007ABCUL
check "16K split leaf found" fm1s
checkEq "16K split leaf HPA" 0x84000BABCUL hm1s
checkEq "16K split leaf level=3" 3 lm1s
checkEq "16K split leaf S2AP=RO" S2Mmu.S2ApRO ((dm1s >>> 6) &&& 3UL)
checkEq "16K split leaf XN=1" 1UL ((dm1s >>> 54) &&& 1UL)

// Neighboring 16 KiB page in split 32 MiB block keeps original M1 RAM HPA!
let struct (fm1n, hm1n, _, lm1n) = S2Mmu.walk S2Mmu.Granule16K 42 root16k 0x800008000UL
check "16K split neighbor preserved" fm1n
checkEq "16K split neighbor HPA" 0x820008000UL hm1n
checkEq "16K split neighbor level=3" 3 lm1n

// Unmapped Apple AIC MMIO (0x23B100000) must trap
let struct (fm1Aic, _, _, _) = S2Mmu.walk S2Mmu.Granule16K 42 root16k 0x23B100000UL
check "16K unmapped Apple AIC traps" (not fm1Aic)

// Unmap 16 KiB page
check "16K unmapPage succeeds" (S2Mmu.unmapPage S2Mmu.Granule16K 42 root16k m1SubIpa)
let struct (fm1u, _, _, _) = S2Mmu.walk S2Mmu.Granule16K 42 root16k m1SubIpa
check "16K unmapped page faults" (not fm1u)

// Reject misaligned 16 KiB page mapping (4 KiB offset is invalid for 16 KiB granule!)
check "16K rejects 4K-aligned non-16K-aligned IPA"
    (not (S2Mmu.mapPage S2Mmu.Granule16K 42 root16k 0x800001000UL 0x840000000UL m1SubDesc alloc16K))

// ---- 3. VMID Allocator Tests -----------------------------------------------
let pool = S2Mmu.createVmidPool false
let v1 = S2Mmu.allocVmid pool
let v2 = S2Mmu.allocVmid pool
checkEq "VMID first alloc = 1 (0 reserved)" 1 v1
checkEq "VMID second alloc = 2" 2 v2
S2Mmu.freeVmid pool v1
// Exhaust remaining 253 VMIDs then verify v1 gets recycled
for _ in 1 .. 253 do
    let v = S2Mmu.allocVmid pool
    check "VMID nonzero" (v >= 1 && v <= 255)
checkEq "VMID recycled = 1" 1 (S2Mmu.allocVmid pool)
checkEq "VMID pool exhausted -> 0" 0 (S2Mmu.allocVmid pool)

// ---- 4. ESR_EL2 Exit Decode Tests ------------------------------------------
// Construct Stage-2 Data Abort: EC=0x24, IL=1, ISV=1, SAS=2(4B), SSE=0, SRT=5, SF=0, WNR=1(write), DFSC=0x06(L2 trans)
let esrDabt =
    (0x24UL <<< 26) ||| (1UL <<< 25) ||| (1UL <<< 24) ||| (2UL <<< 22) ||| (5UL <<< 16) ||| (1UL <<< 6) ||| 0x06UL
let farDabt = 0xFFFF000009000018UL
let hpfarDabt = 0x0000000000090000UL // IPA[51:12] = 0x09000 -> << 4 = 0x90000
checkEq "ESR EC=DABT" EsrDecode.EC_DABT_LOWER (EsrDecode.ecOf esrDabt)
check "ESR IL=32-bit" (EsrDecode.il32 esrDabt)
let da = EsrDecode.decodeDataAbort esrDabt farDabt hpfarDabt
checkEq "DABT exact IPA" 0x09000018UL da.Ipa
checkEq "DABT size=4" 4 da.Size
check "DABT isWrite" da.IsWrite
check "DABT not signExtend" (not da.SignExtend)
checkEq "DABT SRT=5" 5 da.RegIdx
check "DABT ISV=true" da.Isv
checkEq "DABT DFSC=6" 6 da.Dfsc

// Sign-extended 8-bit load into 64-bit reg
checkEq "signExtend 0x80 1B->64b" 0xFFFFFFFFFFFFFF80UL (EsrDecode.signExtend 0x80UL 1 true)
checkEq "signExtend 0x80 1B->32b" 0xFFFFFF80UL (EsrDecode.signExtend 0x80UL 1 false)
checkEq "signExtend 0x8000 2B->64b" 0xFFFFFFFFFFFF8000UL (EsrDecode.signExtend 0x8000UL 2 true)

// WFI vs WFE
let esrWfi = (0x01UL <<< 26) ||| (1UL <<< 25)
let esrWfe = esrWfi ||| 1UL
checkEq "ESR WFI EC" EsrDecode.EC_WFI_WFE (EsrDecode.ecOf esrWfi)
check "ESR WFI isWfe=false" (not (EsrDecode.isWfe esrWfi))
check "ESR WFE isWfe=true" (EsrDecode.isWfe esrWfe)

// HVC64 & SMC64
let esrHvc = (0x16UL <<< 26) ||| (1UL <<< 25) ||| 0x0000UL
let esrSmc = (0x17UL <<< 26) ||| (1UL <<< 25) ||| 0x0000UL
checkEq "ESR HVC64 EC" EsrDecode.EC_HVC64 (EsrDecode.ecOf esrHvc)
checkEq "ESR SMC64 EC" EsrDecode.EC_SMC64 (EsrDecode.ecOf esrSmc)

// Sysreg ICC_SGI1R_EL1 write (op0=3, op1=0, CRn=12, CRm=11, op2=5, Rt=2, dir=0)
let esrSgi =
    (0x18UL <<< 26) ||| (1UL <<< 25) ||| (3UL <<< 20) ||| (5UL <<< 17) ||| (0UL <<< 14) ||| (12UL <<< 10) ||| (2UL <<< 5) ||| (11UL <<< 1)
let sr = EsrDecode.decodeSysreg esrSgi
checkEq "Sysreg Op0=3" 3 sr.Op0
checkEq "Sysreg Op1=0" 0 sr.Op1
checkEq "Sysreg CRn=12" 12 sr.CRn
checkEq "Sysreg CRm=11" 11 sr.CRm
checkEq "Sysreg Op2=5" 5 sr.Op2
checkEq "Sysreg Rt=2" 2 sr.Rt
check "Sysreg write" (not sr.IsRead)

// ---- 5. Virtual GICv3 (GICD + GICR + ICH_LR0..3) Tests ---------------------
let gic = VGicV3.create 2
checkEq "GICD_PIDR2 ArchRev=3" 0x30UL (VGicV3.distRead gic 0xFFE8UL 4)
checkEq "GICD_TYPER ITLines=3" 0x00480003UL (VGicV3.distRead gic 0x0004UL 4)
checkEq "GICR_PIDR2 ArchRev=3" 0x30UL (VGicV3.redistRead gic 0xFFE8UL 4)

// GICR_TYPER: CPU 0 is NOT last (numVcpus=2), CPU 1 IS last
let typer0 = VGicV3.redistRead gic 0x0008UL 8
let typer1 = VGicV3.redistRead gic (VGicV3.GICR_STRIDE + 0x0008UL) 8
checkEq "GICR_TYPER cpu0 Last=0" 0UL ((typer0 >>> 4) &&& 1UL)
checkEq "GICR_TYPER cpu1 Last=1" 1UL ((typer1 >>> 4) &&& 1UL)
checkEq "GICR_TYPER cpu1 Aff=1" 1UL (typer1 >>> 32)

// GICR_WAKER handshake
VGicV3.redistWrite gic 0x0014UL 4 2UL
checkEq "GICR_WAKER asleep" 6UL (VGicV3.redistRead gic 0x0014UL 4)
VGicV3.redistWrite gic 0x0014UL 4 0UL
checkEq "GICR_WAKER awake" 0UL (VGicV3.redistRead gic 0x0014UL 4)

// Enable PPI 27 via GICR SGI_base ISENABLER0 (+0x10100) and SPI 33 via GICD ISENABLER1 (+0x0104)
VGicV3.redistWrite gic 0x10100UL 4 (1UL <<< 27)
VGicV3.distWrite gic 0x0104UL 4 (1UL <<< 1) // SPI 33 = bit 1 of word 1
check "vGIC PPI 27 enabled" (VGicV3.isEnabled gic 27)
check "vGIC SPI 33 enabled" (VGicV3.isEnabled gic 33)

// Inject PPI 27 & SPI 33 into hardware ICH_LR0..3_EL2
VGicV3.setPending gic 27
VGicV3.setPending gic 33
let lrs = Array.zeroCreate<uint64> 4
let injected1 = VGicV3.syncToLrs gic lrs
checkEq "vGIC synced 2 IRQs into LRs" 2 injected1
checkEq "LR0 state=Pending" VGicV3.LR_STATE_PENDING (VGicV3.lrState lrs.[0])
checkEq "LR0 intid=27" 27 (VGicV3.lrIntid lrs.[0])
check "LR0 Group1=1" ((lrs.[0] &&& VGicV3.LR_GROUP1) <> 0UL)
checkEq "LR1 intid=33" 33 (VGicV3.lrIntid lrs.[1])

// Re-pending PPI 27 while LR0 is still Pending/Active must NOT duplicate into LR2!
VGicV3.setPending gic 27
let injectedDup = VGicV3.syncToLrs gic lrs
checkEq "vGIC avoids duplicate LR injection" 0 injectedDup
checkEq "LR2 remains empty" 0UL lrs.[2]

// Once guest EOIs LR0 (State becomes Invalid=0), next sync injects PPI 27 cleanly!
lrs.[0] <- 0UL
let injectedAgain = VGicV3.syncToLrs gic lrs
checkEq "vGIC reinjects after guest EOI" 1 injectedAgain
checkEq "LR0 intid=27 again" 27 (VGicV3.lrIntid lrs.[0])

// ---- 6. Virtual Apple AIC (vAIC) M1-M3 Hook Tests --------------------------
let aic = VAic.create ()
checkEq "vAIC info=64" 64u (VAic.mmioRead aic VAic.AIC_INFO)
VAic.assertHwIrq aic 5
checkEq "vAIC masked -> VI=0" 0UL (VAic.hcrVirtualBits aic)
VAic.mmioWrite aic VAic.AIC_MASK_CLR_BASE (1u <<< 5)
checkEq "vAIC unmasked -> VI=1" HCR_VI_BIT (VAic.hcrVirtualBits aic)
VAic.assertTimerFiq aic true
checkEq "vAIC timer FIQ -> VI|VF" (HCR_VI_BIT ||| HCR_VF_BIT) (VAic.hcrVirtualBits aic)
checkEq "vAIC event ack IRQ 5" ((1u <<< 16) ||| 5u) (VAic.mmioRead aic VAic.AIC_EVENT)
checkEq "vAIC after ack -> VF only" HCR_VF_BIT (VAic.hcrVirtualBits aic)

// ---- 7. Virtual PL011 UART Tests -------------------------------------------
let lines = ResizeArray<string>()
let uart = VPl011.create (fun buf len -> lines.Add(System.Text.Encoding.ASCII.GetString(buf, 0, len)))
checkEq "PL011 PeriphID0" 0x11UL (VPl011.mmioRead uart 0xFE0UL)
checkEq "PL011 PrimeCellID3" 0xB1UL (VPl011.mmioRead uart 0xFFCUL)
for c in "Hello EL2\n" do VPl011.mmioWrite uart 0x00UL (uint64 (byte c))
checkEq "PL011 emitted 1 line" 1 lines.Count
checkEq "PL011 line content" "Hello EL2" lines.[0]
VPl011.mmioWrite uart 0x38UL 0x20UL // IMSC TXIM
check "PL011 TX IRQ asserted" (VPl011.irqAsserted uart)

// ---- 8. PSCI v1.0 & SMCCC v1.1 Tests ---------------------------------------
checkEq "PSCI_VERSION = 1.0" (VPsci.PsciContinue 0x00010000L) (VPsci.handle 2 VPsci.PSCI_VERSION 0UL 0UL 0UL)
checkEq "SMCCC_VERSION = 1.1" (VPsci.PsciContinue 0x00010001L) (VPsci.handle 2 VPsci.SMCCC_VERSION 0UL 0UL 0UL)
checkEq "PSCI_FEATURES(SYSTEM_OFF) = 0" (VPsci.PsciContinue 0L) (VPsci.handle 2 VPsci.PSCI_FEATURES VPsci.PSCI_SYSTEM_OFF 0UL 0UL)
checkEq "PSCI_FEATURES(unknown) = -1" (VPsci.PsciContinue -1L) (VPsci.handle 2 VPsci.PSCI_FEATURES 0x84009999UL 0UL 0UL)
checkEq "PSCI_CPU_ON(cpu1) = OK" (VPsci.PsciCpuOn (1UL, 0x40200000UL, 0x1234UL, 0L)) (VPsci.handle 2 VPsci.PSCI_CPU_ON_64 1UL 0x40200000UL 0x1234UL)
checkEq "PSCI_CPU_ON(cpu0) = ALREADY_ON" (VPsci.PsciContinue VPsci.PSCI_ALREADY_ON) (VPsci.handle 2 VPsci.PSCI_CPU_ON_64 0UL 0x40200000UL 0UL)
checkEq "PSCI_CPU_ON(cpu9) = INVALID" (VPsci.PsciContinue VPsci.PSCI_INVALID_PARAMETERS) (VPsci.handle 2 VPsci.PSCI_CPU_ON_64 9UL 0x40200000UL 0UL)
checkEq "PSCI_SYSTEM_OFF" VPsci.PsciSystemOff (VPsci.handle 2 VPsci.PSCI_SYSTEM_OFF 0UL 0UL 0UL)
checkEq "PSCI_SYSTEM_RESET" VPsci.PsciSystemReset (VPsci.handle 2 VPsci.PSCI_SYSTEM_RESET 0UL 0UL 0UL)
checkEq "PSCI_CPU_OFF" VPsci.PsciCpuOff (VPsci.handle 2 VPsci.PSCI_CPU_OFF 0UL 0UL 0UL)

// ---- 9. GuestFdt Builder Validated by ArmPlatform FDT Parser ---------------
let fdt = GuestFdt.build 0x40000000UL 0x10000000UL 2 "console=ttyAMA0 earlycon=pl011,mmio32,0x09000000" 0x46000000UL 0x46100000UL
check "FDT nonzero & 8B aligned" (fdt.Length >= 256 && (fdt.Length &&& 7) = 0)
let fdtPa = uint64 (HostMem.allocPhys (int64 ((fdt.Length + 4095) &&& ~~~4095)))
for i = 0 to fdt.Length - 1 do
    HostMem.writePhys (int64 fdtPa + int64 i) 1 (int64 fdt.[i]) (int64 fdtPa)
let fdtKva = uint64 (int64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 fdtPa))))
check "GuestFdt passes ArmPlatform.dtbSize" (ArmPlatform.dtbSize fdtKva 0x10000UL = uint64 fdt.Length)
checkEq "GuestFdt ramBase = 0x40000000" 0x40000000UL (ArmPlatform.ramBase fdtKva 0x10000UL)
checkEq "GuestFdt ramSize = 256 MiB" 0x10000000UL (ArmPlatform.ramSize fdtKva 0x10000UL)
checkEq "GuestFdt cpuCount = 2" 2UL (ArmPlatform.cpuCount fdtKva 0x10000UL)
checkEq "GuestFdt uartBase = 0x09000000" 0x09000000UL (ArmPlatform.uartBase fdtKva 0x10000UL)
checkEq "GuestFdt gicDistBase = 0x08000000" 0x08000000UL (ArmPlatform.gicDistBase fdtKva 0x10000UL)
checkEq "GuestFdt gicRedistBase = 0x080A0000" 0x080A0000UL (ArmPlatform.gicRedistBase fdtKva 0x10000UL)
checkEq "GuestFdt psciMethod = HVC(1)" 1UL (ArmPlatform.psciMethod fdtKva 0x10000UL)

printfn "test_arm64_el2_hv: %d passed, %d failed" passed failed
if failed > 0 then exit 1
