# fakertw89 QEMU PCI shim

This directory holds:

- `rtw89_pci_shim.c`: a minimal dedicated QEMU PCIe device (`fakertw89-pci`)
  that `dlopen()`s `libfakertw89.so` using `models/rtw89/Native/fakertw89.h`,
  registers BAR2 MMIO (64-bit, 1 MiB — matching upstream Linux `rtw89_8852ae`),
  wires `pci_dma_read`/`pci_dma_write`, configures MSI/MSI-X/level-INTx, and
  exposes config-space forwarding for PM/PCIe/AER/LTR and FLR.
- `test_shim_dlopen.c`: standalone host C ABI test harness that `dlopen()`s
  `libfakertw89.so` directly (no QEMU required) and verifies the full C ABI,
  firmware download (CRC32), H2C/C2H echo, TX/RX net hooks, INTx/MSI delivery,
  control commands, and reset recovery.

## Recommended QEMU path (no QEMU rebuild needed)

The repository's prebuilt QEMU (`models/gpu/qemu/prefix/bin/qemu-system-x86_64`)
already includes the generic `fsc-pci-model` device, which consumes the exact
same ABI exported by `libfakertw89.so`:

```bash
dotnet publish models/rtw89/Native/FakeRtw89.Native.fsproj -c Release -r linux-x64 -o models/rtw89/Native/out
models/gpu/qemu/prefix/bin/qemu-system-x86_64 ... \
  -netdev user,id=n0 \
  -device fsc-pci-model,model=$PWD/models/rtw89/Native/out/libfakertw89.so,netdev=n0,id=wifi0,log=model.log
```

`models/rtw89/run_oracle.sh` uses this path to probe the model with the Linux
`rtw89_pci` / `rtw89_8852ae` driver on `vst`.

## Host C ABI smoke test

```bash
gcc -Wall -Wextra -Werror -O2 -I../Native test_shim_dlopen.c -ldl -o test_shim_dlopen
./test_shim_dlopen ../Native/out/libfakertw89.so
```
