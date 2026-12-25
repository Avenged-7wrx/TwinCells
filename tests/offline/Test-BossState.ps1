[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [Parameter(Mandatory)][string]$HlbootDat)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$work = [IO.Directory]::CreateTempSubdirectory('tc-bossstate-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','HashlinkNET.Bytecode','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "BOSSSTATE SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
# Share the two peers, proxy fields and wire of PetDamage without changing its driver.
$source = Get-Content -Raw -LiteralPath "$PSScriptRoot/fixtures/PetDamageChecks.cs"
$source.Replace('public static class PetDamageChecks','public static partial class PetDamageChecks') |
    Set-Content -LiteralPath "$work/Peers.cs" -Encoding utf8NoBOM
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources "$work/Peers.cs","$PSScriptRoot/fixtures/BossStateChecks.cs" -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $suite = $fixture.GetType('PetDamageChecks',$true)
    $failed = $suite::BossStateTests($HlbootDat,$dll)
    exit [int]($failed -ne 0)
} catch { Write-Output $_.Exception.ToString(); throw }
