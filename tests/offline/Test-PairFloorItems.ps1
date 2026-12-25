# Fresh pwsh 7. NET13 SAVEFIX: the host carries an item that this floor was made with, and the pair is saved and continued.
[CmdletBinding()]
# -Keep leaves the ordinary saves in that folder. -Load reads them with another build (Beta 1.2 reads what this build saves).
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$HlbootDat, [string]$Keep, [string]$Load)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir -or !$HlbootDat) { $config=Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json }
if (!$RefDir) { $RefDir=$config.RefDir }
if (!$HlbootDat) { $HlbootDat=Join-Path (Split-Path $config.SteamApi64 -Parent) 'hlboot.dat' }
# Keep the patched HaxeVirtual.AsObject<T> call sites stable across the repeated saves.
# Match the B16D benchmark runtime in this fixture only (see Run-MobAliasReplay.ps1).
if ($env:DOTNET_TieredCompilation -ne '0') {
    $previous=$env:DOTNET_TieredCompilation
    try {
        $env:DOTNET_TieredCompilation='0'
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -HlbootDat $HlbootDat -Keep $Keep -Load $Load
        exit $LASTEXITCODE
    } finally { $env:DOTNET_TieredCompilation=$previous }
}
$work=[IO.Directory]::CreateTempSubdirectory('pair-floor-items-').FullName
$env:DCCM_OverridePath_CORE_ROOT=Join-Path $work 'dccm/coremod'
$dll=(Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
"PAIR-FLOOR-ITEMS sha256=$((Get-FileHash -LiteralPath $dll).Hash)"
$refs=foreach ($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET','GameProxy') {
    $path=Join-Path $RefDir "$name.dll"
    $null=[Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null=[Reflection.Assembly]::LoadFrom($dll)
$proxy=Join-Path $work 'GameProxy.dll'
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
$names=@('PairNativeFixture','PairDropFixture','PairPinnedGraph','PairPinnedWriter','PairShapeChecks',
    'PairProcessFixture','PairSteamFixture','StoryDiskFixture','PairStoryCrashFixture','PairPlayerRegression','PairFloorItems')
$sources=@($names | ForEach-Object {Join-Path $PSScriptRoot "fixtures/$_.cs"})
$sources+=@(Get-ChildItem "$PSScriptRoot/fixtures/AuditIdentity*.cs" -File | ForEach-Object FullName)
$fixture=& "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources $sources -References ($refs+@($proxy,$dll))
$fixture.GetType('PairShapeChecks',$true)::Run([IO.Path]::GetFullPath($HlbootDat))
$fixture.GetType('PairNativeFixture',$true)::RunFloorItems($work,$Keep,$Load)
