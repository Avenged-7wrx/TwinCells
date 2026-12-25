[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$compile = Join-Path $repo 'build/gates/Compile-InMemory.ps1'
$support = & $compile -Sources @(
    "$PSScriptRoot/fixtures/RestartGraphSessionRace.cs", "$PSScriptRoot/fixtures/ReceiveProbeSink.cs",
    "$PSScriptRoot/fixtures/PositionClock.cs"
) -References @("$RefDir/Serilog.dll","$RefDir/0Harmony.dll")
$clock = [Activator]::CreateInstance($support.GetType('PositionClock', $true))
$ack = $nodeType.GetMethod('AckAnimation',$instance)
$ackHead = $nodeType.GetMethod('AckHeadAnimation',$instance)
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
function Read-AnimFrame($node, [switch]$HeadUnavailable) {
    $frames = $null
    Assert-Value ($node.TryConsumeRemoteSnapshot([ref]$frames)) 'missing actor'
    try {
        Assert-Value ($frames.Count -eq 1 -and $frames[0].Id -eq 1) 'wrong actor'
        $actor = $frames[0]
        if ($actor.HasAnim) { $null = $ack.Invoke($node,@($actor.Id)) }
        if ($actor.HasHeadAnim -and !$HeadUnavailable) {
            $null = $ackHead.Invoke($node,@($actor.Id,$actor.HeadAnim))
        }
        return $actor
    } finally { [NetNode]::ReleaseConsumedList($frames) }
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
    Check "one-shot decoder FIFO and newest snapshot $adapter" {
        $node = New-BaselinedClient $steam
        $clock.Ticks = [Diagnostics.Stopwatch]::Frequency
        $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
        Feed $node @('1|1|2|1|PrisonStart|1','ANIM|1|roll|2|1','ANIM|1|roll|2|1','ANIM|1|hurt|3|0')
        while ($apply.Invoke($node,@($false))) {}
        $state = $nodeType.GetField('_remotes',$instance).GetValue($node)[1]
        $queue = $state.GetType().GetField('_animations',$instance).GetValue($state)
        $bytes = $state.GetType().GetField('_animationNameBytes',$instance)
        $decoded = foreach ($edge in $queue) { "$($edge.Item1)/$($edge.Item2)/$($edge.Item3)" }
        Assert-Value (($decoded -join ',') -ceq 'roll/2/True,roll/2/True,hurt/3/False' -and
            $bytes.GetValue($state) -eq 24) "decoded [$($decoded -join ',')] bytes=$($bytes.GetValue($state))"
        $seen = foreach ($i in 1..4) {
            $actor = Read-AnimFrame $node
            Assert-Value ($queue.Count -eq 0 -and $bytes.GetValue($state) -eq 0) "budget retained on frame $i"
            if ($actor.HasAnim) { "$($actor.Anim)/$($actor.AnimQueue)/$($actor.AnimG)" } else { '-' }
        }
        Assert-Value (($seen -join ',') -ceq 'hurt/3/False,-,-,-') "consumed [$($seen -join ',')]"
    }
    Check "body fold preserves attack order and late head $adapter" {
        $node = New-BaselinedClient $steam
        $clock.Ticks = [Diagnostics.Stopwatch]::Frequency
        $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
        Feed $node @('1|1|2|1|PrisonStart|1','ANIM|1|run||','ATK|1|Sword|0|1|ATK',
            'ANIM|1|run||','ATK|1|Sword|0|1|INT','ANIM|1|run||','HEADANIM|1|idle')
        while ($apply.Invoke($node,@($false))) {}
        $first = Read-AnimFrame $node -HeadUnavailable
        Assert-Value ($first.HasAnim -and $first.Anim -ceq 'run' -and $first.HasHeadAnim -and
            $first.HeadAnim -ceq 'idle') 'missing body or head on first frame'
        $attacks = $null
        Assert-Value ($node.TryConsumeRemoteAttacks([ref]$attacks)) 'fold lost weapon actions'
        try {
            $order = foreach ($a in $attacks) { "$($a.Id)/$($a.Slot)/$($a.Action)" }
            Assert-Value (($order -join ',') -ceq '1/0/Attack,1/0/Interrupt') "actions [$($order -join ',')]"
        } finally { [NetNode]::ReleaseConsumedList($attacks) }
        $second = Read-AnimFrame $node
        Assert-Value (!$second.HasAnim -and $second.HasHeadAnim -and $second.HeadAnim -ceq 'idle') 'only the head should retry'
        $third = Read-AnimFrame $node
        Assert-Value (!$third.HasAnim -and !$third.HasHeadAnim) 'acknowledged body or head repeated'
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

# Use the shipped DCCM dispatcher with a managed Game stand-in. Register it first,
# so insertion order alone cannot put the receive callback ahead of the hero.
Add-Type -ReferencedAssemblies "$RefDir/ModCore.Common.dll","$RefDir/ModCore.dll" -TypeDefinition @'
using System;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Events.Interfaces.Game.Hero;
public sealed class OrderingGame : IEventReceiver, IOnFrameUpdate, IOnHeroUpdate
{
    public int Priority => -100;
    public Action Consume;
    public void OnFrameUpdate(double dt) => EventSystem.BroadcastEvent<IOnHeroUpdate, double>(dt);
    public void OnHeroUpdate(double dt) => Consume();
    public static void Dispatch(IEventReceiver early, Action consume)
    {
        var game = new OrderingGame { Consume = consume };
        EventSystem.AddReceiver(game);
        if (early != null) EventSystem.AddReceiver(early);
        try { EventSystem.BroadcastEvent<IOnFrameUpdate, double>(1.0 / 60); }
        finally
        {
            if (early != null) EventSystem.RemoveReceiver(early);
            EventSystem.RemoveReceiver(game);
        }
    }
}
public sealed class LateProducer : IEventReceiver, IOnFrameUpdate
{
    public int Priority => int.MaxValue - 1;
    public Action Send;
    public void OnFrameUpdate(double dt) => Send();
    public static void Dispatch(IEventReceiver tail, Action send)
    {
        var producer = new LateProducer { Send = send };
        // Register in reverse order so a FIFO dispatcher cannot satisfy the test.
        EventSystem.AddReceiver(tail);
        EventSystem.AddReceiver(producer);
        try { EventSystem.BroadcastEvent<IOnFrameUpdate, double>(1.0 / 60); }
        finally
        {
            EventSystem.RemoveReceiver(producer);
            EventSystem.RemoveReceiver(tail);
        }
    }
}
'@
$pump = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump',$true)
$mod = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
$mod.GetField('s_steamUnavailable',$static).SetValue($null,$true)
$stamp = $mod.GetField('_presenceFrameStamp',$static)
$presence = $mod.GetField('Presence',$static).GetValue($null)
$run = $presence.GetType().GetMethod('Run',$instance)
$earlyType = $mod.GetNestedType('EarlyDrain',$instance)
$early = if ($earlyType) { $earlyType.GetField('Instance',$static).GetValue($null) }
function Next-Stamp { $stamp.SetValue($null,($stamp.GetValue($null) + 1L)) }
function Dispatch-Frame([Action]$consume = {}) { [OrderingGame]::Dispatch($early,$consume) }
function Inbox-Count($node) {
    Read-Property ($nodeType.GetProperty('ClientReceive',$instance).GetValue($node)) 'Count'
}

Check 'startup registers the early receiver after the guard' {
    $il = [HarmonyLib.PatchProcessor]::GetOriginalInstructions($mod.GetMethod('Initialize',$instance))
    $calls = @($il | ForEach-Object { if ($_.operand -is [Reflection.MemberInfo]) { $_.operand } })
    $guard = $calls.Name.IndexOf('Run')
    Assert-Value ($null -ne $early) 'early receiver missing'
    $load = $calls.IndexOf($earlyType.GetField('Instance',$static))
    Assert-Value ($guard -ge 0 -and $load -gt $guard -and $calls[$load+1].Name -eq 'AddReceiver' -and
        $calls[$load+1].DeclaringType -eq [ModCore.Events.EventSystem]) 'early receiver missing at startup'
    Assert-Value ([ModCore.Events.IEventReceiver].GetProperty('Priority').GetValue($early) -eq -101) 'wrong priority'
}
foreach ($steam in $false,$true) {
    $adapter = if ($steam) { 'steam' } else { 'tcp' }
    Check "hero consumes ATK, INV and interaction at -100 $adapter" {
        $node = New-BaselinedClient $steam
        Feed $node @('1|1|2|1|PrisonStart|1')
        $null = $apply.Invoke($node,@($false))
        $probe::Reset()
        # One item per stamp, even if a cold first callback uses the entire budget.
        $seen = [Collections.Generic.List[string]]::new()
        foreach ($line in 'ATK|1|Bow|1|7|9001|INT','INV|1|Bow|1|7|9',$newDoor) {
            Next-Stamp
            Feed $node @($line)
            Dispatch-Frame {
                $batch = $null
                if ($node.TryConsumeRemoteAttacks([ref]$batch)) {
                    $seen.Add("attack $($batch[0].Ammo)")
                    [NetNode]::ReleaseConsumedList($batch)
                }
                $weapons = $null
                if ($node.TryConsumeRemoteWeaponSnapshots([ref]$weapons)) {
                    $seen.Add("weapon $($weapons[0].Slot)")
                    [NetNode]::ReleaseConsumedList($weapons)
                }
                foreach ($x in DoorXs $node) { $seen.Add("door $x") }
            }
        }
        Assert-Value (($seen -join ',') -ceq 'attack 9001,weapon 1,door 11' -and $probe::WrongThread -eq 0) "hero saw [$seen]"
    }
    Check "early drain respects pending loot fence $adapter" {
        $node = New-BaselinedClient $steam
        $pending = $nodeType.GetField('LootEffectsPending',$instance)
        $pending.SetValue($node,$nodeType.GetMethod('HasEarlierLootEffects',$instance).CreateDelegate([Func[bool]],$node))
        Feed $node @('ATK|1|sword')
        $null = $apply.Invoke($node,@($false))
        Feed $node @('EXITCOMMIT|fixture',$oldDoor)
        Next-Stamp
        Dispatch-Frame
        Assert-Value ((Inbox-Count $node) -eq 2) 'early receiver crossed exit cut'
        $attacks = $null
        Assert-Value ($node.TryConsumeRemoteAttacks([ref]$attacks)) 'missing earlier attack'
        [NetNode]::ReleaseConsumedList($attacks)
        Next-Stamp
        Dispatch-Frame
        Assert-Value ((Inbox-Count $node) -lt 2) 'released fence still blocked'
        while ($apply.Invoke($node,@($false))) {}
        Assert-Value ((DoorXs $node) -eq 10) 'door behind fence lost'
    }
}
Check 'early drain enters and leaves its own receive frame' {
    $node = New-BaselinedClient $true
    Feed $node @($oldDoor)
    $outer = $pump.GetMethod('EnterFrame',$static).Invoke($null,$null)
    try {
        Next-Stamp
        Dispatch-Frame
        Assert-Value ((Inbox-Count $node) -eq 1) 'nested receive escaped the depth guard'
    } finally { $outer.Dispose() }
    Next-Stamp
    Dispatch-Frame
    Assert-Value ((DoorXs $node) -eq 10) 'receive frame did not unwind'
}
Check 'normal frame keeps pump and presentation, drains once per stamp' {
    $node = New-BaselinedClient $true
    Next-Stamp
    Feed $node @($oldDoor)
    Dispatch-Frame
    Assert-Value ((DoorXs $node) -eq 10) 'missing early delivery'
    Feed $node @($newDoor)
    Dispatch-Frame
    # The unready entry runs the actual late drain path without touching a native hero.
    $entry = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($mod)
    $entry.OnFrameUpdate(1.0/60)
    $steps = [Collections.Generic.List[string]]::new()
    foreach ($i in 1..2) {
        $run.Invoke($presence,@($stamp.GetValue($null),[Action]{ $steps.Add('drain') },
            [Action]{ $steps.Add('present') },[Action]{ $steps.Add('pump') }))
    }
    Assert-Value ((Inbox-Count $node) -eq 1 -and ($steps -join ',') -ceq 'pump,present') "late pass [$steps]"
    Next-Stamp
    Dispatch-Frame
    Assert-Value ((DoorXs $node) -eq 11) 'next stamp missed late arrival'
}
Check 'title can still claim the drain and pump before early delivery' {
    $node = New-BaselinedClient $false
    Next-Stamp
    Feed $node @($oldDoor)
    $steps = [Collections.Generic.List[string]]::new()
    $pump.GetMethod('EnqueueMainThread',$static).Invoke($null,@([Action]{ $steps.Add('ui') }))
    $mod.GetMethod('PumpTitlePresence',$static).Invoke($null,$null)
    Assert-Value ((DoorXs $node) -eq 10 -and ($steps -join ',') -ceq 'ui') 'title missed drain or UI'
    Feed $node @($newDoor)
    Dispatch-Frame
    $run.Invoke($presence,@($stamp.GetValue($null),[Action]{ $steps.Add('drain') },
        [Action]{ $steps.Add('present') },[Action]{ $steps.Add('pump') }))
    Assert-Value ((Inbox-Count $node) -eq 1 -and ($steps -join ',') -ceq 'ui,present') "title order [$steps]"
}
Check 'bounded catch-up only for old kept traffic with the inner switch on' {
    $adaptive = $env:TC_RX_ADAPTIVE_DRAIN -ceq '1'
    $setting = $assembly.GetType('TwinCells.Platform.SwitchTable+Receive')
    Assert-Value ($null -ne $setting) 'adaptive switch missing'
    Assert-Value ($setting.GetField('Adaptive',$static).GetValue($null) -eq $adaptive) 'wrong adaptive default'
    $node = New-BaselinedClient $true
    $process = $pump.GetMethod('ProcessNetworkFrame',$static)
    $null = $process.Invoke($null,$null)
    Feed $node (@('ZROOM|1|PrisonStart|1') * 600)
    $first = $process.Invoke($null,$null)
    Assert-Value ($first -ge 1 -and $first -le 64) "fresh burst drained $first"
    $next = $process.Invoke($null,$null)
    Assert-Value ($next -ge 1 -and $next -le 256 -and ($adaptive -or $next -le 64)) "old burst drained $next"
    if ($adaptive) {
        Assert-Value ($next -gt 64) "no catch-up for old burst ($next)"
        $probe::SlowGame = $true
        try { Assert-Value ($process.Invoke($null,$null) -eq 1) 'continued after a 5 ms overrun' }
        finally { $probe::SlowGame = $false }
    }
}
Check 'frame entry and mob tail keep the two receive phases separate' {
    $method = $mod.GetMethod('OnFrameUpdate',$instance)
    $first = [HarmonyLib.PatchProcessor]::GetOriginalInstructions($method) |
        Where-Object { $_.opcode.Name -in 'call','callvirt' } | Select-Object -First 1
    Assert-Value ($first.operand.Name -eq 'Frame' -and $first.operand.DeclaringType.FullName -eq 'TwinCells.Platform.ModuleHost') 'ModuleHost.Frame not first'
    $ms = $assembly.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
    $frame = $ms.GetMethods($instance) | Where-Object Name -like '*IOnFrameUpdate.OnFrameUpdate'
    $calls = @([HarmonyLib.PatchProcessor]::GetOriginalInstructions($frame) |
        Where-Object { $_.opcode.Name -in 'call','callvirt' } | ForEach-Object { $_.operand.Name })
    Assert-Value ($calls.IndexOf('OnFrameUpdateCore') -ge 0 -and
        $calls.IndexOf('ContinueAfterLootFence') -gt $calls.IndexOf('OnFrameUpdateCore')) 'missing post-consumption retry'
}
foreach ($steam in $false,$true) {
    Check "one coalesced payload preserves FIFO across restart steam=$steam" {
        $node = New-BaselinedClient $steam
        $text = "$oldDoor`n$begin`n$seed`n$graph`n$newDoor`n"
        if ($steam) {
            $task = $steamReader.Invoke($node,@($text,1,$null,[Threading.CancellationToken]::None))
        } else {
            $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($text))
            $task = $tcpReader.Invoke($node,@($stream,1,$null,[Threading.CancellationToken]::None))
        }
        $null = $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()
        Assert-Value ($apply.Invoke($node,@($false)) -ceq $oldDoor) 'reordered prefix'
        Assert-Value ($apply.Invoke($node,@($false)) -ceq $begin) 'missing generation boundary'
        Assert-Value (Try-Claim $node) 'blocked after old prefix drained'
        Assert-Value ($apply.Invoke($node,@($false)) -ceq $seed) 'missing seed'
        Assert-Value ($apply.Invoke($node,@($false)) -ceq $graph) 'missing graph'
        Assert-Value ($apply.Invoke($node,@($false)) -ceq $newDoor) 'missing suffix'
        Assert-Value ((@(DoorXs $node) -join ',') -ceq '11') 'retired event reached the new world'
    }
}
Check 'send receiver follows the final mob pass' {
    $type = $nodeType.GetNestedType('FrameSender',[Reflection.BindingFlags]::NonPublic)
    Assert-Value ($null -ne $type) 'missing late send receiver'
    $sender = $type.GetField('Instance',$static).GetValue($null)
    Assert-Value ($sender -is [ModCore.Events.Interfaces.Game.IOnFrameUpdate]) 'wrong frame interface'
    Assert-Value ([ModCore.Events.IEventReceiver].GetProperty('Priority').GetValue($sender) -eq [int]::MaxValue) 'wrong send priority'
    $calls = [HarmonyLib.PatchProcessor]::GetOriginalInstructions($mod.GetMethod('Initialize',$instance))
    Assert-Value (@($calls | Where-Object { $_.operand.DeclaringType -eq $type }).Count -gt 0) 'send receiver not registered'
    $hostNode = New-TestServer
    $remote = New-TestPeer 101 2
    $nodeType.GetField('_steamClients',$instance).GetValue($hostNode).Add(2,$remote)
    $transport = $nodeType.GetField('_steamBridge',$instance).GetValue($hostNode)
    $send = $nodeType.GetMethod('SendLineToSteamClientSafe',$instance)
    $type.GetMethod('Activate',$static).Invoke($null,$null)
    $pending = [Collections.Generic.List[Threading.Tasks.Task]]::new()
    $enabled = $env:TC_SEND_COALESCE -ceq '1'
    [LateProducer]::Dispatch($sender, {
        foreach ($line in 'MOBEVENT|hit','MOBSTATE2|AwAA') {
            $pending.Add($send.Invoke($hostNode,@($remote,$line,$null)))
        }
        Assert-Value (($transport.Lines.Count -eq 0) -eq $enabled) 'wrong admission before frame tail'
    })
    Assert-Value ($pending.Count -eq 2 -and $pending[0].IsCompletedSuccessfully -and
        $pending[1].IsCompletedSuccessfully) 'frame tail delayed a mob send'
    $expected = if ($enabled) { "101 MOBEVENT|hit`nMOBSTATE2|AwAA" } else { "101 MOBEVENT|hit`n101 MOBSTATE2|AwAA" }
    Assert-Value (($transport.Lines -join "`n") -ceq $expected) 'late producer payload'
}
if ($failed) { exit 1 }
