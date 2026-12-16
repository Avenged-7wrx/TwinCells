[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('Close','Timing','Both')][string]$Case = 'Both')
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/SteamLifecycleProbe.cs') -References (Join-Path $RefDir '0Harmony.dll')
$type = $probe.GetType('SteamLifecycleProbe', $true)
if ($Case -in 'Close','Both') { $type::Close((New-TestServer), (New-TestPeer 202 2)) }
if ($Case -in 'Timing','Both') {
    $samples = @()
    foreach ($trial in 1..3) {
        foreach ($line in 'KICK','BYE') {
            $samples += $type::FinalControl((New-TestServer), (New-TestPeer 202 2), $line)
        }
        $samples += $type::SlowFinalControl((New-TestServer), (New-TestPeer 202 2))
        $samples += $type::BlockedMenu((New-TestServer), @((New-TestPeer 101 2), (New-TestPeer 202 3), (New-TestPeer 303 4)))
        $samples += $type::Shutdown((New-TestServer), $false)
        $samples += $type::Shutdown((New-TestServer), $true)
    }
    if (($samples | Measure-Object -Maximum).Maximum -ge 90) { throw 'final control or transport shutdown blocked its caller' }
}
