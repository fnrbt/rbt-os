#!/usr/bin/env python3
r"""Per-run SSDT for the fakehid ACPI Embedded Controller (fsc-platform-model).

Describes, the way laptop firmware does:
  \_SB.PCI0.EC0   PNP0C09: _CRS IO 0x62/0x66, _GPE, _REG handshake (ECAV,
                  ECOS), OperationRegion(EmbeddedControl) fields matching
                  models/hid/Core/Ec.fs, query methods _Q10.._Q16
  \_SB.LID0       PNP0C0D lid, _LID from LIDS
  \_SB.ADP1       ACPI0003 AC adapter, _PSR from ACEX
  \_SB.BAT0       PNP0C0A battery, _STA/_BIF/_BIX/_BST from EC fields
  \_SB.PWRB       PNP0C0C control-method power button (EC hotkey)
  \_SB.HIDD       INT33D5 Intel HID event filter (Linux intel-hid): simple
                  mode (HDMM 0), HDSM enable, HDEM = pending key index; the
                  EC volume/mute hotkeys (_Q17.._Q19) set it and Notify 0xC0
  \_SB.PCI0.S<xx> ACPI video bus on a display function (_DOS/_DOD) with an
                  LCD output (_BCL/_BCM/_BQC on BRTL); EC brightness hotkeys
                  Notify it 0x86/0x87
The video bus needs a PCI display function at --video-slot (the harness adds
a bochs-display there).  QEMU names root-bus slot nodes S<devfn hex>.

  gen_ssdt_ec.py --gpe 0x16 --video-slot 0x0e --out DIR
writes DIR/fakeec-ssdt.dsl and DIR/fakeec-ssdt.aml (iasl).
"""
import argparse
import os
import subprocess
import sys

ASL = r'''DefinitionBlock ("", "SSDT", 2, "FSC   ", "FAKEEC  ", 0x00000001)
{
    External (\_SB.PCI0, DeviceObj)
    External (\_SB.PCI0.{vid}, DeviceObj)

    Scope (\_SB.PCI0)
    {
        Device (EC0)
        {
            Name (_HID, EisaId ("PNP0C09"))
            Name (_UID, One)
            Name (_GPE, {gpe})
            Name (_CRS, ResourceTemplate ()
            {
                IO (Decode16, 0x0062, 0x0062, 0x00, 0x01)
                IO (Decode16, 0x0066, 0x0066, 0x00, 0x01)
            })
            Method (_STA, 0, NotSerialized)
            {
                Return (0x0F)
            }

            Name (ECAV, Zero)
            // OS detection as laptop firmware does it (normally in
            // \_SB.PCI0._INI).  Asking _OSI("Windows 2012") is what makes
            // Linux prefer the native (i915) backlight over acpi_video.
            Name (OSYS, 0x07D0)
            Method (_INI, 0, NotSerialized)
            {
                If (CondRefOf (\_OSI))
                {
                    If (\_OSI ("Windows 2009"))
                    {
                        OSYS = 0x07D9
                    }

                    If (\_OSI ("Windows 2012"))
                    {
                        OSYS = 0x07DC
                    }

                    If (\_OSI ("Windows 2015"))
                    {
                        OSYS = 0x07DF
                    }
                }
            }

            OperationRegion (ECOR, EmbeddedControl, Zero, 0x0100)
            Field (ECOR, ByteAcc, Lock, Preserve)
            {
                ECVR,   8,
                ECOS,   8,
                Offset (0x04),
                LIDS,   8,
                ACEX,   8,
                BTEX,   8,
                Offset (0x08),
                BRTL,   8,
                Offset (0x10),
                BSTS,   8,
                Offset (0x12),
                BRTE,   16,
                BRCP,   16,
                BPVL,   16,
                BFCC,   16,
                BDCP,   16,
                BDVL,   16,
                BCYC,   16,
                BWRN,   16,
                BLOW,   16
            }

            Method (_REG, 2, NotSerialized)
            {
                If ((Arg0 == 0x03))
                {
                    ECAV = Arg1
                    If (Arg1)
                    {
                        ECOS = One
                    }
                }
            }

            Method (_Q10, 0, NotSerialized)
            {
                Notify (\_SB.LID0, 0x80)
            }

            Method (_Q11, 0, NotSerialized)
            {
                Notify (\_SB.ADP1, 0x80)
                Notify (\_SB.BAT0, 0x80)
            }

            Method (_Q12, 0, NotSerialized)
            {
                Notify (\_SB.BAT0, 0x80)
            }

            Method (_Q13, 0, NotSerialized)
            {
                Notify (\_SB.BAT0, 0x81)
            }

            Method (_Q14, 0, NotSerialized)
            {
                Notify (\_SB.PCI0.{vid}.LCD0, 0x86)
            }

            Method (_Q15, 0, NotSerialized)
            {
                Notify (\_SB.PCI0.{vid}.LCD0, 0x87)
            }

            Method (_Q16, 0, NotSerialized)
            {
                Notify (\_SB.PWRB, 0x80)
            }

            Method (_Q17, 0, NotSerialized)
            {
                \_SB.HIDD.HDEV = 0x11
                Notify (\_SB.HIDD, 0xC0)
            }

            Method (_Q18, 0, NotSerialized)
            {
                \_SB.HIDD.HDEV = 0x12
                Notify (\_SB.HIDD, 0xC0)
            }

            Method (_Q19, 0, NotSerialized)
            {
                \_SB.HIDD.HDEV = 0x10
                Notify (\_SB.HIDD, 0xC0)
            }
        }
    }

    Scope (\_SB)
    {
        Device (LID0)
        {
            Name (_HID, EisaId ("PNP0C0D"))
            Method (_LID, 0, NotSerialized)
            {
                If (\_SB.PCI0.EC0.ECAV)
                {
                    Return ((\_SB.PCI0.EC0.LIDS & One))
                }

                Return (One)
            }
        }

        Device (PWRB)
        {
            Name (_HID, EisaId ("PNP0C0C"))
            Name (_UID, One)
        }

        Device (HIDD)
        {
            Name (_HID, "INT33D5")
            Name (_UID, One)
            Name (HDEV, Zero)
            Name (HEN, Zero)
            Method (_STA, 0, NotSerialized)
            {
                Return (0x0F)
            }

            Method (HDMM, 0, NotSerialized)
            {
                Return (Zero)
            }

            Method (HDSM, 1, NotSerialized)
            {
                HEN = Arg0
            }

            Method (HDEM, 0, NotSerialized)
            {
                Local0 = HDEV
                HDEV = Zero
                Return (Local0)
            }

            Method (BTNL, 0, NotSerialized)
            {
                Return (Zero)
            }
        }

        Device (ADP1)
        {
            Name (_HID, "ACPI0003")
            Name (_PCL, Package (0x01)
            {
                \_SB
            })
            Method (_PSR, 0, NotSerialized)
            {
                If (\_SB.PCI0.EC0.ECAV)
                {
                    Return ((\_SB.PCI0.EC0.ACEX & One))
                }

                Return (One)
            }
            Method (_STA, 0, NotSerialized)
            {
                Return (0x0F)
            }
        }

        Device (BAT0)
        {
            Name (_HID, EisaId ("PNP0C0A"))
            Name (_UID, One)
            Name (_PCL, Package (0x01)
            {
                \_SB
            })
            Method (_STA, 0, NotSerialized)
            {
                If (\_SB.PCI0.EC0.ECAV)
                {
                    If ((\_SB.PCI0.EC0.BTEX & One))
                    {
                        Return (0x1F)
                    }
                }

                Return (0x0F)
            }

            Name (PBIF, Package (0x0D)
            {
                One,
                0xFFFFFFFF,
                0xFFFFFFFF,
                One,
                0xFFFFFFFF,
                Zero,
                Zero,
                0x64,
                0x64,
                "FSC-BAT0",
                "0001",
                "LION",
                "FSC"
            })
            Method (_BIF, 0, Serialized)
            {
                If (\_SB.PCI0.EC0.ECAV)
                {
                    PBIF [One] = \_SB.PCI0.EC0.BDCP
                    PBIF [0x02] = \_SB.PCI0.EC0.BFCC
                    PBIF [0x04] = \_SB.PCI0.EC0.BDVL
                    PBIF [0x05] = \_SB.PCI0.EC0.BWRN
                    PBIF [0x06] = \_SB.PCI0.EC0.BLOW
                }

                Return (PBIF)
            }

            Name (PBIX, Package (0x15)
            {
                One,
                Zero,
                0xFFFFFFFF,
                0xFFFFFFFF,
                One,
                0xFFFFFFFF,
                Zero,
                Zero,
                Zero,
                0x00017318,
                0xFFFFFFFF,
                0xFFFFFFFF,
                0xFFFFFFFF,
                0xFFFFFFFF,
                0x64,
                0x64,
                "FSC-BAT0",
                "0001",
                "LION",
                "FSC",
                Zero
            })
            Method (_BIX, 0, Serialized)
            {
                If (\_SB.PCI0.EC0.ECAV)
                {
                    PBIX [0x02] = \_SB.PCI0.EC0.BDCP
                    PBIX [0x03] = \_SB.PCI0.EC0.BFCC
                    PBIX [0x05] = \_SB.PCI0.EC0.BDVL
                    PBIX [0x06] = \_SB.PCI0.EC0.BWRN
                    PBIX [0x07] = \_SB.PCI0.EC0.BLOW
                    PBIX [0x08] = \_SB.PCI0.EC0.BCYC
                }

                Return (PBIX)
            }

            Name (PBST, Package (0x04)
            {
                Zero,
                0xFFFFFFFF,
                0xFFFFFFFF,
                0xFFFFFFFF
            })
            Method (_BST, 0, Serialized)
            {
                If (\_SB.PCI0.EC0.ECAV)
                {
                    PBST [Zero] = (\_SB.PCI0.EC0.BSTS & 0x07)
                    PBST [One] = \_SB.PCI0.EC0.BRTE
                    PBST [0x02] = \_SB.PCI0.EC0.BRCP
                    PBST [0x03] = \_SB.PCI0.EC0.BPVL
                }

                Return (PBST)
            }
        }
    }

    Scope (\_SB.PCI0.{vid})
    {
        Method (_DOS, 1, NotSerialized)
        {
        }

        Method (_DOD, 0, NotSerialized)
        {
            Return (Package (0x01)
            {
                0x80010400
            })
        }

        Device (LCD0)
        {
            Name (_ADR, 0x0400)
            Name (PBCL, Package (0x0D)
            {
                0x46, 0x1E,
                Zero, 0x0A, 0x14, 0x1E, 0x28, 0x32, 0x3C, 0x46, 0x50, 0x5A, 0x64
            })
            Method (_BCL, 0, NotSerialized)
            {
                Return (PBCL)
            }

            Method (_BCM, 1, NotSerialized)
            {
                If (\_SB.PCI0.EC0.ECAV)
                {
                    \_SB.PCI0.EC0.BRTL = (Arg0 / 0x0A)
                }
            }

            Method (_BQC, 0, NotSerialized)
            {
                If (\_SB.PCI0.EC0.ECAV)
                {
                    Return ((\_SB.PCI0.EC0.BRTL * 0x0A))
                }

                Return (0x46)
            }
        }
    }
}
'''


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--gpe', default='0x16', help='EC SCI GPE number (QEMU aux-gpe)')
    ap.add_argument('--video-slot', default='0x0e', help='root-bus slot of the display function')
    ap.add_argument('--no-video', action='store_true',
                    help='no display function in the VM: omit the video bus (brightness _Qxx only log)')
    ap.add_argument('--out', required=True)
    a = ap.parse_args()
    gpe = int(a.gpe, 0)
    slot = int(a.video_slot, 0)
    if not 0 <= gpe < 256 or not 0 < slot < 32:
        sys.exit('gen_ssdt_ec: bad --gpe or --video-slot')
    vid = 'S%02X' % (slot << 3)
    text = ASL.replace('{gpe}', '0x%02X' % gpe).replace('{vid}', vid)
    if a.no_video:
        text = text[:text.index('    Scope (\\_SB.PCI0.{vid})'.replace('{vid}', vid))] + '}\n'
        text = text.replace('    External (\\_SB.PCI0.%s, DeviceObj)\n' % vid, '')
        for n in ('86', '87'):
            text = text.replace('Notify (\\_SB.PCI0.%s.LCD0, 0x%s)' % (vid, n), 'Debug = "brightness 0x%s"' % n)
    os.makedirs(a.out, exist_ok=True)
    dsl = os.path.join(a.out, 'fakeec-ssdt.dsl')
    with open(dsl, 'w') as f:
        f.write(text)
    r = subprocess.run(['iasl', '-p', os.path.join(a.out, 'fakeec-ssdt'), dsl],
                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if r.returncode != 0:
        sys.stdout.write(r.stdout)
        sys.exit('gen_ssdt_ec: iasl failed')
    for line in r.stdout.splitlines():
        if 'Warning' in line or 'Remark' in line:
            print(line)
    print(os.path.join(a.out, 'fakeec-ssdt.aml'))


if __name__ == '__main__':
    main()
