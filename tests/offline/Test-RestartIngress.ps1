[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir
)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$orders = '012', '021', '102', '120', '201', '210'
$ordinaryClaim = $sessionType.GetMethod('TryClaimClientAutoStartLocked', $static)
$ordinaryArm = $sessionType.GetMethod('ReevaluateClientLaunchArmLocked', $static)
$sessionType.GetField('_role', $static).SetValue($null, [Enum]::Parse($assembly.GetType('NetRole'), 'Client'))
$seedCache = $syncType.GetField('_remoteLevelSeedsByLevelId', $static).GetValue($null)
$graphCache = $syncType.GetField('_remoteLevelGraphs', $static).GetValue($null)
$seedSeen = $syncType.GetField('_lastReceivedLevelSeedSequenceByLevelId', $static).GetValue($null)
$graphSeen = $syncType.GetField('_lastReceivedLevelGraphSequenceByLevelId', $static).GetValue($null)
$seedApplied = $syncType.GetField('_lastAppliedLevelSeedSequenceByLevelId', $static).GetValue($null)
$graphApplied = $syncType.GetField('_lastAppliedLevelGraphSequenceByLevelId', $static).GetValue($null)

$ordinal = 0
foreach ($steam in $false, $true) {
    foreach ($order in $orders) {
        $ordinal++
        $floor = [long]($ordinal * 10)
        $seedSeq = $floor + 1
        $graphSeq = $floor + 2
        $node = New-Client $steam
        $state = $restartField.GetValue($node)
        Receive-Wire $node $steam "RESTART|baseline|1|$floor|$floor"
        Assert-Value ((Read-Property $state 'Phase').ToString() -eq 'Idle') 'baseline armed a restart'
        $json = '{"LevelId":"PrisonStart","Seq":' + $graphSeq + ',"PostGraphRandSeed":23,"Nodes":[{"Uid":"root","RType":"start"}]}'
        $lines = @("RESTART|begin|2|-43|$floor|$floor", "LSEED|PrisonStart|$seedSeq|17|2", "LGRAPH|R|2|$graphSeq|$json")
        Receive-Wire $node $steam 'RESTART|-43'
        Receive-Wire $node $steam 'RESTART|begin|-2|-43|0|0'
        Receive-Wire $node $steam ("LSEED|PrisonStart|" + ($seedSeq + 1000) + "|1|1")
        $oldGraph = $json.Replace('"Seq":' + $graphSeq + ',', '"Seq":' + ($graphSeq + 1000) + ',')
        Receive-Wire $node $steam ("LGRAPH|R|1|" + ($graphSeq + 1000) + "|$oldGraph")
        Receive-Wire $node $steam "LSEED|PrisonStart|$floor|42"
        $floorGraph = $json.Replace('"Seq":' + $graphSeq + ',', '"Seq":' + $floor + ',')
        Receive-Wire $node $steam "LGRAPH|$floorGraph"
        Assert-Value (!$seedCache.ContainsKey('PrisonStart') -and !$graphCache.ContainsKey('PrisonStart')) 'ordinary floor equality repopulated the cache'
        Assert-Value ((Read-Property $state 'Phase').ToString() -eq 'Idle') 'stale generation armed'
        for ($i = 0; $i -lt 3; $i++) {
            $line = $lines[[int]::Parse($order.Substring($i, 1))]
            Receive-Wire $node $steam $line
            Receive-Wire $node $steam $line
            $sessionType.GetField('_pendingAutoStart', $static).SetValue($null, $true)
            Assert-Value (!$ordinaryClaim.Invoke($null, $null)) 'ordinary launch claimed during restart'
            $null = $ordinaryArm.Invoke($null, $null)
            Assert-Value ($sessionType.GetField('_clientLaunchPhase', $static).GetValue($null).ToString() -eq 'RestartPending') 'ordinary auto-start rearmed'
            Assert-Value ((Try-Claim $node) -eq ($i -eq 2)) "wrong claim at fragment $i, order $order"
        }
        Assert-Value (!(Try-Claim $node)) 'duplicate claim'
        Assert-Value ((Read-Property $state 'SeedSequence') -eq $seedSeq) 'wrong pinned seed'
        Assert-Value ((Read-Property $state 'RunSeed') -eq -43) 'signed run seed was lost'
        Assert-Value ((Read-Property $state 'Graph').PostGraphRandSeed -eq 23) 'wrong parsed/pinned post RNG'
        Assert-Value ($seedSeen['PrisonStart'] -eq $seedSeq -and $graphSeen['PrisonStart'] -eq $graphSeq) 'claim did not advance both receive watermarks'
        Assert-Value (!$seedApplied.ContainsKey('PrisonStart') -and !$graphApplied.ContainsKey('PrisonStart')) 'claim recorded a native application before loading'
        $replacement = New-Client $steam
        Receive-Wire $node $steam 'RESTART|fail|2|native'
        Assert-Value ((Read-Property $state 'Phase').ToString() -eq 'Claimed') 'superseded node changed its state'
        $newState = $restartField.GetValue($replacement)
        Assert-Value ((Read-Property $newState 'Phase').ToString() -eq 'Idle') 'superseded callback armed the replacement'
        Receive-Wire $replacement $steam "RESTART|baseline|1|$floor|$floor"
        Receive-Wire $replacement $steam ("LGRAPH|R|2|" + ($graphSeq + 1) + "|$json")
        Assert-Value ((Read-Property $newState 'Phase').ToString() -eq 'Failed') 'invalid current graph did not fail closed'
        Assert-Value ((Read-Property $newState 'Failure') -eq 'invalid-graph') 'wrong graph validation failure'
        Assert-Value (!(Try-Claim $replacement)) 'claimed a header/JSON sequence mismatch'
        $transport = if ($steam) { 'Steam' } else { 'TCP' }
        Write-Host "PASS $transport restart ingress order=$order duplicate=ignored superseded=ignored"
    }
}
# A baseline admits ordinary replay without a launch. A later begin evicts the old world
# once, even when ordinary authority for another level has already overtaken it.
foreach ($steam in $false, $true) {
    $node = New-Client $steam
    $floor = if ($steam) { 400 } else { 200 }
    Receive-Wire $node $steam "LSEED|BeforeBaseline|9999|1"
    Assert-Value (!$seedCache.ContainsKey('BeforeBaseline')) 'pre-baseline ordinary authority escaped'
    Receive-Wire $node $steam "RESTART|baseline|1|$floor|$floor"
    $boundary = $floor + 5
    $next = $boundary + 1
    $ordinaryGraph = '{"LevelId":"OldLevel","Seq":' + $boundary + ',"Nodes":[{"Uid":"root"}]}'
    $newerGraph = $ordinaryGraph.Replace('OldLevel','NewLevel').Replace('"Seq":' + $boundary + ',', '"Seq":' + $next + ',')
    Receive-Wire $node $steam "LSEED|OldLevel|$boundary|17"
    Receive-Wire $node $steam "LGRAPH|$ordinaryGraph"
    Receive-Wire $node $steam "LSEED|NewLevel|$next|19"
    Receive-Wire $node $steam "LGRAPH|$newerGraph"
    Assert-Value ($seedCache.ContainsKey('OldLevel') -and $graphCache.ContainsKey('OldLevel')) 'baseline blocked ordinary replay'
    Receive-Wire $node $steam "RESTART|begin|2|72|$boundary|$boundary"
    Assert-Value (!$seedCache.ContainsKey('OldLevel') -and !$graphCache.ContainsKey('OldLevel')) 'begin retained an old payload'
    Assert-Value ($seedCache.ContainsKey('NewLevel') -and $graphCache.ContainsKey('NewLevel')) 'begin evicted newer ordinary payloads'
}
Write-Host 'PASS both transports preserve newer authority, fence old ordinary traffic and keep received/applied watermarks distinct'

$server = New-TestServer
$bridge = $nodeType.GetField('_steamBridge', $instance).GetValue($server)
$peers = $nodeType.GetField('_steamClients', $instance).GetValue($server)
$boundaryPeer = New-TestPeer 101 2
$peers.Add(2, $boundaryPeer)
$nodeType.GetField('_nextHostLevelSeedSequence', $instance).SetValue($server, [long]16)
$syncType.GetField('_nextLevelGraphSequence', $static).SetValue($null, [long]24)
$begin = $nodeType.GetMethod('BeginHostRestart', $instance)
$finish = $nodeType.GetMethod('FinishHostRestart', $instance)
$dispatch = $nodeType.GetMethod('DispatchTransportLine', $instance)
$awaitReplay = $nodeType.GetMethod('AwaitWorldReplay', $instance)
$startReplay = $nodeType.GetMethod('StartReplayLocked', $instance)
$finishReplay = $nodeType.GetMethod('FinishReplay', $instance)
$initial = @($boundaryPeer, [long]0, $null)
Assert-Value ($startReplay.Invoke($server, $initial)) 'initial world replay refused'
$finishReplay.Invoke($server, @($boundaryPeer)).GetAwaiter().GetResult() | Out-Null
$nodeType.GetField('_cachedHostRunLaunchSequence', $instance).SetValue($server, 8)
$null = $dispatch.Invoke($server, @('RESTART|ready|0|8', 2, $boundaryPeer))
Wait-PeerWrites $boundaryPeer
$firstBoundary = $bridge.Lines.Count
$unreplayed = New-TestPeer 404 4
$peers.Add(4, $unreplayed)
$generation = $begin.Invoke($server, @(-43))
Wait-PeerWrites $boundaryPeer
Assert-Value ($generation -eq 1) 'host generation'
Assert-Value (!$peers.ContainsKey(4) -and $bridge.Closed.Count -eq 1 -and $bridge.Closed[0] -eq 404) 'peer between handshake and first baseline became a restart participant'
Assert-Value ($bridge.Lines[$firstBoundary] -ceq '101 RESTART|begin|1|-43|16|24') 'wrong signed run seed or floors'
$newPeer = New-TestPeer 202 3
$peers.Add(3, $newPeer)
$wait = $awaitReplay.Invoke($server, @($newPeer, [Threading.CancellationToken]::None))
Assert-Value (!$wait.IsCompleted) 'new peer replay released before generation'
$pending = @($newPeer, [long]0, $null)
Assert-Value (!$startReplay.Invoke($server, $pending)) 'new peer snapshot started during production'
$server.SendLevelSeed('PrisonStart', 37.0)
$json = '{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root","RType":"start"}]}'
$sendGraph = $nodeType.GetMethods($instance) | Where-Object { $_.Name -eq 'SendLevelGraph' -and $_.GetParameters().Length -eq 4 }
$null = $sendGraph.Invoke($server, @('PrisonStart', $json, [long]25, [double]53))
$expectedSeed = '101 LSEED|PrisonStart|17|37|1'
$expectedGraph = "101 LGRAPH|R|1|25|$json"
Wait-PeerWrites $boundaryPeer
Assert-Value ($bridge.Lines.Count -eq ($firstBoundary + 3) -and $bridge.Lines[-2] -ceq $expectedSeed -and $bridge.Lines[-1] -ceq $expectedGraph) 'boundary publish was not exactly targeted'
$null = $dispatch.Invoke($server, @('LGRAPHREQ|PrisonStart|1', 2, $boundaryPeer))
Wait-PeerWrites $boundaryPeer
Assert-Value ($bridge.Lines.Count -eq ($firstBoundary + 5) -and $bridge.Lines[-2] -ceq $bridge.Lines[$firstBoundary] -and $bridge.Lines[-1] -ceq $expectedGraph) 'retry changed the cached graph'
$null = $dispatch.Invoke($server, @('LSEEDREQ|PrisonStart', 2, $boundaryPeer))
Wait-PeerWrites $boundaryPeer
Assert-Value ($bridge.Lines.Count -eq ($firstBoundary + 6) -and $bridge.Lines[-1] -ceq $expectedSeed) 'ordinary request leaked ordinary restart seed'
$null = $dispatch.Invoke($server, @('LSEEDREQ|PrisonStart|1', 3, $newPeer))
Wait-PeerWrites $newPeer
Assert-Value ($bridge.Lines.Count -eq ($firstBoundary + 6)) 'fresh peer received a tagged retry'
Assert-Value (!$finish.Invoke($server, @($generation, $null, $null))) 'released replay without a ready receipt'
Assert-Value (!$wait.IsCompleted) 'retry released waiting peer before commit'
$readyType = $finish.GetParameters()[2].ParameterType
$ready = [Activator]::CreateInstance($readyType, @([Guid]::NewGuid(), [long]7, [int]8, 'PrisonStart'))
Assert-Value ($finish.Invoke($server, @($generation, $null, $ready))) 'host commit refused complete pair'
Assert-Value ($wait.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()) 'new peer replay did not release'
$snapshot = @($newPeer, [long]0, $null)
Assert-Value ($startReplay.Invoke($server, $snapshot)) 'new peer replay refused after commit'
Assert-Value ($snapshot[1] -eq 1 -and $snapshot[2].TrimEnd() -ceq 'RESTART|baseline|1|16|24') 'replay baseline wrong'
Assert-Value (![string]::IsNullOrEmpty($nodeType.GetField('_cachedHostRunReadyPayload', $instance).GetValue($server))) 'ready absent from replay'
Assert-Value ($nodeType.GetField('_cachedHostRunLaunchSequence', $instance).GetValue($server) -eq 8) 'wrong replay-ready sequence'
$seeds = $nodeType.GetField('_cachedHostLevelSeedsByLevelId', $instance).GetValue($server)
$graphs = $nodeType.GetField('_cachedHostLevelGraphsByLevelId', $instance).GetValue($server)
Assert-Value ($seeds['PrisonStart'] -ceq 'PrisonStart|17|37' -and $graphs['PrisonStart'] -ceq $json) 'ordinary replay payload differs from authority'
$broadcast = $nodeType.GetMethod('BroadcastLineSafe', $instance)
$sendReplay = $nodeType.GetMethod('SendReplayLine', $instance)
$sendReplay.Invoke($server, @($newPeer, $generation, $snapshot[2])).GetAwaiter().GetResult() | Out-Null
$broadcast.Invoke($server, @("GEN|first`n")).GetAwaiter().GetResult() | Out-Null
$broadcast.Invoke($server, @("GEN|second`n")).GetAwaiter().GetResult() | Out-Null
Assert-Value (!$bridge.Lines.Contains('202 GEN|first') -and $bridge.Lines.Contains('101 GEN|second')) 'ordinary world traffic crossed the joining peer snapshot'
$sendReplay.Invoke($server, @($newPeer, $generation, "RUNREADY|snapshot`n")).GetAwaiter().GetResult() | Out-Null
$finishReplay.Invoke($server, @($newPeer)).GetAwaiter().GetResult() | Out-Null
$joiningPeerLines = @($bridge.Lines | Where-Object { $_ -like '202 *' })
Assert-Value (($joiningPeerLines -join ',') -ceq '202 RESTART|baseline|1|16|24,202 RUNREADY|snapshot,202 GEN|first,202 GEN|second') 'replay lost or reordered live updates'
# A second boundary uses connection instances; a recycled slot cannot request for the old peer.
$null = $dispatch.Invoke($server, @('RESTART|ready|1|8', 2, $boundaryPeer))
$null = $dispatch.Invoke($server, @('RESTART|ready|1|8', 3, $newPeer))
$generation = $begin.Invoke($server, @(44))
Wait-PeerWrites $boundaryPeer
Wait-PeerWrites $newPeer
$replacementPeer = New-TestPeer 303 2
$peers[2] = $replacementPeer
$count = $bridge.Lines.Count
$null = $dispatch.Invoke($server, @('LSEEDREQ|PrisonStart|2', 2, $boundaryPeer))
$null = $dispatch.Invoke($server, @('LSEEDREQ|PrisonStart|2', 2, $replacementPeer))
Wait-PeerWrites $replacementPeer
Assert-Value ($bridge.Lines.Count -eq $count) 'recycled slot received a tagged retry'
$remove = $nodeType.GetMethod('RemoveRestartPeer', $instance)
$null = $remove.Invoke($server, @($replacementPeer))
$null = $remove.Invoke($server, @($boundaryPeer))
Assert-Value ($finish.Invoke($server, @($generation, 'disconnected', $null))) 'lost boundary could not fail'
Wait-PeerWrites $newPeer
Assert-Value ($bridge.Lines[$bridge.Lines.Count - 1] -ceq '202 RESTART|fail|2|disconnected') 'failure delivered to wrong connection'
Write-Host 'PASS authoritative host publication, immutable retries, commit-bound replay, recycled slots and disconnect'

$current.SetValue($null, $null)
Write-Host "RESTART INGRESS: PASS ($ordinal adapter/order vectors and host replay)"

