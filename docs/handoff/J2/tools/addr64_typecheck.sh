#!/bin/bash
# mk.sh TREE : ADDR64 FCS typecheck of TREE's os/files.txt with RB7's rbt_prelude.fs; errors -> $T/errs.tsv
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad; T=$S/trackJ2/tc64; R=$1
{ echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType>'
  echo '<DefineConstants>ADDR64</DefineConstants><TreatWarningsAsErrors>false</TreatWarningsAsErrors><NoWarn>FS0064;FS0020;FS3370;FS0025;FS0049;FS1182;FS0026</NoWarn><GenerateDocumentationFile>false</GenerateDocumentationFile><OtherFlags>--maxerrors:100000</OtherFlags></PropertyGroup><ItemGroup>'
  echo "<Compile Include=\"$S/trackRB7/ov_b/os/rbt_prelude.fs\" />"
  bash $R/scripts/os_files.sh | while read f; do echo "<Compile Include=\"$R/$f\" />"; done
  echo '</ItemGroup></Project>'; } > $T/tc.fsproj
cd $T && dotnet build tc.fsproj -nodeReuse:false 2>&1 | grep -a ' error ' | sed -E 's|^.*/os/([^(]+)\(([0-9]+),([0-9]+)\): error (FS[0-9]+): (.*) \[.*$|os/\1\t\2\t\3\t\4\t\5|' | sort -u > $T/errs.tsv
cut -f1 $T/errs.tsv | sort | uniq -c | sort -rn | head -40
