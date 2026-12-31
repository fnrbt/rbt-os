// dotnet fsi --define:ADDR64 --define:RBT scripts/test_log_journal.fsx
#load "../os/rbt_prelude.fs" "vheap_host.fs"
#load "../os/rc_attrs.fs" "../os/units.fs" "../os/raw.fs" "../os/addr.fs" "../os/arch/x64/hw.fs" "../os/arch/x64/pci.fs" "../os/time.fs" "../os/hw.fs"
#load "../os/mem.fs" "../os/arch/x64/stubs.fs" "../os/rt_str.fs" "../os/base.fs" "../os/arch/x64/cpuinfo.fs" "../os/rt_boot.fs" "../os/arch/x64/boot.fs"
#load "../os/pci.fs" "../os/ioapic.fs" "../os/page_scalar.fs" "../os/page.fs" "../os/arch/x64/mmu.fs" "../os/arch/x64/irq.fs" "../os/dev.fs" "../os/rt.fs" "../os/arch/x64/cpu.fs"
#load "../os/log_crash.fs" "../services/logging/log_reader.fs"
open LogReader
let check name b = if not b then failwith name
boot ()
logEarlyInit ()
putS "[RBT] early\n"
rtMemoryInit (pageInit ())
logPersistInit ()
rtConsoleInit ()
timeSetTscPerUs 100L
serialMemoryOnly ()
let entry source seq = read source seq |> Option.defaultWith (fun () -> failwithf "missing %d/%d" source seq)
check "early output lost when reserved RAM unavailable" (logPersistOn = 0 && (entry current 0L).Text = "[RBT] early")
let first = head current
logEvent 4 503
putS "[IWL] NVM section=1\n"
let e = entry current first
check "structured event" (e.Level = 4 && e.EventId = 503 && matches "Wi-Fi" e && matches "iwl" e && not (matches "Storage" e))
putS "[FW] iwlwifi-7265D-29.ucode\n"
check "firmware omitted from network diagnostics" (matches "Wi-Fi" (entry current (first+1L)))
// A waiter which stopped consuming must not prevent a second subscriber
// from seeing events. Exercise 64-bit tokens with identical low words.
let cell1 = pageAllocK ()
let cell2 = pageAllocK ()
let arm p token = kWr64 p 0<bytes> 3L; logWatch p token true
let disarm p = logWatch p 0L false
arm cell1 logRingPos
arm cell2 (logRingPos + 0x100000000L)
check "idle or ABA" (kRd64 cell1 0<bytes> = 3L && kRd64 cell2 0<bytes> = 1L)
disarm cell2
logRingPos <- 0x1FFFFFFFCL
logRecordHead <- 0x100000000L
logRecordCount <- 8
logRingSize <- 512
let start = head current
putS "[WLAN] joined\n"
check "split UTF8 row at 4 GiB" ((entry current start).Text = "[WLAN] joined" && logRingPos > 0x200000000L)
check "missed publication" (kRd64 cell1 0<bytes> = 1L)
let mutable cursor = logRingPos
for i in 0 .. 40 do
    arm cell2 cursor
    putS "[TEST] "; putd i; nl ()
    check "lost live cursor" (kRd64 cell2 0<bytes> = 1L)
    cursor <- logRingPos
    disarm cell2
disarm cell1
check "index overrun" (read current start = None && oldest current = head current - 8L)
check "sequence order" ([for i in oldest current .. head current - 1L -> (entry current i).Text] = [for i in 33..40 -> "[TEST] " + string i])
let large = System.String('x', 150)
for i in 1..6 do putS large; nl ()
check "byte overwrite with intact index" (head current - oldest current = 1L && read current (head current - 3L) = None)
check "latest after wrap" ((entry current (head current-1L)).Text = large)
let saved = pageAllocK ()
kZero saved 4096<bytes>
kWr32 saved 16<bytes> 4
kWr32 saved 24<bytes> 3
kWr32 saved 28<bytes> 5
for i,c in Seq.indexed "IWLfault" do kWr8 saved ((32+i)*1<bytes>) (int c)
check "truncated archive accepted" (not (installPrevious 47L 91L 1 saved 39))
check "previous archive" (installPrevious 47L 91L 1 saved 40 && oldest previous = 91L && head previous = 92L && (entry previous 91L).Text = "fault")
check "overwriting previous boot through hotplug" (not (installPrevious 48L 91L 1 saved 40))
for secret in ["PaSSword=abc"; "Authorization: Bearer abc"; "https://bob:abc@example.com/"; "token=abc"; "\u001b[1mabc"; "PSK=abc"; "secret: abc"; "ssid=abc"; "admin user=abc"; "IP 10.0.8.15"; "0a:0b:11:22:33:44"] do
    check ("unredacted: " + secret) (redactExport secret <> secret)
check "lost hardware ID" (redactExport "[PCI] 8086:095a rev=59" = "[PCI] 8086:095a rev=59")
check "lost crash PC" (redactExport "RIP=00000000088ff002" = "RIP=00000000088ff002")
printfn "PASS: early fallback, metadata, two readers, 64-bit wrap, archive, privacy"
