# NET13-WORLDA. Doors, switches, plates and breakable floors on two seats: together, in separate rooms, late join, reconnect.
# Fresh pwsh 7. The built interaction code and wire on the offline proxy heap. The native bodies are in fixtures/DoorWorld.cs.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath("$PSScriptRoot/../..")
if (!$RefDir) { $RefDir=(Get-Content -Raw "$repo/build/local.json" | ConvertFrom-Json).RefDir }
$work=[IO.Directory]::CreateTempSubdirectory('door-world-').FullName
$env:DCCM_OverridePath_CORE_ROOT="$work/dccm/coremod"
$dll=(Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
"DoorWorld sha256=$((Get-FileHash -LiteralPath $dll).Hash)"
$refs=foreach ($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET','GameProxy') {
    $path=Join-Path $RefDir "$name.dll"
    $null=[Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null=[Reflection.Assembly]::LoadFrom($dll)
$proxy="$work/GameProxy.dll"
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
$names=@('PairNativeFixture','PairDropFixture','PairPinnedGraph','PairPinnedWriter','PairShapeChecks',
    'PairProcessFixture','PairSteamFixture','StoryDiskFixture','PairStoryCrashFixture','PairPlayerRegression','DoorWorld')
$sources=@($names | ForEach-Object {Join-Path $PSScriptRoot "fixtures/$_.cs"})
$sources+=@(Get-ChildItem "$PSScriptRoot/fixtures/AuditIdentity*.cs" -File | ForEach-Object FullName)
$fixture=& "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources $sources -References ($refs+@($proxy,$dll))
try { $fixture.GetType('PairNativeFixture',$true)::RunDoorWorld($work) }
catch { throw $_.Exception.ToString() }
