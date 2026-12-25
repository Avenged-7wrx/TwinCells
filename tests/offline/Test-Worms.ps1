# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/Test-GuestEnemies.ps1" -Build $Build -RefDir $RefDir -Mode worms
exit $LASTEXITCODE
