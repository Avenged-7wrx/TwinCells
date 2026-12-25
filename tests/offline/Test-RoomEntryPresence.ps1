# Fresh pwsh. Exercise built consumers, queues and cuts without a VM, sockets or a native hero.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "ROOM-ENTRY SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-entry-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/RoomEntryChecks.cs"
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using dc.en;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Network;
using HarmonyLib;
using TwinCells.Modes.SharedLoot;

public static class RoomEntryChecks
{
    static readonly Harmony Hooks = new("TwinCells.Offline.RoomEntry");
    static readonly List<string> Applied = new();
    static readonly ModEntry Mod = Blank<ModEntry>();
    static readonly NetNode Net = Blank<NetNode>();
    static readonly Hero Local = Blank<Hero>();
    static readonly HSprite Sprite = Blank<HSprite>();
    static readonly dc.pr.Level Level = Blank<dc.pr.Level>();
    static readonly dc.level.LevelMap Map = Blank<dc.level.LevelMap>();
    static readonly NetNode.PendingQueue<BossHeroTeleportEvent> Boss = new(8);
    static string level = "A";
    static long now = Stopwatch.Frequency, offered;
    static int checks, failures, moves, native, idReads, lifeReads;
    static double x, y, placedX;
    static bool ready = true;

    static T Blank<T>() where T : class
    {
        var o = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(o);
        return o;
    }
    static bool outside = true;
    static void Check(bool ok, string row)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + row);
    }
    static void Call(string method, params object[] args) => AccessTools.Method(typeof(ModEntry),method).Invoke(Mod,args);
    static void Set(object o,string name,object value) => AccessTools.Field(o.GetType(),name).SetValue(o,value);
    static long Stamp(object o,string name) => (long)AccessTools.Field(o.GetType(),name).GetValue(o)!;
    static void Patch(Type type,string method,string prefix) =>
        Hooks.Patch(AccessTools.Method(type,method),new HarmonyMethod(typeof(RoomEntryChecks),prefix));
    static bool Skip() => false;
    static bool Alive(ref int __result) { lifeReads++; __result=1; return false; }
    static bool GetSprite(ref HSprite __result) { __result=Sprite; return false; }
    static bool GetLevel(ref dc.pr.Level __result) { __result=ready ? Level : null!; return false; }
    static bool GetMap(ref dc.level.LevelMap __result) { __result=Map; return false; }
    static bool GetId(ref string __result) { idReads++; __result=level; return false; }
    static bool GetX(ref double __result) { __result=x; return false; }
    static bool GetY(ref double __result) { __result=y; return false; }
    static bool Pointer(object __instance,ref nint __result) { __result=ReferenceEquals(__instance,Local) ? 1 : 2; return false; }
    static bool Move(double __0) { moves++; placedX=__0; return false; }
    static bool Offer() { offered=Segment(); return false; }
    static bool Apply(int remoteId,string kindId,int slot,int permanentId,int? ammo,ref bool __result)
    {
        if (arriving && ModEntry.TryGetClientIndex(Net.id,remoteId,out int i) && ModEntry.clients[i]==null)
            return true;
        __result=arriving;
        outside &= !System.Threading.Monitor.IsEntered(sync);
        Applied.Add($"{remoteId}/{slot}/{kindId}/{permanentId}/{ammo}");
        return false; // stop at the real consumer's call to the native inventory adapter
    }
    static readonly object sync = new();
    static void Peer(int id,string? announced)
    {
        var state=AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(Net,[id])!;
        Set(state,"HasRemote",true);
        Set(state,"HasPosition",true);
        Set(state,"LevelId","A"); // last pose can disagree with the new announcement
        Set(state,"AnnouncedLevelId",announced!);
    }
    static void Give(int id,string kind,int slot=0)
    {
        Net.HandleLine($"INV|{id}|{kind}|{slot}|12|3",id,out _);
        Mod.ReceiveGhostWeapons();
    }
    static void Grace(bool active) => Set(Mod,"_ignoreRemoteCombatUntilTicks",active ? long.MaxValue : 0L);
    static void Guard(bool active) => AccessTools.Field(typeof(ModEntry),"s_remoteKingRenderDetachedForTransition").SetValue(null,active);
    static void Combat()
    {
        Peer(1,"A"); Peer(3,"B"); Peer(4,null);
        long start=Stopwatch.GetTimestamp();
        Call("DrainRemoteCombatQueuesAfterLevelChange");
        long due=Stamp(Mod,"_ignoreRemoteCombatUntilTicks");
        long delay=(long)(Stopwatch.Frequency*.65);
        Check(due>=start+delay && due<=Stopwatch.GetTimestamp()+delay,"650 ms grace");
        Grace(true);
        void Attack(string kind,string action="ATK")
        {
            Net.HandleLine($"ATK|1|{kind}|0|12|{action}",1,out _);
            Mod.ReceiveGhostAttacks();
        }
        Attack("Grace");
        Check(!Net.TryConsumeRemoteAttacks(out _) && Applied.Count==0,"grace consumes and drops ATK");
        Grace(false); Guard(true);
        Attack("Transition");
        Check(!Net.TryConsumeRemoteAttacks(out _) && Applied.Count==0,"transition consumes and drops ATK");
        Guard(false);
        Set(Mod,"_localDiveNetGuardUntilTicks",long.MaxValue);
        Mod.ReceiveGhostAttacks();
        Check(Applied.Count==0,"no ATK replay");
        Attack("Sword"); Attack("Shield","INT");
        Check(Applied.SequenceEqual(["1/0/Sword/12/","1/0/Shield/12/"]),"ordinary swing and interrupt during dive-only guard");
        Applied.Clear();
        Attack("__DIVE_ATTACK__");
        Check(Applied.Count==0 && !Net.TryConsumeRemoteAttacks(out _),"dive stays guarded");
        Grace(true);
        Give(1,"Old"); Give(1,"Shield",1); Give(1,"New"); Give(3,"Wrong"); Give(4,"Unknown");
        Give(3,"Unslotted",-1);
        Check(Applied.Count==0,"no native INV during grace");
        Guard(true); Grace(false); Mod.ReceiveGhostWeapons();
        Check(Applied.Count==0,"no flush while detached");
        Guard(false); Mod.ReceiveGhostWeapons();
        Check(Applied.SequenceEqual(["1/1/Shield/12/3","1/0/New/12/3"]),"first empty consume flushes newest per slot in arrival order, only matching announcement");
        Applied.Clear(); Peer(3,"A"); Peer(4,"A"); Mod.ReceiveGhostWeapons();
        Check(Applied.Count==0,"discard mismatches permanently and apply at most once");
        Grace(true); Give(1,"Superseded"); Give(3,"Other"); Grace(false); Give(1,"Live");
        Check(Applied.SequenceEqual(["3/0/Other/12/3","1/0/Live/12/3"]),"per-peer keys and newer live slot wins");
        Applied.Clear(); Grace(true); Give(3,"Departed");
        AccessTools.Method(typeof(NetNode),"RemoveRemoteLocked").Invoke(Net,[3]);
        Peer(3,"A"); Grace(false); Mod.ReceiveGhostWeapons();
        Check(Applied.Count==0,"seat reuse cannot inherit INV");
        Applied.Clear(); Grace(true); Give(1,"PriorWorld");
        Net.ClearRemoteRoomMarkers(); Peer(1,"A"); Grace(false); Mod.ReceiveGhostWeapons();
        Check(Applied.Count==0,"new world cannot inherit INV on the same level");
        Applied.Clear(); Grace(true); Give(1,"Retired");
        Call("ClearCoopGhostRuntimeRefs"); Grace(false); Mod.ReceiveGhostWeapons();
        Check(Applied.Count==0,"world teardown clears INV");
        Applied.Clear(); Grace(true); Give(1,"Departing"); Peer(3,"A"); Give(3,"StillHere");
        AccessTools.Method(typeof(NetNode),"RemoveRemoteLocked").Invoke(Net,[1]);
        // Inspect the deferred list before the independent seat-revision filter runs on flush.
        IEnumerable<int> DeferredIds() =>
            ((List<(NetNode.RemoteWeaponSnapshot Item,int Seat,long World)>)
                AccessTools.Field(typeof(NetNode),"_entryWeapons").GetValue(Net)!).Select(e=>e.Item.Id);
        Check(DeferredIds().SequenceEqual([1,3]),"both seats deferred before host cleanup");
        Mod.HandleNetworkDisconnectGhostCleanup(NetRole.Host);
        Check(DeferredIds().SequenceEqual([3]),"host disconnect preserves only remaining seat");
        Peer(1,"A"); Grace(false); Mod.ReceiveGhostWeapons();
        Check(Applied.SequenceEqual(["3/0/StillHere/12/3"]),"only remaining seat flushes after seat reuse");
        Check(outside,"apply outside receive lock");
    }
    static long Segment() => Stamp(Net,"_positionSegment");
    static void Arm(Hero? hero=null) =>
        Call("Hook_Hero_onTeleportation",new Hook_Hero.orig_onTeleportation(_=>native++),hero ?? Local);
    static void Tick(double px,double py=0)
    {
        x=px; y=py;
        var frame=AccessTools.Field(typeof(ModEntry),"_presenceFrameStamp");
        frame.SetValue(null,(long)frame.GetValue(null)!+1);
        Call("SendHeroCoords");
    }
    static void Door(string name,int branch=1) => Call("RegisterLocalDoorMarker",name,branch);
    static void Teleports()
    {
        Door("A"); Tick(0); Arm(); Tick(24);
        Check(Segment()==0,"exactly 24 px does not cut");
        Tick(24,1); Tick(70);
        Check(Segment()==1 && offered==1,"diagonal >24 px cuts once before TickSend");
        long before=Segment();
        Arm(Blank<Hero>()); Tick(120);
        Check(Segment()==before && native==2,"foreign hook ignored, both original calls preserved");
        Arm(); now+=Stopwatch.Frequency; Tick(170);
        Check(Segment()==before,"one-second expiry");
        Arm(); Door("A",2); Tick(230);
        Check(Segment()==before,"door cancels pending cut");
        Door("A",3); Arm(); Tick(300);
        Check(Segment()==before,"door cut before hook suppresses duplicate");
        Arm(); level="B"; Tick(360);
        Check(Segment()==before,"level change cancels pending cut");
        Door("B"); Tick(360);
        x=410; Arm(); Tick(410); Tick(410);
        Check(Segment()==before+1,"post-relocation hook uses previous pose");
    }
    // Keep the actual guest ordering predicate and save protocol. Only native effects
    // (including serializing the hero) are stand-ins.
    sealed class SaveEffects(ILootEffects? run=null) : ILootEffects
    {
        public bool WaitingThrough(long boundary) => run?.WaitingThrough(boundary) == true;
        public string FreezeHero(Guid cut) => new string('a',64);
        public bool CanReserve(string id, ClaimAction action) => false;
        public LootRecord? Pick(LootRecord grant,LootSpawn spawn) => throw new InvalidOperationException();
        public string GiveCells(int amount,bool disableStats) => throw new InvalidOperationException();
        public void Release(string id) { }
        public void Consume(string id) { }
    }
    static void SaveWhileDowned(Action place)
    {
        // The socket-free node needs the remaining queues checked by HasEarlierLootEffects.
        foreach (var field in AccessTools.GetDeclaredFields(typeof(NetNode)))
            if (field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition()==typeof(NetNode.PendingQueue<>) &&
                field.GetValue(Net)==null)
                field.SetValue(Net, AccessTools.Constructor(field.FieldType,[typeof(int)]).Invoke([8]));
        var run=Blank<SharedLootRun>();
        Set(run,"net",Net);
        Net.LootEffectsPending=Net.HasEarlierLootEffects;
        var world=new LootWorld(new string('1',32),1,new(new string('2',32),1,1,1,level,1));
        var sent=new List<string>();
        var replies=new List<string>();
        var host=new LootChannel(true,world.Coop,sent.Add,(_,_)=>{},_=>{});
        var peer=new LootChannel(false,world.Coop,replies.Add,(_,_)=>{},_=>{});
        var sender=host.InjectTransactions(new SaveEffects(),()=>0);
        peer.InjectTransactions(new SaveEffects(run),()=>0);
        var link=new object();
        host.Enter(world,link); peer.Enter(world,link);
        void Forward()
        {
            host.FlushUntil(long.MaxValue);
            foreach(var row in sent) peer.Receive(link,1,row);
            sent.Clear();
        }
        void Back()
        {
            peer.FlushUntil(long.MaxValue);
            foreach(var row in replies) host.Receive(link,2,row);
            replies.Clear();
        }
        Back(); Forward(); Back();
        sender.PollSave(out _,out _,out _);
        host.FlushUntil(long.MaxValue);
        bool fence=sent.Count==1 && sent[0].StartsWith("LOOT_FENCE|") && sent[0].Contains("|save|");
        Forward(); peer.FlushUntil(long.MaxValue);
        Check(fence && Net.HasEarlierLootEffects() && replies.Count==0,"queued placement waits at save fence");
        int before=moves;
        place();
        peer.FlushUntil(long.MaxValue);
        bool ack=replies.Count==1 && replies[0].StartsWith("LOOT_FENCE_ACK|") && replies[0].Contains("|saved|");
        Back();
        Check(ack && sender.PollSave(out _,out _,out _) && ModEntry.IsLocalPlayerDowned() &&
            moves==before && !Net.HasEarlierLootEffects(),"downed guest ACKs save while holding placement");
        Net.LootEffectsPending=null;
    }
    static void Placements(Mono.Cecil.TypeDefinition entry)
    {
        void Place() => Call("ApplyReceivedBossHeroTeleport");
        bool Holding() => Boss.Count==1 || AccessTools.Field(typeof(ModEntry),"_heldBossHeroTeleport")?.GetValue(Mod)!=null;
        void Enqueue(int id=1,int px=500) => Boss.AddBounded(new BossHeroTeleportEvent(id,px,40,1),8);
        Mod.levelId=level="Bridge"; Door(level); Tick(410);
        int ids=idReads, lives=lifeReads;
        Place(); Place();
        Check(idReads==ids && lifeReads==lives,"empty boss queue skips GetCurrentLevelId and hero life");
        Enqueue(); ModEntry.me=null!; Place();
        Check(Holding() && moves==0,"missing hero holds placement");
        Check(Boss.Count==0,"missing hero does not block the receive queue");
        ModEntry.me=Local; ready=false; Place();
        Check(Holding() && moves==0,"missing level holds placement");
        ready=true; level=""; Place();
        Check(Holding() && moves==0,"empty level holds placement");
        level="Throne"; Place();
        Check(Holding() && moves==0,"level generation and active map must agree");
        level="Bridge"; Arm(); long before=Segment(); Place(); Tick(500);
        Check(Boss.Count==0 && moves==1 && Segment()==before+1,"ready placement consumes and cuts once including native hook");
        Enqueue(); Place();
        Check(moves==1 && Boss.Count==0,"duplicate suppressed");
        Enqueue(); Mod.levelId=level="Throne"; Door(level);
        Check(Boss.Count==0,"changed level drops queued old placement");
        Enqueue(2); Place();
        Check(moves==1,"self echo ignored");
        AccessTools.Property(typeof(ModEntry),"Instance").SetValue(null,Mod);
        Set(Mod,"_localFakeDead",true);
        Enqueue(1,510); Place();
        Enqueue(1,520); Enqueue(1,530); Enqueue(2,540);
        SaveWhileDowned(Place);
        Door(level,2); Set(Mod,"_localFakeDead",false);
        Place(); Place();
        Check(moves==2 && placedX==530 && Boss.Count==0,"same-level revive applies newest non-self placement once");

        Mod.levelId=level="BossRushZone"; Door(level);
        Set(Mod,"_localFakeDead",true); Enqueue(); Place();
        bool drained=Boss.Count==0 && Holding();
        Mod.levelId=level="Giant"; Door(level);
        // The next Place() would independently discard a placement from a different arena.
        var marker=entry.Methods.Single(m=>m.Name=="RegisterLocalDoorMarker");
        Check(drained && !Holding() && marker.Body.Instructions.Any(i=>i.Operand is Mono.Cecil.FieldReference field &&
            field.DeclaringType.FullName==entry.FullName && field.Name=="_heldBossHeroTeleport"),
            "map change directly clears drained boss placement before next consume");
        Place();
        int prior=moves;
        Set(Mod,"_localFakeDead",false); Place();
        Mod.levelId=level="BossRushZone"; Door(level); Place();
        Check(!Holding() && moves==prior,"level change retires held placement even on return");
        Set(Mod,"_localFakeDead",true); Enqueue(); Place();
        Net.ClearRemoteRoomMarkers(); Set(Mod,"_localFakeDead",false); Place();
        Check(!Holding() && moves==prior,"same-level world restart retires held placement");
    }
    sealed class Capture : Serilog.Core.ILogEventSink
    {
        internal readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent e)
        {
            if (e.Level==Serilog.Events.LogEventLevel.Information)
                Lines.Add(e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture));
        }
    }
    static readonly Capture Sink = new();
    static readonly Serilog.ILogger Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(Sink).CreateLogger();
    static bool Log(ref Serilog.ILogger __result) { __result=Logger; return false; }
    static double alpha;
    static bool Present(ref double opacity) { opacity=alpha; return false; }
    static void Visibility()
    {
        Patch(typeof(ModCore.Module),"get_Logger",nameof(Log));
        Patch(typeof(NetNode),"PresentPosition",nameof(Present));
        foreach (var method in new[]{"set_x","set_y","get_alpha","set_alpha"})
            Patch(typeof(dc.h2d.Object),method,nameof(Skip));
        ModEntry.clientIds[0]=1; ModEntry.clientIds[2]=4;
        var king=Blank<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>();
        void Draw(int id,double opacity)
        {
            alpha=opacity;
            ModEntry.PlaceMotionSprite(Net,id,king,now,0,0,0,false,false);
        }
        ModEntry.PrepareRemoteKingsForLevelTransition("door");
        ModEntry.PrepareRemoteKingsForLevelTransition("duplicate");
        ModEntry.FinishRemoteKingLevelTransition();
        ModEntry.FinishRemoteKingLevelTransition();
        Draw(1,0); Draw(4,.25); Draw(4,1);
        Check(Sink.Lines.Count==0,"wait for positive opacity in all occupied slots");
        Draw(1,.01); Draw(1,1);
        Check(Sink.Lines.Count==1 && Sink.Lines[0].Contains("[ENTRY]") && Sink.Lines[0].Contains("door") &&
            Sink.Lines[0].Contains(",-,") && !Sink.Lines[0].Contains("finishMs=-"),"one ENTRY with sparse slots");
        foreach (var line in Sink.Lines) Console.WriteLine(line);
        Sink.Lines.Clear();
        foreach (var name in new[]{"_pendingClientDisposeTicks","_remoteLastDoorMarkers","_remoteDiveInfoPayloadById"})
            Set(Mod,name,Activator.CreateInstance(AccessTools.Field(typeof(ModEntry),name).FieldType)!);
        Set(Net,"_role",NetRole.Host);
        Peer(1,"A"); Peer(4,"A");
        ModEntry.PrepareRemoteKingsForLevelTransition("partial");
        AccessTools.Method(typeof(NetNode),"RemoveRemoteLocked").Invoke(Net,[4]);
        Mod.HandleNetworkDisconnectGhostCleanup(NetRole.Host);
        bool open=Sink.Lines.Count==0 && ModEntry.clientIds[2]==0;
        ModEntry.FinishRemoteKingLevelTransition();
        Draw(1,.5);
        Check(open && Sink.Lines.Count==1 && Sink.Lines[0].Contains("partial") &&
            System.Text.RegularExpressions.Regex.IsMatch(Sink.Lines[0],@"finishMs=""?\d+\.\d{2}""? visibleMs=""?\d+\.\d{2},-,-"),
            "partial host departure keeps real ENTRY finish and survivor visibility");

        void Join4() { Peer(4,"A"); ModEntry.clientIds[2]=4; }
        void Leave4()
        {
            AccessTools.Method(typeof(NetNode),"RemoveRemoteLocked").Invoke(Net,[4]);
            Mod.HandleNetworkDisconnectGhostCleanup(NetRole.Host);
        }
        void Begin(string reason)
        {
            Join4();
            ModEntry.PrepareRemoteKingsForLevelTransition(reason);
            // A broken previous case may flush only on this guard.
            foreach (var line in Sink.Lines) Console.WriteLine(line);
            Sink.Lines.Clear();
            ModEntry.FinishRemoteKingLevelTransition();
        }
        bool SurvivorOnly(string reason) => Sink.Lines.Count==1 && Sink.Lines[0].Contains("[ENTRY]") &&
            Sink.Lines[0].Contains(reason) && System.Text.RegularExpressions.Regex.IsMatch(Sink.Lines[0],
                @"finishMs=""?\d+\.\d{2}""? visibleMs=""?\d+\.\d{2},-,-");

        Begin("after-finish");
        Leave4();
        bool waiting=Sink.Lines.Count==0 && ModEntry.clientIds[2]==0;
        Draw(1,.5);
        bool closed=SurvivorOnly("after-finish");
        Join4(); Draw(4,.25);
        Check(waiting && closed && Sink.Lines.Count==1,
            "departure after Finish closes ENTRY on survivor draw exactly once even after id reuse");

        Begin("early-reuse");
        Leave4(); Join4(); Draw(4,.25);
        waiting=Sink.Lines.Count==0;
        Draw(1,.5);
        Check(waiting && SurvivorOnly("early-reuse"),
            "reused id drawing before survivor leaves departed ENTRY slot blank");

        Begin("last-waiter");
        Draw(1,.5);
        waiting=Sink.Lines.Count==0;
        Leave4();
        Check(waiting && ModEntry.clientIds[2]==0 && SurvivorOnly("last-waiter"),
            "last waiting slot departure after Finish immediately writes survivor ENTRY");
        // A restart disposes the level after it has cleared every seat. The partner is still connected.
        foreach (var role in new[]{NetRole.Host,NetRole.Client})
        {
            Set(Net,"_role",role);
            int partner=role==NetRole.Host ? 3 : 1;
            var remotes=(System.Collections.IDictionary)AccessTools.Field(typeof(NetNode),"_remotes").GetValue(Net)!;
            var others=remotes.Keys.Cast<int>().Where(id=>id!=partner).ToDictionary(id=>id,id=>remotes[id]!);
            foreach (int id in others.Keys) remotes.Remove(id);
            Peer(partner,"A");
            ModEntry.PrepareRemoteKingsForLevelTransition("restart");
            var ids=ModEntry.clientIds.ToArray();
            Array.Clear(ModEntry.clientIds);
            Sink.Lines.Clear();
            ModEntry.FinishRemoteKingLevelTransition();
            waiting=Sink.Lines.Count==0;
            Draw(partner,0); Draw(partner,.5); Draw(partner,1);
            int slot=partner==1 ? 0 : 1;
            string dash=string.Join(",",Enumerable.Range(0,3).Select(i=>i==slot ? @"\d+\.\d{2}" : "-"));
            Check(waiting && Sink.Lines.Count==1 && System.Text.RegularExpressions.Regex.IsMatch(Sink.Lines[0],
                @"restart""? finishMs=""?\d+\.\d{2}""? visibleMs=""?"+dash+"\"?$"),
                $"restart times the partner's return role={role} {string.Join(" / ",Sink.Lines)}");
            ids.CopyTo(ModEntry.clientIds,0);
            foreach (var (id,state) in others) remotes[id]=state;
        }
        Set(Net,"_role",NetRole.Client);
        foreach (var line in Sink.Lines) Console.WriteLine(line);
    }
    // Run the real consumers before creation. Only the native inventory adapter
    // of an already-created king is replaced. Inspect its actual manager FIFO.
    static bool arriving;
    static readonly Queue<(int Slot,bool Interrupt)> Actions = new(8);
    static bool CreateKing(ref GhostKing __result)
    {
        __result=Blank<GhostKing>();
        __result.kingWeaponsManager=Blank<KingWeaponsManager>();
        Set(__result.kingWeaponsManager,"queuedActions",Actions);
        return false;
    }
    static void Arrival()
    {
        Patch(typeof(GhostHero),"CreateGhostKing",nameof(CreateKing));
        Patch(typeof(ModEntry),"RecreateClientHead",nameof(Skip));
        arriving=true;
        ModEntry._ghost=Blank<GhostHero>();
        Array.Clear(ModEntry.clientIds);
        Applied.Clear();
        Grace(false);
        Peer(1,"A"); Peer(3,"A");
        void Attack(int id,string kind,int slot=0,string action="ATK")
        {
            Net.HandleLine($"ATK|{id}|{kind}|{slot}|{20+slot}|7|{action}",id,out _);
            Mod.ReceiveGhostAttacks();
        }
        void Spawn(int id)
        {
            if (!ModEntry.TryGetClientIndex(Net.id,id,out int i)) throw new Exception("missing slot");
            ModEntry.clientIds[i]=id;
            if (Mod.EnsureClientKingSlot(i)==null) throw new Exception("creation failed");
            ModEntry.clients[i]=null!;
            ModEntry.clientIds[i]=0;
        }
        void Reset() { Applied.Clear(); Actions.Clear(); }

        // One pose and both consumers from the same drain. Keep native leaves stubbed,
        // but run the normal room filter, slot lookup and creation through presence.
        level="A";
        Patch(typeof(dc.Entity),"setPosPixel",nameof(Skip));
        Patch(typeof(GhostHero),"SetLabel",nameof(Skip));
        Patch(typeof(ModEntry),"IsRemoteReviveVisibilityGraceActive",nameof(Skip));
        Set(Mod,"_remoteDowned",Activator.CreateInstance(AccessTools.Field(typeof(ModEntry),"_remoteDowned").FieldType)!);
        var pose=AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(Net,[1])!;
        Set(pose,"HasDisplayPosition",true);
        Net.HandleLine("INV|1|Bow|1|21|4",1,out _);
        Net.HandleLine("ATK|1|Sword|0|20|7|ATK",1,out _);
        Mod.ReceiveGhostWeapons();
        Mod.ReceiveGhostAttacks();
        Call("UpdateGhostWeapons");
        bool missing=ModEntry.clients[0]==null && Applied.Count==0;
        Mod.ReceiveGhostCoords();
        Check(missing && ModEntry.clients[0]!=null && Applied.SequenceEqual(["1/1/Bow/21/4","1/0/Sword/20/7"]) &&
            Actions.SequenceEqual([(0,false)]),"hero consumers to first in-level presence preserve INV and ATK");
        ModEntry.clients[0]=null!;
        ModEntry.clientIds[0]=0;
        Reset();

        Give(1,"Old"); Give(1,"Shield",1); Give(1,"Bow");
        Call("UpdateGhostWeapons");
        bool deferred=Applied.Count==0 && ModEntry.clients[0]==null;
        Spawn(1);
        Check(deferred && Applied.SequenceEqual(["1/1/Shield/12/3","1/0/Bow/12/3"]),
              "null king keeps both INV slots in last delivery order");
        Reset();
        Attack(1,"Sword"); Attack(1,"Crossbow",1);
        Call("UpdateGhostWeapons");
        Spawn(1);
        Check(Applied.SequenceEqual(["1/0/Sword/20/7","1/1/Crossbow/21/7"]) &&
              Actions.SequenceEqual([(1,false)]),"first pose queues only the newest press after equipment");
        Reset(); Spawn(1);
        Check(Actions.Count==0 && Applied.Count==0,"creation consumes both buffers once");

        Attack(1,"Sword");
        var frame=AccessTools.Field(typeof(ModEntry),"_presenceFrameStamp");
        frame.SetValue(null,ModEntry.BootFrame+1);
        Spawn(1);
        Check(Actions.Count==0 && Applied.SequenceEqual(["1/0/Sword/20/7"]),"one frame expires press but keeps equipment");
        Reset(); Attack(1,"Sword"); Attack(1,"Sword",0,"INT"); Spawn(1);
        Check(Actions.Count==0 && Applied.Count==1,"matching INT cancels pending press without queuing INT");
        Reset(); Attack(1,"Sword"); Attack(1,"Shield",1,"INT"); Spawn(1);
        Check(Actions.SequenceEqual([(0,false)]),"other-slot INT preserves the press");

        // A dialog can end on the frame that also creates the king. Its old press is over.
        Reset();
        Net.HandleLine("ATK|1|Sword|0|20|7|ATK",1,out _);
        now+=5*Stopwatch.Frequency;
        Mod.ReceiveGhostAttacks(); Spawn(1);
        Check(Actions.Count==0 && Applied.SequenceEqual(["1/0/Sword/20/7"]),"press parked for 5 s leaves only its weapon to a new king");
        Reset();
        Net.HandleLine("ATK|1|Sword|0|20|7|ATK",1,out _);
        Net.HandleLine("INV|1|Axe|0|21|4",1,out _);
        now+=5*Stopwatch.Frequency;
        Mod.ReceiveGhostWeapons(); Mod.ReceiveGhostAttacks(); Spawn(1);
        Check(Actions.Count==0 && Applied.SequenceEqual(["1/0/Axe/21/4"]),"newer INV wins over a parked press on a new king");

        Reset(); Attack(1,"Door"); Call("DrainRemoteCombatQueuesAfterLevelChange"); Grace(false); Spawn(1);
        Check(Applied.Count==0 && Actions.Count==0,"level change clears pending equipment and press");
        Reset(); Attack(1,"Restart"); Call("ClearCoopGhostRuntimeRefs"); ModEntry._ghost=Blank<GhostHero>(); Spawn(1);
        Check(Applied.Count==0 && Actions.Count==0,"world teardown clears pending equipment and press");
        Reset(); Attack(1,"OldWorld"); Net.ClearRemoteRoomMarkers(); Peer(1,"A"); Spawn(1);
        Check(Applied.Count==0 && Actions.Count==0,"same-map world revision retires pending combat");
        Reset(); Attack(1,"OldSeat");
        AccessTools.Method(typeof(NetNode),"RemoveRemoteLocked").Invoke(Net,[1]);
        Peer(1,"A"); Spawn(1);
        Check(Applied.Count==0 && Actions.Count==0,"seat reuse before callback retires pending combat");
        Reset(); Attack(1,"Leave"); Attack(3,"Stay",1);
        // No slot identity has been published yet. Remove only the disconnecting peer.
        var peers=(System.Collections.IDictionary)AccessTools.Field(typeof(NetNode),"_remotes").GetValue(Net)!;
        var gone=peers[1]!;
        peers.Remove(1);
        Mod.HandleNetworkDisconnectGhostCleanup(NetRole.Host);
        peers.Add(1,gone); // isolate cleanup from the independent seat revision guard
        Spawn(1); Spawn(3);
        Check(Applied.SequenceEqual(["3/1/Stay/21/7"]) && Actions.SequenceEqual([(1,false)]) && outside,
              "host disconnect clears only the missing peer before first pose");
        Reset();
        arriving=false;
    }
    public static void Run()
    {
        ModEntry._net=Net; ModEntry.me=Local;
        Set(Mod,"_netRole",NetRole.Client);
        Set(Mod,"_appliedBossHeroTeleportLevels",new HashSet<string>());
        Set(Net,"_role",NetRole.Client); Set(Net,"ID",2);
        Set(Net,"_sync",sync);
        Set(Net,"_useSteamTransport",true);
        Set(Net,"_cts",new System.Threading.CancellationTokenSource());
        Set(Net,"_remotes",Activator.CreateInstance(AccessTools.Field(typeof(NetNode),"_remotes").FieldType)!);
        Set(Net,"_pendingAttacks",new NetNode.PendingQueue<NetNode.RemoteAttack>(8));
        Set(Net,"_pendingBossHeroTeleports",Boss);
        Net.MotionClock=()=>now;
        Patch(typeof(ModCore.Module<ModCore.Modules.Game>),"get_Instance",nameof(Skip));
        Patch(typeof(ModEntry),"GetCurrentLevelId",nameof(GetId));
        Patch(typeof(ModEntry),"TryApplyRemoteWeaponUpdate",nameof(Apply));
        Patch(typeof(ModEntry),"MaybeReaffirmHeroAnim",nameof(Skip));
        Patch(typeof(ModEntry),"SuppressBossCineSend",nameof(Skip));
        Patch(typeof(NetNode),"TickSend",nameof(Offer));
        Patch(typeof(dc.Entity),"get_spr",nameof(GetSprite));
        Patch(typeof(dc.Entity),"get__level",nameof(GetLevel));
        Patch(typeof(dc.Entity),"get_destroyed",nameof(Skip));
        Patch(typeof(dc.Entity),"get_life",nameof(Alive));
        Patch(typeof(dc.libs.Process),"get_destroyed",nameof(Skip));
        Patch(typeof(dc.pr.Level),"get_map",nameof(GetMap));
        Patch(typeof(dc.level.LevelMap),"get_id",nameof(Skip));
        Patch(typeof(dc.Entity),"get_dir",nameof(Skip));
        Patch(typeof(dc.Entity),"set_dir",nameof(Skip));
        Patch(typeof(dc.Entity),"cancelVelocities",nameof(Skip));
        Patch(typeof(Hero),"setPosPixel",nameof(Move));
        Patch(typeof(dc.h2d.Object),"get_x",nameof(GetX));
        Patch(typeof(dc.h2d.Object),"get_y",nameof(GetY));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase),"get_HashlinkPointer",nameof(Pointer));
        Combat();
        Teleports();
        using var module=Mono.Cecil.ModuleDefinition.ReadModule(typeof(ModEntry).Assembly.Location);
        var entry=module.GetType(typeof(ModEntry).FullName);
        Placements(entry);
        Visibility();
        Arrival();
        string[] Calls(string name) => entry.Methods.Single(m=>m.Name==name).Body.Instructions
            .Select(i=>i.Operand).OfType<Mono.Cecil.MethodReference>().Select(m=>m.Name).ToArray();
        Check(!Calls("ReceiveGhostAttacks").Contains("IsLocalDiveNetGuardActive") &&
              Calls("TryHandleRemoteDiveAttack").Contains("IsLocalDiveNetGuardActive"),"only dive handler owns dive guard");
        Check(Calls("OnFrameUpdate")[0]=="Frame","module frame first");
        Check(entry.Properties.Any(p=>p.Name=="IsRemoteKingCreationBlocked" && p.GetMethod.IsStatic),"reflection property retained");
        Console.WriteLine($"ROOM-ENTRY checks={checks} failed={failures}");
        if (failures>0) throw new Exception($"{failures} room-entry failures");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try { $fixture.GetType('RoomEntryChecks',$true)::Run() }
catch { Write-Output $_.Exception.GetBaseException().ToString(); throw }
Write-Output 'ROOM-ENTRY PASS attacks, deferred equipment, teleport cuts and held boss placement'
