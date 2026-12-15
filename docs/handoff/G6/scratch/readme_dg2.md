
## Second GPU: Intel DG2 / Arc (`--platform dg2`)

`--platform dg2` (launcher: `PLATFORM=dg2`) models a discrete Intel Arc
A-series card. It has local memory (LMEM) behind BAR2, GuC submission,
GSC/HuC firmware, flat CCS, and an XE_HPD display with Synopsys PHYs. All
DG2 code is gated on `g.Desc.IsDgfx`. The ADL paths are unchanged. The
DG2-only units are in `Core/Dg2.fs`, which is registered as an MMIO handler.

**Device ID and SKU.** Pick a SKU with `--dg2-sku g11|g12|g10`.
| sku | device | part | LMEM | DSS | source |
|---|---|---|---|---|---|
| `g11` (default) | 8086:56A5 rev 05 | Arc A380 (DG2-G11) | 6 GiB | 8 | brief target; PCI caps and REBAR from a real A380 `lspci -vvv`; fuse masks are **[DERIVED]** because no G11 i915 log was available |
| `g12` | 8086:56A3 rev 01 | DG2-G12 | 6 GiB | 16 | Intel i915 CI `bat-dg2-14` boot log (drm-tip CI_DRM_19642) |
| `g10` | 8086:56A0 rev 08 | DG2-G10 (A770-class) | 16 GiB | 32 | Intel i915 CI `bat-dg2-8` boot log |

The A380 is the target and the default. Development diffs against `g12`
because its dmesg can be checked line by line against a real Intel CI boot
with `drm.debug`: LMEM region and stolen-local placement, WOPCM, fuses,
SPI VBT ports, DMC/GuC versions and the GuC `param[5]` devid/rev. `g11`
shares that SKU's register model and changes only the IDs, fuses and DSS
count.

**LMEM.** `--lmem-gb N` overrides the size. Keep it small in sweeps: every
LMEM page that is touched is real host RAM and counts toward `B_VM_MEM`.
The QEMU device (ABI draft 9) maps BAR2 to RAM that is shared with the
model. Without that, the model serves BAR2 from a sparse store.
`--rebar` exposes the Physical Resizable BAR capability at 0x420, with
sizes from 256M up to the LMEM size. Without it, BAR2 stays a 256 MiB
small BAR. Real i915 then logs "Failed to resize BAR2", which is also what
a real small-BAR system shows.

**Known gaps.** Flat-CCS data is stored uncompressed. The CCS state is
tracked, but the raw compressed encoding is not modelled.
