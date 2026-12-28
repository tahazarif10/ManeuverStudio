[CmdletBinding()]
param([switch]$Offline)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SourceRuntime.ps1')
$runtime = New-SourceRuntimeDirectory (Split-Path -Parent $PSScriptRoot)
Install-SourcePython $runtime -Managed -Offline:$Offline
