DefinitionBlock ("", "DSDT", 2, "TRACKP", "OPS2", 1)
{
    Name (MLC0, 0)
    If (CondRefOf (\_OSI)) { MLC0 = 0x55 }
    Name (FWD0, Package () {FWD1, \_SB.DEV0, 7})
    Name (FWD1, 0x99)
    Alias (FWD1, ALS0)
    Scope (\_PR) { Processor (CPU0, 1, 0x810, 6) { Name (_STA, 0xF) } }
    PowerResource (PWR0, 0, 1) { Method (_STA) { Return (1) } Method (_ON) {} Method (_OFF) {} }
    ThermalZone (TZ00) { Method (_TMP) { Return (3000) } }
    Mutex (MUT0, 3)
    Event (EVT0)
    Scope (\_SB) {
        Device (DEV0) {
            Name (_HID, EisaId ("PNP0A08")) Name (_CID, Package () {EisaId ("PNP0A03"), "FOO0"})
            Name (_UID, "u1") Name (_BBN, 0)
            Name (_CRS, ResourceTemplate () {
                WordBusNumber (ResourceProducer, MinFixed, MaxFixed, PosDecode, 0, 0, 0xFF, 0, 0x100)
                IO (Decode16, 0xCF8, 0xCF8, 1, 8)
                FixedIO (0x60, 1)
                IRQ (Edge, ActiveHigh, Exclusive) {1, 12}
                IRQNoFlags () {3}
                DMA (Compatibility, BusMaster, Transfer8_16) {2, 5}
                FixedDMA (0x10, 2, Width32bit)
                Memory24 (ReadWrite, 0x100, 0x200, 0x10, 0x20)
                Memory32 (ReadOnly, 0x1000, 0x2000, 0x10, 0x100)
                Memory32Fixed (ReadWrite, 0xFED00000, 0x400)
                DWordMemory (ResourceProducer, PosDecode, MinFixed, MaxFixed, Cacheable, ReadWrite, 0, 0xA0000, 0xBFFFF, 0, 0x20000)
                DWordIO (ResourceProducer, MinFixed, MaxFixed, PosDecode, EntireRange, 0, 0xD00, 0xFFFF, 0, 0xF300, , , , TypeTranslation, DenseTranslation)
                QWordMemory (ResourceProducer, PosDecode, MinFixed, MaxFixed, Prefetchable, ReadWrite, 0, 0x800000000, 0xFFFFFFFFF, 0, 0x800000000, 3, "\\_SB.DEV0")
                ExtendedMemory (ResourceProducer, PosDecode, MinFixed, MaxFixed, NonCacheable, ReadWrite, 0, 0x1000, 0x1FFF, 0, 0x1000, 0x55)
                Interrupt (ResourceConsumer, Edge, ActiveLow, Shared, 2, "\\_SB.DEV0") {5, 6, 7}
                Register (SystemIO, 8, 0, 0xB2, 1)
                GpioIo (Exclusive, PullUp, 0, 0, IoRestrictionInputOnly, "\\_SB.DEV0", 0, ResourceConsumer) {1, 2}
                GpioInt (Edge, ActiveBoth, SharedAndWake, PullDown, 100, "\\_SB.DEV0") {9}
                SpiSerialBusV2 (1, PolarityLow, FourWireMode, 8, ControllerInitiated, 1000000, ClockPolarityLow, ClockPhaseFirst, "\\_SB.DEV0")
                UartSerialBusV2 (115200, DataBitsEight, StopBitsOne, 0xC0, LittleEndian, ParityTypeNone, FlowControlNone, 64, 64, "\\_SB.DEV0")
                I2cSerialBusV2 (0x50, ControllerInitiated, 100000, AddressingMode10Bit, "\\_SB.DEV0")
                StartDependentFn (1, 2) { IO (Decode10, 0x3F8, 0x3F8, 1, 8) }
                StartDependentFnNoPri () { IO (Decode16, 0x2F8, 0x2F8, 1, 8) }
                EndDependentFn ()
                VendorShort () {1, 2, 3}
            })
            Name (_PRT, Package () {
                Package () {0xFFFF, 0, LNKA, 0},
                Package () {0x1FFFF, 1, 0, 17},
            })
            OperationRegion (PCFG, PCI_Config, 0, 0x100)
            Field (PCFG, DWordAcc, NoLock, Preserve) { VID, 16, DID, 16 }
            Device (EC0) {
                Name (_HID, EisaId ("PNP0C09"))
                Name (REGC, 0) Name (REGS, 0)
                OperationRegion (ECR, EmbeddedControl, 0, 0x100)
                Field (ECR, ByteAcc, Lock, Preserve) { E0, 8, E1, 16 }
                Method (_REG, 2) { REGC++ REGS = Arg0 }
                Method (_STA) { If (REGC) { Return (0xF) } Return (0) }
            }
        }
        Device (LNKA) { Name (_HID, EisaId ("PNP0C0F")) Name (_UID, 1) }
        Device (DEV1) {
            Name (_ADR, 0x001F0003)
            OperationRegion (GP, GeneralPurposeIo, 0, 8)
            Field (GP, ByteAcc, NoLock, Preserve) { Connection (GpioIo (Exclusive, PullNone, 0, 0, IoRestrictionNone, "\\_SB.DEV0") {4}), G0, 1 }
            Method (_REG, 2) { \REG2 = Arg0 }
            Method (_STA) { Return (G0) }
        }
    }
    Name (REG2, 0)
    Method (_REG, 2) { \REG3 = Arg0 }
    Name (REG3, 0)
    Device (TOPS) {
        Name (_HID, "TST0101")
        Name (A00, 0) Name (A01, 0) Name (A02, 0) Name (A03, 0) Name (A04, 0) Name (A05, 0)
        Name (A06, 0) Name (A07, 0) Name (A08, 0) Name (A09, 0) Name (A10, 0) Name (A11, 0)
        Method (SETR, 1) { Arg0 = 0x42 }
        Method (RET, 0) { Return (Package () {1, \_SB.DEV0, "x"}) }
        Method (_INI) {
            A00 = MLC0
            CopyObject (FWD0, A01)
            A02 = ALS0
            A03 = Acquire (MUT0, 0xFFFF)
            Release (MUT0)
            Signal (EVT0)
            A04 = Wait (EVT0, 10)
            A05 = Wait (EVT0, 10)
            Notify (\_SB.DEV0, 0x80)
            Local0 = 0
            SETR (RefOf (Local0))
            A06 = Local0
            A07 = RET ()
            CopyObject ("str", A08)
            A09 = ConcatenateResTemplate (ResourceTemplate () { IRQNoFlags () {4} }, ResourceTemplate () { FixedIO (0x70, 2) })
            A10 = \_SB.DEV0.VID
            A11 = ObjectType (A08)
        }
    }
    Device (TERR) {
        Name (_HID, "TST0102")
        Name (B00, 0) Name (B01, 0) Name (B02, 0)
        Method (DZ, 0) { Local0 = 0 Return (5 / Local0) }
        Method (UL, 1) { If (Arg0) { Local3 = 1 } Return (Local3) }
        Method (_INI) { B00 = 1 B01 = DZ () B02 = 2 }
        Device (SUB1) { Name (_ADR, 0) Name (C0, 0) Method (_INI) { C0 = UL (0) } }
        Device (SUB2) { Name (_ADR, 0) Name (C0, 0) Method (_INI) { Local0 = 0 While (1) { Local0++ } } }
    }
}
