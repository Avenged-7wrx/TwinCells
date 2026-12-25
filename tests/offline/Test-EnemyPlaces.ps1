# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [string]$Mode)
# NET13-GAMEFIXE. Where the host's enemies stand on the guest's screen: on which floor behind a warp or a fall, and behind a second wrapper
# of the same enemy, as a boss had it behind a Continue. Two seats, no game, socket or Steam.
$ErrorActionPreference = 'Stop'
if (!$Mode) {
    # Each switch is read once per process.
    $failed = 0
    foreach ($mode in 'default','prediction-off') {
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Mode $mode
        $failed += [int]($LASTEXITCODE -ne 0)
    }
    exit [int]($failed -ne 0)
}
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "ENEMY-PLACES mode=$Mode SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-enemy-places-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_SYNC_TRACE = $env:DCCM_MOB_SYNC_ASSERT = $env:TC_MOB_KILL_PENDING = $env:TC_MOB_HOST_CLOCK = $env:TC_MOB_FLYER_ALPHA = $null
$env:TC_MOB_PREDICTION_DISABLE = if ($Mode -eq 'prediction-off') { '1' }
$env:TC_RX_DECODE_OUTSIDE_LOCK = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
# Share the two peers, their hooks and their link without changing their source.
$peers = Get-Content -Raw -LiteralPath "$PSScriptRoot/fixtures/PetDamageChecks.cs"
$peers.Replace('public static class PetDamageChecks','public static partial class PetDamageChecks') |
    Set-Content -LiteralPath "$work/Peers.cs" -Encoding utf8NoBOM
$files = @("$work/Peers.cs") + @('StrikeOwnershipChecks','HitVerdictChecks','Move2Wire','HitImpulseChecks','CcIntentChecks','RoomHandoverChecks','GuestEnemiesChecks','EnemyPlacesChecks' | ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" })
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $failed = $fixture.GetType('PetDamageChecks',$true)::EnemyPlaceTests()
    exit [int]($failed -ne 0)
} catch {
    Write-Output $_.Exception.ToString()
    throw
}
