import sys
p=sys.argv[1]
s=open(p).read()
def rep(a,b):
    global s
    assert a in s, a
    s=s.replace(a,b,1)
rep('''    elif port = 0x80 || port = 0xED then 0xFF
''','''    elif port = 0x80 || port = 0xED then 0xFF
    elif port >= HV_PM_BASE && port < HV_PM_BASE + 12 && ptrRead64 (vm + VM_ACPI) = 1 then vmPmRead vm port size
''')
rep('''    elif port = 0x80 || port = 0xED || port = 0x60 then ()
''','''    elif port = 0x80 || port = 0xED || port = 0x60 then ()
    elif port >= HV_PM_BASE && port < HV_PM_BASE + 12 && ptrRead64 (vm + VM_ACPI) = 1 then
        if vmPmWrite vm port size x = 1 then
            putS "[HV] guest entered S5 (power off)\\n"
            ptrWrite64 (vm + VM_STATE) 1
''')
rep('''    let mutable n = vmPutStrAt cl "console=ttyS0,115200 earlyprintk=serial,ttyS0,115200 nokaslr acpi=off pci=off no_timer_check tsc=reliable rdinit=/init panic=-1 i8042.noaux i8042.nokbd"
''','''    let mutable n = vmPutStrAt cl "console=ttyS0,115200 earlyprintk=serial,ttyS0,115200 nokaslr pci=off no_timer_check tsc=reliable rdinit=/init panic=-1 i8042.noaux i8042.nokbd"
    // ACPI (opt/fsc/hv/acpi): RSDP via boot_params, else the MP table only
    if ptrRead64 (vm + VM_ACPI) = 1 then
        let rsdp = vmBuildAcpi (vmHost vm HV_ACPI_GPA) (ptrRead64 (vm + VM_NVCPU))
        ptrWrite64 (bp + 0x070) rsdp
    else n <- n + vmPutStrAt (cl + n) " acpi=off"
''')
rep('''    vmE820 bp 2 0xF0000 0x10000 2
''','''    vmE820 bp 2 0xE0000 0x20000 2
''')
# VM_ACPI flag: set in hvVmmProc from fw_cfg
rep('''            ptrWrite64 (vm + VM_NVCPU) ncpu
            let mutable i = 0''','''            ptrWrite64 (vm + VM_NVCPU) ncpu
            ptrWrite64 (vm + VM_ACPI) (if hvFwcfgNum "opt/fsc/hv/acpi" = 1 then 1 else 0)
            let mutable i = 0''')
rep('''let HV_TEST_GPA = 0x100000
''','''let HV_TEST_GPA = 0x100000
let VM_ACPI = 0x2B88            // 1 = ACPI tables + PM fixed hardware
''')
# power button on compositor CLOSE: VMM gets VIO_CODE_PWRBTN from the gpu backend
rep('''            elif x &&& 0xF000 = VIO_CODE_CFG then''','''            elif x &&& 0xF000 = VIO_CODE_PWRBTN then
                if ptrRead64 (vm + VM_ACPI) = 1 && ptrRead64 (vm + VM_STATE) = 0 then vmPowerButton vm
            elif x &&& 0xF000 = VIO_CODE_CFG then''')
open(p,'w').write(s)
