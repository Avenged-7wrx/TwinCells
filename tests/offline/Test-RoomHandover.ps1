# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [string]$Mode)
# NET13-XFIXB. The guest takes over the enemies of a room from a host who has left it: open strikes, kill masks, strikes that waited
# for the wire, effects of a keyframe. The peers and hooks are those of Test-HitVerdict. Offline: no game, socket or Steam.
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
Write-Output "ROOM-HANDOVER mode=$Mode SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-room-handover-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_SYNC_TRACE = $env:DCCM_MOB_SYNC_ASSERT = $null
$env:TC_MOB_KILL_PENDING = if ($Mode -like 'mask-off*') { '0' }
$env:TC_RX_DECODE_OUTSIDE_LOCK = if ($Mode -like '*decode-outside') { '1' }
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
# Share the two peers, proxy fields and native bodies without changing their source.
$peers = Get-Content -Raw -LiteralPath "$PSScriptRoot/fixtures/PetDamageChecks.cs"
$peers.Replace('public static class PetDamageChecks','public static partial class PetDamageChecks') |
    Set-Content -LiteralPath "$work/Peers.cs" -Encoding utf8NoBOM
$files = @("$work/Peers.cs","$PSScriptRoot/fixtures/StrikeOwnershipChecks.cs","$PSScriptRoot/fixtures/HitVerdictChecks.cs","$PSScriptRoot/fixtures/RoomHandoverChecks.cs")
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $failed = $fixture.GetType('PetDamageChecks',$true)::RoomHandoverTests()
    exit [int]($failed -ne 0)
} catch {
    Write-Output $_.Exception.ToString()
    throw
}
