# NET13 B34. Feed the built transport and drain at 60 Hz with the presenter parked through a cinematic.
# Exercise early and late consumers, then stub native leaves to verify the real ReceiveGhostCoords path.
# Run under pwsh 7 in a fresh process. No game, socket or Steam session is opened.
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
    "$PSScriptRoot/fixtures/ReceiveProbeSink.cs", "$PSScriptRoot/fixtures/TcpFixtureStream.cs",
    "$PSScriptRoot/fixtures/PositionClock.cs"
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
$ack = $nodeType.GetMethod('AckAnimation', $instance)
# Model successful presentation, leaving the preceding shot unable to clear a pending loop.
function Take-Frame($node) {
    $seen = @{}
    $frames = $null
    if ($node.TryConsumeRemoteSnapshot([ref]$frames)) {
        try {
            foreach ($f in $frames) {
                $seen[$f.Id] = if ($f.HasAnim) { "$($f.Anim)/$($f.AnimQueue)" } else { '-' }
                if ($f.HasAnim -and $ack) { $null = $ack.Invoke($node,@($f.Id)) }
            }
        }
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

# Drive the compiled snapshot and presenter with a deterministic clock. Only native leaves, visibility,
# and the success of shell creation are substituted. Observe the actual play calls and queue state.
function Test-FoldedPresentation {
    $tmp = [IO.Directory]::CreateTempSubdirectory('tc-fold-').FullName
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore',
            '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
        $path = "$RefDir/$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$tmp/GameProxy.dll"
    $source = "$tmp/AnimFold.cs"
    @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using dc.en;
using dc.tool;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using TwinCells.Network;

public static class AnimFold
{
    static readonly List<string> results = new();
    static readonly Harmony hooks = new("TwinCells.Offline.AnimFold");
    static readonly Type entry = typeof(ModEntry);
    static readonly Action<NetNode,int>? ack = AccessTools.Method(typeof(NetNode),"AckAnimation")?.CreateDelegate<Action<NetNode,int>>();
    static readonly Action<NetNode,int,string>? headAck = AccessTools.Method(typeof(NetNode),"AckHeadAnimation")?.CreateDelegate<Action<NetNode,int,string>>();
    static long now;
    static NetNode node = null!;
    static long Ms(int n) => n * Stopwatch.Frequency / 1000;
    static void Check(bool ok, string row) => results.Add((ok ? "PASS " : "FAIL ") + row);
    static object Field(object obj, string name) => AccessTools.Field(obj.GetType(),name).GetValue(obj)!;
    static void Set(object obj, string name, object value) => AccessTools.Field(obj.GetType(),name).SetValue(obj,value);
    static object State => ((IDictionary)Field(node,"_remotes"))[1]!;
    static void Feed(params string[] lines)
    {
        foreach (var line in lines) node.HandleLine(line,1,out _);
    }
    static NetNode.RemoteSnapshot Take(bool played = true)
    {
        node.TryConsumeRemoteSnapshot(out var frames);
        try {
            var f = frames[0];
            if (played && f.HasAnim) ack?.Invoke(node,f.Id);
            return f;
        } finally { NetNode.ReleaseConsumedList(frames); }
    }
    static void Reset()
    {
        ((IDictionary)Field(node,"_remotes")).Clear();
        now = 0;
        Feed("1|5|6|1|A|1");
        Take();
    }
    static void Timing()
    {
        Reset();
        Feed("ANIM|1|run||","ANIM|1|walk||","ANIM|1|roll|2|1","ANIM|1|hurt|3|0");
        var burst = Take();
        Check((burst.Anim,burst.AnimQueue,burst.AnimG) == ("hurt",3,false) && !Take().HasAnim,"burst newest tuple only");
        foreach (int age in new[]{149,150})
        {
            Reset();
            now = Ms(250-age);
            Feed("ANIM|1|hurt||","ANIM|1|roll|8|1");
            now = Ms(250);
            Feed("ANIM|1|run|9|0");
            var first = Take();
            var loop = age == 149 ? Take() : first;
            Check((age != 149 || (first.Anim,first.AnimQueue,first.AnimG) == ("roll",8,true)) &&
                  (loop.Anim,loop.AnimQueue,loop.AnimG) == ("run",9,false) && !Take().HasAnim,
                  $"consume gap=250ms shot={age}ms");
        }
        Reset();
        now = Ms(251);
        Feed("ANIM|1|idle||","ANIM|1|walk|5|1","ANIM|1|hurt||");
        Check(Take().Anim == "walk" && !Take().HasAnim,"251ms stall discards even a fresh trailing shot");
        Reset();
        now = Ms(251);
        Feed("ANIM|1|roll||");
        Check(!Take().HasAnim,"stall without a loop");
        Reset();
        now = Ms(220);
        Take();
        now = Ms(260);
        Feed("ANIM|1|hurt||");
        Check(Take().Anim == "hurt","an empty frame also advances the consume clock");
        Feed("ANIM|1|roll||","ANIM|1|walk||","ANIM|1|run||");
        Check(Take().Anim == "run" && !Take().HasAnim,"only the immediately preceding shot can lead");
        Reset();
        Feed("ANIM|1|run||","ATK|1|Sword|0|1|ATK","ANIM|1|run||");
        Check(Take().Anim == "run" && !Take().HasAnim,"cine plays the folded loop only before the attack visual");
        Check(node.TryConsumeRemoteAttacks(out var attacks) && attacks.Count == 1,"fold leaves the weapon action intact");
        NetNode.ReleaseConsumedList(attacks);
        Reset();
        now = Ms(200);
        const string shot = "ANIM|1|roll|8|1";
        var item = new ReceiveInbox.Item(shot,0,null,0,20) { Stamp = new(Ms(10),0,0,0,0,0,-1) };
        AccessTools.Method(typeof(NetNode),"HandleStampedPosition").Invoke(node,[item,1,null]);
        Feed("ANIM|1|run||");
        Check(Take().Anim == "run" && !Take().HasAnim,"framed shot uses its stamp instead of the drain clock");
        Reset();
        Feed("ANIM|1|idle||","ANIM|1|roll|6|1","ANIM|1|run|7|0");
        Check(node.TryGetRemoteAnim(out var a,out var q,out var g) && (a,q,g) == ("roll",6,true) &&
              node.TryGetRemoteAnim(out a,out q,out g) && (a,q,g) == ("run",7,false) &&
              !node.TryGetRemoteAnim(out _,out _,out _),"primary getter folds and consumes once");
    }
    // Inspect the decoder separately. Folding at presentation must not hide a
    // lost duplicate, a reordered tuple or coalescing across an attack boundary.
    static void DecodedOrder()
    {
        bool Ordered(params (string Name,int? Q,bool? G)[] expected)
        {
            int i = 0;
            foreach (ITuple edge in (IEnumerable)Field(State,"_animations"))
                if (i >= expected.Length || ((string)edge[0]!, (int?)edge[1], (bool?)edge[2]) != expected[i++])
                    return false;
            return i == expected.Length;
        }

        Reset();
        Feed("ANIM|1|roll|2|1","ANIM|1|roll|2|1","ANIM|1|hurt|3|0");
        Check(Ordered(("roll",2,true),("roll",2,true),("hurt",3,false)), "decoded roll/roll/hurt in order");
        var newest = Take();
        Check((newest.Anim,newest.AnimQueue,newest.AnimG) == ("hurt",3,false) && !Take().HasAnim,
              "only hurt presented from roll/roll/hurt");

        Reset();
        Feed("ANIM|1|roll||","ANIM|1|roll||");
        Check(Ordered(("roll",null,null),("roll",null,null)) && Take().Anim == "roll" && !Take().HasAnim,
              "two identical decoded rolls share a presentation frame");

        Reset();
        Feed("ANIM|1|walk|1|0","ANIM|1|walk|2|0","ANIM|1|walk|2|1","ANIM|1|hurt||","ANIM|1|hurt||");
        Check(Ordered(("walk",1,false),("walk",2,false),("walk",2,true),("hurt",null,null),("hurt",null,null))
              && Take().Anim == "hurt" && !Take().HasAnim,"distinct tuples and repeated shots survive until fold");

        foreach (var action in new[]{"ATK","INT"})
        {
            Reset();
            Feed("ANIM|1|run||","ATK|1|Sword|0|1|" + action,"ANIM|1|run||");
            Check(Ordered(("run",null,null),("run",null,null)) && Take().Anim == "run" && !Take().HasAnim,
                  "equal loops span " + action + " in decoder and fold once in cine");
            node.TryConsumeRemoteAttacks(out var attacks);
            NetNode.ReleaseConsumedList(attacks);
        }
    }
    static void Boundaries()
    {
        foreach (string cut in new[]{"segment","level","announcement","world","slot"})
        {
            Reset();
            Feed("ANIM|1|run||");
            bool pending = Take(false).Anim == "run" && Take(false).Anim == "run";
            Feed("ANIM|1|walk||");
            switch(cut)
            {
                case "segment": Feed("1|5|6|1|A|2|1|0"); break;
                case "slot": Feed("1|5|6|1|A|2|0|1"); break;
                case "level": Feed("1|5|6|1|B|2"); break;
                case "announcement": Feed("LEVEL|1|B","1|5|6|1|B|2"); break;
                default: AccessTools.Method(State.GetType(),"RetireWorld").Invoke(State,null); Feed("1|5|6|1|A|2"); break;
            }
            var frame = Take();
            Check(pending && frame.Anim == (cut == "segment" ? "walk" : null) && !Take().HasAnim && (cut switch {
                "segment" => (long)Field(State,"PositionSegment") == 1,
                "slot" => (long)Field(State,"PositionSlotBase") == 1,
                "level" or "announcement" => frame.LevelId == "B",
                _ => frame.LevelId == "A" }),"old offer retired, only pre-POS teleport suffix survives on " + cut);
        }
        Reset();
        Feed("ANIM|1|run||");
        Take(false);
        now = Ms(10);
        Feed("1|6|6|1|A|2","ANIM|1|run||","1|150|6|1|A|3|1|0");
        Check(Take().Anim == "run" && !Take().HasAnim,"same loop refreshed immediately before teleport POS");
        Reset();
        Feed("ANIM|1|run||");
        Take();
        now = Ms(5); Feed("ANIM|1|run||");
        now = Ms(10); Feed("1|6|6|1|A|2");
        now = Ms(12); Feed("ANIM|1|run||","1|150|6|1|A|3|1|0");
        Check(Take().Anim == "run" && !Take().HasAnim,"pending refresh repeated on both sides of last old POS");
        Reset();
        Feed("ANIM|1|roll||","ANIM|1|run||");
        now = Ms(10);
        Feed("1|6|6|1|A|2","1|150|6|1|A|3|1|0");
        Check(Take().Anim == "run" && !Take().HasAnim && (int)Field(State,"_animationNameBytes") == 0,
              "POS-only teleport keeps unplayed run once and drops the older roll");
        // The loop can already be waiting for the motion cursor when the last
        // old-segment pose arrives. TCP need never send the loop again.
        Reset();
        var history = (TwinCells.Presence.PositionHistory)Field(State,"History");
        history.Clear();
        history.Add(now,0,0,0,1,1);
        now = Ms(72);
        history.Add(now,12,0,32,2,-1);
        Feed("ANIM|1|walk||");
        bool held = !Take().HasAnim;
        now += Ms(8);
        history.Add(now,16,0,48,3,-1);
        Feed("1|160|0|-1|A|4|1|0");
        now += Ms(151);
        Check(held && Take().Anim == "walk" && !Take().HasAnim,
              "J=40 held walk survives the segment change exactly once");
        Reset();
        Feed("ANIM|1|idle||","ANIM|1|walk|7|1","ANIM|1|hurt||");
        now = Ms(10);
        Feed("1|6|6|1|A|2","1|150|6|1|A|3|1|0");
        var carried = Take();
        Check((carried.Anim,carried.AnimQueue,carried.AnimG) == ("walk",7,true) && !Take().HasAnim,
              "teleport keeps only the last unplayed loop even before a stale shot");
        foreach (bool played in new[]{false,true})
        {
            Reset();
            Feed("ANIM|1|idle||");
            bool offered = Take(played).Anim == "idle";
            now = Ms(10);
            Feed("1|6|6|1|A|2","1|150|6|1|A|3|1|0");
            Check(offered && Take().Anim == (played ? null : "idle") && !Take().HasAnim,
                  $"teleport retries an outstanding offer only until ack played={played}");
        }
        foreach (string newer in new[]{"hurt","walk"})
        {
            Reset();
            Feed("ANIM|1|run||");
            now = Ms(10); Feed("1|6|6|1|A|2");
            now = Ms(20); Feed($"ANIM|1|{newer}||","1|150|6|1|A|3|1|0");
            Check(Take().Anim == newer && !Take().HasAnim,
                  $"post-fence {newer} supersedes an unplayed loop on teleport");
        }
        Reset();
        now = Ms(251);
        Feed("ANIM|1|walk||","ANIM|1|hurt||","1|150|6|1|A|2|1|0");
        Check(Take().Anim == "walk" && !Take().HasAnim,"segment preserves stall clock and latest loop");
        Reset();
        Feed("ANIM|1|idle||");
        Take(false);
        Feed("LEVEL|1|B","ANIM|1|walk||","1|5|6|1|B|2");
        Check(Take().Anim == "walk" && !Take().HasAnim,"new loop between LEVEL and POS survives");
        Reset();
        Feed("ANIM|1|run||","HEADANIM|1|first");
        var old = Take(false);
        Feed("ANIM|1|walk||","HEADANIM|1|second");
        ack?.Invoke(node,1);
        headAck?.Invoke(node,1,old.HeadAnim!);
        var fresh = Take();
        Check(fresh.Anim == "walk" && fresh.HasHeadAnim && fresh.HeadAnim == "second","new arrivals survive an earlier ack");
        Feed("HEADANIM|1|second");
        headAck?.Invoke(node,1,fresh.HeadAnim!);
        var refresh = Take();
        Check(refresh.HasHeadAnim && refresh.HeadAnim == "second","same-name head refresh survives a stale ack");
        headAck?.Invoke(node,1,refresh.HeadAnim!);
        Check(!Take().HasHeadAnim,"head ack consumes only the presented name");
    }
    static void Bounds()
    {
        foreach (int limit in new[]{128,1024})
        {
            Reset();
            var prefix = "ANIM|1|" + new string('x',limit == 128 ? 256 : 1) + "|";
            for (int i=1;i<=limit;i++) Feed(prefix+i+"|1");
            var queued = (ICollection)Field(State,"_animations");
            bool exact = queued.Count == limit && (int)Field(State,"_animationNameBytes") == (limit == 128 ? 65536 : 2048);
            Feed("ANIM|1|idle||","ANIM|1|roll||");
            now = Ms(251);
            bool bounded = queued.Count <= limit && (int)Field(State,"_animationNameBytes") <= 65536;
            Check(exact && bounded && Take().Anim == "idle" && queued.Count == 0 &&
                  (int)Field(State,"_animationNameBytes") == 0 && !Take().HasAnim,"cap, parked loop and budget release " + limit);
            for (int i=1;i<=limit;i++) Feed(prefix+i+"|1");
            Check(queued.Count == limit && node.TryGetRemoteAnim(out var name,out var q,out var g) &&
                  name?.Length == (limit == 128 ? 256 : 1) && q == limit && g == true &&
                  !Take().HasAnim && queued.Count == 0 && (int)Field(State,"_animationNameBytes") == 0,
                  "full budget reusable and drained by primary getter " + limit);
        }
    }
    static T Blank<T>() where T:class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    static readonly HSprite sprite = Blank<HSprite>();
    static readonly AnimManager manager = Blank<AnimManager>();
    static readonly dc.String name = Blank<dc.String>();
    static string group = "", requested = "";
    static int plays, disposals;
    static bool visible, create, live, ready, acceptHead;
    static void Patch(Type t,string method,string prefix) =>
        hooks.Patch(AccessTools.Method(t,method),new HarmonyMethod(typeof(AnimFold),prefix));
    static bool Skip() => false;
    static bool Visible(ref bool __result) { __result=visible; return false; }
    static bool Destroyed(ref bool __result) { __result=!live; return false; }
    static bool Dispose() { disposals++; ModEntry.clients[0]=null!; return false; }
    static bool Ensure(ref GhostKing? __result)
    {
        if (create) __result = ModEntry.clients[0] ??= Blank<GhostKing>();
        return false;
    }
    static bool Sprite(ref HSprite __result) { __result=sprite; return false; }
    static bool Animator(ref AnimManager? __result) { __result=ready ? manager : null; return false; }
    static bool Group(ref dc.String __result) { __result=name; return false; }
    static bool Text(ref string __result) { __result=group; return false; }
    static bool Haxe(string __0, ref dc.String __result) { requested=__0; __result=name; return false; }
    static bool Play(ref AnimManager? __result)
    {
        if (requested == "custom" && !acceptHead) return false;
        group=requested;
        plays++;
        __result=manager;
        return false;
    }
    // Same calli leaf as Test-AnimRepair. Never invoke a native animation manager.
    static AnimManager Stop(AnimManager a, HaxeProxy.Runtime.Ref<bool> unused) => a;
    static IEnumerable<CodeInstruction> StopLeaf(IEnumerable<CodeInstruction> instructions)
    {
        var stop = AccessTools.Method(typeof(AnimManager),"stopOnLastFrame",[typeof(HaxeProxy.Runtime.Ref<bool>)]);
        foreach (var op in instructions)
        {
            if (op.Calls(stop))
            {
                op.opcode = System.Reflection.Emit.OpCodes.Call;
                op.operand = AccessTools.Method(typeof(AnimFold),nameof(Stop));
            }
            yield return op;
        }
    }
    static void Presenter()
    {
        Reset();
        Patch(entry,"GetCurrentLevelId",nameof(Skip));
        Patch(entry,"ShouldKeepRemoteKingVisibleInRoom",nameof(Visible));
        Patch(entry,"QueueClientDisposeWithTransition",nameof(Dispose));
        Patch(entry,"EnsureClientKingSlot",nameof(Ensure));
        Patch(entry,"IsRemoteReviveVisibilityGraceActive",nameof(Skip));
        Patch(entry,"PlaceMotionSprite",nameof(Skip));
        Patch(typeof(GhostHero),"SetLabel",nameof(Skip));
        Patch(typeof(dc.Entity),"get__level",nameof(Skip));
        Patch(typeof(dc.Entity),"get_destroyed",nameof(Destroyed));
        Patch(typeof(dc.Entity),"get_spr",nameof(Sprite));
        Patch(typeof(dc.Entity),"setPosPixel",nameof(Skip));
        Patch(typeof(dc.Entity),"set_dir",nameof(Skip));
        Patch(typeof(dc.Entity),"removeAllAffects",nameof(Skip));
        Patch(typeof(dc.h2d.Object),"get_x",nameof(Skip));
        Patch(typeof(dc.h2d.Object),"get_y",nameof(Skip));
        Patch(typeof(HSprite),"get__animManager",nameof(Animator));
        Patch(typeof(HSprite),"get_groupName",nameof(Group));
        Patch(typeof(HeroHead),"get_customHeadSpr",nameof(Sprite));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase),"ToString",nameof(Text));
        Patch(typeof(ModCore.Utilities.StringUtils),"AsHaxeString",nameof(Haxe));
        Patch(typeof(AnimManager),"play",nameof(Play));
        Patch(typeof(AnimManager),"loop",nameof(Skip));
        Patch(typeof(AnimManager),"set_genSpeed",nameof(Skip));
        hooks.Patch(AccessTools.Method(entry,"PlayGhostAnim"),transpiler:new HarmonyMethod(typeof(AnimFold),nameof(StopLeaf)));
        var mod = Blank<ModEntry>();
        foreach(string field in new[]{"_remoteDowned","_pendingClientDisposeTicks"})
            Set(mod,field,Activator.CreateInstance(AccessTools.Field(entry,field).FieldType)!);
        ModEntry._net = node;
        ModEntry.me = Blank<Hero>();
        ModEntry._ghost = Blank<GhostHero>();
        ModEntry.clients[0] = Blank<GhostKing>();
        Feed("ANIM|1|run||","HEADANIM|1|custom");
        bool Pending() => Take(false).Anim == "run" && (bool)Field(State,"HasHeadAnim") && plays == 0;
        mod.ReceiveGhostCoords();
        Check(disposals == 1 && Pending(),"dispose path retains body and head");
        visible=true;
        mod.ReceiveGhostCoords();
        Check(ModEntry.clients[0] == null && Pending(),"null EnsureClientKingSlot retains body and head");
        create=true;
        ready=true;
        mod.ReceiveGhostCoords();
        Check(Pending(),"destroyed slot does not acknowledge");
        live=true;
        ready=false;
        mod.ReceiveGhostCoords();
        Check(Pending(),"missing animator does not acknowledge");
        ready=true;
        mod.ReceiveGhostCoords();
        Check(plays == 1 && group == "run" && !Take(false).HasAnim && (bool)Field(State,"HasHeadAnim"),
              "body acknowledged after live play, head still missing");
        ModEntry.clients[0]!.head = Blank<HeroHead>();
        mod.ReceiveGhostCoords();
        Check(plays == 1 && (bool)Field(State,"HasHeadAnim"),"null head playback retries");
        acceptHead=true;
        mod.ReceiveGhostCoords();
        mod.ReceiveGhostCoords();
        Check(plays == 2 && group == "custom" && !(bool)Field(State,"HasHeadAnim"),"head acknowledged once on success");
        Feed("ANIM|1|roll|2|1","ANIM|1|walk||");
        mod.ReceiveGhostCoords();
        Check(plays == 3 && group == "roll","one-shot playback cannot acknowledge the deferred loop");
        mod.ReceiveGhostCoords();
        mod.ReceiveGhostCoords();
        Check(plays == 4 && group == "walk" && !Take(false).HasAnim,"live loop played once next frame");
        // Presence can see an unchanged loop before the separately queued weapon action.
        Feed("ANIM|1|walk||","ATK|1|Sword|0|1|ATK","ANIM|1|walk||");
        mod.ReceiveGhostCoords();
        bool before = plays == 4 && group == "walk";
        node.TryConsumeRemoteAttacks(out var actions);
        group = "swing";
        mod.ReceiveGhostCoords();
        Check(before && actions.Count == 1 && group == "walk" && plays == 5 && !Take(false).HasAnim,
              "an already visible loop still repairs a later weapon update once");
        NetNode.ReleaseConsumedList(actions);
        ModEntry._net = null;
    }
    static void Allocation()
    {
        Reset();
        Feed("ANIM|1|run||");
        // Pre-fill with real two-edge bursts, then measure just fold, ack and pooled snapshot.
        // Re-use decoded tuples so name decoding, fixture setup and reflection are outside the sample.
        var queue = Field(State,"_animations");
        var type = queue.GetType().GetGenericArguments()[0];
        typeof(AnimFold).GetMethod(nameof(Measure),BindingFlags.Static|BindingFlags.NonPublic)!
            .MakeGenericMethod(type).Invoke(null,[queue]);
    }
    static void Measure<T>(Queue<T> queue)
    {
        var loop = queue.Dequeue();
        Feed("ANIM|1|roll||");
        var shot = queue.Dequeue();
        bool Exercise()
        {
            queue.Enqueue(shot);
            queue.Enqueue(loop);
            var first = Take();
            var second = Take();
            return first.Anim == "roll" && second.Anim == "run";
        }
        for (int i=0;i<1000;i++) Exercise();
        bool valid = true;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0;i<20000;i++) valid &= Exercise();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(ack != null && valid && bytes == 0,$"20000 two-edge folds, acknowledgements and pooled snapshots bytes={bytes}");
    }
    public static List<string> Run(NetNode client)
    {
        node = client;
        node.MotionClock = () => now;
        Timing();
        DecodedOrder();
        Boundaries();
        Bounds();
        Allocation();
        Presenter();
        return results;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
    $checks = & "$repo/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $dll + "$tmp/GameProxy.dll") -AsPartsFixture
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    foreach ($row in $checks.GetType('AnimFold',$true)::Run($node)) {
        Write-Host $row
        if ($row.StartsWith('FAIL ')) { $script:failed++ }
    }
    $current.SetValue($null,$null)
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
    $expected3 = Edge-Tag $edges3
    $newest = Edge-Tag $edges
    Report 'client ANIM through a long cinematic' ($open -and $exhausted.Count -eq 0 -and $first1 -ceq $newest -and
        @($later1 | Where-Object { $_ -ne '-' }).Count -eq 0) `
        "minutes=$Minutes frames=$frames edges=$edges bound=$animLimit linkOpen=$open exhausted=$($exhausted.Count) [$($exhausted -join ' ')] firstFrame=$first1 newest=$newest staleAfter=$(@($later1 | Where-Object { $_ -ne '-' }).Count) seconds=$parked"
    Report 'client second actor presents only its own newest loop' ($actor3 -ceq $expected3) "edges=$edges3 delivered=$actor3"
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

    # 3. A contiguous burst of locomotion edges must never put the display a frame behind.
    $node = New-Client $false
    $nodeType.GetField('ID', $instance).SetValue($node, 2)
    $got = [Collections.Generic.List[string]]::new()
    $want = [Collections.Generic.List[string]]::new()
    $edge = 0
    foreach ($frame in 1..90) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add("1|$frame|300|1|$level|$frame")
        $count = if ($frame % 7 -eq 0) { 2 } elseif ($frame % 3 -eq 0) { 1 } else { 0 }
        for ($k=0; $k -lt $count; $k++) { $edge++; $lines.Add("ANIM|1|walk|$edge|1") }
        Send-ClientFrame $node $lines.ToArray()
        $got.Add((Take-Frame $node)[1])
        $want.Add($(if ($count) { "walk/$edge" } else { '-' }))
    }
    Report 'ordinary loop bursts without lag' (($got -join ' ') -ceq ($want -join ' ')) "frames=$($got.Count) edges=$edge last=$($got[-1])"
    $current.SetValue($null, $null)
    Test-FoldedPresentation
    # Boundaries through the production readers. Freeze reader time independently of drain time.
    foreach ($steam in $false,$true) {
        $adapter = if ($steam) { 'Steam' } else { 'TCP' }
        $node = New-Client $steam
        $nodeType.GetField('ID',$instance).SetValue($node,2)
        $null = Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
        $clock = [Activator]::CreateInstance($support.GetType('PositionClock',$true))
        $clock.Ticks = [Diagnostics.Stopwatch]::Frequency
        $nodeType.GetField('MotionClock',$instance).SetValue($node,$clock.Read)
        $probe::Feed($node,$steam,"1|5|6|1|A|1`nANIM|1|roll|5|1`nANIM|1|run|7|0`n1|250|6|-1|A|2|1|0`n",$null,1)
        while ($null -ne $apply.Invoke($node,@($false))) {}
        $shown = foreach ($j in 1..3) { (Take-Frame $node)[1] }
        Report "Boundaries $adapter ANIM then POS(seg+1)" (($shown -join ',') -ceq 'roll/5,run/7,-') "shown=$shown"
        $probe::Feed($node,$steam,"ANIM|1|hurt|3|0`n1|5|6|1|A|3|2|0`n",$null,1)
        while ($null -ne $apply.Invoke($node,@($false))) {}
        $shown = foreach ($j in 1..2) { (Take-Frame $node)[1] }
        Report "Boundaries $adapter single shot then teleport" (($shown -join ',') -ceq 'hurt/3,-') "shown=$shown"
        $probe::Feed($node,$steam,"ANIM|1|roll|2|1`nANIM|1|walk|4|0`n",$null,1)
        $clock.Ticks += [long]([Diagnostics.Stopwatch]::Frequency / 5)
        while ($null -ne $apply.Invoke($node,@($false))) {}
        $shown = foreach ($j in 1..2) { (Take-Frame $node)[1] }
        Report "$adapter 200ms drain hitch ages shot from reader arrival" (($shown -join ',') -ceq 'walk/4,-') "shown=$shown"
        # Drain the previous segment's POS without drawing. TCP has no loop refresh after the jump.
        $probe::Feed($node,$steam,"ANIM|1|roll|5|1`nANIM|1|run|9|0`n",$null,1)
        $clock.Ticks += [long]([Diagnostics.Stopwatch]::Frequency / 50)
        $probe::Feed($node,$steam,"1|6|6|1|A|4|2|0`n",$null,1)
        while ($null -ne $apply.Invoke($node,@($false))) {}
        $clock.Ticks += [long]([Diagnostics.Stopwatch]::Frequency / 50)
        $probe::Feed($node,$steam,"1|150|6|1|A|5|3|0`n",$null,1)
        while ($null -ne $apply.Invoke($node,@($false))) {}
        $shown = foreach ($j in 1..2) { (Take-Frame $node)[1] }
        Report "$adapter POS-only teleport after old POS" (($shown -join ',') -ceq 'run/9,-') "shown=$shown"
    }
}
catch {
    Write-Host "ERROR fixture: $($_.Exception.GetBaseException().Message)"
    Write-Host $_.ScriptStackTrace
    exit 2
}
if ($script:failed) { Write-Host "ANIM BACKLOG: FAIL ($script:failed)"; exit 1 }
Write-Host 'ANIM BACKLOG: PASS'
exit 0
