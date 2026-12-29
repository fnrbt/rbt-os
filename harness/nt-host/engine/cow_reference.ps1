# Record what genuine Windows NTFS does, as a reference for CowFs.
#
# Put coworacle.exe in a new private directory on a local NTFS volume of an x64
# Windows machine that you may use, make that the current directory, and run:
#
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File cow_reference.ps1 -AttestGenuineWindows
#
# This runs "coworacle.exe --local", which works in .\CowOracle, and then writes
# .\reference.txt. Neither may exist yet, and both are left in place.
#
# -AttestGenuineWindows is your statement that this is real Microsoft Windows.
# The checks here cannot prove it.
#
# Only .NET and core commands are used, so the script needs no PowerShell module.
param([switch]$AttestGenuineWindows)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

if (-not $AttestGenuineWindows) { throw 'Only the operator can state that this is genuine Windows: -AttestGenuineWindows.' }
$os = [Environment]::OSVersion
if ($os.Platform -ne [PlatformID]::Win32NT) { throw 'This is not Windows.' }
$runtime = [Runtime.InteropServices.RuntimeInformation]
if ("$($runtime::OSArchitecture) $($runtime::ProcessArchitecture)" -cne 'X64 X64') { throw 'This is not x64 PowerShell on x64 Windows.' }

$here = $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath
if ($here -notmatch '^[A-Za-z]:\\.') { throw 'The current directory must be below the root of a local drive.' }
$volume = [IO.DriveInfo]$here.Substring(0, 1)
if ($volume.DriveType -ne [IO.DriveType]::Fixed -or $volume.DriveFormat -cne 'NTFS') { throw 'The current directory is not on a fixed NTFS volume.' }
for ($directory = [IO.DirectoryInfo]$here; $directory.Parent; $directory = $directory.Parent) {
    if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The current directory is reached through a reparse point.' }
}

$exe = [IO.Path]::Combine($here, 'coworacle.exe')
$reference = [IO.Path]::Combine($here, 'reference.txt')
foreach ($path in @($reference, [IO.Path]::Combine($here, 'CowOracle'))) {
    if ([IO.File]::Exists($path) -or [IO.Directory]::Exists($path)) { throw 'CowOracle or reference.txt already exists.' }
}

function Get-Sha256($Data) { # Bytes or a stream.
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($Data)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

# Nobody can write to the program while this is open, so the hash is of what ran.
$image = [IO.File]::Open($exe, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    $exeHash = Get-Sha256 $image
    $process = [Diagnostics.Process]::new()
    $process.StartInfo.FileName = $exe
    $process.StartInfo.Arguments = '--local'
    $process.StartInfo.WorkingDirectory = $here
    $process.StartInfo.UseShellExecute = $false
    $process.StartInfo.RedirectStandardOutput = $true
    # Latin-1 keeps every byte apart, so the check below sees any that is not ASCII.
    $process.StartInfo.StandardOutputEncoding = [Text.Encoding]::GetEncoding(28591)
    [void]$process.Start()
    $reading = $process.StandardOutput.ReadToEndAsync()
    if (-not $process.WaitForExit(120000)) {
        $process.Kill()
        throw 'The probe did not exit within 120 seconds.'
    }
    if (-not $reading.Wait(10000)) { throw 'The probe exited, but its output stayed open.' }
    $text = $reading.Result
}
finally { $image.Dispose() }

# One whole transcript: a new directory (0 0 2) on "NTFS", observations, one END.
$shape = '\ACOWDIFF root\.create 0 0 2\nCOWINFO volume 4e 54 46 53\n' +
         '(?:COWDIFF [A-Za-z0-9_.]+(?: [0-9a-f]{1,16}){1,16}\n)+COWDIFF END\n\z'
$keys = @([regex]::Matches($text, '(?m)^COWDIFF (\S+)') | ForEach-Object { $_.Groups[1].Value })
$unique = [Collections.Generic.HashSet[string]]::new([string[]]$keys)
$problem = $null
if ($process.ExitCode -ne 0) { $problem = "exit code $($process.ExitCode)" }
elseif ($text -cnotmatch $shape) { $problem = 'not one complete transcript' }
elseif ($unique.Count -ne $keys.Count) { $problem = 'repeated keys' }
elseif ([regex]::Matches($text, '(?m)^COWDIFF [a-z0-9]+\.done 1\n').Count -ne 12) { $problem = 'not all 12 categories finished' }
if ($problem) {
    [Console]::Error.Write($text)
    throw "Bad transcript: $problem. reference.txt was not written."
}

$ascii = [Text.Encoding]::ASCII
$metadata = @(
    'COWMETA format=2'
    "COWMETA windows_version=$($os.Version.ToString(3))"
    'COWMETA process_arch=x64'
    'COWMETA filesystem=NTFS'
    'COWMETA root=local'
    "COWMETA exe_sha256=$exeHash"
    "COWMETA transcript_sha256=$(Get-Sha256 $ascii.GetBytes($text))"
    "COWMETA transcript_lines=$($text.Split([char]10).Length - 1)"
    'COWMETA genuine_windows=operator-attested'
) -join "`n"
$bytes = $ascii.GetBytes("$metadata`n$text")

# CreateNew never overwrites.
$file = [IO.File]::Open($reference, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
try { $file.Write($bytes, 0, $bytes.Length) }
finally { $file.Dispose() }
'Wrote reference.txt.'
