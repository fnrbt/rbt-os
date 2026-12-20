#!/usr/bin/env bash
# Linux x86-64, .NET 10. RBT_STDLIB points at the ordinary F# stdlib source directory.
set -euo pipefail
cd "$(dirname "$0")/../.."
[[ $(uname -sm) == 'Linux x86_64' ]] || { echo 'Requires Linux x86-64' >&2; exit 1; }
compiler=$(dirname "$(realpath "${RBTC:-$(tools/build/b path rbtc)}")")
stdlib=$(realpath -e "${RBT_STDLIB:-../rbt-compiler/stdlib}/BitConverter.fs")
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/managed-rbo.XXXXXXXX")
trap 'rm -rf -- "${work:?}"' EXIT
ulimit -c 0
if [[ $# == 1 ]]; then output=$(realpath -e "$1"); fi
cd tools/managed-rbo
dotnet build ManagedRbo.fsproj --artifacts-path "$work" -o "$work/host" -p:CompilerDir="$compiler" --nologo -v:q
host=$work/host/ManagedRbo.dll
for id in 0 1 2 3; do
    dotnet "$host" emit "$work" "$stdlib" "$id"
done
if [[ $# == 1 ]]; then
    dotnet "$host" export "$work" "$output"
else
    dotnet "$host" run "$work"
fi
