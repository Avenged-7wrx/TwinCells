[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$support = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources "$PSScriptRoot/fixtures/ReceiveProbeSink.cs" -References @("$RefDir/Serilog.dll","$RefDir/0Harmony.dll")
$probe = $support.GetType('ReceiveProbeSink')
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
# Crash fix 2: a full animation queue is a parked consumer, not a protocol error. The link stays up, the
# stale edges fold into the newest one, and the primary consumer then receives exactly $expected.
function Expect-AnimFold([string[]]$expected) {
    $exhausted = @($sink.Lines.ToArray() -match 'exhausted kind=')
    Assert-Value ($exhausted.Count -eq 0) "a full animation queue disconnected [$exhausted]"
    $inbox = $nodeType.GetProperty('ClientReceive',$instance).GetValue($node)
    Assert-Value ($inbox.GetType().GetMethod('BeginRead',$instance).Invoke($inbox,$null)) 'the inbox stopped accepting work at the animation bound'
    $null = $inbox.GetType().GetMethod('EndRead',$instance).Invoke($inbox,$null)
    $name = $q = $g = $null
    $taken = @(while ($node.TryGetRemoteAnim([ref]$name,[ref]$q,[ref]$g)) { "$name/$q" })
    Assert-Value (($taken -join ',') -ceq ($expected -join ',')) "consumer received [$($taken -join ',')], expected [$($expected -join ',')]"
    "kept $($taken -join ',')"
}
function Expect-SnapshotAnim([int]$queue, [string]$name) {
    $frames = $null
    Assert-Value ($node.TryConsumeRemoteSnapshot([ref]$frames)) 'missing positioned actor'
    try {
        $frame = $frames[0]
        Assert-Value ($frame.HasAnim -and $frame.Anim -ceq $name -and $frame.AnimQueue -eq $queue -and $frame.AnimG) "missing or reordered animation $queue"
    } finally { [NetNode]::ReleaseConsumedList($frames) }
}

$longName = 'a' * 256
$byteBatch = @(foreach ($i in 1..128) { "ANIM|1|$longName|$i|1" })
$oldDoor = 'INTERDOOR|1|10|20|open|0|PrisonStart'
$begin = 'RESTART|begin|1|43|0|0'
$seed = 'LSEED|PrisonStart|2|17|1'
$graph = 'LGRAPH|R|1|3|{"LevelId":"PrisonStart","Seq":3,"PostGraphRandSeed":23,"Nodes":[{"Uid":"root"}]}'
foreach ($steam in $false,$true) {
    $adapter = if ($steam) { 'steam' } else { 'tcp' }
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
        # Past the byte budget the backlog folds; while the consumer stays parked each edge replaces the fold.
        Feed ($byteBatch + 'ANIM|1|x|129|1' + 'ANIM|1|y|130|0' + 'ANIM|1|z|131|')
        Drain
        $folded = Expect-AnimFold @('z/131')
        # Once the consumer has taken the fold, edges queue in order again.
        Feed @('ANIM|1|a|132|1','ANIM|1|b|133|1')
        Drain
        "$folded then $(Expect-AnimFold @('a/132','b/133'))"
    }
    Check 'one-shot item cap folds' {
        Feed @(foreach ($i in 1..1025) { "ANIM|1|x|$i|0" })
        Drain
        $folded = Expect-AnimFold @('x/1025')
        # The fold released the decoded byte budget: a full budget of long names is kept whole again.
        Feed $byteBatch
        Drain
        $null = Expect-AnimFold @(foreach ($i in 1..128) { "$longName/$i" })
        "$folded then 128 full-length edges"
    }
    Check 'one-shot exact budgets and release' {
        Feed (@('1|1|2|1|PrisonStart|1') + $byteBatch + 'ANIM|2|roll|4|0')
        Drain
        $name = $q = $g = $null
        Assert-Value ($node.TryGetRemoteAnim([ref]$name,[ref]$q,[ref]$g) -and $name -ceq $longName -and $q -eq 1 -and $g) 'primary consumer lost the first edge at the byte limit'
        Expect-SnapshotAnim 2 $longName
        Feed @("ANIM|$longName|129|true","ANIM|1|$longName|130|1")
        Drain
        foreach ($i in 3..130) { Expect-SnapshotAnim $i $longName }
        # Leave the old world folded and unconsumed: its retirement must also end the fold.
        Feed ($byteBatch + 'ANIM|1|x|131|1')
        Drain
        Feed @($begin,$seed,$graph,'1|1|2|1|PrisonStart|1000|0|0|0')
        Drain
        Assert-Value (Try-Claim $node) 'paired authority unavailable after retirement'
        Commit-HeadroomPair
        Feed @('1|1|2|1|PrisonStart|2|0|0|1')
        # The entire old byte budget must be reusable after retirement.
        Feed $byteBatch
        Drain
        foreach ($i in 1..128) { Expect-SnapshotAnim $i $longName }
        $shortEdges = @(foreach ($i in 1..1024) { "ANIM|1|x|$i|1" })
        Feed $shortEdges
        Drain
        foreach ($i in 1..1024) { Expect-SnapshotAnim $i 'x' }
        Assert-Value (!$node.TryGetRemoteAnim([ref]$name,[ref]$q,[ref]$g)) 'duplicate edge after draining'
        Assert-Value (!($sink.Lines.ToArray() -match 'exhausted kind=')) 'within-budget work disconnected'
        '128 full-length edges, 1024 short edges, both consumers and restart after a fold'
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
