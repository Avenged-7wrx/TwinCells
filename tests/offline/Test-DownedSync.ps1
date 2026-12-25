# Fresh pwsh 7. The downed state on both PCs: same-id doors, scenes, a lost connection, the revive button.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$HlbootDat)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir -or !$HlbootDat) { $config=Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json }
if (!$RefDir) { $RefDir=$config.RefDir }
if (!$HlbootDat) { $HlbootDat=Join-Path (Split-Path $config.SteamApi64 -Parent) 'hlboot.dat' }
$work=[IO.Directory]::CreateTempSubdirectory('downed-sync-').FullName
$env:DCCM_OverridePath_CORE_ROOT=Join-Path $work 'dccm/coremod'
$dll=(Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
"DOWNED-SYNC sha256=$((Get-FileHash -LiteralPath $dll).Hash)"
$refs=foreach ($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET','GameProxy') {
    $path=Join-Path $RefDir "$name.dll"
    $null=[Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null=[Reflection.Assembly]::LoadFrom($dll)
$proxy=Join-Path $work 'GameProxy.dll'
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
# The managed proxy heap and the two-seat fake-death stubs of Test-PairPlayer.
$names=@('PairNativeFixture','PairDropFixture','PairPinnedGraph','PairPinnedWriter','PairShapeChecks',
    'PairProcessFixture','PairSteamFixture','StoryDiskFixture','PairStoryCrashFixture','PairPlayerRegression','DownedSync')
$sources=@($names | ForEach-Object {Join-Path $PSScriptRoot "fixtures/$_.cs"})
$sources+=@(Get-ChildItem "$PSScriptRoot/fixtures/AuditIdentity*.cs" -File | ForEach-Object FullName)
$fixture=& "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources $sources -References ($refs+@($proxy,$dll))
try { $fixture.GetType('PairNativeFixture',$true)::RunDownedSync($work,[IO.Path]::GetFullPath($HlbootDat)) }
catch { Write-Output $_.Exception.GetBaseException().ToString(); throw }
