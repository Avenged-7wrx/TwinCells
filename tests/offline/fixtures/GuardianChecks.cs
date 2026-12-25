using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.en;
using dc.hl.types;
using dc.level;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Mob = dc.en.Mob;
using Source = dc.level.Mob;

// Drive the shipped join manifest, registry maps, attach observer and onDamage hook. Only
// VM fields/calls, unrelated join side effects and the final transport boundary are supplied.
public static class GuardianChecks
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static readonly Type Sync = MobDrawNative.Sync, Fixes = typeof(CoopSyncFixes);
    static readonly Harmony Hooks = new("TwinCells.Offline.Guardian");
    static readonly Dictionary<object, nint> Pointers = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<ArrayObj, object[]> Arrays = new(ReferenceEqualityComparer.Instance);
    static readonly List<NetNode.MobEventUpdate> Sent = new();
    static readonly List<string> Payloads = new();
    sealed class Decisions : ILogEventSink
    {
        internal readonly List<string> Lines = new();
        public void Emit(LogEvent e)
        {
            if (!e.MessageTemplate.Text.StartsWith("[MobSync] client bind ",StringComparison.Ordinal)) return;
            string line=e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture);
            Lines.Add(line); Console.WriteLine(line);
        }
    }
    static readonly Decisions Diagnostic = new();
    static List<NetNode.MobRegistryEntry>? registry;
    static int hostReplays;
    static Level level = null!;
    static Room room = null!;
    static Source source = null!;
    static Mob actor = null!, replica = null!;
    static NetNode net = null!;
    static int created, nativeCalls, failed, passed;
    const int Token = 990752799;
    static readonly Action<Level,Source,Mob> Attach = typeof(ShrineReplicaPatch).GetMethod("ObserveAttached", Any)!
        .CreateDelegate<Action<Level,Source,Mob>>();
    static readonly Action<dc.en.Hook_Mob.orig_onDamage,Mob,AttackData> Damage = Sync.GetMethod("Hook_Mob_onDamage", Any)!
        .CreateDelegate<Action<dc.en.Hook_Mob.orig_onDamage,Mob,AttackData>>(RuntimeHelpers.GetUninitializedObject(Sync));
    static readonly Action<dc.en.Hook_Mob.orig_beforeTryToPreventDeath,Mob,AttackData,double> Before = Sync.GetMethod("Hook_Mob_beforeTryToPreventDeath", Any)!
        .CreateDelegate<Action<dc.en.Hook_Mob.orig_beforeTryToPreventDeath,Mob,AttackData,double>>(RuntimeHelpers.GetUninitializedObject(Sync));
    static readonly dc.en.Hook_Mob.orig_beforeTryToPreventDeath VanillaBefore = (_, _, _) => { };
    static readonly dc.en.Hook_Mob.orig_onDamage Vanilla = (mob, attack) => nativeCalls++;
    // Entity.applyAttackResult: a dead target is ignored, then life, inflictedDmg, beforeTryToPreventDeath and
    // onDamage. No strike here kills.
    static void Strike(Mob mob)
    {
        int life = mob.life;
        if (life <= 0) return;
        mob.life = life - 28;
        Attack.inflictedDmg = 28;
        Before(VanillaBefore, mob, Attack, life);
        Damage(Vanilla, mob, Attack);
        net.FlushMobHits(); // a strike waits for the frame's flush
    }
    static readonly dc.pr.Hook_Level.orig_registerEntity VanillaRegister = (map,entity) => { };
    static void Register()
    {
        Call(Sync,"Hook_Level_registerEntity",VanillaRegister,level,actor);
        if(room.mobs.length!=0) Attach(level,source,actor);
    }
    static readonly AttackData Attack = Blank<AttackData>();
    static readonly Action<NetNode>? Births = Sync.GetMethod("FlushClientBirthWork", Any)?.CreateDelegate<Action<NetNode>>();
    static readonly Action<NetNode>? Flush = Births == null ? null : n => { Births(n); n.FlushMobHits(); };

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Set(Type type, object? obj, string name, object? value) => type.GetField(name, Any)!.SetValue(obj, value);
    static object? Call(Type type, string name, params object?[] args) => type.GetMethod(name, Any)!.Invoke(null, args);
    static IDictionary Map(string name) => (IDictionary)Sync.GetField(name, Any)!.GetValue(null)!;
    static IList Tracked => (IList)Sync.GetField("trackedMobs", Any)!.GetValue(null)!;
    static void Stub(Type type, string method, string prefix)
    {
        var target = type.GetMethod(method, Any)!;
        Hooks.Patch(target.DeclaringType!.GetMethod(method,Any)!, prefix: new HarmonyMethod(typeof(GuardianChecks), prefix));
    }
    static void Fields(Type type, string names)
    {
        foreach (var name in names.Split(' '))
            foreach (var method in type.GetProperty(name, Any)!.GetAccessors(true))
                Hooks.Patch(method, transpiler: new HarmonyMethod(typeof(MobDrawNative), nameof(MobDrawNative.FieldBody)));
    }
    public static bool Yes(ref bool __result) { __result = true; return false; }
    public static bool Skip() => false;
    public static bool Pointer(object __instance, ref nint __result)
    {
        if (!Pointers.TryGetValue(__instance, out __result)) Pointers.Add(__instance, __result = Pointers.Count + 1);
        return false;
    }
    static readonly dc.pr._Game GameClass = Blank<dc.pr._Game>();
    public static bool GetGameClass(ref dc.pr._Game __result) { __result=GameClass; return false; }
    public static bool RoomAt(ref Room __result) { __result = room; return false; }
    public static bool At(ArrayObj __instance, int __0, ref object __result) { __result = Arrays[__instance][__0]; return false; }
    static ArrayObj Objects(params object[] entries)
    {
        var array = Blank<ArrayObj>(); array.length = entries.Length; Arrays.Add(array, entries); return array;
    }
    static string kind = "Archer", signature = "Archer|Archer";
    public static bool Text(ref string __result) { __result = kind; return false; }
    public static bool Create(ref Mob __result) { ++created; __result = replica; return false; }
    public static bool Destroy(dc.Entity __instance) { __instance.destroyed = true; return false; }
    static bool Terms(ref StrikeTerms __result) { __result = new(28, 0, 0, 0, 0); return false; }
    public static bool HostNativeDamage(Mob __0,double __1)
    {
        if (__1!=28 || !ReferenceEquals(__0,actor)) throw new InvalidOperationException("unexpected host replay");
        if (++hostReplays>1) __0.life-=7; // one invulnerable hit, then native mitigation
        return false;
    }
    internal static bool CountTransportOnly;
    internal static int TransportCount;
    static bool Send(ref NetNode.MobEventUpdate __0, ref bool __result)
    { __result=true; if(CountTransportOnly){TransportCount++;return false;}
      Sent.Add(__0); Payloads.Add(__0.Events[0]); return false; }
    public static bool Registry(ref List<NetNode.MobRegistryEntry> __0, ref bool __result)
    { __0=registry!; __result=registry!=null; registry=null; return false; }
    public static bool SameType(Mob __0, string __1, ref bool __result)
    { __result = __0.GetType().Name == kind && __1 == signature; return false; }
    public static bool Signature(ref string __result) { __result = signature; return false; }

    static void Install()
    {
        Fields(typeof(dc.Entity), "cx cy xr yr life maxLife dir destroyed onDieDone initDone _level spr");
        Fields(typeof(Level), "entities map isSubLevel isSecret");
        Fields(typeof(Source), "cx cy kind __uid elite loots inShrine disableEliteSkill");
        Fields(typeof(Mob), "elite loots type");
        Fields(typeof(AttackData), "inflictedDmg finalDmg dmgType");
        Fields(typeof(dc.LootType.InvItem), "Param0");
        Fields(typeof(dc.tool.InventItem), "kind");
        Fields(typeof(dc.tool.InventItemKind.Meta), "Param0");
        Fields(typeof(Level), "__uid boss");
        Fields(typeof(Room), "mobs id");
        Fields(typeof(LevelMap), "rooms");
        Fields(typeof(dc.Entity), "__uid");
        Stub(typeof(Game), "get_Class", nameof(GetGameClass));
        Stub(typeof(dc.pr._Game), "get_ME", nameof(Skip));
        var coordinator=Sync.Assembly.GetType("DeadCellsMultiplayerMod.RunLaunchCoordinator",true)!;
        var descriptor=coordinator.GetField("_remoteDescriptor",Any)!;
        descriptor.SetValue(null,RuntimeHelpers.GetUninitializedObject(descriptor.FieldType));
        Fields(typeof(ArrayBase), "length");
        Stub(typeof(HaxeProxyBase), "get_HashlinkPointer", nameof(Pointer));
        var elementRead = typeof(ArrayObj).GetMethod("getDyn", Any)!;
        Stub(elementRead.DeclaringType!, "getDyn", nameof(At));
        Stub(typeof(dc.String), "ToString", nameof(Text));
        Stub(typeof(LevelMap), "getRoomAt", nameof(RoomAt));
        Stub(typeof(Mob), "destroy", nameof(Destroy));
        Stub(Sync, "IsSyncMob", nameof(Yes));
        Stub(Sync, "TryCreateClientMobReplica", nameof(Create));
        if (Sync.GetMethod("CreateClientMobReplica", Any) != null)
            Stub(Sync, "CreateClientMobReplica", nameof(Create));
        Stub(Sync, "DoesMobMatchStateType", nameof(SameType));
        Stub(Sync, "BuildMobStateTypeSignature", nameof(Signature));
        Hooks.Patch(Sync.GetMethod("AreLikelySameNativeMobProxy", Any)!, prefix: new HarmonyMethod(Fixes, "NativeIdentity"));
        var binder=Sync.GetMethod("TryBindUnboundMobByTypeAndSpawnLocked",Any,null,new[] {typeof(int),typeof(string),typeof(double),
            typeof(double),typeof(HashSet<Mob>),typeof(Mob).MakeByRefType(),typeof(bool).MakeByRefType()},null)!;
        Hooks.Patch(binder,postfix:new HarmonyMethod(Fixes,"AllowDistinctHostId"));
        Stub(Sync, "IsDamageFromLocalPlayer", nameof(Yes));
        Stub(typeof(GuestStrikes), "Terms", nameof(Terms));
        Stub(Sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers")!, "IsBossMob", nameof(Skip));
        Stub(Sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossHpScaling")!, "ScaleForMultiplayer", nameof(Skip));
        Stub(typeof(NetNode), "SendCombatRow", nameof(Send));
        Stub(typeof(NetNode), "TryConsumeMobRegistry", nameof(Registry));
        Set(typeof(ShrineReplicaPatch),null,"Create",Sync.GetMethod("TryCreateClientMobReplica",Any));
        Hooks.Patch(Sync.GetMethod("ConsumeIncomingMobRegistry",Any)!,transpiler:new HarmonyMethod(typeof(ShrineReplicaPatch),"CaptureCreator"));
        foreach (var name in new[] {"ValidWireHeader", "AtWorldTarget"}) Stub(Fixes, name, nameof(Yes));
        foreach (var name in new[] {"PlaceSleepingReplica","AdoptWireManifest"})
            Stub(Fixes, name, nameof(Skip));
        Stub(Sync, "ApplyIncomingHostMobStates", nameof(Skip));
        Stub(Sync, "ApplyIncomingMobDies", nameof(Skip));
        Stub(Sync, "IsKnownRemoteHitSenderOnHost", nameof(Yes));
        Stub(Sync, "TryReplayIncomingSpecialHitReaction", nameof(HostNativeDamage));
        foreach (var name in new[] {"QueueHostMobDirty","TryWakeMobForForcedSimulation","TryApplyHostMobHitCombatRefresh"})
            Stub(Sync,name,nameof(Skip));
    }

    static Mob Actor()
    {
        Mob mob = kind == "Archer" ? Blank<dc.en.mob.Archer>() : Blank<dc.en.mob.Zombie>();
        mob._level=level; mob.cx=52; mob.cy=32; mob.xr=.364; mob.yr=1; mob.life=mob.maxLife=1124;
        mob.destroyed=false; mob.onDieDone=false; mob.initDone=true;
        return mob;
    }
    static Source Planned()
    {
        var s=Blank<Source>(); s.cx=52; s.cy=32; s.kind=Blank<dc.String>(); s.__uid=55;
        return s;
    }
    static void Reset(string mobKind = "Archer")
    {
        Sync.GetMethod("ResetClientBirthsLocked", Any)?.Invoke(null,null);
        foreach (var name in new[]{"MobToId","IdToMob","trackedMobIndices","clientLastReportedMobLife"}) Map(name).Clear();
        Tracked.Clear(); Sent.Clear(); Payloads.Clear(); created=nativeCalls=0; kind=mobKind; signature=kind+"|"+kind;
        level=Blank<Level>(); level.isSubLevel=true; level.map=Blank<LevelMap>(); level.entities=Objects();
        source=Planned(); room=Blank<Room>(); room.mobs=Objects(source);
        actor=Actor(); replica=Actor();
        Set(Sync,null,"currentLevel",level); Set(Sync,null,"s_levelIdentityToken",Token); Set(Sync,null,"s_levelIdentityReady",true);
        net=Blank<NetNode>(); Set(typeof(NetNode),net,"ID",2); Set(typeof(NetNode),net,"_role",NetRole.Client);
        Set(typeof(NetNode),net,"_useSteamTransport",true); Set(typeof(NetNode),net,"_cts",new CancellationTokenSource());
        Set(typeof(NetNode),net,"_sync",new object());
        Sync.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession")!.GetProperty("NetRef", Any)!.SetValue(null,net);
        ModEntry._net=net;
    }
    static object New(string name) => Activator.CreateInstance(Fixes.GetNestedType(name,Any)!,true)!;
    static void Put(object obj, string key, object value) => Set(obj.GetType(),obj,key,value);
    // Describe the fixture's host spawn independently of the arrival order on the client.
    // The pre-fix assembly has just the original four wire columns.
    static NetNode.MobRegistryEntry Publication(int id, int generation, Source? hostPlan, bool elite = false)
    {
        int cx=hostPlan?.cx ?? 52, cy=hostPlan?.cy ?? 32;
        var args=new object[]{id,generation,kind+"|"+kind,(cx+.66)*24,(cy+1d)*24};
        var shape=typeof(NetNode).GetNestedType("MobSpawn");
        if(shape==null)return new(id,generation,(string)args[2],(double)args[3],(double)args[4]);
        int flags=1 | (hostPlan==null?0:2) | ((hostPlan?.elite ?? elite)?4:0) |
            (hostPlan?.inShrine==true?8:0) | (hostPlan?.disableEliteSkill==true?16:0);
        var spawn=Activator.CreateInstance(shape,room.id,cx,cy,flags,kind,null)!;
        return (NetNode.MobRegistryEntry)Activator.CreateInstance(typeof(NetNode.MobRegistryEntry),
            id,generation,args[2],args[3],args[4],spawn)!;
    }
    static void Manifest(int id)
    {
        var join=New("WorldJoin"); var manifest=New("MobManifest"); var birth=New("MobBirth");
        Put(join,"Header",New("WorldHeader"));
        Put(join,"Manifest",manifest); Put(manifest,"Generation",Token); Put(manifest,"Level","PrisonCourtyard");
        var entry=Publication(id,Token,room.mobs.length==0?null:source,actor.elite);
        var spawn=entry.GetType().GetField("Spawn");
        if(spawn!=null)Put(birth,"Spawn",spawn.GetValue(entry)!);
        Put(birth,"Id",id); Put(birth,"BirthId",id); Put(birth,"Type",kind+"|"+kind);
        Put(birth,"X",52.66*24); Put(birth,"Y",33d*24); Put(birth,"CurrentX",55.1*24);
        Put(birth,"CurrentY",33d*24); Put(birth,"Life",1119); Put(birth,"MaxLife",1119);
        ((IList)manifest.GetType().GetField("Entries")!.GetValue(manifest)!).Add(birth);
        Call(Fixes,"ApplyJoinManifest",join);
    }
    static bool Owns(Mob mob,int id) => Equals(Map("MobToId")[mob],id) && ReferenceEquals(Map("IdToMob")[id],mob);
    static void Check(bool yes,string name)
    { Console.WriteLine((yes?"PASS ":"FAIL ")+name); if(yes)passed++;else failed++; }
    static void Hits(int n) { for(int i=0;i<n;i++)Strike(actor); }
    static bool Correct(int id,int count) => Sent.Count==count && Sent.TrueForAll(u=>
        u.Index==id && u.Generation==Token && u.Type==kind+"|"+kind) && Payloads.TrueForAll(p=>p.Split('|') is ["hit2",_,"28",..]);
    // Tickets have their own rows in Test-Wire113 and Test-HitVerdict. Here the wire is only open or closed.
    static bool wireOpen;
    static void SetWireOpen(bool open) => wireOpen=open;
    static void GateWire(bool enabled) => Set(Sync,null,"ClientHitWireAdmission",enabled ? (Func<NetNode,bool>)(_=>wireOpen) : null);
    static void ReceiveRegistry(int id,int generation)
    {
        registry=new(){Publication(id,generation,room.mobs.length==0?null:source,actor.elite)};
        Call(Sync,"ConsumeIncomingMobRegistry",net);
    }
    static void CheckHostReplay(int id)
    {
        var codec=Sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec",true)!;
        var hits=new List<NetNode.MobHit>();
        for(int i=0;i<Sent.Count;i++)
        {
            var u=Sent[i]; var frozen=new NetNode.MobEventUpdate(u.Index,u.X,u.Y,u.Dir,new[]{Payloads[i]},u.Type,u.Generation);
            var line=(string)Call(codec,"BuildMobEventsLine",(object)new[]{frozen})!;
            if(!NetNode.TryParseCombatEvents(line.Substring("MOBEVENT|".Length).TrimEnd(),true,2,out var parsed,out _))throw new Exception("strike parse failed");
            hits.AddRange(parsed!);
        }
        actor=Actor(); actor.life=actor.maxLife=1119; hostReplays=0;
        Map("IdToMob").Clear(); Map("MobToId").Clear(); Map("trackedMobIndices").Clear(); Tracked.Clear();
        Map("IdToMob")[id]=actor; Map("MobToId")[actor]=id; Map("trackedMobIndices")[actor]=0; Tracked.Add(actor);
        Set(typeof(NetNode),net,"_role",NetRole.Host); Set(typeof(NetNode),net,"ID",1);
        var apply=Sync.GetMethod("ApplyIncomingMobHits",Any,null,new[]{typeof(IReadOnlyList<NetNode.MobHit>),typeof(bool)},null)!;
        apply.Invoke(null,new object[]{hits,true});
        Console.WriteLine($"TRACE host id={id} decoded={hits.Count} nativeReplays={hostReplays} hp=1119->{actor.life}");
        Check(hits.Count==13 && hostReplays==13 && actor.life==1035,"strike codec and host apply preserve native mitigation and single replay");
    }
    delegate void Holding(NetNode net,Mob mob,int id,in StrikeTerms terms,double x,double y);
    static void Costs()
    {
        Reset(); level.entities=Objects(actor); Attach(level,source,actor); Tracked.Add(actor); Map("trackedMobIndices")[actor]=0; Manifest(142);
        var gate=Sync.GetField("ClientHitWireAdmission",Any);
        if(gate!=null){GateWire(true);SetWireOpen(true);}
        actor.life=actor.maxLife=1000000; Sent.EnsureCapacity(12000);Payloads.EnsureCapacity(12000); Hits(1000);
        long startBound=Stopwatch.GetTimestamp(), bBound=GC.GetAllocatedBytesForCurrentThread(); Hits(10000);
        long bytesBound=GC.GetAllocatedBytesForCurrentThread()-bBound;
        Console.WriteLine($"COST bound onDamage n=10000 bytes={bytesBound} ns/call={Stopwatch.GetElapsedTime(startBound).TotalNanoseconds/10000:F1}");
        if(gate!=null)GateWire(false);
        if(Flush==null)return;
        const int n=100000;
        Reset(); Attach(level,source,actor); Flush(net);
        for(int i=0;i<2000;i++){Attach(level,source,actor); Flush(net);}
        long start=Stopwatch.GetTimestamp(), b=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<n;i++)Attach(level,source,actor);
        long a=GC.GetAllocatedBytesForCurrentThread()-b; double ns=Stopwatch.GetElapsedTime(start).TotalNanoseconds/n;
        Console.WriteLine($"COST idle native attach n={n} bytes={a} ns/call={ns:F1}");
        Check(a==0,"idle attach allocation"); start=Stopwatch.GetTimestamp(); b=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<n;i++)Flush(net);
        a=GC.GetAllocatedBytesForCurrentThread()-b; ns=Stopwatch.GetElapsedTime(start).TotalNanoseconds/n;
        Console.WriteLine($"COST idle frame guard n={n} bytes={a} ns/call={ns:F1}"); Check(a==0,"idle frame allocation");
        var hold=Sync.GetMethod("HoldClientHit",Any)!.CreateDelegate<Holding>(); var terms=new StrikeTerms(28,0,0,0,0);
        hold(net,actor,-1,in terms,12,24); b=GC.GetAllocatedBytesForCurrentThread(); start=Stopwatch.GetTimestamp();
        for(int i=0;i<200;i++)hold(net,actor,-1,in terms,12,24);
        a=GC.GetAllocatedBytesForCurrentThread()-b; ns=Stopwatch.GetElapsedTime(start).TotalNanoseconds/200;
        Console.WriteLine($"COST waiting hit n=200 bytes={a} ns/call={ns:F1}"); Check(a==0,"waiting hit allocation");

        const int births=256;
        Reset(); var sources=new Source[births]; var natives=new Mob[births];
        for(int i=0;i<births;i++)
        {
            var old=Actor(); var local=Actor(); var plan=Planned(); plan.cx=100+i; old.cx=local.cx=plan.cx;
            sources[i]=plan; natives[i]=local; room.mobs=Objects(plan);
            int id=1000+i; Map("MobToId")[old]=id; Map("IdToMob")[id]=old; Map("trackedMobIndices")[old]=Tracked.Count; Tracked.Add(old);
            Call(Sync,"RememberPublishedBirthLocked",old,Publication(id,Token,plan));
            _=old.HashlinkPointer; _=local.HashlinkPointer; _=level.HashlinkPointer;
        }
        // IsBirthCandidate reads the runtime type name. Holding just the string
        // does not retain the CLR reflection cache across GC. Keep a member of
        // this fixture's one concrete type alive, without attaching any of the
        // 256 fresh owners or excluding the first call from the byte count.
        var type=natives[0].GetType();
        var metadata=type.GetMethod(nameof(ToString),Type.EmptyTypes)!;
        if(metadata.ReflectedType!=type || type.Name!=kind)throw new InvalidOperationException("unexpected native type");
        start=Stopwatch.GetTimestamp(); b=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<births;i++)Attach(level,sources[i],natives[i]);
        a=GC.GetAllocatedBytesForCurrentThread()-b;ns=Stopwatch.GetElapsedTime(start).TotalNanoseconds/births;
        GC.KeepAlive(metadata);
        int owned=0;
        for(int i=0;i<births;i++)if(Owns(natives[i],1000+i))owned++;
        Console.WriteLine($"COST matched native attach n={births} bytes={a} ns/call={ns:F1} owners={owned}");
        Check(a==0 && owned==births,"matched attach allocation and ownership");
    }
    public static void Run()
    {
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(Diagnostic).CreateLogger();
        Install();
        Reset(); Manifest(136); Check(created==1 && Owns(replica,136),"snapshot-first creates the sole provisional owner");
        level.entities=Objects(replica,actor); Attach(level,source,actor); Hits(13); Flush?.Invoke(net);
        Console.WriteLine($"TRACE R1c native={Map("MobToId")[actor]??"null"} replica={Map("MobToId")[replica]??"null"} hp={actor.life} nativeCalls={nativeCalls} sends={Sent.Count}");
        Check(Owns(actor,136) && !Map("MobToId").Contains(replica),"native owns 136 before hit");
        Check(Correct(136,13) && nativeCalls==13,"13 native calls and 13 wire intents on 136");
        Check(replica.destroyed && !actor.destroyed && Tracked.Count==1,"retire only the synthetic owner");
        Manifest(136); Flush?.Invoke(net);
        var cached=Call(Fixes,"CurrentClientBirthMap")!;
        var births=(IDictionary)cached.GetType().GetField("Births",Any)!.GetValue(cached)!;
        var record=births[136]!;
        Check(ReferenceEquals(record.GetType().GetField("Native",Any)!.GetValue(record),actor) && Owns(actor,136) && created==1,
            "repeated manifest replaces the provisional owner in retained map history");
        Reset(); level.entities=Objects(actor); Attach(level,source,actor); Tracked.Add(actor); Map("trackedMobIndices")[actor]=0;
        Manifest(142); Hits(3); Check(created==0 && Owns(actor,142) && Correct(142,3),"native-first R1h stays 3/3");
        Reset("Zombie"); level.entities=Objects(actor); Register(); Hits(13);
        Check(Sent.Count==0 && actor.life==1124,"unpublished hits await ownership without speculative HP loss");
        Manifest(301); Flush?.Invoke(net); Flush?.Invoke(net); Manifest(301); Flush?.Invoke(net);
        Check(Owns(actor,301) && Correct(301,13) && nativeCalls==13,"untracked native and 13 held hits, repeated manifest and drain");
        if(Flush!=null)CheckHostReplay(301);
        Reset("Zombie"); Manifest(302); var foreign=Planned(); Attach(level,foreign,actor);
        Check(Owns(replica,302),"same-cell foreign source rejected");
        Attach(level,source,actor); Check(Owns(actor,302),"runtime sublevel native source of another mob class");
        Reset(); room.mobs=Objects(source,Planned()); Manifest(136); Attach(level,source,actor);
        Check(Owns(replica,136),"two interchangeable planned sources cannot steal an ID");
        Reset(); Hits(1); Reset(); level.entities=Objects(actor); Register(); Manifest(136); Flush?.Invoke(net);
        Check(Sent.Count==0,"same token after rebuild cannot replay old input");
        Reset(); ReceiveRegistry(136,Token+1); Check(created==0,"stale MOBREG rejected before source selection");
        ReceiveRegistry(136,Token); Attach(level,source,actor); Hits(1); Flush?.Invoke(net);
        Check(Owns(actor,136) && Correct(136,1),"MOBREG creator with shipped shrine transpiler");
        if(Flush!=null)
        {
            Reset("Zombie"); room.mobs=Objects(); Manifest(401); level.entities=Objects(replica);
            // Entity.set_level registers first. Its caller then finishes native init.
            actor._level=null!; actor.initDone=false;
            Call(Sync,"Hook_Level_registerEntity",(dc.pr.Hook_Level.orig_registerEntity)((l,e)=>l.entities=Objects(replica,e)),level,actor);
            actor._level=level; actor.initDone=true;
            Hits(2); Flush(net); Flush(net);
            Check(Owns(actor,401) && Correct(401,2) && replica.destroyed,"source-less late runtime registration and one send per held hit");
            Reset(); Manifest(136); var nativeSlot=Tracked.Count; Tracked.Add(actor); Map("trackedMobIndices")[actor]=nativeSlot;
            Attach(level,source,actor); Flush(net);
            Check(Owns(actor,136) && Tracked.Count==1 && Equals(Map("trackedMobIndices")[actor],0),"already-tracked native swaps into sole reciprocal slot");
            Reset(); level.entities=Objects(actor); Register(); Manifest(136);
            GateWire(true); SetWireOpen(false); Hits(2); Flush(net);
            Check(Sent.Count==0,"closed world wire holds even an already bound hit");
            SetWireOpen(true); Flush(net); Flush(net); Check(Correct(136,2),"opening the world wire releases exactly once");
            GateWire(false);
            Reset(); Hits(1); Set(Sync,null,"s_nextBindDiagnostic",0L);
            Check((int)Sync.GetField("s_heldClientHitCount",Any)!.GetValue(null)! == 1,"one intent stored without a host ID");
            Call(Sync,"ResetClientBirthsLocked"); Flush(net); Check(Sent.Count==0,"terminal reset discards pre-rebuild intent");
            Reset(); Set(Sync,null,"suppressMobHitSendDepth",1); Hits(1); Set(Sync,null,"suppressMobHitSendDepth",0);
            Register(); Manifest(136); Flush(net); Check(Sent.Count==0,"suppressed replay never becomes an outgoing hit");
            Reset(); Hits(257); Set(Sync,null,"s_nextBindDiagnostic",0L); int lines=Diagnostic.Lines.Count;
            Flush(net); Flush(net);
            Check(Diagnostic.Lines.Count==lines+1 && Diagnostic.Lines[^1].Contains("hit-buffer-full"),"overflow emits a single cold diagnostic");
            Register(); Manifest(136); Flush(net); Flush(net);
            Check(Correct(136,256),"accepted burst drains exactly once in capacity order");
            Reset(); Hits(1); var held=(Array)Sync.GetField("s_heldClientHits",Any)!.GetValue(null)!;
            var expired=Activator.CreateInstance(held.GetType().GetElementType()!,net,actor,-1,new StrikeTerms(28,0,0,0,0),12d,24d,Environment.TickCount64-1);
            held.SetValue(expired,0); Set(Sync,null,"s_nextBindDiagnostic",0L); Flush(net); Flush(net);
            Register(); Manifest(136); Flush(net);
            Check(Sent.Count==0 && Diagnostic.Lines[^1].Contains("hit-expired"),"expired input is diagnosed and cannot replay");
        }
        Costs();
        Console.WriteLine($"GUARDIAN checks={passed+failed} pass={passed} fail={failed}");
        if(failed!=0)throw new InvalidOperationException("Guardian replay failed");
    }
}
