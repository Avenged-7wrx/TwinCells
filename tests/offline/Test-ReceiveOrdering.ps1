[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$compile = Join-Path $repo 'build/gates/Compile-InMemory.ps1'
$support = & $compile -Sources @("$PSScriptRoot/fixtures/RestartGraphSessionRace.cs","$PSScriptRoot/fixtures/ReceiveProbeSink.cs") -References @("$RefDir/Serilog.dll","$RefDir/0Harmony.dll")
$probe = $support.GetType('ReceiveProbeSink')
$race = $support.GetType('RestartGraphSessionRace')
$probe::Install($nodeType)
$apply = $nodeType.GetMethod('RunOneReceive', $instance)
$graphLock = $syncType.GetField('_levelGraphLock', $static).GetValue($null)
$reset = $syncType.GetMethod('ResetTransientNetworkState', $static)
$failed = 0
function Check([string]$name, [scriptblock]$test) {
    try { & $test; Write-Host "PASS $name" }
    catch { Write-Host "FAIL $name $($_.Exception.GetBaseException().Message)"; $script:failed++ }
    finally { $current.SetValue($null,$null) }
}
function Feed($node, [string[]]$lines, $peer = $null, [int]$id = 1) {
    $probe::Feed($node, $nodeType.GetField('_useSteamTransport',$instance).GetValue($node),
        ($lines -join [char]10) + [char]10, $peer, $id)
}
function New-BaselinedClient([bool]$steam) {
    $null = $reset.Invoke($null,$null)
    $node = New-Client $steam
    $null = Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
    return $node
}
function DoorXs($node) {
    $doors = $null
    if ($node.TryConsumeInterDoorEvents([ref]$doors)) {
        $doors | ForEach-Object X
        [NetNode]::ReleaseConsumedList($doors)
    }
}
$oldDoor = 'INTERDOOR|1|10|20|open|0|PrisonStart'
$newDoor = 'INTERDOOR|1|11|20|open|0|PrisonStart'
$begin = 'RESTART|begin|1|43|0|0'
$seed = 'LSEED|PrisonStart|2|17|1'
$graph = 'LGRAPH|R|1|3|{"LevelId":"PrisonStart","Seq":3,"PostGraphRandSeed":23,"Nodes":[{"Uid":"root","RType":"start"}]}'
foreach ($steam in $false,$true) {
    $adapter = if ($steam) { 'steam' } else { 'tcp' }
    foreach ($first in 'begin','seed','graph') {
        Check "restart FIFO $adapter $first-first" {
            $node = New-BaselinedClient $steam
            Feed $node @($oldDoor,$oldDoor)
            $null = $apply.Invoke($node,@($false)) # one decoded old event, one still on the wire FIFO
            $parts = switch ($first) { begin { $begin,$seed,$graph } seed { $seed,$graph,$begin } graph { $graph,$begin,$seed } }
            Feed $node ($parts + $newDoor)
            Assert-Value (!(Try-Claim $node)) 'claimed while an old door was still queued'
            Assert-Value ($apply.Invoke($node,@($false)) -ceq $oldDoor) 'missing pre-boundary dispatch'
            Assert-Value (!(Try-Claim $node)) 'claimed before retiring decoded old events'
            Assert-Value ($apply.Invoke($node,@($false)) -ceq $parts[0]) 'missing first generation boundary'
            Assert-Value (Try-Claim $node) 'ready authority still blocked at the drained boundary'
            while ($apply.Invoke($node,@($false))) {}
            $xs = @(DoorXs $node)
            Assert-Value (($xs -join ',') -ceq '11') "replacement door consumer saw x=$($xs -join ',')"
        }
    }
    Check "restart with decoded-only backlog $adapter" {
        $node = New-BaselinedClient $steam
        Feed $node @($oldDoor)
        $null = $apply.Invoke($node,@($false))
        Feed $node @($begin,$seed,$graph)
        while ($apply.Invoke($node,@($false))) {}
        Assert-Value (Try-Claim $node) 'ready authority blocked on empty FIFO'
        Assert-Value (@(DoorXs $node).Count -eq 0) 'old decoded door survived the restart'
    }
    Check "death callback belongs to old world $adapter" {
        $node = New-BaselinedClient $steam
        $pump = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump')
        $null = $pump.GetMethod('ResetMainThreadQueuesLocked',$static).Invoke($null,$null)
        Feed $node @('DIED',$begin,$seed,$graph)
        while ($apply.Invoke($node,@($false))) {}
        Assert-Value (Try-Claim $node) 'could not claim a drained restart'
        $queued = $pump.GetField('_criticalCoalescedActions',$static).GetValue($null)
        $survived = $queued.ContainsKey('game:remote-death')
        $null = $pump.GetMethod('ResetMainThreadQueuesLocked',$static).Invoke($null,$null)
        Assert-Value (!$survived) 'old death still targets the next hero'
    }
    Check "incarnation at floor write $adapter" {
        $node = New-Client $steam
        $race::CrossReset($node,$graphLock,[Action]{
            $current.SetValue($null,$null)
            $reset.Invoke($null,$null)
            $replacement = New-Client $steam
            Receive-Wire $replacement $steam 'RESTART|baseline|1|2|3'
        },$adapter,'RESTART|baseline|7|800|900')
        $replacement = $current.GetValue($null)
        Receive-Wire $replacement $steam 'LSEED|Fresh|4|23'
        Receive-Wire $replacement $steam 'LGRAPH|{"LevelId":"Fresh","Seq":5,"Nodes":[{"Uid":"root"}]}'
        $sf = $syncType.GetField('_restartSeedFloor',$static).GetValue($null)
        $gf = $syncType.GetField('_restartGraphFloor',$static).GetValue($null)
        $seeds = $syncType.GetField('_remoteLevelSeedsByLevelId',$static).GetValue($null)
        $graphs = $syncType.GetField('_remoteLevelGraphs',$static).GetValue($null)
        Assert-Value ($sf -eq 2 -and $gf -eq 3 -and $seeds.ContainsKey('Fresh') -and $graphs['Fresh'].Seq -eq 5) "replacement floors $sf/$gf, expected 2/3 and fresh authority"
    }
    Check "one-shot snapshot FIFO $adapter" {
        $node = New-BaselinedClient $steam
        Feed $node @('1|1|2|1|PrisonStart|1','ANIM|1|roll|2|1','ANIM|1|roll|2|1','ANIM|1|hurt|3|0')
        while ($apply.Invoke($node,@($false))) {}
        $seen = foreach ($i in 1..4) {
            $frames = $null
            Assert-Value ($node.TryConsumeRemoteSnapshot([ref]$frames) -and $frames.Count -eq 1) 'missing actor'
            $actor = $frames[0]
            if ($actor.HasAnim) { "$($actor.Anim)/$($actor.AnimQueue)/$($actor.AnimG)" }
            [NetNode]::ReleaseConsumedList($frames)
        }
        Assert-Value (($seen -join ',') -ceq 'roll/2/True,roll/2/True,hurt/3/False') "consumed [$($seen -join ',')]"
    }
    Check "sealed pose under reorder and pressure $adapter" {
        $node = New-BaselinedClient $steam
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add('1|100|2|1|PrisonStart|100')
        foreach ($seq in 1..63) {
            $lines.Add("ZROOM|2|PrisonStart|$seq")
            $lines.Add("2|$seq|2|1|PrisonStart|$seq")
        }
        $lines.Add('ZROOM|1|PrisonStart|1')
        $lines.Add('1|99|2|1|PrisonStart|99')
        $lines.Add('2|64|2|1|PrisonStart|64')
        Feed $node $lines.ToArray()
        $rooms = 0
        while ($line = $apply.Invoke($node,@($false))) { if ($line.StartsWith('ZROOM|')) { $rooms++ } }
        $states = $nodeType.GetField('_remotes',$instance).GetValue($node)
        Assert-Value ($rooms -eq 64 -and $states[1].X -eq 100 -and $states[2].X -eq 64) "rooms=$rooms actor1=$($states[1].X) actor2=$($states[2].X)"
    }
}
Check 'EOF backlog and live peer in one-callback frames' {
    $server = New-TestServer
    $closing = New-TestPeer 202 2
    $live = New-TestPeer 303 3
    $peers = $nodeType.GetField('_steamClients',$instance).GetValue($server)
    $peers.Add(2,$closing)
    $peers.Add(3,$live)
    Feed $server (@(1..12 | ForEach-Object { "ZROOM|2|PrisonStart|$_" }) + 'BYE') $closing 2
    $receipt = $closing.GetType().GetField('Receive',$instance).GetValue($closing)
    $eof = $receipt.GetType().GetMethod('FinishAtEof',$instance).Invoke($receipt,$null)
    Feed $server @('ZROOM|3|PrisonStart|77') $live 3
    $frame = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump',$true).GetMethod('ProcessNetworkFrame',$static)
    $probe::SlowGame = $true
    try { foreach ($i in 1..2) { Assert-Value ($frame.Invoke($null,$null) -eq 1) 'expected exactly one slow action per frame' } }
    finally { $probe::SlowGame = $false }
    $states = $nodeType.GetField('_remotes',$instance).GetValue($server)
    Assert-Value ($states.ContainsKey(3) -and $states[3].RoomId -eq 77 -and !$eof.IsCompleted) 'live peer starved behind closing FIFO'
    Assert-Value ($null -eq $apply.Invoke($server,@($true))) 'reserved turn consumed backlog or overtook it with BYE'
    $last = ''
    while ($line = $apply.Invoke($server,@($false))) { $last = $line }
    Assert-Value ($last -ceq 'BYE' -and $eof.IsCompletedSuccessfully) 'terminal did not follow all ordinary work'
}
Check 'live peer under continuous slow critical work' {
    $server = New-TestServer
    $live = New-TestPeer 303 3
    $nodeType.GetField('_steamClients',$instance).GetValue($server).Add(3,$live)
    Feed $server @('ZROOM|3|PrisonStart|88') $live 3
    $pump = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump')
    $frame = $pump.GetMethod('ProcessNetworkFrame',$static)
    $enqueue = $pump.GetMethod('EnqueueCriticalMainThreadCoalesced',$static)
    $states = $nodeType.GetField('_remotes',$instance).GetValue($server)
    $probe::SlowGame = $true
    try {
        foreach ($i in 1..2) {
            $null = $enqueue.Invoke($null,@('test-control',[Action]{ [Threading.Thread]::Sleep(5) }))
            Assert-Value ($frame.Invoke($null,$null) -eq 1) 'expected a single slow callback'
            if ($states.ContainsKey(3)) { break }
        }
        Assert-Value ($states.ContainsKey(3) -and $states[3].RoomId -eq 88) 'slow control monopolized every frame'
    } finally {
        $probe::SlowGame = $false
        $null = $pump.GetMethod('ResetMainThreadQueuesLocked',$static).Invoke($null,$null)
    }
}
if ($failed) { exit 1 }
