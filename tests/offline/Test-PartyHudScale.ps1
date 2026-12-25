# NET13 UIA. C55: the partner's HP plate grows with the game's text at 1440p and 4K, on the built DLL.
# Fresh pwsh, managed proxies. No game, VM or transport.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "PARTY-HUD-SCALE SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-hudscale-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/MenuScene.cs", "$PSScriptRoot/fixtures/PartyHudScaleChecks.cs" `
    -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try { $failed = $fixture.GetType('PartyHudScaleChecks', $true)::Run() }
catch { Write-Output $_.Exception.GetBaseException().ToString(); throw }
if ($failed) { throw "PartyHudScale: $failed failed" }
