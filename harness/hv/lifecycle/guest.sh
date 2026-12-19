#!/bin/busybox sh
# Sourced by managed init after disk/NIC identity and CPU count are checked.
life_boot=
for life_opt in $(cat /proc/cmdline); do
  case "$life_opt" in hvboot=*) life_boot=${life_opt#*=} ;; esac
done
case "$life_boot" in 1|2) ;; *) fail 'lifecycle boot number' ;; esac

# Fixed work units on each vCPU, not a guessed CPU percentage. Only write
# one progress record per interval, so scheduling is not dominated by UART.
life_worker() {
  taskset "$((1 << $1))" awk -v g="$id" -v cpu="$1" -v boot="$life_boot" 'BEGIN {
    batches = 0; x = 1; last = -1
    while (1) {
      for (i = 0; i < 32768; i++) x = (x * 33 + i) % 65521
      batches++
      if ((getline stamp < "/proc/uptime") != 1) exit 1
      close("/proc/uptime")
      now = int(stamp + 0)
      if (now != last) {
        printf "<6>HV-SMP id=%d boot=%d cpu=%d batches=%d check=%d\n", g, boot, cpu, batches, x > "/dev/kmsg"
        close("/dev/kmsg")
        last = now
      }
    }
  }' || fail "lifecycle worker CPU $1"
}
life_worker 0 &
life_worker 1 &
if [ "$id:$life_boot" = 0:1 ]; then
  (
    # A newline is the only stimulus. The guest kernel, not the manager,
    # takes the panic and uses the configured x86 triple-fault reboot path.
    stty -F /dev/ttyS0 -echo || fail 'lifecycle UART setup'
    IFS= read -r life_input </dev/ttyS0 || fail 'lifecycle UART read'
    [ -z "$life_input" ] || fail 'lifecycle UART stimulus'
    printf '<3>HV-LIFECYCLE-PANIC id=0 boot=1\n' >/dev/kmsg
    sleep 0.1
    echo c >/proc/sysrq-trigger
    fail 'sysrq crash returned'
  ) &
fi
