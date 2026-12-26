#requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
    throw 'Open a Windows x64 PowerShell session to run Maneuver Studio setup.'
}

. (Join-Path $PSScriptRoot 'installer/SourceRuntime.ps1')
$runtime = New-SourceRuntimeDirectory $PSScriptRoot
$lockPath = Join-Path $runtime 'setup.lock'
try { $setupLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
catch [IO.IOException] { throw "Cannot lock $lockPath. Wait for any other setup process to finish and check that the checkout is writable. $_" }

try {
    Write-Host "Checking .NET SDK $sdkVersion"
    $dotnet = Get-SourceTool $runtime dotnet
    Write-Host 'Checking managed Python 3.13'
    & (Join-Path $PSScriptRoot 'installer/Install-ManagedPython.ps1') | Out-Null
    Write-Host 'Checking simulator Python 3.14'
    $null = Install-SourcePython $runtime
    Write-Host 'Building Maneuver Studio Release'
    & (Join-Path $PSScriptRoot 'installer/Build-Installer.ps1') -StudioOnly -NoLaunch -DotNetExecutable $dotnet -SdkVersion $sdkVersion

    $executable = Join-Path $PSScriptRoot 'dist/studio/ManeuverStudio.exe'
    Write-Host "Executable: $executable"
    Write-Host ("& '{0}'" -f $executable.Replace("'", "''"))
}
finally { $setupLock.Dispose() }
