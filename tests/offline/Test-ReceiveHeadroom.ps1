[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$support = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @(
    "$PSScriptRoot/fixtures/ReceiveProbeSink.cs", "$PSScriptRoot/fixtures/PositionClock.cs"
) -References @("$RefDir/Serilog.dll","$RefDir/0Harmony.dll")
$probe = $support.GetType('ReceiveProbeSink')
$clock = [Activator]::CreateInstance($support.GetType('PositionClock', $true))
$ack = $nodeType.GetMethod('AckAnimation', $instance)
$apply = $nodeType.GetMethod('RunOneReceive', $instance)
$reset = $syncType.GetMethod('ResetTransientNetworkState', $static)
$failed = 0

function Check([string]$name, [scriptblock]$test) {
    $sink = [Activator]::CreateInstance($probe)
    $logger = ([Serilog.LoggerConfiguration]::new()).WriteTo.Sink($sink).CreateLogger()
    $null = $reset.Invoke($null,$null)
    $node = New-Client $steam
    $nodeType.GetField('_log',$instance).SetValue($node,$logger)
    try {
        Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
        $detail = & $test
        Write-Host "PASS $adapter $name $detail"
    } catch {
        Write-Host "FAIL $adapter $name $($_.Exception.GetBaseException().Message)"
        $script:failed++
    } finally {
        $current.SetValue($null,$null)
        $logger.Dispose()
    }
}
function Feed([string[]]$lines) {
    $probe::Feed($node,$steam,($lines -join [char]10) + [char]10,$null,1)
}
function Drain {
    while ($apply.Invoke($node,@($false))) {}
}
function Commit-HeadroomPair {
    $machine = $restartField.GetValue($node)
    $now = [Environment]::TickCount64
    foreach ($step in @(
        @{ Name='StartLoading'; Args=@(1L,$now) }
        @{ Name='RecordSeed'; Args=@(1L,2L,$now) }
        @{ Name='RecordGraph'; Args=@(1L,3L,$now) }
        @{ Name='TryCommit'; Args=@(1L,$true,$now) }
    )) {
        Assert-Value ($machine.GetType().GetMethod($step.Name,$instance).Invoke($machine,$step.Args)) $step.Name
    }
    $nodeType.GetMethod('ClearRestartPending',$instance).Invoke($node,$null)
}
function Expect-AnimLimit([string]$reason, [int]$actor, [int]$records, [int]$bytes, [int]$chars) {
    $logs = @($sink.Lines.ToArray() | Where-Object { $_ -match 'exhausted kind=ANIM ' })
    $expected = "pendingRecords=$records action=disconnect reason=$reason actor=$actor pendingNameBytes=$bytes incomingNameChars=$chars"
    if ($logs.Count -eq 0) {
        $name = $q = $g = $null
        $retained = $nameBytes = 0
        while ($node.TryGetRemoteAnim([ref]$name,[ref]$q,[ref]$g)) {
            $retained++
            $nameBytes += 2 * $name.Length
        }
        throw "no rejection for $reason; consumer received $retained edges / $nameBytes decoded name bytes"
    }
    Assert-Value ($logs.Count -eq 1 -and $logs[0].EndsWith($expected)) "expected '$expected', observed $($logs.Count) [$logs]"
    $inbox = $nodeType.GetProperty('ClientReceive',$instance).GetValue($node)
    Assert-Value (!$inbox.GetType().GetMethod('BeginRead',$instance).Invoke($inbox,$null)) 'the affected inbox still accepts work after a logged rejection'
    $logs[0]
}
# Budget probes inspect up to 1024 tuples. Their wall time must not simulate a parked presenter.
function Use-AnimClock {
    $clock.Ticks = [Diagnostics.Stopwatch]::Frequency
    $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
}
# Compare the decoder to canonical ANIM lines before either consumer folds the actor's queue.
# With no arguments this checks that the first read released both budgets and ended overflow.
function Expect-AnimQueue([string[]]$expected = @(), [int]$actor = 1, [switch]$Folded) {
    $state = $nodeType.GetField('_remotes',$instance).GetValue($node)[$actor]
    $queue = $state.GetType().GetField('_animations',$instance).GetValue($state)
    $bytes = $state.GetType().GetField('_animationNameBytes',$instance).GetValue($state)
    $parked = $state.GetType().GetField('_animationsFolded',$instance).GetValue($state)
    Assert-Value ($queue.Count -eq $expected.Count -and $parked -eq $Folded.IsPresent) `
        "actor $actor decoded $($queue.Count) edges folded=$parked, expected $($expected.Count) folded=$Folded"
    $i = $size = 0
    foreach ($edge in $queue) {
        $flag = if ($null -ne $edge.Item3) { [int]$edge.Item3 }
        $actual = "ANIM|$actor|$($edge.Item1)|$($edge.Item2)|$flag"
        Assert-Value ($actual -ceq $expected[$i]) "decoded [$i] $actual, expected $($expected[$i])"
        $size += 2 * $edge.Item1.Length
        $i++
    }
    Assert-Value ($bytes -eq $size) "actor $actor charged $bytes name bytes, expected $size"
}
# The direct getter completes presentation internally. Overflow must leave the link open.
function Expect-AnimFold([string]$expected, [int]$queue, $flag = $true) {
    $exhausted = @($sink.Lines.ToArray() -match 'exhausted kind=')
    Assert-Value ($exhausted.Count -eq 0) "a full animation queue disconnected [$exhausted]"
    $inbox = $nodeType.GetProperty('ClientReceive',$instance).GetValue($node)
    Assert-Value ($inbox.GetType().GetMethod('BeginRead',$instance).Invoke($inbox,$null)) 'the inbox stopped accepting work at the animation bound'
    $null = $inbox.GetType().GetMethod('EndRead',$instance).Invoke($inbox,$null)
    $name = $q = $g = $null
    Assert-Value ($node.TryGetRemoteAnim([ref]$name,[ref]$q,[ref]$g) -and $name -ceq $expected -and
        $q -eq $queue -and [object]::Equals($g,$flag)) "primary got $name/$q/$g, expected $expected/$queue/$flag"
    Expect-AnimQueue
    Assert-Value (!$node.TryGetRemoteAnim([ref]$name,[ref]$q,[ref]$g)) 'stale edge after primary fold'
    "kept $expected/$queue"
}
function Expect-SnapshotAnim([int]$queue, [string]$name, [switch]$SkipAck) {
    $frames = $null
    Assert-Value ($node.TryConsumeRemoteSnapshot([ref]$frames)) 'missing positioned actor'
    try {
        $frame = $frames[0]
        Assert-Value ($frames.Count -eq 1 -and $frame.Id -eq 1) 'wrong positioned actor'
        Expect-AnimQueue
        if ($name) {
            Assert-Value ($frame.HasAnim -and $frame.Anim -ceq $name -and $frame.AnimQueue -eq $queue -and $frame.AnimG) `
                "snapshot got $($frame.Anim)/$($frame.AnimQueue)/$($frame.AnimG), expected $name/$queue/True"
            if (!$SkipAck) { $null = $ack.Invoke($node,@($frame.Id)) }
        } else {
            Assert-Value (!$frame.HasAnim) "unexpected animation $($frame.Anim)/$($frame.AnimQueue)"
        }
    } finally { [NetNode]::ReleaseConsumedList($frames) }
}

$longName = 'a' * 256
$byteBatch = @(foreach ($i in 1..128) { "ANIM|1|$longName|$i|1" })
$oldDoor = 'INTERDOOR|1|10|20|open|0|PrisonStart'
$begin = 'RESTART|begin|1|43|0|0'
$seed = 'LSEED|PrisonStart|2|17|1'
$graph = 'LGRAPH|R|1|3|{"LevelId":"PrisonStart","Seq":3,"PostGraphRandSeed":23,"Nodes":[{"Uid":"root"}]}'
$pump = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump').GetMethod('ProcessNetworkFrame',$static)
$perf = $assembly.GetType('TwinCells.Diagnostics.PerfCounters').GetMethod('TryFlush',$static)
$lines = [Collections.Generic.List[string]]::new()
$write = $lines.GetType().GetMethod('Add').CreateDelegate([Action[string]],$lines)
$window = [Diagnostics.Stopwatch]::GetTimestamp()
function Read-HeadroomWindow {
    $lines.Clear()
    $script:window += 5 * [Diagnostics.Stopwatch]::Frequency
    $perf.Invoke($null,@($write,'Client',$script:window))
    $lines | Where-Object { $_ -like '* g=RX *' }
}
foreach ($steam in $false,$true) {
    $adapter = if ($steam) { 'steam' } else { 'tcp' }
    Check '2 ms last callback is only an overrun' {
        $null = Read-HeadroomWindow
        $pending = $nodeType.GetField('LootEffectsPending',$instance)
        $pending.SetValue($node,[Func[bool]]{ [Threading.Thread]::Sleep(2); $false })
        Feed @('EXITCOMMIT|fixture')
        $count = $pump.Invoke($null,$null)
        $rx = Read-HeadroomWindow
        $drain = $pump.DeclaringType.GetField('NetworkDrain',$static).GetValue($null)
        Assert-Value ($count -eq 1 -and (Read-Property $drain 'HitCap') -and
            $rx -like '*rxbacklog=0 rxbacklogMax=1 rxcap=0 rxfence=0 *') "last callback count=$count [$rx]"
        $rx
    }
    Check 'bounded drain counters' {
        $null = Read-HeadroomWindow
        Feed (@('ATK|1|sword') * 65)
        $count = $pump.Invoke($null,$null)
        $rx = Read-HeadroomWindow
        Assert-Value ($count -ge 1 -and $count -le 64 -and $rx -like "*rxbacklog=$(65-$count) rxbacklogMax=65 rxcap=1 rxfence=0 *") "cap count=$count [$rx]"
        Drain
        $rx
    }
    Check 'fence stops and completed holds' {
        $null = Read-HeadroomWindow
        $pending = $nodeType.GetField('LootEffectsPending',$instance)
        $pending.SetValue($node,[Func[bool]]{ $true })
        Feed @('EXITCOMMIT|fixture','ATK|1|sword')
        Assert-Value ($pump.Invoke($null,$null) -eq 0) 'pending effect did not hold the exit'
        [Threading.Thread]::Sleep(2)
        $pending.SetValue($node,[Func[bool]]{ $false })
        Assert-Value ($apply.Invoke($node,@($false)) -ceq 'EXITCOMMIT|fixture') 'exit was overtaken'
        Assert-Value ($apply.Invoke($node,@($false)) -ceq 'ATK|1|sword') 'tail was lost'
        $rx = Read-HeadroomWindow
        Assert-Value ($rx -like '*rxbacklog=0 rxbacklogMax=2 rxcap=0 rxfence=1 rxfenceLeft=2 rxfenceLeftMax=2 *' -and
            $rx -match 'rxfencemsMax=[1-9]') "fence metrics [$rx]"
        $rx
    }
    Check 'fence removal with a queued head' {
        $null = Read-HeadroomWindow
        $pending = $nodeType.GetField('LootEffectsPending',$instance)
        $pending.SetValue($node,[Func[bool]]{ $true })
        Feed @('EXITCOMMIT|fixture')
        Assert-Value ($pump.Invoke($null,$null) -eq 0) 'expected a blocked exit'
        $pending.SetValue($node,$null)
        Assert-Value ($apply.Invoke($node,@($false)) -ceq 'EXITCOMMIT|fixture') 'disabling loot lost the head'
        $rx = Read-HeadroomWindow
        Assert-Value ($rx -match 'rxfence=1 .*rxfencemsP50=(?!0 )') "hold did not close on direct dequeue [$rx]"
        $rx
    }
    Check 'one-shot name length' {
        Feed @("ANIM|1|$($longName)a|0|1")
        Drain
        Expect-AnimLimit 'name-length' 1 0 0 257
    }
    Check 'one-shot empty name' {
        Feed @('ANIM|1||0|1')
        Drain
        Expect-AnimLimit 'name-length' 1 0 0 0
    }
    Check 'one-shot actor range' {
        Feed @('ANIM|5|roll|1|1')
        Drain
        Expect-AnimLimit 'actor-id' 5 0 0 4
    }
    Check 'one-shot decoded byte cap folds' {
        Use-AnimClock
        # Past the byte budget the backlog folds; while the consumer stays parked each edge replaces the fold.
        Feed ($byteBatch + 'ANIM|1|x|129|1' + 'ANIM|1|y|130|0' + 'ANIM|1|z|131|')
        Drain
        Expect-AnimQueue @('ANIM|1|z|131|') -Folded
        $folded = Expect-AnimFold 'z' 131 $null
        $pair = @('ANIM|1|a|132|1','ANIM|1|b|133|1')
        Feed $pair
        Drain
        Expect-AnimQueue $pair
        "$folded then decoded a/132,b/133 and $(Expect-AnimFold 'b' 133)"
    }
    Check 'one-shot item cap folds' {
        Use-AnimClock
        Feed @(foreach ($i in 1..1025) { "ANIM|1|x|$i|0" })
        Drain
        Expect-AnimQueue @('ANIM|1|x|1025|0') -Folded
        $folded = Expect-AnimFold 'x' 1025 $false
        # The fold released the decoded byte budget: a full budget of long names is kept whole again.
        Feed $byteBatch
        Drain
        Expect-AnimQueue $byteBatch
        $null = Expect-AnimFold $longName 128
        "$folded then decoded 128 full-length edges and presented 128"
    }
    Check 'one-shot exact budgets and release' {
        Use-AnimClock
        Feed (@('1|1|2|1|PrisonStart|1') + $byteBatch + 'ANIM|2|roll|4|0')
        Drain
        Expect-AnimQueue $byteBatch
        $null = Expect-AnimFold $longName 128
        Expect-SnapshotAnim
        Expect-AnimQueue @('ANIM|2|roll|4|0') -Actor 2
        Feed @("ANIM|$longName|129|true","ANIM|1|$longName|130|1")
        Drain
        Expect-AnimQueue @("ANIM|1|$longName|129|1","ANIM|1|$longName|130|1")
        Expect-SnapshotAnim 130 $longName
        Expect-SnapshotAnim
        # Leave the old world folded and unconsumed: its retirement must also end the fold.
        Feed ($byteBatch + 'ANIM|1|x|131|1')
        Drain
        Expect-AnimQueue @('ANIM|1|x|131|1') -Folded
        Feed @($begin,$seed,$graph,'1|1|2|1|PrisonStart|1000|0|0|0')
        Drain
        Assert-Value (Try-Claim $node) 'paired authority unavailable after retirement'
        Commit-HeadroomPair
        Expect-AnimQueue
        Expect-AnimQueue -Actor 2
        Feed @('1|1|2|1|PrisonStart|2|0|0|1')
        # The entire old byte budget must be reusable after retirement.
        Feed $byteBatch
        Drain
        Expect-AnimQueue $byteBatch
        Expect-SnapshotAnim 128 $longName
        Expect-SnapshotAnim
        $shortEdges = @(foreach ($i in 1..1024) { "ANIM|1|x|$i|1" })
        Feed $shortEdges
        Drain
        Expect-AnimQueue $shortEdges
        Expect-SnapshotAnim 1024 'x'
        $name = $q = $g = $null
        Assert-Value (!$node.TryGetRemoteAnim([ref]$name,[ref]$q,[ref]$g)) 'duplicate edge after draining'
        Assert-Value (!($sink.Lines.ToArray() -match 'exhausted kind=')) 'within-budget work disconnected'
        '128 full-length edges, 1024 short edges, both consumers and restart after a fold'
    }
    Check 'byte overflow preserves the predecessor needed by the presenter' {
        Use-AnimClock
        Feed (@('1|1|2|1|PrisonStart|1') + $byteBatch + 'ANIM|1|run|129|1')
        Drain
        Expect-AnimQueue @($byteBatch[-1],'ANIM|1|run|129|1') -Folded
        $clock.Ticks += 149 * [Diagnostics.Stopwatch]::Frequency / 1000
        Expect-SnapshotAnim 128 $longName
        Expect-SnapshotAnim 129 'run' -SkipAck
        Expect-SnapshotAnim 129 'run'
        Expect-SnapshotAnim
        $tail = @('ANIM|1|walk|130|1','ANIM|1|hurt|131|0')
        Feed ($byteBatch + $tail)
        Drain
        Expect-AnimQueue $tail -Folded
        $clock.Ticks += 251 * [Diagnostics.Stopwatch]::Frequency / 1000
        Expect-SnapshotAnim 130 'walk'
        Expect-SnapshotAnim
        '149ms shot then loop retry until ack, 251ms stall keeps only the last loop'
    }
    Check 'stalled restart with movement' {
        $field = $nodeType.GetField('_clientReceive',$instance)
        $inbox = $field.FieldType.GetConstructor($instance,$null,[type[]]@([int],[int]),$null).Invoke(@(8,1024))
        $field.SetValue($node,$inbox)
        $door11 = $oldDoor.Replace('|10|','|11|')
        $door12 = $oldDoor.Replace('|10|','|12|')
        $reliable = @($oldDoor,$begin,$seed,$door11,$graph,$door12)
        Feed @('MOBMOVE|99,10,0,1,1,idle',$oldDoor,$begin,$seed)
        $burst = [Collections.Generic.List[string]]::new()
        foreach ($i in 1..256) {
            $burst.Add("MOBMOVE|41,$i,0,1,2,walk;42,$(-$i),0,-1,2,run")
            $burst.Add("1|$i|0|1|PrisonStart|$i")
            if ($i -eq 64) { $burst.Add($door11) }
            if ($i -eq 128) { $burst.Add($graph) }
            if ($i -ge 192) {
                # Valid legacy positions lack a sequence and cannot replace a newer pose.
                $burst.Add('-10|5')
                $burst.Add('1|10|5')
                $burst.Add('MOBEPOCH|no-current-ticket|MOBMOVE|72,1,0,1,2,old')
            }
        }
        Feed ($burst.ToArray() + $door12 + '1|1|0|1|PrisonStart|1')
        $exhausted = @($sink.Lines.ToArray() -match 'exhausted kind=')
        Assert-Value ($exhausted.Count -eq 0) "movement exhausted reliable capacity [$exhausted]"
        $depth = [object[]]@(0,0)
        $null = $inbox.GetType().GetMethod('KeepDepth',$instance).Invoke($inbox,$depth)
        $wireBytes = ($reliable | ForEach-Object { [Text.Encoding]::UTF8.GetByteCount($_) + 1 } | Measure-Object -Sum).Sum
        Assert-Value ($depth[0] -eq $reliable.Count -and $depth[1] -eq $wireBytes) "reliable depth $depth, expected $($reliable.Count) / $wireBytes"
        $moves = $null
        Assert-Value (!$node.TryConsumeMobMoves([ref]$moves) -and !(Try-Claim $node)) 'old world consumed replacement movement or claimed early'
        $ordered = [Collections.Generic.List[string]]::new()
        while ($line = $apply.Invoke($node,@($false))) {
            if ($line -ceq $begin) { Assert-Value (Try-Claim $node) 'restart claim still blocked at the marker' }
            if ($reliable -ccontains $line) { $ordered.Add($line) }
        }
        Assert-Value (($ordered -join '~') -ceq ($reliable -join '~')) 'reliable records crossed the marker or went missing'
        Assert-Value ($node.TryConsumeMobMoves([ref]$moves)) 'missing new-world mob movement'
        try {
            Assert-Value ($moves.Count -eq 2 -and $moves[0].Index -eq 41 -and $moves[0].X -eq 256 -and $moves[1].Index -eq 42 -and $moves[1].X -eq -256) 'old movement survived, or newest per mob was lost'
        } finally { [NetNode]::ReleaseConsumedList($moves) }
        $doors = $null
        Assert-Value ($node.TryConsumeInterDoorEvents([ref]$doors)) 'missing new-world doors'
        try { Assert-Value (($doors.X -join ',') -ceq '11,12') 'old decoded door survived or a new door was lost' }
        finally { [NetNode]::ReleaseConsumedList($doors) }
        $px = $py = $level = $null
        Assert-Value (!$node.TryGetRemotePosition(1,[ref]$px,[ref]$py,[ref]$level)) 'pending-world pose became visible'
        Commit-HeadroomPair
        Feed @('1|900|0|1|PrisonStart|900|0|0|0','1|255|0|1|PrisonStart|255|0|0|1','1|256|0|1|PrisonStart|256|0|0|1')
        Assert-Value ((Read-Property $inbox 'Count') -eq 1) 'paired poses did not coalesce into one slot'
        Drain
        Assert-Value ($node.TryGetRemotePosition(1,[ref]$px,[ref]$py,[ref]$level) -and $px -eq 256) 'missing newest paired player pose'
        "reliable=$($depth[0]) bytes=$($depth[1]) doors=11,12 mobs=256,-256 pose=$px"
    }
}
if ($failed) { exit 1 }
