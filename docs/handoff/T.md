# Track T handoff (fakehid: touchpad, EC, OS input; laptop devices)

## Owns
- fakehid/ (except Native EC bits shared with P): Core (Bus, I2cHid, Gesture, Ptp, Gpio, DwI2c, Lpss, Model, Ec),
  harness (gen_ssdt.py, gen_ssdt_ec, verdict.py, os_verdict.py, ec_os_verdict.py, evcap.c, gestures/),
  multi hooks fakehid/multi/{touchpad,ec}, fakehid/osdev/{build_efi.sh,wave_test.sh}.
- OS: os/input.fs (input event rings API, agreed with L), os/acpi_scan.fs, os/lpss_i2c.fs, os/pch_gpio.fs,
  os/i2c_hid.fs (I2C-HID PTP driver, MT protocol B into input.fs), os/ec.fs (ACPI EC driver proc, ring-only to P's ACPI service).

## Landed
- T/1214-215348 (wave 1214-224130): touchpad OS driver files, EC model/SSDT/OS driver, multi ec hook, wave tests.
- T/1214-235015-4149470 (wave 1215-005724): os/input.fs, i2c_hid on input rings, ec.fs on P's service rings
  (EC_RW kind 20 served, EC_UP/REG_DONE, GPE_REGISTER with own-SCI fallback), files moved fakehid/osdev -> os/.

## Pending sets
- None of T's. (LU 1215-032842-2181135 is L's, consumes T's input rings; it removes a duplicate tpdStart/ecStart.)

## Unsubmitted work
- handoff/T/overlay/ : ELAN second touchpad (model, Model flag, Core tests, SSDT variant). Earlier revision passed Core tests; final edits unbuilt. See overlay/NOTES.txt.
- handoff/T/irqwait.fs.held : held irqwait refactor (not submitted, optional).
- handoff/T/scripts/ : acbat.sh (battery/AC Linux-vs-OS comparison with P's service), svc_test.sh / t2_test.sh
  (private EFI + multi runs, SPECS like "q35:ec pc:ec q35:touchpad:gpio"), mktree.py (overlay materializer; ignores .wave/delete).

## Open bugs / status
- Battery/AC comparison (os acpi vs linux): failed "BAT0 present: OS 0 Linux 1" because P's service printed @AC/@BAT before
  EC_UP bound the EC. P confirmed and fixed (re-print after EC_UP _REG; GPE_REGISTER prints @GPE line), gated by P's claim
  `ACPI_DEVS="acpi ec" harness/acpi/os_test.sh q35 pc`. Re-run scripts/acbat.sh once that lands. linux acpi/ec and os ec PASS.
- fsc codegen fragility (see memory notes) applies to ec.fs/i2c_hid.fs: keep functions small.

## Next steps, in order
1. ELAN second touchpad (two-devices rule; ELAN chosen over RMI4/SMBus as cleaner):
   a. Build/run fakehid/Core/Tests with the overlay; fix.
   b. New multi hook fakehid/multi/elan/{host.sh,guest.sh} cloned from multi/touchpad: gen_ssdt --pad elan,
      model args "--pad elan --gesture G --irq apic|gpio", kmods elan_i2c (+pinctrl-tigerlake for gpio, intel-lpss-pci, idma64),
      gesture file with `start host 500`.
      guest.sh: `evcap list`; start `evcap capture "Elan Touchpad" notrigger 2000 60` in background; then suspend/resume via
      `echo devices > /sys/power/pm_test; echo freeze > /sys/power/state` (guest kernel has CONFIG_PM_DEBUG; resume starts the script);
      wait for evcap; dump /proc/interrupts.
   c. harness/elan_verdict.py (reuse verdict.py helpers): dmesg "elan_i2c ...: Elan Touchpad: Module ID: 0x0074, Firmware: 0x0003,
      Sample: 0x0005, IAP: 0x0001"; i2c client ELAN0634:00 bound to elan_i2c; evdev "Elan Touchpad" vendor 04f3 props POINTER+BUTTONPAD,
      ABS_MT X 0..3200 Y 0..2198 res 35, slots 0..4; model log suspend path (apic: power off/on; gpio ExclusiveAndWake: sleep/wake)
      + reset after resume; gesture frames: model logs "frame n=.. mode=abs contacts=.." (verdict.parse_frames matches mode=ptp only:
      extend the regex); no elan_i2c errors in dmesg.
   d. OS driver os/elan_i2c.fs: ACPI scan for ELAN0xxx (no PNP0C50), reuse lpss_i2c/pch_gpio, init sequence as Linux
      (reset, ack, desc, ids, abs mode, wake), irq -> read 34 bytes -> MT protocol B into input.fs (slot = finger index,
      y = max_y - wire). Add [ELAN] lines + os verdict like os_verdict.py. Register in os/files.txt and kernel.fs hook.
   e. wave test + submit.
2. Lid + hotkeys with P (and L for input kinds):
   - Lid: EC SSDT already has Q10 -> Notify(LID0); need P's Notify subscription for PNP0C0D and an OS consumer posting
     a new input kind 7 SW (SW_LID=0) — propose kind 7 + consumer-key encoding to L.
   - Brightness: EC queries -> Notify(GFX0/LCD, 0x86/0x87) (acpi_video) ; volume/mute: intel-hid INT33D5 (HDEM returns
     event code, Notify 0x80) or vbtn; Linux sources downloaded (hid.c, vbtn.c) to check keymap. Judge with evtest
     ("Intel HID events", "Video Bus", "Lid Switch") in the Linux guest and [INPUT] lines in the OS.
3. Re-run the battery/AC comparison (scripts/acbat.sh) when P's fixed service lands.

## External inputs
- Linux guest kernel 7.0.0-48-generic (or 6.17.0-22) host kernel modules (elan_i2c=m, PM_DEBUG=y). iasl. No firmware needed.
- Reference sources (downloaded data, not committed): drivers/input/mouse/elan_i2c_{core,i2c}.c, elan_i2c.h,
  include/linux/input/elan-i2c-ids.h, drivers/platform/x86/intel/{hid,vbtn}.c from mainline Linux.
