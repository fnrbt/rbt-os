// Processor power objects for \_SB.CPUS.C000 (QEMU's CPU, q35 and pc), compared
// with Linux: _CST drives acpi_idle (/sys/devices/system/cpu/cpu0/cpuidle).
// C1 is FFixedHW (MWAIT if the CPU has it, else HLT), C2 is a P_LVL2-style
// I/O read (PMBASE 0x600 + 0x14 on ICH9 and PIIX4). _PSS/_PCT/_PPC are
// parsed and logged; Linux only uses them with a cpufreq driver (acpi-cpufreq
// needs EST, which QEMU's TCG CPU lacks), so they are checked against ACPICA
// (harness/acpi difftest case "cpu").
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
