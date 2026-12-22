#!/usr/bin/env python3
r"""Generate (and compile) the SSDT that describes the AMD FCH blocks of the
fakefch model the way Ryzen firmware does in its DSDT (resource types and
flags from coreboot's AMD SoC ASL, see models/fch/DERIVED.md):

  \_SB.GPIO  _HID "AMDI0030" (pinctrl-amd)
             _CRS Interrupt(Level, ActiveLow, Shared){GSI} + Memory32Fixed(0xFED81500, 0x400)
  \_SB.I2Cn  _HID "AMDI0010", _UID n (i2c-designware-platform; 150 MHz from acpi_apd)
             _CRS Interrupt(Edge, ActiveHigh, Exclusive){GSI} + Memory32Fixed(I2Cn base, 0x1000)
  \_SB.I2Cn.TPD0  _HID "SYNA7E7E", _CID "PNP0C50", _DSM HID descriptor register,
             _CRS I2cSerialBusV2(addr, 400 kHz, "\_SB.I2Cn")
                  GpioInt(Level, ActiveLow, ExclusiveAndWake, PullUp, ..., "\_SB.GPIO"){pin}

  \_SB.PEP   (--pmc) _HID "AMDI0005" (picasso) / "AMDI0006" (cezanne), _CID "PNP0D80":
             the uPEP device (coreboot src/soc/amd/common/acpi/upep.asl) with the AMD
             LPS0 _DSM e3f32452-febc-43ce-9039-932122d37721 rev 0: function 0 mask
             (picasso 0x1F, which Linux's check_off_by_one turns into 0x3F;
             cezanne 0x3F), 1 constraints (coreboot's one disabled dummy), 2 entry,
             3 exit, 4 screen off, 5 screen on.  amd_pmc binds to the _HID, the
             LPS0 handler to the _CID.  Harness hooks (not firmware): _INI writes 1
             to the harness port (00:00.0 becomes the AMD root complex before the
             PCI scan, QEMU mch.x-alt-id) and functions 2-5 write their number to
             port + 1 so the model can log and order-check them.

Profiles (controller instances, bases and _UIDs as on the real SoC):
  picasso  I2C2, I2C3 (AMDI0010) at 0xFEDC4000/0xFEDC5000 (Raven/Picasso/Dali:
           I2C0/1 belong to the MP2 sensor hub as AMDI0011)
  cezanne  I2C0..I2C3 (AMDI0010) at 0xFEDC2000 + n*0x1000 (Renoir/Cezanne)

Usage: gen_ssdt_fch.py --gsi G0[,G1,G2..] --out DIR [--profile picasso]
       [--i2c-count N] [--tp-bus K] [--tp-pin 9] [--i2c-addr 0x2c] [--hid SYNA7E7E]
--gsi with 1 + i2c-count values gives every block its own line with the
real flags.  A single value is the stopgap for hosts with one aux interrupt
line (fsc-platform-model before ABI draft 10): every block shares that GSI,
and since an IO-APIC pin can only have one trigger mode and polarity
(Linux refuses a second consumer with other flags: i2c_designware probe
-EINVAL), all of them are declared Level, ActiveHigh, Shared there.
--tp-bus is the index of the controller (0-based, in profile order).
Writes DIR/fakefch-ssdt.asl and DIR/fakefch-ssdt.aml (with iasl).
"""
import argparse
import os
import shutil
import subprocess
import sys


# (uid, base) of every AMDI0010 instance, from coreboot src/soc/amd/{picasso,cezanne}
PROFILES = {
    "picasso": [(2, 0xFEDC4000), (3, 0xFEDC5000)],
    "cezanne": [(0, 0xFEDC2000), (1, 0xFEDC3000), (2, 0xFEDC4000), (3, 0xFEDC5000)],
}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--gsi", required=True, help="comma list: GPIO line, then one per I2C controller (or one shared)")
    ap.add_argument("--gpio-base", default="0xfed81500")
    ap.add_argument("--profile", choices=sorted(PROFILES), default="picasso")
    ap.add_argument("--i2c-count", type=int, default=0, help="controllers to describe (default: all of the profile)")
    ap.add_argument("--tp-bus", type=int, default=1)
    ap.add_argument("--tp-pin", type=int, default=9)
    ap.add_argument("--i2c-addr", default="0x2c")
    ap.add_argument("--hid", default="SYNA7E7E")
    ap.add_argument("--desc-reg", default="0x20")
    ap.add_argument("--speed", type=int, default=400000)
    ap.add_argument("--out", required=True)
    ap.add_argument("--pmc", choices=["none", "picasso", "cezanne"], default="none")
    ap.add_argument("--harness-port", default="0xef0")
    ap.add_argument("--iasl", default=os.environ.get("IASL", ""))
    a = ap.parse_args()

    ctls = PROFILES[a.profile][: a.i2c_count or None]
    a.i2c_count = len(ctls)
    gsis = [int(x) for x in a.gsi.split(",")]
    shared = len(gsis) == 1
    if not shared and len(gsis) != 1 + a.i2c_count:
        print("gen_ssdt_fch: --gsi needs 1 or 1 + i2c-count values", file=sys.stderr)
        return 2
    names = ["I2C%d" % uid for uid, _ in ctls]
    gbase = int(a.gpio_base, 0)
    i2c_addr = int(a.i2c_addr, 0)
    desc = int(a.desc_reg, 0)
    bs = chr(92)

    devs = []
    for k, n in enumerate(names):
        gsi = gsis[0] if shared else gsis[1 + k]
        flags = "Level, ActiveHigh, Shared" if shared else "Edge, ActiveHigh, Exclusive"
        uid, base = ctls[k]
        tpd = ""
        if k == a.tp_bus:
            tpd = f"""
            Device (TPD0)
            {{
                Name (_HID, "{a.hid}")
                Name (_CID, "PNP0C50")
                Name (_UID, One)
                Name (_S0W, 0x03)
                Method (_STA, 0, NotSerialized) {{ Return (0x0F) }}
                Method (_DSM, 4, Serialized)
                {{
                    If ((Arg0 == ToUUID ("3cdff6f7-4267-4555-ad05-b30a3d8938de")))
                    {{
                        If ((Arg2 == Zero))
                        {{
                            If ((Arg1 == One)) {{ Return (Buffer (One) {{ 0x03 }}) }}
                            Return (Buffer (One) {{ 0x00 }})
                        }}
                        If ((Arg2 == One)) {{ Return ({desc:#06x}) }}
                    }}
                    Return (Buffer (One) {{ 0x00 }})
                }}
                Method (_CRS, 0, NotSerialized)
                {{
                    Return (ResourceTemplate ()
                    {{
                        I2cSerialBusV2 ({i2c_addr:#06x}, ControllerInitiated, {a.speed},
                            AddressingMode7Bit, "{bs * 2}_SB.{n}",
                            0x00, ResourceConsumer, , Exclusive, )
                        GpioInt (Level, ActiveLow, ExclusiveAndWake, PullUp, 0x0000,
                            "{bs * 2}_SB.GPIO", 0x00, ResourceConsumer, , )
                        {{
                            {a.tp_pin:#06x}
                        }}
                    }})
                }}
            }}"""
        devs.append(f"""
        Device ({n})
        {{
            Name (_HID, "AMDI0010")
            Name (_UID, {uid})
            Method (_STA, 0, NotSerialized) {{ Return (0x0F) }}
            Name (_CRS, ResourceTemplate ()
            {{
                Interrupt (ResourceConsumer, {flags}, , , ) {{ {gsi} }}
                Memory32Fixed (ReadWrite, {base:#010x}, 0x00001000, )
            }}){tpd}
        }}""")

    pep = ""
    if a.pmc != "none":
        hid = {"picasso": "AMDI0005", "cezanne": "AMDI0006"}[a.pmc]
        mask = {"picasso": 0x1F, "cezanne": 0x3F}[a.pmc]
        port = int(a.harness_port, 0)
        pep = f"""
        OperationRegion (FSHP, SystemIO, {port:#06x}, 0x02)
        Field (FSHP, ByteAcc, NoLock, Preserve)
        {{
            HBSW,   8,
            LPSN,   8
        }}

        Device (PEP)
        {{
            Name (_HID, "{hid}")
            Name (_CID, EisaId ("PNP0D80"))
            Name (_UID, One)
            Method (_STA, 0, NotSerialized) {{ Return (0x0F) }}
            /* harness: switch 00:00.0 to the AMD root complex before the PCI scan */
            Method (_INI, 0, NotSerialized) {{ HBSW = One }}
            Name (DEVL, Package ()
            {{
                Zero,
                One,
                Package ()
                {{
                    Package () {{ Zero, "{bs * 2}DUMY", Zero, Zero }}
                }}
            }})
            Method (_DSM, 4, Serialized)
            {{
                If ((Arg0 == ToUUID ("e3f32452-febc-43ce-9039-932122d37721")))
                {{
                    If ((ToInteger (Arg1) != Zero)) {{ Return (Buffer (One) {{ 0x00 }}) }}
                    Local0 = ToInteger (Arg2)
                    If ((Local0 == Zero)) {{ Return (Buffer (One) {{ {mask:#04x} }}) }}
                    If ((Local0 == One)) {{ Return (DEVL) }}
                    If (((Local0 >= 0x02) && (Local0 <= 0x05)))
                    {{
                        LPSN = Local0
                        Return (Buffer (One) {{ 0x00 }})
                    }}
                }}
                Return (Buffer (One) {{ 0x00 }})
            }}
        }}
"""
    gflags = "Level, ActiveHigh, Shared" if shared else "Level, ActiveLow, Shared"
    asl = f"""/*
 * fakefch: AMD FCH GPIO (AMDI0030) + {a.i2c_count} x DesignWare I2C (AMDI0010), profile {a.profile}, PMC {a.pmc}
 * (generated by models/fch/harness/gen_ssdt_fch.py; GSIs {a.gsi}{" shared: one-line stopgap" if shared else ""})
 */
DefinitionBlock ("", "SSDT", 2, "FSCAMD", "FAKEFCH", 0x00000001)
{{
    Scope (\\_SB)
    {{
        Device (GPIO)
        {{
            Name (_HID, "AMDI0030")
            Name (_CID, "AMDI0030")
            Name (_UID, Zero)
            Method (_STA, 0, NotSerialized) {{ Return (0x0F) }}
            Name (_CRS, ResourceTemplate ()
            {{
                Interrupt (ResourceConsumer, {gflags}, , , ) {{ {gsis[0]} }}
                Memory32Fixed (ReadWrite, {gbase:#010x}, 0x00000400, )
            }})
        }}
{"".join(devs)}
{pep}
    }}
}}
"""
    os.makedirs(a.out, exist_ok=True)
    asl_path = os.path.join(a.out, "fakefch-ssdt.asl")
    with open(asl_path, "w") as f:
        f.write(asl)
    iasl = a.iasl or shutil.which("iasl")
    if not iasl:
        print("gen_ssdt_fch: iasl not found (set IASL=)", file=sys.stderr)
        return 2
    r = subprocess.run([iasl, "-p", os.path.join(a.out, "fakefch-ssdt"), "-vs", "-ve", asl_path],
                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if r.returncode != 0 or not os.path.exists(os.path.join(a.out, "fakefch-ssdt.aml")):
        print(r.stdout, file=sys.stderr)
        return 1
    print(os.path.join(a.out, "fakefch-ssdt.aml"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
