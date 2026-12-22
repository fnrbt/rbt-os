# busybox sh: RTL8125B (r8169) acceptance steps for the multi-device boot (see host.sh).
PORT=$(cat /etc/r8125_port 2>/dev/null)
TESTS="${NIC2_TESTS:-probe link ethtool net dhcp bulk offload stats}" NET=10.0.3 BULK_MB=2 PORT=$PORT sh /bin/r8125_guest.sh
