[CmdletBinding()]
param(
    [string]$BetaSource,
    [string]$ReleaseBundle,
    [string]$UpdatePublicKey
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([bool]$BetaSource -eq [bool]$ReleaseBundle) { throw "Specify either -BetaSource or -ReleaseBundle." }
$scratch = Join-Path $root '.cache/online-installer'
$out = Join-Path $root 'dist/installer'
$payloads = Join-Path $out 'online-payloads'
$null = New-Item -ItemType Directory -Force $scratch,$out
if ($ReleaseBundle) {
    $payloads = (Resolve-Path -LiteralPath $ReleaseBundle).Path
    if (!$UpdatePublicKey) { $UpdatePublicKey = Join-Path $payloads 'release-public-key.xml' }
} else {
    $beta = (Resolve-Path -LiteralPath $BetaSource).Path
    $null = New-Item -ItemType Directory -Force $payloads
    $python = Join-Path $beta '.runtime/python314/python.exe'
    & $python -B (Join-Path $PSScriptRoot 'package_online.py') $beta $payloads
    if ($LASTEXITCODE) { throw 'Online payload packaging failed.' }
}
$csc = Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$flags = @('/nologo','/target:winexe','/platform:x64','/optimize+', '/r:System.Windows.Forms.dll',
           '/r:System.Xml.Linq.dll','/r:System.Drawing.dll','/r:System.IO.Compression.dll')
$common = Join-Path $PSScriptRoot 'Installation.cs'
$remove = Join-Path $scratch 'Uninstall.exe'
& $csc @flags "/out:$remove" $common (Join-Path $PSScriptRoot 'Uninstall.cs')
if ($LASTEXITCODE) { throw 'Uninstaller compilation failed.' }
$signing = @()
if ($UpdatePublicKey) {
    $key = (Resolve-Path -LiteralPath $UpdatePublicKey).Path
    [xml]$public = Get-Content -LiteralPath $key -Raw
    if ($public.RSAKeyValue.ChildNodes.Count -ne 2 -or -not $public.RSAKeyValue.Modulus -or -not $public.RSAKeyValue.Exponent -or
        [Convert]::FromBase64String($public.RSAKeyValue.Modulus).Length -lt 384) { throw "Expected an RSA public key of at least 3072 bits." }
    $signing = @("/resource:$key,UpdatePublicKey")
}
$setup = Join-Path $scratch 'ManeuverStudio-Setup.exe'
& $csc @flags @signing "/out:$setup" "/resource:$payloads/catalog.gz,Catalog" "/resource:$remove,Uninstall" $common (Join-Path $PSScriptRoot 'OnlineInstall.cs') (Join-Path $PSScriptRoot 'OnlineSetup.cs') (Join-Path $PSScriptRoot 'UpdateEngine.cs') (Join-Path $PSScriptRoot 'Maintenance.cs')
if ($LASTEXITCODE) { throw 'Bootstrapper compilation failed.' }
Copy-Item -LiteralPath $setup -Destination (Join-Path $out 'ManeuverStudio-Setup.exe') -Force
Write-Output (Join-Path $out 'ManeuverStudio-Setup.exe')
