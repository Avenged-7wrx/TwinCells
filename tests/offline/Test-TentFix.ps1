[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/Test-BossReplicaOwners.ps1" -Build $Build -RefDir $RefDir -TentFix
