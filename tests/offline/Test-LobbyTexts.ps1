# NET13-GAMEFIX D3 and D7. The texts of the lobby pages at 1280x720 in every language of the mod, on the built DLL.
# Fresh pwsh, managed proxies. No game, VM, controller output or transport.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "LOBBY-TEXTS SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-lobbytexts-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/MenuScene.cs", "$PSScriptRoot/fixtures/MenuPadChecks.cs", "$PSScriptRoot/fixtures/LobbyPageTexts.cs" `
    -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try { $failed = $fixture.GetType('MenuPadChecks', $true)::RunTexts("$root/legacy/Resourcefile/lang") }
catch { Write-Output $_.Exception.GetBaseException().ToString(); Write-Output $_.Exception.ToString(); throw }
if ($failed) { throw "LobbyTexts: $failed failed" }
