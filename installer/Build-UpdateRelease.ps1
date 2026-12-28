[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$RuntimeRoot,
    [Parameter(Mandatory)][string]$ReleaseNotes,
    [Parameter(Mandatory)][string]$SigningThumbprint,
    [string]$PreviousManifest,
    [string]$PreviousSignature
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$' -or
    (($Version -split '-',2)[1] -split '\.' | Where-Object { $_ -match '^0[0-9]+$' })) { throw 'Invalid release version.' }
if ([bool]$PreviousManifest -ne [bool]$PreviousSignature) { throw 'Supply both previous manifest and signature.' }
$root = Split-Path -Parent $PSScriptRoot
$atRest = git -C $root status --porcelain --untracked-files=normal
if ($LASTEXITCODE -or $atRest) { throw 'Release packaging requires a clean release checkout.' }
$tag = git -C $root tag --points-at HEAD
if ($LASTEXITCODE -or "v$Version" -notin $tag) { throw "Expected a local v$Version tag at HEAD." }
$canonical = Join-Path $root 'dist/studio/ManeuverStudio.exe'
if (!(Test-Path -LiteralPath $canonical -PathType Leaf)) { throw 'Build the canonical Release from this exact tag before packaging.' }
$cert = Get-Item -LiteralPath "Cert:/CurrentUser/My/$SigningThumbprint"
$rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
if (!$rsa -or $rsa.KeySize -lt 3072) { throw 'A release RSA certificate with an available private key of at least 3072 bits is required.' }
try {
    $previous = @()
    if ($PreviousManifest) {
        $prior = [IO.File]::ReadAllBytes((Resolve-Path $PreviousManifest).Path)
        $signature = [IO.File]::ReadAllBytes((Resolve-Path $PreviousSignature).Path)
        if (!$rsa.VerifyData($prior,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,
                [Security.Cryptography.RSASignaturePadding]::Pkcs1)) { throw 'Previous manifest failed pinned-key verification.' }
        $previous = @('--previous', (Resolve-Path $PreviousManifest).Path)
    }
    $out = Join-Path $root ".cache/update-release/$Version"
    if (Test-Path -LiteralPath $out) { throw "Output already exists: $out" }
    $null = New-Item -ItemType Directory -Path $out
    $runtime = (Resolve-Path -LiteralPath $RuntimeRoot).Path
    & (Join-Path $runtime '.runtime/Python314/python.exe') -I -B (Join-Path $PSScriptRoot package_online.py) $root $out --runtime-root $runtime --notes (Resolve-Path $ReleaseNotes).Path --version $Version @previous
    if ($LASTEXITCODE) { throw 'Update payload packaging failed.' }
    $bytes = [IO.File]::ReadAllBytes((Join-Path $out 'win-x64.xml'))
    [IO.File]::WriteAllBytes((Join-Path $out 'win-x64.sig'), $rsa.SignData($bytes,
        [Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1))
    [IO.File]::WriteAllText((Join-Path $out 'release-public-key.xml'), $rsa.ToXmlString($false))
    Write-Output $out
}
finally { $rsa.Dispose() }
