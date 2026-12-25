# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
# NET13-ENDFIX. Opening scenes, failed exits, delayed transport and the HUD on both seats.
# Two seats, managed proxies. No game, VM, controller output or transport.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [Parameter(Mandatory)][string]$HlbootDat)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "ENDFIX SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-endfix-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
if ((Get-FileHash -LiteralPath $HlbootDat).Hash -ne 'A37869A3C91443B50322B2CDF29595C9644AB8FC1280342F1F17C6F616A15534') { throw 'Unexpected HL bytecode' }
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/MenuScene.cs", "$PSScriptRoot/fixtures/EndFixChecks.cs", "$PSScriptRoot/fixtures/EndFixNative.cs", "$PSScriptRoot/fixtures/EndFixAccept.cs" `
    -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try { $failed = $fixture.GetType('EndFixChecks', $true)::Run($HlbootDat) }
catch { Write-Output $_.Exception.GetBaseException().ToString(); throw }
if ($failed) { throw "EndFix: $failed failed" }
