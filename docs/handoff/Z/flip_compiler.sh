#!/usr/bin/env bash
# flip_compiler.sh REPO: move the compiler into compiler/ and update consumers.
# Root *.fs + fsc.fsproj -> compiler/, test_*.fsx -> compiler/tests/,
# fuzz_join.py -> compiler/tools/, REVIEW_NOTES.md -> docs/review-notes.md.
# Build output stays at REPO/bin/Debug/net10.0/fsc via compiler/Directory.Build.props.
# Leaves everything staged (no commit); prints remaining old-path references.
# b and w (tools/build, tools/wave) are R's and are edited by R, not here.
set -euo pipefail
R="$1"; cd "$R"
mkdir -p compiler/tests compiler/tools
git mv -k -- *.fs fsc.fsproj compiler/
git mv -k -- test_*.fsx compiler/tests/
git mv -k -- fuzz_join.py compiler/tools/
[[ -e REVIEW_NOTES.md ]] && git mv REVIEW_NOTES.md docs/review-notes.md
cat > compiler/Directory.Build.props <<'EOF'
<Project>
  <!-- The compiler lives in compiler/, but its build output stays at the repo
       root's bin/Debug/net10.0/fsc[.dll], the path every script and track uses.
       (Must be a .props file: BaseOutputPath is read before the project body.) -->
  <PropertyGroup>
    <BaseOutputPath>$(MSBuildThisFileDirectory)../bin/</BaseOutputPath>
  </PropertyGroup>
</Project>
EOF
grep -q EnableDefaultItems compiler/fsc.fsproj || sed -i 's|^\(    <NoWarn>.*</NoWarn>\)$|\1\n    <!-- Compile items are explicit; default globs would walk the whole repo -->\n    <EnableDefaultItems>false</EnableDefaultItems>|' compiler/fsc.fsproj
grep -q EnableDefaultItems compiler/fsc.fsproj

# consumers
sed -i 's|cp "\$ROOT"/\*\.fs "\$ROOT/fsc\.fsproj" "\$d/src/"|cp "$ROOT"/compiler/*.fs "$ROOT/compiler/fsc.fsproj" "$d/src/"|' fakegpu/harness/check_all.sh
# check_all fsc-tests: list tests in compiler/tests (names stay test_x)
sed -i 's#^    ls test_\*\.fsx | xargs -P 6 -I{} bash -c .$#    ls compiler/tests/test_*.fsx | xargs -P 6 -I{} bash -c \x27#; s#^        f={}; b=\${f%\.fsx}; mkdir -p#        f={}; b=$(basename "${f%.fsx}"); mkdir -p#; s#every test_\*\.fsx with#every compiler/tests/test_*.fsx with#' fakegpu/harness/check_all.sh
grep -q 'ls compiler/tests/test_\*.fsx' fakegpu/harness/check_all.sh
sed -i 's|--project fsc\.fsproj|--project compiler/fsc.fsproj|g; s|builds and runs fsc\.fsproj|builds and runs compiler/fsc.fsproj|' \
    scripts/run_fake_gpu_ivshmem.sh scripts/run_fake_gpu_vfio_user.sh
sed -i 's|"\$R/test_gc_simple\.fsx"|"$R/compiler/tests/test_gc_simple.fsx"|g' harness/fsc/repro.sh
sed -i 's|"\$FSC" test_crypto_host\.fsx|"$FSC" compiler/tests/test_crypto_host.fsx|; s|(test_crypto_host\.fsx)|(compiler/tests/test_crypto_host.fsx)|' harness/fsc/crypto.sh
sed -i 's|Include="\.\./\.\./\(Crypto[A-Za-z]*\.fs\)"|Include="../../compiler/\1"|' harness/cryptotest/CryptoTest.fsproj
sed -i 's|usage: fuzz_join\.py|usage: compiler/tools/fuzz_join.py|' compiler/tools/fuzz_join.py
# "dotnet run -- ..." hints in comments/echo lines (run from the repo root)
grep -rlZ 'dotnet run -- ' os examples docs 2>/dev/null | xargs -0 -r sed -i 's|dotnet run -- |dotnet run --project compiler -- |g'
sed -i 's|dotnet build fsc\.fsproj|dotnet build compiler/fsc.fsproj|g; s|--project fsc\.fsproj|--project compiler/fsc.fsproj|g' docs/review-notes.md
git add -A -- compiler fakegpu/harness/check_all.sh scripts harness os examples docs

echo "--- remaining references to old compiler paths (outside tools/build, tools/wave):"
git grep -nE '(^|[^/a-z])fsc\.fsproj|\$ROOT/\*\.fs|\.\./\.\./Crypto|(^|[ "/(])test_[a-z0-9_]+\.fsx' -- . ':!compiler' ':!tools/build' ':!tools/wave' ':!gpu' | grep -v 'compiler/' || true
