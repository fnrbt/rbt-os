#!/usr/bin/env bash
# Run test_orbit_guest.fsx: test_orbit_guest.sh HOST-DIRECTORY ORBIT.rbo OUTPUT-DIRECTORY
#
# The SDK's F# Interactive loads its own FSharp.Core, which can be older than the one that
# ManagedRbo.dll in HOST-DIRECTORY was compiled against. This runs a private copy of F#
# Interactive with the host's FSharp.Core instead. The SDK itself is not modified.
set -euo pipefail
[[ $# -eq 3 ]] || { echo "usage: $0 HOST-DIRECTORY ORBIT.rbo OUTPUT-DIRECTORY" >&2; exit 2; }
host=$(realpath -e -- "$1")
bundle=$(realpath -e -- "$2")
output=$(realpath -m -- "$3")
cd "$(dirname "$0")/.."
[[ -f $host/FSharp.Core.dll ]] || { echo "No FSharp.Core.dll in $host" >&2; exit 1; }

# The selected SDK. Lines of the list look like: 10.0.116 [/usr/lib/dotnet/sdk]
version=$(dotnet --version)
installed=$(dotnet --list-sdks)
sdks=
while read -r candidate folder; do
    if [[ $candidate == "$version" ]]; then
        folder=${folder#[}
        sdks=${folder%]}
    fi
done <<< "$installed"
[[ $sdks == /* && -f $sdks/$version/FSharp/fsi.dll ]] ||
    { echo "Cannot find F# Interactive of .NET SDK $version" >&2; exit 1; }

scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/fsi"
cp -a -- "$sdks/$version/FSharp/." "$scratch/fsi/"
chmod -R u+w -- "$scratch/fsi"
# Remove first: if the SDK has a symbolic link here, cp would write to its target.
rm -f -- "$scratch/fsi/FSharp.Core.dll"
cp -- "$host/FSharp.Core.dll" "$scratch/fsi/FSharp.Core.dll"

# As the dotnet command does, tell F# Interactive which installation to take references from.
if [[ -x ${sdks%/sdk}/dotnet ]]; then export DOTNET_HOST_PATH="${sdks%/sdk}/dotnet"; fi
dotnet "$scratch/fsi/fsi.dll" -I "$host" --exec scripts/test_orbit_guest.fsx "$bundle" "$output"
