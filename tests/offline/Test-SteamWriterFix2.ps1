[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/SteamWriterProbe.cs') -References (Join-Path $RefDir '0Harmony.dll')
$server = New-TestServer
$peer = New-TestPeer 101 2
$probe.GetType('SteamWriterProbe', $true)::Run($server, $peer)
