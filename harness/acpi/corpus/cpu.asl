// Processor power objects for the q35 DSDT's \_SB.CPUS.C000.
// ACPICA evaluates both idle-state register forms, the P-state table and
// control registers, and a _PPC method that reads a name in processor scope.
DefinitionBlock ("", "SSDT", 2, "FSCP", "CPUPWR", 1)
{
    External (\_SB.CPUS.C000, ProcessorObj)
    Scope (\_SB.CPUS.C000)
    {
        Name (_CST, Package ()
        {
            2,
            Package () { ResourceTemplate () { Register (FFixedHW, 0x01, 0x02, 0x0000000000000000, 0x01) }, 1, 1, 1000 },
            Package () { ResourceTemplate () { Register (SystemIO, 0x08, 0x00, 0x0000000000000614) }, 2, 50, 500 }
        })
        Name (_PCT, Package ()
        {
            ResourceTemplate () { Register (FFixedHW, 0x00, 0x00, 0x0000000000000000) },
            ResourceTemplate () { Register (FFixedHW, 0x00, 0x00, 0x0000000000000000) }
        })
        Name (_PSS, Package ()
        {
            Package () { 2000, 15000, 10, 10, 0x1400, 0x1400 },
            Package () { 1600, 10000, 10, 10, 0x1000, 0x1000 },
            Package () {  800,  4000, 10, 10, 0x0800, 0x0800 }
        })
        Name (PPCV, 1)
        Method (_PPC, 0) { Return (PPCV) }
    }
}
