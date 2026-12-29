// Load the same SSDT in Linux (QEMU -acpitable file=...) and the OS interpreter.
DefinitionBlock ("", "SSDT", 2, "RBT", "BATTERY", 1)
{
    Scope (\_TZ)
    {
        ThermalZone (TZ02)
        {
            Name (TVAL, 3131)
            Name (HVAL, 3681)
            Name (_TZP, 2)
            // Generate hotkeys from a poll, without a GPE or client request
            // to wake the service. Confirm both _BCM writes via firmware state.
            Name (POLL, Zero)
            Method (_TMP, 0)
            {
                If (POLL < 5)
                {
                    Increment (POLL)
                    If (POLL == 3)
                    {
                        Notify (\_SB.LCD0, 0x86)
                        Notify (\_SB.LCD0, 0x86)
                    }
                    If (POLL == 4 && \_SB.LCD0.SETS == 1 && \_SB.LCD0.BVAL == 70)
                    {
                        Notify (\_SB.LCD0, 0x87)
                    }
                    If (POLL == 5 && \_SB.LCD0.SETS == 2 && \_SB.LCD0.BVAL == 40)
                    {
                        Notify (\_SB.LCD0, 0x80)
                    }
                }
                Return (TVAL)
            }
            Method (_CRT, 0) { Return (3731) }
            Method (_HOT, 0) { Return (HVAL) }
            Method (HEAT, 1) { TVAL = Arg0; Notify (TZ02, 0x80) }
            Method (LIMT, 1) { HVAL = Arg0; Notify (TZ02, 0x81) }
        }
    }
    Scope (\_SB)
    {
        Device (LCD0)
        {
            Name (_ADR, 0x0400)
            Name (BVAL, 40)
            Name (SETS, Zero)
            Method (_BCL, 0) { Return (Package () { 90, 40, 90, 10, 40, 90, 70 }) }
            Method (_BQC, 0) { Return (BVAL) }
            Method (_BCM, 1)
            {
                Increment (SETS)
                // Firmware limits the top step to exercise readback.
                If (Arg0 > 70) { BVAL = 70 } Else { BVAL = Arg0 }
            }
        }
        Device (AC00)
        {
            Name (_HID, "ACPI0003")
            Name (_PSR, One)
        }
        Device (BAT7)
        {
            Name (_HID, EisaId ("PNP0C0A"))
            Name (_UID, 7)
            Name (_STA, 0x1F)
            Name (_BIF, Package () {
                Zero, 50000, 40000, One, 11500, 4000, 2000, 10, 10, "B7", "07", "LION", "RBT"
            })
            Name (_BST, Package () { 2, Zero, 4000, 11400 })
            Name (TRIP, Zero)
            Name (ARMS, Zero)
            Method (_BTP, 1) { TRIP = Arg0; Increment (ARMS) }
        }
        Device (BAT6)
        {
            Name (_HID, EisaId ("PNP0C0A"))
            Name (_UID, Zero)
            Name (_STA, 0x1F)
            Name (PBIX, Package () {
                Zero, Zero, 60000, 48000, One, 11500, 4000, 2000, 124,
                95000, 1000, 100, 1000, 100, 10, 10, "B0", "01", "LION", "RBT"
            })
            Method (_BIX, 0) { Return (PBIX) }
            Name (_BST, Package () { 2, 8400, 24700, 12100 })
        }
        Device (BAT1)
        {
            Name (_HID, "PNP0C0A")
            Name (_UID, One)
            Name (_STA, 0x1F)
            Name (_BIF, Package () {
                One, 4600, 4200, One, 11500, 400, 200, 10, 10, "B1", "02", "LION", "RBT"
            })
            Name (_BST, Package () { 5, 0xFC18, 125, 10400 })
        }
        Device (BAT2)
        {
            Name (_HID, EisaId ("PNP0C0A"))
            Name (_UID, 2)
            Name (_STA, 0x1F)
            Name (_BIF, Package () {
                One, 5200, 100, One, 11500, 10, 5, 1, 1, "B2", "03", "LION", "RBT"
            })
            Name (_BST, Package () { 1, 0xFFFFFFFF, 75, 11000 })
        }
        Device (BAT3)
        {
            Name (_HID, EisaId ("PNP0C0A"))
            Name (_UID, 3)
            Name (_STA, 0x1F)
            Name (_BIF, Package () {
                Zero, 50000, 40000, One, 11500, 4000, 2000, 10, 10, "B3", "04", "LION", "RBT"
            })
            Name (_BST, Package () { 1, 0, 30000, 11800 })
        }
        Device (BAT4)
        {
            Name (_HID, EisaId ("PNP0C0A"))
            Name (_UID, 4)
            Name (_STA, 0x0F)
            Name (_BIF, Package () {
                Zero, 40000, 38000, One, 11500, 4000, 2000, 10, 10, "B4", "05", "LION", "RBT"
            })
            Name (_BST, Package () { Zero, Zero, 38000, 11800 })
        }
        Device (BAT5)
        {
            Name (_HID, EisaId ("PNP0C0A"))
            Name (_UID, 5)
            Name (_STA, 0x1F)
            Name (_BIF, Package () {
                Zero, 40000, 0xFFFFFFFF, One, 11500, 4000, 2000, 10, 10, "B5", "06", "LION", "RBT"
            })
            Name (_BST, Package () { 2, 10400, 21000, 0xFFFFFFFF })
        }
    }
}
