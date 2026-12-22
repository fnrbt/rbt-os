# fakewifi Intel models: where each value comes from

Every behaviour the model shows that is not read directly from the firmware
image or from a real AX211 dump is listed here, with its source. "Real trace"
means the AX200 (22000 family, cc-a0 fw 77, Linux 7.0) vfio trace in
`harness/hwtrace/traces/`. That part is a different family from the so-a0/gf
CNVi, so its values carry over only where the mechanism is shared.

## Platform coverage

`IWL_PLATFORM` selects the same PCI function and firmware in the Linux and
native harnesses. The Linux reference below is iwlwifi in Linux 7.0; Linux
runs use the distribution driver, not a patched copy.

| platform | firmware | behaviour and source |
|---|---|---|
| `8260`, `8265` | `8000C-36`, `8265-36` | Dual-band station. FH service-channel transfers, section progress and TFDs follow `pcie/gen1_2/trans.c` and `iwl-fh.h`. Both CPU banks are checked against each supplied image (INIT and runtime); runtime paging follows `fw/paging.c`. ALIVE v3 and cache reads use `fw/api/alive.h` and `fw/api/nvm-reg.h`. Extended NVM (two chains, dual-band 11ac, configured MAC) and the calibration records replayed per `iwl-phy-db.c` are synthetic. Legacy PHY/MPDU notifications and TX responses follow `mvm/rx.c`, `mvm/tx.c` and `fw/api/{rx,tx}.h`. |
| `ax200` | `cc-a0-77` | Dual-band station. Context v1 and the DRAM map follow `pcie/ctxt-info.c`; no IML or PNVM. The 45.6 ms ALIVE delay comes from the AX200 trace. The v4 NVM response keeps the fixed 110-slot layout but advertises only the 2.4 and 5 GHz channels. |
| `ax210`, `adl-p`, `adl-s` | `ty-a0-gf-a0-89`, `so-a0-gf-a0-89` | Tri-band station. Context v2, IML and PNVM; timing estimates below. |

`models/wifi/harness/iwl_power.sh` uses the simulated AP's queue and a delayed
TCP echo to check TIM wake and power-save restoration. `WIFI_CHIP=mt7922`
selects the MediaTek radio. `WIFI_SCENARIO=rfkill` cycles the radio,
`roam` changes BSSID without a new DHCP request, and `outage` removes the
entire ESS before bringing back a different BSSID. These are simulated
radio tests, not measurements of physical power consumption.

## Measured on real hardware and applied (shared mechanism)

| behaviour | value | source |
|---|---|---|
| MSIX_FH_INT_MASK_AD writable bits | 0x002BFFFF; other bits read 0 | real trace: a write of 0xfffffff8 reads back 0x2bfff8 |
| MAC_CLOCK_READY after INIT_DONE from a cold MAC | 0.6 ms | real trace: 16 polls, 0.6 ms |
| MASTER_DISABLED after STOP_MASTER | 30 µs | real trace: about 40 µs, 2 polls |
| ALIVE on the non-RX vector (HW cause), RX on vector 0 | as configured by IVAR | real trace |
| PCI config space, capabilities | real AX211 `lspci -vvv` dump | `Native/` pci caps |

## Derived (no AX211 sample)

| behaviour | value | derivation |
|---|---|---|
| IML done (IML HW cause, LTR_LAST_MSG) after UREG_CPU_INIT_RUN | 25 ms | driver comment in `iwl_pcie_spin_for_iml`: "in practice, this seems to complete in around 20-30ms" |
| IML → ALIVE | 20 ms (ALIVE about 45 ms after CPU_INIT_RUN) | real trace, AX200: ALIVE 45.6 ms after CPU_INIT_RUN |
| PNVM_INIT_COMPLETE after the PNVM doorbell | 2 ms | estimate |
| INIT_COMPLETE_NOTIF after NVM_ACCESS_COMPLETE | 2 ms | estimate |
| MCC_UPDATE response `cap` | 40/80/160 MHz allowed (+ MCS 8/9 where the version has those bits) for every MCC, encoded per response version | cfg80211's world and EU/US rules allow 80/160 MHz on 5 GHz; the per-channel width flags of the profile still apply. A real AX211 MCC dump would settle per-country values |

During the IML wait the driver spins on HW_INT_CAUSES and LTR_LAST_MSG.
The loop is bounded by time, so the number of reads scales with the IML
duration and with guest speed. That is driver behaviour, not a model artefact.

## Unknown: reset values (the 22000 value is listed, the model keeps 0)

The driver only reads, modifies and writes these registers back, so its
decisions do not depend on them. They stay 0 until an so-a0 sample exists.

| register | model | 22000 (AX200) value |
|---|---|---|
| CSR_HW_IF_CONFIG_REG | 0 | 0x18880000 (bits 19, 23, 27, 28) |
| CSR_GP_CNTRL | 0x08000000 | 0x08040000 (bit 18 is undocumented and clears once the firmware runs) |
| CSR_RESET | 0 | 0x00000010 |
| CSR_GIO_CHICKEN_BITS | 0 | 0x07800200 |
| CSR_DBG_HPET_MEM_REG | 0 | 0xffff0500 |
| CSR_GIO_REG | 0 | 0x001f0046 (PCIe link / L0s state) |
| CSR_MAC_SHADOW_REG_CTRL | 0 | 0x802fffff |
| CSR_MAC_ADDR0/1_STRAP | 0 | 0xd55555d5 (unprogrammed; both values make the driver fall back to OTP) |
| CSR_LTR_LAST_MSG before the IML | 0 | not sampled (the 22000 family has no IML) |

## Not covered on purpose: MSI-only interrupts

The model offers the real AX211 capability list: MSI at 0xD0 and MSI-X at 0x80. On this
device Linux always takes MSI-X. Linux has no switch that turns off MSI-X alone:
`pci=nomsi` disables both and is covered (INTx). The iwlwifi MSI fallback runs only when MSI-X
allocation fails, so testing it would mean hiding a capability the real device has. That
would break the fidelity rule, so the model has no such option. An OS MSI-only path should
be tested on a device that really offers only MSI.
