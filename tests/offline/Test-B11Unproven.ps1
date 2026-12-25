# Fresh pwsh 7. Compile production methods with doubles for game fields, callbacks and clocks.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/fixtures/RestartFixture.ps1"
function Get-Methods([string]$path,[string[]]$names) {
    $root=[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText("$repo/$path")).GetRoot()
    foreach ($name in $names) {
        $matchesFound=@($root.DescendantNodes() | Where-Object {
            $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and $_.Identifier.ValueText -ceq $name
        })
        if ($matchesFound.Count -ne 1) {throw "Expected one $name in $path"}
        $matchesFound[0].ToString()
    }
}
$cine='legacy/ModEntry/ModEntry.BossCine.cs'
$entry='legacy/ModEntry/ModEntry.cs'
$source=@"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Linq;
namespace dc.hl.types { public class ArrayObj {
    public object[] items;
    public int length=>items?.Length ?? 0;
    public object getDyn(int i)=>items[i];
} }
namespace dc.pr { public class Level {
    public List<object> entities=[],savedEntities=[],entitiesGC=[];
    // Level.unregisterEntity #2358 and Level.runEntitiesGC #2356.
    public bool unregisterEntity(Checks.HeroDeadCorpse e){ if(e._level!=this)throw new Exception(); savedEntities.Remove(e); return entities.Remove(e); }
    public void runEntitiesGC(){ while(entitiesGC.Count>0){ var e=(Checks.HeroDeadCorpse)entitiesGC[0]; e.dispose(); unregisterEntity(e); } }
} public class Game {
    public static class Class { public static Game ME=new(); }
    public Checks.Hero hero;
    public Checks.Cine curCine;
} }
namespace ModCore.Modules { class Game { public static Game Instance; public Checks.Hero HeroInstance; } }
public class Checks {
    int failed;
    void Check(string name,bool ok) {Console.WriteLine((ok?"PASS ":"FAIL ")+name); if(!ok)failed++;}
    public class Room(int id) {public nint HashlinkPointer=id;}
    public class Level {
        public nint HashlinkPointer=1;
        public bool destroyed;
        public Level map=>this;
        public Level entitiesByClass=>this;
        public Room getRoomAt(int x,int y)=>new(x<20?1:2);
        public dc.hl.types.ArrayObj entries=new() { items=[] };
        public object get(int id)=>entries;
    }
    public class Hero {
        public Level _level=new();
        public int dir,life=1, moves;
        public bool destroyed,fail;
        public void cancelVelocities(){}
        public void setPosPixel(double x,double y){ if(fail)throw new InvalidOperationException();moves++; }
        public bool failCells;
        int n=17;
        public int cells {get=>n;set{if(failCells && value==0) throw new Exception();n=value;}}
        public dc.hl.types.ArrayObj blueprints=new() { items=[] };
    }
    public class HeroDeadCorpse {
        public static int made,unmasked;
        public int cells;
        public dc.pr.Level _level;
        public bool destroyed,broken;
        public object cd=new();
        public HeroDeadCorpse(Checks _, Hero h){made++;if(h.cells!=0||h.blueprints.length>0)unmasked++;}
        public void init(){}
        // Entity.destroy #861 and Entity.dispose #866.
        public void destroy(){ if(destroyed)return; _level.entitiesGC.Add(this); destroyed=true; }
        public void dispose(){ if(!destroyed||broken)throw new Exception(); cd=null; _level.entitiesGC.Remove(this); }
    }
    class RemoteScene {
        public HeroDeadCorpse _corpse;
        bool _lethalFallStarted=true;
        void ClearInteractionLightTip(){} void ClearCorpsePointer(){} static void RemoveBody(HeroDeadCorpse body)=>RemoteDownedCorpse.RemoveBody(body);
        $((Get-Methods 'legacy/GhostCine/GhostDead/RemoteDownedCorpse.cs' DisposeCorpse).Replace('private void','public void'))
    }
    class OwnScene {
        public HeroDeadCorpse _corpse;
        bool _lethalFallStarted=true;
        $((Get-Methods 'legacy/GhostCine/GhostDead/DeadBase.cs' DisposeCorpse).Replace('private void','public void'))
    }
    void Removal() {
        foreach(bool own in new[]{true,false}) foreach(string state in new[]{"lies","destroyed","dispose-fails","level-frame-first"}){
            var level=new dc.pr.Level(); var enemy=new object();
            var body=new HeroDeadCorpse(this,new Hero()) { _level=level, broken=state=="dispose-fails" };
            foreach(var list in new[]{level.entities,level.savedEntities}) { list.Add(enemy); list.Add(body); }
            if(state is "destroyed" or "level-frame-first") body.destroy();
            if(state=="level-frame-first") level.runEntitiesGC();
            if(own) new OwnScene { _corpse=body }.DisposeCorpse(); else new RemoteScene { _corpse=body }.DisposeCorpse();
            if(state!="dispose-fails") level.runEntitiesGC();
            Check("BODY removed own="+own+" "+state+" saved="+level.savedEntities.Count,
                level.savedEntities.Count==1 && level.entities.Count==1 && level.entities[0]==enemy && level.savedEntities[0]==enemy);
        }
    }
    class ArrayUtils {
        public static bool fail;
        public static ArrayUtils CreateDyn()=>fail?throw new Exception():new();
        public object array=new dc.hl.types.ArrayObj { items=[] };
    }
    Hero _hero=new();
    $(Get-Methods 'legacy/GhostCine/GhostDead/DeadBase.cs' CreateCorpseWithoutDrops)
    void Corpse() {
        var items=_hero.blueprints;
        items.items=[new object()];
        foreach(string error in new[]{"cells","blueprints","ok"}){
            _hero.failCells=error=="cells"; ArrayUtils.fail=error=="blueprints";
            HeroDeadCorpse.unmasked=HeroDeadCorpse.made=0;
            var corpse=CreateCorpseWithoutDrops();
            Check("PLAYER P07 "+error+" made="+HeroDeadCorpse.made+" unmasked="+HeroDeadCorpse.unmasked,
                (corpse!=null)==(error=="ok") && HeroDeadCorpse.unmasked==0 && _hero.cells==17 && _hero.blueprints==items);
        }
    }
    public class Cine {public bool destroyed;}
    class DeadBase:Cine{} class RemoteDownedCorpse:Cine{
        $(Get-Methods 'legacy/GhostCine/GhostDead/RemoteDownedCorpse.cs' RemoveBody)
    } class HeroDeath:Cine{}
    class HeroDeathBase:Cine{} class HeroDeathContinue:Cine{} class HeroDeathRespawn:Cine{} class HeroDeathDLCP:Cine{}
    class Intro:Cine{} class Phase:Cine{}
    class HiddenTrigger {
        public static class Class {public const int __clid=1;}
        public int cx,cy=2,calls;
        public bool used,fail;
        public string genericEventId="roomBeholder";
        public void trigger(Hero hero){calls++;if(fail)throw new Exception();used=true;}
    }
    enum NetRole {None,Host,Client}
    NetRole _netRole=NetRole.Host;
    class NetNode {
        public int id=2;
        public bool IsAlive=true,IsHost=true;
        public long BossPlacementWorld=>0;
        public bool RestartPending=>false;
        public bool pending=true;
        public int released;
        public bool TryConsumeBossHeroTeleportEvents(out List<(int UserId,double X,double Y,int Dir)> teleports){
            teleports=pending ? [(1,100,100,1)] : [];
            pending=false;
            return teleports.Count>0;
        }
        public static void ReleaseConsumedList<T>(List<T> rows){}
        public void MarkPositionTeleport(){}
    }
    NetNode _net=new();
    (NetNode Source,long World,string Arena,(int UserId,double X,double Y,int Dir) Placement)? _heldBossHeroTeleport;
    string levelId="BossRushZone",_lastBossCineSentLevelId;
    long _lastBossCineSentTick,_suppressBossTriggerNetSendUntilTick;
    const double BossHeroTeleportEchoSuppressSeconds=1,BossHeroTeleportYOffsetPx=20;
    HashSet<string> BossRoomGenericEventIds=["roomBeholder"],BossLevelIds=["BossRushZone"],_appliedBossHeroTeleportLevels=[];
    Hero me=new();
    string GetCurrentLevelId()=>levelId;
    static bool IsLocalPlayerDowned()=>false;
    bool IsBossCineCompleted(string level)=>false;
    void MarkBossCineCompleted(string level){}
    void SuppressBossCineSend(string level){}
    string BuildBossCinePayload(string level,string id)=>level;
    int sent;
    bool TrySendBossCinePayload(string text){sent++;return true;}
    static bool IsBossIntroCinematic(Cine c)=>c is Intro;
    static bool GameHasAnyCinematic(dc.pr.Game g)=>g.curCine!=null;
    void RunWithSuppressedBossCineSend(Action a)=>a();
    void TrySnapHeroToBossCinePosition(Hero h,double? x,double? y,int? d){}
    bool TryCreateBossCinematicDirectly(params object[] args)=>false;
    void MarkBossRoomHiddenTriggersUsed(Level l,string id){}
    $(Get-Methods $cine @('DetectAndSendBossCine','TryTriggerBossCinematic','TryReplayBossHiddenTrigger','DidBossTriggerStart','ApplyReceivedBossHeroTeleport','HasAppliedBossHeroTeleport','MarkBossHeroTeleportApplied'))
    void Boss(){
        var game=dc.pr.Game.Class.ME;
        game.hero=me;
        game.curCine=new Phase(); DetectAndSendBossCine();
        Check("PLATFORM P04 phase sent="+sent,sent==0);
        sent=0; game.curCine=new Intro(); DetectAndSendBossCine();
        Check("PLATFORM P04 intro sent="+sent,sent==1);
        game.curCine=null;
        var far=new HiddenTrigger{cx=5}; var local=new HiddenTrigger{cx=30};
        me._level.entries.items=[far,local];
        bool Fire(string id)=>TryTriggerBossCinematic(levelId,id,id==null?720:null,id==null?48:null,1,null,null,null);
        bool fired=Fire(null);
        Check("PLATFORM P04 rooms far="+far.calls+" local="+local.calls,fired && far.calls==0 && local.calls==1);
        local.used=true;local.calls=0;me._level.entries.items=[local];
        Check("PLATFORM P04 duplicate",!Fire(null) && local.calls==0);
        local.fail=true;
        Check("PLATFORM P04 named replay exception restores used",!Fire(local.genericEventId) && local.used);
        _netRole=NetRole.Client; _net.IsHost=false;
        me.fail=true;
        try{ApplyReceivedBossHeroTeleport();}catch(InvalidOperationException){}
        me.fail=false; ApplyReceivedBossHeroTeleport();
        Check("PLATFORM P03 retry without retransmission",me.moves==1);
        _net.pending=true; ApplyReceivedBossHeroTeleport();
        Check("PLATFORM P03 retry after failed move then duplicate moves="+me.moves,me.moves==1);
    }
    class BossRushDoor {
        public bool destroyed;
        public Level _level=new();
        public object bossRushType,spr;
    }
    static class Hook_BossRushDoor {public delegate void orig_initGfx(BossRushDoor door);}
    static class Logger {public static void Warning(params object[] a){}}
    static class MainThreadPump {public static Action callback;public static void EnqueueMainThread(Action a)=>callback=a;}
    static bool IsBossRushDoorMissingFrameException(Exception e)=>true;
    static ConditionalWeakTable<BossRushDoor,object> s_bossRushDoorGfxDeferredPending=new();
    $(Get-Methods $entry Hook_BossRushDoor_initGfx)
    void Door(){
        foreach(string state in new[]{"live","disposed","level disposed","changed"}){
            var door=new BossRushDoor();
            int calls=0;
            Hook_BossRushDoor_initGfx(d=>{if(++calls==1)throw new Exception();},door);
            if(state=="disposed")door.destroyed=true;
            if(state=="level disposed")door._level.destroyed=true;
            if(state=="changed")door._level=new Level{HashlinkPointer=2};
            MainThreadPump.callback();
            Check("PLATFORM P08 "+state+" calls="+calls,calls==(state=="live"?2:1) && !s_bossRushDoorGfxDeferredPending.TryGetValue(door,out _));
        }
    }
    internal class Elevator { public int cx,cy; public double xr,yr,speed; }
    class Log {
        public static void Warning(params object[] args){}
        public static void Debug(params object[] args){}
    }
    class LogSink { public void Warning(params object[] args){} }
    LogSink _log=new();
    static class ModEntry {public static Hero me=new();}
    static class LobbySession {public static NetNode NetRef=new();}
    internal record InterElevatorStateEvent(int UserId,long Sequence,double PlatformX,double PlatformY) {
        public string LevelId="A"; public int Branch,AnchorX,AnchorY; public bool Moving;
    }
    const double TileSizePx=24;
    readonly Elevator lift=new();
    bool _applyingRemoteElevatorStateEvents;
    readonly Dictionary<(Elevator Elevator,int UserId),long> _elevatorLastStateSequence=new();
    readonly Dictionary<(Elevator Elevator,int UserId),long> _elevatorLastAppliedSequence=new();
    readonly Dictionary<int,int> _pressurePlateLastAppliedSequence=new();
    NetNode _sequenceConnection;
    bool IsInteractionEventForCurrentLevel(string level,int branch)=>level=="A" && branch==0;
    Elevator FindElevatorByPos(Level level,int x,int y)=>lift;
    static bool RidesByEnd(Elevator elevator)=>false; // an ordinary lift
    $(Get-Methods 'legacy/Interaction/InteractionSync.Elevators.cs' @('ApplyRemoteElevatorStateEvents','TryApplyElevatorRemoteState'))
    $(Get-Methods 'legacy/Interaction/InteractionSync.cs' UseSequenceConnection)
    void Lift(){
        UseSequenceConnection(LobbySession.NetRef);
        _elevatorLastAppliedSequence[(lift,1)]=9;
        ApplyRemoteElevatorStateEvents([new(1,9,24,216),new(1,8,24,192)]);
        Check("PLAYER P10 order 9,8 y="+lift.cy,lift.cy==9);
        ApplyRemoteElevatorStateEvents([new(1,9,24,240)]);
        Check("PLAYER P10 duplicate y="+lift.cy,lift.cy==9);
        LobbySession.NetRef=new();
        ApplyRemoteElevatorStateEvents([new(1,1,24,24)]);
        Check("PLAYER P10 reconnect y="+lift.cy,lift.cy==1);
    }
    class Mob{}
    record Attack(int AttackSeq) {public int Index=1,Generation=1;public string Type="a";}
    record Pending(Attack Attack,NetNode Session,double ExpiresAtFrame);
    record ResolvedClientBossAttack(Mob Mob,Attack Attack);
    static class BossSyncDiag{public static void Trace(params object[] args){}}
    static readonly object Sync=new();
    static List<Pending> clientPendingBossAttacks=new();
    static List<ResolvedClientBossAttack> s_resolvedClientBossAttacksScratch=new();
    static Dictionary<int,Mob> IdToMob=new(){{1,new()}};
    static Dictionary<Mob,int> s_clientEntityIdByBoss=new(){{IdToMob[1],2}};
    static Dictionary<int,int> s_clientLastAppliedAttackSeqByEntityId=new();
    static bool WaitingForPublishedOwner(int i,string t)=>false;
    static bool BirthIsDead(int i)=>false;
    static int GetCurrentFrame(object o)=>1;
    const int s_levelIdentityToken=1;
    static Mob ResolveTrackedMobForIncomingAttackLocked(Attack a)=>IdToMob[a.Index];
    static List<int> dispatched=new();
    static void ReplayReceivedAttack(Mob m,Attack a)=>dispatched.Add(a.AttackSeq);
    $(Get-Methods 'legacy/Mobs/MonsterSynchronization.ClientReceive.cs' RetryPendingClientBossAttacks)
    $(Get-Methods 'legacy/Mobs/MonsterSynchronization.BossIdentity.cs' @('IsReplayedBossAttackLocked','MarkBossAttackAppliedLocked'))
    void BossAttacks(){
        foreach(var pair in new[]{(9,9,"9"),(9,8,"9"),(8,9,"8,9")}){
            s_clientLastAppliedAttackSeqByEntityId.Clear(); dispatched.Clear();
            foreach(int seq in new[]{pair.Item1,pair.Item2})clientPendingBossAttacks.Add(new(new(seq),LobbySession.NetRef,10));
            RetryPendingClientBossAttacks();
            string actual=string.Join(",",dispatched);
            Check("WORLD W06 "+pair.Item1+","+pair.Item2+" fired="+actual,actual==pair.Item3);
        }
    }
    class Hook {
        public int count;
        public bool failAdd,failRemove;
        public void Add(){if(failAdd)throw new Exception(); count++;}
        public void Remove(){if(failRemove)throw new Exception(); count--;}
    }
    static Hook news=new(), popup=new(), load=new(), transition=new();
    static class Hook__NewsPanel {public static event Action __constructor__ {add=>news.Add();remove=>news.Remove();}}
    static class Hook_NewsPanel {
        public static event Action onData {add=>news.Add();remove=>news.Remove();}
        public static event Action updateVisible {add=>news.Add();remove=>news.Remove();}
        public static event Action update {add=>news.Add();remove=>news.Remove();}
        public static event Action openNews {add=>news.Add();remove=>news.Remove();}
    }
    static class Hook__UpdatePopUp {public static event Action __constructor__ {add=>popup.Add();remove=>popup.Remove();}}
    static class Hook_UpdatePopUp {public static event Action update {add=>popup.Add();remove=>popup.Remove();}}
    static class Hook_Game {public static event Action loadMainLevel {add=>load.Add();remove=>load.Remove();}}
    static class Hook__LevelTransition {public static event Action __constructor__ {add=>transition.Add();remove=>transition.Remove();}}
    static Action OnNewsPanelConstructed,OnNewsPanelOnData,OnNewsPanelUpdateVisible,OnNewsPanelUpdate,OnNewsPanelOpenNews,
        OnUpdatePopUpConstructed,OnUpdatePopUpUpdate,Hook_LoadMainLevel,Hook_LevelTransitionConstruct;
    static bool _hooksInstalled,s_traceLevelLoads;
    static int _installedHooks;
    bool _clientLevelReadAheadHooks,_clientTransitionHook;
    object _levelLoad,_playerLoad;
    long _lastHeld;
    static class CoopDiagTimers {internal static long HeldNow()=>17;}
    int _readAheadCine;
    void FinishLevelLoad(object o,string reason){}
    $(Get-Methods 'legacy/Tools/PlayPopupWindowGuard.cs' EnsureHooks)
    $(Get-Methods 'legacy/ModEntry/ModEntry.LoadSync.cs' SetClientLevelReadAheadHooks)
    void Hooks(){
        popup.failAdd=true;
        EnsureHooks();EnsureHooks();
        popup.failAdd=false;
        EnsureHooks();
        Check("PLATFORM P07 retry news="+news.count+" popup="+popup.count,news.count==5 && popup.count==2);
        transition.failAdd=true;
        try{SetClientLevelReadAheadHooks(true);}catch{}
        transition.failAdd=false;
        SetClientLevelReadAheadHooks(true);
        Check("PLATFORM P07 retry load="+load.count+" transition="+transition.count,load.count==1 && transition.count==1);
        transition.failRemove=true;
        try{SetClientLevelReadAheadHooks(false);}catch{}
        transition.failRemove=false;
        SetClientLevelReadAheadHooks(true);
        Check("PLATFORM P07 reverse partial removal",load.count==1 && transition.count==1);
        SetClientLevelReadAheadHooks(false);
        Check("PLATFORM P07 clean removal",load.count==0 && transition.count==0);
        _playerLoad=new();
        _lastHeld=0;
        SetClientLevelReadAheadHooks(false);
        Check("PLATFORM P07 reset even when already disabled",_playerLoad==null && _lastHeld==17);
    }
    public static int Run(){
        var c=new Checks();
        c.Boss(); c.Door(); c.Corpse(); c.Removal(); c.Lift(); c.BossAttacks(); c.Hooks();
        return c.failed;
    }
}
"@
Add-Type -TypeDefinition $source -CompilerOptions '/optimize+','/nowarn:CS8632,CS0649,CS0169,CS0414'
$failed=[Checks]::Run()
$begin=$syncType.GetMethod('TryBeginLevelReload',$static)
function Request-Reload([string]$payload,[int]$boss) {
    $values=[Collections.Generic.List[object]]::new()
    $values.Add('PrisonStart')
    $values.Add($payload)
    $values.Add([Enum]::Parse($begin.GetParameters()[2].ParameterType,'BossRuneChanged'))
    if ($begin.GetParameters().Count -eq 4) {$values.Add($boss)}
    $begin.Invoke($null,$values.ToArray())
}
$actual=@((Request-Reload A 1),(Request-Reload A 1),(Request-Reload B 2),(Request-Reload C 2),(Request-Reload C 3))
if (($actual -join ',') -ne 'True,False,True,True,True') {"FAIL WORLD W13 $actual";$failed++} else {"PASS WORLD W13 $actual"}
# W13 also checks the position passed to the native transition in the shipped DLL.
$proxy = Join-Path ([IO.Directory]::CreateTempSubdirectory("tc-rune-").FullName) 'GameProxy.dll'
try {
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $refs = '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore' | ForEach-Object { "$RefDir/$_.dll" }
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources "$PSScriptRoot/fixtures/BossRuneReload.cs" -References ($refs + $proxy + $assembly.Location)
    $client = New-Client $true
    $nodeType.GetField('_cts', $instance).SetValue($client, [Threading.CancellationTokenSource]::new())
    $failed += $fixture.GetType('BossRuneReload', $true)::Run($client)
} finally {
    if (Test-Path -LiteralPath $proxy) { Remove-Item -LiteralPath $proxy -Force }
    [IO.Directory]::Delete([IO.Path]::GetDirectoryName($proxy))
}
if ($failed) {throw "B11 UNPROVEN failures=$failed"}
'B11 UNPROVEN PASS'
