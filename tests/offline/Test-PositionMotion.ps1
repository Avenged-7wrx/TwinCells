[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$helpers = & "$repo/build/gates/Compile-InMemory.ps1" -Sources @("$PSScriptRoot/fixtures/PositionClock.cs","$PSScriptRoot/fixtures/TcpFixtureStream.cs")
$clock = [Activator]::CreateInstance($helpers.GetType('PositionClock'))
$streamType = $helpers.GetType('TcpFixtureStream')
$period = [long][Math]::Floor([Diagnostics.Stopwatch]::Frequency / 30)
$pump = $assembly.GetType('DeadCellsMultiplayerMod.MainThreadPump').GetMethod('ProcessNetworkFrame',$static)
$cases = 0
$failures = [Collections.Generic.List[string]]::new()
$mod = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
function Check($ok, $description) {
    if (!$ok) {
        $failures.Add($description)
        Write-Host "FAIL $description"
        return
    }
    $script:cases++
    Write-Host "PASS $description"
}
function Make-Host {
    $node = New-TestServer
    $nodeType.GetField('_useSteamTransport',$instance).SetValue($node,$false)
    $nodeType.GetField('ID',$instance).SetValue($node,1)
    $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
    $budget = $nodeType.GetField('_realtimePacketBudget',$instance)
    $budget.SetValue($node,[Activator]::CreateInstance($budget.FieldType,$instance,$null,@(98304,16.0),$null))
    foreach ($key in '_pendingInterTeleportEvents','_pendingBossHeroTeleports') {
        $field = $nodeType.GetField($key,$instance)
        $constructor = $field.FieldType.GetConstructor($instance,$null,[type[]]@([int]),$null)
        $field.SetValue($node,$constructor.Invoke(@(16)))
    }
    return $node
}
function New-MotionSender {
    $sender=Make-Host
    $nodeType.GetField('_role',$instance).SetValue($sender,[Enum]::Parse($assembly.GetType('NetRole'),'Client'))
    $nodeType.GetField('ID',$instance).SetValue($sender,2)
    $nodeType.GetField('_useSteamTransport',$instance).SetValue($sender,$true)
    $nodeType.GetField('_hasRemote',$instance).SetValue($sender,$true)
    return $sender
}
function Base-Pose([string]$line) { ($line.Split('|') | Select-Object -First 6) -join '|' }
function Complete-ClientPair($client,[bool]$steam) {
    Receive-Wire $client $steam 'LSEED|PrisonStart|1|31|1'
    Receive-Wire $client $steam 'LGRAPH|R|1|25|{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root"}]}'
    $machine=$restartField.GetValue($client)
    $now=[Environment]::TickCount64
    foreach ($call in @(
        @{ Method='TryClaim'; Args=@($now,0L,0L,$true) }
        @{ Method='StartLoading'; Args=@(1L,$now) }
        @{ Method='RecordSeed'; Args=@(1L,1L,$now) }
        @{ Method='RecordGraph'; Args=@(1L,25L,$now) }
        @{ Method='TryCommit'; Args=@(1L,$true,$now) }
    )) {
        Assert-Value ($machine.GetType().GetMethod($call.Method,$instance).Invoke($machine,$call.Args)) $call.Method
    }
    $nodeType.GetMethod('ClearRestartPending',$instance).Invoke($client,$null)
}
function New-MemoryPeer($node,[int]$id=2) {
    $type = $nodeType.GetNestedType('ClientConnection',[Reflection.BindingFlags]::NonPublic)
    $peer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
    foreach ($name in 'TcpWrites','WorldWrites') {
        $field=$type.GetField($name,$instance)
        $field.SetValue($peer,[Activator]::CreateInstance($field.FieldType,$true))
    }
    $type.GetField('<AssignedId>k__BackingField',$instance).SetValue($peer,$id)
    $type.GetField('<Stream>k__BackingField',$instance).SetValue($peer,$streamType::Create())
    $type.GetField('<SendLock>k__BackingField',$instance).SetValue($peer,[Threading.SemaphoreSlim]::new(1,1))
    Initialize-TestTcpReceive $peer
    $null = $peer.TryCompleteHandshake()
    $nodeType.GetField('_clients',$instance).GetValue($node)[$id] = $peer
    return $peer
}
function Property($node,$name) { $nodeType.GetProperty($name,$instance).GetValue($node) }
function Queue-Line($line,[int]$sourceId=2) {
    if ($steam) {
        $task = $steamReader.Invoke($node,@($line,$sourceId,$peer,$cancel.Token))
    } else {
        $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($line + [char]10))
        try {
            $tcpReader.Invoke($node,@($stream,$sourceId,$peer,$cancel.Token)).GetAwaiter().GetResult() | Out-Null
        } finally { $stream.Dispose() }
        return
    }
    $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
}
function Drain { while ($pump.Invoke($null,$null) -gt 0) {} }
function Read-MotionX([long]$time) {
    # Endpoint assertions sample a copy. Reading the live cursor here would also
    # advance the sprite under test, sometimes by several seconds of fixture time.
    $peerState=$nodeType.GetField('_remotes',$instance).GetValue($node)[2]
    if (!$peerState) {return}
    $t=$peerState.GetType()
    if (!$t.GetField('HasDisplayPosition',$instance).GetValue($peerState) -or
        $t.GetField('MotionDown',$instance).GetValue($peerState) -or
        $t.GetField('MotionLift',$instance).GetValue($peerState)) {return}
    $history=$t.GetField('History',$instance).GetValue($peerState)
    $sample=[object].GetMethod('MemberwiseClone',$instance).Invoke($history,$null)
    $read = [object[]]@($time,0.0,0.0,$null)
    if ($sample.GetType().GetMethod('Read',$instance).Invoke($sample,$read)) {return $read[1]}
}
function Read-Sprite([long]$time, [double]$rawX, [bool]$interpolate=$true, [bool]$pin=$false,
    [double]$rawY=0, [bool]$downedView=$false, [bool]$fresh=$false, [Func[int,int,bool]]$solid=$null,
    [bool]$dialog=$false, [int]$actor=2) {
    $read = [object[]]@($actor,$time,$interpolate,$rawX,$rawY,0.0,$solid,$fresh,$pin,0.0,0.0,0.0)
    $present = $nodeType.GetMethod('PresentPosition',$instance)
    if ($present.GetParameters().Count -ge 13) { $read += $downedView }
    if ($present.GetParameters().Count -eq 15) { $read += @($dialog,$false) }
    $transition = $present.Invoke($node,$read)
    [pscustomobject]@{ Transition=$transition; X=$read[9]; Y=$read[10]; Alpha=$read[11]; Preview=$read[14] }
}
function Handle($receiver, [string]$line, [int]$sender) {
    $parameters = [object[]]@($line,$sender,$null)
    $null = $nodeType.GetMethod('HandleLine',$instance).Invoke($receiver,$parameters)
    if ($null -ne $parameters[2]) { $parameters[2].TrimEnd() }
}
function Displayable {
    $snapshots = $null
    $available = $node.TryConsumeRemoteSnapshot([ref]$snapshots)
    if ($snapshots) {
        $release = $nodeType.GetMethod('ReleaseConsumedList',$static).MakeGenericMethod($snapshots.GetType().GenericTypeArguments)
        $null = $release.Invoke($null,(,$snapshots))
    }
    return $available
}
function Calls($method) {
    @([HarmonyLib.PatchProcessor]::GetOriginalInstructions($method) | ForEach-Object {
        if ($_.operand -is [Reflection.MethodBase]) { $_.operand.Name }
    })
}
function Raw {
    [double]$x=0; [double]$y=0; [string]$level=''
    if ($node.TryGetRemotePosition(2,[ref]$x,[ref]$y,[ref]$level)) { return $x }
}
function Test-DoorPose($interaction) {
    function MethodSource([string]$path, [string]$name) {
        $source = Get-BuiltPoseSource $path
        $nodes = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source).GetRoot().DescendantNodes()
        $methods = @($nodes | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and $_.Identifier.Text -ceq $name })
        if ($methods.Count -ne 1) { throw "Expected one $name in $path" }
        $methods[0].ToString()
    }
    $door = MethodSource 'legacy/Interaction/InteractionSync.Doors.cs' 'IsAnyPlayerNearby'
    $entity = MethodSource 'legacy/Interaction/InteractionSync.cs' 'GetEntityPixelPos'
    $ghost = MethodSource 'legacy/FakeDeath/FakeDeath.Anchors.cs' 'TryGetGhostLogicalPixelPosition'
    $radius = $interaction.GetField('DoorProximityRadiusPx',$static).GetRawConstantValue()
    Add-Type -TypeDefinition @"
#nullable enable
using System;
public static class DoorPoseFixture {
    class Level { }
    class Sprite { public double x, y; }
    class Entity {
        public Level? _level;
        public int cx, cy, life = 1;
        public double xr, yr;
        public bool destroyed = false;
        public Sprite spr = new();
    }
    class GhostKing : Entity { }
    static class ModEntry {
        internal static Entity? me;
        internal static GhostKing[] clients = Array.Empty<GhostKing>();
        $ghost
    }
    static T SafeRead<T>(Func<T> read, T fallback) => read();
    static double DoorProximityRadiusSq;
    $entity
    $door
    public static bool[] Observe(double radius) {
        var level = new Level();
        var king = new GhostKing { _level = level, cx = 4, cy = 0, yr = 0 };
        ModEntry.clients = new[] { king };
        DoorProximityRadiusSq = radius * radius;
        king.xr = (radius - 1) / 24 - king.cx;
        king.spr.x = radius + 40;
        bool rawInside = IsAnyPlayerNearby(level, 0, 0);
        king.xr = (radius + 1) / 24 - king.cx;
        king.spr.x = radius - 40;
        bool rawOutside = IsAnyPlayerNearby(level, 0, 0);
        king.cx = king.cy = 0; king.xr = 0; king.yr = radius / 24;
        king.spr.y = radius + 1;
        bool onBoundary = IsAnyPlayerNearby(level, 0, 0);
        king.destroyed = true;
        bool retired = IsAnyPlayerNearby(level, 0, 0);
        ModEntry.me = new Entity { _level = level };
        bool localInside = IsAnyPlayerNearby(level, 0, 0);
        return new[] { rawInside, rawOutside, onBoundary, retired, localInside };
    }
}
"@
    $observed = [DoorPoseFixture]::Observe($radius)
    Check ($observed[0] -and !$observed[1] -and $observed[2] -and !$observed[3] -and $observed[4]) 'door autoclose uses raw remote feet at the inclusive radius, including when the sprite is on the other side'
}
$cancel = [Threading.CancellationTokenSource]::new()
try {
    $node = Make-Host
    $nodeType.GetField('_useSteamTransport',$instance).SetValue($node,$false)
    $nodeType.GetField('LimitPositionOffers',$static).SetValue($null,$true)
    $peer = New-MemoryPeer $node
    $peer.Stream.Park = [Threading.Tasks.TaskCompletionSource]::new([Threading.Tasks.TaskCreationOptions]::RunContinuationsAsynchronously)
    $clock.Ticks=0
    $node.TickSend(1,2,1,'A|B')
    Check ((Property $node PositionAdmissions) -eq 1 -and (Property $node PositionWrites) -eq 0 -and
        (Base-Pose $peer.Stream.LastLine) -ceq '1|1|2|1|A/B|1') 'first six wire fields admitted before physical completion'
    $clock.Ticks=$period
    $node.TickSend(2,2,1,'A|B') # busy semaphore
    $clock.Ticks++
    $node.TickSend(3,2,-1,'A|B')
    Check ((Property $node PositionOffers) -eq 3 -and (Property $node PositionAdmissions) -eq 1 -and
        (Property $node PositionSupersessions) -eq 1) 'busy TCP retains a replaceable newest pose'
    $null=$peer.Stream.Park.TrySetResult()
    Check ($peer.SendLock.Wait(3000)) 'parked write releases transport admission'
    $null=$peer.SendLock.Release()
    $clock.Ticks=2*$period
    $node.TickSend(3,2,-1,'A|B')
    Check ((Base-Pose $peer.Stream.LastLine) -ceq '1|3|2|-1|A/B|3' -and (Property $node PositionWrites) -eq 2) 'retry writes newest turn with original wire grammar'
    # Use the real budget with its capacity already exhausted. Reset its window as if it had elapsed.
    $budgetField=$nodeType.GetField('_realtimePacketBudget',$instance)
    $budget=[Activator]::CreateInstance($budgetField.FieldType,$instance,$null,@(64,60000.0),$null)
    $budgetField.SetValue($node,$budget)
    $spent=$budget.GetType().GetMethod('TryConsume',$instance).Invoke($budget,@(64))
    $clock.Ticks=3*$period; $node.TickSend(4,2,-1,'A|B')
    $clock.Ticks++; $node.TickSend(5,2,1,'A|B')
    Check ($spent -and $budget.GetType().GetProperty('DroppedPackets',$instance).GetValue($budget) -eq 1 -and (Property $node PositionAdmissions) -eq 2) 'real budget rejects a due write before transport admission'
    $budget.GetType().GetField('_windowStartedTicks',$instance).SetValue($budget,0L)
    $clock.Ticks=4*$period; $node.TickSend(5,2,1,'A|B')
    Check ((Base-Pose $peer.Stream.LastLine) -ceq '1|5|2|1|A/B|5' -and (Property $node PositionWrites) -eq 3) 'newest budget-rejected pose is delivered at the next deadline'
    foreach ($fps in 30,60,144,240) {
        $node=Make-Host
        $peer=New-MemoryPeer $node
        for ($i=0; $i -lt 2*$fps; $i++) {
            $clock.Ticks=[long][Math]::Floor([double]$i * [Diagnostics.Stopwatch]::Frequency / $fps)
            $node.TickSend($i,2,1,'A')
        }
        Check ((Property $node PositionOffers) -eq 2*$fps -and (Property $node PositionAdmissions) -eq 60 -and
            (Property $node PositionWrites) -eq 60 -and $peer.Stream.Writes -eq 60) "$fps fps over two seconds, 60 completed TCP writes"
    }
    # Hold actual sender bytes outside the transport until the receiver's new world is live.
    $clock.Ticks=0
    $sender=New-MotionSender
    $uplink=$nodeType.GetField('_steamBridge',$instance).GetValue($sender)
    $sender.TickSend(90,0,1,'B')
    Check ((Property $sender PositionWrites) -eq 0) 'PT3R joining sender waits for its baseline before labeling a pose'
    Receive-Wire $sender $true 'RESTART|baseline|0|0|0'
    $nodeType.GetField('_nextPositionSequence',$instance).SetValue($sender,40L)
    $sender.TickSend(91,0,1,'B')
    $departing=$uplink.LastPosition
    Receive-Wire $sender $true 'RESTART|begin|1|17|0|0'
    Complete-ClientPair $sender $true
    $clock.Ticks=[long]([Diagnostics.Stopwatch]::Frequency * .065)
    $sender.TickSend(42,0,1,'B')
    $paired=$uplink.LastPosition
    Check ($departing -ceq '2|91|0|1|B|41|0|0|0|00|0' -and $paired -ceq '2|42|0|1|B|42|0|0|1|11|0') 'PT3R sender carries generation zero and advances only with the paired world'
    $departingRelay=Handle (Make-Host) $departing 2
    $joiner=New-MotionSender
    Receive-Wire $joiner $true 'RESTART|baseline|7|11|25'
    $joiner.TickSend(7,0,1,'B')
    Check ($nodeType.GetField('_steamBridge',$instance).GetValue($joiner).LastPosition -ceq '2|7|0|1|B|1|0|0|7|00|0') 'PT3R late joiner uses the host baseline even when its first generation is nonzero'
    $relayCheck=Make-Host
    Check ((Handle $relayCheck $departing 2) -ceq $departing) 'timed relay preserves sender clock and paired generation'
    Check ((Handle $relayCheck '2|9|0|1|B|42|0|0|0' 2) -ceq '2|9|0|1|B|42|0|0|0') 'untimed fix-3 relay preserves absent clock'
    Check ($null -eq (Handle $relayCheck '2|99|0|1|B|43|0|0|0|?x' 2)) 'invalid sender timestamp cannot enter or forward'
    $wide = '2|40|0|1|B|43|0|0|0|0o|1'
    Check ((Handle $relayCheck $wide 2) -ceq $wide) 'new relay forwards the complete 4146 ms clock'
    foreach ($badHigh in '', '?', '00', '000000008', '0000000001') {
        Check ($null -eq (Handle $relayCheck "2|99|0|1|B|44|0|0|0|00|$badHigh" 2)) "invalid high clock word [$badHigh] rejected"
    }
    $maxClock = '2|41|0|1|B|44|0|0|0|__|________7'
    Check ((Handle $relayCheck $maxClock 2) -ceq $maxClock) 'Int64.MaxValue clock roundtrips without overflow'
    $shortClock = '2|42|0|1|B|45|0|0|0|0o'
    Check ((Handle $relayCheck $shortClock 2) -ceq $shortClock) 'tune-1 clock stays narrow across a new relay'
    $clock.Ticks = 0
    $sender = New-MotionSender
    Receive-Wire $sender $true 'RESTART|baseline|0|0|0'
    $uplink = $nodeType.GetField('_steamBridge',$instance).GetValue($sender)
    $sender.TickSend(0,0,1,'B')
    $firstLine = $uplink.LastPosition
    $clock.Ticks = [long]([Diagnostics.Stopwatch]::Frequency * 4.146)
    $sender.TickSend(40,0,1,'B')
    $secondLine = $uplink.LastPosition
    $node = Make-Host
    $clock.Ticks = 10 * [Diagnostics.Stopwatch]::Frequency
    $null = Handle $node $firstLine 2
    $startX = Read-MotionX $clock.Ticks
    $clock.Ticks += [long]([Diagnostics.Stopwatch]::Frequency * .015)
    $forward = Handle $node $secondLine 2
    Check ($startX -eq 0 -and $forward -ceq $secondLine -and (Read-MotionX $clock.Ticks) -eq 40) 'actual sender and receiver hard-land a 4146 ms gap delivered 15 ms apart'
    foreach ($steam in $false,$true) {
        $node=Make-Host
        $nodeType.GetField('_useSteamTransport',$instance).SetValue($node,$steam)
        if ($steam) {
            $peer=New-TestPeer 101 2
            $nodeType.GetField('_steamClients',$instance).GetValue($node)[2]=$peer
        } else { $peer=New-MemoryPeer $node }
        $transport=if ($steam) {'Steam'} else {'TCP'}
        $clock.Ticks=0; Queue-Line '4|0|0|1|A|1'
        $clock.Ticks=$period; Queue-Line '4|18|2|-1|A|2'
        $clock.Ticks=30*$period; Drain
        Check ((Raw) -eq 18 -and [Math]::Abs((Read-MotionX ($period + ($period -shr 1))) - 9) -lt .001) "$transport arrival before stalled game drain, actual sender ID, raw and interpolated poses"
        Queue-Line "4|20|0|1|A|3`n4|23|0|1|A|4`n4|88|0|1|A|4`n4|99|0|1|A|1`n4|NaN|0|1|A|90`n4|0|Infinity|1|A|91"
        Drain
        Check ((Raw) -eq 23 -and (Read-MotionX ($clock.Ticks+10*$period)) -eq 23) "$transport equal arrivals, duplicates, reordering and nonfinite positions"
        $relay=@('4|26|0|1|A|5',2,$null)
        $null=$nodeType.GetMethod('HandleLine',$instance).Invoke($node,$relay)
        Check ($relay[2] -ceq "2|26|0|1|A|5`n") "$transport host relay preserves accepted sequence"
        Queue-Line "ZROOM|2|A|0`n2|8|0|1|A|6`nZROOM|2|A|2"; Drain
        Check ((Raw) -eq 8 -and $null -eq (Read-MotionX 0) -and !(Displayable)) "$transport B2 incoming branch retains raw and waits for fresh display"
        Queue-Line '2|26|0|1|A|7'; Drain
        Check ((Read-MotionX 0) -eq 26) "$transport same-level branch cut"
        $mod.GetField('_net',$static).SetValue($null,$node)
        $entry = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($mod)
        $null = $mod.GetMethod('RegisterLocalDoorMarker',$instance).Invoke($entry,@('A',3))
        Check ((Raw) -eq 26 -and $null -eq (Read-MotionX 0) -and !(Displayable)) "$transport B2 local branch retains gameplay coordinates"
        $mod.GetField('_net',$static).SetValue($null,$null)
        Queue-Line 'LEVEL|2|B'; Drain
        [double]$rx=0; [double]$ry=0; [string]$poseLevel=''; [string]$announced=''
        Check ($node.TryGetRemotePosition(2,[ref]$rx,[ref]$ry,[ref]$poseLevel) -and $rx -eq 26 -and
            $poseLevel -ceq 'A' -and $node.TryGetRemoteLevelId([ref]$announced) -and $announced -ceq 'B' -and
            !(Displayable)) "$transport B2 raw coordinates keep their own level until a fresh POS"
        Queue-Line '2|70|0|1|B|8'; Drain
        Check ((Read-MotionX 0) -eq 70) "$transport level cut"
        $time = 10L * [Diagnostics.Stopwatch]::Frequency
        $fade = [Diagnostics.Stopwatch]::Frequency / 10 -as [long]
        $level = Read-Sprite $time 70
        Check ($level.Alpha -eq 0 -and $level.X -eq 70 -and (Read-Sprite ($time+$fade) 70).Alpha -eq 1) "$transport new level reveals the accepted sprite over 100 ms"
        Queue-Line "PDOWN|2|1|7|8|B`n2|66|0|1|B|9"; Drain
        Check ($null -eq (Read-MotionX 0) -and (Raw) -eq 66) "$transport downed leaves raw pose authoritative"
        $standing = Read-Sprite ($time+2*$fade-1) 66 $false
        Check ($standing.Alpha -eq 1 -and $standing.X -eq 70) "$transport standing shell stays visible until the downed view exists"
        $body = Read-Sprite ($time+2*$fade) 7 $false $false 260 $true
        Check ($body.Transition -gt $level.Transition -and $body.X -eq 7 -and $body.Alpha -eq 0 -and (Raw) -eq 66) "$transport PDOWN renders its own anchor at zero opacity"
        Queue-Line "PDOWN|2|0|7|8|B`n2|50|0|1|B|10"; Drain
        Check ((Read-MotionX 0) -eq 50) "$transport revive begins with one anchor"
        $hidden = Read-Sprite ($time+3*$fade) 7 $false $false 260 $true
        $revived = Read-Sprite ($time+3*$fade+$period) 50 $false $false 300
        Check ($hidden.Y -eq 260 -and $revived.Transition -gt $body.Transition -and $revived.X -eq 50 -and
            $revived.Y -eq 300 -and $revived.Alpha -eq 0) "$transport hidden downed-offset frame preserves revive landing at feet (Y=$($revived.Y) alpha=$($revived.Alpha))"
        $lift=$nodeType.GetMethod('SetPositionLift',$instance)
        $null=$lift.Invoke($node,@(2,$true)); Queue-Line '2|55|0|1|B|11'; Drain
        Check ($null -eq (Read-MotionX 0) -and (Raw) -eq 55) "$transport raw lift ownership"
        $rider = Read-Sprite ($time+4*$fade) 180 $false $true
        $beforePostfix = Read-Sprite ($time+5*$fade) 55
        Check ($rider.Alpha -eq 0 -and $rider.Transition -gt $revived.Transition -and $beforePostfix.X -eq 180 -and (Raw) -eq 55) "$transport distant lift pin has one final display owner and separate raw POS"
        $nodeType.GetMethod('ReleasePositionPin',$instance).Invoke($node,@(2))
        $unpin = Read-Sprite ($time+6*$fade) 55
        Check ($unpin.Alpha -eq 0 -and $unpin.X -eq 55 -and $unpin.Transition -gt $rider.Transition) "$transport an unpinned frame while RIDE is fresh reveals at the raw endpoint"
        $null=$lift.Invoke($node,@(2,$false)); Queue-Line '2|30|0|1|B|12'; Drain
        Check ((Read-MotionX 0) -eq 30) "$transport lift release starts a fresh history"
        $release = Read-Sprite ($time+7*$fade) 30
        Check ($release.Transition -eq 0 -and $release.Alpha -eq 1) "$transport RIDE off alone never starts a reveal"
        $clock.Ticks += $period
        Queue-Line "INTERTELEPORT|10|20|B`nINTERTELEPORT|10|20|B`n2|38|0|1|B|13"; Drain
        Check ([Math]::Abs((Read-MotionX ($clock.Ticks + ($period -shr 1))) - 34) -lt .001) "$transport B4 repeated teleporter-open reports preserve motion"
        Queue-Line '2|77|0|1|B|14'
        $nodeType.GetField('_cachedHostRunLaunchSequence',$instance).SetValue($node,0)
        $null=$nodeType.GetField('_worldReplayed',$instance).GetValue($node).Add($peer)
        $peer.GetType().GetField('ReadyGeneration',$instance).SetValue($peer,0L)
        $begin=$nodeType.GetMethod('BeginHostRestart',$instance)
        $generation=$begin.Invoke($node,@(17)); Drain
        Check ($null -eq (Raw) -and $null -eq (Read-MotionX 0)) "$transport same-seed restart epoch rejects already queued pose"
        Queue-Line '2|78|0|1|B|15'; Drain
        Check ($null -eq (Raw) -and $null -eq (Read-MotionX 0)) "$transport B3 POS framed and drained during pending restart"
        Queue-Line '2|79|0|1|B|16'
        Queue-Line '-4.5|-8.0'
        $node.SendLevelSeed('PrisonStart',31)
        $graphSend=$nodeType.GetMethods($instance) | Where-Object { $_.Name -eq 'SendLevelGraph' -and $_.GetParameters().Count -eq 4 }
        $graph='{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root"}]}'
        $graphSend.Invoke($node,@('PrisonStart',$graph,25L,53.0))
        $finish=$nodeType.GetMethod('FinishHostRestart',$instance)
        $ready=[Activator]::CreateInstance($finish.GetParameters()[2].ParameterType,@([Guid]::NewGuid(),7L,8,'PrisonStart'))
        Assert-Value ($finish.Invoke($node,@($generation,$null,$ready)) -and !(Property $node RestartPending)) 'host pair must be live before late delivery'
        Wait-PeerWrites $peer
        Drain
        Check ($null -eq (Raw) -and $null -eq (Read-MotionX 0)) "$transport B3 pending POS drained after restart release"
        Queue-Line $departing; Drain
        Check ($null -eq (Raw) -and $null -eq (Read-MotionX 0) -and !(Displayable)) "$transport PT3R leaving-world POS first delivered after host release cannot refill raw or display"
        Queue-Line '2|92|0|1|B|900|0|0|2'; Drain
        Queue-Line '2|93|0|1|B|901|0|0|bad'; Drain
        Queue-Line '2|94|0|bad|B|902|0|0|0'; Drain
        Check ($null -eq (Raw) -and $null -eq (Read-MotionX 0)) "$transport malformed or unpaired POS cannot enter through the legacy grammar"
        Queue-Line $paired; Drain
        Check ((Raw) -eq 42 -and (Read-MotionX 0) -eq 42) "$transport PT3R current pose survives future and malformed generations with higher sequences"
        $restart = Read-Sprite ($time+8*$fade) 42
        Check ($restart.Alpha -eq 0 -and $restart.X -eq 42 -and (Raw) -eq 42) "$transport first paired POS after restart is invisible at its new position"
        $legacy=Handle $node '2|43|0|1|B|902|2' 2
        Check ((Raw) -eq 43 -and $legacy -ceq '2|43|0|1|B|902|2') "$transport untagged protocol-101 peer keeps fix-2 acceptance and untagged relay after release"
        $currentRelay=Handle $node '2|44|0|1|B|903|2|0|1' 2
        Check ($currentRelay -ceq '2|44|0|1|B|903|2|0|1') "$transport host preserves the accepted sender generation and teleport segment on the relay"
        $node.TickSend(10,0,1,'B')
        $hostPose=if ($steam) {$nodeType.GetField('_steamBridge',$instance).GetValue($node).LastPosition} else {$peer.Stream.LastLine}
        Check ($hostPose -ceq '1|10|0|1|B|1|0|0|1|00|0') "$transport host sends its paired generation"
        Queue-Line '2|80|0|1|B|17'
        $null=$nodeType.GetMethod('RemovePendingPeerStateLocked',$instance).Invoke($node,@(2))
        if ($steam) {
            $peer=New-TestPeer 202 2
            $nodeType.GetField('_steamClients',$instance).GetValue($node)[2]=$peer
        } else { $peer=New-MemoryPeer $node }
        Drain; Queue-Line '2|3|0|-1|B|1'; Drain
        Check ((Raw) -eq 3 -and (Read-MotionX 0) -eq 3) "$transport reused id rejects departed reader and accepts sequence one"
    }
    # The exact two presenters share PlaceMotionSprite. Simulate the admitted frame
    # after ingress, before the next ready hero tick can consume the combat queue.
    foreach ($steam in $false,$true) {
        $transport=if ($steam) {'Steam'} else {'TCP'}
        foreach ($hostView in $true,$false) {
            if ($hostView) {
                $node=Make-Host
                $nodeType.GetField('_useSteamTransport',$instance).SetValue($node,$steam)
                $actor=2
            } else {
                $node=New-Client $steam
                $nodeType.GetField('ID',$instance).SetValue($node,2)
                $actor=1
            }
            $case="$transport P13 hostView=$hostView"
            $null=Handle $node "$actor|100|40|1|A|1" $actor
            $null=Read-Sprite $time 100 -actor $actor
            $null=Handle $node "PDOWN|$actor|1|8|20|A" $actor
            $before=Read-Sprite ($time+2*$fade) 100 -actor $actor
            $ko=Read-Sprite ($time+2*$fade) 100 -dialog $true -actor $actor
            Check ($before.X -eq 100 -and !$before.Preview -and $ko.Preview -and $ko.X -eq 8 -and $ko.Y -eq 20 -and $ko.Alpha -eq 1) "$case dialog shows DOWN before combat tick at 8,20 (actual $($ko.X),$($ko.Y) alpha=$($ko.Alpha))"
            $null=Handle $node "PDOWN|$actor|1|10|22|A" $actor
            $ko=Read-Sprite ($time+3*$fade) 100 -dialog $true -actor $actor
            Check ($ko.Preview -and $ko.X -eq 10 -and $ko.Y -eq 22) "$case latest anchor wins without consuming DOWN"
            $null=Handle $node "PDOWN|$actor|0|11|23|A" $actor
            $null=Handle $node "$actor|11|23|1|A|2" $actor
            $up=Read-Sprite ($time+4*$fade) 11 -dialog $true -actor $actor
            Check (!$up.Preview -and $up.X -eq 11) "$case UP in same dialog"
            $null=Handle $node "PDOWN|$actor|1|19|25|A" $actor
            $again=Read-Sprite ($time+5*$fade) 11 -dialog $true -actor $actor
            $body=Read-Sprite ($time+6*$fade) 19 -downedView $true -dialog $true -actor $actor
            Check ($again.Preview -and $again.X -eq 19 -and !$body.Preview) "$case second DOWN hands off to the ordinary view"
            $states=$null
            $got=$node.TryConsumePlayerDownStates([ref]$states)
            Check ($got -and $states.Count -eq 3 -and $states[0].IsDowned -and $states[0].X -eq 10 -and !$states[1].IsDowned -and $states[2].IsDowned -and !$node.TryConsumePlayerDownStates([ref]$null)) "$case each combat edge available exactly once"
            if ($states) {
                $release = $nodeType.GetMethod('ReleaseConsumedList',$static).MakeGenericMethod($states.GetType().GenericTypeArguments)
                $null = $release.Invoke($null,(,$states))
            }
            $null=Handle $node "LEVEL|$actor|B" $actor
            $null=Handle $node "$actor|80|40|1|B|3" $actor
            Check (!(Read-Sprite ($time+7*$fade) 80 -dialog $true -actor $actor).Preview) "$case level change releases the preview"
            $null=Handle $node "PDOWN|$actor|1|38|30|A" $actor
            Check (!(Read-Sprite ($time+7*$fade) 80 -dialog $true -actor $actor).Preview) "$case late DOWN for previous level ignored"
            $null=Handle $node "PDOWN|$actor|1|38|30|B" $actor
            Check (!(Read-Sprite ($time+7*$fade) 80 -pin $true -dialog $true -actor $actor).Preview) "$case pinned presentation has priority"
            $null=$nodeType.GetMethod('RemovePendingPeerStateLocked',$instance).Invoke($node,@($actor))
            $null=Handle $node "$actor|90|40|1|B|1" $actor
            $rejoin=Read-Sprite ($time+8*$fade) 90 -dialog $true -actor $actor
            Check (!$rejoin.Preview -and $rejoin.X -eq 90) "$case same slot reconnect in dialog has no stale body"
        }
    }
    $node=Make-Host
    $first=New-MemoryPeer $node 2
    $busy=New-MemoryPeer $node 3
    $null=$busy.SendLock.Wait(0)
    $clock.Ticks=0; $node.TickSend(10,0,1,'A')
    $clock.Ticks++; $node.TickSend(11,0,-1,'A')
    Check ($first.Stream.Writes -eq 1 -and $busy.Stream.Writes -eq 0 -and
        (Property $node PositionAdmissions) -eq 1) 'an available host peer receives independently of a busy peer'
    $null=$busy.SendLock.Release()
    $clock.Ticks=$period; $node.TickSend(11,0,-1,'A')
    Check ((Base-Pose $busy.Stream.LastLine) -ceq '1|11|0|-1|A|2' -and $busy.Stream.LastLine -ceq $first.Stream.LastLine -and
        (Property $node PositionSupersessions) -eq 1 -and (Property $node PositionWrites) -eq 3) 'partial fanout retries the newest pose and counts successful writes per peer'
    foreach ($steam in $false,$true) {
        $node=New-Client $steam
        $nodeType.GetField('ID',$instance).SetValue($node,3)
        $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
        $peer=$null
        Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
        $clock.Ticks=0; Queue-Line '2|4|0|1|A|6' 1
        $clock.Ticks=$period; Queue-Line '2|12|0|-1|A|7' 1
        $clock.Ticks=20*$period; Drain
        $transport=if ($steam) {'Steam'} else {'TCP'}
        Check ((Raw) -eq 12 -and [Math]::Abs((Read-MotionX ($period + ($period -shr 1))) - 8) -lt .001) "$transport client preserves relayed peer ID and original arrival stamps"
        Queue-Line '2|950|0|1|A|950|0|0|0' 1
        Queue-Line 'RESTART|begin|1|17|0|0' 1
        Queue-Line '2|77|0|1|A|8' 1; Drain
        Check ((Property $node RestartPending) -and $null -eq (Raw) -and $null -eq (Read-MotionX 0)) "$transport B3 client rejects leaving-world POS after BEGIN"
        Complete-ClientPair $node $steam
        Queue-Line $departingRelay 1; Drain
        Check ($null -eq (Raw) -and $null -eq (Read-MotionX 0)) "$transport PT3R old host relay first delivered after client commit cannot refill raw or display"
        Queue-Line $currentRelay 1; Drain
        Check ((Raw) -eq 44 -and (Read-MotionX 0) -eq 44) "$transport PT3R committed client accepts its current generation below the old queued 950"
    }
    foreach ($steam in $false,$true) {
        $transport=if ($steam) {'Steam'} else {'TCP'}
        $hostNode=Make-Host
        $nodeType.GetField('_useSteamTransport',$instance).SetValue($hostNode,$steam)
        if ($steam) {
            $clients=$nodeType.GetField('_steamClients',$instance).GetValue($hostNode)
            $clients[2]=$oldPeer=New-TestPeer 202 2
            $clients[3]=New-TestPeer 303 3
        } else {
            $oldPeer=New-MemoryPeer $hostNode 2
            $null=New-MemoryPeer $hostNode 3
        }
        $oldLine=Handle $hostNode '2|4|0|1|A|83' 2
        $cleanup=if ($steam) {'CleanupHostSteamClient'} else {'CleanupHostClient'}
        $null=$nodeType.GetMethod($cleanup,$instance).Invoke($hostNode,@($oldPeer))
        if ($steam) { $clients[2]=New-TestPeer 404 2 } else { $null=New-MemoryPeer $hostNode 2 }
        $newLine=Handle $hostNode '2|11|0|1|A|1' 2
        $nextLine=Handle $hostNode '2|15|0|1|A|2' 2
        $node=New-Client $steam
        $nodeType.GetField('ID',$instance).SetValue($node,3)
        $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
        $peer=$null
        $clock.Ticks=0; Queue-Line $oldLine 1; Drain
        $clock.Ticks=$period; Queue-Line $newLine 1; Drain
        Check ((Raw) -eq 11 -and (Read-MotionX $period) -eq 11) "$transport B3 surviving client accepts replacement slot sequence one and snaps"
        $clock.Ticks=2*$period; Queue-Line $oldLine 1; Drain
        Check ((Raw) -eq 11) "$transport B3 delayed departed relay is ignored"
        Queue-Line $nextLine 1; Drain
        Check ((Raw) -eq 15 -and [Math]::Abs((Read-MotionX ($clock.Ticks + ($period -shr 1))) - 13) -lt .001) "$transport B3 old relay cannot overwrite replacement"

        $node=Make-Host
        $peer=New-MemoryPeer $node
        # Capture the real client's producer output without opening a socket or initializing the SDK.
        $sender=New-MotionSender
        Receive-Wire $sender $true 'RESTART|baseline|0|0|0'
        $uplink=$nodeType.GetField('_steamBridge',$instance).GetValue($sender)
        $clock.Ticks=0; $sender.TickSend(10,0,1,'A')
        $pre=Handle $node $uplink.LastPosition 2
        $teleCalls=Calls $mod.GetMethod('ApplyReceivedBossHeroTeleport',$instance)
        $mark=$nodeType.GetMethod('MarkPositionTeleport',$instance)
        if ($mark -and [array]::IndexOf($teleCalls,'MarkPositionTeleport') -gt [array]::IndexOf($teleCalls,'setPosPixel')) {
            $null=$mark.Invoke($sender,$null)
        } else { $null=$nodeType.GetMethod('ForceNextPosition',$instance).Invoke($sender,$null) }
        $clock.Ticks++; $sender.TickSend(18,0,1,'A')
        $firstJump=$uplink.LastPosition
        $clock.Ticks+=$period; $sender.TickSend(20,0,1,'A')
        # Lose the first marked datagram. The next packet must still cut both host and relayed histories.
        $relayedJump=Handle $node $uplink.LastPosition 2
        Check ((Raw) -eq 20 -and (Read-MotionX 0) -eq 20 -and $firstJump -ne $pre) "$transport B4 applied small teleport survives a dropped first POS at the host"
        $node=New-Client $steam
        $teleports=$nodeType.GetField('_pendingBossHeroTeleports',$instance)
        $teleports.SetValue($node,$teleports.FieldType.GetConstructor($instance,$null,[type[]]@([int]),$null).Invoke(@(16)))
        $nodeType.GetField('ID',$instance).SetValue($node,3)
        $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
        $peer=$null
        Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
        $clock.Ticks=0; Queue-Line $pre 1; Drain
        $null = Read-Sprite 0 0
        $clock.Ticks=$period; Queue-Line $relayedJump 1; Drain
        Check ((Read-MotionX 0) -eq 20) "$transport B4 surviving peer snaps on relayed teleport"
        $teleport = Read-Sprite $period 20
        Check ($teleport.Transition -gt 1 -and $teleport.Alpha -eq 0 -and $teleport.X -eq 20) "$transport relayed teleport reanchors while transparent"
        Queue-Line 'BOSSHEROTELE|1|18|0|1' 1; Drain
        Check ((Read-MotionX (3*$period)) -eq 20) "$transport B4 received boss command leaves the other avatar's history intact"
    }
    $empty=Make-Host
    foreach ($steam in $false,$true) {
        $node=Make-Host
        $transport=if ($steam) {'Steam'} else {'TCP'}
        $nodeType.GetField('_useSteamTransport',$instance).SetValue($node,$steam)
        if ($steam) {
            $peer=New-TestPeer 101 2
            $nodeType.GetField('_steamClients',$instance).GetValue($node)[2]=$peer
        } else { $peer=New-MemoryPeer $node }
        $clock.Ticks=0; Queue-Line '2|0|0|1|B|1'; Drain
        $null=Read-Sprite 0 0
        $hz=[Diagnostics.Stopwatch]::Frequency; $blinks=0; $peak=0.0; $seq=1
        $releasePin=$nodeType.GetMethod('ReleasePositionPin',$instance)
        for($f=1; $f -le 114; $f++) {
            $clock.Ticks=[long][Math]::Floor($f*$hz/60)
            # Board, ride 48 px vertically, release, hop/re-pin, then dash across the stopped lift.
            $y=[math]::Clamp(($f-20)*2,0,48)
            $x=[math]::Clamp(($f-72)*14,0,168)
            if($f % 2 -eq 0){
                $seq++
                $stamp=[long][Math]::Floor(1000*$f/60)
                $digits='0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_'
                $low=[string]$digits[($stamp -shr 6) -band 63]+$digits[$stamp -band 63]
                Queue-Line "2|$x|$y|1|B|$seq|0|0|0|$low|0"; Drain
            }
            if($f -eq 12){$lift.Invoke($node,@(2,$true))}
            if($f -eq 106){$lift.Invoke($node,@(2,$false))}
            $draw=Read-Sprite $clock.Ticks $x $true $false $y
            if(($f -ge 18 -and $f -lt 50) -or ($f -ge 56 -and $f -lt 62)){
                $draw=Read-Sprite $clock.Ticks $x $false $true ($y-.2)
            } else {$releasePin.Invoke($node,@(2))}
            if($f -ge 12 -and $draw.Alpha -lt 1){$blinks++}
            if($f -ge 72){$peak=[Math]::Max($peak,[Math]::Abs($x-$draw.X))}
        }
        Check ($blinks -eq 0) "$transport ride and hop, partially or fully invisible frames=$blinks"
        Check ($peak -le 24) "$transport held unpinned lift dash, peak drawn-to-true px=$peak"
        $wall=[Func[int,int,bool]]{param($cx,$cy) $cx -eq 8}
        $clock.Ticks += $hz
        $seq++; Queue-Line "2|240|48|1|B|$seq"; Drain
        $crossed=$false; $hiddenAtEnd=$false
        for($f=0;$f -le 60;$f++){
            $at=$clock.Ticks+[long][Math]::Floor($f*$hz/60)
            $draw=Read-Sprite $at 240 $true $false 48 $false $false $wall
            $crossed=$crossed -or ($draw.Alpha -gt 0 -and $draw.X -ge 192 -and $draw.X -lt 216)
            $hiddenAtEnd=$hiddenAtEnd -or ($draw.Alpha -eq 0 -and $draw.X -eq 240)
        }
        Check (!$crossed -and $hiddenAtEnd) "$transport real PresentPosition solid reader prevents visible wall crossing"
        $freshDraw=Read-Sprite ($at+1) 240 $true $false 48 $false $true $wall
        Check ($freshDraw.Alpha -eq 0 -and $freshDraw.X -eq 240) "$transport fresh shell reveals even at the last accepted pivot"
    }

    $entry=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($mod)
    $corpse=$mod.GetField('_localDeadCine',$instance)
    $corpse.SetValue($entry,[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($corpse.FieldType))
    Check (!$mod.GetMethod('IsReviverPositionValidForLocalCorpse',$instance).Invoke($entry,@($empty,2))) 'B2 revive needs a known authoritative reviver position'
    foreach ($steam in $false,$true) {
        $transport = if ($steam) { 'Steam' } else { 'TCP' }
        $node = New-Client $steam
        $nodeType.GetField('ID',$instance).SetValue($node,3)
        $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
        $peer = $null
        Receive-Wire $node $steam 'RESTART|baseline|7|0|0'
        foreach ($i in 1..5) {
            $clock.Ticks = $i * $period
            Queue-Line "2|$i|0|1|A|$($i+10)|2|10|7" 1
        }
        Queue-Line '2|88|0|1|A|998|1|10|7' 1
        Queue-Line '2|99|0|1|A|999|2|10|6' 1
        $inbox = $nodeType.GetProperty('ClientReceive',$instance).GetValue($node)
        Check ((Read-Property $inbox 'Count') -eq 1) "$transport stale generation and segment cannot displace the single coalesced slot"
        Drain
        Check ((Raw) -eq 5 -and (Read-MotionX 0) -eq 2 -and
            [Math]::Abs((Read-MotionX (4*$period + ($period -shr 1))) - 3.5) -lt .001) "$transport one callback retains four bounded, arrival-stamped interpolation samples"
        $clock.Ticks += $period
        Queue-Line '2|6|0|1|A|16|2|10|7' 1; Drain
        Check ((Raw) -eq 6) "$transport rejected high sequences leave the next current pose admissible"

        # Fourteen ordered source samples share one receive time. A malformed clock and
        # an old generation must not take the sequence watermark from the next valid line.
        $clock.Ticks += $period
        Queue-Line '2|99|0|1|A|998|2|10|7|00|00' 1
        Queue-Line '2|99|0|1|A|999|2|10|6|00|1' 1
        $digits = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_'
        foreach ($n in 0..13) {
            $seq = 17 + $n
            Queue-Line "2|$seq|0|1|A|$seq|2|10|7|0$($digits[$n])|1" 1
        }
        Check ((Read-Property $inbox 'Count') -eq 1) "$transport timed burst uses one bounded inbox item"
        Drain
        $actor = $nodeType.GetField('_remotes',$instance).GetValue($node)[2]
        $history = $actor.GetType().GetField('History',$instance).GetValue($actor)
        $samples = $history.GetType().GetField('_samples',$instance).GetValue($history)
        $ordered = @($samples | Sort-Object Item4)
        $times = @($ordered | ForEach-Object Item1)
        $oneMs = [long]([Diagnostics.Stopwatch]::Frequency / 1000)
        $spaced = @(1..11 | Where-Object { $times[$_] - $times[$_ - 1] -ne $oneMs }).Count -eq 0
        Check ((Raw) -eq 30 -and (Read-MotionX 0) -eq 19 -and
            ($ordered.Item4 -join ',') -ceq ((19..30) -join ',') -and $spaced -and
            $history.GetType().GetField('_stamp',$instance).GetValue($history) -eq 4109 -and
            $history.GetType().GetField('_arrival',$instance).GetValue($history) -eq $clock.Ticks
        ) "$transport newest raw pose and twelve source-timed endpoints survive same-arrival coalescing"

        $mod.GetField('_net',$static).SetValue($null,$node)
        $entry = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($mod)
        $door = $mod.GetMethod('RegisterLocalDoorMarker',$instance)
        try {
            Queue-Line '2|40|0|1|A|40|2|10|7|00|2' 1; Drain
            Check ((Raw) -eq 40) "$transport paired POS 40 applied before the room change"
            Queue-Line '2|42|0|1|A|42|2|10|7|02|2' 1
            $door.Invoke($entry,@('A',1))
            Queue-Line '2|41|0|1|A|41|2|10|7|01|2' 1; Drain
            $x = Raw
            Check ($x -eq 40 -and $null -eq (Read-MotionX 0) -and !(Displayable)) "$transport room change with 42 queued rejects delayed 41 (raw=$x, expected 40)"
            Queue-Line '2|43|0|1|A|43|2|10|7|03|2' 1; Drain
            Check ((Raw) -eq 43 -and (Read-MotionX 0) -eq 43) "$transport fresh 43 starts display history in the new room"

            Queue-Line '2|51|0|1|A|51|0|50|7' 1
            $door.Invoke($entry,@('A',2))
            Queue-Line '2|900|0|1|A|900|2|10|7' 1; Drain
            $x = Raw
            Check ($x -eq 43 -and $null -eq (Read-MotionX 0)) "$transport room change retains queued slot 50 against old slot 10 (raw=$x, expected 43)"
            Queue-Line '2|52|0|1|A|52|0|50|7' 1; Drain
            Check ((Raw) -eq 52 -and (Read-MotionX 0) -eq 52) "$transport fresh replacement-slot pose starts its own display history"

            # Sequenced records without a bounded level key use the reliable FIFO.
            Queue-Line '2|54|0|1||54|0|50|7' 1
            $door.Invoke($entry,@('A',3))
            Queue-Line '2|53|0|1|A|53|0|50|7' 1; Drain
            $x = Raw
            Check ($x -eq 52 -and $null -eq (Read-MotionX 0)) "$transport queued FIFO pose protects its sequence across a room change (raw=$x, expected 52)"
            Queue-Line '2|56|0|1|A|56|0|50|7' 1
            $door.Invoke($entry,@('A',4))
            Queue-Line ('2|55|0|1|' + ('A' * 257) + '|55|0|50|7') 1; Drain
            $x = Raw
            Check ($x -eq 52 -and $null -eq (Read-MotionX 0)) "$transport delayed oversized FIFO pose respects the room sequence floor (raw=$x, expected 52)"
            Queue-Line '2|57|0|1|A|57|0|50|7' 1; Drain
            Check ((Raw) -eq 57 -and (Read-MotionX 0) -eq 57) "$transport fresh pose survives both FIFO order checks"
        } finally {
            $mod.GetField('_net',$static).SetValue($null,$null)
        }
    }

    $sources=@(Get-ChildItem -LiteralPath "$repo/src/Presence" -File -Recurse -Filter '*.cs' | ForEach-Object FullName)
    $layer=& "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources
    $foreign=@($layer.GetReferencedAssemblies() | Where-Object { $_.Name -notin 'System.Runtime','System.Collections','System.Private.CoreLib' })
    Check ($sources.Count -gt 0 -and $foreign.Count -eq 0) 'G-LAYER presence sources build in isolation with framework references only'

    # Inspect the built call sites. The real Boot and Hero entry points call into HashLink,
    # so execution of these adapters and final sprite placement is reserved for game rows.
    . "$PSScriptRoot/fixtures/Test-KingWeaponPose.ps1"
    . "$PSScriptRoot/fixtures/Test-PartnerSprite.ps1"
    Test-PartnerSprite
    . "$PSScriptRoot/fixtures/Test-PartnerVelocity.ps1"
    Test-PartnerVelocity
    Test-DoorPose ($assembly.GetType('DeadCellsMultiplayerMod.Interaction.InteractionSync',$true))
    $bow=$assembly.GetType('DeadCellsMultiplayerMod.Ghost.KingWeaponHooks').GetMethod('Hook_BaseBow_onExecute',$static)
    $kingAdapter=$assembly.GetType('DeadCellsMultiplayerMod.Ghost.KingWeapon').GetMethod('WithKingContext',$instance)
    Check ((Test-KingWeaponPose) -and (Calls $bow) -contains 'WithKingContext' -and
        (Calls $kingAdapter) -contains 'ApplyKingSkin') 'B1 native bow and legacy weapon scopes use raw sprite and restore display and Hero on throw'
    $heroUpdate=$mod.GetMethods($instance) | Where-Object Name -like '*.IOnHeroUpdate.OnHeroUpdate'
    $heroCalls=Calls $heroUpdate
    $bootCalls=Calls $mod.GetMethod('hook_boot_update',$instance)
    $titleCalls=Calls $sessionType.GetMethod('AddMenuHook',$static)
    $mainMenuCalls=Calls $sessionType.GetMethod('MainMenuHook',$static)
    $bootstrapCalls=Calls $mod.GetMethod('EnsureCoopRuntimeBootstrap',$instance)
    Check ($mainMenuCalls -contains 'PumpTitlePresence' -and $mainMenuCalls -notcontains 'PumpSteamCallbacksForOverlay' -and
        $titleCalls -contains 'PumpTitlePresence') 'B5 main menu and nested add-menu share the guarded Steam drain'
    Check ($heroCalls -contains 'EnsureCoopRuntimeBootstrap' -and $bootstrapCalls -contains 'ResetLocalHeroPositionSendCache' -and
        $bootstrapCalls -notcontains 'SendHeroCoords' -and $bootstrapCalls -notcontains 'TickSend') 'B5 hero bootstrap forces the frame producer without sampling a second pose'
    $frameCalls=Calls $mod.GetMethod('OnFrameUpdate',$instance)
    $presentCalls=Calls $mod.GetMethod('RunFramePresence',$instance)
    Check ($bootCalls -notcontains 'ProcessMainThreadQueue' -and $titleCalls -contains 'PumpTitlePresence' -and
        @($frameCalls | Where-Object { $_ -ceq 'Run' }).Count -eq 1) 'compiled Boot, menu and OnFrameUpdate use one guarded drain'
    Check ($heroCalls -notcontains 'SendHeroCoords' -and $heroCalls -notcontains 'ReceiveGhostCoords' -and
        $presentCalls -contains 'SendHeroCoords' -and $presentCalls -contains 'PresentRemotePresence') 'compiled frame adapter owns ordinary position sampling and presentation'
    $entry=$mod.GetMethod('PresentRemotePresence',$instance)
    $sceneWrites=@([HarmonyLib.PatchProcessor]::GetOriginalInstructions($entry) | Where-Object {
        $_.opcode.Name -eq 'stsfld' -and $_.operand.Name -eq 's_dialogPresence'
    })
    $sceneReset=@([HarmonyLib.PatchProcessor]::GetOriginalInstructions($mod.GetMethod('RunFramePresence',$instance)) | Where-Object {
        $_.opcode.Name -eq 'stsfld' -and $_.operand.Name -eq 's_dialogPresence'
    })
    $finish=[array]::IndexOf($presentCalls,'FinishDialogPoses')
    Check ($sceneWrites.Count -eq 1 -and $sceneReset.Count -eq 1 -and
        $finish -gt [array]::IndexOf($presentCalls,'PresentRemotePresence') -and
        $finish -lt [array]::IndexOf($presentCalls,'UpdateLabels') -and
        (Calls $mod.GetMethod('PlaceRemoteSprite',$static)) -contains 'PlaceMotionSprite' -and
        (Calls $mod.GetMethod('ReceiveGhostCoords',$instance)) -contains 'PlaceMotionSprite') 'P13 both scene presenters reach placement before KO and labels'
    $positionCalls=Calls $nodeType.GetMethod('PresentPosition',$instance)
    $ready=[array]::IndexOf($heroCalls,'TryGetReadyLocalHero')
    Check ($ready -ge 0 -and [array]::IndexOf($heroCalls,'UpdateFakeDeathFlow') -gt $ready -and
        $presentCalls -notcontains 'UpdateFakeDeathFlow' -and $positionCalls -notcontains 'TryConsumePlayerDownStates' -and
        @($positionCalls | Where-Object { $_ -eq 'Enter' }).Count -eq 1) 'P13 placement uses one lock and combat remains behind readiness'
    Check ($ready -ge 0 -and [array]::IndexOf($heroCalls,'ReceiveGhostWeapons') -gt $ready -and
        [array]::IndexOf($heroCalls,'ReceiveGhostAttacks') -gt $ready -and $presentCalls -notcontains 'ReceiveGhostWeapons' -and
        $presentCalls -notcontains 'ReceiveGhostAttacks') 'compiled KingWeapon replay stays in the guarded hero path'
    if ($failures.Count) { throw "$($failures.Count) motion checks failed, $cases passed" }
    Write-Host "Position transport and frame checks: $cases passed"
} finally {
    $cancel.Cancel(); $cancel.Dispose()
    $current.SetValue($null,$null)
}
