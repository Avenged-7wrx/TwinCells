[CmdletBinding(DefaultParameterSetName='Fix16')]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$RefDir,
    [Parameter(Mandatory)][string]$StoryRoot,
    [Parameter(Mandatory)][string]$OutputDir,
    [Parameter(Mandatory)][string]$Python,
    # Both suites use the same detached callbacks and run each case in both orders.
    [Parameter(ParameterSetName='Fix15')][switch]$Fix15,
    [Parameter(ParameterSetName='Fix16')][switch]$ExpectBaselineFailure
)
$ErrorActionPreference = 'Stop'
$out = [IO.Path]::GetFullPath($OutputDir)
$review = "$StoryRoot/review-giant-fix15"
$stage = "$out/fixtures"
$env:PYTHONDONTWRITEBYTECODE = '1'
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_gcServer = '0'
$env:GIANT15_PIN = "$review/logs/native"
$flags = @()
if ($ExpectBaselineFailure) { $flags += '--baseline' }
& $Python "$PSScriptRoot/Prepare-Fix16.py" $review $stage @flags
if ($LASTEXITCODE) { throw 'Could not bind the review native callbacks' }

if ($Fix15) {
    $checker = 'Check-Fix15.py'
    $cases = @('RestoredAwards', 'HostDisabledRestoredAwards', 'ColdAwardLedger', 'CreditsReceipt',
        'CineMenuReceipt', 'NoticeBetweenFrames', 'NativeLocalRewards', 'ActualDoorOrder',
        'CompletedDoorReads', 'ContinuousWave', 'RetainedWave', 'LateClone', 'StandardCloneFactory',
        'DelayedFormBind', 'ReceiptToggleOrders', 'DelayedKeeperDoorOrder')
} else {
    $checker = 'Check-Fix16.py'
    $cases = @('DisconnectGuardFinish', 'DisconnectAtFinish', 'DisconnectSaveRetry', 'CatAcrossLoad',
        'LastCreditsPayout', 'PaidAcrossLoad', 'KeeperRestoredDoorState', 'HostOptionAtLethal',
        'RetiredOnOtherLevel', 'HostAwardRuns', 'UnwrittenAwardAcrossLoad')
    if (!$ExpectBaselineFailure) { $cases += 'HostAwardRestart', 'CrossModeCarry' }
}
$failed = $false
foreach ($order in 'native-order', 'world-first') {
    $env:GIANT15_ALT = if ($order -eq 'world-first') { '1' } else { $null }
    $dir = "$out/$order"
    $null = New-Item -ItemType Directory -Force -Path $dir
    $options = @('-Build', $Build, '-RefDir', $RefDir, '-StoryRoot', $StoryRoot,
        '-OutputDir', $dir, '-Python', $Python, '-Review14Controls')
    foreach ($case in $cases) {
        & "$PSHOME/pwsh.exe" -NoLogo -NoProfile -File "$stage/Test-ReviewOrder.ps1" @options -Case $case *> "$dir/$case.log"
        $code = $LASTEXITCODE
        "$order $case exit=$code"
        if ($code) { $failed = $true }
    }
    & $Python "$PSScriptRoot/$checker" $dir @flags
    if ($LASTEXITCODE) { $failed = $true }
}
exit [int]$failed
