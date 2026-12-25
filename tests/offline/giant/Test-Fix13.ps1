[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$RefDir,
    [Parameter(Mandatory)][string]$StoryRoot,
    [Parameter(Mandatory)][string]$NativeLogs,
    [Parameter(Mandatory)][string]$OutputDir,
    [Parameter(Mandatory)][string]$Python,
    [switch]$ExpectBaselineFailure,
    [string]$Case
)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../../..")
foreach ($key in 'Build','RefDir','StoryRoot','NativeLogs','Python') {
    Set-Variable -Name $key -Value (Resolve-Path -LiteralPath (Get-Variable -ValueOnly $key)).ProviderPath
}
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
$null = New-Item -ItemType Directory -Force -Path $OutputDir
$cases = @('Admission','BossRooms','SameCell','Switch','PeerOptions','LocalReward',
           'ColdAdmission','ColdHostOff','PhysicalBossRooms','PhysicalSameCell',
           'PhysicalSwitch','PhysicalLocalReward','NativeOrder','PhysicalNativeOrder','PhysicalPeerOptions')
$options = @('-Build',$Build,'-RefDir',$RefDir,'-StoryRoot',$StoryRoot,'-NativeLogs',$NativeLogs,'-OutputDir',$OutputDir,'-Python',$Python)

if (!$Case) {
    $env:DOTNET_TieredCompilation = '0'
    $stage = Join-Path $OutputDir 'physical-source'
    & $Python "$PSScriptRoot/Prepare-Physical.py" $repo $StoryRoot $stage
    if ($LASTEXITCODE) { throw 'Could not materialize the physical-world fixture' }
    foreach ($item in $cases) {
        & "$PSHOME/pwsh.exe" -NoLogo -NoProfile -File $PSCommandPath @options -Case $item *> "$OutputDir/$item.log"
        # On the pinned parent the physical receiver can stop early at its first
        # rejected transaction. The checker requires the observed failure for
        # each scenario and rejects missing output and compilation failures.
        if ($LASTEXITCODE -and (!$ExpectBaselineFailure -or $item -in $cases[0..5])) {
            throw "Incomplete replay $item in $OutputDir"
        }
    }
    $flags = if ($ExpectBaselineFailure) { '--baseline' }
    & $Python "$PSScriptRoot/Check-Results.py" $OutputDir @($flags | Where-Object { $_ })
    $expected = if ($ExpectBaselineFailure) { 1 } else { 0 }
    if ($LASTEXITCODE -ne $expected) { throw "Unexpected regression verdict in $OutputDir" }
    return
}

if ($Case -notin $cases) { throw "Unknown replay $Case" }
$variant = $Case.StartsWith('Physical')
$name = if ($variant) { $Case.Substring(8) } else { $Case }
$env:GIANT13_HOST_OFF = if ($Case -eq 'ColdHostOff') { '1' } else { $null }
$review = Join-Path $StoryRoot 'review-giant-fix12'
$env:TWINCELLS_REVIEW_NATIVE = if ($name -eq 'NativeOrder') { $NativeLogs }
    elseif ($name -in 'BossRooms','LocalReward') { "$review/logs" }
    else { "$StoryRoot/review-giant-fix10/logs" }
$work = Join-Path $OutputDir ("scratch-" + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$env:TEMP = $env:TMP = $work
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:COOP_PROBE = $null
$dll = Join-Path $Build 'mod/TwinCells/TwinCells.dll'
"VERIFIED $Case SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
Push-Location -LiteralPath $work
try {
    [Environment]::CurrentDirectory = $work
    $refs = foreach ($assembly in '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Newtonsoft.Json','GameProxy') {
        $path = Join-Path $RefDir "$assembly.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($assembly -ne 'GameProxy') { $path }
    }
    $null = [Reflection.Assembly]::LoadFrom($dll)
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll" | Out-Null
    $files = @('BossReplicaOwnerChecks','BossOwnerDeliveryChecks','BossPartFactoryChecks','BossPartModelReceiver','BossPartModel',
               'MobDrawNative','MobVertexProgram','MobShaderAbi','MobShaderCache','MobShaderCases','MobShaderRecovery','MobShaderBoot','MobShaderBoundary','MobDrawChecks','MobDrawSmooth2','MobDrawCost','BossPartActivationChecks','BossPartFactoryOrderingChecks') |
        ForEach-Object { "$repo/tests/offline/fixtures/$_.cs" }
    $files += @('LifecycleCases','LifecycleVariants','LifecycleEdges','LifecycleDelivery','ClosureCases','HostPartCases','ActivationDelivery') |
        ForEach-Object { "$StoryRoot/giant-fix9/$_.cs" }
    $files += @("$StoryRoot/giant-fix10/LighthouseBytecode.cs","$StoryRoot/giant-fix10/Cinematic.cs",
                "$StoryRoot/giant-fix11/HoldHistory.cs","$StoryRoot/giant-fix11/SisterScenes.cs","$StoryRoot/giant-fix11/ChainFrames.cs",
                "$StoryRoot/review-giant-fix9/Frame.cs","$StoryRoot/review-giant-fix11/WireHistory.cs",
                "$StoryRoot/review-giant-fix11/HostRooms.cs","$StoryRoot/review-giant-fix11/PlayerCases.cs","$review/ReviewCases.cs")
    if ($variant) {
        $files = foreach ($file in $files) {
            $candidate = Join-Path "$OutputDir/physical-source" ([IO.Path]::GetFileName($file))
            if (Test-Path -LiteralPath $candidate) { $candidate } else { $file }
        }
        $files += "$PSScriptRoot/PhysicalReview.cs"
    }
    if ($variant -or $name -in 'ColdAdmission','ColdHostOff') { $files += "$PSScriptRoot/AdmissionOrderChecks.cs" }
    if ($name -eq 'NativeOrder') { $files += "$PSScriptRoot/NativeOrderChecks.cs" }
    $rebuild = $variant -and $name -in 'NativeOrder','SameCell','Switch'
    if (!$variant -or $rebuild -or $name -in 'BossRooms','LocalReward') {
        $stage = Join-Path $work 'story-boundaries'
        $null = New-Item -ItemType Directory -Path $stage
        $flags = @('--historical')
        if ($variant) {
            Copy-Item -LiteralPath "$OutputDir/physical-source/BossReplicaOwnerChecks.cs" -Destination $stage
            if ($rebuild) {
                Copy-Item -LiteralPath "$OutputDir/physical-source/WireHistory.cs" -Destination $stage
                $flags += '--rebuild'
            }
        } else { $flags += '--direct' }
        & $Python "$PSScriptRoot/Prepare-Fix15.py" $repo $StoryRoot $stage @flags
        if ($LASTEXITCODE) { throw 'Could not bind the historical native story endpoints' }
        $files = foreach ($source in $files) {
            $bound = Join-Path $stage ([IO.Path]::GetFileName($source))
            if (Test-Path -LiteralPath $bound) { $bound } else { $source }
        }
        $files += "$PSScriptRoot/StoryGameBoundaries.cs"
    }
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $files -References ($refs+"$work/GameProxy.dll"+$dll)
    $methods = @{ Admission='ReviewAdmission'; BossRooms='ReviewExtraRooms'; SameCell='ReviewSameCell'
                  Switch='ReviewSwitch'; PeerOptions='ReviewPeerOptions'; LocalReward='ReviewLocalReward'
                  NativeOrder='CheckRegisteredSuccessor'; ColdAdmission='CheckColdAdmission'; ColdHostOff='CheckColdAdmission' }
    if ($Case -eq 'PhysicalPeerOptions') { $methods.PeerOptions = 'CheckNegotiatedHostOffFight' }
    $method = $fixture.GetType('BossReplicaOwnerChecks',$true).GetMethod($methods[$name])
    try { $null = $method.Invoke($null,@()) } catch { throw $_.Exception.ToString() }
} finally {
    Pop-Location
    [Environment]::CurrentDirectory = $OutputDir
    $dir = Get-Item -LiteralPath $work
    if ($dir.Parent.FullName -ine $OutputDir -or !$dir.Name.StartsWith('scratch-') -or
        $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected scratch $work" }
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
