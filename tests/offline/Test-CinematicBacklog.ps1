# Audit K4. A downed partner resends PDOWN about 30 times per second and a fighting partner sends ATK,
# while the only consumers run from ModEntry.OnHeroUpdate, which returns early during any cinematic.
# The fixture keeps the consumers parked (a simulated cinematic), frames every line through the real
# transport admission and main-thread drain of the built DLL, and checks that the link stays up and
# the newest state reaches the consumer afterwards. Ordered reliable lines must stay lossless.
# The same backlogs are also driven over the simulated Steam transport, as a Steam client and as a Steam host:
# every packet goes through the built DLL's own Steam payload reader (ProcessIncomingSteamPayloadAsync) and the
# same main-thread drain, and a recording bridge stands in for the native P2P session and records every session
# close the receiver asks for. Those cases cover PDOWN, ATK and the ANIM fold of crash fix 2 (a partner keeps
# moving while this player's ghost consumer is parked).
# Run in a fresh pwsh 7 process. No game, hero, socket, Steam process or Harmony patch is involved.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir,
    # Print receive-path costs instead of the regression verdicts: pdown|atk, ordinary|stalled|full.
    [ValidateSet('', 'pdown', 'atk')][string]$Cost = '',
    [ValidateSet('ordinary', 'stalled', 'full')][string]$CostMode = 'ordinary',
    [int]$Batches = 41,
    [int]$BatchSize = 1000
)
$env:DCCM_OverridePath_CORE_ROOT = Join-Path ([IO.Path]::GetTempPath()) "twincells-backlog-$PID"
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$support = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @(
    "$PSScriptRoot/fixtures/ReceiveProbeSink.cs", "$PSScriptRoot/fixtures/TcpFixtureStream.cs", "$PSScriptRoot/fixtures/CinematicBacklogCost.cs"
) -References @("$RefDir/Serilog.dll", "$RefDir/0Harmony.dll")
$probe = $support.GetType('ReceiveProbeSink', $true)
$streamType = $support.GetType('TcpFixtureStream', $true)
$costType = $support.GetType('CinematicBacklogCost', $true)
$dispatch = $nodeType.GetMethod('DispatchReceivedLine', $instance)
$apply = $nodeType.GetMethod('RunOneReceive', $instance)
$controlLimit = [int]$nodeType.GetField('PendingControlStateLimit', $static).GetRawConstantValue()
$attackLimit = [int]$nodeType.GetField('PendingAttackLimit', $static).GetRawConstantValue()
$interactionLimit = [int]$nodeType.GetField('PendingInteractionLimit', $static).GetRawConstantValue()
$animLimit = [int]$nodeType.GetNestedType('RemotePlayerState', [Reflection.BindingFlags]::NonPublic).GetField('MaxAnimationItems', $static).GetRawConstantValue()
$modType =$assembly.GetType('DeadCellsMultiplayerMod.ModEntry', $true)
$level = 'PrisonStart'
$script:failed = 0

function Use-ProductionQueues($node) {
    # New-Client sizes every decoded queue at 128. Restore the shipped bounds of the queues under test.
    foreach ($pair in @(
        @('_pendingPlayerDownStates', $controlLimit), @('_pendingExitTransitionCommits', $controlLimit),
        @('_pendingPlayerReviveRequests', $controlLimit), @('_pendingAttacks', $attackLimit),
        @('_pendingInterDoorEvents', $interactionLimit))) {
        $field = $nodeType.GetField($pair[0], $instance)
        $field.SetValue($node, $field.FieldType.GetConstructor($instance, $null, [type[]]@([int]), $null).Invoke(@($pair[1])))
    }
}
function New-ProbeLogger($node) {
    $sink = [Activator]::CreateInstance($probe)
    $logger = ([Serilog.LoggerConfiguration]::new()).WriteTo.Sink($sink).CreateLogger()
    $nodeType.GetField('_log', $instance).SetValue($node, $logger)
    return $sink
}
function Get-Exhausted($sink) { @($sink.Lines.ToArray() | Where-Object { $_ -match 'exhausted kind=' }) }
function Test-InboxOpen($inbox) {
    $open = [bool]$inbox.GetType().GetMethod('BeginRead', $instance).Invoke($inbox, $null)
    if ($open) { $null = $inbox.GetType().GetMethod('EndRead', $instance).Invoke($inbox, $null) }
    return $open
}
function Get-Depth($node, [string]$name) {
    $queue = $nodeType.GetField($name, $instance).GetValue($node)
    $queue.GetType().GetField('_items', $instance).GetValue($queue).Count
}
function Get-Dropped($node, [string]$name) {
    $queue = $nodeType.GetField($name, $instance).GetValue($node)
    $queue.GetType().GetProperty('DroppedCount', $instance).GetValue($queue)
}
# One game frame on a client: the host's line is framed by the transport and the main-thread pump drains it.
function Send-ClientFrame($node, [string]$line) {
    $offer = $dispatch.Invoke($node, @($line, [Diagnostics.Stopwatch]::GetTimestamp(), 1, $null))
    $offer.GetAwaiter().GetResult()
    while ($null -ne $apply.Invoke($node, @($false))) {}
}
function Receive-List($node, [string]$method) {
    $list = $null
    $items = @()
    if ($node.$method([ref]$list)) {
        $items = @($list.ToArray())
        $release = $nodeType.GetMethod('ReleaseConsumedList', $static).MakeGenericMethod($list.GetType().GenericTypeArguments)
        $null = $release.Invoke($null, (, $list))
    }
    return , $items
}
function Report([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { Write-Host "PASS $name $detail" } else { Write-Host "FAIL $name $detail"; $script:failed++ }
}
function Down-Line([int]$user, [int]$downed, [int]$i) {
    # The downed sender's DeadBase mirrors the corpse, so every resend carries a head pose and animation.
    # An "up" report carries the revived hero's position and no head.
    if ($downed) { "PDOWN|$user|1|500|300|$level|$(500 + $i)|$(290 - $i)|homunculus$($i % 4)" }
    else { "PDOWN|$user|0|$(500 + $i)|300|$level" }
}
function Tag($state) {
    if ($state.IsDowned) { "1:$($state.HeadX)" } else { "0:$($state.X)" }
}
function New-Mod($node) {
    $mod = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($modType)
    foreach ($field in $modType.GetFields($instance)) {
        $type = $field.FieldType
        if ($field.GetValue($mod) -eq $null -and $type.IsGenericType -and $type.Namespace -eq 'System.Collections.Generic' -and
            !$type.IsInterface -and $type.GetConstructor([type]::EmptyTypes)) {
            $field.SetValue($mod, [Activator]::CreateInstance($type))
        }
    }
    $modType.GetField('_net', $static).SetValue($null, $node)
    $modType.GetProperty('Instance', $static).SetValue($null, $mod)
    return $mod
}
function New-TcpPeer($node, [int]$id) {
    $type = $nodeType.GetNestedType('ClientConnection', $instance)
    $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
    foreach ($name in 'TcpWrites', 'WorldWrites') {
        $field = $type.GetField($name, $instance)
        $field.SetValue($peer, [Activator]::CreateInstance($field.FieldType, $true))
    }
    $type.GetField('<AssignedId>k__BackingField', $instance).SetValue($peer, $id)
    $type.GetField('<Stream>k__BackingField', $instance).SetValue($peer, $streamType::Create())
    $type.GetField('<SendLock>k__BackingField', $instance).SetValue($peer, [Threading.SemaphoreSlim]::new(1, 1))
    Initialize-TestTcpReceive $peer
    Assert-Value ($peer.TryCompleteHandshake()) 'TCP fixture handshake'
    $nodeType.GetField('_clients', $instance).GetValue($node).Add($id, $peer)
    return $peer
}
# One game frame on the host: the client's line is read from its TCP stream and drained by the pump.
function Send-HostFrame($node, $peer, [int]$id, [string]$line) {
    $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(3))
    $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($line + "`n"))
    try {
        $task = $tcpReader.Invoke($node, @($stream, $id, $peer, $cancel.Token))
        $task.WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult() | Out-Null
    } finally { $stream.Dispose(); $cancel.Dispose() }
    while ($null -ne $apply.Invoke($node, @($false))) {}
}

# Simulated Steam transport. The Steam worker (SteamBridgeLoopCore) hands every P2P packet to
# ProcessIncomingSteamPayloadAsync; each packet carries one line framed by ProtocolWire.EncodeLine.
# A client reads its host as sender 1 with no peer; a host reads each client through its SteamClientConnection.
$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$steamHostAccount = [uint64]101
$steamClientAccount = [uint64]202
$fps = 60
# The hero's AnimManager.play hook sends an edge only when the group, queue or flag changes (SendHeroAnim).
$cycle = @('run', 'jumpUp', 'jumpDown', 'land', 'run', 'roll', 'idle', 'crouch')
function New-RecordingBridge($node) {
    $bridge = [Reflection.DispatchProxy]::Create($bridgeField.FieldType, $recordingBridgeType)
    $bridgeField.SetValue($node, $bridge)
    return $bridge
}
function New-SteamClient {
    $node = New-Client $true
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    $nodeType.GetField('_steamHostId', $instance).SetValue($node, [Steamworks.CSteamID]::new($steamHostAccount))
    Use-ProductionQueues $node
    return $node
}
function New-SteamHost {
    $node = New-TestServer
    $nodeType.GetField('ID', $instance).SetValue($node, 1)
    Use-ProductionQueues $node
    $peer = New-TestPeer $steamClientAccount 2
    $nodeType.GetField('_steamClients', $instance).GetValue($node).Add(2, $peer)
    $nodeType.GetField('_steamClientIdsBySteam', $instance).GetValue($node).Add($steamClientAccount, 2)
    $nodeType.GetField('_connectedClientCount', $instance).SetValue($node, 1)
    return $node, $peer
}
function Send-SteamPackets($node, $peer, [int]$id, [string[]]$lines) {
    foreach ($line in $lines) {
        if ($null -ne $peer) { $peer.MarkPacketReceived() }
        $task = $steamReader.Invoke($node, @("$line`n", $id, $peer, [Threading.CancellationToken]::None))
        $task.WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult() | Out-Null
    }
}
# One game frame on a Steam client: this frame's host packets are read by the Steam worker, then the pump drains.
function Send-SteamClientFrame($node, [string[]]$lines) {
    Send-SteamPackets $node $null 1 $lines
    while ($null -ne $apply.Invoke($node, @($false))) {}
}
# One game frame on a Steam host: this frame's packets from client 2 are read by the Steam worker, then the pump drains.
function Send-SteamHostFrame($node, $peer, [string[]]$lines) {
    Send-SteamPackets $node $peer 2 $lines
    while ($null -ne $apply.Invoke($node, @($false))) {}
}
# A Steam case also fails on a line whose game-thread handler threw: that warning is swallowed by ApplyOne.
function Get-SteamRefusals($sink) {
    @($sink.Lines.ToArray() | Where-Object { $_ -match 'exhausted kind=|HandleLine\(main-thread\) failed' })
}
function Test-SteamPeerKept($node, $peer) {
    $nodeType.GetField('_steamClients', $instance).GetValue($node).ContainsKey(2) -and
        !$peer.GetType().GetProperty('Retired', $instance).GetValue($peer)
}
# A refused line retires the inbox at once; a transport worker then closes the P2P session. Give that worker
# time to record its close so a failing build shows the disconnect, not only the retired inbox.
function Get-SteamCloses($bridge, [bool]$open) {
    if (!$open) {
        $wait = [Diagnostics.Stopwatch]::StartNew()
        while ($bridge.Closed.Count -eq 0 -and $wait.ElapsedMilliseconds -lt 3000) { [Threading.Thread]::Sleep(5) }
    }
    return $bridge.Closed.Count
}
function Anim-Line([int]$actor, [int]$edge) {
    # The queue field carries the edge number so the fixture can tell edges apart; the flag is set, cleared or absent.
    $flag = @('1', '0', '')[$edge % 3]
    "ANIM|$actor|$($cycle[$edge % $cycle.Count])|$edge|$flag"
}
function Edge-Tag([int]$edge) { "$($cycle[$edge % $cycle.Count])/$edge" }
# One ReceiveGhostCoords frame: per positioned actor, the snapshot carries at most one animation edge.
function Take-Frame($node) {
    $seen = @{}
    $frames = $null
    if ($node.TryConsumeRemoteSnapshot([ref]$frames)) {
        try { foreach ($f in $frames) { $seen[$f.Id] = if ($f.HasAnim) { "$($f.Anim)/$($f.AnimQueue)" } else { '-' } } }
        finally { [NetNode]::ReleaseConsumedList($frames) }
    }
    return $seen
}

$dll = Join-Path $Build 'mod/TwinCells/TwinCells.dll'
$manifest = Get-Content -Raw -LiteralPath (Join-Path $Build 'build.json') | ConvertFrom-Json
$hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
Assert-Value ($hash -eq $manifest.outputs.'mod/TwinCells/TwinCells.dll'.sha256) 'DLL hash differs from build.json'
Write-Host "BUILD commit=$($manifest.commit) dirty=$($manifest.dirty) sha256=$hash limits control=$controlLimit attack=$attackLimit interaction=$interactionLimit anim=$animLimit"

if ($Cost) {
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    Use-ProductionQueues $node
    $lines = if ($Cost -eq 'pdown') { @(foreach ($i in 0..1023) { Down-Line 1 1 $i }) }
             else { @(foreach ($i in 0..1023) { "ATK|1|Bow|1|7|$i|ATK" }) }
    # A stalled control must stay below its throwing bound; full runs one past the bound (candidate only).
    $window = switch ($CostMode) { 'ordinary' { 1 } 'stalled' { if ($Cost -eq 'pdown') { 200 } else { 1000 } } 'full' { [int]::MaxValue } }
    if ($CostMode -eq 'full') {
        foreach ($i in 1..$(if ($Cost -eq 'pdown') { $controlLimit } else { $attackLimit })) { Send-ClientFrame $node $lines[$i % 1024] }
    }
    $mode = if ($CostMode -eq 'ordinary') { 'ordinary' } else { 'stalled' }
    $result = $costType::Measure($node, $Cost, $mode, [string[]]$lines, $Batches, $BatchSize, $window)
    $sinkless = Get-Depth $node $(if ($Cost -eq 'pdown') { '_pendingPlayerDownStates' } else { '_pendingAttacks' })
    Write-Host "$result variant=$CostMode depthAfter=$sinkless tiered=$env:DOTNET_TieredCompilation"
    $current.SetValue($null, $null)
    exit 0
}

try {
    # 1. Client: the host is downed and resends PDOWN at 30 Hz while the client sits in a cinematic for 10 s.
    #    Reliable INTERDOOR events arrive in the same stream and must all survive in order.
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    Use-ProductionQueues $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    $mod = New-Mod $node
    $remoteDowned = $modType.GetField('_remoteDowned', $instance).GetValue($mod)
    # The partner went down before the cinematic: its episode and the UI-only "fell" message already exist.
    $episode = [Activator]::CreateInstance($modType.GetNestedType('RemoteDownedState', [Reflection.BindingFlags]::NonPublic), $true)
    $episode.UserId = 1
    $remoteDowned.Add(1, $episode)
    $null = $modType.GetField('_downedAnnouncements', $instance).GetValue($mod).Add(1)
    $consumeDowned = $modType.GetMethod('ConsumeRemoteDownedStates', $instance)
    Send-ClientFrame $node (Down-Line 1 1 0)
    $null = $consumeDowned.Invoke($mod, @($node))
    Assert-Value ([object]::ReferenceEquals($remoteDowned[1], $episode) -and $episode.HeadX -eq 500) 'pre-cinematic PDOWN was not applied'
    $frames = 300
    $doors = 0
    foreach ($i in 1..$frames) {
        Send-ClientFrame $node (Down-Line 1 1 $i)
        if ($i % 10 -eq 0) { $doors++; Send-ClientFrame $node "INTERDOOR|1|$i|20|open|0|$level" }
    }
    $open = Test-InboxOpen $inbox
    $exhausted = @(Get-Exhausted $sink)
    $depth = Get-Depth $node '_pendingPlayerDownStates'
    $null = $consumeDowned.Invoke($mod, @($node))
    $now = $remoteDowned[1]
    $newest = $null -ne $now -and $now.HeadX -eq (500 + $frames) -and $now.HeadY -eq (290 - $frames) -and $now.HeadAnim -ceq "homunculus$($frames % 4)"
    $sameEpisode = [object]::ReferenceEquals($now, $episode)
    $doorEvents = Receive-List $node 'TryConsumeInterDoorEvents'
    $doorOrder = ($doorEvents | ForEach-Object { [int]$_.X }) -join ','
    $expectedDoors = (1..$doors | ForEach-Object { $_ * 10 }) -join ','
    Report 'client PDOWN 30 Hz through a 10 s cinematic' ($open -and $exhausted.Count -eq 0 -and $depth -le 1 -and $newest -and $sameEpisode) `
        "frames=$frames bound=$controlLimit linkOpen=$open exhausted=$($exhausted.Count) [$($exhausted -join ' ')] pendingBeforeConsume=$depth newestApplied=$newest head=$($now.HeadX),$($now.HeadY),$($now.HeadAnim) sameEpisode=$sameEpisode"
    Report 'client reliable INTERDOOR lossless beside PDOWN' ($doorOrder -ceq $expectedDoors) "doors=$($doorEvents.Count)/$doors order=$doorOrder"
    $current.SetValue($null, $null)

    # 2. Client: transitions inside one stalled window keep their order; each user keeps its own newest state.
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    Use-ProductionQueues $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    foreach ($i in 1..120) { Send-ClientFrame $node (Down-Line 1 1 $i); Send-ClientFrame $node (Down-Line 3 1 (1000 + $i)) }
    foreach ($i in 121..150) { Send-ClientFrame $node (Down-Line 1 0 $i) }
    foreach ($i in 151..300) { Send-ClientFrame $node (Down-Line 1 1 $i) }
    $open = Test-InboxOpen $inbox
    $exhausted = @(Get-Exhausted $sink)
    $states = Receive-List $node 'TryConsumePlayerDownStates'
    $user1 = @($states | Where-Object { $_.UserId -eq 1 } | ForEach-Object { Tag $_ }) -join ','
    $user3 = @($states | Where-Object { $_.UserId -eq 3 } | ForEach-Object { Tag $_ }) -join ','
    # Down until frame 120, up from 121 to 150 (the newest up), down again from 151 to the newest 300.
    Report 'client PDOWN transitions and per-user newest' ($open -and $exhausted.Count -eq 0 -and $user1 -ceq '1:620,0:650,1:800' -and $user3 -ceq '1:1620') `
        "linkOpen=$open exhausted=$($exhausted.Count) states=$($states.Count) user1=$user1 user3=$user3"
    $current.SetValue($null, $null)

    # 2b. A sender that flips its state on every resend (no real client does) still cannot close the link:
    #     at the bound its own older history folds into its last state; another user's state survives.
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    Use-ProductionQueues $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    Send-ClientFrame $node (Down-Line 3 1 7)
    $flips = 2 * $controlLimit + 89
    foreach ($i in 1..$flips) { Send-ClientFrame $node (Down-Line 1 ($i % 2) $i) }
    $open = Test-InboxOpen $inbox
    $exhausted = @(Get-Exhausted $sink)
    $dropped = Get-Dropped $node '_pendingPlayerDownStates'
    $states = Receive-List $node 'TryConsumePlayerDownStates'
    $user1 = @($states | Where-Object { $_.UserId -eq 1 } | ForEach-Object { Tag $_ })
    $user3 = @($states | Where-Object { $_.UserId -eq 3 } | ForEach-Object { Tag $_ }) -join ','
    $tail = ($user1 | Select-Object -Last 2) -join ','
    Report 'client PDOWN flip flood folds at the bound' ($open -and $exhausted.Count -eq 0 -and $states.Count -le $controlLimit -and
        $tail -ceq "0:$(500 + $flips - 1),1:$(500 + $flips)" -and $user3 -ceq '1:507' -and $dropped -gt 0) `
        "flips=$flips linkOpen=$open exhausted=$($exhausted.Count) kept=$($states.Count) dropped=$dropped user1Tail=$tail user3=$user3"
    $current.SetValue($null, $null)

    # 3. Host: a downed TCP client resends PDOWN while the host is in a cinematic for 10 s.
    $node = New-TestServer
    $nodeType.GetField('ID', $instance).SetValue($node, 1)
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($node, $false)
    Use-ProductionQueues $node
    $sink = New-ProbeLogger $node
    $peer = New-TcpPeer $node 2
    $nodeType.GetField('_connectedClientCount', $instance).SetValue($node, 1)
    foreach ($i in 1..$frames) { Send-HostFrame $node $peer 2 (Down-Line 2 1 $i) }
    $peerInbox = $peer.GetType().GetField('Receive', $instance).GetValue($peer)
    $open = Test-InboxOpen $peerInbox
    $exhausted = @(Get-Exhausted $sink)
    $connected = $nodeType.GetField('_clients', $instance).GetValue($node).ContainsKey(2) -and
        !$peer.GetType().GetProperty('Refused', $instance).GetValue($peer)
    $states = Receive-List $node 'TryConsumePlayerDownStates'
    $last = if ($states.Count) { $states[-1] } else { $null }
    $newest = $null -ne $last -and $last.UserId -eq 2 -and $last.IsDowned -and $last.HeadX -eq (500 + $frames)
    Report 'host PDOWN 30 Hz through a 10 s cinematic' ($open -and $connected -and $exhausted.Count -eq 0 -and $states.Count -eq 1 -and $newest) `
        "linkOpen=$open peerKept=$connected exhausted=$($exhausted.Count) [$($exhausted -join ' ')] states=$($states.Count) newest=$newest headX=$($last.HeadX)"
    $current.SetValue($null, $null)

    # 4. Client: the host fights (or holds a shield) through a long cinematic; ATK passes its bound.
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    Use-ProductionQueues $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    $sent = $attackLimit + 76
    foreach ($i in 1..$sent) { Send-ClientFrame $node "ATK|1|Bow|1|7|$i|ATK" }
    $open = Test-InboxOpen $inbox
    $exhausted = @(Get-Exhausted $sink)
    $dropped = Get-Dropped $node '_pendingAttacks'
    $attacks = Receive-List $node 'TryConsumeRemoteAttacks'
    $window = $attacks.Count -eq $attackLimit -and $attacks[0].Ammo -eq ($sent - $attackLimit + 1) -and $attacks[-1].Ammo -eq $sent
    Report 'client ATK past its bound in a cinematic' ($open -and $exhausted.Count -eq 0 -and $window -and $dropped -eq ($sent - $attackLimit)) `
        "sent=$sent bound=$attackLimit linkOpen=$open exhausted=$($exhausted.Count) [$($exhausted -join ' ')] kept=$($attacks.Count) first=$($attacks[0].Ammo) last=$($attacks[-1].Ammo) dropped=$dropped"
    # After the cinematic, attacks flow one frame at a time as before.
    Send-ClientFrame $node 'ATK|1|Bow|1|7|9001|INT'
    $after = Receive-List $node 'TryConsumeRemoteAttacks'
    Report 'client ATK after the cinematic' ($after.Count -eq 1 -and $after[0].Ammo -eq 9001 -and "$($after[0].Action)" -ceq 'Interrupt') "kept=$($after.Count) action=$($after[0].Action)"
    $current.SetValue($null, $null)

    # 5. Ordered reliable lines stay lossless: EXITCOMMIT is never coalesced or dropped. Past its bound the
    #    receiver still reports exhaustion and closes the link instead of losing a host transition decision.
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    Use-ProductionQueues $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    foreach ($i in 1..$controlLimit) { Send-ClientFrame $node "EXITCOMMIT|$i|17|4|$level|PrisonCourtyard" }
    $openAtBound = Test-InboxOpen $inbox
    $depthAtBound = Get-Depth $node '_pendingExitTransitionCommits'
    Send-ClientFrame $node "EXITCOMMIT|$($controlLimit + 1)|17|4|$level|PrisonCourtyard"
    $exhausted = @(Get-Exhausted $sink)
    $closed = !(Test-InboxOpen $inbox)
    $commits = Receive-List $node 'TryConsumeExitTransitionCommits'
    $ordered = $commits.Count -eq $controlLimit -and $commits[0].Sequence -eq 1 -and $commits[-1].Sequence -eq $controlLimit
    Report 'client EXITCOMMIT stays ordered and lossless' ($openAtBound -and $depthAtBound -eq $controlLimit -and $ordered -and $closed -and $exhausted.Count -eq 1 -and $exhausted[0] -match 'kind=EXITCOMMIT') `
        "atBound=$depthAtBound openAtBound=$openAtBound kept=$($commits.Count) ordered=$ordered closedPastBound=$closed [$($exhausted -join ' ')]"
    $current.SetValue($null, $null)

    # 6. Outside a cinematic the consumer runs every frame: each frame still delivers exactly its own PDOWN and ATK.
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    Use-ProductionQueues $node
    $perFrame = @()
    foreach ($i in 1..40) {
        Send-ClientFrame $node (Down-Line 1 ([int]($i % 5 -ne 0)) $i)
        Send-ClientFrame $node "ATK|1|Bow|1|7|$i|ATK"
        $d = Receive-List $node 'TryConsumePlayerDownStates'
        $a = Receive-List $node 'TryConsumeRemoteAttacks'
        $perFrame += "$($d.Count)/$($a.Count)/$(Tag $d[0])/$($a[0].Ammo)"
    }
    $expectedFrames = (1..40 | ForEach-Object { "1/1/$([int]($_ % 5 -ne 0)):$(500 + $_)/$_" }) -join ' '
    Report 'ordinary frames unchanged' (($perFrame -join ' ') -ceq $expectedFrames) "frames=$($perFrame.Count) first=$($perFrame[0]) last=$($perFrame[-1])"
    $current.SetValue($null, $null)

    # 7. Steam client: the host is downed and resends PDOWN at 30 Hz while the client sits in a cinematic for 10 s.
    #    INTERDOOR is a reliable Steam line in the same packet stream and must survive in order.
    $node = New-SteamClient
    $bridge = New-RecordingBridge $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    $mod = New-Mod $node
    $remoteDowned = $modType.GetField('_remoteDowned', $instance).GetValue($mod)
    $episode = [Activator]::CreateInstance($modType.GetNestedType('RemoteDownedState', [Reflection.BindingFlags]::NonPublic), $true)
    $episode.UserId = 1
    $remoteDowned.Add(1, $episode)
    $null = $modType.GetField('_downedAnnouncements', $instance).GetValue($mod).Add(1)
    Send-SteamClientFrame $node @(Down-Line 1 1 0)
    $null = $consumeDowned.Invoke($mod, @($node))
    Assert-Value ([object]::ReferenceEquals($remoteDowned[1], $episode) -and $episode.HeadX -eq 500) 'Steam pre-cinematic PDOWN was not applied'
    $doors = 0
    foreach ($i in 1..$frames) {
        $lines = @(Down-Line 1 1 $i)
        if ($i % 10 -eq 0) { $doors++; $lines += "INTERDOOR|1|$i|20|open|0|$level" }
        Send-SteamClientFrame $node $lines
    }
    $open = Test-InboxOpen $inbox
    $exhausted = @(Get-SteamRefusals $sink)
    $closes = Get-SteamCloses $bridge $open
    $depth = Get-Depth $node '_pendingPlayerDownStates'
    $null = $consumeDowned.Invoke($mod, @($node))
    $now = $remoteDowned[1]
    $newest = $null -ne $now -and $now.HeadX -eq (500 + $frames) -and $now.HeadY -eq (290 - $frames) -and $now.HeadAnim -ceq "homunculus$($frames % 4)"
    $sameEpisode = [object]::ReferenceEquals($now, $episode)
    $doorEvents = Receive-List $node 'TryConsumeInterDoorEvents'
    $doorOrder = ($doorEvents | ForEach-Object { [int]$_.X }) -join ','
    $expectedDoors = (1..$doors | ForEach-Object { $_ * 10 }) -join ','
    Report 'steam client PDOWN 30 Hz through a 10 s cinematic' ($open -and $closes -eq 0 -and $exhausted.Count -eq 0 -and $depth -le 1 -and $newest -and $sameEpisode) `
        "frames=$frames bound=$controlLimit linkOpen=$open steamCloses=$closes exhausted=$($exhausted.Count) [$($exhausted -join ' ')] pendingBeforeConsume=$depth newestApplied=$newest head=$($now.HeadX),$($now.HeadY),$($now.HeadAnim) sameEpisode=$sameEpisode"
    Report 'steam client reliable INTERDOOR lossless beside PDOWN' ($doorOrder -ceq $expectedDoors) "doors=$($doorEvents.Count)/$doors order=$doorOrder"
    $current.SetValue($null, $null)

    # 8. Steam client: the host fights through a long cinematic; ATK passes its bound.
    $node = New-SteamClient
    $bridge = New-RecordingBridge $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    $sent = $attackLimit + 76
    foreach ($i in 1..$sent) { Send-SteamClientFrame $node @("ATK|1|Bow|1|7|$i|ATK") }
    $open = Test-InboxOpen $inbox
    $exhausted = @(Get-SteamRefusals $sink)
    $closes = Get-SteamCloses $bridge $open
    $dropped = Get-Dropped $node '_pendingAttacks'
    $attacks = Receive-List $node 'TryConsumeRemoteAttacks'
    $window = $attacks.Count -eq $attackLimit -and $attacks[0].Ammo -eq ($sent - $attackLimit + 1) -and $attacks[-1].Ammo -eq $sent
    Report 'steam client ATK past its bound in a cinematic' ($open -and $closes -eq 0 -and $exhausted.Count -eq 0 -and $window -and $dropped -eq ($sent - $attackLimit)) `
        "sent=$sent bound=$attackLimit linkOpen=$open steamCloses=$closes exhausted=$($exhausted.Count) [$($exhausted -join ' ')] kept=$($attacks.Count) first=$($attacks[0].Ammo) last=$($attacks[-1].Ammo) dropped=$dropped"
    Send-SteamClientFrame $node @('ATK|1|Bow|1|7|9001|INT')
    $after = Receive-List $node 'TryConsumeRemoteAttacks'
    Report 'steam client ATK after the cinematic' ($after.Count -eq 1 -and $after[0].Ammo -eq 9001 -and "$($after[0].Action)" -ceq 'Interrupt') "kept=$($after.Count) action=$($after[0].Action)"
    $current.SetValue($null, $null)

    # 9. Steam client: the host runs, jumps and rolls (an animation change every 0.25 s) through a cinematic that no
    #    presenter claims, so ReceiveGhostCoords stays parked for 5 minutes (1,200 edges, past the 1,024 bound).
    #    ANIM and poses are unreliable realtime Steam lines; the host's pose arrives every frame and a reliable
    #    INTERDOOR every 10 s. Afterwards ReceiveGhostCoords takes one snapshot per frame again.
    $node = New-SteamClient
    $bridge = New-RecordingBridge $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    $animFrames = 5 * 60 * $fps
    $edges = 0; $doors = 0
    foreach ($frame in 1..$animFrames) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add("1|$(500 + $frame % 400)|300|1|$level|$frame")
        if ($frame % 15 -eq 0) { $edges++; $lines.Add((Anim-Line 1 $edges)) }
        if ($frame % 600 -eq 0) { $doors++; $lines.Add("INTERDOOR|1|$doors|20|open|0|$level") }
        Send-SteamClientFrame $node $lines.ToArray()
    }
    $open = Test-InboxOpen $inbox
    $exhausted = @(Get-SteamRefusals $sink)
    $closes = Get-SteamCloses $bridge $open
    $doorEvents = Receive-List $node 'TryConsumeInterDoorEvents'
    $doorOrder = ($doorEvents | ForEach-Object { [int]$_.X }) -join ','
    $expectedDoors = (1..$doors) -join ','
    $after = @(foreach ($i in 1..5) {
        Send-SteamClientFrame $node @("1|900|300|1|$level|$($animFrames + $i)")
        (Take-Frame $node)[1]
    })
    # Each later frame must still show the actor, with no edge: nothing stale follows the newest one.
    $later = ($after[1..($after.Count - 1)] | ForEach-Object { "$_" }) -join ','
    $newest = Edge-Tag $edges
    Report 'steam client ANIM through a long cinematic' ($open -and $closes -eq 0 -and $exhausted.Count -eq 0 -and $after[0] -ceq $newest -and $later -ceq '-,-,-,-') `
        "frames=$animFrames edges=$edges bound=$animLimit linkOpen=$open steamCloses=$closes exhausted=$($exhausted.Count) [$($exhausted -join ' ')] firstFrame=$($after[0]) newest=$newest later=$later"
    Report 'steam client reliable INTERDOOR lossless beside ANIM' ($doorOrder -ceq $expectedDoors) "doors=$($doorEvents.Count)/$doors order=$doorOrder"
    # After the cinematic, a new animation is presented on the next frame and nothing older follows it.
    Send-SteamClientFrame $node @("1|901|300|1|$level|$($animFrames + 100)", 'ANIM|1|idle|9001|')
    $next = (Take-Frame $node)[1]
    Send-SteamClientFrame $node @("1|902|300|1|$level|$($animFrames + 101)")
    $quiet = (Take-Frame $node)[1]
    Report 'steam client ANIM after the cinematic' ($next -ceq 'idle/9001' -and $quiet -ceq '-') "next=$next following=$quiet"
    $current.SetValue($null, $null)

    # 10. Steam host: a downed Steam client resends PDOWN while the host is in a cinematic for 10 s.
    $node, $peer = New-SteamHost
    $bridge = $bridgeField.GetValue($node)
    $sink = New-ProbeLogger $node
    foreach ($i in 1..$frames) { Send-SteamHostFrame $node $peer @(Down-Line 2 1 $i) }
    $peerInbox = $peer.GetType().GetField('Receive', $instance).GetValue($peer)
    $open = Test-InboxOpen $peerInbox
    $exhausted = @(Get-SteamRefusals $sink)
    $closes = Get-SteamCloses $bridge $open
    $kept = Test-SteamPeerKept $node $peer
    $states = Receive-List $node 'TryConsumePlayerDownStates'
    $last = if ($states.Count) { $states[-1] } else { $null }
    $newest = $null -ne $last -and $last.UserId -eq 2 -and $last.IsDowned -and $last.HeadX -eq (500 + $frames)
    Report 'steam host PDOWN 30 Hz through a 10 s cinematic' ($open -and $kept -and $closes -eq 0 -and $exhausted.Count -eq 0 -and $states.Count -eq 1 -and $newest) `
        "linkOpen=$open peerKept=$kept steamCloses=$closes exhausted=$($exhausted.Count) [$($exhausted -join ' ')] states=$($states.Count) newest=$newest headX=$($last.HeadX)"
    $current.SetValue($null, $null)

    # 11. Steam host: a Steam client fights through the host's long cinematic; ATK passes its bound.
    $node, $peer = New-SteamHost
    $bridge = $bridgeField.GetValue($node)
    $sink = New-ProbeLogger $node
    foreach ($i in 1..$sent) { Send-SteamHostFrame $node $peer @("ATK|2|Bow|1|7|$i|ATK") }
    $peerInbox = $peer.GetType().GetField('Receive', $instance).GetValue($peer)
    $open = Test-InboxOpen $peerInbox
    $exhausted = @(Get-SteamRefusals $sink)
    $closes = Get-SteamCloses $bridge $open
    $kept = Test-SteamPeerKept $node $peer
    $dropped = Get-Dropped $node '_pendingAttacks'
    $attacks = Receive-List $node 'TryConsumeRemoteAttacks'
    $window = $attacks.Count -eq $attackLimit -and $attacks[0].Ammo -eq ($sent - $attackLimit + 1) -and $attacks[-1].Ammo -eq $sent -and
        @($attacks | Where-Object { $_.Id -ne 2 }).Count -eq 0
    Report 'steam host ATK past its bound in a cinematic' ($open -and $kept -and $closes -eq 0 -and $exhausted.Count -eq 0 -and $window -and $dropped -eq ($sent - $attackLimit)) `
        "sent=$sent bound=$attackLimit linkOpen=$open peerKept=$kept steamCloses=$closes exhausted=$($exhausted.Count) [$($exhausted -join ' ')] kept=$($attacks.Count) first=$($attacks[0].Ammo) last=$($attacks[-1].Ammo) dropped=$dropped"
    Send-SteamHostFrame $node $peer @('ATK|2|Bow|1|7|9001|INT')
    $after = Receive-List $node 'TryConsumeRemoteAttacks'
    Report 'steam host ATK after the cinematic' ($after.Count -eq 1 -and $after[0].Ammo -eq 9001 -and $after[0].Id -eq 2 -and "$($after[0].Action)" -ceq 'Interrupt') "kept=$($after.Count) id=$($after[0].Id) action=$($after[0].Action)"
    $current.SetValue($null, $null)

    # 12. Steam host: a Steam client keeps moving through the host's cinematic (an animation change every 0.1 s for
    #     2 minutes, 1,200 edges) with a pose every frame.
    $node, $peer = New-SteamHost
    $bridge = $bridgeField.GetValue($node)
    $sink = New-ProbeLogger $node
    $hostFrames = 2 * 60 * $fps
    $hostEdges = 0
    foreach ($frame in 1..$hostFrames) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add("2|$(500 + $frame % 200)|300|1|$level|$frame")
        if ($frame % 6 -eq 0) { $hostEdges++; $lines.Add((Anim-Line 2 $hostEdges)) }
        Send-SteamHostFrame $node $peer $lines.ToArray()
    }
    $peerInbox = $peer.GetType().GetField('Receive', $instance).GetValue($peer)
    $open = Test-InboxOpen $peerInbox
    $exhausted = @(Get-SteamRefusals $sink)
    $closes = Get-SteamCloses $bridge $open
    $kept = Test-SteamPeerKept $node $peer
    $taken = @(foreach ($i in 1..3) { (Take-Frame $node)[2] })
    $newest = Edge-Tag $hostEdges
    Report 'steam host ANIM from a Steam client through a cinematic' ($open -and $kept -and $closes -eq 0 -and $exhausted.Count -eq 0 -and
        $taken[0] -ceq $newest -and $taken[1] -ceq '-' -and $taken[2] -ceq '-') `
        "frames=$hostFrames edges=$hostEdges linkOpen=$open peerKept=$kept steamCloses=$closes exhausted=$($exhausted.Count) [$($exhausted -join ' ')] frames=$($taken -join ',') newest=$newest"
    $current.SetValue($null, $null)

    # 13. Outside a cinematic the consumers run every frame on both Steam roles: each frame delivers exactly its own
    #     PDOWN and ATK, and animation edges keep arrival order, one per frame (two edges in one frame trail by a frame).
    foreach ($role in 'client', 'host') {
        $partner = if ($role -eq 'client') { 1 } else { 2 }
        if ($role -eq 'client') { $node = New-SteamClient; $peer = $null } else { $node, $peer = New-SteamHost }
        $send = if ($role -eq 'client') { { param($l) Send-SteamClientFrame $node $l } } else { { param($l) Send-SteamHostFrame $node $peer $l } }
        $perFrame = @()
        foreach ($i in 1..40) {
            & $send @((Down-Line $partner ([int]($i % 5 -ne 0)) $i), "ATK|$partner|Bow|1|7|$i|ATK")
            $d = Receive-List $node 'TryConsumePlayerDownStates'
            $a = Receive-List $node 'TryConsumeRemoteAttacks'
            $perFrame += "$($d.Count)/$($a.Count)/$(Tag $d[0])/$($a[0].Ammo)"
        }
        $current.SetValue($null, $null)
        if ($role -eq 'client') { $node = New-SteamClient; $peer = $null } else { $node, $peer = New-SteamHost }
        $fifo = [Collections.Generic.Queue[string]]::new()
        $got = [Collections.Generic.List[string]]::new()
        $want = [Collections.Generic.List[string]]::new()
        $edge = 0
        foreach ($frame in 1..90) {
            $lines = [Collections.Generic.List[string]]::new()
            $lines.Add("$partner|$frame|300|1|$level|$frame")
            $count = if ($frame % 7 -eq 0) { 2 } elseif ($frame % 3 -eq 0) { 1 } else { 0 }
            foreach ($k in 1..$count) { if ($count) { $edge++; $lines.Add((Anim-Line $partner $edge)); $fifo.Enqueue((Edge-Tag $edge)) } }
            & $send $lines.ToArray()
            $got.Add((Take-Frame $node)[$partner])
            $want.Add($(if ($fifo.Count) { $fifo.Dequeue() } else { '-' }))
        }
        $expectedFrames = (1..40 | ForEach-Object { "1/1/$([int]($_ % 5 -ne 0)):$(500 + $_)/$_" }) -join ' '
        Report "steam $role ordinary frames unchanged" (($perFrame -join ' ') -ceq $expectedFrames -and ($got -join ' ') -ceq ($want -join ' ')) `
            "frames=$($perFrame.Count)+$($got.Count) first=$($perFrame[0]) last=$($perFrame[-1]) edges=$edge lastEdge=$($got[-1])"
        $current.SetValue($null, $null)
    }
}
catch {
    Write-Host "ERROR fixture: $($_.Exception.GetBaseException().Message)"
    Write-Host $_.ScriptStackTrace
    exit 2
}
if ($script:failed) { Write-Host "CINEMATIC BACKLOG: FAIL ($script:failed)"; exit 1 }
Write-Host 'CINEMATIC BACKLOG: PASS'
exit 0
