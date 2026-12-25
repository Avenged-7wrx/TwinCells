[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [Parameter(Mandatory)][string]$HlbootDat, [string]$Timers = $env:TC_GIANT_TRACE)
$ErrorActionPreference = 'Stop'
if ((Get-FileHash -LiteralPath $HlbootDat).Hash -ne 'A37869A3C91443B50322B2CDF29595C9644AB8FC1280342F1F17C6F616A15534') { throw 'Unexpected HL bytecode' }
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$work = [IO.Directory]::CreateTempSubdirectory('tc-giant-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Newtonsoft.Json','HashlinkNET.Bytecode','GameProxy') {
    $path = (Resolve-Path "$RefDir/$name.dll").Path
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$dll = (Resolve-Path "$Build/mod/TwinCells/TwinCells.dll").Path
$null = [Reflection.Assembly]::LoadFrom($dll)
"GIANTFIX SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$proxy = "$work/GameProxy.dll"
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
$files = 'BossReplicaOwnerChecks','BossOwnerDeliveryChecks','BossPartFactoryChecks','MobDrawNative','MobVertexProgram','MobShaderAbi','MobShaderCache','MobShaderCases','MobShaderRecovery','MobShaderBoot','MobShaderBoundary','MobDrawChecks','MobDrawSmooth2','MobDrawCost','BossPartModelReceiver','BossPartModel' |
    ForEach-Object { "$PSScriptRoot/fixtures/$_.cs" }
$files += "$PSScriptRoot/giant/GiantNative.cs", "$PSScriptRoot/giant/GiantFix.cs", "$PSScriptRoot/giant/GiantBrain.cs"
$fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + $proxy + $dll) -AsPartsFixture
try { $fixture.GetType('BossReplicaOwnerChecks', $true)::GiantFix($HlbootDat, $Timers) }
catch { throw $_.Exception.ToString() }
