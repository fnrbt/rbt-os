#!/usr/bin/env python3
import argparse
import struct


def put_u16(buf, off, value):
    struct.pack_into("<H", buf, off, value & 0xFFFF)


def put_u32(buf, off, value):
    struct.pack_into("<I", buf, off, value & 0xFFFFFFFF)


def make_rom(vendor, device, size):
    if size < 4096 or size > 128 * 512:
        raise SystemExit("ROM size must be between 4KB and 64KB")
    if size % 512 != 0:
        raise SystemExit("ROM size must be a multiple of 512 bytes")

    rom = bytearray(size)
    image_len = size // 512
    if image_len > 0xFF:
        raise SystemExit("legacy option ROM size field cannot exceed 64KB")

    pcir = 0x60
    atom_header = 0x80
    cmd_table = 0xC0
    data_table = 0x140
    firmware_info = 0x220
    gfx_info = 0x300
    iio_table = 0x340
    strings = 0x380

    rom[0:2] = b"\x55\xaa"
    rom[2] = image_len
    put_u16(rom, 0x18, pcir)
    rom[0x30 : 0x30 + len(b" 761295520")] = b" 761295520"
    put_u16(rom, 0x48, atom_header)
    put_u16(rom, 0x6E, strings)
    rom[0x70] = 0
    rom[0x50 : 0x50 + len(b"05/11/26 0000")] = b"05/11/26 0000"

    rom[pcir : pcir + 4] = b"PCIR"
    put_u16(rom, pcir + 4, vendor)
    put_u16(rom, pcir + 6, device)
    put_u16(rom, pcir + 8, 0)
    put_u16(rom, pcir + 0x0A, 0x18)
    rom[pcir + 0x0C] = 0
    rom[pcir + 0x0D : pcir + 0x10] = bytes([0x00, 0x00, 0x03])
    put_u16(rom, pcir + 0x10, image_len)
    put_u16(rom, pcir + 0x12, 0)
    rom[pcir + 0x14] = 0
    rom[pcir + 0x15] = 0x80

    put_u16(rom, atom_header + 0x00, 0x24)
    rom[atom_header + 0x02] = 1
    rom[atom_header + 0x03] = 1
    rom[atom_header + 0x04 : atom_header + 0x08] = b"ATOM"
    put_u16(rom, atom_header + 0x1E, cmd_table)
    put_u16(rom, atom_header + 0x20, data_table)

    put_u16(rom, cmd_table + 0x00, 4 + 2 * 64)
    rom[cmd_table + 0x02] = 1
    rom[cmd_table + 0x03] = 1

    put_u16(rom, data_table + 0x00, 4 + 2 * 36)
    rom[data_table + 0x02] = 1
    rom[data_table + 0x03] = 1
    put_u16(rom, data_table + 0x0C, firmware_info)
    put_u16(rom, data_table + 0x20, gfx_info)
    put_u16(rom, data_table + 0x32, iio_table)

    put_u16(rom, firmware_info + 0x00, 0x60)
    rom[firmware_info + 0x02] = 1
    rom[firmware_info + 0x03] = 4
    put_u32(rom, firmware_info + 0x04, 1)
    put_u32(rom, firmware_info + 0x08, 30000)
    put_u32(rom, firmware_info + 0x0C, 30000)
    put_u32(rom, firmware_info + 0x10, 30000)
    put_u32(rom, firmware_info + 0x14, 30000)
    put_u32(rom, firmware_info + 0x18, 120000)
    put_u32(rom, firmware_info + 0x1C, 120000)
    put_u16(rom, firmware_info + 0x20, 2700)
    put_u16(rom, firmware_info + 0x22, 2700)
    put_u16(rom, firmware_info + 0x24, 10000)
    put_u16(rom, firmware_info + 0x26, 10000)
    put_u16(rom, firmware_info + 0x28, 120000)
    put_u16(rom, firmware_info + 0x2A, 120000)
    put_u16(rom, firmware_info + 0x2C, 60000)
    put_u16(rom, firmware_info + 0x2E, 60000)
    put_u16(rom, firmware_info + 0x40, 2700)
    put_u16(rom, firmware_info + 0x42, 2700)
    put_u32(rom, firmware_info + 0x44, 60000)

    # ATOM_GFX_INFO_V2_1. Polaris needs this table for gfx_v8_0_sw_init().
    put_u16(rom, gfx_info + 0x00, 12)
    rom[gfx_info + 0x02] = 2
    rom[gfx_info + 0x03] = 1
    rom[gfx_info + 0x04] = 0
    rom[gfx_info + 0x05] = 8
    rom[gfx_info + 0x06] = 4
    rom[gfx_info + 0x07] = 8
    rom[gfx_info + 0x08] = 9
    rom[gfx_info + 0x09] = 1
    rom[gfx_info + 0x0A] = 2
    rom[gfx_info + 0x0B] = 8

    # Empty indirect-I/O table. atom_index_iio() starts at table + 4.
    put_u16(rom, iio_table + 0x00, 5)
    rom[iio_table + 0x02] = 1
    rom[iio_table + 0x03] = 1
    rom[iio_table + 0x04] = 0

    rom[strings : strings + len(b"FSC-AMD-ATOM\x00")] = b"FSC-AMD-ATOM\x00"
    return rom


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("output")
    parser.add_argument("--vendor", type=lambda text: int(text, 0), default=0x1002)
    parser.add_argument("--device", type=lambda text: int(text, 0), default=0x67DF)
    parser.add_argument("--size", type=lambda text: int(text, 0), default=64 * 1024)
    args = parser.parse_args()

    rom = make_rom(args.vendor, args.device, args.size)
    with open(args.output, "wb") as out:
        out.write(rom)


if __name__ == "__main__":
    main()
