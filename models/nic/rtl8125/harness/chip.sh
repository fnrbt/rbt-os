# shellcheck shell=bash
# Select the same PCI identity and Linux PHY firmware for both VM harnesses.
RTL_CHIP=${RTL_CHIP:-8125b}
rtl_firmware=rtl8125b-2.fw.zst
case $RTL_CHIP in
    8125b) rtl_device_id=8125 ;;
    e3000) rtl_device_id=3000 ;;
    8168h) rtl_device_id=8168; rtl_firmware=rtl8168h-2.fw.zst ;;
    *) echo "unsupported RTL_CHIP=$RTL_CHIP" >&2; return 1 ;;
esac
rtl_device_args="--device-id 0x$rtl_device_id"
if [[ $RTL_CHIP = e3000 ]]; then
    # Dell Killer E3000: PCI rev 06, RTL8125B XID 641 under Linux r8169.
    rtl_device_args+=" --revision 0x06 --subsys 1028:0cd6"
fi
