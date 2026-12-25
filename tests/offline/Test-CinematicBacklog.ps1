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
# Run in a fresh pwsh 7 process. Only case 16 uses managed Harmony stand-ins. No game, socket or Steam process.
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
    "$PSScriptRoot/fixtures/ReceiveProbeSink.cs", "$PSScriptRoot/fixtures/TcpFixtureStream.cs",
    "$PSScriptRoot/fixtures/CinematicBacklogCost.cs", "$PSScriptRoot/fixtures/PositionClock.cs"
) -References @("$RefDir/Serilog.dll", "$RefDir/0Harmony.dll")
$probe = $support.GetType('ReceiveProbeSink', $true)
$streamType = $support.GetType('TcpFixtureStream', $true)
$costType = $support.GetType('CinematicBacklogCost', $true)
$clock = [Activator]::CreateInstance($support.GetType('PositionClock', $true))
$ms = [long]([Diagnostics.Stopwatch]::Frequency / 1000)
$ackBody = $nodeType.GetMethod('AckAnimation', $instance)
$ackHead = $nodeType.GetMethod('AckHeadAnimation', $instance)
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
# A failed or skipped play leaves its offer unacknowledged. The old DLL has no acks:
# still read its actual sequence so RED exposes the stale or lost frames.
function Take-Frame($node, [switch]$SkipBody, [switch]$SkipHead, [switch]$WithHead) {
    $seen = @{}
    $frames = $null
    if ($node.TryConsumeRemoteSnapshot([ref]$frames)) {
        try {
            foreach ($f in $frames) {
                $seen[$f.Id] = if ($f.HasAnim) { "$($f.Anim)/$($f.AnimQueue)" } else { '-' }
                if ($WithHead) { $seen[$f.Id] += $(if ($f.HasHeadAnim) { "+$($f.HeadAnim)" } else { '+-' }) }
                if ($f.HasAnim -and !$SkipBody -and $ackBody) { $null = $ackBody.Invoke($node,@($f.Id)) }
                if ($f.HasHeadAnim -and !$SkipHead -and $ackHead) { $null = $ackHead.Invoke($node,@($f.Id,$f.HeadAnim)) }
            }
        } finally { [NetNode]::ReleaseConsumedList($frames) }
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

    # 4b. The 300 ms limit of a partner action starts at the reader. An inbox item can wait behind a fence or a
    #     slow frame before the pump decodes it, on either seat and transport.
    foreach ($case in 'TCP client', 'Steam client', 'TCP host', 'Steam host') {
        $peer = $null
        $from = if ($case -match 'host') { 2 } else { 1 }
        switch ($case) {
            'TCP client' { $node = New-Client $false; $nodeType.GetField('ID', $instance).SetValue($node, 2); Use-ProductionQueues $node }
            'Steam client' { $node = New-SteamClient }
            'Steam host' { $node, $peer = New-SteamHost }
            'TCP host' {
                $node = New-TestServer
                $nodeType.GetField('ID', $instance).SetValue($node, 1)
                $nodeType.GetField('_useSteamTransport', $instance).SetValue($node, $false)
                Use-ProductionQueues $node
                $peer = New-TcpPeer $node 2
                $nodeType.GetField('_connectedClientCount', $instance).SetValue($node, 1)
            }
        }
        $read = [Diagnostics.Stopwatch]::GetTimestamp() - 5000 * $ms
        foreach ($i in 1, 2) {
            $action = @('ATK', 'INT')[$i - 1]
            $offer = $dispatch.Invoke($node, @("ATK|$from|Bow|1|7|$i|$action", ($read + $i), $from, $peer))
            $offer.GetAwaiter().GetResult()
        }
        while ($null -ne $apply.Invoke($node, @($false))) {}
        $attacks = Receive-List $node 'TryConsumeRemoteAttacks'
        $receipt = $nodeType.GetNestedType('RemoteAttack').GetProperty('ReceivedAtTicks', $instance)
        $got = @($attacks | ForEach-Object { if ($receipt) { $receipt.GetValue($_) - $read } else { 'missing' } }) -join ','
        Report "$case ATK keeps its reader arrival" ($attacks.Count -eq 2 -and $got -ceq '1,2') "offsets=$got"
        $current.SetValue($null, $null)
    }
    # Part 19 builds the attack it expects from the line alone and compares it with the queued one.
    $attackType = $nodeType.GetNestedType('RemoteAttack')
    $actions = $assembly.GetType('RemoteAttackAction')
    if (!$actions) { $actions = $attackType.GetField('Action').FieldType }
    $make = { [Activator]::CreateInstance($attackType, @(1, 'Bow', 1, 7, 3, [Enum]::Parse($actions, 'Attack'))) }
    $queuedAttack = & $make
    if ($receipt) { $receipt.SetValue($queuedAttack, [long]77) }
    $same = $assembly.GetType('CoopSyncFixes', $true).GetMethod('SameCineAttack', $static)
    Report 'part 19 matches an attack that carries an arrival' ($null -ne $receipt -and $receipt.GetValue($queuedAttack) -eq 77 -and
        $same.Invoke($null, @((& $make), $queuedAttack))) ''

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
    #     PDOWN and ATK. Up to two ANIM edges arrive per frame, sometimes on consecutive frames.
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
        $clock.Ticks = [Diagnostics.Stopwatch]::Frequency
        $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
        $got = [Collections.Generic.List[string]]::new()
        $want = [Collections.Generic.List[string]]::new()
        $edge = 0
        $pending = '-'
        foreach ($frame in 1..90) {
            $clock.Ticks += 16 * $ms
            $lines = [Collections.Generic.List[string]]::new()
            $lines.Add("$partner|$frame|300|1|$level|$frame")
            $count = if ($frame % 7 -eq 0) { 2 } elseif ($frame % 3 -eq 0) { 1 } else { 0 }
            for ($k = 0; $k -lt $count; $k++) { $edge++; $lines.Add((Anim-Line $partner $edge)) }
            & $send $lines.ToArray()
            $got.Add((Take-Frame $node)[$partner])
            # Only roll in this cycle is a one-shot. Its following idle waits one frame.
            if ($count -eq 2 -and $cycle[($edge - 1) % $cycle.Count] -eq 'roll') {
                $want.Add((Edge-Tag ($edge - 1)))
                $pending = Edge-Tag $edge
            } else {
                $want.Add($(if ($count) { Edge-Tag $edge } else { $pending }))
                $pending = '-'
            }
        }
        $expectedFrames = (1..40 | ForEach-Object { "1/1/$([int]($_ % 5 -ne 0)):$(500 + $_)/$_" }) -join ' '
        Report "steam $role ordinary PDOWN/ATK and folded bursts" (($perFrame -join ' ') -ceq $expectedFrames -and ($got -join ' ') -ceq ($want -join ' ')) `
            "frames=$($perFrame.Count)+$($got.Count) first=$($perFrame[0]) last=$($perFrame[-1]) edges=$edge lastEdge=$($got[-1])"
        $current.SetValue($null, $null)

        # 14. Drive the part 19 snapshot through the Steam reader on both seats. Start each
        # case with an empty presentation so a gap is measured from the preceding consume.
        foreach ($case in 'burst','stall','shot then loop','missing shell and head') {
            if ($role -eq 'client') { $node = New-SteamClient; $peer = $null } else { $node, $peer = New-SteamHost }
            $clock.Ticks = [Diagnostics.Stopwatch]::Frequency
            $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
            & $send @("$partner|500|300|1|$level|1")
            $first = (Take-Frame $node)[$partner]
            $clock.Ticks += 16 * $ms
            $got = @(switch ($case) {
                'burst' {
                    & $send @("ANIM|$partner|jumpUp|1|1","ANIM|$partner|land|2|1","ANIM|$partner|walk|3|0")
                    $expected = 'walk/3,-,-'
                    foreach ($i in 1..3) { (Take-Frame $node)[$partner]; $clock.Ticks += 16 * $ms }
                }
                'stall' {
                    & $send @("ANIM|$partner|idle|1|1","ANIM|$partner|walk|2|0")
                    $clock.Ticks += 235 * $ms
                    & $send @("ANIM|$partner|hurt|3|1")
                    $expected = 'walk/2,-,-'
                    foreach ($i in 1..3) { (Take-Frame $node)[$partner]; $clock.Ticks += 16 * $ms }
                }
                'shot then loop' {
                    & $send @("ANIM|$partner|idle|1|1","ANIM|$partner|roll|2|1")
                    $clock.Ticks += 149 * $ms
                    & $send @("ANIM|$partner|run|3|0")
                    $expected = 'roll/2,run/3,run/3,-'
                    (Take-Frame $node)[$partner]
                    $clock.Ticks += 16 * $ms
                    (Take-Frame $node -SkipBody)[$partner]
                    foreach ($i in 1..2) { $clock.Ticks += 16 * $ms; (Take-Frame $node)[$partner] }
                }
                'missing shell and head' {
                    & $send @("ANIM|$partner|walk|7|1","HEADANIM|$partner|idle")
                    $expected = 'walk/7+idle,walk/7+idle,-+idle,-+-'
                    (Take-Frame $node -WithHead -SkipBody -SkipHead)[$partner]
                    $clock.Ticks += 16 * $ms
                    (Take-Frame $node -WithHead -SkipHead)[$partner]
                    foreach ($i in 1..2) { $clock.Ticks += 16 * $ms; (Take-Frame $node -WithHead)[$partner] }
                }
            })
            Report "steam $role cinematic $case" ($first -ceq '-' -and ($got -join ',') -ceq $expected) `
                "initial=$first frames=$($got -join ',') expected=$expected"
            $current.SetValue($null, $null)
        }
    }

    # The fixture has no native display. Check the real part 19 hook in the DLL separately:
    # failed plays must branch over their ack, and attack visuals stay after snapshot poses.
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir 'Mono.Cecil.dll'))
    $image = [Mono.Cecil.ModuleDefinition]::ReadModule($dll)
    try {
        $tick = $image.GetType('CoopSyncFixes').Methods | Where-Object Name -CEQ 'TickCinematicPresentation'
        $calls = @($tick.Body.Instructions | Where-Object {
            $_.Operand -is [Mono.Cecil.MethodReference] -and
            $_.Operand.Name -in 'TryConsumeRemoteSnapshot','PresentationGhost','PlayPresentationSprite','AckAnimation','AckHeadAnimation'
        })
        $order = ($calls | ForEach-Object { $_.Operand.Name }) -join ','
        $expected = 'TryConsumeRemoteSnapshot,PresentationGhost,PlayPresentationSprite,AckAnimation,PlayPresentationSprite,AckHeadAnimation,PresentationGhost,PlayPresentationSprite'
        $guarded = $order -ceq $expected
        if ($guarded) {
            foreach ($play in 2,4) {
                $branch = $calls[$play].Next
                $guarded = $guarded -and ($branch.OpCode.Name -in 'brfalse','brfalse.s') -and
                    $branch.Operand.Offset -gt $calls[$play + 1].Offset
            }
        }
        Report 'part 19 acknowledges successful plays before cinematic attacks (IL)' $guarded "calls=$order"

        # A host with another recipient must validate and forward before asking about its own scene.
        # Without a recipient the context check must precede descriptor access and both Base64 decodes.
        $fix = $image.GetType('CoopSyncFixes')
        $reader = ($fix.Methods | Where-Object Name -CEQ ReadCinematicAttackAnimation).Body.Instructions
        $stages = @($reader | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and
            $_.Operand.Name -in 'CinematicPresentationContext','CineRun','FromBase64String','SendCinematicPeer' } |
            ForEach-Object { $_.Operand.Name }) -join ','
        Report 'cine pair skips payload before relay-only work (IL)' ($stages -ceq
            'CinematicPresentationContext,CineRun,FromBase64String,FromBase64String,SendCinematicPeer,CinematicPresentationContext') "calls=$stages"
        $sender = ($fix.Methods | Where-Object Name -CEQ SendCinematicAttackAnimation).Body.Instructions
        $admission = @($sender | Where-Object { $_.Operand -is [Mono.Cecil.MemberReference] -and
            $_.Operand.Name -in 'CineAttackAnim','IsLocalPlayerDowned','get_IsInKingContext','GetMethod','GetProperty','CineRun','CineEncode' } |
            ForEach-Object { $_.Operand.Name }) -join ','
        Report 'local anim checks attack before downed and king guards (IL)' ($admission -ceq
            'CineAttackAnim,IsLocalPlayerDowned,get_IsInKingContext,CineRun,CineEncode,CineEncode') "calls=$admission"
    } finally { $image.Dispose() }

    # 15. Invoke the real extension prefix on managed peers, with no local Hero. No native game
    # object or Harmony patch is required. The bridge records the final addressed bytes.
    $part = $assembly.GetType('CoopSyncFixes',$true)
    $bind = $part.GetMethod('BindCinePresentation',$static)
    $ready = $null -ne $bind -and $bind.Invoke($null,@($modType,$nodeType))
    Report 'cinematic presentation binds without connecting' $ready ''
    if ($ready) {
        $owners = $part.GetField('CineOwners',$static).GetValue($null)
        $same = $owners.Count -eq 7
        foreach ($name in 'HealFountain','MeetCollector','MeetCollectorIntern','MeetScribe','MeetBlacksmith','MeetSmallBS','TailorDaughterCine') {
            $key = "dc.cine.$name"
            $old = [dc.pr.Game].Assembly.GetType($key,$true).GetProperty('hero',$instance)
            $same = $same -and $owners.ContainsKey($key) -and [object]::Equals($old,$owners[$key])
        }
        Report 'all admitted scenes retain their optional hero owner checks' $same "scenes=$($owners.Count)"
        $runField = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator',$true).GetField('_hostDescriptor',$static)
        $savedRun = $runField.GetValue($null)
        $run = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($runField.FieldType)
        $session = [guid]::NewGuid()
        $runField.FieldType.GetProperty('SessionId').SetValue($run,$session)
        $runField.FieldType.GetProperty('RunId').SetValue($run,[long]14)
        $runField.FieldType.GetProperty('Sequence').SetValue($run,5)
        $prefix = $part.GetMethod('ReadCinematicAttackAnimation',$static)
        $received = $part.GetField('CinePresentationReceived',$static)
        $initial = $received.GetValue($null)
        $cts = [Threading.CancellationTokenSource]::new()
        function Invoke-CineLine([string]$text) {
            $call = @($node,$text,2,'stale',$false)
            $pass = $prefix.Invoke($null,$call)
            Assert-Value (!$pass -and !$call[3] -and $call[4]) 'cinematic prefix must consume extension and clear generic forwarding'
        }
        try {
            $node,$peer = New-SteamHost
            $bridge = $bridgeField.GetValue($node)
            $nodeType.GetField('_cts',$instance).SetValue($node,$cts)
            $modType.GetField('_net',$static).SetValue($null,$node)
            $part.GetField('CineModuleInitialized',$static).SetValue($null,$true)
            $runField.SetValue($null,$run)
            $contexts = $part.GetField('HostConnections',$static).GetValue($null)
            $from = [guid]::NewGuid().ToString('N')
            $to = [guid]::NewGuid().ToString('N')
            $contexts.GetOrCreateValue($peer).Nonce = $from
            $attack = "CSFCINEANIM1|2|$from|$($session.ToString('N'))|14|5|UHJpc29uU3RhcnQ=|YXRr|3|1"
            Invoke-CineLine $attack
            Report 'cine pair counts ordinary valid line without a local scene' ($received.GetValue($null) -eq ($initial+1) -and
                $bridge.Lines.Length -eq 0) "count=$($received.GetValue($null)-$initial)"
            $ascii129 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(('a' * 129)))
            $wide128 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]::new([char]0x4E00,128)))
            $before = $received.GetValue($null)
            foreach ($bad in ($attack+'2'), ($attack+'|extra'), $attack.Replace('YXRr','%%%'),
                    $attack.Replace('YXRr',$ascii129), $attack.Replace('UHJpc29uU3RhcnQ=',$ascii129)) {
                Invoke-CineLine $bad
            }
            Report 'cine pair rejects malformed and 129-character fields before counting' ($received.GetValue($null) -eq $before) `
                "counted=$($received.GetValue($null)-$before)"
            $before = $received.GetValue($null)
            Invoke-CineLine ($attack.Replace('YXRr',$wide128).Replace('UHJpc29uU3RhcnQ=',$wide128))
            Report 'cine pair counts 128 three-byte characters in both fields' ($received.GetValue($null) -eq ($before+1)) `
                "counted=$($received.GetValue($null)-$before)"
            $before = $received.GetValue($null)
            $other = New-TestPeer 303 3
            $nodeType.GetField('_steamClients',$instance).GetValue($node).Add(3,$other)
            Invoke-CineLine $attack
            Report 'cine excludes unbound slot from relay' ($bridge.Lines.Length -eq 0 -and $received.GetValue($null) -eq ($before+1)) ''
            $contexts.GetOrCreateValue($other).Nonce = $to
            foreach ($bad in $attack.Replace($from,$to), $attack.Replace('|14|','|15|'), $attack.Replace('YXRr','%%%'),
                    $attack.Replace('YXRr',$ascii129), ($attack+'|extra'), ($attack+'2')) {
                Invoke-CineLine $bad
            }
            Report 'cine relay rejects wrong peer, run, Base64, length, arity and flag' ($bridge.Lines.Length -eq 0 -and
                $received.GetValue($null) -eq ($before+1)) ''
            Invoke-CineLine ($attack + "`r`n")
            Report 'cine relay targets only the other completed peer outside local scene' ($bridge.Lines.Length -eq 1 -and
                $bridge.Lines[0] -ceq ('303 ' + $attack.Replace($from,$to)) -and $received.GetValue($null) -eq ($before+2)) "writes=$($bridge.Lines.Length)"
        } finally {
            $runField.SetValue($null,$savedRun)
            $modType.GetField('_net',$static).SetValue($null,$null)
            $part.GetField('CineModuleInitialized',$static).SetValue($null,$false)
            $current.SetValue($null,$null)
            $cts.Dispose()
        }
    }

    # 16. Use the actual extension reader, both presenters, and the playout clock. Replace
    # native scene/animation leaves only in this process. No game objects are constructed.
    $tmp = [IO.Directory]::CreateTempSubdirectory('tc-cine-').FullName
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore',
            '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
        $path = "$RefDir/$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$tmp/GameProxy.dll"
    $source = "$tmp/CineTurn.cs"
    @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using dc.pr;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using TwinCells.Presence;

public static class CineTurn
{
    static readonly Type Part = typeof(CoopSyncFixes);
    static readonly List<(bool,string)> rows = new();
    static void Check(bool ok,string name) => rows.Add((ok,name));
    static T Blank<T>() where T:class {
        var obj=(T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    static readonly Game game=Blank<Game>();
    static Level level=Blank<Level>();
    static dc.GameCinematic scene=Blank<dc.GameCinematic>();
    static readonly dc.level.LevelMap map=Blank<dc.level.LevelMap>();
    static readonly dc.String mapName=Blank<dc.String>();
    static readonly HSprite sprite=Blank<HSprite>(),otherSprite=Blank<HSprite>();
    static readonly GhostKing other=Blank<GhostKing>();
    static readonly AnimManager manager=Blank<AnimManager>();
    static readonly dc.hl.types.ArrayObj stack=Blank<dc.hl.types.ArrayObj>();
    static readonly AnimInstance swing=Blank<AnimInstance>(),loop=Blank<AnimInstance>();
    static int facing,prepared,plays,otherFacing,otherPrepared;
    static bool active,accepted,inScene,looping,queued,blocked;
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result=true; return false; }
    static bool Life(ref int __result) { __result=1; return false; }
    static bool Context(ref Game __0,ref Level __1,ref bool __result)
    { __0=game; __1=level; __result=inScene; return false; }
    static bool Cine(ref dc.GameCinematic __result) { __result=scene; return false; }
    static bool GetLevel(ref Level __result) { __result=level; return false; }
    static bool Map(ref dc.level.LevelMap __result) { __result=map; return false; }
    static bool Name(ref dc.String __result) { __result=mapName; return false; }
    static bool Text(ref string __result) { __result="A"; return false; }
    static bool Pointer(object __instance,ref nint __result)
    { __result=RuntimeHelpers.GetHashCode(__instance); return false; }
    static bool Ensure(ref GhostKing __result) { __result=ModEntry.clients[0]!; return false; }
    static bool Turn(object __instance,int __0)
    { if (ReferenceEquals(__instance,other)) otherFacing=__0; else facing=__0; return false; }
    static bool Facing(object __instance,ref int __result)
    { __result=ReferenceEquals(__instance,other) ? otherFacing : facing; return false; }
    static bool Sprite(object __instance,ref HSprite __result)
    { __result=ReferenceEquals(__instance,other) ? otherSprite : sprite; return false; }
    static bool Manager(ref AnimManager __result) { __result=manager; return false; }
    static bool Stack(ref dc.hl.types.ArrayObj __result) { __result=stack; return false; }
    static bool Length(ref int __result) { __result=queued ? 2 : active || looping ? 1 : 0; return false; }
    static bool Item(int __0,ref object __result) { __result=looping && __0==0 ? loop : swing; return false; }
    static bool Play(HSprite __0,bool force,bool? flag,ref bool __result)
    {
        if (force) {
            if (ReferenceEquals(__0,otherSprite)) otherPrepared=otherFacing; else prepared=facing;
            plays++;
        }
        if (accepted) { queued=flag==true && looping; active=force && !queued; looping=!active; }
        __result=accepted;
        return false;
    }
    static long placedAt;
    static bool Place(NetNode net,int id,long now,double rawX,double rawY,double yOffset,bool interpolate)
    {
        placedAt=now;
        net.PresentPosition(id,now,interpolate,rawX,rawY,yOffset,blocked ? static (x,y)=>x==1 : null,
            false,false,out _,out _,out _,false,false,out _);
        return false;
    }
    static void Install()
    {
        var hooks=new Harmony("TwinCells.Offline.CineTurn");
        void Patch(Type t,string name,string prefix) =>
            hooks.Patch(AccessTools.Method(t,name),new HarmonyMethod(typeof(CineTurn),prefix));
        Patch(Part,"CinematicPresentationContext",nameof(Context));
        Patch(Part,"PlayPresentationSprite",nameof(Play));
        Patch(typeof(Game),"get_curCine",nameof(Cine));
        Patch(typeof(Level),"get_map",nameof(Map));
        Patch(typeof(dc.level.LevelMap),"get_id",nameof(Name));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase),"ToString",nameof(Text));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase),"get_HashlinkPointer",nameof(Pointer));
        Patch(typeof(dc.Entity),"get__level",nameof(GetLevel));
        Patch(typeof(dc.Entity),"get_life",nameof(Life));
        Patch(typeof(dc.Entity),"get_destroyed",nameof(Skip));
        Patch(typeof(dc.Entity),"setPosPixel",nameof(Skip));
        Patch(typeof(dc.Entity),"set_dir",nameof(Turn));
        Patch(typeof(dc.Entity),"get_dir",nameof(Facing));
        Patch(typeof(dc.Entity),"get_spr",nameof(Sprite));
        Patch(typeof(HSprite),"get_destroyed",nameof(Skip));
        Patch(typeof(HSprite),"get__animManager",nameof(Manager));
        Patch(typeof(AnimManager),"get_destroyed",nameof(Skip));
        Patch(typeof(AnimManager),"get_stack",nameof(Stack));
        Patch(typeof(dc.hl.types.ArrayBase),"get_length",nameof(Length));
        Patch(typeof(dc.hl.types.ArrayObj),"getDyn",nameof(Item));
        Patch(typeof(dc.h2d.Object),"get_x",nameof(Skip));
        Patch(typeof(dc.h2d.Object),"get_y",nameof(Skip));
        Patch(typeof(GhostHero),"SetLabel",nameof(Skip));
        Patch(typeof(ModEntry),"GetCurrentLevelId",nameof(Text));
        Patch(typeof(ModEntry),"ShouldKeepRemoteKingVisibleInRoom",nameof(Yes));
        Patch(typeof(ModEntry),"EnsureClientKingSlot",nameof(Ensure));
        Patch(typeof(ModEntry),"IsRemoteReviveVisibilityGraceActive",nameof(Skip));
        Patch(typeof(ModEntry),"PlaceMotionSprite",nameof(Place));
    }
    delegate void Present(ref bool claimed);
    delegate bool Read(NetNode net,string line,int? id,ref string? forward,ref bool result);
    public static List<(bool,string)> Run(NetNode net,ModEntry ordinary,string nonce)
    {
        Install();
        var tick=AccessTools.Method(Part,"TickCinematicPresentation").CreateDelegate<Present>();
        var read=AccessTools.Method(Part,"ReadCinematicAttackAnimation").CreateDelegate<Read>();
        var peers=(IDictionary)AccessTools.Field(typeof(NetNode),"_remotes").GetValue(net)!;
        long now=0;
        net.MotionClock=()=>now;
        ModEntry.me=Blank<dc.en.Hero>();
        ModEntry._ghost=Blank<GhostHero>();
        ModEntry.clients[0]=Blank<GhostKing>();
        void Set(object obj,string field,object value) => AccessTools.Field(obj.GetType(),field).SetValue(obj,value);
        long Ms(int n) => Stopwatch.Frequency+n*Stopwatch.Frequency/1000;
        void Pose(int seq,int time,int x,int dir,int id=1) {
            Span<char> stamp=stackalloc char[12];
            int n=PositionHistory.WriteClock(time,stamp);
            net.HandleLine($"{id}|{x}|0|{dir}|A|{seq}|0|0|0|{stamp[..n]}",1,out _);
        }
        void Frame(bool claimed=false) {
            tick(ref claimed);
            if (inScene && !claimed) throw new Exception("unclaimed cinematic frame");
        }
        void Reset(int jitter=40,int latestDir=-1) {
            Frame(true);
            peers.Clear();
            now=Ms(0); Pose(1,0,0,1);
            now=Ms(32+jitter); Pose(2,32,12,latestDir);
            active=looping=queued=blocked=false; accepted=inScene=true; prepared=plays=facing=0;
            ModEntry.InvalidatePresentedDir(0);
            ordinary.ReceiveGhostCoords();
        }
        void Queue(int actor=1,bool expired=false,bool append=false) {
            string? forward=null;
            bool result=false;
            var line=$"CSFCINEANIM1|{actor}|{nonce}|{Guid.Empty:N}|0|0|QQ==|YXRr|-|{(append ? "1" : "-")}";
            if (read(net,line,null,ref forward,ref result) || forward!=null || !result) throw new Exception("cine reader");
            // Do not let cold JIT or scheduling determine the 250 ms boundary.
            var queues=AccessTools.Field(Part,"CineVisualQueues").GetValue(null)!;
            var events=(IList)queues.GetType().GetMethod("GetOrCreateValue")!.Invoke(queues,[net])!;
            if (events.Count!=0) Set(events[events.Count-1]!,"Expires",expired ? -1L : long.MaxValue);
        }
        foreach (int j in new[]{20,40}) {
            Reset(j);
            Check(facing==1,$"J={j} ordinary before attack dir={facing}");
            Queue(); Frame();
            Check(plays==1 && prepared==-1 && facing==-1,$"J={j} attack prepare={prepared} render={facing}");
            bool held=true;
            for (int t=1;t<=8;t++) {
                now=Ms(32+j+t);
                Frame(); held &= facing==-1;
            }
            Check(held && plays==1,$"J={j} no flip on lagged draws dir={facing}");
            for (int t=16;t<=160;t+=8) {
                now=Ms(32+j+t);
                if (t==80) Pose(3,112,24,1); // A later reversal, outside the press window.
                Frame(); held &= facing==-1;
            }
            Check(held && active,$"J={j} whole swing despite reversal dir={facing}");
            active=false; Frame();
            Check(facing==1,$"J={j} completed visual releases to caught-up cursor dir={facing}");

            Reset(j);
            Queue(); Frame();
            active=false; now=Ms(32+j+4); Frame();
            Check(facing==-1,$"J={j} short swing still ahead of cursor dir={facing}");
            now=Ms(112); Pose(3,64,24,1); Frame();
            Check(facing==-1,$"J={j} turn reached before next reversal dir={facing}");
            now=Ms(210); Frame();
            Check(facing==1,$"J={j} no stale hold on next reversal dir={facing}");

            // The visual can start a frame before its owner's turn. POS arrival, sender
            // time and draw time differ. Only arrival relative to the start counts.
            foreach (int after in new[]{16,35,80}) {
                Reset(j,1);
                Queue(); Frame();
                bool started=plays==1 && prepared==1 && facing==1;
                now=Ms(32+j+after); Pose(3,64,24,-1);
                if (after==35) now=Ms(32+j+64); // Draw after the window, receipt inside it.
                Frame();
                int expected=after==80 ? 1 : -1;
                Check(started && active && facing==expected,$"J={j} POS +{after}ms prepare={prepared} render={facing}");
                bool stable=true;
                for (int t=80;t<=176;t+=8) {
                    now=Ms(32+j+t);
                    if (t==80 && after<80) Pose(4,112,36,1); // Correction must not restart the window.
                    Frame(); stable &= facing==expected;
                }
                Check(stable && active && plays==1,$"J={j} POS +{after}ms holds without replay dir={facing}");
                active=false; Frame();
                Check(facing==-expected,$"J={j} POS +{after}ms releases to cursor dir={facing}");
            }

            // One long frame can drain the turn together with its next confirmation.
            foreach (int after in new[]{45,60}) {
                Reset(j,1);
                Queue(); Frame();
                now=Ms(32+j+after); Pose(3,32+after,24,-1);
                now=Ms(32+j+78); Pose(4,110,36,-1);
                now=Ms(32+j+83); Frame();
                Check(active && plays==1 && facing==(after==45 ? -1 : 1),$"J={j} turn +{after}ms confirmed +78ms in one draw dir={facing}");
            }

            // A blocked line can hold back a turn that the reader took before the visual started.
            Reset(j,1);
            now=Ms(130+j); Queue(); Frame();
            bool unturned=plays==1 && prepared==1 && facing==1;
            now=Ms(65+j); Pose(3,65,24,-1);
            now=Ms(98+j); Pose(4,98,36,-1);
            now=Ms(147+j); Frame();
            Check(unturned && active && plays==1 && facing==-1,$"J={j} turn received 65ms before the start dir={facing}");

            Reset(j,1);
            Queue(); Frame();
            now=Ms(32+j+35); Pose(3,67,24,-1); Frame();
            active=false; now=Ms(32+j+36); Frame();
            Check(facing==-1,$"J={j} short swing bridges to corrected turn sample dir={facing}");

            Reset(j);
            Queue(); Frame();
            active=false; now=Ms(32+j+6); Pose(3,48,24,1); Frame();
            Check(facing==-1,$"J={j} completed visual cannot rebind while waiting for cursor dir={facing}");
        }

        Reset();
        Queue(); Frame();
        bool turned=facing==-1;
        ordinary.ReceiveGhostCoords(); // The original runs BEFORE the postfix sees claimed=true.
        Check(turned && facing==1,"first ordinary frame restores cached +1");
        Frame(true); Frame();
        Check(active && facing==1,"return to cine after ordinary clears old hold");
        Queue(); Frame();
        inScene=false; Frame(); inScene=true; Frame();
        Check(active && facing==1,"context exit clears hold even without ordinary frame");

        foreach (var cut in new[]{"level","scene","world","segment","slot","actor"}) {
            Reset();
            Queue(); Frame();
            switch (cut) {
                case "level": level=Blank<Level>(); break;
                case "scene": scene=Blank<dc.GameCinematic>(); break;
                case "world": net.CutPositionHistory(); now=Ms(80); Pose(3,48,24,1); break;
                case "segment": Set(peers[1]!,"PositionSegment",1L); break;
                case "slot": Set(peers[1]!,"PositionSlotBase",1L); break;
                case "actor": peers.Clear(); now=Ms(90); Pose(1,0,0,1); break;
            }
            Frame();
            Check(active && facing==1,$"live visual retired on {cut} dir={facing}");
        }
        Reset(); accepted=false; Queue(); Frame();
        Check(prepared==-1 && facing==1,"failed prepare restores snapshot");
        Frame(); Check(facing==1,"failed prepare leaves no hold");
        Reset(); Queue(expired:true); Frame();
        Check(plays==0 && facing==1,"expired event cannot turn");
        Reset(); Queue(); scene=Blank<dc.GameCinematic>(); Frame();
        Check(plays==0 && facing==1,"old scene cannot turn");
        Reset(); Queue(); Set(peers[1]!,"PositionSlotBase",1L); Frame();
        Check(plays==0 && facing==1,"queued attack cannot follow slot reuse");
        Reset(); Queue(); Set(peers[1]!,"HasRoom",true); Set(peers[1]!,"RoomLevelId","A"); Set(peers[1]!,"RoomId",1);
        Frame(); Check(plays==0 && facing==1,"other branch cannot turn");
        Reset(); ModEntry.clients[1]=other; ModEntry.clientIds[1]=3;
        now=Ms(0); Pose(1,0,0,1,3); now=Ms(72); Pose(2,32,12,-1,3);
        Queue(3); Frame();
        Check(plays==1 && otherPrepared==-1 && otherFacing==-1 && facing==1,
            $"actor 3 plays without turning actor 1 dirs={otherPrepared}/{otherFacing}/{facing}");
        Reset(); Queue(); ModEntry.clientIds[0]=3; Frame();
        Check(plays==0 && facing==1,"slot no longer belongs to sender");
        Reset(); Queue(); Pose(3,48,24,0); Frame();
        Check(plays==1 && prepared==0 && facing==0,"read latest direction including zero at prepare");
        Reset(); Queue(); Frame();
        now=Ms(88); Pose(3,48,24,1);
        net.HandleLine("ANIM|1|run||",1,out _);
        now=Ms(250); Frame();
        Check(looping && facing==1,$"replacement loop releases on its first draw dir={facing}");
        Frame();
        Check(looping && facing==1,"nonempty stack without the attack cannot hold facing");

        // A queued-only play must not steal the visible animation's facing.
        Reset(); looping=true; Queue(append:true); Frame();
        Check(queued && prepared==-1 && facing==1,"queued behind an existing loop does not turn it");

        // A solid can land the presentation at the endpoint after the snapshot
        // preview. Release a finished swing against that actual placement.
        Reset(); peers.Clear(); now=Ms(0); Pose(1,0,18,1);
        now=Ms(72); Pose(2,32,60,-1); Queue(); Frame();
        active=false; now=Ms(88); Pose(3,48,60,-1); blocked=true; Frame();
        var history=(PositionHistory)AccessTools.Field(peers[1]!.GetType(),"History").GetValue(peers[1])!;
        Check(history.Count==1 && facing==-1,$"blocked placement releases at endpoint count={history.Count} dir={facing}");

        // A frozen visual lease keeps the attack instance in front, but nothing advances it.
        var leases=(IDictionary)AccessTools.Field(Part,"CineVisualBySprite").GetValue(null)!;
        var lease=RuntimeHelpers.GetUninitializedObject(AccessTools.Inner(Part,"CineVisualLease"));
        Reset(40,1); Queue(); Frame();
        now=Ms(172); Pose(3,132,24,-1); // The partner walks away, long after the press.
        now=Ms(320);
        leases.Add(sprite.HashlinkPointer,lease);
        try {
            Frame();
            Check(active && facing==1,$"live lease holds the swing dir={facing}");
            Set(lease,"Frozen",true); Frame();
            Check(active && facing==-1,$"frozen lease releases to the partner dir={facing}");
        } finally { leases.Clear(); }

        Reset(40,1); Queue(); Frame();
        now=Ms(172); Pose(3,132,24,-1);
        now=Ms(72+1000); Frame();
        bool longest=active && facing==1;
        now++; Frame();
        Check(longest && active && facing==-1,$"no swing holds longer than one second dir={facing}");

        // Both presenters draw on the Boot stamp while TC_PRESENCE_FRAME_CLOCK keeps one.
        // The body edge is exactly 150 ms old on that clock and older on the live one.
        var frameTicks=AccessTools.Property(typeof(ModEntry),"FrameTicks");
        Reset(); net.HandleLine("ANIM|1|run||",1,out _);
        try {
            frameTicks.SetValue(null,Ms(222)); now=Ms(224); Frame();
            Check(placedAt==Ms(222) && !looping,$"scene draws and folds on the Boot stamp loop={looping}");
            frameTicks.SetValue(null,Ms(223)); Frame();
            Check(placedAt==Ms(223) && looping,$"the edge plays on the next Boot stamp loop={looping}");
        } finally { frameTicks.SetValue(null,null); }
        Frame();
        Check(placedAt==now,"scene falls back to the live clock");

        Reset(); Queue(); Frame();
        now=Ms(152); Pose(3,112,24,1); now=Ms(200);
        for (int i=0;i<512;i++) Frame();
        long before=GC.GetAllocatedBytesForCurrentThread();
        for (int i=0;i<4096;i++) Frame();
        long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
        Check(bytes==0 && active && facing==-1,$"4096 held draws bytes={bytes}");
        return rows;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $assembly.Location + "$tmp/GameProxy.dll") -AsPartsFixture
    $view = New-SteamClient
    Receive-Wire $view $true 'RESTART|baseline|0|0|0'
    $entry = New-Mod $view
    $cts = [Threading.CancellationTokenSource]::new()
    $nodeType.GetField('_cts',$instance).SetValue($view,$cts)
    $remoteRun = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator',$true).GetField('_remoteDescriptor',$static)
    $remoteRun.SetValue($null,[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($remoteRun.FieldType))
    $nonce = [guid]::NewGuid().ToString('N')
    $part.GetField('CineHandshakes',$static).GetValue($null).GetOrCreateValue($view).WelcomeAccepted = $true
    $part.GetField('ClientConnections',$static).GetValue($null).GetOrCreateValue($view).Nonce = $nonce
    $part.GetField('CineModuleInitialized',$static).SetValue($null,$true)
    $part.GetField('CineBranchApiLooked',$static).SetValue($null,$true)
    try {
        foreach ($row in $fixture.GetType('CineTurn',$true)::Run($view,$entry,$nonce)) {
            Report "cine turn $($row.Item2)" $row.Item1 ''
        }
    } finally { $cts.Dispose() }
}
catch {
    Write-Host "ERROR fixture: $($_.Exception.GetBaseException().Message)"
    Write-Host $_.ScriptStackTrace
    exit 2
}
if ($script:failed) { Write-Host "CINEMATIC BACKLOG: FAIL ($script:failed)"; exit 1 }
Write-Host 'CINEMATIC BACKLOG: PASS'
exit 0
