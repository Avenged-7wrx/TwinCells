[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

$null = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @((Join-Path $repo 'src/Network/ReceiveInbox.cs'),(Join-Path $repo 'src/Network/ReceiveLog.cs')) -References (Join-Path $RefDir 'Serilog.dll')
Write-Host 'G-LAYER receive: PASS (BCL and Serilog only)'
$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/ReceiveProbeSink.cs') -References @((Join-Path $RefDir 'Serilog.dll'),(Join-Path $RefDir '0Harmony.dll'))
$probeType = $probe.GetType('ReceiveProbeSink', $true)
$probeType::Install($nodeType)
$sink = [Activator]::CreateInstance($probe.GetType('ReceiveProbeSink', $true))
$logger = ([Serilog.LoggerConfiguration]::new()).WriteTo.Sink($sink).CreateLogger()
$apply = $nodeType.GetMethod('RunOneReceive', $instance)
$ack = $nodeType.GetMethod('AckAnimation', $instance)
$encode = $nodeType.GetMethod('BuildPosLine', $static)
$metrics = $assembly.GetType('TwinCells.Network.ReceiveLog').GetMethod('Heartbeat', $static)
$grammarLib = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $repo 'build/lib/LogGrammar.cs')
$grammar = $grammarLib.GetType('TwinCells.Build.LogGrammar')
$errors = $null
$rows = $grammar::Parse([IO.File]::ReadAllLines((Join-Path $repo 'docs/log-grammar.tsv')), [ref]$errors)
$hb = $grammar::LineRegex(($rows | Where-Object Id -eq 'diag.heartbeat'), $grammar::DefaultClasses([string[]]@()))

function Feed($node, [bool]$steam, [string]$wire, $peer = $null, [int]$id = 1) {
    $probeType::Feed($node,$steam,$wire,$peer,$id)
}
function Pose([int]$id,[long]$seq) {
    $encode.Invoke($null, @($id, [double]$seq, [double]25, -1, 'PrisonStart', $seq, 0L, 0L, 0L, $seq)).TrimEnd()
}
$clockLib = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/PositionClock.cs"
$clock = [Activator]::CreateInstance($clockLib.GetType('PositionClock'))
$perf = $assembly.GetType('TwinCells.Diagnostics.PerfCounters').GetMethod('TryFlush',$static)
$lines = [Collections.Generic.List[string]]::new()
$write = $lines.GetType().GetMethod('Add').CreateDelegate([Action[string]],$lines)
$hz = [Diagnostics.Stopwatch]::Frequency
$window = [Diagnostics.Stopwatch]::GetTimestamp()
function Read-IngressWindow {
    $lines.Clear()
    $script:window += 5 * $hz
    $perf.Invoke($null,@($write,'Client',$script:window))
    $lines | Where-Object { $_ -like '* g=RX *' }
}
foreach ($steam in $false,$true) {
    $node = New-Client $steam
    $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
    $clock.Ticks = 0
    Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
    $null = Read-IngressWindow
    Feed $node $steam "LEVEL|1|PrisonStart`nATK|1|sword`n$(Pose 1 1)`n"
    $clock.Ticks = $hz * 7 / 1000
    Feed $node $steam "$(Pose 1 2)`n"
    $clock.Ticks = $hz * 8 / 1000
    foreach ($expectedLine in 'LEVEL|1|PrisonStart','ATK|1|sword',(Pose 1 2)) {
        Assert-Value ($apply.Invoke($node,@($false)) -ceq $expectedLine) "age sample reordered $expectedLine"
    }
    $rx = Read-IngressWindow
    Assert-Value ($rx -like '*rxageP50=8 rxageP95=8 rxageMax=8 rxbacklog=0 rxbacklogMax=3 rxcap=0 *') "reader time, sentinel and backlog [$rx]"
    $link = $lines | Where-Object { $_ -like '* g=LINK *' }
    Assert-Value ($link -like '* poses=2 lost=0 holes=0 *') "folded pose history [$link]"
    Feed $node $steam "$(Pose 1 3)`n"
    $clock.Ticks += $hz / 1000
    Feed $node $steam "$(Pose 1 4)`n"
    $clock.Ticks += $hz / 1000
    $null = $apply.Invoke($node,@($false))
    $fold = Read-IngressWindow
    Assert-Value ($fold -like '*rxageP50=1 rxageP95=1 rxageMax=1 *') "stale arrival on folded pose [$fold]"
    Assert-Value ($null -eq (Read-IngressWindow)) 'empty RX window'
    Write-Host "PASS steam=$steam $rx"
    Write-Host $link
}
foreach ($steam in $false,$true) {
    $node = New-Client $steam
    $nodeType.GetField('_log', $instance).SetValue($node, $logger)
    # Keep the burst in a single frame even on a busy test machine.
    $clock.Ticks = $hz
    $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
    Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
    $probeType::Reset()
    $start = $sink.Lines.Count
    $wire = [Text.StringBuilder]::new()
    for ($i = 1; $i -le 5000; $i++) { $null = $wire.AppendLine((Pose 1 $i)) }
    $null = $wire.AppendLine((Pose 1 4999))
    $null = $wire.AppendLine('1|NaN|5|1|PrisonStart|5001')
    $first = Pose 1 5000
    $expected = @($first, 'ZROOM|1|PrisonStart|42|b=42', (Pose 1 5002), 'LSEED|PrisonStart|23|7',
        (Pose 1 5003), 'MOBREG|7|41,Zombie,12,13', 'MOBREG|7|42,Bat,14,15',
        'MOBDIE|1|41|12|13|7|Zombie', 'MOBDIE|1|42|14|15|7|Bat', 'ATK|1|sword',
        'ANIM|1|roll', 'ANIM|1|roll', 'INTERDOOR|1|10|20|open|0|PrisonStart|b=42', 'INTERDOOR|1|10|20|close|0|PrisonStart|b=42')
    foreach ($line in $expected[1..($expected.Count-1)]) { $null = $wire.AppendLine($line) }
    $null = $wire.AppendLine('PING').AppendLine('TC1.STALL|load|step=graph')
    Feed $node $steam $wire.ToString()
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    Assert-Value ((Read-Property $inbox 'Count') -eq $expected.Count) 'paused reader failed to coalesce or order the flood'
    Assert-Value (($sink.Lines.ToArray() | Select-Object -Skip $start) -match 'notice kind=TC1.STALL.*step=graph') 'liveness blocked behind gameplay'
    $remotes = $nodeType.GetField('_remotes', $instance).GetValue($node)
    Assert-Value ($probeType::Fast -gt 5000 -and $probeType::MobFast -eq $probeType::Fast -and $probeType::GameCalls -eq 0) "worker Harmony observation fast=$($probeType::Fast) mobFast=$($probeType::MobFast) game=$($probeType::GameCalls) wrong=$($probeType::WrongThread)"
    Assert-Value ($remotes.Count -eq 0) 'a worker applied game-thread work'
    foreach ($line in $expected) {
        $actual = $apply.Invoke($node, @($false))
        Assert-Value ($actual -ceq $line) "FIFO expected $line, got $actual"
    }
    Assert-Value ($probeType::GameCalls -gt 0 -and $probeType::WrongThread -eq 0) 'game handler escaped the drain thread'
    Assert-Value ($remotes[1].X -eq 5003) 'actual pose parser applied an older sequence'
    # Both identical shots must reach the decoder. Only the newest is presented.
    $state = $remotes[1]
    $queue = $state.GetType().GetField('_animations',$instance).GetValue($state)
    $bytes = $state.GetType().GetField('_animationNameBytes',$instance)
    Assert-Value ($queue.Count -eq 2 -and $bytes.GetValue($state) -eq 16) 'expected two decoded rolls (16 UTF-16 bytes)'
    foreach ($edge in $queue) {
        Assert-Value ($edge.Item1 -ceq 'roll' -and $null -eq $edge.Item2 -and $null -eq $edge.Item3) 'wrong decoded roll tuple'
    }
    foreach ($hasEdge in $true,$false,$false) {
        $snapshots = $null
        Assert-Value ($node.TryConsumeRemoteSnapshot([ref]$snapshots)) 'missing actor snapshot'
        try {
            $actor = $snapshots[0]
            Assert-Value ($snapshots.Count -eq 1 -and $actor.Id -eq 1 -and $actor.HasAnim -eq $hasEdge) "expected actor 1 HasAnim=$hasEdge"
            Assert-Value ($queue.Count -eq 0 -and $bytes.GetValue($state) -eq 0) 'fold retained roll budget'
            if ($actor.HasAnim) {
                Assert-Value ($actor.Anim -ceq 'roll' -and $null -eq $actor.AnimQueue -and $null -eq $actor.AnimG) 'wrong roll snapshot'
                $null = $ack.Invoke($node,@($actor.Id))
            }
        } finally { [NetNode]::ReleaseConsumedList($snapshots) }
    }
    foreach ($method in 'TryConsumeMobRegistry','TryConsumeMobDies','TryConsumeInterDoorEvents') {
        $argsForConsume = [object[]]@($null)
        $ok = $nodeType.GetMethod($method, $instance).Invoke($node, $argsForConsume)
        Assert-Value ($ok -and $argsForConsume[0].Count -eq 2) "$method lost a decoded record"
    }
    $beatType = $assembly.GetType('CoopDiagBeat')
    $body = $assembly.GetType('CoopDiagRules').GetMethod('FormatHeartbeat').Invoke($null, @([Activator]::CreateInstance($beatType)))
    $beat = $metrics.Invoke($null, @($body))
    Assert-Value ($hb.IsMatch($beat.Substring('[CoopDiag] '.Length)) -and $beat.Contains(' rxwait=0 rxwaitms=0.000 ') -and $beat.Contains(' rxkeepdrop=0')) 'heartbeat/grammar counters'
    Assert-Value (!$hb.IsMatch($beat.Substring('[CoopDiag] '.Length).Replace(' rxwait=0 ', ' rxwait=-1 '))) 'negative wait count accepted by grammar'
    Write-Host "PASS steam=$steam paused consumer: 5001 sequenced poses, invalid pose, authority cut, 2 registry chunks/deaths/interactions, 2 decoded rolls and 1 play; fast=$($probeType::Fast) mobFast=$($probeType::MobFast) game=$($probeType::GameCalls) wrongThread=$($probeType::WrongThread); $beat"
}

# Actual Steam peer retirement on a recording bridge. No frame drain is allowed to help it.
$server = New-TestServer
$nodeType.GetField('_log', $instance).SetValue($server, $logger)
$peer = New-TestPeer 202 2
$peers = $nodeType.GetField('_steamClients', $instance).GetValue($server)
$peers.Add(2,$peer)
$receiveField = $peer.GetType().GetField('Receive', $instance)
$small = $receiveField.FieldType.GetConstructor($instance, $null, [type[]]@([int],[int]), $null).Invoke(@(2,1000))
$receiveField.SetValue($peer, $small)
Feed $server $true "MOBHIT|2|1|4|5|6`nMOBHIT|2|2|4|5|6`nMOBHIT|2|3|4|5|6`nMOBHIT|2|4|4|5|6`n" $peer 2
$bridge = $nodeType.GetField('_steamBridge', $instance).GetValue($server)
$deadline = [Diagnostics.Stopwatch]::StartNew()
while ($bridge.Closed.Count -eq 0 -and $deadline.ElapsedMilliseconds -lt 3000) { [Threading.Thread]::Sleep(5) }
$failures = @($sink.Lines.ToArray() | Where-Object { $_ -match 'exhausted kind=MOBHIT count=2 bytes=\d+ incomingBytes=\d+ peer=2 .*action=disconnect' })
Assert-Value ($failures.Count -eq 1 -and $bridge.Closed.Count -eq 1 -and !$peers.ContainsKey(2)) 'overflow failed to asynchronously close the physical peer exactly once'
Write-Host "PASS $($failures[0]) recordedCloses=$($bridge.Closed.Count)"
$replacement = New-TestPeer 303 2
$peers.Add(2,$replacement)
Feed $server $true ((Pose 4 6000) + [char]10) $peer 2
Feed $server $true ((Pose 4 1) + [char]10 + (Pose 3 2) + [char]10) $replacement 2
Assert-Value ((Read-Property ($receiveField.GetValue($replacement)) 'Count') -eq 1) 'spoofed ids split one admitted host actor'
$null = $apply.Invoke($server, @($false))
$state = $nodeType.GetField('_remotes', $instance).GetValue($server)
Assert-Value ($state.Count -eq 1 -and $state[2].X -eq 2) 'old incarnation or payload ID mutated a replacement'
Write-Host 'PASS reused slot and forged payload id fenced on production dispatch'
# Byte pressure on the TCP host adapter. Only the managed identity and pending
# state are needed to exercise the real retirement path; no socket is opened.
$tcpServer = New-TestServer
$nodeType.GetField('_useSteamTransport',$instance).SetValue($tcpServer,$false)
$nodeType.GetField('_log',$instance).SetValue($tcpServer,$logger)
$tcpType = $nodeType.GetNestedType('ClientConnection',[Reflection.BindingFlags]'NonPublic')
$tcpPeer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($tcpType)
$tcpType.GetField('<AssignedId>k__BackingField',$instance).SetValue($tcpPeer,2)
$tcpType.GetField('Receive',$instance).SetValue($tcpPeer,$receiveField.FieldType.GetConstructor($instance,$null,[type[]]@([int],[int]),$null).Invoke(@(8,30)))
$tcpPeers = $nodeType.GetField('_clients',$instance).GetValue($tcpServer)
$tcpPeers.Add(2,$tcpPeer)
Feed $tcpServer $false ("ANIM|2|dance" + [char]10 + "INTERDOOR|2|10|20|open|0|PrisonStart" + [char]10) $tcpPeer 2
$deadline.Restart()
$clientsLock = $nodeType.GetField('_clientsLock',$instance).GetValue($tcpServer)
do {
    [Threading.Monitor]::Enter($clientsLock)
    try { $gone = !$tcpPeers.ContainsKey(2) } finally { [Threading.Monitor]::Exit($clientsLock) }
    if (!$gone) { [Threading.Thread]::Sleep(5) }
} until ($gone -or $deadline.ElapsedMilliseconds -gt 3000)
$log = @($sink.Lines.ToArray() | Where-Object { $_ -match 'exhausted kind=INTERDOOR count=1 bytes=13 incomingBytes=37 peer=2' })
Assert-Value ($gone -and $log.Count -eq 1) 'byte exhaustion did not log and retire the TCP instance'
Write-Host "PASS TCP $($log[0])"
# A decoded reliable queue can also fill between game consumers. Admit both real
# MOBHIT lines, then force that downstream limit during the second game callback.
$decodedHost = New-TestServer
$nodeType.GetField('_log',$instance).SetValue($decodedHost,$logger)
$decodedPeer = New-TestPeer 401 2
$nodeType.GetField('_steamClients',$instance).GetValue($decodedHost).Add(2,$decodedPeer)
$decodedBridge = $nodeType.GetField('_steamBridge',$instance).GetValue($decodedHost)
$hitsField = $nodeType.GetField('_pendingMobHits',$instance)
$pending = $hitsField.FieldType.GetConstructor($instance,$null,[type[]]@([int]),$null).Invoke(@(1))
$hitsField.SetValue($decodedHost,$pending)
$firstHit = 'MOBHIT|2|1|4|5|6'
$nextHit = 'MOBHIT|2|2|4|5|6'
Feed $decodedHost $true ($firstHit + [char]10 + $nextHit + [char]10) $decodedPeer 2
Assert-Value ((Read-Property ($receiveField.GetValue($decodedPeer)) 'Count') -eq 2) 'decoded limit applied on the reader'
Assert-Value ($apply.Invoke($decodedHost,@($false)) -ceq $firstHit) 'first hit missed the game queue'
$items = $pending.GetType().GetField('_items',$instance).GetValue($pending)
Assert-Value ($items.Count -eq 1 -and $items[0].MobIndex -eq 1) 'first decoded hit lost'
Assert-Value ($apply.Invoke($decodedHost,@($false)) -ceq $nextHit) 'second hit missed the game queue'
$deadline.Restart()
while ($decodedBridge.Closed.Count -eq 0 -and $deadline.ElapsedMilliseconds -lt 3000) { [Threading.Thread]::Sleep(5) }
$decodedLog = @($sink.Lines.ToArray() | Where-Object { $_ -match 'exhausted kind=MOBHIT count=0 bytes=0 incomingBytes=17 peer=2 pendingRecords=1 action=disconnect' })
Assert-Value ($decodedLog.Count -eq 1 -and $decodedBridge.Closed.Count -eq 1 -and (Read-Property $pending 'DroppedCount') -eq 1) 'decoded overflow silently discarded an admitted hit'
Write-Host "PASS decoded $($decodedLog[0]) recordedCloses=$($decodedBridge.Closed.Count)"
# Keep the latest pose while many ordered room edges and poses wait for a frame.
foreach ($steam in $false,$true) {
    $node = New-Client $steam
    $nodeType.GetField('_log',$instance).SetValue($node,$logger)
    Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
    $roomWire = [Text.StringBuilder]::new()
    foreach ($room in 1..80) {
        $null = $roomWire.AppendLine("ZROOM|1|PrisonStart|$room").AppendLine((Pose 1 $room))
    }
    Feed $node $steam $roomWire.ToString()
    $poses = [Collections.Generic.List[int]]::new()
    $lastRoom = 0
    while ($line = $apply.Invoke($node,@($false))) {
        if ($line.StartsWith('ZROOM|')) {
            $lastRoom++
            Assert-Value ($line -ceq "ZROOM|1|PrisonStart|$lastRoom") 'room barrier lost under pose pressure'
        } else {
            Assert-Value ($line -ceq (Pose 1 $lastRoom)) 'pose crossed a room barrier'
            $poses.Add($lastRoom)
        }
    }
    $finalState = $nodeType.GetField('_remotes',$instance).GetValue($node)[1]
    Assert-Value ($lastRoom -eq 80 -and ($poses -join ',') -ceq ((17..80) -join ',') -and $finalState.X -eq 80) 'newest pose lost after a paused room flood'
    Write-Host "PASS steam=$steam rooms=$lastRoom retainedPoses=$($poses.Count) firstPose=$($poses[0]) latestPose=$($finalState.X)"
}
$pairMode = $assembly.GetType('TwinCells.Pairs.PairMode', $true)
$pairOffer = 'PAIR_ID|offline-offer'
$welcomeLine = $nodeType.GetMethod('BuildWelcomeLine', $static).Invoke($null, $null).Trim()
$beginReceiveRestart = $nodeType.GetMethod('BeginReceiveRestart', $instance)
try {
    foreach ($steam in $false,$true) {
        $node = New-Client $steam
        Feed $node $steam "$pairOffer`n"
        Assert-Value ($apply.Invoke($node,@($false)) -ceq $pairOffer -and !(Read-Property $node 'HasPairOffer')) 'a framed but unapplied WELCOME admitted a pair offer'
        Feed $node $steam "$welcomeLine`n$pairOffer`n"
        $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
        Assert-Value ((Read-Property $inbox 'Count') -eq 2 -and !(Read-Property $node 'HasPairOffer')) 'PAIR bypassed the framed inbox'
        Assert-Value ($apply.Invoke($node,@($true)) -ceq $welcomeLine -and $null -eq $apply.Invoke($node,@($true))) 'PAIR bypassed the ordinary receive budget'
        Assert-Value ($apply.Invoke($node,@($false)) -ceq $pairOffer -and (Read-Property $node 'HasPairOffer')) 'validated WELCOME did not admit its queued offer'

        $node = New-Client $steam
        $oldLevel = 'LEVEL|1|LeavingWorld'
        $marker = 'RESTART|begin|1|17|0|0'
        Feed $node $steam "$oldLevel`n"
        $beginReceiveRestart.Invoke($node, @($marker))
        $pairMode.GetMethod('Request', $static).Invoke($null, $null)
        try {
            Feed $node $steam "$oldLevel`nLEVELEPOCH|1|1|2|LeavingWorld`nMOTIONEDGE|1|2|0|1|0|1`nMOBMOVE|1|1`n"
            $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
            Assert-Value ((Read-Property $inbox 'Count') -eq 2) 'world record crossed the closed pair gate'
            Assert-Value ($apply.Invoke($node,@($false)) -ceq 'retired') 'queued old-world state survived the pair gate'
            Assert-Value ($apply.Invoke($node,@($false)) -ceq $marker -and !(Read-Property $node 'RestartBarrierPending')) 'pair gate swallowed the published restart fence'
        } finally { $pairMode.GetMethod('Leave', $static).Invoke($null, $null) }
        Write-Host "PASS steam=$steam PAIR inbox, validated WELCOME, closed world gate and published PT3R restart fence"
    }
} finally { $current.SetValue($null,$null) }
$logger.Dispose()
