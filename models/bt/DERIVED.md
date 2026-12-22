# fakebt: assumed (not sourced) values

This file lists every value or behaviour in the model that does not come
from one of these sources:
- a verbatim descriptor dump;
- the Linux v7.0 driver sources (btusb, btintel, btmtk, net/bluetooth);
- the Bluetooth Core 5.3 specification;
- the pinned linux-firmware files.

Each entry gives where the value lives and what would confirm or correct it.
"usbmon" means a usbmon/Wireshark capture of the real dongle coming up
under Linux. "btmon" means `btmon -w` from power-on.

Sourced, and not listed below:
- AX211 descriptors: verbatim from an `lsusb -v` dump; see refs/ and the gen header.
- Intel boot flow, TLV ids and secure-send fragment types: btintel.c.
- MTK register addresses, WMT opcodes and flags, patch section layout, and the poll request: btmtk.c.
- Firmware layouts: the pinned files themselves.
- AX211 bootloader TLV values (dev rev 0, timestamp 2019.40, buildtype 1, build 38, minimum firmware 1 week 10 2014, lock bits): real-device dmesg.
- MT7922 USB topology: the usb/devices block in the btusb commit that added 13d3:3584 (refs/mt7922_3584_usbdevices.txt).

## MT7922 USB (Core/Profiles/Mt7922Bt.gen.fs)
| Assumed | Why | Confirm with |
|---|---|---|
| BOS = USB 2.0 Extension, bmAttributes 0x02 (LPM only) | bcdUSB 2.10 means a BOS exists; usb/devices does not show it | `lsusb -v` of any MT7922 |
| If 2 alt 1 EP 0x0a OUT, Int, 512 B, bInterval 1 | the usb/devices block is truncated after EP 0x8a | `lsusb -v`, or the full usb/devices output |
| bInterval values: Int 125us -> 1; Isoc 1ms -> 4 (high speed) | converted from the Ivl column | `lsusb -v` |
| iInterface = 0 on all interfaces; string indices 1/2/3 = Manufacturer/Product/Serial | not shown in usb/devices | `lsusb -v` |
| bMaxPower 50 (100 mA), bmAttributes 0xE0 | from MxPwr/Atr; the remote-wakeup bit is taken from Atr | already sourced, apart from the wording |
| IAD 08 0B 00 03 E0 01 01 00 (iFunction 0) | iFunction is not shown | `lsusb -v` |

## MT7922 vendor behaviour (Core/Mtk.fs)
| Assumed | Confirm with |
|---|---|
| reg 0x80000008 reads 0 (not 0x7663) | usbmon of real setup |
| reg 0x80021004 = 0x00008A00 (low byte 0, so file `_1_1`); 0x70010020 flavor bit clear | usbmon, or the "HW/SW Version" dmesg plus the firmware name that was loaded |
| WMT event layout: `E4 len 02 op dlen(le16)=1+extra flag extra...` (dir byte 2) | usbmon (WMT poll replies) |
| PATCH_DWNLD section header answered with flag 0 (undone) on a cold chip, and flag 2 for a section already in RAM; data blocks answered with flag 0 | usbmon |
| FUNC_CTRL reply status 0x0404 (on) / 0x0400 (off), big-endian | usbmon (btmtk_usb_func_query path) |
| SEMAPHORE reply flag 1 = done, 2 = not done | btmtk only checks `== 2`; usbmon |
| uhw MTK_BT_SUBSYS_RST always reads with RST_DONE (0x100) set | usbmon during a reset (only exercised on error recovery) |
| ISO setting 0xfd98 {08 01} returns Command Complete with status 0 and no extra bytes | btmon of real MT7922 setup (`btmtk_usb_isointf_init` only checks for an error) |
| HCI commands sent before FUNC_CTRL on are dropped with no reply (logged as HWLINT) | real chip behaviour unknown; usbmon of a misbehaving host |
| zero-length reply to the WMT poll when no event is pending | btmtk comment says so; usbmon timing |
| MSFT features 0x3F, no event prefix | btmon of `MSFT Read Supported Features` |
| AOSP vendor caps: v1.00, max_advt 16, RPA offload 1, filtering 1, max_filter 16, BQR 1, all other fields 0 | btmon of `LE Get Vendor Capabilities` (0xfd53) |
| Identity (Core/Chips.fs mt7922Ident): copied from AX211 except manufacturer 70, ACL 1021x6, SCO 240x8, LE ACL buffers shared (0), 16 adv sets | btmon of the HCI init (Read Local Version/Features/Commands/Buffer Size, LE equivalents) |
| default BD_ADDR 00:0C:22:3F:7A:5C (model-chosen; MediaTek OUI not verified) | none needed; command-line `--addr` |

## Intel AX211 vendor behaviour (Core/Intel.fs)
| Assumed | Confirm with |
|---|---|
| CNVi BT id 0x00370018 (platform 0x37, variant 0x18); CNVr BT 0 | real `Intel Read Version` TLV dump (btmon of the bootloader stage); dmesg does not print it |
| operational build = 0x15D00 \| fw_build_num, git sha 0x5c1a8d2b | btmon of the operational version read; the "Firmware timestamp ... build N" dmesg line |
| Secure Send: one CC (ncmd 1) per fragment on the bulk IN pipe | btintel_recv_event / bootloader usbmon |
| Secure Send Result event `FF 05 06 res 09 FC 00`, sent 5 ms after the last data fragment | usbmon |
| CSS header version must be 0x00010000, otherwise HWLINT | sfi headers in linux-firmware (holds for the pinned file) |
| boot takes 15 ms after Intel Reset; bootup event `FF 06 02 00 01 00 rt 00 00` | dmesg "Device booted in N usecs" of a real unit (real ~ 10-20 ms); usbmon |
| reset to bootloader (boot_option 0, reset type 1) re-enumerates after 50 ms | usbmon / dmesg on `hciconfig reset` in the bootloader-reset path |
| commands other than read version, secure send, reset and HCI_Reset in the bootloader get Unknown Command | real bootloader behaviour unknown |
| fseq (0xfcb3) reply contents (status 0, versions 0x00010000, CNVi/CNVr tops) | btmon (btintel_print_fseq_info output in dmesg) |
| debug features (0xfca6) page 1 byte 0 = 0x3F (telemetry exception formats), max page 2; 0xfca1 trace enable accepted | btmon of a real AX211 init (btintel_register_devcoredump_support) |
| offload use cases (0xfc86) all zero, so no HFP offload | btmon |
| MSFT features 0x1F, no event prefix | btmon |
| Identity (Chips.fs ax211Ident): LMP/HCI 0x0C, subver 0, features, LE features 0x597F, LE states, buffers 1021x4 / 96x6 / 251x12, list sizes 25, 12 adv sets, 1650 adv data | btmon of HCI init on a real AX211 |
| default BD_ADDR 00:14:3F:7A:2B:31 (model-chosen) | none needed |
| full-speed device (speedmask full) | the lsusb dump speed line / usb/devices Spd=12 |

## Controller / radio timings and orderings (Core/Controller.fs, Core/Air.fs)
| Assumed | Confirm with |
|---|---|
| inquiry responses arrive 20-400 ms after the start (PRNG, seeded from BD_ADDR) | spec allows 0-1.28 s; real captures vary |
| BR/EDR link latency 1.25 ms; LE link latency = connection interval | air-model choice; spec timing only bounds it |
| Number Of Completed Packets: one event per ACL packet, sent after the link latency | btmon of real controllers (they batch) |
| scan tick 50 ms; each advertiser reported at most once per its interval; filter_dup keyed on addr + data | btmon of a real scan |
| RSSI = 8 dBm tx - 55 dB loss (default); in range if >= -95 dBm | model choice |
| legacy advertising stays disabled after a connection is made from it (not resumed) | spec 7.8.9 behaviour; matches real controllers |
| LE connection: (Enhanced) Conn Complete, then Channel Selection Algorithm (#2), then AdvSetTerminated on the advertiser (ext adv only) | btmon of a real LE connect |
| central starts LL version exchange, and Length Request when default TX octets > 27; PHY request picks 2M when both sides allow it | real LL captures (sniffer) / btmon side effects |
| LTK mismatch -> link dropped with MIC failure (0x3D) after one link latency | spec behaviour; timing assumed |
| LE Set Data Length: request is sent on the next tick, Data Length Change only if values change | btmon |
| adv interval floor 0x20 (20 ms) for reporting | spec minimum |

## USB suspend and reset (Core/UsbDevice.fs)
| Assumed | Confirm with |
|---|---|
| with DEVICE_REMOTE_WAKEUP on and IN data waiting, resume is signalled every 5 ms until the host reads the data or clears the feature | the model is not told when the port suspends, so the first signal can come sooner than the 5 ms of bus idle USB 2.0 7.1.7.7 requires; usbmon with timestamps of an autosuspended dongle for the real delay |
| a bus reset discards events and ACL data not yet read by the host; controller state is kept | usbmon across a USB reset with an event pending |
| MT7922 interface 2: EP 0x8a always NAKs and EP 0x0a discards, because no CIS/BIS is modelled | usbmon of an idle MT7922 after setup |

## Simulated peer (Core/Peer.fs)
| Assumed | Confirm with |
|---|---|
| IO cap NoInputNoOutput (Just Works), SSP auth req 0x04 (general bonding, no MITM) | design choice (configurable) |
| SMP: responder only, SC required, no key distribution | design choice; BlueZ accepts a missing IRK/CSRK |
| SDP: one Serial Port record (RFCOMM ch 1); RFCOMM itself is not implemented | design choice; BR/EDR `connect` will report no usable profile |
| GATT DB: GAP (name, appearance) + empty GATT service | design choice |
| L2CAP info: ext features 0x80 (fixed channels), fixed channels mask 0x02 (signalling only; no BR/EDR SMP, so no CTKD) | design choice |

Remove an entry once a capture confirms it, noting the capture's hash
(never commit the capture itself if it carries real MACs or names).
