#!/usr/bin/env python3
"""Generate (and compile) the SSDT that puts the fakeucsi PPM behind the
standard UCSI ACPI device, the way laptop firmware does:

  \\_SB.UBTC   _HID "USBC000", _CID PNP0CA0 (ucsi_acpi)
              _CRS  Memory32Fixed: the OPM mailbox, reserved RAM
              _DSM  6f8398c2-7ca4-11e4-ad36-631042b5008f rev 1:
                    1 = send MESSAGE_OUT + CONTROL to the PPM
                    2 = fetch VERSION, CCI and MESSAGE_IN from the PPM
  \\_GPE._Lxx  the PPM's interrupt: acknowledge, fetch CCI + MESSAGE_IN,
              Notify (UBTC, 0x80)

The PPM's own registers are the model's MMIO window (--ppm).  Mailbox layout
by --ucsi-version: before 2.0 16-byte messages (OUT at 32), from 2.0
256-byte messages (OUT at 272).

Usage: gen_ssdt_ucsi.py --gpe N --mailbox ADDR --ppm ADDR --ucsi-version V
                        --connectors N --out DIR
Writes DIR/fakeucsi-ssdt.{asl,aml} (needs iasl).
"""
import argparse
import os
import subprocess
import sys

ASL = """DefinitionBlock ("", "SSDT", 2, "FSCUCS", "FAKEUCSI", 0x00000001)
{
    Scope (\\_SB)
    {
        Device (UBTC)
        {
            Name (_HID, "USBC000")
            Name (_CID, EisaId ("PNP0CA0"))
            Name (_UID, Zero)
            Name (_DDN, "USB Type C")
            Method (_STA, 0, NotSerialized) { Return (0x0F) }
            Name (_CRS, ResourceTemplate ()
            {
                Memory32Fixed (ReadWrite, @MAILBOX@, @SIZE@, )
            })
            Mutex (UMTX, 0x00)
            OperationRegion (OPMR, SystemMemory, @MAILBOX@, @SIZE@)
            Field (OPMR, DWordAcc, NoLock, Preserve)
            {
                VERS, 16, , 16,
                CCI0, 32,
                CTL0, 32, CTL1, 32,
                MSGI, @MSGBITS@,
                MSGO, @MSGBITS@
            }
            OperationRegion (PPMR, SystemMemory, @PPM@, 0x1000)
            Field (PPMR, DWordAcc, NoLock, Preserve)
            {
                PVER, 16, , 16,
                PCCI, 32,
                PCT0, 32, PCT1, 32,
                PMGI, @MSGBITS@,
                PMGO, @MSGBITS@,
                Offset (0x800),
                PIRQ, 32
            }
@CONNECTORS@
            Method (_DSM, 4, Serialized)
            {
                If ((Arg0 == ToUUID ("6f8398c2-7ca4-11e4-ad36-631042b5008f")))
                {
                    Switch (ToInteger (Arg2))
                    {
                        Case (Zero) { Return (Buffer (One) { 0x07 }) }
                        Case (One)
                        {
                            Acquire (UMTX, 0xFFFF)
                            PMGO = MSGO
                            PCT0 = CTL0
                            PCT1 = CTL1
                            Release (UMTX)
                        }
                        Case (0x02)
                        {
                            Acquire (UMTX, 0xFFFF)
                            VERS = PVER
                            CCI0 = PCCI
                            MSGI = PMGI
                            Release (UMTX)
                        }
                    }
                }
                Return (Zero)
            }
            Method (INTR, 0, Serialized)
            {
                Acquire (UMTX, 0xFFFF)
                PIRQ = One
                CCI0 = PCCI
                MSGI = PMGI
                Release (UMTX)
                Notify (UBTC, 0x80)
            }
        }
    }
    Scope (\\_GPE)
    {
        Method (_L@GPE@, 0, NotSerialized) { \\_SB.UBTC.INTR () }
    }
}
"""


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--gpe", type=lambda s: int(s, 0), required=True)
    ap.add_argument("--mailbox", type=lambda s: int(s, 0), required=True)
    ap.add_argument("--ppm", type=lambda s: int(s, 0), required=True)
    ap.add_argument("--ucsi-version", type=lambda s: int(s, 0), required=True)
    ap.add_argument("--connectors", type=int, required=True)
    ap.add_argument("--out", required=True)
    a = ap.parse_args()
    msg = 256 if a.ucsi_version >= 0x0200 else 16
    cons = "\n".join("            Device (CR%02X) { Name (_ADR, 0x%02X) }" % (n, n - 1)
                     for n in range(1, a.connectors + 1))
    text = ASL
    for key, val in (("MAILBOX", "0x%08X" % a.mailbox), ("SIZE", "0x%08X" % (16 + 2 * msg)), ("PPM", "0x%08X" % a.ppm),
                     ("MSGBITS", str(msg * 8)), ("GPE", "%02X" % a.gpe), ("CONNECTORS", cons)):
        text = text.replace("@%s@" % key, val)
    os.makedirs(a.out, exist_ok=True)
    base = os.path.join(a.out, "fakeucsi-ssdt")
    with open(base + ".asl", "w") as f:
        f.write(text)
    r = subprocess.run([os.environ.get("IASL", "iasl"), "-p", base, "-ve", base + ".asl"],
                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if r.returncode or not os.path.exists(base + ".aml"):
        print(r.stdout, file=sys.stderr)
        return 1
    print(base + ".aml")
    return 0


if __name__ == "__main__":
    sys.exit(main())
