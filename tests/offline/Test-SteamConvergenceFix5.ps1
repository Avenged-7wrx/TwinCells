[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('All','Replay','Close','Handoff')][string]$Case = 'All')
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$sources = @('SteamLifecycleProbe.cs','SteamTeardownFix4Probe.cs','SteamWorkerReplayFix4Probe.cs','SteamConvergenceFix5Probe.cs') |
    ForEach-Object { Join-Path "$PSScriptRoot/fixtures" $_ }
$refs = @('0Harmony.dll','Steamworks.NET.dll') | ForEach-Object { Join-Path $RefDir $_ }
$type = (& "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources -References $refs).GetType('SteamLifecycleProbe', $true)
Write-Host "candidate=$((Get-FileHash -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Hash) case=$Case"
if ($Case -in 'All','Replay') {
    $type::ProgressingReplay((New-TestServer), (New-TestPeer 202 2), 120, 85, 0)
    # Eight SDK operations exceed the inactivity interval as a group.
    $type::ProgressingReplay((New-TestServer), (New-TestPeer 202 2), 9, 0, 1100)
}
if ($Case -in 'All','Close') {
    $type::CloseCollateral((New-TestServer), (New-TestPeer 202 2), (New-TestPeer 303 3))
    $type::WorkerCloseReceipt((New-TestServer), (New-TestPeer 202 2), (New-TestPeer 303 3))
}
if ($Case -in 'All','Handoff') { $type::HandoffBeforeRead((New-TestServer), (New-TestServer), (New-TestPeer 202 2)) }
Write-Host "PASS Steam convergence $Case"
