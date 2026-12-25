# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
# Part 19 on the built DLL. Native proxy properties use the same managed stand-ins as TombstoneDiet.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-part19-').FullName
$env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','HashlinkNET.Bytecode') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
$null = [Reflection.Assembly]::LoadFrom($dll)
$proxy = Join-Path $private 'GameProxy.dll'
& (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
$fixture = Get-Content -Raw (Join-Path $PSScriptRoot 'fixtures/PetDamageChecks.cs')
$source = Join-Path $private 'Peers.cs'
$fixture.Replace('public static class PetDamageChecks','public static partial class PetDamageChecks') | Set-Content $source
$probe = Join-Path $private 'Part19.cs'
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc.en;
using Level = dc.pr.Level;
using Type = System.Type;
using HarmonyLib;

public static partial class PetDamageChecks
{
    static readonly Type sf = Mod.GetType("CoopSyncFixes", true)!;
    static Type Holder(string name) => sf.GetNestedType(name, Any)!;
    static object Value(string name) => FieldOf(ms, name).GetValue(null)!;
    static object? Cache(string name, string? holder = null) =>
        (holder == null ? sf : Holder(holder))?.GetField(name, Static)?.GetValue(null);
    static T Call<T>(string name) where T : Delegate => sf.GetMethod(name, Static)!.CreateDelegate<T>();
    static void Bytes(string label, Action operation)
    {
        for (int i = 0; i < 512; i++) operation();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; i++) operation();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(bytes == 0, label, $"4096 iterations, bytes={bytes}");
    }

    delegate bool Remote(NetNode net,int id,out object record,out long sequence,out double x,out double y,out string level,out int life);
    delegate bool Receive(NetNode node,string line,int? sender,ref string? forward,ref bool result);
    static void OrdinaryPair(NetNode net)
    {
        var descriptor = FieldOf(Mod.GetType("DeadCellsMultiplayerMod.RunLaunchCoordinator",true)!,"_remoteDescriptor");
        var saved = descriptor.GetValue(null);
        var hero = FieldOf(entryType,"me");
        var savedHero = hero.GetValue(null);
        object Slot(string name)
        {
            var table = Cache(name)!;
            return table.GetType().GetMethod("GetOrCreateValue")!.Invoke(table,new object[]{net})!;
        }
        try
        {
            descriptor.SetValue(null,Blank(descriptor.FieldType));
            hero.SetValue(null,null);
            var handshake = Slot("CineHandshakes");
            FieldOf(handshake.GetType(),"WelcomeAccepted").SetValue(handshake,true);
            var connection = Slot("ClientConnections");
            string nonce = Guid.NewGuid().ToString("N");
            FieldOf(connection.GetType(),"Nonce").SetValue(connection,nonce);
            FieldOf(sf,"CineModuleInitialized").SetValue(null,true);
            string line = $"CSFCINEANIM1|1|{nonce}|{Guid.Empty:N}|0|0|UHJpc29uU3RhcnQ=|YXRr|3|1";
            var read = Call<Receive>("ReadCinematicAttackAnimation");
            long before = (long)Cache("CinePresentationReceived")!;
            Bytes("guest outside scene",()=>{
                string? forward = line;
                bool result = false;
                if (read(net,line,null,ref forward,ref result) || forward!=null || !result) throw new Exception("consume");
            });
            Check((long)Cache("CinePresentationReceived")! == before+512+4096, "guest admission","all warm and measured lines accepted");
        }
        finally
        {
            FieldOf(sf,"CineModuleInitialized").SetValue(null,false);
            descriptor.SetValue(null,saved);
            hero.SetValue(null,savedHero);
        }
    }

    static void Presentation(NetNode net)
    {
        var node = typeof(NetNode);
        object? Read(string holder, string name, object target) => (Cache(name, holder) as Delegate)?.DynamicInvoke(target);
        foreach (var (member,field) in new[]{("Sync","_sync"),("Remotes","_remotes")})
            Check(ReferenceEquals(Read("CsfElevatorRemote", member, net),FieldOf(node,field).GetValue(net)), member, field);
        var entry = Blank(entryType);
        var downed = FieldOf(entryType,"_remoteDowned");
        downed.SetValue(entry,Activator.CreateInstance(downed.FieldType));
        Check(ReferenceEquals(Read("CsfElevatorMod","Downed",entry),downed.GetValue(entry)), "Downed", downed.Name);
        var read = Call<Remote>("ReadElevatorRemotePosition");
        var lifts = Call<Func<Level,List<dc.en.inter.Elevator>>>("CurrentSimpleElevators");
        Bytes("ride lookup and absent level", () => { read(net,1,out _,out _,out _,out _,out _,out _); lifts(null!); });

        var transition = entryType.GetProperty("IsRemoteKingTransitionActive",Static)!;
        var blocked = entryType.GetProperty("IsRemoteKingCreationBlocked",Static)!;
        var index = entryType.GetMethod("TryGetClientIndex",Static)!;
        var dirty = entryType.GetMethod("MarkGhostHeadDirty",Static)!;
        sf.GetMethod("BindElevatorRideCalls",Static)?.Invoke(null,new object[]{index,dirty,transition,blocked});
        object[] legacy = { 1, 2, -1 }, bound = (object[])legacy.Clone();
        bool found = (bool)index.Invoke(null,legacy)!;
        Check(found && (bool?)((Cache("ElevatorRideClientIndex") as Delegate)?.DynamicInvoke(bound)) == found &&
              Equals(bound[2],legacy[2]),"ride client index",index.Name);
        var flags = (bool[])FieldOf(entryType,"clientHeadDirty").GetValue(null)!;
        dirty.Invoke(null,new object[]{0,true}); bool expected = flags[0]; flags[0] = false;
        (Cache("ElevatorRideHeadDirty") as Action<int,bool>)?.Invoke(0,true);
        Check(expected && flags[0] == expected, "ride dirty",dirty.Name);

        var bind = sf.GetMethod("BindCinePresentation",Static);
        Check(bind != null && Equals(bind.Invoke(null,new object[]{typeof(object),node}),false) &&
              Equals(bind.Invoke(null,new object[]{entryType,typeof(object)}),false), "missing cine members", "off before hooks");
        bool ready = Equals(bind?.Invoke(null,new object[]{entryType,node}),true);
        Check(ready,"cine install","real types");
        if (ready) OrdinaryPair(net);
        foreach (var (member,field) in new[]{("CineClientsLock","_clientsLock"),("CineTcpClients","_clients"),("CineSteamClients","_steamClients")})
            Check(Equals(Cache(member),FieldOf(node,field)),member,field);
        var attack = entryType.GetMethod("IsAttackAnim",Static)!;
        var classify = Cache("CineAttackAnim") as Func<string,bool>;
        Check(classify != null && new[]{"idle","atk","run","shoot","w_sword"}.All(a =>
              classify(a) == (bool)attack.Invoke(null,new object[]{a})!),"classify",attack.Name);
        foreach (var prefix in new[]{"ElevatorRide","Cine"})
        {
            var active = Cache(prefix+"TransitionActive") as Func<bool>;
            var creation = Cache(prefix+"CreationBlocked") as Func<bool>;
            Check(active != null && active() == (bool)transition.GetValue(null)!,prefix,transition.Name);
            foreach (long deadline in new[]{long.MaxValue,0L})
            {
                FieldOf(entryType,"s_remoteKingCreationBlockedUntilTicks").SetValue(null,deadline);
                Check(creation != null && creation() == (bool)blocked.GetValue(null)! && creation() == (deadline != 0),
                      prefix, blocked.Name+" ticks="+deadline);
            }
            if (active != null && creation != null && classify != null)
                Bytes(prefix+" live guards", () => { active(); creation(); classify("walk"); });
        }
    }

    sealed class BadCache
    {
        static BadCache() { throw new MissingFieldException("removed"); }
    }
    static void Bindings(Mob mob)
    {
        var prepare = sf.GetMethod("PrepareMobBindings",Static);
        Check(prepare != null && Equals(prepare.Invoke(null,new object[]{new[]{typeof(BadCache)}}),false),
              "missing field in holder","false, no frame exception");
        foreach (var (holder,member,field) in new[]{
            ("CsfMobExtras","PendingCulledMobDeaths","s_pendingCulledMobDeaths"),
            ("CsfMobExtras","ClientPendingBossAttacks","clientPendingBossAttacks"),
            ("CsfMobs","MobToId","MobToId"),("CsfMobs","IdToMob","IdToMob"),
            ("CsfMobs","ClientMobTargets","clientMobTargets"),("CsfMobs","ClientLastReportedMobLife","clientLastReportedMobLife"),
            ("CsfDeathCalls","Ledger","s_clientMobLifecycle")})
            Check(ReferenceEquals(Cache(member,holder),Value(field)),member,field);
        foreach (var (member,field) in new[]{("LevelIdentityReady","s_levelIdentityReady"),("CurrentLevel","currentLevel"),
            ("LevelIdentityToken","s_levelIdentityToken"),("LevelIdentityGeneration","s_levelIdentityGeneration"),
            ("AuthoritativeClientMobDieDepth","authoritativeClientMobDieDepth")})
            Check(Equals(((Delegate)Cache(member,"CsfMobLive")!).DynamicInvoke(),Value(field)),member,field);
        var coordinator = Mod.GetType("DeadCellsMultiplayerMod.RunLaunchCoordinator",true)!;
        var descriptor = FieldOf(coordinator,"_remoteDescriptor");
        var old = descriptor.GetValue(null);
        var test = Blank(descriptor.FieldType);
        descriptor.SetValue(null,test);
        Check(ReferenceEquals((Cache("Remote","CsfDeathCalls") as Func<object>)?.Invoke(),test),"lock-free fault identity",descriptor.Name);
        descriptor.SetValue(null,old);
        foreach (var (owner,holder,member,name,arg) in new (Type,string,string,string,object?)[]{
            (ms,"CsfMobs","SyncQuiesced","IsSyncQuiescedForTransition",null),
            (ms,"CsfMobs","LevelMatches","DoesLevelMatchCurrentIdentityLocked",mob._level),
            (ms,"CsfMobCalls","MobCulledLocally","IsMobCulledLocally",mob),
            (Mod.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers",true)!,"CsfMobCalls","IsBossMob","IsBossMob",mob)})
        {
            var args = arg == null ? Array.Empty<object>() : new[]{arg};
            Check(Equals(((Delegate)Cache(member,holder)!).DynamicInvoke(args),owner.GetMethod(name,Static)!.Invoke(null,args)),
                  member,name);
        }
        foreach (var (member,name) in new[]{("Run","RunAuthoritativeClientDeathNow"),("Clear","ClearPendingClientAuthoritativeDeath")})
        {
            var method = ms.GetMethod(name,Static)!;
            var bound = Cache(member,"CsfDeathCalls") as Delegate;
            Check(bound?.Method.Name=="Csf_Call_"+method.Name && bound.Method.ReturnType==method.ReturnType,
                  member,name);
        }
        var pending = (IList)Value("clientPendingBossAttacks");
        var type = pending.GetType().GetGenericArguments()[0];
        var attack = new NetNode.MobAttack(87,"skill",false,null,0,0,0);
        pending.Add(Activator.CreateInstance(type,attack,100d));
        var at = Cache("AttackAt","CsfDeathCalls") as Func<int,NetNode.MobAttack>;
        Check(at != null && Equals(at(0),FieldOf(type,"Attack").GetValue(pending[0])), "boxed boss attack replaced",type.Name);
        Bytes("pending boss filter",Call<Action>("FencePendingAttacks"));
        pending.Clear();
    }

    delegate void Filter<T>(ref IReadOnlyList<T> rows);
    static void Filters(int generation, int id)
    {
        var prefix = Call<Filter<NetNode.MobStateSnapshot>>("EliteFencePendingPositiveLife");
        var lifecycle = Call<Filter<NetNode.MobStateSnapshot>>("FenceDeadStates");
        NetNode.MobStateSnapshot Row(int n,int hp) => new(n,0,0,1,hp,100,"run","",generation:generation);
        var original = new List<NetNode.MobStateSnapshot>{Row(101,1),Row(id,2),Row(103,3),Row(id,0)};
        IReadOnlyList<NetNode.MobStateSnapshot> first = original;
        prefix(ref first);
        var second = new List<NetNode.MobStateSnapshot>{Row(id,1),Row(105,4)};
        IReadOnlyList<NetNode.MobStateSnapshot> nested = second;
        prefix(ref nested);
        Check(first.Count==3 && first[0].Index==101 && first[1].Index==103 && first[2].Life==0 &&
              nested.Count==1 && nested[0].Index==105 && original.Count==4 && original[1].Life==2,
              "elite filter","ordered subsequence, nested lease and original intact");
        lifecycle(ref first);
        Check(first.Count==2 && first[1].Index==103 && original.Count==4,"lifecycle filter","zero HP intent fenced");
        Bytes("mixed rejected states", () => {
            IReadOnlyList<NetNode.MobStateSnapshot> rows = original;
            prefix(ref rows); lifecycle(ref rows);
            if (rows.Count!=2 || rows[1].Index!=103) throw new Exception("selection");
        });
        var deaths = Call<Filter<NetNode.MobDie>>("FenceDeadDies");
        Value("s_clientMobLifecycle").GetType().GetMethod("MarkDead")!.Invoke(Value("s_clientMobLifecycle"),new object[]{generation,id});
        var dies = new List<NetNode.MobDie>{new(1,id,1,1,generation),new(1,933,1,1,generation)};
        Bytes("mixed rejected deaths", () => {
            IReadOnlyList<NetNode.MobDie> rows = dies;
            deaths(ref rows);
            if (rows.Count!=1 || rows[0].MobIndex!=933 || dies.Count!=2) throw new Exception("receipt order");
        });
    }

    static bool Outside(ref bool __result) { __result = true; return false; }
    static bool OffScreen(ref bool __result) { __result = false; return false; }
    static int callbacks, attempts, clears;
    static void Attempt() => attempts++;
    static void ClearPending() => clears++;
    static bool Complete(Mob __instance)
    {
        callbacks++;
        __instance.onDieDone = true;
        return false;
    }

    static void NativeFence(Mob m)
    {
        var depth = FieldOf(ms,"authoritativeClientMobDieDepth");
        var build = FieldOf(ms,"s_levelIdentityGeneration");
        int serial = (int)build.GetValue(null)!;
        var has = Call<Func<Mob,bool>>("EliteHasNativeFault");
        var clear = Call<Func<Mob,bool>>("EliteKeepIncompletePending");
        var hide = Call<Func<Mob,bool>>("EliteDoNotAbandonNativeDeath");
        var bridge = Call<Action<object,Mob>>("EliteInvokeOriginalDeath");
        var failure = new InvalidOperationException("onDie");
        Hook_Mob.orig_onDie body = _ => throw failure;
        var state = new object?[]{m,null};
        depth.SetValue(null,1);
        try
        {
            bool entered = (bool)sf.GetMethod("EliteEnterNativeFaultScope",Static)!.Invoke(null,state)!;
            Exception? observed = null;
            try { bridge(body,m); } catch(Exception error) { observed=error; }
            var returned = sf.GetMethod("EliteFinishNativeFaultScope",Static)!.Invoke(null,new[]{m,state[1],observed});
            Check(entered && ReferenceEquals(observed,failure) && ReferenceEquals(returned,failure),
                  "native fault", "unwrapped original exception");
            Check(has(m) && !clear(m) && !hide(m),"native fault","retained through clear and hide");
            Bytes("fault identity",()=>{if(!has(m))throw new Exception("lost fault");});
            build.SetValue(null,serial+1);
            Check(!has(m),"new build","fault retired");
        }
        finally { depth.SetValue(null,0); build.SetValue(null,serial); }
    }

    static void PendingDeaths(World w)
    {
        var m = w.Replica;
        int gen = (int)Value("s_levelIdentityToken"), id = w.NetId;
        var pending = (HashSet<Mob>)Value("s_pendingCulledMobDeaths");
        var targets = (IDictionary)Value("clientMobTargets");
        var hp = (Dictionary<Mob,int>)Value("clientLastReportedMobLife");
        var type = targets.GetType().GetGenericArguments()[1];
        var old = Activator.CreateInstance(type,1.5,2.5,-1,90,120,"walk","test",3d,4d,5d,6d,true,true)!;
        targets[m] = old; hp[m] = 90;
        var remember = Call<Action<IReadOnlyList<NetNode.MobDie>>>("RememberDeathIntents");
        var has = Call<Func<int,int,bool>>("HasCurrentBuildDeathIntent");
        var dies = new List<NetNode.MobDie>{new(2,id,1,1,gen),new(1,id,1,1,gen+1)};
        remember(dies);
        Check(hp[m]==90 && !has(gen,id),"authority","wrong sender and old generation");
        dies.Add(new(1,id,1,1,gen));
        remember(dies);
        bool Preserved() => type.GetFields().All(f=>Equals(f.GetValue(targets[m]), f.Name=="Life"?0:f.GetValue(old)));
        Check(hp[m]==0 && Preserved() && has(gen,id),"remember","only Life changed, current build");
        Bytes("MOBDIE repeats with bound target",()=>remember(dies));
        var zero = Call<Action<Mob>>("EliteSetCachedZeroLife");
        hp[m]=55; zero(m);
        Check(hp[m]==0 && Preserved(),"repair reported HP","target already zero");
        targets[m]=old; zero(m);
        Check(hp[m]==0 && Preserved(),"repair target HP","reported already zero");
        targets.Remove(m); hp.Remove(m); zero(m);
        Check(!targets.Contains(m) && hp[m]==0, "missing target","never fabricated");
        targets[m]=old;
        var elite = Call<Func<bool>>("EliteRefreshPendingWake");
        var keep = Call<Func<bool>>("KeepDeferredDeathUntilAwake");
        var sleep = Call<Action<IReadOnlyList<NetNode.MobMoveSnapshot>>>("PlaceSleepingMoves");
        var states = Call<Action<IReadOnlyList<NetNode.MobStateSnapshot>>>("PlaceSleepingStates");
        var moves = new List<NetNode.MobMoveSnapshot>{new(id,0,0,1,"",gen)};
        var batch = new List<NetNode.MobStateSnapshot>{new(id,0,0,1,0,1,"","",generation:gen)};
        Bytes("sleeping postfixes",()=>{ sleep(moves); states(batch); });
        Bytes("empty pending",()=>{elite();keep();});
        m.isOnScreen=false; m.isOutOfGame=true; Fields<bool>.Set(m,true,"initDone"); pending.Add(m);
        FieldOf(ms,"s_syncQuiescedUntilTicks").SetValue(null,long.MaxValue);
        Check(!elite() && !keep() && pending.Contains(m) && Equals(old,targets[m]), "transition", "untouched intent");
        FieldOf(ms,"s_syncQuiescedUntilTicks").SetValue(null,0L);
        Check( elite() && !keep() && Preserved() && pending.Contains(m), "culled", "awake retry deferred");
        var take = sf.GetMethod("TakePendingDeaths",Static);
        var release = sf.GetMethod("ReturnPendingDeaths",Static);
        if(take != null && release != null)
        {
            var a = (List<Mob>)take.Invoke(null,null)!;
            pending.Add(w.HostEnemy);
            var b = (List<Mob>)take.Invoke(null,null)!;
            Check(a.Count==1 && b.Count==2 && !ReferenceEquals(a,b),"nested pending snapshots","independent");
            release.Invoke(null,new object[]{b}); release.Invoke(null,new object[]{a});
            pending.Remove(w.HostEnemy);
            Check(a.Count==0 && b.Count==0,"returned snapshots","no proxies retained");
        }
        else Check(false,"nested pending snapshots","missing lease");
        for (int i=0;i<9;i++)
        {
            var extra = NewMob(m.GetType(),w.Client,w.Client.TeamMob);
            extra.isOnScreen=false; extra.isOutOfGame=true; Fields<bool>.Set(extra,true,"initDone"); pending.Add(extra);
        }
        Bytes("10 pending, elite + lifecycle",()=>{elite();keep();});
        Check(callbacks==0 && pending.Count==10 && Preserved(), "sleep retention", "no timeout or callbacks");
        Filters(gen,id);
        NativeFence(m);
        m.isOnScreen=true; m.isOutOfGame=false;
        for (int i=0;i<3;i++){ elite(); keep(); }
        Check(callbacks==1 && attempts==1 && clears==1 && m.onDieDone && !pending.Contains(m) && pending.Count==9,"wake",$"onDie={callbacks} run={attempts} clear={clears}");
    }

    delegate void SelectWindow<T>(bool all,out T state);
    static void Catchup<T>(World w) where T:class
    {
        var select = Call<SelectWindow<T>>("SelectCatchupWindow");
        var restore = Call<Func<Exception?,T,Exception?>>("RestoreCatchupWindow");
        var scratch = (List<Mob>)Value("s_batchMobsScratch");
        var shared = Cache("Shared","CatchupWindow")!;
        Check(ReferenceEquals(scratch,FieldOf(typeof(T),"Scratch").GetValue(shared)), "catchup binding", "s_batchMobsScratch");
        scratch.Clear();
        for (int i=0;i<60;i++) scratch.Add(i==48 ? w.HostEnemy : w.Replica);
        select(true,out var first);
        select(true,out var nested);
        var failure = new Exception("pass");
        Check(first != null && nested==null && scratch.Count==48 && restore(failure,first)==failure &&
              scratch.Count==60 && scratch[48]==w.HostEnemy, "catchup", "48, nested no-op, original restored on fault");
        select(true,out var second);
        Check(scratch[0]==w.HostEnemy, "catchup", "rotation");
        restore(null,second);
        Bytes("catchup select and restore",()=>{select(true,out var lease);restore(null,lease);});
        scratch.Clear();
    }

    public static int Part19()
    {
        Install();
        FieldsOn(typeof(dc.Entity),"initDone");
        Replace(typeof(dc.Entity).GetMethod("_isOutOfGame",Any),nameof(Outside));
        Replace(typeof(dc.Entity).GetMethod("_isOnScreen",Any),nameof(OffScreen));
        Replace(typeof(Mob).GetMethod("onDie",Any),nameof(Complete));
        Replace(ms.GetMethod("GetMobAnimManager",Static),nameof(Skip));
        var w = NewWorld();
        Bindings(w.Replica);
        Presentation(w.Client.Net);
        typeof(PetDamageChecks).GetMethod(nameof(Catchup),Static)!.MakeGenericMethod(Holder("CatchupWindow")).Invoke(null,new object[]{w});
        // Bind before these prefixes. The cached calls must still enter later Harmony patches.
        Replace(ms.GetMethod("RunAuthoritativeClientDeathNow",Static),nameof(Attempt));
        Replace(ms.GetMethod("ClearPendingClientAuthoritativeDeath",Static),nameof(ClearPending));
        PendingDeaths(w);
        Console.WriteLine($"Part19Reflection cases={passed+failed} failures={failed}");
        return failed;
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
$checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$probe) -References ($refs + $proxy + $dll)
$failed = $checks.GetType('PetDamageChecks',$true)::Part19()
exit [int]($failed -ne 0)
