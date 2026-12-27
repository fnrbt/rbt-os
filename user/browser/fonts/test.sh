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
sources=(os/rc_attrs.fs ../rbt-renderer/PixelRaster.fs ../rbt-compiler/stdlib/{Collections,Math,Trig}.fs
    ../rbt-renderer/Types.fs ../rbt-image/src/{Types,Codecs/Core,Codecs/Resample}.fs
    ../rbt-renderer/{ImageReduction,Pcf,Text,GlslCompiler,Cmd,ComponentCompositor,Backend,Raster}.fs
    user/browser/WebFont.fs)
linux=(../rbt-renderer/{PixelRaster,RectScene,Virgl,Types,ImageReduction,Pcf,Text,Cmd,ComponentCompositor,Backend,Raster}.fs)
project() {
    local mode=$1
    shift
    # The app and its OpenType package can target a newer FSharp.Core than FSI.
    cat <<'END'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <DefineConstants>$(Mode)</DefineConstants>
    <DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="$(BrowserBin)/FSharp.Core.dll" />
    <Reference Include="$(BrowserBin)/Rbt.OpenType.Core.dll" />
END
    if [[ $mode == Linux ]]; then
        printf '    <Reference Include="$(BrowserBin)/Rbt.%s.dll" />\n' Bidi.Core Unicode.Core Shaper.Core Text.Engine Image
    fi
    printf '    <Compile Include="%s" />\n' "${@/#/$PWD/}" "$PWD/user/browser/fonts/Check.fs"
    printf '  </ItemGroup>\n</Project>\n'
}
for mode in Linux RBT; do
    if [[ $mode == Linux ]]; then files=("${linux[@]}"); else files=("${sources[@]}"); fi
    project "$mode" "${files[@]}" >"$work/$mode.fsproj"
    dotnet build "$work/$mode.fsproj" -p:Mode="$mode" -p:BrowserBin="$app" --nologo -v:q
done
dotnet "$work/bin/Debug/net10.0/Linux.dll" "$app/NotoSans-Regular.ttf" "$work/linux.gray" "$work/probe.gray"
dotnet "$work/bin/Debug/net10.0/RBT.dll" "$app/NotoSans-Regular.ttf" "$work/Probe.fs" "$work/linux.gray" "${FONT_COMPARISON:-$work/comparison.pgm}" "$work/probe.gray"
"${compiler[@]}" --run --define RBT --entry main "${sources[@]}" "$work/Probe.fs" 2>&1 | tee "$work/native.log"
grep -qx 'result 42' "$work/native.log"
echo 'PASS: rbtc TrueType outlines, VM glyph indices, bearings and fractional glyph pixels vs Linux'
