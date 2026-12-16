[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)

. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

$coord = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator', $true)
$roleType = $assembly.GetType('NetRole', $true)
$actionType = $assembly.GetType('DeadCellsMultiplayerMod.PendingLaunchAction', $true)
$begin = $nodeType.GetMethod('BeginHostRestart', $instance)
$finish = $nodeType.GetMethod('FinishHostRestart', $instance)
$dispatch = $nodeType.GetMethod('DispatchTransportLine', $instance)
$graphSend = $nodeType.GetMethods($instance) | Where-Object { $_.Name -eq 'SendLevelGraph' -and $_.GetParameters().Length -eq 4 }
$graph = '{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root","RType":"start"}]}'
$failures = 0
function Test-Vector([string]$name, [scriptblock]$test) {
    try { & $test; Write-Host "PASS $name" }
    catch { $script:failures++; Write-Host "FAIL $name -- $($_.Exception.Message) at line $($_.InvocationInfo.ScriptLineNumber)" }
}
function Reset-RunRole([string]$role) {
    $coord.GetMethod('OnRoleChanged', $static).Invoke($null, @([Enum]::Parse($roleType,'None'), [Enum]::Parse($roleType,$role)))
}
function Send-TestPair($server) {
    $server.SendLevelSeed('PrisonStart',37.0)
    $graphSend.Invoke($server, @('PrisonStart',$graph,[long]25,[double]53))
}
function New-TestReady {
    return [Activator]::CreateInstance($finish.GetParameters()[2].ParameterType, @([Guid]::NewGuid(), [long]7, [int]8, 'PrisonStart'))
}
function Prime-HostPeer($server, $peer) {
    $start = $nodeType.GetMethod('StartReplayLocked', $instance)
    Assert-Value ($start.Invoke($server, @($peer,[long]0,$null))) 'initial snapshot refused'
    $nodeType.GetMethod('FinishReplay',$instance).Invoke($server,@($peer)).GetAwaiter().GetResult() | Out-Null
    $nodeType.GetField('_cachedHostRunLaunchSequence',$instance).SetValue($server,8)
    $receipt = $nodeType.GetMethod('ReceiveJoinReceipt',$instance)
    if ($receipt) { Assert-Value ($receipt.Invoke($server,@($peer,'RESTART|ready|0|8'))) 'ready receipt refused' }
}
function Assert-Replay($server, $replacement, $task, [string]$seedLine) {
    $bridge = $nodeType.GetField('_steamBridge',$instance).GetValue($server)
    $ack = $nodeType.GetMethod('ReceiveJoinReceipt',$instance)
    if ($ack) {
        $due = [Environment]::TickCount64 + 3000
        while (!$bridge.Lines.Contains('202 RESTART|baseline|1|0|0') -and [Environment]::TickCount64 -lt $due) { Start-Sleep -Milliseconds 5 }
        Assert-Value ($bridge.Lines.Contains('202 RESTART|baseline|1|0|0')) 'baseline missing after commit'
        $null = $ack.Invoke($server,@($replacement,'RESTART|ack|1'))
    }
    $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
    Assert-Value ($bridge.Lines.Contains("202 $seedLine") -and $bridge.Lines.Contains("202 LGRAPH|$graph")) 'replacement did not receive ordinary committed pair'
    Assert-Value (@($bridge.Lines | Where-Object { $_ -like '202 RUNREADY|*' }).Count -eq 1) 'replacement ready receipt missing'
}
function Start-Replay($server,$replacement) {
    return $nodeType.GetMethod('SendInitialStateToSteamClient',$instance).Invoke($server,@($replacement,$true))
}

Test-Vector '1 Continue identity, restart receipt, signed-seed rejoin in PrisonStart' {
    $server = New-TestServer
    Reset-RunRole 'Host'
    $coord.GetMethod('SetPendingLaunchIntent',$static).Invoke($null,@([Enum]::Parse($actionType,'LoadSave'),$false,$false))
    # The scalar inputs come from the loaded Game.data and the ready hero on the Continue path.
    # A pre-fix assembly only records the intent; exercise its normal readiness path as well.
    $capture = $sessionType.GetMethod('CommitHostContinuedRun',$static)
    if ($capture) {
        Accept-TestContinue $server
        $committed = $capture.Invoke($null,@($server,-72,'Promenade',3,2))
        Assert-Value ($committed -ne $false) 'fixture could not commit loaded Continue'
    }
    $mark = $coord.GetMethod('MarkLocalPlaying',$static)
    $ready = $mark.Invoke($null,@('Promenade'))
    Assert-Value ($null -ne $ready) 'loaded host produced no RUNREADY'
    $desc = $coord.GetMethod('GetCurrentHostDescriptor',$static).Invoke($null,$null)
    Assert-Value ($desc.RunSeed -eq -72 -and $desc.InitialLevelId -eq 'Promenade' -and $desc.SaveSlot -eq 2) 'loaded world identity differs'
    $generation = $begin.Invoke($server,@($desc.RunSeed))
    Send-TestPair $server
    $coord.GetMethod('RearmLocalReadyAfterRestart',$static).Invoke($null,$null)
    $live = $mark.Invoke($null,@('PrisonStart'))
    $nodeType.GetMethod('PublishRestartJoinIntent',$instance).Invoke($server,$null)
    Assert-Value ($live.RunId -eq $ready.RunId -and $live.SessionId -eq $ready.SessionId -and $live.Sequence -eq $desc.Sequence) 'identity changed on restart'
    Assert-Value ($finish.Invoke($server,@($generation,$null,$live))) 'Continue restart commit refused'
    $replacement = New-TestPeer 202 2
    $nodeType.GetField('_steamClients',$instance).GetValue($server).Add(2,$replacement)
    $replay = Start-Replay $server $replacement
    Assert-Replay $server $replacement $replay 'LSEED|PrisonStart|1|37'
    $received = $nodeType.GetField('_steamBridge',$instance).GetValue($server).Lines
    $client = New-Client $true
    Reset-RunRole 'Client'
    $sessionType.GetField('_role',$static).SetValue($null,[Enum]::Parse($roleType,'Client'))
    Receive-Wire $client $true 'RESTART|baseline|1|0|0'
    $generate = @($received | Where-Object { $_.StartsWith('202 GEN|') })
    Assert-Value ($generate.Count -eq 1) 'replacement GEN missing'
    $payload = $generate[0].Substring(8) | ConvertFrom-Json
    Assert-Value ($payload.launchAction -eq 'NewGame' -and $payload.levelDesc.LevelId -eq 'PrisonStart') 'replacement GEN still loads its old save'
    $sessionType.GetMethod('ReceiveGeneratePayload',$static).Invoke($null,@($generate[0].Substring(8)))
    foreach ($tag in 'RUNCOMMIT','RUNEXEC') {
        $line = @($received | Where-Object { $_.StartsWith("202 $tag|") })
        Assert-Value ($line.Count -eq 1) "missing replay $tag"
        $name = if ($tag -eq 'RUNCOMMIT') { 'ReceiveRunLaunchCommitPayload' } else { 'ReceiveRunLaunchExecutePayload' }
        $sessionType.GetMethod($name,$static).Invoke($null,@($line[0].Substring(5 + $tag.Length)))
    }
    foreach ($line in $received | Where-Object { $_ -match '^202 L(SEED|GRAPH)\|' }) {
        Receive-Wire $client $true $line.Substring(4)
    }
    $syncType.GetField('_remoteBossRune',$static).SetValue($null,3)
    $sessionType.GetMethod('ReevaluateClientLaunchArmLocked',$static).Invoke($null,$null)
    Assert-Value ($sessionType.GetMethod('TryClaimClientAutoStartLocked',$static).Invoke($null,$null)) 'replacement cannot claim ordinary launch'
    $picked = @(0,0,'')
    Assert-Value ($sessionType.GetMethod('TryConsumeNextRemoteRunSeed',$static).Invoke($null,$picked) -and $picked[0] -eq -72) 'rejoin lost signed native run seed'
}

Test-Vector '3 departed participant, same-slot replacement waiting during collection' {
    $server = New-TestServer
    $peers = $nodeType.GetField('_steamClients',$instance).GetValue($server)
    $peer = New-TestPeer 101 2
    $peers.Add(2,$peer)
    Prime-HostPeer $server $peer
    $generation = $begin.Invoke($server,@(44))
    Wait-PeerWrites $peer
    $nodeType.GetMethod('CleanupHostSteamClient',$instance).Invoke($server,@($peer))
    Assert-Value (!$peers.ContainsKey(2)) 'departed peer still in slot'
    $replacement = New-TestPeer 202 2
    $peers.Add(2,$replacement)
    $replay = Start-Replay $server $replacement
    Assert-Value (!$replay.IsCompleted) 'replacement replay skipped collection'
    Send-TestPair $server
    Assert-Value ($finish.Invoke($server,@($generation,$null,(New-TestReady)))) 'healthy host rejected complete generation after departure'
    Assert-Replay $server $replacement $replay 'LSEED|PrisonStart|1|37'
}
Test-Vector '3 TCP same-slot replacement admitted by committed generation after cleanup' {
    $server = New-TestServer
    $nodeType.GetField('_useSteamTransport',$instance).SetValue($server,$false)
    $peers = $nodeType.GetField('_clients',$instance).GetValue($server)
    $tcp = $nodeType.GetNestedType('ClientConnection',[Reflection.BindingFlags]'NonPublic')
    function New-TcpRecipient {
        $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($tcp)
        Initialize-TestTcpReceive $peer
        $tcp.GetField('<AssignedId>k__BackingField',$instance).SetValue($peer,2)
        $writes = $tcp.GetField('WorldWrites',$instance)
        if ($writes) { $writes.SetValue($peer,[Activator]::CreateInstance($writes.FieldType,$true)) }
        $null = $peer.TryCompleteHandshake()
        return $peer
    }
    $peer = New-TcpRecipient
    $peers.Add(2,$peer)
    Prime-HostPeer $server $peer
    $generation = $begin.Invoke($server,@(44))
    Wait-PeerWrites $peer
    $nodeType.GetMethod('CleanupHostClient',$instance).Invoke($server,@($peer))
    $replacement = New-TcpRecipient
    $peers.Add(2,$replacement)
    $wait = $nodeType.GetMethod('AwaitWorldReplay',$instance).Invoke($server,@($replacement,[Threading.CancellationToken]::None))
    Assert-Value (!$wait.IsCompleted) 'replacement TCP replay skipped collection'
    Send-TestPair $server
    Assert-Value ($finish.Invoke($server,@($generation,$null,(New-TestReady)))) 'healthy TCP host rejected complete generation after departure'
    Assert-Value ($wait.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()) 'TCP replacement released on failed generation'
    $snapshot = @($replacement,[long]0,$null)
    Assert-Value ($nodeType.GetMethod('StartReplayLocked',$instance).Invoke($server,$snapshot) -and $snapshot[1] -eq 1) 'TCP replacement cannot snapshot the commit'
}
Test-Vector '4 immutable host pair after later ordinary PrisonStart publications' {
    $server = New-TestServer
    $generation = $begin.Invoke($server,@(44))
    Send-TestPair $server
    $server.SendLevelSeed('PrisonStart',99.0)
    $changed = $graph.Replace('25','26').Replace('53','94')
    $graphSend.Invoke($server, @('PrisonStart',$changed,[long]26,[double]94))
    $seeds = $nodeType.GetField('_cachedHostLevelSeedsByLevelId',$instance).GetValue($server)
    $graphs = $nodeType.GetField('_cachedHostLevelGraphsByLevelId',$instance).GetValue($server)
    Assert-Value ($finish.Invoke($server,@($generation,$null,(New-TestReady)))) 'host commit refused'
    Assert-Value ($seeds['PrisonStart'] -eq 'PrisonStart|1|37' -and $graphs['PrisonStart'] -eq $graph) "mixed replay cache seed=$($seeds['PrisonStart']) graph=$($graphs['PrisonStart'])"
}
Test-Vector '4 postcommit join between ordinary seed and graph gets two complete pairs' {
    $server = New-TestServer
    $generation = $begin.Invoke($server,@(44))
    Send-TestPair $server
    Assert-Value ($finish.Invoke($server,@($generation,$null,(New-TestReady)))) 'initial pair did not commit'
    $seeds = $nodeType.GetField('_cachedHostLevelSeedsByLevelId',$instance).GetValue($server)
    $graphs = $nodeType.GetField('_cachedHostLevelGraphsByLevelId',$instance).GetValue($server)
    $orphan = $graph.Replace('25','26').Replace('53','81')
    $graphSend.Invoke($server, @('PrisonStart',$orphan,[long]26,[double]81))
    Assert-Value ($graphs['PrisonStart'] -eq $graph) 'stray ordinary graph split replay'
    $server.SendLevelSeed('PrisonStart',99.0)
    Assert-Value ($seeds['PrisonStart'] -eq 'PrisonStart|1|37') 'lone ordinary seed split replay'
    $replacement = New-TestPeer 202 2
    $nodeType.GetField('_steamClients',$instance).GetValue($server).Add(2,$replacement)
    $replay = Start-Replay $server $replacement
    Assert-Replay $server $replacement $replay 'LSEED|PrisonStart|1|37'
    $next = $graph.Replace('25','27').Replace('53','94')
    $graphSend.Invoke($server, @('PrisonStart',$next,[long]27,[double]94))
    Wait-PeerWrites $replacement
    Assert-Value ($seeds['PrisonStart'] -eq 'PrisonStart|2|99' -and $graphs['PrisonStart'] -eq $next) 'next complete generation did not replace the replay pair'
    $lines = $nodeType.GetField('_steamBridge',$instance).GetValue($server).Lines
    $updates = @($lines | Where-Object { $_ -like '202 LSEED|*' -or $_ -like '202 LGRAPH|*' })
    $expected = @('202 LSEED|PrisonStart|1|37',"202 LGRAPH|$graph",'202 LSEED|PrisonStart|2|99',"202 LGRAPH|$next")
    Assert-Value (($updates -join ' ') -ceq ($expected -join ' ')) 'between-hooks joiner missed a component from one generation'
}
foreach ($steam in $false,$true) {
    Test-Vector "4 ordinary ingress overtaking tagged pair (Steam=$steam)" {
        $client = New-Client $steam
        $floor = if ($steam) { 300 } else { 200 }
        $seq = $floor + 1
        $newer = $seq + 1
        Receive-Wire $client $steam "RESTART|baseline|1|$floor|$floor"
        Receive-Wire $client $steam "RESTART|begin|2|44|$floor|$floor"
        Receive-Wire $client $steam "LSEED|PrisonStart|$newer|99"
        Receive-Wire $client $steam ('LGRAPH|' + $graph.Replace('25',$newer))
        Receive-Wire $client $steam "LSEED|PrisonStart|$seq|37|2"
        Receive-Wire $client $steam ("LGRAPH|R|2|$seq|" + $graph.Replace('25',$seq))
        Assert-Value (Try-Claim $client) "ordinary authority rejected complete tagged pair, failure=$(Read-Property ($restartField.GetValue($client)) 'Failure')"
    }
}
$current.SetValue($null,$null)
if ($failures) { throw "$failures host restart fix regressions failed" }
