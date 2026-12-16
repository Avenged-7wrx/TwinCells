[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir "$name.dll"))
}
$dll = [Reflection.Assembly]::LoadFrom((Join-Path $Build 'mod/TwinCells/TwinCells.dll'))
$fixture = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/RestartGraphSessionRace.cs')
$race = $fixture.GetType('RestartGraphSessionRace', $true)
$nodeType = $dll.GetType('NetNode', $true)
$syncType = $dll.GetType('DeadCellsMultiplayerMod.GameDataSync', $true)
$sessionType = $dll.GetType('DeadCellsMultiplayerMod.LobbySession', $true)
$static = [Reflection.BindingFlags]'Static,Public,NonPublic'
$instance = [Reflection.BindingFlags]'Instance,Public,NonPublic'
$current = $sessionType.GetProperty('NetRef', $static)
$reset = $syncType.GetMethod('ResetTransientNetworkState', $static)
$graphLock = $syncType.GetField('_levelGraphLock', $static).GetValue($null)
$cache = $syncType.GetField('_remoteLevelGraphs', $static).GetValue($null)
$seen = $syncType.GetField('_lastReceivedLevelGraphSequenceByLevelId', $static).GetValue($null)
function New-Reader([bool]$steam) {
    $node = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($nodeType)
    $nodeType.GetField('_log', $instance).SetValue($node, [Serilog.Log]::Logger)
    $nodeType.GetField('_sync', $instance).SetValue($node, [object]::new())
    $nodeType.GetField('_role', $instance).SetValue($node, [Enum]::Parse($dll.GetType('NetRole'), 'Client'))
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($node, $steam)
    $null = $nodeType.GetField('_clientBaselineReceived', $instance)?.SetValue($node, 1)
    return $node
}
# 18e600f's TCP reader requires a real NetworkStream. Its common fast path exercises
# the inherited defect in memory. Later builds accept a Stream and can test both readers.
$reader = $nodeType.GetMethod('ReadIncomingLinesLoop', $instance)
$adapters = if ($reader.GetParameters()[0].ParameterType -eq [Net.Sockets.NetworkStream]) { 'parent-common' } else { 'tcp', 'steam' }
$failed = 0
foreach ($adapter in $adapters) {
    $old = New-Reader ($adapter -eq 'steam')
    $replacement = New-Reader ($adapter -eq 'steam')
    $reset.Invoke($null, $null)
    $current.SetValue($null, $old)
    # Warm the parser and JIT before using the blocked reader as the synchronization point.
    $race::Receive($old, $adapter, 1)
    if ($seen['PrisonStart'] -ne 1) { throw "$adapter warmup did not publish ordinary graph" }
    $race::CrossReset($old, $graphLock, [Action]{
        $current.SetValue($null, $null)
        $reset.Invoke($null, $null)
        $current.SetValue($null, $replacement)
    }, $adapter)
    $stale = $cache.ContainsKey('PrisonStart') -or $seen.ContainsKey('PrisonStart')
    $race::Receive($replacement, $adapter, 12)
    $seq = $seen['PrisonStart']
    if ($stale -or $seq -ne 12 -or $cache['PrisonStart'].Seq -ne 12) {
        Write-Host "FAIL $adapter old graph published=$stale replacement cache sequence=$seq (expected 12)"
        $failed++
    } else { Write-Host "PASS $adapter discarded old seq 50 after reset and cached replacement seq 12" }
}
if ($failed) { exit 1 }
