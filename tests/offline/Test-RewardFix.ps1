# Windows x64 offline ABI regression. Run optimized code even on the first attempt.
# Optional -EndingCopy (or TC_REWARD_ENDING_COPY) points at the detached king-save-g31 fixture.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [string]$HlbootDat,
    [ValidateSet("All","ABI","Ordinary","Shared","Archive")][string]$Case="All", [string]$EndingCopy=$env:TC_REWARD_ENDING_COPY)
$ErrorActionPreference='Stop'
if ($Case -eq 'All' -or $env:DOTNET_TieredCompilation -ne '0') {
    $previous=$env:DOTNET_TieredCompilation
    try {
        $env:DOTNET_TieredCompilation='0'
        $cases=if($Case -eq 'All'){'ABI','Ordinary','Shared'; if($EndingCopy){'Archive'}}else{$Case}
        $failed=0
        foreach($row in $cases) {
            & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $row -HlbootDat "$HlbootDat" -EndingCopy "$EndingCopy"
            if ($LASTEXITCODE) { $failed++ }
        }
        exit [int]($failed -ne 0)
    } finally { $env:DOTNET_TieredCompilation=$previous }
}
$work=[IO.Directory]::CreateTempSubdirectory('rewardfix-').FullName
$dll=(Resolve-Path "$Build/mod/TwinCells/TwinCells.dll").Path
"REWARDFIX sha256=$((Get-FileHash $dll).Hash)"
# One leaf in a private test DLL. MOVQ reg,reg preserves the low double and zeros bits 127:64.
$tools=Get-ChildItem "$env:ProgramFiles/Microsoft Visual Studio/*/*/VC/Tools/MSVC/*/bin/Hostx64/x64/ml64.exe" |
    Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty DirectoryName
if (!$tools) { throw 'MSVC x64 tools required for the ABI stand-in' }
$stub="$work/RewardReturn"
@('.code','RewardReturn PROC','    mov eax,ecx',(6..15 | ForEach-Object {"    movq xmm$_,xmm$_"}),'    ret','RewardReturn ENDP','END') |
    ForEach-Object { $_ } | Set-Content "$stub.asm" -Encoding ascii
& "$tools/ml64.exe" /nologo /c "/Fo$stub.obj" "$stub.asm"
if ($LASTEXITCODE) { throw 'ml64 failed' }
& "$tools/link.exe" /nologo /dll /noentry /nodefaultlib /export:RewardReturn "/out:$stub.dll" "$stub.obj"
if ($LASTEXITCODE) { throw 'link failed' }
$refs=foreach ($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET','GameProxy') {
    $null=[Reflection.Assembly]::LoadFrom("$RefDir/$name.dll")
    if ($name -ne "GameProxy") { "$RefDir/$name.dll" }
}
$null=[Reflection.Assembly]::LoadFrom($dll)
$compile="$PSScriptRoot/../../build/gates/Compile-InMemory.ps1"
if ($Case -eq "ABI") {
    $assembly=& $compile -AsPartsFixture -Sources "$PSScriptRoot/fixtures/RewardFix.cs" -References $dll
    $assembly.GetType('RewardFix',$true)::Run($work)
    return
}
$env:DCCM_OverridePath_CORE_ROOT=Join-Path $work 'dccm/coremod'
if ($Case -eq 'Archive') {
    if (!$EndingCopy) { throw 'Archive needs a detached ending copy with both seats' }
    foreach ($seat in 'Host','Client') {
        $dest=[IO.Directory]::CreateDirectory("$work/$seat/TwinCells").FullName
        Copy-Item -LiteralPath "$EndingCopy/$seat/TwinCells/Pairs" -Destination $dest -Recurse
    }
}
$proxy=Join-Path $work 'GameProxy.dll'
& "$PSScriptRoot/../../build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
$names=@('RewardFix','RewardSeats','PairNativeFixture','PairDropFixture','PairPinnedGraph','PairPinnedWriter','PairShapeChecks',
    'PairProcessFixture','PairSteamFixture','StoryDiskFixture','PairStoryCrashFixture','PairPlayerRegression','PairRunEnd','PairWaysOut','PairPartnerGone','PairRestFix')
$sources=@($names | ForEach-Object {Join-Path $PSScriptRoot "fixtures/$_.cs"})
$sources+=@(Get-ChildItem "$PSScriptRoot/fixtures/AuditIdentity*.cs" -File | ForEach-Object FullName)
$fixture=& $compile -AsPartsFixture -Sources $sources -References ($refs+@($proxy,$dll))
$fixture.GetType('PairShapeChecks',$true)::Run([IO.Path]::GetFullPath($HlbootDat))
$fixture.GetType('RewardFix',$true)::Load($work)
try { $fixture.GetType('PairNativeFixture',$true)::RewardSeats($work,[int]($Case -ne 'Ordinary'),$Case -eq 'Archive') }
catch { Write-Output $_.Exception.GetBaseException().ToString(); throw }
