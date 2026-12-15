# busybox sh: igc acceptance steps for the multi-device boot (see host.sh).
PORT=$(cat /etc/igc_port 2>/dev/null)
TESTS="${NIC_TESTS:-link ethtool net bulk selftest stats}" BULK_MB=2 PORT=$PORT sh /bin/igc_guest.sh
if grep -q "^1$" /sys/class/net/*/carrier 2>/dev/null; then echo "MULTI-NIC OK"; else echo "MULTI-NIC FAIL no carrier"; fi
