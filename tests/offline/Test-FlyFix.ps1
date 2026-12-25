# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
# The two seats of GuestEnemies, with destroy and disposal in separate steps. No game, socket or Steam.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "FLYFIX SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-flyfix-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_SYNC_TRACE = $env:DCCM_MOB_SYNC_ASSERT = $env:TC_MOB_PREDICTION_DISABLE = $env:TC_MOB_HOST_CLOCK = $env:TC_MOB_FLYER_ALPHA = $null
$env:TC_MOB_KILL_PENDING = $env:TC_RX_DECODE_OUTSIDE_LOCK = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$peers = Get-Content -Raw -LiteralPath "$PSScriptRoot/fixtures/PetDamageChecks.cs"
$peers.Replace('public static class PetDamageChecks','public static partial class PetDamageChecks') |
    Set-Content -LiteralPath "$work/Peers.cs" -Encoding utf8NoBOM
$files = @("$work/Peers.cs") + @('StrikeOwnershipChecks','HitVerdictChecks','Move2Wire','HitImpulseChecks','CcIntentChecks',
    'RoomHandoverChecks','GuestEnemiesChecks','FlyFixChecks' | ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" })
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
$failed = $fixture.GetType('PetDamageChecks',$true)::FlyFixTests()
exit [int]($failed -ne 0)
