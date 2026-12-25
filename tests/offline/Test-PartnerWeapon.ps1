# Fresh pwsh 7. The partner's weapon on the other PC: every weapon of the pinned game, drawn there for the first time.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$HlbootDat)
$ErrorActionPreference='Stop'
$repo=Split-Path (Split-Path $PSScriptRoot)
if (!$RefDir -or !$HlbootDat) { $config=Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json }
if (!$RefDir) { $RefDir=$config.RefDir }
if (!$HlbootDat) { $HlbootDat=Join-Path (Split-Path $config.SteamApi64 -Parent) 'hlboot.dat' }
$work=[IO.Directory]::CreateTempSubdirectory('partner-weapon-').FullName
$env:DCCM_OverridePath_CORE_ROOT=Join-Path $work 'dccm/coremod'
$dll=(Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
"PARTNER-WEAPON sha256=$((Get-FileHash -LiteralPath $dll).Hash)"
$refs=foreach ($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET','GameProxy') {
    $path=Join-Path $RefDir "$name.dll"
    $null=[Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null=[Reflection.Assembly]::LoadFrom($dll)
$proxy=Join-Path $work 'GameProxy.dll'
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
# The managed proxy heap of Test-DownedSync.
$names=@('PairNativeFixture','PairDropFixture','PairPinnedGraph','PairPinnedWriter','PairShapeChecks',
    'PairProcessFixture','PairSteamFixture','StoryDiskFixture','PairStoryCrashFixture','PairPlayerRegression','DownedSync','PartnerWeapon')
$sources=@($names | ForEach-Object {Join-Path $PSScriptRoot "fixtures/$_.cs"})
$sources+=@(Get-ChildItem "$PSScriptRoot/fixtures/AuditIdentity*.cs" -File | ForEach-Object FullName)
$fixture=& "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources $sources -References ($refs+@($proxy,$dll))
try { $fixture.GetType('PairNativeFixture',$true)::RunPartnerWeapon($work,[IO.Path]::GetFullPath($HlbootDat)) }
catch { Write-Output $_.Exception.GetBaseException().ToString(); throw }
