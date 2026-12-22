#!/usr/bin/env python3
"""ACPI VFCT ("Video BIOS Firmware Content Table") builder.

The platform firmware of an AMD APU laptop publishes the iGPU's VBIOS image in
the VFCT table; amdgpu (amdgpu_bios.c amdgpu_acpi_vfct_bios) takes it from
there first.  Layout: include/atombios.h UEFI_ACPI_VFCT + GOP_VBIOS_CONTENT
(VFCT_IMAGE_HEADER + image).  The image header's bus/device/function and
vendor/device ids must match the GPU's actual PCI location.

  build_vfct(image, bus, dev, fn, vid, did, ssvid, ssid, rev) -> bytes
  CLI: vfct.py IMAGE OUT BUS DEV FN VID DID [SSVID SSID REV]   (numbers accept 0x)
"""
import struct, sys

def _checksum(b):
    return (-sum(b)) & 0xFF

def build_vfct(image, bus, dev, fn, vid, did, ssvid=0, ssid=0, rev=0,
               oem_id=b"ALASKA", oem_table_id=b"A M I   ", oem_rev=1,
               creator_id=b"AMI ", creator_rev=0x00010013):
    hdr_len = 0x4C                           # UEFI_ACPI_VFCT
    vimg = struct.pack("<IIIHHHHII", bus, dev, fn, vid, did, ssvid, ssid, rev, len(image))
    body = bytearray()
    body += b"\0" * 16                       # TableUUID
    body += struct.pack("<II", hdr_len, 0)   # VBIOSImageOffset, Lib1ImageOffset
    body += b"\0" * 16                       # Reserved[4]
    total = 36 + len(body) + len(vimg) + len(image)
    t = bytearray()
    t += b"VFCT" + struct.pack("<IBB", total, 1, 0)
    t += oem_id[:6].ljust(6, b" ") + oem_table_id[:8].ljust(8, b" ")
    t += struct.pack("<I", oem_rev) + creator_id[:4] + struct.pack("<I", creator_rev)
    t += body + vimg + image
    assert len(t) == total and len(t[:hdr_len]) == hdr_len
    t[9] = _checksum(t)
    return bytes(t)

def main(argv):
    if len(argv) < 8:
        sys.exit(__doc__)
    image = open(argv[1], "rb").read()
    nums = [int(x, 0) for x in argv[3:]]
    bus, dev, fn, vid, did = nums[:5]
    ssvid, ssid, rev = (nums[5:8] + [0, 0, 0])[:3]
    open(argv[2], "wb").write(build_vfct(image, bus, dev, fn, vid, did, ssvid, ssid, rev))

if __name__ == "__main__":
    main(sys.argv)
