# Crash fix 2, ANIM. A partner keeps moving while this player sits in a cinematic that no presenter claims.
# Each actor's animation edges wait in its RemotePlayerState queue until TryConsumeRemoteSnapshot takes one per
# frame. The game calls it from ReceiveGhostCoords through PresentRemotePresence, which returns early unless
# curCine == null (ModEntry.IsHeroRuntimeReadyForCoop), so the queue only grows for the whole cinematic.
# The fixture frames every line through the built DLL's own transport admission (DispatchReceivedLine or the
# TCP reader) and main-thread drain (RunOneReceive -> HandleLine) once per 60 Hz frame, keeps the consumer
# parked for the cinematic, and then runs it once per frame as ReceiveGhostCoords does. The link must stay up,
# the ghost must get the partner's current animation first, reliable lines must stay lossless and ordinary
# frames must not change. Run in a fresh pwsh 7 process. No game, hero, socket or Harmony patch is involved.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir,
    # Length of the parked window. An animation change every 0.25 s passes the 1,024-edge bound after 4 min 16 s.
    [int]$Minutes = 5
)
$env:DCCM_OverridePath_CORE_ROOT = Join-Path ([IO.Path]::GetTempPath()) "twincells-anim-$PID"
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$support = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @(
    "$PSScriptRoot/fixtures/ReceiveProbeSink.cs", "$PSScriptRoot/fixtures/TcpFixtureStream.cs"
) -References @("$RefDir/Serilog.dll", "$RefDir/0Harmony.dll")
$probe = $support.GetType('ReceiveProbeSink', $true)
$streamType = $support.GetType('TcpFixtureStream', $true)
$dispatch = $nodeType.GetMethod('DispatchReceivedLine', $instance)
$apply = $nodeType.GetMethod('RunOneReceive', $instance)
$interactionLimit = [int]$nodeType.GetField('PendingInteractionLimit', $static).GetRawConstantValue()
$stateType = $nodeType.GetNestedType('RemotePlayerState', [Reflection.BindingFlags]::NonPublic)
$animLimit = [int]$stateType.GetField('MaxAnimationItems', $static).GetRawConstantValue()
$level = 'PrisonStart'
$fps = 60
# The hero's AnimManager.play hook sends an edge only when the group, queue or flag changes (SendHeroAnim).
$cycle = @('run', 'jumpUp', 'jumpDown', 'land', 'run', 'roll', 'idle', 'crouch')
$script:failed = 0

function Use-ProductionQueues($node) {
    # New-Client sizes every decoded queue at 128. Restore the shipped bound of the reliable queue under test.
    $field = $nodeType.GetField('_pendingInterDoorEvents', $instance)
    $field.SetValue($node, $field.FieldType.GetConstructor($instance, $null, [type[]]@([int]), $null).Invoke(@($interactionLimit)))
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
function Report([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) { Write-Host "PASS $name $detail" } else { Write-Host "FAIL $name $detail"; $script:failed++ }
}
function Anim-Line([int]$actor, [int]$edge) {
    # The queue field carries the edge number so the fixture can tell edges apart; the flag is set, cleared or absent.
    $flag = @('1', '0', '')[$edge % 3]
    "ANIM|$actor|$($cycle[$edge % $cycle.Count])|$edge|$flag"
}
function Edge-Tag([int]$edge) { "$($cycle[$edge % $cycle.Count])/$edge" }
# One game frame on a client: the transport frames this frame's lines from the host, then the main-thread pump drains.
function Send-ClientFrame($node, [string[]]$lines) {
    foreach ($line in $lines) {
        $offer = $dispatch.Invoke($node, @($line, [Diagnostics.Stopwatch]::GetTimestamp(), 1, $null))
        $offer.GetAwaiter().GetResult()
    }
    while ($null -ne $apply.Invoke($node, @($false))) {}
}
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
# One game frame on the host: the client's lines of this frame are read from its TCP stream, then the pump drains.
function Send-HostFrame($node, $peer, [int]$id, [string[]]$lines) {
    $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(3))
    $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes(($lines -join "`n") + "`n"))
    try {
        $task = $tcpReader.Invoke($node, @($stream, $id, $peer, $cancel.Token))
        $task.WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult() | Out-Null
    } finally { $stream.Dispose(); $cancel.Dispose() }
    while ($null -ne $apply.Invoke($node, @($false))) {}
}

$dll = Join-Path $Build 'mod/TwinCells/TwinCells.dll'
$manifest = Get-Content -Raw -LiteralPath (Join-Path $Build 'build.json') | ConvertFrom-Json
$hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
Assert-Value ($hash -eq $manifest.outputs.'mod/TwinCells/TwinCells.dll'.sha256) 'DLL hash differs from build.json'
Write-Host "BUILD commit=$($manifest.commit) dirty=$($manifest.dirty) sha256=$hash limits anim=$animLimit interaction=$interactionLimit minutes=$Minutes"

try {
    # 1. Client: the host runs, jumps and rolls (an animation change every 0.25 s) for the whole cinematic, and a
    #    second client (actor 3, relayed by the host) changes its animation every 20 s. The host's pose arrives
    #    every frame, actor 3's at 10 Hz, and a reliable INTERDOOR every 10 s.
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    Use-ProductionQueues $node
    $sink = New-ProbeLogger $node
    $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
    $frames = $Minutes * 60 * $fps
    $edges = 0; $edges3 = 0; $doors = 0
    $timer = [Diagnostics.Stopwatch]::StartNew()
    foreach ($frame in 1..$frames) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add("1|$(500 + $frame % 400)|300|1|$level|$frame")
        if ($frame % 6 -eq 0) { $lines.Add("3|$(800 - $frame % 300)|300|-1|$level|$frame") }
        if ($frame % 15 -eq 0) { $edges++; $lines.Add((Anim-Line 1 $edges)) }
        if ($frame % 1200 -eq 600) { $edges3++; $lines.Add((Anim-Line 3 $edges3)) }
        if ($frame % 600 -eq 0) { $doors++; $lines.Add("INTERDOOR|1|$doors|20|open|0|$level") }
        Send-ClientFrame $node $lines.ToArray()
    }
    $parked = [Math]::Round($timer.Elapsed.TotalSeconds, 1)
    $open = Test-InboxOpen $inbox
    $exhausted = @(Get-Exhausted $sink)
    $doorEvents = Receive-List $node 'TryConsumeInterDoorEvents'
    $doorOrder = ($doorEvents | ForEach-Object { [int]$_.X }) -join ','
    $expectedDoors = (1..$doors) -join ','
    # The cinematic ends: ReceiveGhostCoords runs every frame again while the host keeps moving and stands still.
    $after = @(foreach ($i in 1..($edges3 + 2)) {
        Send-ClientFrame $node @("1|900|300|1|$level|$($frames + $i)")
        Take-Frame $node
    })
    $first1 = $after[0][1]
    $later1 = @($after | Select-Object -Skip 1 | ForEach-Object { $_[1] })
    $actor3 = @($after | ForEach-Object { $_[3] } | Where-Object { $_ -ne '-' }) -join ','
    $expected3 = @(1..$edges3 | ForEach-Object { Edge-Tag $_ }) -join ','
    $newest = Edge-Tag $edges
    Report 'client ANIM through a long cinematic' ($open -and $exhausted.Count -eq 0 -and $first1 -ceq $newest -and
        @($later1 | Where-Object { $_ -ne '-' }).Count -eq 0) `
        "minutes=$Minutes frames=$frames edges=$edges bound=$animLimit linkOpen=$open exhausted=$($exhausted.Count) [$($exhausted -join ' ')] firstFrame=$first1 newest=$newest staleAfter=$(@($later1 | Where-Object { $_ -ne '-' }).Count) seconds=$parked"
    Report 'client second actor keeps its own edges in order' ($actor3 -ceq $expected3) "edges=$edges3 delivered=$actor3"
    Report 'client reliable INTERDOOR lossless beside ANIM' ($doorOrder -ceq $expectedDoors) "doors=$($doorEvents.Count)/$doors order=$doorOrder"
    # After the cinematic, a new animation is presented on the next frame and nothing older follows it.
    Send-ClientFrame $node @("1|901|300|1|$level|$($frames + 100)", 'ANIM|1|idle|9001|')
    $next = Take-Frame $node
    Send-ClientFrame $node @("1|902|300|1|$level|$($frames + 101)")
    $quiet = Take-Frame $node
    Report 'client ANIM after the cinematic' ($next[1] -ceq 'idle/9001' -and $quiet[1] -ceq '-') "next=$($next[1]) following=$($quiet[1])"
    $current.SetValue($null, $null)

    # 2. Host: a TCP client fights through the host's cinematic (an animation change every 0.1 s for 2 minutes).
    $node = New-TestServer
    $nodeType.GetField('ID', $instance).SetValue($node, 1)
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($node, $false)
    $sink = New-ProbeLogger $node
    $peer = New-TcpPeer $node 2
    $nodeType.GetField('_connectedClientCount', $instance).SetValue($node, 1)
    $hostFrames = 2 * 60 * $fps
    $hostEdges = 0
    foreach ($frame in 1..$hostFrames) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add("2|$(500 + $frame % 200)|300|1|$level|$frame")
        if ($frame % 6 -eq 0) { $hostEdges++; $lines.Add((Anim-Line 2 $hostEdges)) }
        Send-HostFrame $node $peer 2 $lines.ToArray()
    }
    $peerInbox = $peer.GetType().GetField('Receive', $instance).GetValue($peer)
    $open = Test-InboxOpen $peerInbox
    $exhausted = @(Get-Exhausted $sink)
    $connected = $nodeType.GetField('_clients', $instance).GetValue($node).ContainsKey(2) -and
        !$peer.GetType().GetProperty('Refused', $instance).GetValue($peer)
    $taken = @(foreach ($i in 1..3) { (Take-Frame $node)[2] })
    $newest = Edge-Tag $hostEdges
    Report 'host ANIM from a TCP client through a cinematic' ($open -and $connected -and $exhausted.Count -eq 0 -and
        $taken[0] -ceq $newest -and $taken[1] -ceq '-' -and $taken[2] -ceq '-') `
        "frames=$hostFrames edges=$hostEdges linkOpen=$open peerKept=$connected exhausted=$($exhausted.Count) [$($exhausted -join ' ')] frames=$($taken -join ',') newest=$newest"
    $current.SetValue($null, $null)

    # 3. Outside a cinematic the consumer runs every frame: edges keep arrival order, one per frame, also when two
    #    edges of one actor arrive in the same frame (the queue then trails by a frame, as before).
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    $fifo = [Collections.Generic.Queue[string]]::new()
    $got = [Collections.Generic.List[string]]::new()
    $want = [Collections.Generic.List[string]]::new()
    $edge = 0
    foreach ($frame in 1..90) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add("1|$frame|300|1|$level|$frame")
        $count = if ($frame % 7 -eq 0) { 2 } elseif ($frame % 3 -eq 0) { 1 } else { 0 }
        foreach ($k in 1..$count) { if ($count) { $edge++; $lines.Add((Anim-Line 1 $edge)); $fifo.Enqueue((Edge-Tag $edge)) } }
        Send-ClientFrame $node $lines.ToArray()
        $got.Add((Take-Frame $node)[1])
        $want.Add($(if ($fifo.Count) { $fifo.Dequeue() } else { '-' }))
    }
    Report 'ordinary frames unchanged' (($got -join ' ') -ceq ($want -join ' ')) "frames=$($got.Count) edges=$edge last=$($got[-1])"
    $current.SetValue($null, $null)
}
catch {
    Write-Host "ERROR fixture: $($_.Exception.GetBaseException().Message)"
    Write-Host $_.ScriptStackTrace
    exit 2
}
if ($script:failed) { Write-Host "ANIM BACKLOG: FAIL ($script:failed)"; exit 1 }
Write-Host 'ANIM BACKLOG: PASS'
exit 0
