[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$sources = @('SteamLifecycleProbe.cs','SteamTeardownFix4Probe.cs','SteamWorkerReplayFix4Probe.cs') | ForEach-Object { Join-Path "$PSScriptRoot/fixtures" $_ }
$refs = @('0Harmony.dll','Steamworks.NET.dll') | ForEach-Object { Join-Path $RefDir $_ }
$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $sources -References $refs
$type = $probe.GetType('SteamLifecycleProbe', $true)
$failed = @()
foreach ($scenario in 'accept','reject','park receipt','park pipe','park snapshot','final accepted','final timeout') {
    try {
        if (!$type::WorkerReplay4((New-TestServer),(New-TestPeer 202 2),$scenario)) { $failed += $scenario }
    } catch { Write-Host "FAIL $scenario - $($_.Exception.GetBaseException().Message)"; $failed += $scenario }
}
if ($failed.Count) { throw "Failed worker replay scenarios: $($failed -join ', ')" }
Write-Host 'PASS worker replay, ready admission, ordered recovery and bounded timeout'
