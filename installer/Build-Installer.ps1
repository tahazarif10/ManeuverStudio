[CmdletBinding()]
param(
    [switch]$StudioOnly,
    [switch]$Offline,
    [switch]$ValidateOnly,
    [switch]$KeepFailed,
    [switch]$NoLaunch,
    [string]$DotNetExecutable = 'dotnet',
    [string]$SdkVersion
)

$ErrorActionPreference = 'Stop'
if ($NoLaunch -and -not $StudioOnly) { throw '-NoLaunch requires -StudioOnly.' }
$root = Split-Path -Parent $PSScriptRoot
$python = Join-Path $root '.runtime/Python314/python.exe'
if (-not (Test-Path -LiteralPath $python)) { $python = Join-Path $root '.venv/Scripts/python.exe' }
$scratch = Join-Path $root '.cache/installer'
$run = Join-Path $scratch ([guid]::NewGuid().ToString('N'))
$release = Join-Path $root 'dist/installer'
$destination = Join-Path $root 'dist/studio'
$journalName = 'source-publish.pending'
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
if ((Get-Item -LiteralPath $scratch -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'The installer scratch directory must be inside the repository.'
}

function Assert-PublishPath([string]$Path) {
    if ((Test-Path -LiteralPath $Path) -and
        ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to publish through a link: $Path"
    }
}

function Undo-InterruptedSourcePublish {
    foreach ($staging in Get-ChildItem -LiteralPath $scratch -Directory | Where-Object Name -Match '^[0-9a-f]{32}$') {
        $journal = Join-Path $staging.FullName $journalName
        if (-not (Test-Path -LiteralPath $journal -PathType Leaf)) { continue }
        $candidate = Join-Path $staging.FullName 'dotnet'
        $previous = Join-Path $staging.FullName 'previous-studio'
        foreach ($path in @($staging.FullName, $journal, $candidate, $previous)) { Assert-PublishPath $path }
        if (-not (Test-Path -LiteralPath $candidate -PathType Container) -or
            -not (Test-Path -LiteralPath $previous -PathType Container)) {
            throw "Incomplete publish backup at $staging. Preserve it for recovery."
        }
        foreach ($name in Get-Content -LiteralPath $journal) {
            if ($name -in @('', '.', '..') -or $name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
                throw "Invalid entry in $journal"
            }
            if (-not (Test-Path -LiteralPath (Join-Path $candidate $name))) {
                $published = Join-Path $destination $name
                Assert-PublishPath $published
                Move-Item -LiteralPath $published -Destination $candidate
            }
        }
        foreach ($item in Get-ChildItem -LiteralPath $previous -Force) {
            Assert-PublishPath $item.FullName
            Move-Item -LiteralPath $item.FullName -Destination $destination
        }
        Remove-Item -LiteralPath $journal
        Write-Output 'Recovered the previous canonical build after an interrupted source publish.'
    }
}

# One publisher owns both default destinations, including during validation.
$lock = [IO.File]::Open((Join-Path $scratch 'publish.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
$success = $false
$preserveRun = $false
$previousData = $env:MANEUVER_STUDIO_DATA
$buildEnvironment = @{}
foreach ($name in @('TEMP', 'TMP', 'DOTNET_CLI_HOME', 'NUGET_PACKAGES', 'NUGET_HTTP_CACHE_PATH',
    'NUGET_PLUGINS_CACHE_PATH', 'PIP_CACHE_DIR', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_GENERATE_ASPNET_CERTIFICATE')) {
    $buildEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    foreach ($dir in @((Join-Path $root 'dist'), $destination, $release)) { Assert-PublishPath $dir }
    Undo-InterruptedSourcePublish
    New-Item -ItemType Directory -Path $run | Out-Null

    $env:TEMP = $env:TMP = $run
    $env:DOTNET_CLI_HOME = Join-Path $scratch 'dotnet'
    $env:NUGET_PACKAGES = Join-Path $scratch 'nuget'
    $env:NUGET_HTTP_CACHE_PATH = Join-Path $scratch 'nuget-http'
    $env:NUGET_PLUGINS_CACHE_PATH = Join-Path $scratch 'nuget-plugins'
    $env:PIP_CACHE_DIR = Join-Path $scratch 'pip'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'

    if (-not $StudioOnly) {
        $version = & $python -B -c "import platform; print(platform.python_version())"
        if ($LASTEXITCODE -ne 0) { throw 'The development Python environment is required to build the installer.' }
        $embedded = Join-Path $scratch "python-$version-embed-amd64.zip"
        if (-not (Test-Path -LiteralPath $embedded)) {
                if ($Offline) { throw "Offline input missing: $embedded" }
                & curl.exe -fsSL --retry 2 -o "$embedded.partial" "https://www.python.org/ftp/python/$version/python-$version-embed-amd64.zip"
                if ($LASTEXITCODE -ne 0) { throw 'Could not download embeddable Python.' }
                Move-Item -LiteralPath "$embedded.partial" -Destination $embedded
        }
        $opencv = Join-Path $scratch 'opencv_python_headless-5.1.0.95-cp37-abi3-win_amd64.whl'
        if (-not (Test-Path -LiteralPath $opencv)) {
                if ($Offline) { throw "Offline input missing: $opencv" }
                & $python -B -m pip download --only-binary=:all: --no-deps --dest $scratch opencv-python-headless==5.1.0.95
                if ($LASTEXITCODE -ne 0) { throw 'Could not download headless OpenCV.' }
        }

    }
    $publish = Join-Path $run 'dotnet'
    $feed = Join-Path $scratch 'feed'
    $feedArgs = @()
    if ($Offline -and -not (Test-Path -LiteralPath $feed -PathType Container)) {
            throw "Offline NuGet feed missing: $feed"
    }
    if ($SdkVersion -and -not $Offline) {
        $nugetConfig = Join-Path $run 'NuGet.Config'
        @'
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <config>
    <add key="signatureValidationMode" value="require" />
  </config>
  <trustedSigners>
    <repository name="nuget.org" serviceIndex="https://api.nuget.org/v3/index.json">
      <certificate fingerprint="1F4B311D9ACC115C8DC8018B5A49E00FCE6DA8E2855F9F014CA6F34570BC482D" hashAlgorithm="SHA256" allowUntrustedRoot="false" />
    </repository>
  </trustedSigners>
</configuration>
'@ | Set-Content -LiteralPath $nugetConfig -Encoding ascii
        $feedArgs = @("-p:RestoreConfigFile=$nugetConfig", "-p:UseSharedCompilation=false")
    }
    elseif (Test-Path -LiteralPath $feed) {
            $feedArgs = @('--source', $feed)
    }
    if ($SdkVersion) {
        @{ sdk = @{ version = $SdkVersion; rollForward = 'disable' } } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'global.json') -Encoding ascii
    }
    Push-Location -LiteralPath $run
    try {
        & $DotNetExecutable publish (Join-Path $root 'studio/ManeuverStudio.csproj') -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -p:SatelliteResourceLanguages=en --artifacts-path (Join-Path $run artifacts) @feedArgs -o $publish
        if ($LASTEXITCODE -ne 0) { throw 'Studio publish failed. Check the build output above.' }
    }
    finally { Pop-Location }
    $candidateExe = Join-Path $publish 'ManeuverStudio.exe'
    if (-not (Test-Path -LiteralPath $candidateExe -PathType Leaf) -or
        [Reflection.AssemblyName]::GetAssemblyName((Join-Path $publish 'ManeuverStudio.dll')).Name -ne 'ManeuverStudio') {
        throw 'Studio publish did not produce the expected executable and assembly.'
    }
    if (-not $StudioOnly) {
        $stage = Join-Path $run 'payload'
        $archive = Join-Path $run 'payload.tar.xz'
        & $python -B (Join-Path $PSScriptRoot 'package_payload.py') --publish $publish --embedded $embedded --opencv $opencv --stage $stage --archive $archive --nuget $env:NUGET_PACKAGES
        if ($LASTEXITCODE -ne 0) { throw 'Installer payload creation failed.' }
        $compiler = Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        $uninstaller = Join-Path $run 'Uninstall.exe'
        $installation = Join-Path $PSScriptRoot 'Installation.cs'
        & $compiler /nologo /target:winexe /platform:x64 /optimize+ /r:System.Windows.Forms.dll /r:System.Xml.Linq.dll "/out:$uninstaller" $installation (Join-Path $PSScriptRoot 'Uninstall.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Uninstaller compilation failed.' }
        $installer = Join-Path $run 'ManeuverStudio-Setup-win-x64.exe'
        & $compiler /nologo /target:winexe /platform:x64 /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.IO.Compression.dll /r:System.Xml.Linq.dll "/resource:$archive,ManeuverStudio.Payload" "/resource:$embedded,ManeuverStudio.Python" "/resource:$uninstaller,ManeuverStudio.Uninstall" "/out:$installer" $installation (Join-Path $PSScriptRoot 'Setup.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Installer launcher compilation failed.' }
    }

    # Install only build-owned roots. Archived subdirectories under dist/studio
    # are never moved or overwritten by the canonical publisher.
    $setup = Join-Path $release 'ManeuverStudio-Setup-win-x64.exe'
    if ((Test-Path -LiteralPath "$setup.keep") -and -not $StudioOnly -and -not $ValidateOnly) {
        throw 'The default installer is pinned.'
    }
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    if (Test-Path -LiteralPath (Join-Path $destination '.keep')) { throw 'The canonical Studio build is pinned.' }
    $manifestName = '.maneuver-managed-build'
    $manifest = Join-Path $destination $manifestName
    $owned = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $ownedRoots = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    if (Test-Path -LiteralPath $manifest) {
        if ((Get-Item -LiteralPath $manifest -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The canonical build manifest is a link.'
        }
        foreach ($file in Get-Content -LiteralPath $manifest) {
            if ([IO.Path]::IsPathRooted($file) -or $file -match '(^|[\\/])\.\.($|[\\/])' -or
                [string]::IsNullOrWhiteSpace($file)) { throw 'Invalid build manifest entry.' }
            [void]$owned.Add($file)
            [void]$ownedRoots.Add(($file -split '[\\/]')[0])
        }
        [void]$owned.Add($manifestName)
        [void]$ownedRoots.Add($manifestName)
    }
    Get-ChildItem -LiteralPath $publish -File -Recurse -Force |
        ForEach-Object { $_.FullName.Substring($publish.Length + 1) } |
        Set-Content -LiteralPath (Join-Path $publish $manifestName) -Encoding utf8
    $candidateRoots = @(Get-ChildItem -LiteralPath $publish -Force)
    $candidateNames = @($candidateRoots.Name)
    $moving = @()
    foreach ($item in Get-ChildItem -LiteralPath $destination -Force) {
        if ($ownedRoots.Contains($item.Name)) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Managed build entry is a link: $item" }
            $children = if ($item.PSIsContainer) { @(Get-ChildItem -LiteralPath $item.FullName -Recurse -Force) } else { @($item) }
            foreach ($entry in $children) {
                if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    (-not $entry.PSIsContainer -and -not $owned.Contains($entry.FullName.Substring($destination.Length + 1)))) {
                    throw "Unmanaged entry in the canonical build: $entry"
                }
            }
            $moving += $item
        }
        elseif (-not $item.PSIsContainer -or $item.Name -in $candidateNames) {
            throw "Refusing to overwrite an unmanaged build entry: $item"
        }
    }
    $backup = Join-Path $run 'previous-studio'
    $rejected = Join-Path $run 'rejected-studio'
    New-Item -ItemType Directory -Path $backup,$rejected | Out-Null
    $installed = [Collections.Generic.List[string]]::new()
    $committed = $false
    $preserveRun = $true
    $journal = Join-Path $run $journalName
    try {
        if ($NoLaunch) {
            $candidateNames | Set-Content -LiteralPath "$journal.partial" -Encoding utf8
            Move-Item -LiteralPath "$journal.partial" -Destination $journal
        }
        foreach ($item in $moving) { Move-Item -LiteralPath $item.FullName -Destination $backup }
        foreach ($item in $candidateRoots) {
            Move-Item -LiteralPath $item.FullName -Destination $destination
            $installed.Add($item.Name)
        }
        if (-not $NoLaunch) {
            # The startup check always runs the same canonical executable users open.
            $env:MANEUVER_STUDIO_DATA = Join-Path $run 'smoke-data'
            $executable = Join-Path $destination 'ManeuverStudio.exe'
            $app = Start-Process -FilePath $executable -WorkingDirectory $destination -PassThru
            try {
                $deadline = [DateTime]::UtcNow.AddSeconds(20)
                do {
                    Start-Sleep -Milliseconds 200
                    $app.Refresh()
                    if ($app.HasExited) { throw "Studio exited during startup ($($app.ExitCode))." }
                } until (($app.MainWindowHandle -ne 0 -and $app.Responding) -or [DateTime]::UtcNow -ge $deadline)
                if ($app.MainWindowHandle -eq 0 -or -not $app.Responding) { throw 'Studio window did not respond.' }
            }
            finally {
                if (-not $app.HasExited) {
                    [void]$app.CloseMainWindow()
                    if (-not $app.WaitForExit(4500)) {
                        $app.Kill()
                        $app.WaitForExit()
                        throw 'Studio did not close cleanly.'
                    }
                }
            }
        }
        if (-not $ValidateOnly) {
            if (-not $StudioOnly) {
                New-Item -ItemType Directory -Force -Path $release | Out-Null
                if (Test-Path -LiteralPath $setup) {
                    [IO.File]::Replace($installer, $setup, (Join-Path $run 'previous-setup.exe'))
                }
                else { Move-Item -LiteralPath $installer -Destination $setup }
            }
            $committed = $true
        }
    }
    finally {
        if (-not $committed) {
            $rollback = if ($NoLaunch) { $publish } else { $rejected }
            foreach ($name in $installed) { Move-Item -LiteralPath (Join-Path $destination $name) -Destination $rollback }
            foreach ($item in Get-ChildItem -LiteralPath $backup -Force) {
                Move-Item -LiteralPath $item.FullName -Destination $destination
            }
        }
        if (Test-Path -LiteralPath $journal) { Remove-Item -LiteralPath $journal }
        $preserveRun = $false
    }
$success = $true
if ($ValidateOnly -and $NoLaunch) { Write-Output 'Candidate build verified without launch or publication.' }
elseif ($ValidateOnly) { Write-Output 'Candidate startup verified (no publication).' }
else { Write-Output "Published Release: $destination" }
}
finally {
    $env:MANEUVER_STUDIO_DATA = $previousData
    foreach ($name in $buildEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $buildEnvironment[$name])
    }
    try {
        if (-not $preserveRun -and ($success -or -not $KeepFailed) -and (Test-Path -LiteralPath $run)) {
            $actualRun = (Resolve-Path -LiteralPath $run).Path
            $actualScratch = (Resolve-Path -LiteralPath $scratch).Path
            if ((Split-Path -Parent $actualRun) -ne $actualScratch -or
                (Get-Item -LiteralPath $actualRun -Force).Attributes -band [IO.FileAttributes]::ReparsePoint -or
                (Get-ChildItem -LiteralPath $actualRun -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1)) {
                throw "Refusing to remove unsafe staging path: $actualRun"
            }
            Remove-Item -LiteralPath $actualRun -Recurse -Force
        }
    }
    finally { $lock.Dispose() }
}
