[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$sources = @('SteamLifecycleProbe.cs','SteamTeardownFix4Probe.cs','SteamWorkerReplayFix4Probe.cs',
    'TcpFixtureStream.cs','B11Traffic.cs') | ForEach-Object { Join-Path "$PSScriptRoot/fixtures" $_ }
$refs = @('0Harmony.dll','Steamworks.NET.dll') | ForEach-Object { Join-Path $RefDir $_ }
$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $sources -References $refs
$type = $probe.GetType('SteamLifecycleProbe', $true)
$type::Traffic((New-Client $false),(New-TestServer),(New-TestPeer 202 2),(New-TestPeer 303 3))
