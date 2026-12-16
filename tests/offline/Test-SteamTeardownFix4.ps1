[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('All','Menu','Recovery','Rehost')][string]$Case = 'All')
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$sources = @('SteamLifecycleProbe.cs','SteamTeardownFix4Probe.cs') | ForEach-Object { Join-Path "$PSScriptRoot/fixtures" $_ }
$refs = @('0Harmony.dll','Steamworks.NET.dll') | ForEach-Object { Join-Path $RefDir $_ }
$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $sources -References $refs
$type = $probe.GetType('SteamLifecycleProbe', $true)
$failed = @()
if ($Case -in 'Menu','All') {
    $type::WarmHostExit((New-TestServer))
    if (!$type::Menu4((New-TestServer),(New-TestPeer 202 2),'KICK',650,$false,$false)) { $failed += 'first KICK behind 650 ms write' }
    if (!$type::Menu4((New-TestServer),(New-TestPeer 202 2),'KICK',100,$false,$false)) { $failed += 'KICK behind 100 ms write' }
    foreach ($line in 'KICK',"KICK`n",'BYE',"BYE`n") {
        if (!$type::Menu4((New-TestServer),(New-TestPeer 202 2),$line,650,$false,$false)) { $failed += "menu '$($line.Trim())'" }
    }
    if (!$type::Menu4((New-TestServer),(New-TestPeer 202 2),'KICK',650,$false,$true)) { $failed += 'held replay cache' }
}
if ($Case -in 'Recovery','All') {
    foreach ($scenario in 'keepalive','recover','absent','retry close','unconfirmed close') {
        if (!$type::Recovery4((New-TestServer),(New-TestPeer 202 2),$scenario)) { $failed += $scenario }
    }
    if (!$type::ReplacementRejoin4((New-TestServer))) { $failed += 'rejoin replacement transport' }
    if (!$type::ClientKeepalive4((New-TestServer))) { $failed += 'client keepalive' }
}
if ($Case -in 'Rehost','All') {
    if (!$type::Rebind4((New-TestServer))) { $failed += 'TCP same port' }
    if (!$type::Handoff4((New-TestServer),(New-TestServer),(New-TestPeer 101 2),(New-TestPeer 202 3))) { $failed += 'Steam ownership' }
}
if ($failed.Count) { throw "FAIL: $($failed -join ', ')" }
Write-Host "PASS menu, recovery and rehost selection $Case"
