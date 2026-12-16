#!/usr/bin/env bash
exec /usr/bin/qemu-system-x86_64 -enable-kvm -cpu host "$@"
