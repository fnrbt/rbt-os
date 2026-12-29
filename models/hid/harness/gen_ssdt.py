#!/usr/bin/env python3
r"""Generate (and compile) the SSDT that describes an I2C-HID touchpad behind
the emulated LPSS I2C controller, the way laptop firmware does in its
DSDT/SSDTs:

  Scope (\\_SB.PCI0.Sxx)            QEMU's DSDT node for the controller
    SSCN/FMCN/FPCN                  DW I2C SCL HCNT/LCNT/SDA-hold (Intel RC
                                    provides these; Linux i2c-designware
                                    reads them instead of computing)
    Device (TPD0)
      _HID "DLL075B", _CID "PNP0C50", _UID, _STA
      _DSM 3cdff6f7-4267-4555-ad05-b30a3d8938de fn 1 -> HID descriptor reg
      _CRS I2cSerialBusV2(addr, 400 kHz, "\\_SB.PCI0.Sxx")
           Interrupt(ResourceConsumer, Level, ActiveLow, Exclusive){GSI}

--pad elan describes an ELAN touchpad on the native ELAN I2C protocol
instead (Linux elan_i2c): Device (TPD0) _HID "ELAN0634", no _CID (a
PNP0C50 _CID would let i2c-hid bind it), no _DSM, I2C address 0x15, the
interrupt Level, ActiveLow (as ELAN laptop tables declare it: the reset
acknowledgement after a resume asserts the line while the driver still has
its interrupt disabled; with an edge trigger Linux would replay that edge as
a report-less interrupt).  Wake capability follows the wiring: GpioInt
ExclusiveAndWake on the GPIO pad, Exclusive on the direct line.

Two interrupt wirings (--irq):
  apic  Interrupt(ResourceConsumer, Level, ActiveLow, Exclusive){GSI}: the
        "direct IRQ" form (GPIO pad routed to the IOxAPIC); GSI = the
        fsc-pci-model aux line.
  gpio  GpioInt(Level, ActiveLow, ExclusiveAndWake, ...,"\\_SB.GPI0"){pin}
        on pad GPP_E7 of the PCH GPIO controller, as most ADL-P laptops do.
        Adds Device(\_SB.GPI0) with the family's _HID and community windows
        (Memory32Fixed, --gpio-base + i*64K) and its shared interrupt
        Interrupt(Level, ActiveLow, Shared){GSI} (the aux line).

--family spt|cnp|adl (default adl) selects the PCH: GPIO _HID, window count and
pin, I2C input clock and SDA hold (FAMILIES below, also used by the verdicts).

Usage: gen_ssdt.py --addr 15.0 --gsi 20 --out DIR [--family adl]
       [--i2c-addr 0x2c] [--hid DLL075B] [--desc-reg 0x20] [--speed 400000]
       [--clk-mhz MHZ] [--gpio-pin PIN]
Writes DIR/fakehid-ssdt.asl and DIR/fakehid-ssdt.aml (with iasl).
"""
import argparse
import os
import shutil
import subprocess
import sys


# pci: I2C0 device ID; clk (MHz): Linux intel-lpss-pci; hold_ns: SDA hold, for
# spt/cnp from Linux intel-lpss-pci, but for adl a legacy BIOS fixture value
# delivered through SSCN/FMCN/FPCN, not Linux's bxt_i2c_info (42 ns); gpio: ACPI
# _HID of the PCH GPIO controller; pin: ACPI GpioInt number of GPP_E7.
FAMILIES = {
    "spt": dict(pci=0x9D60, clk=120.0, hold_ns=230, gpio="INT344B", windows=3, pin=103),
    "cnp": dict(pci=0x9DE8, clk=216.0, hold_ns=230, gpio="INT34BB", windows=3, pin=295),
    "adl": dict(pci=0x51E8, clk=133.0, hold_ns=207, gpio="INTC1055", windows=4, pin=327),
}


def devfn_name(addr: str) -> str:
    slot, _, fn = addr.partition(".")
    devfn = (int(slot, 16) << 3) | int(fn or "0", 16)
    return "S%02X" % devfn


def cnt(clk_mhz: float, t_us: float, tf_us: float, offset: int) -> int:
    # i2c_dw_scl_hcnt/lcnt (cond = 0): HCNT + 3 >= clk*(tHIGH+tf); LCNT + 1 >= clk*(tLOW+tf)
    return int(round(clk_mhz * (t_us + tf_us))) - offset


def fast_counts(clk_mhz: float, hold_ns: int) -> tuple:
    """Fast-mode (HCNT, LCNT, SDA hold) as Linux i2c-designware computes them."""
    return cnt(clk_mhz, 0.6, 0.3, 3), cnt(clk_mhz, 1.3, 0.3, 1), int(round(clk_mhz * hold_ns / 1000))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--addr", default="15.0", help="PCI slot.fn of the LPSS controller on bus 0")
    ap.add_argument("--gsi", type=int, required=True)
    ap.add_argument("--i2c-addr", default="0x2c")
    ap.add_argument("--hid", default="DLL075B")
    ap.add_argument("--desc-reg", default="0x20")
    ap.add_argument("--speed", type=int, default=400000)
    ap.add_argument("--family", choices=sorted(FAMILIES), default="adl")
    ap.add_argument("--clk-mhz", type=float, help="I2C input clock (default: the family's)")
    ap.add_argument("--scope", default="\\_SB.PCI0", help="ACPI path of the PCI root bus")
    ap.add_argument("--no-timings", action="store_true", help="omit SSCN/FMCN/FPCN")
    ap.add_argument("--irq", choices=("apic", "gpio"), default="apic")
    ap.add_argument("--pad", choices=("ptp", "elan"), default="ptp")
    ap.add_argument("--trackpoint", action="store_true", help="ELAN forwards TrackPoint packets")
    ap.add_argument("--gpio-base", default="0xfed50000")
    ap.add_argument("--gpio-pin", help="ACPI GPIO number of the touchpad pad (default: the family's GPP_E7)")
    ap.add_argument("--out", required=True)
    ap.add_argument("--iasl", default=os.environ.get("IASL", ""))
    a = ap.parse_args()
    fam = FAMILIES[a.family]
    clk = a.clk_mhz or fam["clk"]
    pin = fam["pin"] if a.gpio_pin is None else int(a.gpio_pin, 0)

    elan = a.pad == "elan"
    if a.trackpoint and not elan:
        ap.error("--trackpoint requires --pad elan")
    dsd = """
            Name (_DSD, Package ()
            {
                ToUUID ("daffd814-6eba-4d8c-8a91-bc9bbf4aa301"),
                Package () { Package () { "elan,trackpoint", One } }
            })
""" if a.trackpoint else ""
    if elan:
        if a.hid == "DLL075B":
            a.hid = "ELAN0634"
        if a.i2c_addr == "0x2c":
            a.i2c_addr = "0x15"
    node = "%s.%s" % (a.scope, devfn_name(a.addr))
    i2c = int(a.i2c_addr, 0)
    desc = int(a.desc_reg, 0)
    *fs, hold = fast_counts(clk, fam["hold_ns"])
    ss = (cnt(clk, 4.0, 0.3, 3), cnt(clk, 4.7, 0.3, 1))
    fp = (cnt(clk, 0.26, 0.12, 3), cnt(clk, 0.5, 0.12, 1))
    timings = "" if a.no_timings else f"""
        Method (SSCN, 0, NotSerialized) {{ Return (Package (0x03) {{ {ss[0]:#06x}, {ss[1]:#06x}, {hold:#06x} }}) }}
        Method (FMCN, 0, NotSerialized) {{ Return (Package (0x03) {{ {fs[0]:#06x}, {fs[1]:#06x}, {hold:#06x} }}) }}
        Method (FPCN, 0, NotSerialized) {{ Return (Package (0x03) {{ {fp[0]:#06x}, {fp[1]:#06x}, {hold:#06x} }}) }}
"""
    if a.irq == "gpio":
        base = int(a.gpio_base, 0)
        mems = "\n".join("                    Memory32Fixed (ReadWrite, %#010x, 0x00010000, )" % (base + i * 0x10000)
                          for i in range(fam["windows"]))
        gpio_dev = f"""
    Scope (\\_SB)
    {{
        Device (GPI0)
        {{
            Name (_HID, "{fam['gpio']}")
            Name (_UID, Zero)
            Name (_DDN, "GPIO Controller")
            Method (_STA, 0, NotSerialized)
            {{
                Return (0x0F)
            }}

            Method (_CRS, 0, NotSerialized)
            {{
                Return (ResourceTemplate ()
                {{
{mems}
                    Interrupt (ResourceConsumer, Level, ActiveLow, Shared, , , )
                    {{
                        {a.gsi},
                    }}
                }})
            }}
        }}
    }}
"""
        trig = "Level"
        irq_res = f"""GpioInt ({trig}, ActiveLow, ExclusiveAndWake, PullDefault, 0x0000,
                        "{chr(92) * 2}_SB.GPI0", 0x00, ResourceConsumer, , )
                    {{
                        {pin:#06x}
                    }}"""
    else:
        gpio_dev = ""
        trig = "Level"
        irq_res = f"""Interrupt (ResourceConsumer, {trig}, ActiveLow, Exclusive, , , )
                    {{
                        {a.gsi},
                    }}"""
    cid = "" if elan else '\n            Name (_CID, "PNP0C50")'
    dsm = "" if elan else f"""            Method (_DSM, 4, Serialized)
            {{
                If ((Arg0 == ToUUID ("3cdff6f7-4267-4555-ad05-b30a3d8938de")))
                {{
                    If ((Arg2 == Zero))
                    {{
                        If ((Arg1 == One))
                        {{
                            Return (Buffer (One) {{ 0x03 }})
                        }}
                        Return (Buffer (One) {{ 0x00 }})
                    }}
                    If ((Arg2 == One))
                    {{
                        Return ({desc:#06x})
                    }}
                }}
                Return (Buffer (One) {{ 0x00 }})
            }}

"""
    asl = f"""/*
 * fakehid: {"ELAN" if elan else "I2C-HID"} touchpad on the LPSS I2C controller at {a.addr}
 * (generated by models/hid/harness/gen_ssdt.py; family {a.family}, irq {a.irq}, GSI {a.gsi})
 */
DefinitionBlock ("", "SSDT", 2, "FSC", "FAKEHID", 0x00000001)
{{
    External ({node}, DeviceObj)
{gpio_dev}
    Scope ({node})
    {{{timings}
        Device (TPD0)
        {{
            Name (_HID, "{a.hid}"){cid}{dsd}
            Name (_UID, One)
            Name (_S0W, 0x03)
            Method (_STA, 0, NotSerialized)
            {{
                Return (0x0F)
            }}

{dsm}            Method (_CRS, 0, NotSerialized)
            {{
                Return (ResourceTemplate ()
                {{
                    I2cSerialBusV2 ({i2c:#06x}, ControllerInitiated, {a.speed},
                        AddressingMode7Bit, "{node.replace(chr(92), chr(92) * 2)}",
                        0x00, ResourceConsumer, , Exclusive, )
                    {irq_res}
                }})
            }}
        }}
    }}
}}
"""
    os.makedirs(a.out, exist_ok=True)
    asl_path = os.path.join(a.out, "fakehid-ssdt.asl")
    with open(asl_path, "w") as f:
        f.write(asl)
    iasl = a.iasl or shutil.which("iasl")
    if not iasl:
        print("gen_ssdt: iasl not found (set IASL=)", file=sys.stderr)
        return 2
    r = subprocess.run([iasl, "-p", os.path.join(a.out, "fakehid-ssdt"), "-vs", "-ve", asl_path],
                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if r.returncode != 0 or not os.path.exists(os.path.join(a.out, "fakehid-ssdt.aml")):
        print(r.stdout, file=sys.stderr)
        return 1
    print(os.path.join(a.out, "fakehid-ssdt.aml"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
