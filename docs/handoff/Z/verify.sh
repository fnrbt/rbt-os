#!/usr/bin/env bash
set -u
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackZ; export TMPDIR=$S/tmp; mkdir -p $TMPDIR
R=/home/dave/Dev/fsc; DN=$R/tools/build/dn; B=$R/tools/build/b
step() { echo "=== $1 $(date +%T)"; }
step "1 build compiler/fsc.fsproj (shared tree)"; (cd $R && $DN build compiler/fsc.fsproj -nodeReuse:false -v:q 2>&1 | tail -3); ls -la $R/bin/Debug/net10.0/fsc $R/bin/Debug/net10.0/fsc.dll
step "2 old-layout fsc at 59ed052"; rm -rf $S/old; git clone -q $R $S/old && git -C $S/old checkout -q 59ed052 && (cd $S/old && $DN build fsc.fsproj -nodeReuse:false -v:q 2>&1 | tail -2)
step "3 EFI identity old vs new fsc"; mapfile -t F < <(cd $R && grep -v '^\s*#' os/files.txt | sed 's/#.*//' | tr -s ' \t' '\n' | grep .)
(cd $R && $B slot -- dotnet $S/old/bin/Debug/net10.0/fsc.dll --emit-pe $S/old.efi "${F[@]}" > $S/old_efi.log 2>&1; echo old rc=$?)
(cd $R && $B slot -- dotnet $R/bin/Debug/net10.0/fsc.dll --emit-pe $S/new.efi "${F[@]}" > $S/new_efi.log 2>&1; echo new rc=$?)
ls -la $S/old.efi $S/new.efi; cmp $S/old.efi $S/new.efi && echo "EFI IDENTICAL"
step "4 b build efi"; (cd $R && $B build efi 2>&1 | tail -3)
step "5 Core tests"; (cd $R && $DN test fakegpu/Core/Tests -nodeReuse:false -v:q 2>&1 | tail -5)
step "6 repro.sh"; (cd $R && bash harness/fsc/repro.sh $R/bin/Debug/net10.0/fsc 2>&1 | tail -4)
step "7 noalloc"; (cd $R && bash harness/noalloc/run.sh $R/bin/Debug/net10.0/fsc 2>&1 | tail -3)
step "8 w selftest"; (cd $R && tools/wave/w selftest Z - --test 'tools/build/b path fsc' 2>&1 | tail -6)
step "9 git status"; git -C $R status --porcelain
step done
