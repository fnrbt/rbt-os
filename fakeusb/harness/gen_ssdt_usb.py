#!/usr/bin/env python3
"""SSDT describing USB root-hub ports the way laptop firmware does, under
QEMU's DSDT node of the host controller (\\_SB.PCI0.S<devfn>):

  Device (RHUB) { _ADR 0
    Device (HSnn) { _ADR nn; _UPC {connectable, type}; _PLD {visible, panel..} } }

Linux (drivers/usb/core/usb-acpi.c) reads _UPC/_PLD per port: connectable and
_PLD user-visible -> connect_type "hotplug" (device removable), connectable
and not visible -> "hardwired" (device "fixed"), not connectable -> "not used".

usage: gen_ssdt_usb.py --slot 14.0 --out DIR [--adr-offset K] [--internal N]... [--external N]...

N is the USB2 port number as QEMU's `port=` property names it; _ADR is the
controller's raw port number (Linux usb_hcd_find_raw_port_number).
"""
import argparse
import os
import subprocess
import sys


def pld(visible, panel, lid):
    # ACPI 6.x 6.1.8 _PLD revision 2 (20 bytes)
    b = [0] * 20
    b[0] = 0x82                                     # revision 2, ignore colour
    b[8] = (1 if visible else 0) | ((1 if lid else 0) << 2) | (panel << 3)
    b[9] = 0x01                                     # horizontal position: center
    return ", ".join(f"0x{x:02X}" for x in b)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--slot", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--internal", type=int, action="append", default=[])
    ap.add_argument("--external", type=int, action="append", default=[])
    ap.add_argument("--name", default="fakeusb-ssdt")
    ap.add_argument("--adr-offset", type=int, default=0,
                    help="raw port number = port + offset (qemu-xhci lists its USB3 ports first)")
    a = ap.parse_args()
    s, f = a.slot.split(".")
    devfn = (int(s, 16) << 3) | int(f)
    node = f"\\_SB.PCI0.S{devfn:02X}"
    ports = []
    for n in a.internal:
        # integrated camera: wired on the lid, not user visible, proprietary connector
        ports.append((n, 0xFF, pld(False, 4, True)))
    for n in a.external:
        # user-visible Type-A receptacle on the left side
        ports.append((n, 0x03, pld(True, 2, False)))
    body = []
    for n, typ, p in sorted(ports):
        body.append(f"""            Device (HS{n:02d}) {{
                Name (_ADR, {n + a.adr_offset})
                Name (_UPC, Package (0x04) {{ 0xFF, 0x{typ:02X}, Zero, Zero }})
                Name (_PLD, Package (0x01) {{ Buffer (0x14) {{ {p} }} }})
            }}""")
    asl = f"""DefinitionBlock ("", "SSDT", 2, "FSCUSB", "PORTS", 0x00000001)
{{
    External ({node}, DeviceObj)
    Scope ({node})
    {{
        Device (RHUB)
        {{
            Name (_ADR, Zero)
{chr(10).join(body)}
        }}
    }}
}}
"""
    os.makedirs(a.out, exist_ok=True)
    src = os.path.join(a.out, a.name + ".asl")
    with open(src, "w") as fh:
        fh.write(asl)
    r = subprocess.run(["iasl", "-p", os.path.join(a.out, a.name), src], capture_output=True, text=True)
    if r.returncode:
        sys.exit(r.stdout + r.stderr)
    print(os.path.join(a.out, a.name + ".aml"))


if __name__ == "__main__":
    main()
