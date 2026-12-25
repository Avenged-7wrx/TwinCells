# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [string]$Mode)
# NET13-GAMEFIXB. The host's enemies on the guest's screen: enemies that only his game bears, a blocked kick, the partner's numbers, the
# place of an enemy that wakes up, and the wind-up of every attack. Two seats, no game, socket or Steam.
$ErrorActionPreference = 'Stop'
if (!$Mode) {
    # Each switch is read once per process.
    $failed = 0
    foreach ($mode in 'default','mask-off') {
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Mode $mode
        $failed += [int]($LASTEXITCODE -ne 0)
    }
    exit [int]($failed -ne 0)
}
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "GUEST-ENEMIES mode=$Mode SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-guest-enemies-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_SYNC_TRACE = $env:DCCM_MOB_SYNC_ASSERT = $env:TC_MOB_PREDICTION_DISABLE = $env:TC_MOB_HOST_CLOCK = $env:TC_MOB_FLYER_ALPHA = $null
$env:TC_MOB_KILL_PENDING = if ($Mode -eq 'mask-off') { '0' }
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
$files = @("$work/Peers.cs") + @('StrikeOwnershipChecks','HitVerdictChecks','Move2Wire','HitImpulseChecks','CcIntentChecks','RoomHandoverChecks','GuestEnemiesChecks' | ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" })
if ($Mode -eq 'worms') { $files += "$PSScriptRoot/fixtures/WormsChecks.cs" }
if ($Mode -eq 'grave') {
    $files += 'WormsChecks','FlyFixChecks','GraveFixChecks' | ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" }
}
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $test = $fixture.GetType('PetDamageChecks',$true)
    $failed = if ($Mode -eq 'worms') { $test::WormTests() } elseif ($Mode -eq 'grave') { $test::GraveTests() } else { $test::GuestEnemyTests() }
    exit [int]($failed -ne 0)
} catch {
    Write-Output $_.Exception.ToString()
    throw
}
