[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$RefDir,
    [Parameter(Mandatory)][string]$StoryRoot,
    [Parameter(Mandatory)][string]$OutputDir,
    [Parameter(Mandatory)][string]$Python,
    [string]$Case,
    [switch]$WithControlCases,
    [switch]$Review14Controls
)
$ErrorActionPreference = 'Stop'
if ($env:DOTNET_gcConcurrent -eq '0' -and $env:DOTNET_gcServer -eq '0' -and $env:DOTNET_TieredCompilation -eq '0') {
    "MEASURE processAffinity=$((Get-Process -Id $PID).ProcessorAffinity) workstationGC=$(![Runtime.GCSettings]::IsServerGC) concurrentGC=$env:DOTNET_gcConcurrent tiered=$env:DOTNET_TieredCompilation"
}
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../../..")
$review = "$StoryRoot/review-giant-fix13"
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
if (!$Case) {
    $null = New-Item -ItemType Directory -Force -Path $OutputDir
    $cases = @('NativeSkillThree','NativeSkillFour','ConnectedHostWaves','DualConcierge','LateSeal','FormReveal','AwardOrder','PlayingRewards')
    $cases += 'ToggleWaveGc','ToggleConcierges','ToggleSeal','ToggleReveal','ToggleAward','ToggleReceipts','RewardEndpoints'
    if ($WithControlCases) {
        $cases += 'RegisteredTentacleOrders','TentacleOrders','DuoDoors','NativeArrivalOrders','ConnectedHostOptions','RestartHostOptions','NegotiatedLateRewards','PeerFights'
    }
    $options = @('-Build',$Build,'-RefDir',$RefDir,'-StoryRoot',$StoryRoot,'-OutputDir',$OutputDir,'-Python',$Python)
    $failed = 0
    foreach ($item in $cases) {
        & "$PSHOME/pwsh.exe" -NoLogo -NoProfile -File $PSCommandPath @options -Case $item *> "$OutputDir/$item.log"
        "$item exit=$LASTEXITCODE"
        if ($LASTEXITCODE) { $failed++ }
    }
    & $Python "$PSScriptRoot/Check-Fix14.py" $OutputDir
    $reviewExit = $LASTEXITCODE
    "Game-order replays $($cases.Count - $failed)/$($cases.Count), review assertions exit=$reviewExit"
    exit [int]($failed -ne 0 -or $reviewExit -ne 0)
}
$work = Join-Path $OutputDir ('temp-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$env:TEMP = $env:TMP = $work
$env:COOP_PROBE = $null
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:TWINCELLS_REVIEW_NATIVE = "$review/logs"
Push-Location -LiteralPath $work
try {
    [Environment]::CurrentDirectory = $work
    # A directly selected case must also negotiate from an empty receiver.
    # Materialize its source in this process's private directory, including on retries.
    $stage = Join-Path $work 'physical-source'
    & $Python "$PSScriptRoot/Prepare-Physical.py" $repo $StoryRoot $stage | Out-Null
    if ($LASTEXITCODE) { throw 'Physical fixture preparation failed' }
    & $Python "$PSScriptRoot/Prepare-Fix15.py" $repo $StoryRoot $stage
    if ($LASTEXITCODE) { throw 'Native story fixture preparation failed' }
    if ($Review14Controls) { $env:GIANT14_DUMP = "$StoryRoot/review-giant-fix14/logs/native" }
    $dll = "$Build/mod/TwinCells/TwinCells.dll"
    "VERIFIED $Case DLL=$((Get-FileHash -LiteralPath $dll).Hash)"
    $refs = foreach ($name in '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Newtonsoft.Json','GameProxy') {
        $path = "$RefDir/$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $null = [Reflection.Assembly]::LoadFrom($dll)
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll" | Out-Null
    $files = @('BossReplicaOwnerChecks','BossOwnerDeliveryChecks','BossPartFactoryChecks','BossPartModelReceiver','BossPartModel',
               'MobDrawNative','MobVertexProgram','MobShaderAbi','MobShaderCache','MobShaderCases','MobShaderRecovery','MobShaderBoot','MobShaderBoundary','MobDrawChecks','MobDrawSmooth2','MobDrawCost','BossPartActivationChecks','BossPartFactoryOrderingChecks') |
        ForEach-Object { "$repo/tests/offline/fixtures/$_.cs" }
    $files += @('LifecycleCases','LifecycleVariants','LifecycleEdges','LifecycleDelivery','ClosureCases','HostPartCases','ActivationDelivery') |
        ForEach-Object { "$StoryRoot/giant-fix9/$_.cs" }
    $files += "$StoryRoot/giant-fix10/LighthouseBytecode.cs","$StoryRoot/giant-fix10/Cinematic.cs","$StoryRoot/giant-fix11/HoldHistory.cs",
              "$StoryRoot/giant-fix11/SisterScenes.cs","$StoryRoot/giant-fix11/ChainFrames.cs","$StoryRoot/review-giant-fix9/Frame.cs",
              "$StoryRoot/review-giant-fix11/WireHistory.cs","$StoryRoot/review-giant-fix11/HostRooms.cs","$StoryRoot/review-giant-fix11/PlayerCases.cs",
              "$StoryRoot/review-giant-fix12/ReviewCases.cs"
    $files += "$PSScriptRoot/AdmissionOrderChecks.cs","$PSScriptRoot/PhysicalReview.cs","$PSScriptRoot/NativeOrderChecks.cs","$PSScriptRoot/ToggleBackChecks.cs","$PSScriptRoot/StoryReceiptEffects.cs","$PSScriptRoot/StoryGameBoundaries.cs"
    $files += @('IndependentOrders','MoreOrders','WireTransitions','RegisteredWaves','ConnectedOptions','WholeFrameCosts') |
        ForEach-Object { "$review/$_.cs" }
    if ($Review14Controls) {
        $files += (Get-ChildItem -LiteralPath "$StoryRoot/review-giant-fix14/controls" -File -Filter '*.cs' | Sort-Object Name).FullName
        $files += "$PSScriptRoot/Fix15ReceiptOrders.cs"
    }
    $files = foreach ($source in $files) {
        $physical = Join-Path $stage ([IO.Path]::GetFileName($source))
        if (Test-Path -LiteralPath $physical) { $physical } else { $source }
    }
    $assembly = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs + "$work/GameProxy.dll" + $dll)
    $method = $assembly.GetType('BossReplicaOwnerChecks',$true).GetMethod($Case)
    try { $null = $method.Invoke($null,@()) } catch { throw $_.Exception.ToString() }
} finally {
    Pop-Location
    [Environment]::CurrentDirectory = $OutputDir
    $dir = Get-Item -LiteralPath $work
    if ($dir.Parent.FullName -ine $OutputDir -or !$dir.Name.StartsWith('temp-') -or
        $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $dir.FullName -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) { throw "Unexpected scratch $work" }
    Remove-Item -LiteralPath $dir.FullName -Force -Recurse
}
