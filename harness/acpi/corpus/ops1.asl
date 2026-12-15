DefinitionBlock ("", "DSDT", 2, "TRACKP", "OPS1", 1)
{
    // integer arithmetic / logic
    Device (TINT) {
        Name (_HID, "TST0001")
        Name (R00, 0) Name (R01, 0) Name (R02, 0) Name (R03, 0) Name (R04, 0)
        Name (R05, 0) Name (R06, 0) Name (R07, 0) Name (R08, 0) Name (R09, 0)
        Name (R10, 0) Name (R11, 0) Name (R12, 0) Name (R13, 0) Name (R14, 0)
        Name (R15, 0) Name (R16, 0) Name (R17, 0) Name (R18, 0) Name (R19, 0)
        Name (R20, 0) Name (R21, 0) Name (R22, 0) Name (R23, 0) Name (R24, 0)
        Method (_INI) {
            Local0 = 0x1234 Local1 = 0xFFFFFFFFFFFFFFF0 Local2 = 7
            R00 = Local0 + Local1
            R01 = Local0 - Local1
            R02 = Local0 * Local2
            Divide (Local1, Local2, R03, R04)
            R05 = Local1 % Local2
            R06 = Local0 << 60
            R07 = Local1 >> 4
            R08 = Local1 >> 64
            R09 = Local0 & Local2
            R10 = Local0 | Local1
            R11 = Local0 ^ Local1
            NAnd (Local0, Local2, R12)
            NOr (Local0, Local2, R13)
            R14 = ~Local0
            FindSetLeftBit (Local0, R15)
            FindSetRightBit (Local0, R16)
            R17 = FromBCD (0x1234)
            R18 = ToBCD (Local0)
            Local3 = 5 Local3++ Local3++ Local3-- R19 = Local3
            R20 = (Local0 > Local2) R21 = (Local0 < Local2) R22 = (Local0 == 0x1234)
            R23 = (!Local0) R24 = (Local0 && Local2) || 0
        }
    }
    // strings and buffers
    Device (TSTR) {
        Name (_HID, "TST0002")
        Name (S00, "") Name (S01, "") Name (S02, "") Name (S03, "") Name (S04, "")
        Name (S05, "") Name (S06, "") Name (S07, "") Name (S08, 0) Name (S09, 0)
        Name (S10, 0) Name (S11, 0) Name (S12, 0) Name (S13, 0) Name (S14, 0)
        Name (S15, Buffer (4) {}) Name (S16, 0) Name (S17, 0) Name (S18, 0) Name (S19, 0)
        Name (S20, "abc") Name (S21, Buffer () {1, 2, 3})
        Method (_INI) {
            Local0 = "Hello" Local1 = Buffer () {0x10, 0x20, 0xFF}
            S00 = Concatenate (Local0, " world")
            S01 = Concatenate (Local0, 0x1234)
            S02 = Concatenate (Local1, Local1)
            S03 = Concatenate (0x55, 0x66)
            S04 = ToHexString (Local1)
            S05 = ToDecimalString (Local1)
            S06 = ToHexString (0x1234)
            S07 = ToDecimalString (0x1234)
            S08 = ToInteger ("0x1F")
            S09 = ToInteger ("123")
            S10 = ToInteger (Local1)
            S11 = SizeOf (Local0)
            S12 = SizeOf (Local1)
            S13 = (Local0 == "Hello")
            S14 = (Local0 > "Hellm")
            S15 = Local1
            S16 = Mid (Local0, 1, 3)
            S17 = ToString (Buffer () {0x41, 0x42, 0, 0x43}, Ones)
            S18 = ToBuffer ("AB")
            S19 = ToBuffer (0x4142)
            S20 = 0x41424344
            S21 = "XY"
        }
    }
    // packages, Index, DerefOf, RefOf, Match, ObjectType, CondRefOf
    Device (TPKG) {
        Name (_HID, "TST0003")
        Name (PK0, Package () {1, "two", Buffer () {3}, Package () {4, 5}, TINT, R00})
        Name (P00, 0) Name (P01, 0) Name (P02, 0) Name (P03, 0) Name (P04, 0)
        Name (P05, 0) Name (P06, 0) Name (P07, 0) Name (P08, 0) Name (P09, 0)
        Name (P10, 0) Name (P11, 0) Name (P12, 0) Name (P13, 0)
        Name (R00, 0x77)
        Method (_INI) {
            P00 = DerefOf (PK0 [1])
            P01 = DerefOf (DerefOf (PK0 [3]) [1])
            P02 = SizeOf (PK0)
            P03 = Match (Package () {1, 5, 9, 12}, MGT, 4, MLT, 10, 0)
            P04 = Match (Package () {1, 5, 9, 12}, MEQ, 7, MTR, 0, 0)
            P05 = ObjectType (PK0)
            P06 = ObjectType (TINT)
            Local0 = RefOf (R00)
            P07 = DerefOf (Local0)
            P08 = CondRefOf (\_SB.NOPE)
            P09 = CondRefOf (TINT.R05, Local1)
            P10 = DerefOf (Local1)
            Local2 = Package (3) {}
            Local2 [0] = 9
            P11 = Local2
            PK0 [0] = "one"
            Store (Index (PK0, 2), Local3)
            P12 = DerefOf (Local3)
            P13 = ObjectType (Local2)
        }
    }
    // control flow
    Device (TCTL) {
        Name (_HID, "TST0004")
        Name (C00, 0) Name (C01, 0) Name (C02, 0) Name (C03, 0)
        Method (FIB, 1) { If (Arg0 < 2) { Return (Arg0) } Return (FIB (Arg0 - 1) + FIB (Arg0 - 2)) }
        Method (NORT, 0) { Local0 = 1 }
        Method (_INI) {
            Local0 = 0 Local1 = 0
            While (Local0 < 20) {
                Local0++
                If (Local0 == 3) { Continue }
                If (Local0 == 15) { Break }
                Local1 += Local0
            }
            C00 = Local1
            C01 = FIB (12)
            If (0) { C02 = 1 } ElseIf (1) { C02 = 2 } Else { C02 = 3 }
            Switch (ToInteger (C01)) {
                Case (144) { C03 = "fib" }
                Case (Package () {1, 2}) { C03 = "small" }
                Default { C03 = "other" }
            }
        }
    }
    // fields: SystemMemory / IO, access widths, update rules, Index/Bank fields, buffer fields
    OperationRegion (MEM0, SystemMemory, 0x100000, 0x40)
    Field (MEM0, DWordAcc, NoLock, Preserve) { MF0, 8, MF1, 12, , 4, MF2, 32, Offset (0x10), MF3, 64, MF4, 3, MF5, 77 }
    Field (MEM0, ByteAcc, NoLock, WriteAsOnes) { Offset (0x20), MO0, 4, MO1, 4 }
    Field (MEM0, WordAcc, NoLock, WriteAsZeros) { Offset (0x24), MZ0, 3, , 5, MZ1, 9 }
    Field (MEM0, AnyAcc, NoLock, Preserve) { Offset (0x30), MA0, 32 }
    OperationRegion (IO0, SystemIO, 0x80, 0x8)
    Field (IO0, ByteAcc, NoLock, Preserve) { IDX, 8, DAT, 8 }
    IndexField (IDX, DAT, ByteAcc, NoLock, Preserve) { Offset (0x10), IF0, 8, IF1, 16, IF2, 4 }
    Field (IO0, ByteAcc, NoLock, Preserve) { Offset (4), BNK, 8 }
    BankField (IO0, BNK, 2, ByteAcc, NoLock, Preserve) { Offset (5), BF0, 8 }
    BankField (IO0, BNK, 3, ByteAcc, NoLock, Preserve) { Offset (5), BF1, 8 }
    Device (TFLD) {
        Name (_HID, "TST0005")
        Name (F00, 0) Name (F01, 0) Name (F02, 0) Name (F03, 0) Name (F04, 0) Name (F05, 0)
        Name (F06, 0) Name (F07, 0) Name (F08, 0) Name (F09, 0) Name (F10, 0) Name (F11, 0)
        Name (BUF0, Buffer (16) {})
        Method (_INI) {
            MF0 = 0x1AB MF1 = 0xFFFF MF2 = 0x12345678 MF3 = 0x1122334455667788 MF4 = 0xF
            MF5 = Buffer () {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11}
            F00 = MF1 F01 = MF2 F02 = MF3 F03 = MF5
            MO0 = 3 MZ0 = 5 MZ1 = 0x1FF MA0 = 0xCAFE
            IF0 = 0x5A IF1 = 0xBEEF IF2 = 3
            F04 = IF1
            BF0 = 0x11 BF1 = 0x22 F05 = BF0
            CreateDWordField (BUF0, 2, CD0)
            CreateBitField (BUF0, 3, CB0)
            CreateField (BUF0, 20, 40, CF0)
            CreateQWordField (BUF0, 8, CQ0)
            CD0 = 0xDEADBEEF CB0 = 1 CQ0 = 0x0102030405060708
            F06 = CF0 F07 = CD0 F08 = BUF0
            F09 = MZ1
        }
    }
    // dynamic objects in methods, OSI, Revision, Timer
    Device (TMSC) {
        Name (_HID, "TST0006")
        Name (M00, 0) Name (M01, 0) Name (M02, 0) Name (M03, 0) Name (M04, 0) Name (M05, 0)
        Method (MK, 0, Serialized) { Name (TMP, 5) TMP++ Return (TMP) }
        Method (_INI) {
            M00 = _OSI ("Windows 2015")
            M01 = _OSI ("Linux")
            M02 = MK ()
            M03 = CondRefOf (TMP)
            M04 = \_REV
            M05 = Timer
        }
    }
    // _STA gating of _INI: not present -> skip children
    Device (TSTA) {
        Name (_HID, "TST0007") Method (_STA) { Return (0) }
        Name (Z0, 0)
        Method (_INI) { Z0 = 1 }
        Device (CHLD) { Name (_ADR, 1) Method (_INI) { Z0 = 2 } }
    }
    Device (TST8) {
        Name (_HID, "TST0008") Method (_STA) { Return (0x08) }
        Name (Z0, 0)
        Method (_INI) { Z0 = 1 }
        Device (CHLD) { Name (_ADR, 1) Method (_INI) { Z0 = 2 } }
    }
}
