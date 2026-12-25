# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [string]$Mode)
# The methods that the first fight of a session still compiles after the lobby has prepared its table (SessionPrejit). Two seats, a fresh
# process. Offline: no game, socket or Steam.
$ErrorActionPreference = 'Stop'
if (!$Mode) {
    # The runtime compiles a method once per process.
    $failed = 0
    foreach ($mode in 'cold','prepared') {
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Mode $mode
        $failed += [int]($LASTEXITCODE -ne 0)
    }
    exit [int]($failed -ne 0)
}
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "FIRST-FIGHT mode=$Mode SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-first-fight-').FullName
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
# Share the two peers, their hooks and their link without changing their source.
$peers = Get-Content -Raw -LiteralPath "$PSScriptRoot/fixtures/PetDamageChecks.cs"
$peers.Replace('public static class PetDamageChecks','public static partial class PetDamageChecks') |
    Set-Content -LiteralPath "$work/Peers.cs" -Encoding utf8NoBOM
$files = @("$work/Peers.cs") + @('StrikeOwnershipChecks','HitVerdictChecks','Move2Wire','HitImpulseChecks','CcIntentChecks','FirstFightChecks' | ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" })
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
# type::method of every Harmony original
$originals = [string[]](Get-Content -LiteralPath "$root/build/patch-targets.txt" | Where-Object { $_ -and $_[0] -ne '#' } | ForEach-Object { $_.Split("`t")[2].Split('(')[0] })
try {
    $failed = $fixture.GetType('PetDamageChecks',$true)::FirstFight($Mode, $originals)
    exit [int]($failed -ne 0)
} catch {
    Write-Output $_.Exception.ToString()
    throw
}
