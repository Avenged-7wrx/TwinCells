[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('All','Rejected','Absent','HostExit','ClientExit','TitleHost','TitleClient','TitleCancel','SwapGuest','SwapHost','SwapSame',
        'Poll','InProcess','CancelBefore','CancelAfter','ReplaceAfter','WorkerHost','WorkerClient',
        'WorkerCancelBefore','WorkerReplaceClient','WorkerFailureClient','OverlayOff','OverlayOn','LostLobby')][string]$Case = 'All')
$ErrorActionPreference = 'Stop'
if ($Case -in 'All','Poll') {
    # Each first exit needs a fresh CLR and each SDK double has process-wide ownership.
    $cases = @()
    if ($Case -eq 'All') {
        $cases += 'Rejected','Absent','HostExit','ClientExit','TitleHost','TitleClient','TitleCancel','SwapGuest','SwapHost','SwapSame'
    }
    $cases += 'InProcess','CancelBefore','CancelAfter','ReplaceAfter','WorkerHost','WorkerClient',
        'WorkerCancelBefore','WorkerReplaceClient','WorkerFailureClient','OverlayOff','OverlayOn','LostLobby'
    $failed = @()
    foreach ($scenario in $cases) {
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $scenario
        if ($LASTEXITCODE) { $failed += $scenario }
    }
    if ($failed) { throw "Steam menu failed $($failed.Count)/$($cases.Count): $($failed -join ', ')" }
    Write-Host "PASS Steam handoff and menu, all $($cases.Count) cases"
    exit 0
}
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$sources = 'SteamLifecycleProbe.cs','SteamTeardownFix4Probe.cs','SteamWorkerReplayFix4Probe.cs','SteamConvergenceFix5Probe.cs','SteamMenuFix6Probe.cs' |
    ForEach-Object { Join-Path "$PSScriptRoot/fixtures" $_ }
$refs = '0Harmony.dll','Steamworks.NET.dll' | ForEach-Object { Join-Path $RefDir $_ }
$probe = (& "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References $refs).GetType('SteamLifecycleProbe', $true)
Write-Host "candidate=$((Get-FileHash -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Hash) case=$Case"
switch -Wildcard ($Case) {
    'Rejected' { $probe::RejectedHandoff((New-TestServer), (New-TestServer), $false) }
    'Absent' { $probe::RejectedHandoff((New-TestServer), (New-TestServer), $true) }
    '*Exit' {
        $probe::StartupPreparation((New-TestServer), (New-TestPeer 202 2), $Case -eq 'HostExit')
        $control = if ($Case -eq 'HostExit') { 'KICK' } else { 'BYE' }
        if (!$probe::Menu4((New-TestServer), (New-TestPeer 202 2), $control, 650, $false, $false)) {
            throw "First $control exit exceeded 1 ms or failed to deliver before leave"
        }
    }
    'Title*' { $probe::TitleHandoff((New-TestServer), $Case -eq 'TitleHost', $Case -eq 'TitleCancel') }
    'Swap*' { $probe::LobbySwap((New-TestServer), $Case -eq 'SwapHost', $Case -eq 'SwapSame') }
    'LostLobby' { $probe::LostLobby((New-TestServer)) }
    'Overlay*' {
        $env:TEMP = $env:TMP = [IO.Directory]::CreateTempSubdirectory('steam-overlay-').FullName
        $probe::OverlayMenu((New-TestServer), $Case -eq 'OverlayOn')
    }
    default { $probe::PollMenu((New-TestServer), $Case) }
}
Write-Host "PASS $Case"
