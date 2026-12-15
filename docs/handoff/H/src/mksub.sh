#!/bin/bash
# Assemble the submission overlay (fresh copies of shared files + my edits)
set -e
H=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackH
R=/home/dave/Dev/fsc
S=$H/sub; rm -rf $S; mkdir -p $S/os $S/scripts $S/harness/hv
cp $H/ov/os/{vmx.fs,hv_dev.fs,hv_virtio.fs,hv_vmm.fs,HYPERVISOR.md} $S/os/
cp $H/ov/scripts/hv_stubs.{S,sh} $S/scripts/
cp $H/ov/harness/hv/*.sh $S/harness/hv/
python3 - "$R" "$S" <<'PY'
import sys
R,S=sys.argv[1],sys.argv[2]
k=open(R+'/os/kernel.fs').read()
a=k.index('// --- Hypervisor init (Intel VMX or AMD SVM) ---')
b=k.index('    putS "[HV] init skipped', a); b=k.index('\n',b)+1
while k[b]=='\n': b+=1
k=k[:a]+k[b:]
m='// --- Crash tests (QEMU fw_cfg opt/fsc/debug) ---'
assert k.count(m)==1
k=k.replace(m,'// --- Hypervisor: a VMM proc per guest, only with fw_cfg opt/fsc/hv (track H) ---\nhvBoot ()\n\n'+m)
open(S+'/os/kernel.fs','w').write(k)
f=open(R+'/os/files.txt').read()
assert 'os/vmx.fs\n' in f
f=f.replace('os/vmx.fs\n','os/vmx.fs\n# hypervisor: platform devices, virtio-mmio + backends, VMM proc (track H)\nos/hv_dev.fs\nos/hv_virtio.fs\nos/hv_vmm.fs\n')
open(S+'/os/files.txt','w').write(f)
PY
diff $R/os/kernel.fs $S/os/kernel.fs || true
diff $R/os/files.txt $S/os/files.txt || true
