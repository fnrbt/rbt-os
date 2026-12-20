// Load the same SSDT in Linux (QEMU -acpitable file=...) and the OS interpreter.
DefinitionBlock ("", "SSDT", 2, "RBT", "BATTERY", 1)
{
    Scope (\_SB)
    {
        Device (AC00)
        {
            Name (_HID, "ACPI0003")
            Name (_PSR, One)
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
