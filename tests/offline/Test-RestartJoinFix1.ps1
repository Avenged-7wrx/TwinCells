[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$failures = [Collections.Generic.List[string]]::new()
function Test-Case([string]$name, [scriptblock]$check) {
    try {
        & $check
        Write-Host "PASS $name"
    } catch {
        $failures.Add("$name - $($_.Exception.Message)")
        Write-Host "FAIL $name - $($_.Exception.Message)"
    }
}
$helpers = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/RestartJoinWait.cs')
$waitType = $helpers.GetType('RestartJoinWait', $true)
$waitMethod = $syncType.GetMethod('TryWaitGetRemoteLevelGraph', $static)
$newGame = $syncType.GetMethod('user_hook_new_game', $static)
$handle = $nodeType.GetMethod('HandleLine', $instance)
$dispatch = $nodeType.GetMethod('DispatchTransportLine', $instance)
$sendInitial = $nodeType.GetMethod('SendInitialStateToSteamClient', $instance)
$clients = $nodeType.GetField('_steamClients', $instance)
$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$world = $nodeType.GetField('_worldReplayed', $instance)
$gen = [long]0
foreach ($steam in $false,$true) {
    $adapter = if ($steam) { 'Steam' } else { 'TCP' }
    Test-Case "2 $adapter ID requires baseline" {
        $client = New-Client $steam
        $null = $handle.Invoke($client, @('ID|2', 1, $null))
        Assert-Value ($client.id -eq 0) "admitted ID $($client.id) before baseline"
    }
    Test-Case "2 $adapter stale tagged begin before and after the new baseline" {
        $client = New-Client $steam
        Receive-Wire $client $steam 'RESTART|begin|1|41|100|100'
        Receive-Wire $client $steam 'RESTART|baseline|2|120|120'
        Receive-Wire $client $steam 'RESTART|begin|1|41|100|100'
        $state = $restartField.GetValue($client)
        Assert-Value ((Read-Property $state 'Phase').ToString() -eq 'Idle' -and (Read-Property $state 'Generation') -eq 2) "phase=$(Read-Property $state Phase) generation=$(Read-Property $state Generation)"
        $null = $handle.Invoke($client, @('ID|2', 1, $null))
        Assert-Value ($client.id -eq 2) 'ID missing after baseline'
    }
    Test-Case "5 $adapter native ordinary newGame callback after begin" {
        $client = New-Client $steam
        Receive-Wire $client $steam 'RESTART|baseline|0|0|0'
        Receive-Wire $client $steam 'RESTART|begin|1|41|120|120'
        # A null orig makes an unintended native invocation fail this test.
        $null = $newGame.Invoke($null,@($null,$null,0,$null,$false,$false,$null))
        $state = $restartField.GetValue($client)
        Assert-Value ((Read-Property $state 'Phase').ToString() -eq 'Collecting') "ordinary newGame changed restart: $(Read-Property $state Phase) $(Read-Property $state Failure)"
    }
    Test-Case "5 $adapter begin during native admission supersedes ordinary failure and queued exit" {
        $client = New-Client $steam
        Receive-Wire $client $steam 'RESTART|baseline|0|0|0'
        Receive-Wire $client $steam 'RESTART|begin|1|42|120|120'
        $null = $sessionType.GetMethod('RejectNativeClientRestart',$static).Invoke($null,@($client))
        $state = $restartField.GetValue($client)
        Assert-Value ((Read-Property $state 'Phase').ToString() -eq 'Collecting') "late native admission failed restart: $(Read-Property $state Failure)"
        $retire = $nodeType.GetMethod('TryRetireOrdinaryWorld',$instance)
        Assert-Value (!$retire.Invoke($client,@([long]0))) 'queued ordinary exit closed the newer restart'
        $client = New-Client $steam
        Receive-Wire $client $steam 'RESTART|baseline|0|0|0'
        Assert-Value ($retire.Invoke($client,@([long]0))) 'ordinary abort could not claim the idle generation'
        Receive-Wire $client $steam 'RESTART|begin|1|42|120|120'
        Assert-Value ((Read-Property ($restartField.GetValue($client)) 'Phase').ToString() -eq 'Idle') 'tagged ingress armed during native teardown'
    }
    Test-Case "5 $adapter in-progress ordinary graph wait wakes on restart" {
        $client = New-Client $steam
        Receive-Wire $client $steam 'RESTART|baseline|0|0|0'
        $w = [Activator]::CreateInstance($waitType, @($waitMethod))
        $limit = [Environment]::TickCount64 + 1000
        while (!$w.Waiting -and [Environment]::TickCount64 -lt $limit) { Start-Sleep -Milliseconds 2 }
        Assert-Value $w.Waiting 'ordinary wait did not enter Monitor.Wait'
        $start = [Environment]::TickCount64
        Receive-Wire $client $steam 'RESTART|begin|1|42|120|120'
        Receive-Wire $client $steam 'LSEED|PrisonStart|121|17|1'
        Receive-Wire $client $steam 'LGRAPH|R|1|122|{"LevelId":"PrisonStart","Seq":122,"PostGraphRandSeed":23,"Nodes":[{"Uid":"r"}]}'
        $result = $w.Finished.Task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()
        $elapsed = [Environment]::TickCount64 - $start
        Assert-Value (!$result -and $elapsed -lt 1100) "ordinary wait took ${elapsed}ms with a complete tagged pair; ordinary deadline=2200ms"
        $state = $restartField.GetValue($client)
        Assert-Value ((Read-Property $state 'GraphSequence') -eq 122 -and (Read-Property $state 'SeedSequence') -eq 121) 'cancelling wait consumed the tagged pair'
        Write-Host "  ordinary wait released in ${elapsed}ms"
    }
}
Test-Case '2 Steam retries a baseline lost after transport acceptance, requires matching ACK, then publishes ID and seed' {
    $hostNode = New-TestServer
    $peer = New-TestPeer 202 2
    $clients.GetValue($hostNode).Add(2, $peer)
    $bridge = $bridgeField.GetValue($hostNode)
    $bridge.DropFirstBaseline = $true
    $seeds = $nodeType.GetField('_cachedHostLevelSeedsByLevelId', $instance).GetValue($hostNode)
    $seeds.Add('PrisonStart','PrisonStart|999|17')
    $task = $sendInitial.Invoke($hostNode, @($peer,$true))
    $limit = [Environment]::TickCount64 + 3500
    while (@($bridge.Lines -match 'RESTART\|baseline').Count -lt 2 -and !$task.IsCompleted -and [Environment]::TickCount64 -lt $limit) { Start-Sleep -Milliseconds 10 }
    Assert-Value ($bridge.DroppedBaselines -eq 1 -and @($bridge.Lines -match 'RESTART\|baseline').Count -ge 2) "dropped $($bridge.DroppedBaselines), wire $($bridge.Lines -join ',')"
    Assert-Value (!($bridge.Lines -match 'ID\||LSEED\|') -and !$world.GetValue($hostNode).Contains($peer)) 'host released unacknowledged replay'
    $null = $dispatch.Invoke($hostNode, @('RESTART|ack|1', 2, $peer))
    Assert-Value (!$task.IsCompleted) 'a wrong-generation ACK released the peer'

    $client = New-Client $true
    $reply = [Reflection.DispatchProxy]::Create($bridgeField.FieldType,$recordingBridgeType)
    $bridgeField.SetValue($client,$reply)
    $nodeType.GetField('_steamHostId',$instance).SetValue($client,[Steamworks.CSteamID]::new([uint64]101))
    $baseline = ($bridge.Lines -match 'RESTART\|baseline')[-1].Substring(4)
    Receive-Wire $client $true $baseline
    Receive-Wire $client $true $baseline
    Assert-Value ($reply.Lines.Count -eq 2 -and $reply.Lines[0] -ceq '101 RESTART|ack|0' -and $reply.Lines[1] -ceq $reply.Lines[0]) 'missing idempotent baseline receipts'
    $current.SetValue($null,$hostNode)
    $null = $dispatch.Invoke($hostNode, @($reply.Lines[1].Substring(4), 2, $peer))
    $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
    Assert-Value ($world.GetValue($hostNode).Contains($peer)) 'acknowledged peer did not finish'
    Assert-Value ($bridge.Lines.IndexOf('202 ID|2') -gt 0 -and $bridge.Lines.IndexOf('202 LSEED|PrisonStart|999|17') -gt $bridge.Lines.IndexOf('202 ID|2')) 'state not delivered after ID'
}
Test-Case '2 repeated Steam HELLO after lost ID repeats the full acknowledged snapshot once' {
    $hostNode = New-TestServer
    $peer = New-TestPeer 702 2
    $clients.GetValue($hostNode).Add(2,$peer)
    $bridge = $bridgeField.GetValue($hostNode)
    $bridge.DropFirstId = $true
    $seeds = $nodeType.GetField('_cachedHostLevelSeedsByLevelId',$instance).GetValue($hostNode)
    $seeds.Add('PrisonStart','PrisonStart|999|17')
    for ($round = 0; $round -lt 2; $round++) {
        $task = $sendInitial.Invoke($hostNode,@($peer,$true))
        $deadline = [Environment]::TickCount64 + 2500
        while (@($bridge.Lines -match 'RESTART\|baseline').Count -lt ($round + 1) -and !$task.IsCompleted -and [Environment]::TickCount64 -lt $deadline) { Start-Sleep -Milliseconds 5 }
        Assert-Value (@($bridge.Lines -match 'RESTART\|baseline').Count -eq ($round + 1)) "HELLO round $round skipped the baseline"
        if ($round -eq 1) {
            $duplicate = $sendInitial.Invoke($hostNode,@($peer,$true))
            $duplicate.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult() | Out-Null
            Assert-Value (@($bridge.Lines -match 'RESTART\|baseline').Count -eq 2) 'overlapping HELLO created two snapshots'
        }
        $null = $dispatch.Invoke($hostNode,@('RESTART|ack|0',2,$peer))
        $task.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult() | Out-Null
    }
    $lines = $bridge.Lines
    Assert-Value ($bridge.DroppedIds -eq 1 -and @($lines -match ' ID\|2').Count -eq 2 -and
        @($lines -match ' LSEED\|PrisonStart\|999\|17').Count -eq 2 -and
        [Array]::LastIndexOf($lines, '702 ID|2') -lt [Array]::LastIndexOf($lines, '702 LSEED|PrisonStart|999|17')) 'HELLO retry failed to restore ID and its world snapshot'
}
Test-Case '2 Steam with no ACK closes within handshake budget' {
    $hostNode = New-TestServer
    $peer = New-TestPeer 302 2
    $clients.GetValue($hostNode).Add(2,$peer)
    $bridge = $bridgeField.GetValue($hostNode)
    $start = [Environment]::TickCount64
    $sendInitial.Invoke($hostNode,@($peer,$true)).WaitAsync([TimeSpan]::FromSeconds(12)).GetAwaiter().GetResult() | Out-Null
    $elapsed = [Environment]::TickCount64 - $start
    Assert-Value ($bridge.Closed.Contains([uint64]302) -and !$world.GetValue($hostNode).Contains($peer) -and !($bridge.Lines -match ' ID\|')) "missing baseline ACK: elapsed=${elapsed}ms closed=$($bridge.Closed.Count) replayed=$($world.GetValue($hostNode).Contains($peer))"
    Write-Host "  no ACK retired peer in ${elapsed}ms"
}
Test-Case '5 a replayed client needs matching world readiness to participate' {
    $hostNode = New-TestServer
    $newPeers = @(New-TestPeer 401 2; New-TestPeer 402 3; New-TestPeer 403 4)
    $nodeType.GetField('_cachedHostRunLaunchSequence',$instance).SetValue($hostNode,8)
    foreach ($peer in $newPeers) {
        $clients.GetValue($hostNode).Add($peer.AssignedId,$peer)
        $null = $world.GetValue($hostNode).Add($peer)
    }
    $null = $dispatch.Invoke($hostNode, @('RESTART|ready|0|7', 3,$newPeers[1]))
    $null = $dispatch.Invoke($hostNode, @('RESTART|ready|0|8', 4,$newPeers[2]))
    $null = $nodeType.GetMethod('BeginHostRestart',$instance).Invoke($hostNode,@(43))
    $bridge = $bridgeField.GetValue($hostNode)
    $deadline = [Environment]::TickCount64 + 2000
    while (!($bridge.Lines -match ' RESTART\|begin\|') -and [Environment]::TickCount64 -lt $deadline) { Start-Sleep -Milliseconds 5 }
    $begins = @($bridge.Lines -match ' RESTART\|begin\|')
    Assert-Value ($begins.Count -eq 1 -and $begins[0].StartsWith('403 RESTART|begin|')) "boundary recipients $($bridge.Lines -join ',')"
}
$current.SetValue($null,$null)
if ($failures.Count) { throw ("$($failures.Count) join regressions failed") }
Write-Host 'JOIN FIX1 PASS'
