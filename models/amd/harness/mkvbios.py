#!/usr/bin/env python3
"""Build the VBIOS image (AtomBIOS / atomfirmware format) of the emulated
Vega APU, as an SBIOS would publish it through ACPI VFCT.

Contents follow what Linux amdgpu (v7.0) reads on CHIP_RAVEN (see
docs in models/amd/README.md): legacy ROM header, atom_rom_header_v2_2, master
command table (ASIC_Init only), master data table with firmwareinfo v3.1,
smu_info v3.1, vram_usagebyfirmware v2.1 and integratedsysteminfo v1.11.

Headless: no displayobjectinfo yet (DCN 1.0 is track AD's).  amdgpu then logs
"No object header, skipping DM" and runs without display, exactly as for a
part whose VBIOS describes no display paths.  Track AD adds displayobjectinfo,
dce_info, gpio_pin_lut, lcd_info and the display command tables here.

usage: mkvbios.py [--chip raven|picasso] [--vram-mb N] OUT
"""
import argparse, struct

CHIPS = {
    # name: (device id, part number, ssid)
    "raven":   (0x15DD, "113-RAVEN-FSC01", 0x15DD),
    "picasso": (0x15D8, "113-PICASSO-FSC01", 0x15D8),
}

SIZE = 0xE000   # 56 KiB: the VFCT carrying it must stay under the 64 KiB ACPI table limit

class Img:
    def __init__(self, n):
        self.b = bytearray(n)
    def put(self, off, data):
        self.b[off:off + len(data)] = data
    def u8(self, off, v): self.b[off] = v & 0xFF
    def u16(self, off, v): struct.pack_into("<H", self.b, off, v)
    def u32(self, off, v): struct.pack_into("<I", self.b, off, v)
    def hdr(self, off, size, frev, crev):   # atom_common_table_header
        struct.pack_into("<HBB", self.b, off, size, frev, crev)

def build(chip="raven", vram_mb=256):
    did, pn, ssid = CHIPS[chip]
    m = Img(SIZE)
    # ---- legacy option-ROM area
    m.put(0x0000, b"\x55\xAA")
    m.u8(0x0002, SIZE // 512)
    m.put(0x0003, b"\xE9\x00\x00")            # entry stub; byte 4 = 0 ends the IIO scan
    m.u16(0x0018, 0x01C0)                     # -> PCIR
    m.put(0x001E, b"IBM")
    m.u8(0x002F, 4)                           # number of ATOMBIOS strings
    m.put(0x0030, b" 761295520")
    m.u16(0x0048, 0x0400)                     # ATOM ROM header
    m.put(0x0050, b"12/16/26 12:00")
    m.u16(0x006E, 0x0100)                     # string block
    m.put(0x0080, pn.encode() + b"\0")
    s = b"".join(x + b"\0" for x in (pn.encode(), chip.upper().encode(), b"PCI_EXPRESS", b"DDR4"))
    s += b"\r\n" + f"AMD {chip.upper()} FSC VBIOS".encode() + b"\0"
    m.put(0x0100, s)
    # PCI data structure
    m.put(0x01C0, b"PCIR" + struct.pack("<HHHHB", 0x1002, did, 0, 0x18, 0) + b"\x00\x00\x03"
          + struct.pack("<HHBBH", SIZE // 512, 0, 0, 0x80, 0))
    m.put(0x0200, b"ATOMBIOSBK-AMD VER017.001.000.000.000001\0")
    m.put(0x0300, f"{chip.upper()}_FSC.CFG".encode() + b"\0" + b"CL000000\0" + b"00000001\0")
    # ---- atom_rom_header_v2_2
    h = 0x0400
    m.hdr(h, 0x28, 2, 2)
    m.put(h + 4, b"ATOM")
    m.u16(h + 0x08, 0xC000)                   # bios_segment_address
    m.u16(h + 0x0C, 0x0300)                   # configfilenameoffset
    m.u16(h + 0x18, 0x1002)                   # subsystem vendor
    m.u16(h + 0x1A, ssid)
    m.u16(h + 0x1C, 0x01C0)                   # pci_info_offset
    m.u16(h + 0x1E, 0x0440)                   # master command table
    m.u16(h + 0x20, 0x0500)                   # master data table
    # ---- atom_master_command_function_v2_1 (0xA6): only asic_init
    m.hdr(0x0440, 0xA6, 2, 1)
    m.u16(0x0440 + 0x04, 0x0580)
    # ASIC_Init: header (size 7, frev 2, crev 1, WS 0, PS 0) + EOT.  The model
    # presents the post-initialised state itself (BIOS_SCRATCH_7 ASIC_INIT_COMPLETE).
    m.put(0x0580, bytes([0x07, 0x00, 0x02, 0x01, 0x00, 0x00, 0x5B]))
    # ---- atom_master_data_table_v2_1 (0x4A)
    d = 0x0500
    m.hdr(d, 0x4A, 2, 1)
    m.u16(d + 0x0C, 0x0600)                   # firmwareinfo
    m.u16(d + 0x14, 0x0680)                   # smu_info
    m.u16(d + 0x1A, 0x06A0)                   # vram_usagebyfirmware
    m.u16(d + 0x40, 0x0700)                   # integratedsysteminfo
    # ---- atom_firmware_info_v3_1
    f = 0x0600
    m.hdr(f, 0x48, 3, 1)
    m.u32(f + 0x04, 0x00011001)               # firmware_revision
    m.u32(f + 0x08, 20000)                    # bootup sclk 200 MHz (10 kHz units)
    m.u32(f + 0x0C, 120000)                   # bootup mclk 1200 MHz (DDR4-2400)
    m.u32(f + 0x10, 0)                        # firmware_capability
    m.u32(f + 0x18, 0x4C)                     # bios_scratch_reg_startaddr (NBIO BIOS_SCRATCH_0)
    m.u16(f + 0x1C, 800)                      # bootup vddc mV
    # ---- atom_smu_info_v3_1
    u = 0x0680
    m.hdr(u, 0x1C, 3, 1)
    m.u8(u + 0x04, 0x0A); m.u8(u + 0x05, 0x0A)   # smuip min/max ver (SMU 10)
    m.u32(u + 0x10, 10000)                    # core_refclk_10khz: 100 MHz -> 25 MHz xclk
    m.put(u + 0x14, b"\xFF" * 8)              # gpio bits: none
    # ---- vram_usagebyfirmware_v2_1: nothing reserved (20 KiB default scratch)
    m.hdr(0x06A0, 0x0C, 2, 1)
    # ---- atom_integrated_system_info_v1_11 (0x400)
    i = 0x0700
    m.hdr(i, 0x400, 1, 11)
    m.u8(i + 0x2A, 0x1A)                      # memorytype: DDR4
    m.u8(i + 0x2B, 2)                         # umachannelnumber: dual channel
    m.u8(SIZE - 1, (-sum(m.b[:SIZE - 1])) & 0xFF)   # legacy option-ROM checksum
    return bytes(m.b)

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--chip", default="raven", choices=sorted(CHIPS))
    ap.add_argument("--vram-mb", type=int, default=256)
    ap.add_argument("out")
    a = ap.parse_args()
    open(a.out, "wb").write(build(a.chip, a.vram_mb))

if __name__ == "__main__":
    main()
