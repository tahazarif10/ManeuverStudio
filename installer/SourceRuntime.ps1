$sdkVersion = '10.0.302'

function New-SourceRuntimeDirectory([string]$Root) {
    $runtime = Join-Path $Root '.runtime'
    foreach ($directory in @($runtime, (Join-Path $runtime 'downloads'))) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
        if ((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Source setup cannot write through a link: $directory"
        }
    }
    $runtime
}

function Get-VerifiedArchive([string]$Directory, [string]$Url, [string]$Digest, [switch]$Offline) {
    $algorithm = if ($Digest.Length -eq 128) { 'SHA512' } else { 'SHA256' }
    $path = Join-Path $Directory ([IO.Path]::GetFileName(([uri]$Url).AbsolutePath))
    if ((Test-Path -LiteralPath $path -PathType Leaf) -and
        (Get-FileHash -LiteralPath $path -Algorithm $algorithm).Hash -eq $Digest) { return $path }
    if ($Offline) { throw "Verified offline archive missing: $path" }
    $partial = Join-Path $Directory ([guid]::NewGuid().ToString('N') + '.partial')
    try {
        Write-Host "Downloading $Url"
        Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $partial -TimeoutSec 300
        if ((Get-FileHash -LiteralPath $partial -Algorithm $algorithm).Hash -ne $Digest) {
            throw "Checksum mismatch for $Url"
        }
        Move-Item -LiteralPath $partial -Destination $path -Force
    }
    finally {
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force }
    }
    $path
}

function Remove-SourceRuntimeStage([string]$Runtime, [string]$Stage) {
    if (Test-Path -LiteralPath $Stage) {
        $actual = (Resolve-Path -LiteralPath $Stage).Path
        if ((Split-Path -Parent $actual) -ne (Resolve-Path -LiteralPath $Runtime).Path -or
            (Get-Item -LiteralPath $actual -Force).Attributes -band [IO.FileAttributes]::ReparsePoint -or
            (Get-ChildItem -LiteralPath $actual -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1)) {
            throw "Refusing to remove unsafe staging path: $actual"
        }
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}

function Test-SourceTool([string]$Path, [string]$Tool) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    if ($Tool -eq 'dotnet') {
        $architecture = & $Path --info | Select-String '\bwin-x64\s*$'
        if ($LASTEXITCODE -ne 0 -or -not $architecture) { return $false }
        $version = [regex]::Escape($sdkVersion)
        $installed = & $Path --list-sdks | Select-String "^$version\s+\["
    }
    else {
        $installed = & $Path --version | Select-String '^uv 0\.14\.0\s.*\bx86_64-pc-windows-msvc\b'
    }
    return ($LASTEXITCODE -eq 0 -and [bool]$installed)
}

function Get-SourceTool([string]$Runtime, [ValidateSet('dotnet', 'uv')][string]$Tool, [switch]$Offline) {
    $destination = Join-Path $Runtime $Tool
    $local = Join-Path $destination "$Tool.exe"
    if (Test-SourceTool $local $Tool) { return $local }
    $existing = Get-Command "$Tool.exe" -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($existing -and (Test-SourceTool $existing.Source $Tool)) { return $existing.Source }
    if (Test-Path -LiteralPath $destination) { throw "Invalid local $Tool installation at $destination. Move it aside and rerun setup." }
    $downloads = Join-Path $Runtime 'downloads'
    if ($Tool -eq 'dotnet') {
        $archive = Get-VerifiedArchive $downloads "https://builds.dotnet.microsoft.com/dotnet/Sdk/$sdkVersion/dotnet-sdk-$sdkVersion-win-x64.zip" '7d170ed75fa9af34c00646621d92011dbd71943952e2787cd15df9be78e6452b55dadef34d7eff77b802e6af4959e071a55855ac649afeac70901c3a2a258716' -Offline:$Offline
    }
    else {
        $archive = Get-VerifiedArchive $downloads 'https://github.com/astral-sh/uv/releases/download/0.14.0/uv-x86_64-pc-windows-msvc.zip' '4599e5fcab7f4eb1c1524c2ead0a95f825971b5d32015cdc22477193b4b7e27f' -Offline:$Offline
    }
    $stage = Join-Path $Runtime ([guid]::NewGuid().ToString('N'))
    try {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, $stage)
        $binary = Get-ChildItem -LiteralPath $stage -Filter "$Tool.exe" -File -Recurse | Select-Object -First 1
        if (-not $binary -or -not (Test-SourceTool $binary.FullName $Tool)) { throw "Verification failed for $Tool in $archive" }
        [IO.Directory]::Move($binary.DirectoryName, $destination)
    }
    finally { Remove-SourceRuntimeStage $Runtime $stage }
    $local
}

function Install-SourcePython([string]$Runtime, [switch]$Managed, [switch]$Offline) {
    $root = Split-Path -Parent $Runtime
    if ($Managed) {
        $version = '3.13.17'
        $tag = 'python313'
        $digest = '9e35319bffedab8b36ad44d8f377cb4f1733bcec257a0b6d04d94f01486ddb38'
        $role = 'managed'
    }
    else {
        $version = '3.14.10'
        $tag = 'python314'
        $digest = '90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159'
        $role = 'internal'
    }
    $lock = Join-Path $PSScriptRoot "$role-python.requirements.txt"
    $verify = Join-Path $PSScriptRoot 'verify_source_python.py'
    $destination = Join-Path $Runtime $tag
    $python = Join-Path $destination 'python.exe'
    $encoder = Join-Path $Runtime 'Python313/simulator-encoder'
    $sourceArguments = @()
    if (-not $Managed) { $sourceArguments += $root }
    if (Test-Path -LiteralPath $destination) {
        if (-not (Test-Path -LiteralPath $python -PathType Leaf)) {
            throw "Python is missing from $destination. Move it aside and rerun setup."
        }
        & $python -I -B $verify $role $version $lock $encoder @sourceArguments
        if ($LASTEXITCODE -ne 0) { throw "Python verification failed at $destination. Move it aside and rerun setup." }
        return $python
    }
    if (-not $Managed) {
        $existing = Join-Path $root '.venv/Scripts/python.exe'
        if (Test-Path -LiteralPath $existing -PathType Leaf) {
            & $existing -I -B $verify $role $version $lock $encoder --probe
            if ($LASTEXITCODE -eq 0) { return $existing }
        }
    }
    $uv = Get-SourceTool $Runtime uv -Offline:$Offline
    $downloads = Join-Path $Runtime 'downloads'
    $archive = Get-VerifiedArchive $downloads "https://www.python.org/ftp/python/$version/python-$version-embed-amd64.zip" $digest -Offline:$Offline
    $stage = Join-Path $Runtime ([guid]::NewGuid().ToString('N'))
    $previousTemp = $env:TEMP
    $previousTmp = $env:TMP
    try {
        Expand-Archive -LiteralPath $archive -DestinationPath $stage
        $env:TEMP = $env:TMP = $stage
        $candidate = Join-Path $stage 'python.exe'
        $paths = @("$tag.zip", '.', 'Lib/site-packages', 'import site')
        # The internal worker imports the source tree. User Python stays isolated.
        if (-not $Managed) { $paths += '..\..' }
        $paths | Set-Content -LiteralPath (Join-Path $stage "$tag._pth") -Encoding ascii
        $sources = @('--default-index', 'https://pypi.org/simple')
        if ($Offline -or (Get-ChildItem -LiteralPath $downloads -Filter '*.whl' -File | Select-Object -First 1)) {
            $sources += @('--find-links', $downloads)
        }
        if ($Offline) { $sources += @('--offline', '--no-index') }
        # The managed contrib wheel provides cv2 for DJITelloPy. Do not install its competing cv2 wheel.
        $install = @('--no-config', '--cache-dir', (Join-Path $Runtime 'uv-cache'), 'pip', 'install', '--python', $candidate, '--no-deps',
            '--only-binary', ':all:', '--require-hashes', '--link-mode', 'copy') + $sources
        & $uv @install --target (Join-Path $stage 'Lib/site-packages') -r $lock
        if ($LASTEXITCODE -ne 0) { throw "Pinned Python $version wheel installation failed. Check access to PyPI or the offline wheel cache." }
        if ($Managed) {
            $encoder = Join-Path $stage 'simulator-encoder'
            $encoderLock = Join-Path $stage 'encoder.requirements.txt'
            Get-Content -LiteralPath $lock | Where-Object { $_ -like 'av==*' } | Set-Content -LiteralPath $encoderLock -Encoding ascii
            & $uv @install --target $encoder -r $encoderLock
            if ($LASTEXITCODE -ne 0) { throw 'PyAV simulator encoder installation failed.' }
            Remove-Item -LiteralPath $encoderLock
        }
        & $candidate -I -B $verify $role $version $lock $encoder @sourceArguments
        if ($LASTEXITCODE -ne 0) { throw "Python $version verification failed. Check the error above and the Microsoft Visual C++ x64 Redistributable." }
        [IO.Directory]::Move($stage, $destination)
    }
    finally {
        $env:TEMP = $previousTemp
        $env:TMP = $previousTmp
        Remove-SourceRuntimeStage $Runtime $stage
    }
    $python
}
