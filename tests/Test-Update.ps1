[CmdletBinding()]
param([string]$ReleaseManifest)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$base = (New-Item -ItemType Directory -Force (Join-Path $root '.cache/update-validation')).FullName
$stage = (New-Item -ItemType Directory (Join-Path $base ([guid]::NewGuid().ToString('N')))).FullName
try {
    $flags = @('/nologo','/platform:x64','/r:System.Windows.Forms.dll','/r:System.Drawing.dll',
               '/r:System.Xml.Linq.dll','/r:System.IO.Compression.dll')
    $sources = 'Installation','OnlineInstall','OnlineSetup','Maintenance','UpdateEngine' | ForEach-Object {Join-Path $root "installer/$_.cs"}
    $csc = Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    & $csc @flags /target:exe /main:UpdateSmoke "/out:$stage/smoke.exe" @sources (Join-Path $PSScriptRoot UpdateSmoke.cs)
    if ($LASTEXITCODE) { throw 'Updater smoke harness compilation failed.' }
    $smokeArguments = @((Join-Path $stage install))
    if ($ReleaseManifest) { $smokeArguments += (Resolve-Path -LiteralPath $ReleaseManifest).Path }
    & (Join-Path $stage smoke.exe) @smokeArguments
    if ($LASTEXITCODE) { throw 'Updater smoke harness failed.' }
    & $csc @flags /target:winexe "/out:$stage/uninstall.exe" $sources[0] (Join-Path $root installer/Uninstall.cs)
    if ($LASTEXITCODE) { throw 'Uninstaller compilation failed.' }
}
finally {
    if ((Split-Path (Resolve-Path -LiteralPath $stage).Path) -eq $base -and
        (Split-Path $stage -Leaf) -match '^[0-9a-f]{32}$' -and
        !(Get-ChildItem -LiteralPath $stage -Recurse -Force -Attributes ReparsePoint)) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
