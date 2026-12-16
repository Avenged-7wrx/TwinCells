[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)

$ErrorActionPreference = 'Stop'
$probe = $env:COOP_PROBE
try {
    $env:COOP_PROBE = $null
    & "$PSScriptRoot/Test-BossReplicaOwners.ps1" -Build $Build -RefDir $RefDir -FactoryOrdering
} finally {
    $env:COOP_PROBE = $probe
}
