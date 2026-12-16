[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir,
    [ValidatePattern('^[0-9a-f]{7,40}$')][string]$Revision
)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
. (Join-Path $PSScriptRoot 'fixtures/PairAdmissionCallbacks.ps1')

$helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/TcpFixtureStream.cs"
$streamType = $helpers.GetType('TcpFixtureStream', $true)
$mode = $assembly.GetType('TwinCells.Pairs.PairMode', $true)
$linkType = $nodeType.GetNestedType('PairLink', $instance)
$workerType = $assembly.GetType('TwinCells.Pairs.PairWorker', $true)
$exchangeType = $assembly.GetType('TwinCells.Pairs.PairExchange', $true)
$drain = $nodeType.GetMethod('RunOneReceive', $instance)
$atTitle = $nodeType.GetMethod('PairAtTitle', $instance)
$retire = $nodeType.GetMethod('RetirePair', $instance)
$boundary = $linkType.GetField('Boundary', $instance)
$mailbox = $workerType.GetField('work', $instance)
$welcome = $nodeType.GetMethod('BuildWelcomeLine', $static).Invoke($null, $null).Trim()
$nonce = [Convert]::ToBase64String([byte[]]::new(32))
$hostOffer = "PAIR_ID|host|steam:$(0x0110000100000000 + 39734273)|$nonce|-"
$clientOffer = "PAIR_ID|client|steam:$(0x0110000100000000 + 39734274)|$nonce|-"
$doorLine = "INTERDOOR|1|10|20|open|0|PrisonStart`n"
$failures = 0

function Feed($node, [string[]]$lines, $peer = $null) {
    $wire = ($lines -join "`n") + "`n"
    $actor = if ($null -eq $peer) { 1 } else { 2 }
    if ($steam) {
        $read = $steamReader.Invoke($node, @($wire, $actor, $peer, [Threading.CancellationToken]::None))
        $read.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
    } else {
        $inputStream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($wire))
        try {
            $read = $tcpReader.Invoke($node, @($inputStream, $actor, $peer, [Threading.CancellationToken]::None))
            $read.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
        } finally { $inputStream.Dispose() }
    }
}

function PeerTable($node) {
    $name = if ($steam) { '_steamClients' } else { '_clients' }
    return ,($nodeType.GetField($name, $instance).GetValue($node))
}

function Add-Peer($node, [uint64]$account) {
    $nodeType.GetField('ID', $instance).SetValue($node, 1)
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($node, $steam)
    $budget = $nodeType.GetField('_realtimePacketBudget', $instance)
    $budget.SetValue($node, [Activator]::CreateInstance($budget.FieldType, $instance, $null, @(98304, 16.0), $null))
    if ($steam) {
        $peer = New-TestPeer $account 2
    } else {
        $type = $nodeType.GetNestedType('ClientConnection', $instance)
        $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
        foreach ($name in 'TcpWrites', 'WorldWrites') {
            $field = $type.GetField($name, $instance)
            $field.SetValue($peer, [Activator]::CreateInstance($field.FieldType, $true))
        }
        $type.GetField('<AssignedId>k__BackingField', $instance).SetValue($peer, 2)
        $type.GetField('<Stream>k__BackingField', $instance).SetValue($peer, $streamType::Create())
        $type.GetField('<SendLock>k__BackingField', $instance).SetValue($peer, [Threading.SemaphoreSlim]::new(1, 1))
        Initialize-TestTcpReceive $peer
        $null = $peer.TryCompleteHandshake()
    }
    (PeerTable $node).Add(2, $peer)
    $nodeType.GetField('_connectedClientCount', $instance).SetValue($node, 1)
    $null = $nodeType.GetField('_worldReplayed', $instance).GetValue($node).Add($peer)
    return $peer
}

function Set-Playing($exchange, [bool]$value) {
    foreach ($flag in 'playing', 'worldAdmitted') { $exchangeType.GetField($flag, $instance).SetValue($exchange, $value) }
}

function Set-Pair($node, $peer, [bool]$playing) {
    $null = $mode.GetMethod('Request', $static).Invoke($null, $null)
    $link = $nodeType.GetField('_pairLink', $instance).GetValue($node)
    if ($null -eq $link) {
        $link = [Activator]::CreateInstance($linkType, $instance, $null, @($peer), $null)
        $nodeType.GetField('_pairLink', $instance).SetValue($node, $link)
    }
    $worker = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($workerType)
    $mailbox.SetValue($worker, [Activator]::CreateInstance($mailbox.FieldType, @([int]48)))
    $workerType.GetField('<Finished>k__BackingField', $instance).SetValue($worker, [Threading.Tasks.TaskCompletionSource]::new().Task)
    $exchange = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($exchangeType)
    Set-Playing $exchange $playing
    $workerType.GetField('current', $instance).SetValue($worker, $exchange)
    $null = $nodeType.GetProperty('PairLock', $instance).GetValue($node)
    $linkType.GetField('Worker', $instance).SetValue($link, $worker)
    return $link
}

function Get-Worker($link) { $linkType.GetField('Worker', $instance).GetValue($link) }

function Finish-Title($worker) {
    $exchange = Read-Property $worker 'Current'
    $emitted = [Collections.Generic.List[string]]::new()
    $proofType = $assembly.GetType('TwinCells.Pairs.PairProof', $true)
    $playerType = $assembly.GetType('TwinCells.Pairs.PlayerId', $true)
    $local = $playerType.GetMethod('Steam', $static).Invoke($null, @([uint64](0x0110000100000000 + 39734273)))
    $remote = $playerType.GetMethod('Steam', $static).Invoke($null, @([uint64](0x0110000100000000 + 39734274)))
    $identity = [Activator]::CreateInstance($assembly.GetType('TwinCells.Pairs.PairIdentity', $true), $instance, $null, @($local, $remote), $null)
    $proof = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($proofType)
    $proofType.GetField('<Players>k__BackingField', $instance).SetValue($proof, $identity)
    $proofType.GetField('<Connection>k__BackingField', $instance).SetValue($proof, 'fixture')
    $exchangeType.GetField('proof', $instance).SetValue($exchange, $proof)
    $exchangeType.GetField('send', $instance).SetValue($exchange, [Action[string]]{ param($line) $emitted.Add($line) })
    $commands = $mailbox.GetValue($worker)
    Assert-Value ($commands.Count -eq 1) 'expected one AtTitle command'
    $commands.Take().DynamicInvoke($exchange) | Out-Null
    Assert-Value ($emitted.Count -eq 1 -and $emitted[0].StartsWith('PAIR_EXIT|')) 'title lost the worker EXIT'
}

function Report([string]$name, [bool]$pass, [string]$detail) {
    if (!$pass) { $script:failures++ }
    $verdict = if ($pass) { 'PASS' } else { 'FAIL' }
    Write-Host "VERIFIED $transport $name $verdict $detail"
}

Write-Host "VERIFIED candidate=$((Get-FileHash -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Hash)"
try {
    foreach ($steam in $false, $true) {
        $transport = if ($steam) { 'simulated-Steam' } else { 'TCP-memory' }
        $client = New-Client $steam
        Receive-Wire $client $steam 'RESTART|baseline|0|0|0'
        $level = "PairOfferRoom$steam"
        $seedLine = "LSEED|$level|400|17"
        $graphLine = 'LGRAPH|{"LevelId":"' + $level + '","Seq":401,"Nodes":[{"Uid":"root"}]}'
        $seeds = $syncType.GetField('_remoteLevelSeedsByLevelId', $static).GetValue($null)
        $graphs = $syncType.GetField('_remoteLevelGraphs', $static).GetValue($null)
        Feed $client @($welcome, $hostOffer, $seedLine, $graphLine)
        $beforeDrain = Read-Property $client 'HasPairOffer'
        $seedLeaked = $seeds.ContainsKey($level)
        $graphLeaked = $graphs.ContainsKey($level)
        Feed $client @('RESTART|begin|1|13|0|0')
        $restartLeaked = Read-Property $client 'RestartPending'
        Assert-Value (!$beforeDrain -and $drain.Invoke($client, @($true)) -ceq $welcome -and
            $drain.Invoke($client, @($false)) -ceq $hostOffer -and (Read-Property $client 'HasPairOffer')) 'offer must apply once, behind WELCOME'
        while ($drain.Invoke($client, @($false))) {}
        $stillPending = Read-Property $client 'RestartPending'

        $node = New-TestServer
        $peer = Add-Peer $node 101
        $link = Set-Pair $node $peer $true
        $atTitle.Invoke($node, $null)
        Feed $node @('LEVEL|2|DepartedWorld') $peer
        $null = $drain.Invoke($node, @($false))
        [string]$remoteLevel = ''
        $lateLevel = $node.TryGetRemoteLevelId([ref]$remoteLevel)
        Finish-Title (Get-Worker $link)
        $receiveOk = !$seedLeaked -and !$graphLeaked -and !$restartLeaked -and !$stillPending -and !$lateLevel
        Report 'receive' $receiveOk "seed=$seedLeaked graph=$graphLeaked restartBeforeDrain=$restartLeaked restartAfterDrain=$stillPending lateLevel=$lateLevel exit=1"
        $mode.GetMethod('Leave', $static).Invoke($null, $null)

        $node = New-TestServer
        $peer = Add-Peer $node 101
        $bridge = $nodeType.GetField('_steamBridge', $instance).GetValue($node)
        $node.TickSend(42.0, 11.0, 1, 'SameRoom')
        Assert-Value ((Read-Property $node 'PositionWrites') -eq 1) 'admitted pose did not write'
        if ($steam) {
            $queue = $peer.GetType().GetField('WorldWrites', $instance).GetValue($peer)
            $park = [Threading.Tasks.TaskCompletionSource]::new([Threading.Tasks.TaskCreationOptions]::RunContinuationsAsynchronously)
            $queue.GetType().GetField('Tail', $instance).SetValue($queue, $park.Task)
            $write = $nodeType.GetMethod('QueuePeerWriteLocked', $instance).Invoke($node, @($peer, $doorLine, [long]0))
        } else {
            $peer.SendLock.Wait()
            $write = $nodeType.GetMethod('SendLineToClientSafe', $instance).Invoke($node, @($peer, $doorLine))
            [PairAdmissionCallbacks.Probe]::WaitForTcpWriter($peer.SendLock)
        }
        Assert-Value (!$write.IsCompleted) 'reliable door write did not park'
        Feed $node @($clientOffer) $peer
        Assert-Value ($drain.Invoke($node, @($false)) -ceq $clientOffer) 'host did not drain offer'
        $link = Set-Pair $node $peer $true
        if ($steam) { $park.SetResult() } else { $null = $peer.SendLock.Release() }
        $write.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() | Out-Null
        $staleDoor = if ($steam) { $bridge.Delivered -like '* INTERDOOR|*' } else { $peer.Stream.LastLine -like 'INTERDOOR|*' }
        Set-Playing (Read-Property (Get-Worker $link) 'Current') $false
        $node.TickSend(43.0, 11.0, 1, 'SameRoom')
        $closedPoses = (Read-Property $node 'PositionWrites') - 1
        Set-Playing (Read-Property (Get-Worker $link) 'Current') $true
        $node.TickSend(44.0, 11.0, 1, 'SameRoom')
        $pose = if ($steam) { $bridge.LastPosition } else { $peer.Stream.LastLine }
        Assert-Value ($pose -like '1|44|11|1|SameRoom|*') 'first fresh pose after PLAY did not write'
        Report 'outbound' ($closedPoses -eq 0 -and !$staleDoor) "closedPoses=$closedPoses staleDoor=$([bool]$staleDoor) freshPose=1"

        $node = New-TestServer
        $peer = Add-Peer $node 101
        $bridge = $nodeType.GetField('_steamBridge', $instance).GetValue($node)
        $link = Set-Pair $node $peer $false
        $node.SendLevelSeed('PrisonStart', 17.0)
        $node.SendLevelGraph('PrisonStart', '{"LevelId":"PrisonStart","Seq":20}')
        $node.SendSerializerSync(9, 17)
        Wait-PeerWrites $peer
        $seedSeq = $nodeType.GetField('_nextHostLevelSeedSequence', $instance).GetValue($node)
        $seedCache = $nodeType.GetField('_cachedHostLevelSeedsByLevelId', $instance).GetValue($node)
        $graphCache = $nodeType.GetField('_cachedHostLevelGraphsByLevelId', $instance).GetValue($node)
        $serializer = $nodeType.GetField('_cachedHostSerializerSeq', $instance).GetValue($node)
        $cached = $seedCache.Count + $graphCache.Count + [int]($null -ne $serializer)
        Set-Playing (Read-Property (Get-Worker $link) 'Current') $true
        Feed $node @('LGRAPHREQ|PrisonStart', 'LSEEDREQ|PrisonStart') $peer
        Wait-PeerWrites $peer
        $writes = if ($steam) { $bridge.Delivered.Count } else { $peer.Stream.Writes }
        $node.SendLevelSeed('PrisonStart', 19.0)
        Wait-PeerWrites $peer
        Feed $node @('LSEEDREQ|PrisonStart') $peer
        Wait-PeerWrites $peer
        $fresh = if ($steam) { $bridge.Delivered[-1] } else { $peer.Stream.LastLine }
        Assert-Value ($fresh -like '*LSEED|PrisonStart|*|19') 'valid seed retry for the same peer failed'
        Report 'host-replay' ($cached -eq 0 -and $seedSeq -eq 0 -and $writes -eq 0) "cached=$cached seedSeq=$seedSeq staleReplayWrites=$writes freshReplay=1"

        $callbacks = [PairAdmissionCallbacks.Doors]::new([PairAdmissionCallbacks.NetNode]::new($node))
        $old = [PairAdmissionCallbacks.Level]::new()
        $next = [PairAdmissionCallbacks.Level]::new()
        $callbacks.Commit(1, $old)
        $callbacks.DisposeLevel($old)
        Assert-Value ($boundary.GetValue($link) -ceq 'door-1') 'same-link door failed to open'
        $callbacks.Update($next)
        Assert-Value ($null -eq $boundary.GetValue($link)) 'same-link door failed to close'
        $callbacks.Commit(2, $old)
        $nodeType.GetMethod('PairBoundary', $instance).Invoke($node, @('restart-test'))
        $callbacks.DisposeLevel($old)
        $callbacks.Update($next)
        Assert-Value ($boundary.GetValue($link) -ceq 'restart-test') 'door displaced restart hold'
        $nodeType.GetMethod('PairBoundary', $instance).Invoke($node, (,[object]$null))

        $callbacks.Commit(3, $old)
        $null = (PeerTable $node).Remove(2)
        $retire.Invoke($node, @($peer, $false))
        $newPeer = Add-Peer $node 102
        $replacement = Set-Pair $node $newPeer $true
        $callbacks.DisposeLevel($old)
        $staleOpen = $boundary.GetValue($replacement) -cne 'lobby'
        $callbacks.Update($next)

        $callbacks.Commit(4, $old)
        $callbacks.DisposeLevel($old)
        $null = (PeerTable $node).Remove(2)
        $retire.Invoke($node, @($newPeer, $false))
        $thirdPeer = Add-Peer $node 103
        $thirdLink = Set-Pair $node $thirdPeer $true
        $nodeType.GetMethod('PairBoundary', $instance).Invoke($node, @('door-4'))
        $callbacks.Update($next)
        $staleClose = $boundary.GetValue($thirdLink) -cne 'door-4'
        Report 'door-ownership' (!$staleOpen -and !$staleClose) "staleOpen=$staleOpen staleClose=$staleClose sameLink=1 restartHold=1"

        $mode.GetMethod('Leave', $static).Invoke($null, $null)
        $hostMenu = [PairAdmissionCallbacks.Menus]::Replay($true, $steam)
        $clientMenu = [PairAdmissionCallbacks.Menus]::Replay($false, $steam)
        Report 'pair-off-menu' ($hostMenu -ceq 'slots,pair' -and $clientMenu -ceq 'slots,pair') "host=$hostMenu client=$clientMenu"
    }
} finally {
    $mode.GetMethod('Leave', $static).Invoke($null, $null)
    $current.SetValue($null, $null)
}
exit [int]($failures -ne 0)
