# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "GUEST-THREAT SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-guest-threat-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_SYNC_TRACE = $env:DCCM_MOB_SYNC_ASSERT = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
# Share the two peers, proxy fields and native replay doubles without changing their source.
$peers = Get-Content -Raw -LiteralPath "$PSScriptRoot/fixtures/PetDamageChecks.cs"
$peers.Replace('public static class PetDamageChecks','public static partial class PetDamageChecks') |
    Set-Content -LiteralPath "$work/Peers.cs" -Encoding utf8NoBOM
$files = @("$work/Peers.cs","$PSScriptRoot/fixtures/GuestThreatChecks.cs")
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $dll + "$work/GameProxy.dll")
try {
    $failed = $fixture.GetType('PetDamageChecks',$true)::GuestThreatTests()
    exit [int]($failed -ne 0)
} catch {
    Write-Output $_.Exception.ToString()
    throw
}
