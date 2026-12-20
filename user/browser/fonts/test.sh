#!/usr/bin/env bash
# Use the browser's real font and OpenType library as the outline oracle.
set -euo pipefail
cd "$(dirname "$0")/../../.."
app=$(realpath "${BROWSER_BIN:-../browser/app/bin/Debug/net10.0}")
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work DOTNET_PROCESSOR_COUNT=${DOTNET_PROCESSOR_COUNT:-2}
sources=(os/rc_attrs.fs ../rbt-renderer/PixelRaster.fs ../rbt-compiler/stdlib/{Collections,Trig}.fs
    ../rbt-renderer/Types.fs ../rbt-image/src/{Types,Codecs/Core,Codecs/Resample}.fs
    ../rbt-renderer/{ImageReduction,Pcf,Text,GlslCompiler,Cmd,ComponentCompositor,Backend,Raster}.fs
    user/browser/WebFont.fs)
{
    # The app and its OpenType package can target a newer FSharp.Core than FSI.
    cat <<'END'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <DefineConstants>RBT</DefineConstants>
    <DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="$(BrowserBin)/FSharp.Core.dll" />
    <Reference Include="$(BrowserBin)/Rbt.OpenType.Core.dll" />
END
    printf '    <Compile Include="%s" />\n' "${sources[@]/#/$PWD/}" "$PWD/user/browser/fonts/Check.fs"
    printf '  </ItemGroup>\n</Project>\n'
} >"$work/Check.fsproj"
dotnet build "$work/Check.fsproj" -p:BrowserBin="$app" --nologo -v:q
dotnet "$work/bin/Debug/net10.0/Check.dll" "$app/NotoSans-Regular.ttf" "$work/Probe.fs"
"${compiler[@]}" --run --define RBT --entry main "${sources[@]}" "$work/Probe.fs" 2>&1 | tee "$work/native.log"
grep -qx 'result 42' "$work/native.log"
echo 'PASS: native TrueType outlines, VM glyph indices and bearings'
