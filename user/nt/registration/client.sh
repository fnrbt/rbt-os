#!/usr/bin/env bash
# One kernel-side client mirror. The actual client code belongs to another
# root. This root receives immutable raw bytes and non-executable PE views.
set -euo pipefail
nt=$1/ntoskrnl
# The hosted client has no NT-owned hardware page hierarchy. Only for this
# exact bound section, let ARM3 derive state from its prototype PTEs.
virtual=$nt/mm/ARM3/virtual.c
sed -n '1474,1619p' "$virtual" | sha256sum | grep -q '^5408be616e7d8b79b628bae3dc465384fcb02c996a40afccfab78f818bebc6c2 '
sed '1474i\extern BOOLEAN NTAPI RbtSharedVad(PEPROCESS, PMMVAD);
1513i\    if (RbtSharedVad(TargetProcess, Vad)) goto PrototypeState;
1617i\PrototypeState:
' "$virtual" > virtual.new
ps=$nt/ps/process.c
sed -n '708,714p' "$ps" | sha256sum | grep -q '^50f510c58264aaf19724a3e230cfde601cdeb3e63acde8d53527b25a5512fbe4 '
sed '708c\    if (SectionObject) { Status = PspMapSystemDll(Process, NULL, FALSE); if (!NT_SUCCESS(Status)) goto CleanupWithRef; }' "$ps" > process.new
sed -n '153,185p' "$nt/ps/psmgr.c" | sha256sum | grep -q '^784ae34da03b2b645cdb3f27c9afe5c40ff8c7ba5b5380473a93cb0e411a37f0 '
sed '12i\#include "client.h"
163s/MmMapViewOfSection/RbtMapImage/' psmgr.new > mgr.new
mv mgr.new psmgr.new
mm=$nt/mm/ARM3/procsup.c
sed -n '1217,1315p' "$mm" | sha256sum | grep -q '^3e8acdee6b096a18980cd3032370c98748ea7fb96f8227776811acea4014c9bd '
sed -n '137,145p;595,606p' "$mm" | sha256sum | grep -q '^21c6e85d32c936b1b6f8bcc9621de9004d7286b8f51a57712f0de1427f13bbb3 '
sed -n '988,1111p' "$mm" | sha256sum | grep -q '^4dda7737d39f882f88d3488c73f6ac0f8d2506929c2c688a363b3a9282b47276 '
sed -n '211,233p;1319,1485p' "$mm" | sha256sum | grep -q '^85d8888933e35d9d14d73076cc94f2b81aa73964fa945aa1b33b41bc9f3aad8e '
# The RBT grant is committed, so keep ARM3 VAD and quota bookkeeping but
# do not initialize a second hierarchy of hardware page tables or PFNs.
sed '16a\
#include "client.h"
138c\    *BaseAddress = (ULONG_PTR)(IsPeb ? RBT_PEB : RbtTebGrant());
597s/MmMapViewOfSection/RbtMapNls/;
997,1001d;1007,1015d;1033,1099d
1107i\        KeDetachProcess();
1158s/MmMapViewOfSection/RbtMapImage/
1221,1223d
1236i\    if (!RbtAcquireMirror(Process, DirectoryTableBase)) return FALSE;
1236,1306d
222c\        if (!RbtIsClientTeb(Teb) || TebEnd >= (ULONG_PTR)Teb + 2 * PAGE_SIZE) __builtin_trap();
1415d;1417d
1381i\            if (!RbtPrivateVad(Vad->StartingVpn, Vad->EndingVpn)) __builtin_trap();
1381,1383d
1401,1402d
1433i\    RbtReleaseMirror(Process);
1433,1477d' "$mm" > procsup.new
sed -n '169,185p' "$nt/ke/amd64/stubs.c" | sha256sum | grep -q '^46e08eade5405d56c1aa041abbbb2b2dfce241b875016253195e4401fe3b9cad '
sed '181c\    if (NewProcess->DirectoryTableBase[0] != OldProcess->DirectoryTableBase[0]) __builtin_trap();' "$nt/ke/amd64/stubs.c" > attach.new
# The upstream context switch has already published the thread TEB in the
# local KPCR. There is no swapgs to a client in the kernel-side domain.
sed -n '246,261p' "$nt/ke/amd64/thrdini.c" | sha256sum | grep -q '^f92dc24b6e5ffe5f6f248cd56a4e2599ca56c396bb41138abb59ff0236d03a07 '
# The first switch to a resumed thread can have a suspend APC queued.
# Route the local APC request through the existing cooperative KPCR bit.
sed -n '293,309p' "$nt/ke/amd64/thrdini.c" | sha256sum | grep -q '^d2198770d2f2ab063749c1f55514c21dcca7cd21a8c57c842e3ddc1d43accdfa '
sed '305s/HalRequestSoftwareInterrupt(APC_LEVEL)/__writegsbyte(0xc1, 1)/
253c\       if (!RbtIsClientTeb(NewThread->Teb)) __builtin_trap();
13i\#include "client.h"' thrdini.new > thread-state.new
mv thread-state.new thrdini.new
# Preserve debugger notification, native initialization APC and shared cookie.
# Only the final processor transition belongs to RBT.
sed -n '74,135p' "$nt/ps/thread.c" | sha256sum | grep -q '^d2f4c29440fde77288c769516537440637c1c8f2bbf357a5e0c6b40cdcb0c1dc '
sed -n '58,65p' "$nt/ps/thread.c" | sha256sum | grep -q '^6a8464bd1928554c5339f586a0faf79cd54ebe88d1fec89fb81a39133fe2b685 '
sed '61a\    if (__readgsbyte(0xc1)) { __writegsbyte(0xc1, 0); KiCheckForKernelApcDelivery(); }
135i\    extern VOID NTAPI RbtClientReady(PETHREAD);\
    RbtClientReady(Thread);' "$nt/ps/thread.c" > thread.new
