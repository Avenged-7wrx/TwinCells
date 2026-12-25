# Fresh pwsh, isolated managed proxies. No game, VM, controller output or transport.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "RENDER-DIET SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-render-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:COOP_SYNC_DISABLE_COLORS = $env:COOP_PROBE = $env:TC_PARTNER_BODY_PHYSICS_DISABLE = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/RenderDietChecks.cs" -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $fixture.GetType('RenderDietChecks',$true)::Run()
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
}
