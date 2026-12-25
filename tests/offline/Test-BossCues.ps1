[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [Parameter(Mandatory)][string]$HlbootDat)
$ErrorActionPreference = 'Stop'
if ((Get-FileHash -LiteralPath $HlbootDat).Hash -ne 'A37869A3C91443B50322B2CDF29595C9644AB8FC1280342F1F17C6F616A15534') { throw 'Unexpected HL bytecode' }
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$work = [IO.Directory]::CreateTempSubdirectory('tc-cues-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Newtonsoft.Json','HashlinkNET.Bytecode','GameProxy') {
    $path = (Resolve-Path "$RefDir/$name.dll").Path
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$dll = (Resolve-Path "$Build/mod/TwinCells/TwinCells.dll").Path
$null = [Reflection.Assembly]::LoadFrom($dll)
"BOSSCUES SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$proxy = "$work/GameProxy.dll"
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
$files = 'Vm','Seat','Cues','Ends','Revival','Automaton' | ForEach-Object { "$PSScriptRoot/cues/$_.cs" }
$fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $proxy + $dll) -AsPartsFixture
try { $fixture.GetType('BossCueChecks', $true)::Run($HlbootDat) }
catch { throw $_.Exception.ToString() }
