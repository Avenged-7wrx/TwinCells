[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# The mod reads both presentation switches once per process. A plain run covers every playout
# variant with both clocks: the five other combinations in their own processes, then the default
# here. With either variable set, only that combination runs.
$otherModes = @()
if ($null -eq $env:TC_PLAYOUT_VARIANT -and $null -eq $env:TC_PRESENCE_FRAME_CLOCK) {
    foreach ($mode in @('A','1'),@('B','0'),@('B','1'),@('C','0'),@('C','1')) {
        Write-Host "MODE variant=$($mode[0]) frameClock=$($mode[1])"
        $env:TC_PLAYOUT_VARIANT, $env:TC_PRESENCE_FRAME_CLOCK = $mode
        try {
            & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir
            if ($LASTEXITCODE) { $otherModes += "$($mode[0])/$($mode[1])" }
        } finally { $env:TC_PLAYOUT_VARIANT = $env:TC_PRESENCE_FRAME_CLOCK = $null }
    }
    Write-Host 'MODE variant=A frameClock=0 (default)'
}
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
    $byRef=[double].MakeByRefType()
    $sig=[type[]]@([long],$byRef,$byRef,[Func[int,int,bool]])
    if ($sample.GetType().GetMethod('Read',$instance,$null,$sig,$null).Invoke($sample,$read)) {return $read[1]}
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
function Test-CursorPose {
    # Use the real decoder, motion clock, folded snapshots and weapon FIFO. Stub the
    # native display leaves in this fresh process only, after the other placement tests.
    $tmp = [IO.Directory]::CreateTempSubdirectory('tc-cursor-').FullName
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore',
            '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
        $path = "$RefDir/$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$tmp/GameProxy.dll"
    $source = "$tmp/CursorPose.cs"
    @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TwinCells.Presence;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;

public static class CursorPose
{
    static readonly List<(bool Ok, string Name)> rows = new();
    static void Check(bool ok, string name) => rows.Add((ok,name));
    static long Ms(int n) => n * Stopwatch.Frequency / 1000;
    static long now, start = Stopwatch.Frequency;
    static NetNode node = null!;
    static IDictionary peers = null!;
    static object Peer => peers[1]!;
    static object Field(object obj,string name) => AccessTools.Field(obj.GetType(),name).GetValue(obj)!;
    static PositionHistory History => (PositionHistory)Field(Peer,"History");
    static void Feed(string line) => node.HandleLine(line,1,out _);
    static void Pose(int seq, int ms, int x, int dir = -1)
    {
        Span<char> stamp = stackalloc char[12];
        int n = PositionHistory.WriteClock(ms,stamp);
        Feed($"1|{x}|0|{dir}|A|{seq}|0|0|0|{stamp[..n]}");
    }
    static void Reset(int jitter = 40, int end = 12, int dir = -1)
    {
        peers.Clear();
        now=start;
        Pose(1,0,0,1);
        now+=Ms(32+jitter);
        Pose(2,32,end,dir);
    }
    // TrackClock slews the floor by 2.5 ms/s. Pin its outputs for exact tick boundaries.
    // Other scenarios, including the negative floor case, use the actual estimator.
    static void SetClock(int jitter)
    {
        AccessTools.Field(typeof(PositionHistory),"_floor").SetValue(History,0d);
        AccessTools.Field(typeof(PositionHistory),"_jitter").SetValue(History,(double)Ms(jitter));
    }
    static NetNode.RemoteSnapshot Take(bool ack=true)
    {
        node.TryConsumeRemoteSnapshot(out var frames);
        try {
            var f=frames[0];
            if (ack && f.HasAnim) node.AckAnimation(f.Id);
            return f;
        } finally { NetNode.ReleaseConsumedList(frames); }
    }
    static readonly bool delayed = PositionHistory.Variant=='C';
    // A press waits 50 ms for its turn, measured from the turn's own receipt. The reader
    // folds later confirmations into the same inbox item during a long frame.
    static void TurnWindow()
    {
        var dispatch=AccessTools.Method(typeof(NetNode),"DispatchReceivedLine");
        void Receive(string line)
        {
            var admitted=(System.Threading.Tasks.ValueTask)dispatch.Invoke(node,[line,now,1,null])!;
            admitted.GetAwaiter().GetResult();
        }
        void Arrive(int seq,int ms,int x,int dir)
        {
            Span<char> stamp = stackalloc char[12];
            int n = PositionHistory.WriteClock(ms,stamp);
            Receive($"1|{x}|0|{dir}|A|{seq}|0|0|0|{stamp[..n]}");
        }
        int seq=3; // The inbox keeps its own sequence floor across these resets.
        foreach (int turn in new[]{45,50,51,60}) {
            Reset(20,12,1);
            long bind=now;
            node.NoteQueuedAttack(1);
            now=bind+Ms(turn); Arrive(seq++,32+turn,24,-1);
            now=bind+Ms(78); Arrive(seq++,110,36,-1);
            now=bind+Ms(83);
            bool folded=node.RunOneReceive(false)!=null && node.RunOneReceive(false)==null && History.Count==4;
            int? facing=node.GetAttackFacing(1,true);
            Check(folded && facing==(turn<=50?-1:1),$"folded turn +{turn}ms confirmed +78ms facing={facing} samples={History.Count}");
        }
        // One drain can apply the press and stop at the LOOT_ line of a mob that is still dying.
        // The turn behind that line reached the reader before the press was bound.
        var inbox=(TwinCells.Network.ReceiveInbox)Field(node,"_clientReceive");
        foreach (int early in new[]{20,65,120}) {
            Reset(20,12,1);
            long press=now, bind=press+Ms(10+early);
            Receive("ATK|1|Sword|0|1|ATK");
            // A stale admission epoch keeps the loot line free of gameplay.
            bool queued=inbox.AdmitLoot("LOOT_READY|probe",17,10,-1,out _,out _)==TwinCells.Network.ReceiveInbox.Result.Accepted;
            now=press+Ms(10); Arrive(seq++,42,24,-1);
            if (early>33) { now=press+Ms(43); Arrive(seq++,75,36,-1); }
            now=bind;
            node.LootEffectsPending=static ()=>true;
            queued&=node.RunOneReceive(false)!=null && node.RunOneReceive(false)==null && inbox.Count==2;
            node.LootEffectsPending=null;
            queued&=node.TryConsumeRemoteAttacks(out var attacks) && attacks.Count==1;
            NetNode.ReleaseConsumedList(attacks);
            node.NoteQueuedAttack(1);
            queued&=node.GetAttackFacing(1,true)==1;
            now=bind+Ms(17);
            while (node.RunOneReceive(false)!=null) { }
            int? facing=node.GetAttackFacing(1,true);
            Check(queued && inbox.Count==0 && facing==-1,$"turn received {early}ms before the press is bound facing={facing} fenced={queued}");
        }
        foreach (string kind in new[]{"cut","jump","teleport","clock restart"}) {
            Reset(20,12,-1);
            long turned=now;
            bool open=History.InAttackTurnWindow(turned);
            now+=Ms(10);
            switch(kind) {
                case "cut": node.CutPositionHistory(); Pose(3,48,16); break;
                case "jump": Pose(3,48,210); break;
                case "teleport": Feed("1|16|0|-1|A|3|1|0"); break;
                default: Feed("1|16|0|-1|A|3"); break; // untimed after timed samples
            }
            Check(open && !History.InAttackTurnWindow(turned),$"turn receipt cleared on {kind}");
        }
        Reset(20,12,1);
        now+=Ms(10); Feed("1|16|0|-1|A|3");
        Check(History.InAttackTurnWindow(now) && (int)Field(Peer,"Dir")==-1,"a turn that restarts the clock keeps its own receipt");
    }
    static void Producer()
    {
        var gate=new PositionProducer();
        long step=PositionProducer.Period;
        bool Offer(long t,int dir,int x=0,int y=0,bool admit=true)
        {
            if (!gate.Offer(new(x,y,dir,"A"),t,true,false)) return false;
            gate.Finish(admit,t);
            return true;
        }
        Check(Offer(0,1) && Offer(1,-1),"stationary turn borrows one slot");
        Check(!Offer(2,-1) && !Offer(3,1) && !Offer(step,-1) && !Offer(2*step-1,1),
            "no duplicate or alternating second turn on borrowed credit");
        Check(Offer(2*step,1) && Offer(2*step+1,-1),"next ordinary slot restores turn credit");
        gate=new PositionProducer();
        Check(Offer(0,1) && Offer(step,-1) && !Offer(step+1,-1) && Offer(step+2,1),
            "due POS covers turn without spending edge credit");
        gate=new PositionProducer();
        Offer(0,1); Offer(1,1); Offer(2,1);
        Check(Offer(2+PositionProducer.Idle,1) && Offer(3+PositionProducer.Idle,-1),
            "idle heartbeat does not suppress a new turn");
        foreach (int slack in new[]{20,30})
        foreach (bool jump in new[]{false,true}) {
            gate=new PositionProducer();
            Offer(0,1); Offer(1,1); Offer(2,1);
            long idle=4*step-Ms(slack);
            bool turn=Offer(idle,1) && Offer(idle+Ms(5),-1);
            bool move=Offer(idle+Ms(22),-1,jump?0:-1,jump?-1:0);
            Check(turn && move,$"turn before {(jump?"jump":"start")} with {slack}ms to deadline");
        }
        gate=new PositionProducer();
        Check(Offer(0,1) && Offer(step,1,1) && Offer(step+1,-1,1) &&
            Offer(step+2,-1,0,0,false) && !Offer(step+3,-1,-1) && Offer(3*step,-1,-2),
            "reversal after turn gets one immediate attempt, refusal still paces replacement");
        gate=new PositionProducer();
        int writes=0,sign=1,feet=0;
        for (int ms=0;ms<6000;ms++) {
            if ((ms&1)==1) sign=-sign;
            else feet+=sign;
            if (Offer(Ms(ms),sign,feet)) writes++;
        }
        Check(writes<=182,$"alternating turns and starts stay within cadence plus two advances ({writes})");
    }
    static void Cursor()
    {
        Reset();
        SetClock(40);
        var h=History;
        var dir=AccessTools.Property(typeof(PositionHistory),"Dir");
        bool At(int value) => (int?)dir?.GetValue(h)==value;
        bool left=h.Read(now,out double x,out _) && x>0 && x<12 && At(1);
        Check(left && (int)Field(Peer,"Dir")==-1 && Take().Dir==1,"left facing, latest logical direction");
        h.Present(now,true,12,0,0,null,out _,out _,out _);
        Check(At(1),"Present returns the same left direction as Read");
        now=start+Ms(100)+Ms(8)/10;
        Check(h.Read(now,out _,out _) && At(-1) && Take().Dir==-1,"exact cursor equality uses the new direction");
        Pose(3,32,12,0);
        Check(h.Read(now,out _,out _) && At(0),"equal-stamp replacement keeps explicit zero direction");
        Reset(end:0);
        Check(Take().Dir==-1,"stationary pair overrides delayed direction");
        now+=Ms(16); Pose(3,48,-6);
        SetClock(40);
        h=History;
        int preview=Take().Dir;
        h.Present(now,true,-6,0,0,null,out var still,out _,out _);
        Check(still==0 && preview==-1 && At(-1) && Take().Dir==-1,
            "stationary facing survives first moving sample while cursor is still at rest");
        Reset(end:4,dir:1);
        now+=Ms(16); Pose(3,48,4);
        SetClock(40);
        h=History;
        preview=Take().Dir;
        h.Present(now,true,4,0,0,null,out var moving,out _,out _);
        Check(moving>0 && moving<4 && preview==1 && At(1) && Take().Dir==1,
            "finish moving toward the stop before adopting the stationary turn");
        now=start+Ms(101);
        h.Present(now,true,4,0,0,null,out var stopped,out _,out _);
        Check(stopped==4 && At(-1) && Take().Dir==-1,"face the stationary turn as the cursor reaches the stop");

        peers.Clear();
        now=start; Pose(1,0,23,1);
        h=History;
        h.Present(now,true,23,0,0,null,out _,out _,out _);
        now+=Ms(72); Pose(2,32,60);
        now+=Ms(16); Pose(3,48,60);
        SetClock(40);
        Feed("ANIM|1|land||"); Feed("ANIM|1|roll||"); Feed("ANIM|1|idle||");
        bool held=!Take().HasAnim;
        long cut=h.CutRevision, turned=start+Ms(72);
        h.Present(now,true,60,0,0,static (cx,cy)=>cx==1,out var landed,out _,out var opacity);
        Check(held && landed==60 && opacity==0 && h.Count==1,"solid blocks repayment and forces a display snap");
        Check(h.InAttackTurnWindow(turned-Ms(50)) && !h.InAttackTurnWindow(turned-Ms(51)),
            "display snap keeps the receipt of the turn");
        Check(Take().Anim=="roll" && Take().Anim=="idle" && !Take().HasAnim && h.CutRevision==cut &&
            (int)Field(Peer,"_animationNameBytes")==0,"display snap releases held shot and loop once without a cut");
        Reset();
        now=start+Ms(110);
        Check(Take().Dir==-1,"underrun uses newest direction");
    }
    static void Animations()
    {
        Reset();
        Feed("ANIM|1|hurt||"); Feed("ANIM|1|roll|5|1"); Feed("ANIM|1|walk|6|0");
        Feed("HEADANIM|1|neutral");
        var first=Take();
        Check(!first.HasAnim && first.HasHeadAnim && (int)Field(Peer,"_animationNameBytes")==24,
            "body waits, head bypasses, held names stay charged");
        now=start+Ms(104); Pose(3,64,24);
        now=start+Ms(136); Pose(4,96,36);
        SetClock(40);
        Feed("ANIM|1|idle||");
        now=start+Ms(140)+Ms(8)/10-1;
        Check(!Take().HasAnim,"one tick before the body cursor");
        now++;
        var shot=Take();
        Check((shot.Anim,shot.AnimQueue,shot.AnimG)==("roll",5,true) && (int)Field(Peer,"_animationNameBytes")==8,
            "cursor equality folds the entire due prefix, leaving only the future loop");
        Check(Take(false).Anim=="walk" && Take().Anim=="walk" && !Take().HasAnim,
            "live ack retires only the pending loop after a shot");
        now=start+Ms(205); Pose(5,165,48);
        Check(Take().Anim=="idle" && !Take().HasAnim && (int)Field(Peer,"_animationNameBytes")==0,
            "later body released once, queue charge restored");
        foreach (int jitter in new[]{4,5}) {
            Reset(jitter);
            SetClock(jitter);
            Feed("ANIM|1|land||");
            // C delays the position cursor on a clean link as well. Its edges wait for it.
            Check(Take().HasAnim==(jitter<5 && !delayed),$"jitter {jitter}ms strict bypass");
        }
        Reset(0);
        Feed("ANIM|1|land||");
        bool atOnce=Take().Anim=="land";
        // The clean C cursor trails the reader by 40 - 39.5 ms plus one send period.
        now=start+Ms(65);
        History.Read(now,out double before,out _);
        bool early=Take().HasAnim;
        now=start+Ms(66);
        History.Read(now,out double feet,out _);
        bool landed=Take().Anim=="land";
        Check(delayed ? !atOnce && !early && landed && before<12 && feet>=12 : atOnce && !early && !landed && before>=12,
            $"clean link pose and feet atOnce={atOnce} early={early} landed={landed} x={before:F2}/{feet:F2}");
        peers.Clear(); now=start; Pose(1,0,0,1);
        Feed("ANIM|1|land||");
        bool lone=Take().Anim=="land";
        peers.Clear(); Feed("1|0|0|1|A|1"); now+=Ms(33); Feed("1|12|0|1|A|2");
        Feed("ANIM|1|roll||");
        Check(lone && Take().Anim=="roll","no added delay without a timed interval to play");
        Reset();
        Feed("ANIM|1|land||");
        now+=Ms(150);
        Check(!Take().HasAnim,"150ms still held on a starved cursor");
        now++;
        Check(Take().Anim=="land" && !Take().HasAnim,"older than 150ms bypasses starvation");
        Reset();
        Feed("ANIM|1|idle||");
        Check(!node.TryGetRemoteAnim(out _,out _,out _),"primary getter also respects cursor");
        now+=Ms(151);
        Check(node.TryGetRemoteAnim(out var a,out _,out _) && a=="idle","primary getter age bypass");
        Reset();
        Take();
        now+=Ms(251);
        Feed("ANIM|1|walk||"); Feed("ANIM|1|roll||");
        bool parked=!Take().HasAnim;
        now+=Ms(151);
        Check(parked && Take().Anim=="walk" && !Take().HasAnim,"parked fold keeps only the last loop across hold");
        // Compressed first interval gives floor = -16ms, then +24ms offset gives J = 40ms.
        Reset(-16);
        now=start+Ms(88); Pose(3,64,24);
        Feed("ANIM|1|walk||");
        now=start+Ms(120); Pose(4,96,36);
        now=start+Ms(152); Pose(5,128,48);
        bool waiting=!Take().HasAnim;
        now=start+Ms(157);
        Check(waiting && Take().Anim=="walk","arrival minus the negative history floor gates body release");
        Reset();
        Feed("ANIM|1|run||");
        now+=Ms(151);
        bool once=Take().Anim=="run";
        Feed("ANIM|1|run||");
        bool repeat=!Take().HasAnim;
        now+=Ms(151);
        Check(once && repeat && Take().Anim=="run" && !Take().HasAnim,"same-loop refresh waits at its own stamp");
        Reset();
        Take();
        now+=Ms(300);
        Feed("ANIM|1|walk||");
        Pose(3,332,13);
        Check(Take().Anim=="walk","nearby clock reanchor preserves the fresh parked TCP loop");
        Reset();
        var dispatch=AccessTools.Method(typeof(NetNode),"DispatchReceivedLine");
        var admission=(System.Threading.Tasks.ValueTask)dispatch.Invoke(node,["ANIM|1|land||",now,1,null])!;
        admission.GetAwaiter().GetResult();
        now=start+Ms(104); Pose(3,64,24);
        now=start+Ms(136); Pose(4,96,36);
        SetClock(40);
        now=start+Ms(140)+Ms(8)/10;
        node.RunOneReceive(false);
        Check(Take().Anim=="land" && !Take().HasAnim,"framed arrival releases at cursor equality despite deferred decode");
        Reset();
        Feed("ANIM|1|roll||"); Feed("ANIM|1|run||");
        bool heldAtTurn=!Take().HasAnim;
        now+=Ms(16);
        Feed("1|160|0|-1|A|3|1|0");
        Check(heldAtTurn && Take().Anim=="roll" && Take().Anim=="run" && !Take().HasAnim,
            "teleport POS after a held draw retains pre-POS shot and loop");
        Reset();
        Feed("ANIM|1|walk||");
        bool oldHeld=!Take().HasAnim;
        now+=Ms(8); Pose(3,48,16);
        now+=Ms(8); Feed("ANIM|1|walk||");
        Feed("1|160|0|-1|A|4|1|0");
        Check(oldHeld && Take().Anim=="walk" && !Take().HasAnim,
            "held duplicate gets its own fresh teleport scope");
        foreach(string kind in new[]{"cut","jump","teleport","segment","level","announcement"}) {
            Reset();
            Feed("ANIM|1|walk||");
            bool held=!Take().HasAnim;
            switch(kind) {
                case "cut": node.CutPositionHistory(); Pose(3,64,16); break;
                case "jump": Pose(3,64,210); break;
                case "segment": Feed("LEVELEPOCH|1|0|1|A"); Feed("1|16|0|-1|A|3|1|0"); break;
                case "teleport":
                    now+=Ms(8); Pose(3,48,16); // proves the held edge predates the last old-segment POS
                    Feed("1|160|0|-1|A|4|1|0"); break;
                case "level": Feed("1|16|0|-1|B|3"); break;
                default: Feed("LEVEL|1|B"); Feed("ANIM|1|idle||"); Feed("1|16|0|-1|B|3"); break;
            }
            now+=Ms(151);
            if(kind=="teleport") {
                Check(held && Take(false).Anim=="walk" && Take().Anim=="walk" && !Take().HasAnim,
                    "POS-only teleport carries the newest unplayed loop until ack");
                continue;
            }
            Check(held && Take().Anim==(kind=="announcement"?"idle":null) && !Take().HasAnim,
                $"held edge cleared on {kind}, fresh scope survives");
        }
    }
    delegate (string? Name,int? Queue,bool? G,long Time) Body(NetNode net,in NetNode.RemoteSnapshot remote,
        long ticks,bool interpolate,bool queued,bool active,out int dir);
    static readonly Body? body=AccessTools.Method(typeof(NetNode),"TakePresentedBody")?.CreateDelegate<Body>();
    static void Ordinary()
    {
        Reset();
        var remote=Take();
        string? Draw()
        {
            History.Present(now,true,12,0,0,null,out _,out _,out _);
            return body==null ? null : body(node,remote,now,true,false,false,out _).Name;
        }
        Feed("ANIM|1|walk||");
        bool held=Draw()==null;
        now=start+Ms(104); Pose(3,64,24);
        Feed("ATK|1|Sword|0|11|7|ATK"); Feed("ANIM|1|run||");
        now=start+Ms(136); Pose(4,96,36);
        now=start+Ms(142);
        bool first=Draw()=="walk";
        node.AckAnimation(1);
        now=start+Ms(174); Pose(5,134,48);
        bool second=Draw()=="run";
        node.AckAnimation(1);
        node.TryConsumeRemoteAttacks(out var attacks);
        NetNode.ReleaseConsumedList(attacks);
        Check(held && first && second,"ordinary placement releases each due prefix at the current draw");
        bool repair=Draw()=="run";
        node.AckAnimation(1);
        Check(repair && Draw()==null,"early loop ack preserves later held post-attack loop repair once");
    }
    static void Allocation()
    {
        Reset();
        Feed("ANIM|1|run||");
        var queue=(Queue<(string,int?,bool?,long,bool)>)Field(Peer,"_animations");
        var loop=queue.Dequeue();
        var history=History;
        var gate=new PositionProducer();
        long send=0;
        int dir=1;
        var remote=Take();
        bool Exercise()
        {
            now=start+Ms(72);
            queue.Enqueue(loop);
            history.Present(now,true,12,0,0,null,out _,out _,out _);
            bool held=body!=null && body(node,remote,now,true,false,false,out int facing).Name==null && facing==1;
            now+=Ms(151);
            bool released=Take().Anim=="run";
            send+=PositionProducer.Period/2;
            if (gate.Offer(new(0,0,dir=-dir,"A"),send,true,false)) gate.Finish(true,send);
            return held && released;
        }
        for(int i=0;i<1000;i++) Exercise();
        bool ok=true;
        long before=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<20000;i++) ok &= Exercise();
        long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
        Check(ok && bytes==0,$"20000 warm poses, held and released snapshots with ack, bytes={bytes}");
    }
    static T Blank<T>() where T:class
    {
        var obj=(T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    static int facing;
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result=true; return false; }
    static bool Ensure(ref GhostKing __result) { __result=ModEntry.clients[0]!; return false; }
    static bool Turn(int __0) { facing=__0; return false; }
    static bool Place(NetNode net,int id,long now,double rawX,double rawY,double yOffset,bool interpolate)
    {
        placedAt=now;
        net.PresentPosition(id,now,interpolate,rawX,rawY,yOffset,null,false,false,out _,out _,out _,false,false,out _);
        return false;
    }
    static void Presenter()
    {
        Reset();
        var mod=Blank<ModEntry>();
        var ghost=Blank<GhostKing>();
        var actions=new Queue<(int,bool)>(8);
        ghost.kingWeaponsManager=Blank<KingWeaponsManager>();
        AccessTools.Field(typeof(KingWeaponsManager),"queuedActions").SetValue(ghost.kingWeaponsManager,actions);
        foreach (var name in new[]{"_remoteDowned","_pendingClientDisposeTicks"}) {
            var f=AccessTools.Field(typeof(ModEntry),name);
            f.SetValue(mod,Activator.CreateInstance(f.FieldType));
        }
        var hooks=new Harmony("TwinCells.Offline.Cursor");
        void Patch(Type t,string name,string prefix) =>
            hooks.Patch(AccessTools.Method(t,name),new HarmonyMethod(typeof(CursorPose),prefix));
        var entry=typeof(ModEntry);
        Patch(entry,"GetCurrentLevelId",nameof(Skip));
        Patch(entry,"ShouldKeepRemoteKingVisibleInRoom",nameof(Yes));
        Patch(entry,"EnsureClientKingSlot",nameof(Ensure));
        Patch(entry,"IsRemoteReviveVisibilityGraceActive",nameof(Skip));
        Patch(entry,"TryApplyRemoteWeaponUpdate",nameof(Yes));
        Patch(entry,"PlaceMotionSprite",nameof(Place));
        Patch(typeof(GhostHero),"SetLabel",nameof(Skip));
        foreach(var name in new[]{"get__level","get_spr","setPosPixel","get_destroyed"})
            Patch(typeof(dc.Entity),name,nameof(Skip));
        Patch(typeof(dc.Entity),"set_dir",nameof(Turn));
        ModEntry._net=node;
        ModEntry.me=Blank<dc.en.Hero>();
        ModEntry._ghost=Blank<GhostHero>();
        ModEntry.clients[0]=ghost;
        var other=Blank<GhostKing>();
        var otherActions=new Queue<(int,bool)>(8);
        other.kingWeaponsManager=Blank<KingWeaponsManager>();
        AccessTools.Field(typeof(KingWeaponsManager),"queuedActions").SetValue(other.kingWeaponsManager,otherActions);
        ModEntry.clients[1]=other;
        void Attack(int id,string action)
        {
            Feed($"ATK|{id}|Sword|0|11|7|{action}");
            mod.ReceiveGhostAttacks();
            mod.ReceiveGhostCoords();
        }
        mod.ReceiveGhostCoords();
        Check(facing==1,"ordinary ghost faces left endpoint, while raw pose has reversed");
        Attack(1,"INT");
        Check(facing==1 && actions.Count==1,"interrupt is not a new press");
        Attack(3,"ATK");
        Check(facing==1 && otherActions.Count==1,"other slot cannot force facing");
        Attack(1,"ATK");
        Check(facing==-1 && actions.Count==2,"queued press turns the live slot now");
        AccessTools.Field(entry,"_presenceFrameStamp").SetValue(null,ModEntry.BootFrame+1);
        mod.ReceiveGhostCoords();
        Check(facing==-1,"press keeps facing across Boot frames");
        actions.Clear(); // swing has already ended, but the cursor still trails the turn
        now+=Ms(8);
        mod.ReceiveGhostCoords();
        Check(facing==-1,"short attack cannot flip back to the pre-turn sample");
        now=start+Ms(112); Pose(3,64,24,1);
        mod.ReceiveGhostCoords();
        Check(facing==-1,"ending the override follows the turn sample at the cursor");
        now+=Ms(80);
        mod.ReceiveGhostCoords();
        Check(facing==1,"later reversal reaches the cursor after the attack");
        Reset(end:0);
        facing=Take().Dir; // The cinematic presenter writes the sprite outside the ordinary cache.
        bool turned=facing==-1;
        Reset();
        mod.ReceiveGhostCoords();
        Check(turned && facing==1,"ordinary draw restores its direction after cinematic ownership");
        Reset(end:0);
        mod.ReceiveGhostCoords();
        Check(facing==-1,"stationary ghost turns immediately");
        FrameClock(mod);
        ModEntry._net=null;
    }
    static double J(PositionHistory h) => (double)Field(h,"_jitter")*1000/Stopwatch.Frequency;
    static void Policy(char variant)
    {
        var mode=AccessTools.Field(typeof(PositionHistory),"Variant");
        Check(mode?.GetValue(null) is char v && v==variant, $"B36 policy {variant} selected");
        var saved=Environment.GetEnvironmentVariable("TC_PLAYOUT_VARIANT");
        try {
            Environment.SetEnvironmentVariable("TC_PLAYOUT_VARIANT",variant=='A'?"B":"A");
            Check(mode?.GetValue(null) is char cached && cached==variant,"B36 policy fixed after initialization");
        } finally { Environment.SetEnvironmentVariable("TC_PLAYOUT_VARIANT",saved); }
        var h=new PositionHistory();
        long period=PositionProducer.Period;
        h.Add(start,0,0,0,1);
        h.Add(start+Ms(33),8,0,33,2);
        h.Read(start+Ms(33),out _,out _);
        h.Read(start+Ms(49),out _,out _);
        double cursor=(double)Field(h,"_cursor")-start;
        double expected=Ms(49)-Ms(1)*.5-(variant=='C'?period:0);
        Check(Math.Abs(cursor-expected)<1 && PositionProducer.Rate==30 &&
              (variant=='C' ? h.Left==1 && h.Right==2 && h.Weight>0 && h.Weight<1 : h.Left==2 && h.Right==0),
              $"B36 {variant} clean cursor ticks={cursor} expected={expected}");
        if (variant=='C')
        {
            bool inside=true;
            for(int f=4;f<=240;f++)
            {
                long t=f*Stopwatch.Frequency/60;
                if((f&1)==0) h.Add(start+t,f*4,0,PositionHistory.Stamp(t),1+f/2);
                h.Read(start+t,out _,out _);
                inside &= h.Right!=0 && h.Weight is >=0 and <=1;
            }
            Check(inside,"B36 C interpolates the 30 Hz clean stream throughout 60 Hz draws");
        }

        h.Clear();
        h.Add(start,0,0,0,1);
        h.Add(start+Ms(250),96,96,250,2);
        long revision=h.CutRevision;
        Check(h.Count==2,"B36 inclusive 96px and 250ms boundaries");
        h.Add(start+Ms(251),96,-1,251,3);
        Check(h.Count==1 && h.CutRevision==revision+1,"B36 >96px cuts");
        h.Add(start+Ms(502),95,0,502,4);
        Check(h.Count==1 && h.CutRevision==revision+1,"B36 >250ms nearby reanchor");
        // Compare equal forecast ages, independent of the selected reserve.
        double Forecast(double first,double second,double third,bool vertical,int age,bool wall=false)
        {
            h.Clear();
            for(int i=0;i<3;i++) {
                double d=i==0?first:i==1?second:third;
                h.Add(start+Ms(32*i),vertical?0:d,vertical?d:0,32*i,i+1);
            }
            long t=start+Ms(64)+(variant=='C'?period:0)+Ms(1)/2;
            h.Read(t,out _,out _);
            h.Read(t+Ms(age),out double x,out double y,wall?static (cx,cy)=>cx==1:null);
            return vertical?y:x;
        }
        Check(Forecast(7,15,23,false,24)>24 && Forecast(7,15,23,false,24,true)<24,"B36 solid wall clips forecast");
        Check(Math.Abs(Forecast(0,1,3,true,16)-4.125)<.00001,"B36 vertical acceleration contributes gravity");
        double tail=Forecast(0,40,80,true,120);
        Check(tail>80 && tail<104 && Math.Abs((double)Field(h,"_cursor")-h.LatestSampleTime-Ms(32))<1,
            "B36 late batch keeps 32ms cursor and one-cell forecast");
        h.Add(start+Ms(200),81,0,96,4);
        h.Add(start+Ms(200),82,0,128,5);
        Check(h.Count==5 && h.LatestSampleTime==start+Ms(128),"B36 compressed batch keeps sender time");

        h.Clear();
        void Sample(int i)
        {
            long tick=start+i*period;
            h.Add(tick,i,0,PositionHistory.Stamp(tick-start),i+1);
            h.Present(tick,true,i,0,0,null,out _,out _,out _);
        }
        for(int i=0;i<1000;i++) Sample(i);
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=1000;i<21000;i++) Sample(i);
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        Check(bytes==0,$"B36 20000 warmed clock updates and draws bytes={bytes}");

        // The Boot stamp precedes a pose received during the native update of the same frame.
        // Its first draw spends the preview of a new sample. The next draw already repays it.
        double SecondStep(int walk)
        {
            var path=new PositionHistory();
            long boot=start+6*period-Ms(4), frame=Stopwatch.Frequency/60;
            int sent=0;
            for(int f=11;f>0;f--) {
                long at=boot-f*frame;
                for(;start+sent*period<=at;sent++) path.Add(start+sent*period,walk*sent,0,PositionHistory.Stamp(sent*period),sent+1);
                path.Present(at,true,0,0,0,null,out _,out _,out _);
            }
            path.Add(start+6*period,walk*5+30,0,PositionHistory.Stamp(6*period),7);
            path.Present(boot,true,0,0,0,null,out double shown,out _,out _);
            path.Present(boot+frame,true,0,0,0,null,out double next,out _,out _);
            return next-shown;
        }
        double burst=SecondStep(0),lunge=SecondStep(8);
        Check(burst>6.5 && lunge>12.5,FormattableString.Invariant(
            $"B36 pose received after the Boot stamp is new for one draw, burst={burst:F3} lunge={lunge:F3}"));

        // A 1 s history with two high offsets among 30 arrivals. No reader yet, hence no underflow.
        h.Clear();
        for(int i=0;i<=30;i++) {
            int offset=i==0?0:i%12==0?21:i%3==0?7:2;
            h.Add(start+Ms(i*33+offset),i,0,i*33,i+1);
        }
        double floor=(double)Field(h,"_floor")*1000/Stopwatch.Frequency;
        Check(variant=='B' ? Math.Abs(J(h)+floor-7)<.01 : Math.Abs(J(h)-11.6075)<.001,
              $"B36 rolling p90 vs peak J={J(h):F3}ms");
        if (variant!='B') return;
        h.Clear();
        for(int i=0;i<=30;i++) h.Add(start+Ms(i*33),i,0,i*33,i+1);
        h.Read(start+Ms(990),out _,out _);
        h.Read(start+Ms(1020),out _,out _);
        // A 16 ms interval arrives after its own sender instant is already behind the cursor.
        h.Add(start+Ms(1046),31,0,1006,32);
        Check(J(h)>=39.8,"B36 late sample immediately raises reserve above p90");
        for(int i=1;i<=9;i++) {
            int t=1006+i*33;
            h.Add(start+Ms(Math.Max(1046,t)),31+i,0,t,32+i);
            if(i==5) Check(J(h)>10 && J(h)<32,$"B36 gradual release J={J(h):F3}ms");
        }
        h.Add(start+Ms(1339),41,0,1339,42);
        h.Add(start+Ms(1372),42,0,1372,43);
        Check(J(h)<.1,$"B36 reserve reaches percentile after ~300ms J={J(h):F3}ms");
        h.Clear();
        for(int i=0;i<=45;i++) {
            int offset=i is >0 and <=6?20:0;
            h.Add(start+Ms(i*33+offset),i,0,i*33,i+1);
            if(i==29) Check(J(h)==20,"B36 burst remains in p90 within one second");
        }
        Check(J(h)==0,"B36 burst expires by age before ring capacity");
        h.Read(start+Ms(1485),out _,out _);
        h.Read(start+Ms(1540),out _,out _);
        h.Add(start+Ms(1558),46,0,1518,47);
        Check(J(h)>39,"B36 underflow detected even when 32ms cap masks late 33ms POS");

        bool Fast(int jitter)
        {
            SetClock(jitter);
            History.Present(now,true,12,0,0,null,out _,out _,out _);
            return (bool)Field(History,"_followingEdge");
        }
        bool StartFast()
        {
            Reset(0,12,1);
            return History.ChangeHorizontalVelocity(32,600,12);
        }
        Check(StartFast() && !Fast(10) && Fast(9) && Fast(14) && Fast(12) && !Fast(15) && !Fast(12),
              "B36 fast-X enter <10ms, leave >14ms, stable in between");
        // The stop is the end of the same run. Dropping the cue here would let the
        // ordinary cursor run on past the last moving feet.
        bool Stop() => StartFast() && Fast(9) && History.ChangeHorizontalVelocity(48,0);
        bool pinned=Stop() && Fast(11);
        now+=Ms(20);
        History.Present(now,true,12,0,0,null,out _,out _,out _);
        double stopX=(double)Field(History,"_targetX");
        Check(pinned && stopX==12 && Fast(14) && !Fast(15),$"B36 fast-X holds the stop at 10-14ms x={stopX}");
        Check(Stop() && History.ChangeHorizontalVelocity(60,600,14) && Fast(12),"B36 fast-X survives a stop and restart");
        Check(Stop() && History.ChangeHorizontalVelocity(60,-600,10) && !Fast(12) && Fast(9),"B36 fast-X reset by a turn across a stop");
        foreach(string kind in new[]{"cut","pin","down","turn","reverse","reveal"}) {
            bool entered=StartFast() && Fast(9);
            switch(kind) {
                case "cut": Pose(3,48,120,1); break;
                case "pin": History.SetPin(true); History.SetPin(false); break;
                case "down": Feed("PDOWN|1|1|12|0|A"); Feed("PDOWN|1|0|12|0|A"); break;
                case "turn": Pose(3,48,20,-1); break;
                case "reverse": History.ChangeHorizontalVelocity(48,-600,10); break;
                case "reveal": History.Reveal(); break;
            }
            if(History.Count==0) Pose(3,48,12,1);
            bool armed=History.ChangeHorizontalVelocity(49,600,kind=="cut"?120:kind=="turn"?20:12);
            Check(entered && armed && !Fast(12) && Fast(9),$"B36 fast-X reset on {kind}");
        }
    }
    // One visible minute following 2 s of pre-roll. 30 Hz stamped POS, 60 Hz
    // display. Score the final sprite, using the same endpoints as score_net_motion.py.
    static void Trace(char variant,string trace,int loss)
    {
        static double Path(double frame)
        {
            double at=frame%300;
            if(at>150) at=300-at;
            return 4*Math.Clamp(at-30,0,60)+12*Math.Clamp(at-90,0,20)+2*Math.Clamp(at-110,0,20);
        }
        long At(int f) => start+f*Stopwatch.Frequency/60;
        int[] delays={20,20,20,55,20,80,20,20};
        var h=new PositionHistory();
        var error=new double[3600];
        double sum=0,raw=0,last=0,priorStep=0,saw=0;
        // The two loss rows share a seeded permutation of the scored POS slots.
        // Do not repeatedly hit the same phase of the five-second movement cycle.
        var order=new int[1800];
        for(int i=0;i<order.Length;i++) order[i]=i;
        new Random(36).Shuffle(order);
        var edges=new HorizontalMotionEdges();
        int sendFrame=0,held=0,six=0,large=0,drops=0;
        bool over6=false,over24=false;
        long due=0;
        for(int f=0;f<=3720;f++) {
            while(sendFrame<=f) {
                int slot=sendFrame/2;
                int delay=trace=="jitter"?delays[slot%delays.Length]:0;
                long sent=At(sendFrame);
                due=Math.Max(due,sent+Ms(delay));
                if(due>At(f)) break;
                bool sentPos=(sendFrame&1)==0;
                var pose=new PositionPose(Path(sendFrame),0,sendFrame%300<150?1:-1,"A");
                sendFrame++;
                if(sentPos) {
                    if(slot>=60 && slot<1860 && order[slot-60]<18*loss) drops++;
                    else {
                        raw=pose.X;
                        h.Add(due,raw,0,PositionHistory.Stamp(sent-start),slot+1,pose.Dir);
                    }
                }
                if(edges.Observe(sent,pose,0,0,out long onset,out int speed,sentPos)) {
                    if(edges.LegacyOnset>=0)
                        h.ChangeHorizontalVelocity(PositionHistory.Stamp(edges.LegacyOnset-start),speed);
                    h.ChangeHorizontalVelocity(PositionHistory.Stamp(onset-start),speed,speed==0?null:pose.X);
                }
            }
            if(h.Count==0) continue;
            h.Present(At(f),true,raw,0,0,null,out double x,out _,out double alpha);
            if(f>=120 && f<3720) {
                if(h.Left<=0 || alpha!=1) throw new Exception("incomplete visible trace");
                double source=h.Left-1;
                if(h.Right!=0) source+=h.Weight*(h.Right-h.Left);
                double e=Math.Abs(x-Path(2*source));
                sum+=e*e;
                error[f-120]=e;
            }
            double step=x-last,travel=Path(f)-Path(f-1);
            if(f>120) {
                double residual=Math.Abs(step-travel);
                if(!over6 && residual>=6) six++;
                if(!over24 && residual>=24) large++;
                over6=residual>=6;
                over24=residual>=24;
                if(travel!=0 && Math.Abs(step)<.00001) held++;
                if(travel!=0 && travel==Path(f-1)-Path(f-2)) saw=Math.Max(saw,Math.Abs(step-priorStep));
            }
            last=x;
            priorStep=step;
        }
        Array.Sort(error);
        Check(drops==18*loss && double.IsFinite(sum),FormattableString.Invariant(
            $"B36 TRACE {variant} {trace} rms={Math.Sqrt(sum/error.Length):F3} p95={error[3419]:F3} snap6={six} snap24={large} held={held} saw={saw:F3} dropped={drops}"));
    }
    static long placedAt;
    sealed class NativeBoundary : Exception { }
    static void FrameClock(ModEntry mod)
    {
        bool enabled=Environment.GetEnvironmentVariable("TC_PRESENCE_FRAME_CLOCK")=="1";
        var type=typeof(ModEntry);
        var stamp=AccessTools.Property(type,"FrameTicks");
        var update=AccessTools.Method(type,"hook_boot_update")
            .CreateDelegate<Action<dc.Hook_Boot.orig_update,dc.Boot,double>>(mod);
        long? Boot()
        {
            // Stop before any native update, clipboard, controller or camera operation.
            try { update((self,dt)=>throw new NativeBoundary(),null!,0.016); }
            catch(NativeBoundary) { return (long?)stamp?.GetValue(null); }
            throw new Exception("native boundary skipped");
        }
        long begin=Stopwatch.GetTimestamp();
        long? first=Boot();
        now+=Ms(5);
        mod.ReceiveGhostCoords();
        bool correct=placedAt==(enabled?first:now);
        now+=Ms(8);
        mod.ReceiveGhostCoords();
        long again=placedAt;
        long? next=Boot();
        Check(stamp!=null && correct && again==(enabled?first:now) &&
              (enabled?first>=begin && next>first && next<=Stopwatch.GetTimestamp():first==null && next==null),
              $"B36 Boot and repeated ordinary draws frameClock={enabled}");

        var record=AccessTools.Method(type,"RecordPresentation")?.CreateDelegate<Action<long>>(mod);
        var dt=AccessTools.Field(type,"_presentDt");
        var frame=AccessTools.Field(type,"_presenceFrameStamp");
        if(record==null || dt==null) { Check(false,"B36 signed callback histogram"); return; }
        var lines=new List<string>();
        long tick=start,flush=Stopwatch.GetTimestamp()+10*start;
        TwinCells.Diagnostics.PerfCounters.TryFlush(lines.Add,"Host",flush);
        dt.SetValue(mod,.016);
        void Draw(int ms,int frames=1)
        {
            tick+=Ms(ms);
            frame.SetValue(null,ModEntry.BootFrame+frames);
            record(tick);
        }
        foreach(string role in new[]{"Host","Client"}) {
            lines.Clear();
            Draw(100,2); // a gap reanchors instead of adding a hitch
            for(int i=0;i<11;i++) Draw(15);
            for(int i=0;i<7;i++) Draw(16);
            Draw(18); Draw(20);
            TwinCells.Diagnostics.PerfCounters.TryFlush(lines.Add,role,flush+5*start-1);
            bool quiet=lines.Count==0;
            TwinCells.Diagnostics.PerfCounters.TryFlush(lines.Add,role,flush+=5*start);
            string? row=lines.Find(s=>s.Contains("g=PLAYOUT "));
            Check(quiet && row!=null && row.Contains($"role={role} ") && row.Contains("samples=20 ") &&
                  row.Contains("deltaUsP50=-1000 ") && row.EndsWith("deltaUsP95=2000"),
                  $"B36 signed 5s PERF {row}");
        }
    }
    public static List<(bool,string)> Run(NetNode client)
    {
        node=client;
        peers=(IDictionary)Field(node,"_remotes");
        node.MotionClock=()=>now;
        Producer();
        TurnWindow();
        Cursor();
        Animations();
        Ordinary();
        Allocation();
        char variant=Environment.GetEnvironmentVariable("TC_PLAYOUT_VARIANT") switch { "B"=>'B',"C"=>'C',_=>'A' };
        Policy(variant);
        Trace(variant,"clean",0);
        Trace(variant,"jitter",0);
        Trace(variant,"loss1",1);
        Trace(variant,"loss3",3);
        Presenter();
        return rows;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $assembly.Location + "$tmp/GameProxy.dll") -AsPartsFixture
    $view = New-Client $false
    $nodeType.GetField('ID',$instance).SetValue($view,2)
    Receive-Wire $view $false 'RESTART|baseline|0|0|0'
    foreach ($row in $fixture.GetType('CursorPose',$true)::Run($view)) {
        Check $row.Item1 $(if ($row.Item2.StartsWith('B36 ')) { $row.Item2 } else { "B35 $($row.Item2)" })
    }
}
function Test-RevivePlayout {
    # Exercise DOWN/UP and segment cuts in the actual reader. A pose from before
    # either cut cannot complete the pair needed for smooth post-revive motion.
    $fresh = $nodeType.GetMethod('HasFreshPoseSamples',$instance)
    $count = $assembly.GetType('TwinCells.Presence.PositionHistory').GetProperty('Count',$instance)
    Check ($count -and !$count.CanWrite) 'revive sample count is read only'
    foreach ($hostView in $true,$false) {
        if ($hostView) { $view=Make-Host; $actor=2 }
        else { $view=New-Client $true; $nodeType.GetField('ID',$instance).SetValue($view,2); $actor=1 }
        function Has-Pair { $fresh -and $fresh.Invoke($view,@($actor,2)) }
        $null=Handle $view "$actor|10|40|1|A|1" $actor
        $clock.Ticks+=$period
        $null=Handle $view "$actor|11|40|1|A|2" $actor
        Check (Has-Pair) "hostView=$hostView two admitted poses"
        $null=Handle $view "PDOWN|$actor|1|10|40|A" $actor
        Check ($fresh -and !(Has-Pair)) "hostView=$hostView DOWN blocks prior poses"
        $null=Handle $view "PDOWN|$actor|0|10|40|A" $actor
        $null=Handle $view "$actor|12|40|1|A|3" $actor
        Check ($fresh -and !(Has-Pair) -and $fresh.Invoke($view,@($actor,1))) "hostView=$hostView one post-UP sample"
        $clock.Ticks+=$period
        $null=Handle $view "$actor|13|40|1|A|4" $actor
        Check (Has-Pair) "hostView=$hostView second post-UP sample resumes playout"
        $nodeType.GetMethod('CutPositionHistory',$instance).Invoke($view,$null)
        Check ($fresh -and !(Has-Pair)) "hostView=$hostView world cut discards the pair"
    }

    # Compile the PDB-matched UP entry and snapshot decision with CLR properties.
    $source=Get-BuiltPoseSource 'legacy/ModEntry/ModEntry.GhostSync.cs'
    $start=$source.IndexOf('var wasUsingDownedOffset =')
    $end=$source.IndexOf('LocalView?.Invoke',$start)
    $block=$source.Substring($start,$end-$start)
    $repair=([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source).GetRoot().DescendantNodes() |
        Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and
            $_.Identifier.Text -ceq 'NeedsReviveRenderRepair' } | ForEach-Object { $_.ToString() })
    $cine=Get-BuiltPoseSource 'legacy/FakeDeath/FakeDeath.Cine.cs'
    $begin=([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($cine).GetRoot().DescendantNodes() |
        Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and
            $_.Identifier.Text -ceq 'BeginRemoteReviveVisibilityRecovery' } | ForEach-Object { $_.ToString() })
    Add-Type -CompilerOptions '/nowarn:0219,0649,8632' -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
public class ReviveView {
    static long? FrameTicks => null;
    class Sprite { public bool visible=true; public nint HashlinkPointer=1; }
    class GhostKing {
        public Sprite spr=new();
        public bool visible=true, isOutOfGame, _targetable, destroyed;
        public object _level;
        public nint MotionSprite=1;
        public object head=new();
        public void setPosPixel(double x,double y) {}
    }
    class Net {
        public bool Fresh;
        public long MotionNow() => 0;
        public bool HasFreshPoseSamples(int id,int n) => id==2 && n==2 && Fresh;
    }
    static readonly object[] clientHeads = {new object()};
    readonly bool[] clientLastDownedOffsets = {true};
    readonly Net net=new();
    readonly GhostKing[] clients={new GhostKing()};
    GhostKing client => clients[0];
    readonly GhostKing me=new();
    Net _net => net;
    const double RemoteReviveVisibilityGraceSeconds=3;
    readonly Dictionary<int,long> _remoteReviveVisibilityGraceUntilTicks=new();
    readonly HashSet<int> _remoteLastDoorMarkers=new();
    void CancelPendingClientDispose(int slot) {}
    void DisposeClientSlot(int slot,bool clearIdentity) => throw new InvalidOperationException("unexpected dispose");
    readonly (int Id, int Dir) remote=(2,1);
    readonly int index=0, drawTime=0, drawX=1, drawY=2;
    public bool Grace=true, Smooth;
    ReviveView _recovery => this;
    void RemoteResume(int id) { Resumed=true; }
    public bool Resumed;
    public int Repairs;
    bool pendingHead;
    bool IsRemoteReviveVisibilityGraceActive(int id) => Grace;
    void RestoreRemoteKingRenderAfterRevive(int i,GhostKing k,double x,double y,string why) {
        Repairs++; k.visible=k._targetable=true; k.isOutOfGame=false;
        if (k.spr!=null) k.spr.visible=true;
        if (k.head==null || clientHeads[i]==null) pendingHead=true;
    }
    void PlaceMotionSprite(Net n,int id,GhostKing k,long t,double x,double y,double off,bool interpolate,bool pin,bool down) {
        if (k.spr==null) return;
        Smooth=interpolate; k.MotionSprite=k.spr.HashlinkPointer;
    }
    void PlaceRemoteSprite(Net n,int id,GhostKing k,long t,double x,double y,double off,bool interpolate) {
        PlaceMotionSprite(n,id,k,t,x,y,off,interpolate,false,false);
    }
    $begin
    $repair
    public void Draw(bool useDownedOffset,bool fresh) {
        Smooth=Resumed=false; // Observe actual placement and resume on this draw only.
        net.Fresh=fresh;
        bool headDirty=false;
        $block
    }
    public bool RecoverUp() {
        // A stale pointer makes the initial non-interpolated placement observable.
        client.spr=new Sprite { HashlinkPointer=2, visible=false };
        client.visible=false;
        var head=client.head;
        BeginRemoteReviveVisibilityRecovery(remote.Id,index,client,drawX,drawY);
        bool ready=!clientLastDownedOffsets[index] && Repairs==1 && !Smooth &&
            client.MotionSprite==2 && client.visible && client.spr.visible && client.head==head;
        Draw(false,true);
        return ready && Repairs==1 && Smooth && Resumed;
    }
    public bool Damage(int i) {
        switch (i) {
            case 0: client.spr=null; break;
            case 1: client.visible=false; break;
            case 2: client.spr.visible=false; break;
            case 3: client.isOutOfGame=true; break;
            case 4: client.head=null; break;
            case 5: clientHeads[0]=null; break;
            case 6: client.spr=new Sprite { HashlinkPointer=2 }; break;
        }
        int before=Repairs;
        var previous=client.MotionSprite;
        Draw(false,true);
        if (i==0)
            return Repairs==before+1 && client.spr==null && client.MotionSprite==previous && !Smooth && !Resumed;
        if (i==4 || i==5) {
            bool deferred=pendingHead && (i==4 ? client.head==null : clientHeads[index]==null);
            // A later UpdateGhostHeads completes the scheduled recreation.
            client.head=clientHeads[index]=new object();
            pendingHead=false;
            if (!deferred) return false;
        }
        Draw(false,true);
        return Repairs==before+1 && Smooth;
    }
}
"@
    $shell=[ReviveView]::new()
    $shell.Draw($true,$true)
    Check (!$shell.Smooth -and $shell.Repairs -eq 0) 'downed body never interpolates'
    $shell.Draw($false,$true)
    Check (!$shell.Smooth -and $shell.Repairs -eq 1) 'snapshot offset transition restores once without smoothing'
    $shell.Draw($false,$false)
    Check (!$shell.Smooth -and $shell.Repairs -eq 1) 'grace waits for two poses without repeated repair'
    1..180 | ForEach-Object { $shell.Draw($false,$true) }
    Check ($shell.Smooth -and $shell.Resumed -and $shell.Repairs -eq 1) '180 healthy grace draws resume smoothing with no further repair'
    $i=1
    foreach ($reason in 'hidden king','hidden sprite','out of game','missing head','empty head slot','sprite changed') {
        Check ($shell.Damage($i++)) "grace repairs $reason once and re-arms"
    }
    $shell.Grace=$false
    $shell.Draw($false,$false)
    Check $shell.Smooth 'after grace ordinary interpolation needs no sample gate'
    $up=[ReviveView]::new()
    Check ($up.RecoverUp()) 'UP clears offset, restores and places once, then two fresh poses smooth with zero extra repairs'
    Check ($up.Damage(0)) 'grace requests repair for a missing sprite without fabricating, placing, smoothing or resuming'
    Check ($mod.GetField('RemoteReviveVisibilityGraceSeconds',$static).GetRawConstantValue() -eq 3.0 -and
        (Calls $mod.GetMethod('ShouldKeepRemoteKingVisibleInRoom',$instance)) -contains 'IsRemoteReviveVisibilityGraceActive') 'full three-second visibility grace retained'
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
            $facing = if ($seq % 2) { -1 } else { 1 }
            Queue-Line "2|$seq|0|$facing|A|$seq|2|10|7|0$($digits[$n])|1" 1
        }
        Check ((Read-Property $inbox 'Count') -eq 1) "$transport timed burst uses one bounded inbox item"
        Drain
        $actor = $nodeType.GetField('_remotes',$instance).GetValue($node)[2]
        $history = $actor.GetType().GetField('History',$instance).GetValue($actor)
        $samples = $history.GetType().GetField('_samples',$instance).GetValue($history)
        $ordered = @($samples | Sort-Object Item4)
        $dirs = @($ordered | ForEach-Object { if ($_.PSObject.Properties['Item5']) { $_.Item5 } })
        Check (($dirs -join ',') -ceq ((@(-1,1)*6) -join ',') -and $actor.Dir -eq 1) "$transport folded facing stays with each source sample"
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
    Test-RevivePlayout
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
    Check (@($bootCalls | Where-Object { $_ -eq 'GetTimestamp' }).Count -eq 1 -and
        $bootCalls -contains 'set_FrameTicks') 'B36 single frame timestamp in Boot'
    foreach($method in @($mod.GetMethod('ReceiveGhostCoords',$instance),
                         $mod.GetMethod('BeginRemoteReviveVisibilityRecovery',$instance),
                         $assembly.GetType('CoopSyncFixes',$true).GetMethod('PinElevatorRider',$static))) {
        $calls=Calls $method
        $target=if ($method.Name -eq 'BeginRemoteReviveVisibilityRecovery') { 'PlaceRemoteSprite' } else { 'PlaceMotionSprite' }
        $clockCalls=($calls -join ' ')
        Check ($clockCalls -match "get_FrameTicks get_HasValue MotionNow GetValueOrDefault .*$target" -and
            ($method.Name -ne 'PinElevatorRider' -or $clockCalls -match 'get_FrameTicks .*Sample .*PlaceMotionSprite')) "B36 $($method.Name) uses Boot stamp with live fallback"
    }
    $callback=Calls $mod.GetMethod('RunFramePresence',$instance)
    Check ($callback -contains 'RecordPresentation' -and
        [array]::IndexOf($callback,'RecordPresentation') -lt [array]::IndexOf($callback,'PresentRemotePresence')) 'B36 histogram samples after pump, before presentation'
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
    Test-CursorPose
    if ($failures.Count -or $otherModes) {
        throw "$($failures.Count) motion checks failed, $cases passed. Other failing modes: $(if ($otherModes) { $otherModes -join ', ' } else { 'none' })"
    }
    Write-Host "Position transport and frame checks: $cases passed"
} finally {
    $cancel.Cancel(); $cancel.Dispose()
    $current.SetValue($null,$null)
}
