#!/usr/bin/env bash
# Feed the browser engine's real shaping, layout and VmWire output to the
# same RBT renderer sources under .NET and the native compiler. No OS boot.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work DOTNET_PROCESSOR_COUNT=${DOTNET_PROCESSOR_COUNT:-2}
# The 800x500 content surface alone exceeds rbtc --run's default 1 MiB.
export RBTC_RUN_HEAP_MB=${RBTC_RUN_HEAP_MB:-16}
app=$(realpath "${BROWSER_BIN:-../browser/app/bin/Debug/net10.0}")
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
files=(os/rc_attrs.fs ../rbt-compiler/stdlib/{Collections,Trig,Text,BitConverter}.fs
       ../rbt-renderer/{PixelRaster,Types}.fs ../rbt-image/src/{Types,Codecs/Core,Codecs/Resample}.fs
       ../rbt-renderer/{ImageReduction,Pcf,Text,NotoSans,GlslCompiler,Cmd,ComponentCompositor,Backend,Raster}.fs
       user/browser/{WebFont,WebPaintFonts,WebPaintPath,WebPaint,WebPaintChecks}.fs)
{
    cat <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <DefineConstants>RBT</DefineConstants>
    <DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="$app/*.dll" Exclude="$app/Rbt.Renderer.dll;$app/Rbt.Image.dll" />
EOF
    printf '    <Compile Include="%s" />\n' "${files[@]/#/$PWD/}" "$PWD/user/browser/WebPaintWire.fs"
    echo '  </ItemGroup></Project>'
} >"$work/Wire.fsproj"
dotnet build "$work/Wire.fsproj" --nologo -v:q
dotnet "$work/bin/Debug/net10.0/Wire.dll" "$work/Probe.fs"
"${compiler[@]}" --run --entry main --define RBT "${files[@]}" "$work/Probe.fs" 2>&1 | tee "$work/native.log"
grep -qx 'result 42' "$work/native.log"
echo 'PASS: VM font queries, native web content pixels, scroll, malformed input'
