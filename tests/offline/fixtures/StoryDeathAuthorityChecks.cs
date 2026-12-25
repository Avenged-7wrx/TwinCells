using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.tool.atk;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using HarmonyLib;
using HaxeProxy.Runtime;
using Sync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public static class StoryDeathAuthorityChecks
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly Harmony Hooks = new("TwinCells.Offline.ReviewStoryDeaths");
    static readonly Dictionary<dc.Entity, int> Hp = new(ReferenceEqualityComparer.Instance);
    static readonly dc.pr.Level Level = Blank<dc.pr.Level>();
    static readonly dc.String TypeString = Blank<dc.String>();
    static readonly _AttackUtils NativeApi = Blank<_AttackUtils>();
    static string actorType = "";
    static bool localAttack = true, arena = true, buff, turretsPresent;
    static int lastHits, rewards, checks;
    static readonly List<char> granted = new();
    static string itemKind = "";
    static dc.tool.Weapon? weapon;
    static readonly dc.pr.Game game = Blank<dc.pr.Game>();
    static bool training, rush, accepted = true;
    static dc.Entity? hitSource;
    static readonly Hero clientHero = Blank<Hero>();
    static readonly dc.en.active.Turret turret = Blank<dc.en.active.Turret>();
    static readonly DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing peer = Blank<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>();
    static readonly dc.tool.InventItem item = Blank<dc.tool.InventItem>();
    static readonly dc.hl.types.ArrayObj entities = Blank<dc.hl.types.ArrayObj>();
    static Mob? incomingTarget;
    static Hero? hostHero;
    static dc.Entity? observedSource;
    static dc.Entity? observedTarget;
    static double observedDamage;
    static int calls;
    static string hostEvent = "", wireEvent = "";
    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static MethodInfo M(Type type, string name) => type.GetMethod(name, Any) ?? throw new Exception(name);
    static void Patch(Type type, string name, string replacement) =>
        Hooks.Patch(M(type, name), prefix: new HarmonyMethod(typeof(StoryDeathAuthorityChecks), replacement));
    static void Field(Type type, string member, string endpoint, params OpCode[] loads)
    {
        fieldMethods[M(type,member)] = (M(typeof(StoryDeathAuthorityChecks),endpoint), loads);
        Hooks.Patch(M(type,member), transpiler: new HarmonyMethod(typeof(StoryDeathAuthorityChecks), nameof(ReplaceNativeField)));
    }
    static readonly Dictionary<MethodBase,(MethodInfo endpoint,OpCode[] loads)> fieldMethods = new();
    public static IEnumerable<CodeInstruction> ReplaceNativeField(MethodBase __originalMethod)
    {
        var spec = fieldMethods[__originalMethod];
        foreach(var op in spec.loads) yield return new CodeInstruction(op);
        yield return new CodeInstruction(OpCodes.Call, spec.endpoint);
        yield return new CodeInstruction(OpCodes.Ret);
    }
    static readonly Dictionary<ShootGridPattern,(int W,int H,int[] Bits)> patterns=new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<dc.hl.types.ArrayBytes_Int,List<int>> gridCells=new(ReferenceEqualityComparer.Instance);
    static ShootGridPattern? selectedGrid;
    static readonly List<int> volley=new();
    public static bool IntArray(dc.hl.types.ArrayBytes_Int __instance){gridCells[__instance]=new();return false;}
    public static bool Push(dc.hl.types.ArrayBytes_Int __instance,int __0){gridCells[__instance].Add(__0);return false;}
    public static bool MakeGrid(ShootGridPattern __instance,dc.hl.types.ArrayBytes_Int __0,int __1,int __2)
    {patterns[__instance]=(__1,__2,gridCells[__0].ToArray());return false;}
    public static int Width(ShootGridPattern p)=>patterns[p].W;
    public static int Height(ShootGridPattern p)=>patterns[p].H;
    public static bool GetCell(ShootGridPattern __instance,int __0,int __1,ref bool __result)
    {var g=patterns[__instance];__result=g.Bits[__1*g.W+__0]!=0;return false;}
    public static void SetGrid(ShootGridPattern p)=>selectedGrid=p;
    public static bool Shoot()
    {
        if(selectedGrid==null)throw new Exception("null delayed volley");
        var p=patterns[selectedGrid];volley.Clear();
        for(int x=0;x<p.W;x++)for(int y=0;y<p.H;y++)if(selectedGrid.get(x,y))volley.Add(x+100*y);
        return false;
    }
    static void CheckGrid()
    {
        var sync=typeof(Sync);
        Hooks.Patch(typeof(dc.hl.types.ArrayBytes_Int).GetConstructor(Type.EmptyTypes)!,prefix:new HarmonyMethod(typeof(StoryDeathAuthorityChecks),nameof(IntArray)));
        Hooks.Patch(typeof(ShootGridPattern).GetConstructors().Single(c=>c.GetParameters().Length==3),prefix:new HarmonyMethod(typeof(StoryDeathAuthorityChecks),nameof(MakeGrid)));
        Patch(typeof(dc.hl.types.ArrayBytes_Int),"push",nameof(Push));
        Patch(typeof(ShootGridPattern),"get",nameof(GetCell));
        Field(typeof(ShootGridPattern),"get_wid",nameof(Width),OpCodes.Ldarg_0);
        Field(typeof(ShootGridPattern),"get_hei",nameof(Height),OpCodes.Ldarg_0);
        Field(typeof(HandBase),"set_shootGrid",nameof(SetGrid),OpCodes.Ldarg_1);
        Patch(sync,"TryQueueClientMobAttack",nameof(Shoot));
        var host=Blank<ShootGridPattern>();patterns[host]=(3,2,new[]{1,0,1,0,1,1});
        var encode=M(sync,"EncodeGiantGrid").CreateDelegate<Func<ShootGridPattern,string>>();
        var replay=M(sync,"ReplayReceivedAttack").CreateDelegate<Action<Mob,NetNode.MobAttack>>();
        foreach(var skill in new[]{"shootGrid","@oldprep:shootGrid","@oldcc:shootGrid","@oldexec:shootGrid"})
        {
            selectedGrid=null;string wire="attack|"+Uri.EscapeDataString(skill)+"|0|0|0|0|2|1|16|"+encode(host);
            object?[] fields={wire,51,0d,0d,1,"Hand",1234,null};
            if(!(bool)M(typeof(NetNode),"TryParseMobAttackEvent").Invoke(null,fields)!)throw new Exception(wire);
            replay(Blank<Hand>(),(NetNode.MobAttack)fields[7]!);
            Check(volley.SequenceEqual(new[]{0,101,2,102}),skill+" null client grid replays all four occupied native projectile positions");
        }
        var sparse=(ShootGridPattern)M(sync,"DecodeGiantGrid").Invoke(null,new object[]{"3:1?1011"})!;
        Check(patterns[sparse].Bits.SequenceEqual(new[]{1,0,1,0,1,1}),"one missing cell skips only its projectile");
    }
    static readonly List<int> vanished=new();
    public static bool Died(int __0){vanished.Add(__0);return false;}
    public static void Watch(bool measure)
    {
        var sync=typeof(Sync);
        if(measure)
        {
            Field(typeof(dc.Entity),"get_life",nameof(GetHealth),OpCodes.Ldarg_0);
            Field(typeof(dc.Entity),"get_destroyed",nameof(NoFlag));
            Field(typeof(dc.Entity),"get__level",nameof(ReadLevel));
            Field(typeof(dc.pr.Level),"get_boss",nameof(NoPrimary));
            Patch(sync,"TryGetCurrentLevelIdentityToken",nameof(CurrentGen));
            Patch(sync,"BuildMobStateTypeSignature",nameof(Signature));
            foreach(var m in sync.GetMethods(Any).Where(m=>m.Name is "GetWorldX" or "GetWorldY"))
                Hooks.Patch(m,prefix:new HarmonyMethod(typeof(StoryDeathAuthorityChecks),nameof(Ignore)));
        }
        Patch(sync,"IsSyncQuiescedForTransition",nameof(Ignore));
        Patch(sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers",true)!,"IsBossEncounterCombatant",nameof(Ignore));
        Patch(typeof(NetNode),"SendMobDie",nameof(Died));
        var node=Blank<NetNode>();
        using var alive=new CancellationTokenSource();
        typeof(NetNode).GetField("_useSteamTransport",Any)!.SetValue(node,true);
        typeof(NetNode).GetField("_cts",Any)!.SetValue(node,alive);
        var role=typeof(NetNode).GetField("_role",Any)!;role.SetValue(node,Enum.Parse(role.FieldType,"Host"));
        var tracked=(List<Mob>)sync.GetField("trackedMobs",Any)!.GetValue(null)!;
        var ids=(Dictionary<int,Mob>)sync.GetField("IdToMob",Any)!.GetValue(null)!;
        var reverse=(Dictionary<Mob,int>)sync.GetField("MobToId",Any)!.GetValue(null)!;
        var frame=M(sync,"ScanHostBossPartDespawns").CreateDelegate<Action<NetNode>>();
        var subscribe=sync.GetMethod("WatchHostPartLocked",Any)?.CreateDelegate<Action<Mob,int>>();
        var reset=M(sync,"ResetHostBossPartWatchLocked").CreateDelegate<Action>();
        void Add(Mob m,int id){tracked.Add(m);ids[id]=m;reverse[m]=id;Hp[m]=100;subscribe?.Invoke(m,id);}
        void Time(string name,int frames)
        {
            var ns=new double[15];var bytes=new double[15];
            for(int sample=-4;sample<ns.Length;sample++)
            {
                long alloc=GC.GetAllocatedBytesForCurrentThread(),start=System.Diagnostics.Stopwatch.GetTimestamp();
                for(int i=0;i<frames;i++)frame(node);
                long elapsed=System.Diagnostics.Stopwatch.GetTimestamp()-start,delta=GC.GetAllocatedBytesForCurrentThread()-alloc;
                if(sample<0)continue;
                ns[sample]=elapsed*(1e9/System.Diagnostics.Stopwatch.Frequency)/frames; bytes[sample]=(double)delta/frames;
            }
            Array.Sort(ns);Array.Sort(bytes);
            Console.WriteLine(FormattableString.Invariant($"MEASURE {name} median_ns={ns[7]:F2} bytes={bytes[7]:F2} samples=15 frames={frames}"));
        }
        reset();tracked.Clear();ids.Clear();reverse.Clear();
        for(int i=1;i<=128;i++)Add(Blank<Archer>(),i);
        if(measure)Time("ordinary128",1024);
        var parts=new Mob[]{Blank<Hand>(),Blank<SecondaryHand>(),Blank<Eye>()};
        int partId=200;
        foreach(var part in parts)Add(part,++partId);
        if(measure){Time("ordinary128_parts3",1024);return;}
        frame(node);
        var missing=parts[0];ids.Remove(201);reverse.Remove(missing);tracked.Remove(missing);frame(node);
        Check(vanished.Count==0,"one missing part frame is tolerated");
        ids[201]=missing;reverse[missing]=201;tracked.Add(missing);frame(node);
        Check(vanished.Count==0,"same part reappears without a false despawn");
        ids.Remove(201);reverse.Remove(missing);tracked.Remove(missing);frame(node);frame(node);frame(node);
        Check(vanished.SequenceEqual(new[]{201}),"two missing frames send only the missing part once");
        reset();frame(node);
        Check(vanished.Count==1,"level reset cancels remaining watches");
    }
    public static bool Pointer(object __instance,ref nint __result){__result=RuntimeHelpers.GetHashCode(__instance);return false;}
    public static bool InRoom(ref bool __result){__result=arena;return false;}
    public static bool ActiveBuff(int __0, ref bool __result){__result=__0==44 && buff;return false;}
    public static int Phase() => 4;
    public static bool EndCollector(){lastHits++;return false;}
    public static dc.Entity? Source() => hitSource;
    public static dc.tool.InventItem Item() => item;
    public static int ItemId() => 731;
    public static dc.Entity Parent() => peer;
    public static dc.hl.types.ArrayObj Entities() => entities;
    public static int ArrayLength() => turretsPresent ? 1 : 0;
    public static bool ArrayEntry(ref object __result){__result=turret;return false;}
    public static bool Grant(dc.pr.Level? __0, char __1)
    {
        granted.Add(__1);
        if (__1 == 'T') rewards++;
        return false;
    }
    public static dc.tool.Weapon? Weapon() => weapon;
    public static Hero? NoOwner() => null;
    public static dc.pr.Game GetGame() => game;
    public static dc.tool.GameData? NoStoryGameData() => null;
    public static dc.hl.types.ArrayObj? NoStoryAwardList() => null;
    public static bool IsTraining(ref bool __result) { __result = training; return false; }
    public static bool IsBossRush(ref bool __result) { __result = rush; return false; }
    public static bool ItemKind(ref dc.String __result) { actorType = itemKind; __result = TypeString; return false; }
    public static dc.pr.Level ReadLevel() => Level;
    public static Boss? NoPrimary() => null;
    public static bool NoFlag() => false;
    public static int GetHealth(dc.Entity actor) => Hp.GetValueOrDefault(actor,100);
    public static int GetMax() => 1000;
    public static int GetDir() => 1;
    public static int DamageInput() => 40;
    public static void SetHealth(dc.Entity actor,int value) => Hp[actor]=value;
    public static dc.String GetTypeText(Mob self) { actorType=self.GetType().Name; return TypeString; }
    public static bool StringValue(ref string __result) { __result=actorType; return false; }
    public static bool Yes(ref bool __result){__result=true; return false;}
    public static bool Local(ref bool __result){__result=localAttack; return false;}
    public static bool Ignore() => false;
    public static bool Resolve(ref Mob __result){__result=incomingTarget!; return false;}
    public static bool Identity(ref int __1, ref bool __result){__1=51; __result=true; return false;}
    public static bool CurrentGen(ref int __0, ref bool __result){__0=1234; __result=true; return false;}
    public static bool Signature(Mob __0,ref string __result){__result=__0.GetType().Name; return false;}
    public static bool Capture(ref NetNode.MobEventUpdate __0, ref bool __result)
    {
        // The strike number runs on over all cases.
        static string Plain(string row) => System.Text.RegularExpressions.Regex.Replace(row, @"^hit2\|\d+\|", "hit2|");
        hostEvent = Plain(rawEvent = __0.Events.Single());
        var line = MobWireCodec.BuildMobEventsLine([__0]).TrimEnd();
        wireEvent = Plain(line.Substring(line.IndexOf('\u00a7') + 1));
        return !(__result = true);
    }
    static string rawEvent = "";
    static string Strike(string source = "-") => "hit2|40|0|0|0|" + source + "|0|0|0|0|0|0";
    // The terms of a strike have their own rows in Test-HitVerdict. Only the story source matters here.
    static bool Terms(string? __2, ref StrikeTerms __result) { __result = new(40, 0, 0, 0, 0, __2); return false; }
    public static _AttackUtils GetAttackApi() => NativeApi;
    public static bool Prepare(dc.Entity __0, double __1, ref AttackData __result)
    {
        observedSource=hitSource=__0; observedDamage=__1; calls++;
        __result=Blank<AttackData>();
        return false;
    }
    public static HlAction<AttackData,dc.Entity> GetHit() => Record;
    static void Record(AttackData nativeAttack,dc.Entity defender)
    {
        observedTarget=defender;
        if(defender is Collector col)
        {
            Hook_Collector.orig_tryToPreventDeath gate=(b,a,previous)=>{Hp[b]=(int)previous;return true;};
            M(typeof(Sync),"CollectorPreventDeath").Invoke(null,new object[]{gate,col,nativeAttack,50d});
        }
        if(defender is KingsHand king)
        {
            Hook_KingsHand.orig_tryToPreventDeath gate=(b,a,previous)=>{if(a.source is dc.en.active.Turret) rewards++;return true;};
            M(typeof(Sync),"ThronePreventDeath").Invoke(null,new object[]{gate,king,nativeAttack,50d});
        }
        if (defender is dc.en.mob.boss.death.Death or DookuBeast)
            M(typeof(Sync), "RecordWeaponFinish").Invoke(null, new object[] {defender, nativeAttack, (Func<bool>)(() => accepted)});
    }
    static void Check(bool expect,string label)
    {
        if(!expect) throw new Exception(label);
        Console.WriteLine("VERIFIED "+label); checks++;
    }
    public static void Run()
    {
        var sync=typeof(Sync);
        Patch(typeof(HaxeProxyBase),"get_HashlinkPointer",nameof(Pointer));
        Patch(typeof(dc.en.mob.AmazonBase),"inBossRoom",nameof(InRoom));
        Patch(typeof(dc.Entity),"hasAffect",nameof(ActiveBuff));
        Patch(typeof(Collector),"onLastHit",nameof(EndCollector));
        Field(typeof(Collector),"get_phase",nameof(Phase));
        Field(typeof(AttackData),"get_source",nameof(Source));
        Field(typeof(AttackData),"get_sourceItem",nameof(Item));
        Field(typeof(AttackData),"get_sourceWeapon",nameof(Weapon));
        Field(typeof(dc.tool.Weapon),"get_owner",nameof(NoOwner));
        Field(typeof(dc.pr.Level),"get_game",nameof(GetGame));
        // This replay observes the grant boundary and has no native save or credits array.
        Field(typeof(dc.pr.Game),"get_data",nameof(NoStoryGameData));
        Field(typeof(dc.pr.Game),"get_endGameAchievements",nameof(NoStoryAwardList));
        Patch(typeof(dc.pr.Game),"isTraining",nameof(IsTraining));
        Patch(typeof(dc.pr.Game),"isBossRush",nameof(IsBossRush));
        Patch(typeof(dc.tool.InventItem),"getItemKind",nameof(ItemKind));
        Field(typeof(dc.en.Active),"get_item",nameof(Item));
        Field(typeof(dc.tool.InventItem),"get_permanentId",nameof(ItemId));
        Field(typeof(dc.Entity),"get_parent",nameof(Parent));
        Field(typeof(dc.pr.Level),"get_entities",nameof(Entities));
        Field(typeof(dc.hl.types.ArrayBase),"get_length",nameof(ArrayLength));
        Patch(typeof(dc.hl.types.ArrayObj),"getDyn",nameof(ArrayEntry));
        Patch(sync,"IsPreservablePlayerCombatTargetEntity",nameof(Yes));
        Patch(sync,"GrantStoryReward",nameof(Grant));
        Field(typeof(dc.Entity),"get__level",nameof(ReadLevel));
        Field(typeof(dc.pr.Level),"get_boss",nameof(NoPrimary));
        Field(typeof(dc.Entity),"get_life",nameof(GetHealth),OpCodes.Ldarg_0);
        Field(typeof(dc.Entity),"set_life",nameof(SetHealth),OpCodes.Ldarg_0,OpCodes.Ldarg_1);
        Field(typeof(dc.Entity),"get_maxLife",nameof(GetMax));
        Field(typeof(dc.Entity),"get_destroyed",nameof(NoFlag));
        Field(typeof(dc.Entity),"get_onDieDone",nameof(NoFlag));
        Field(typeof(dc.Entity),"get_dir",nameof(GetDir));
        Field(typeof(AttackData),"get_finalDmg",nameof(DamageInput));
        Field(typeof(Mob),"get_elite",nameof(NoFlag));
        Field(typeof(Mob),"get_type",nameof(GetTypeText),OpCodes.Ldarg_0);
        Patch(typeof(HaxeProxyBase),"ToString",nameof(StringValue));
        Field(typeof(AttackUtils),"get_Class",nameof(GetAttackApi));
        Field(typeof(_AttackUtils),"get_hit",nameof(GetHit));
        Patch(sync,"IsSyncMob",nameof(Yes));
        Patch(sync,"IsDamageFromLocalPlayer",nameof(Local));
        Patch(sync,"TryGetMobSyncId",nameof(Identity));
        Patch(sync,"TryGetCurrentLevelIdentityToken",nameof(CurrentGen));
        Patch(sync,"ResolveMobFromHitLocked",nameof(Resolve));
        Patch(sync,"BuildMobStateTypeSignature",nameof(Signature));
        Patch(sync,"IsKnownRemoteHitSenderOnHost",nameof(Yes));
        Patch(sync,"ShouldAcceptPacketGenerationLocked",nameof(Yes));
        foreach(var name in new[]{"PruneInvalidTrackedMobsLocked","TryWakeMobForForcedSimulation","TryApplyHostMobHitCombatRefresh","QueueHostMobDirty"})
            Patch(sync,name,nameof(Ignore));
        foreach(var method in sync.GetMethods(Any).Where(m=>m.Name is "GetWorldX" or "GetWorldY"))
            Hooks.Patch(method,prefix:new HarmonyMethod(typeof(StoryDeathAuthorityChecks),nameof(Ignore)));
        foreach (var name in new[]{"GetSyncX","GetSyncY","MarkClientBossPresentationLease"})
            Patch(sync,name,nameof(Ignore));
        Patch(sync.Assembly.GetType(sync.Namespace+".MobSyncTrace",true)!,"get_Enabled",nameof(Ignore));
        Patch(typeof(NetNode),"SendCombatRow",nameof(Capture));
        Patch(typeof(GuestStrikes),"Terms",nameof(Terms));
        Patch(typeof(HostStrikes),"Prepare",nameof(Prepare));
        var session=sync.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession",true)!.GetProperty("NetRef",Any)!;
        var node=Blank<NetNode>();
        using var alive=new CancellationTokenSource();
        typeof(NetNode).GetField("_useSteamTransport",Any)!.SetValue(node,true);
        typeof(NetNode).GetField("_cts",Any)!.SetValue(node,alive);
        var role=typeof(NetNode).GetField("_role",Any)!;
        void SetRole(string name){role.SetValue(node,Enum.Parse(role.FieldType,name));session.SetValue(null,node);}
        var before=M(sync,"Hook_Mob_beforeTryToPreventDeath").CreateDelegate<Action<Hook_Mob.orig_beforeTryToPreventDeath,Mob,AttackData,double>>(Blank<Sync>());
        var scope=M(sync,"RunWithAuthoritativeClientMobDie").CreateDelegate<Action<Mob,Action>>();
        var isBoss=M(sync,"OwnsStoryDeath").CreateDelegate<Func<Mob,bool>>();
        var attack=Blank<AttackData>();
        var body=Blank<Beholder>();
        var tentacle=Blank<BeholderTtcl>();
        var guardian=Blank<Archer>();
        int original=0;
        Hook_Mob.orig_beforeTryToPreventDeath native=(actor,hit,previous)=>{original++;};
        void Lethal(Mob target){Hp[target]=-5; before(native,target,attack,30);}
        session.SetValue(null,null);
        Lethal(body);
        Check(Hp[body]==-5 && original==1,"solo Beholder passed native lethal HP through");
        SetRole("Host"); Lethal(body);
        Check(Hp[body]==-5 && original==2,"host without a remote passed native lethal HP through");
        SetRole("Client"); localAttack=false; Lethal(body);
        Check(Hp[body]==30,"unconfirmed Beholder hit outside a death scope restored 30 HP");
        scope(tentacle,()=>Lethal(body));
        Check(Hp[body]==30,"confirmed tentacle callback defers its lethal -5 body hit to 30 HP");
        scope(guardian,()=>Lethal(body));
        Check(Hp[body]==30,"unrelated guardian confirmation cannot authorize the Beholder");
        Lethal(body);
        Check(Hp[body]==30,"scope closed and ordinary deferral resumed");
        foreach(var target in new Mob[]{Blank<TimeKeeper>(),Blank<MamaTick>(),Blank<KingsHand>(),Blank<Eye>(),Blank<GardenerBoss>()})
        {
            Lethal(target);
            Check(isBoss(target) && Hp[target]==30,"deferred "+target.GetType().Name+" to host");
        }
        foreach(var target in new Mob[]{Blank<AmazonSurvival>(),Blank<AmazonTactic>(),Blank<AmazonBrutal>()})
        {
            Lethal(target);
            Check(isBoss(target) && Hp[target]==30,"non-elite arena "+target.GetType().Name+" defers at 30 HP");
            arena=false; Lethal(target);
            Check(!isBoss(target) && Hp[target]==-5,target.GetType().Name+" chase reaches native retreat"); arena=true;
        }
        var dynamicRoom = M(sync.Assembly.GetType("PerfPatches",true)!, "BeforeIsBoss");
        var perfType = dynamicRoom.DeclaringType!;
        (perfType.GetField("Published",Any) ?? throw new Exception("PerfPatches.Published")).SetValue(null,true);
        var servant = Blank<AmazonBrutal>();
        foreach(bool inArena in new[]{true,false,true})
        {
            arena = inArena;
            object?[] arguments = dynamicRoom.GetParameters().Length == 3 ? new object?[]{servant,false,0} : new object?[]{servant,false};
            Check((bool)dynamicRoom.Invoke(null,arguments)! && isBoss(servant)==inArena,
                "same Kleio follows her current room through the installed memo prefix, arena="+inArena);
        }
        var receive=sync.GetMethod("ApplyIncomingMobHits",Any,null,new[]{typeof(IReadOnlyList<NetNode.MobHit>),typeof(int),typeof(int),typeof(bool)},null)!
            .CreateDelegate<Action<IReadOnlyList<NetNode.MobHit>,int,int,bool>>();
        var targetTable=(System.Collections.IDictionary)sync.GetField("clientMobTargets",Any)!.GetValue(null)!;
        var targetType=sync.GetNestedType("ClientMobState",Any)!;
        var bridgeBoss=Blank<Behemoth>();
        targetTable[bridgeBoss]=Activator.CreateInstance(targetType,0d,0d,1,100,1000,"","",0d,0d,0d,0d,false,false)!;
        Hp[bridgeBoss]=100; incomingTarget=bridgeBoss;
        object?[] recent={"hit|30",51,0.0,0.0,1,"Behemoth",1234,null};
        if(!(bool)M(typeof(NetNode),"TryParseMobHitEvent").Invoke(null,recent)!)throw new Exception("parse failed");
        receive(new[]{(NetNode.MobHit)recent[7]!},0,1,false);
        Check(Hp[bridgeBoss]==30 && (int)targetType.GetField("Life")!.GetValue(targetTable[bridgeBoss])! == 30,
            "Concierge snapshot 100 then reliable host hit 30 updates the actor and interpolation HP to 30");
        localAttack=true;
        Lethal(bridgeBoss);
        Check(Hp[bridgeBoss]==30,"Concierge pre-death deferral returned the pre-hit 30 HP");
        int feedbackHP=0;
        Hook_Mob.orig_onDamage feedback=(actor,data)=>feedbackHP=actor.life;
        M(sync,"Hook_Mob_onDamage").Invoke(Blank<Sync>(),new object[]{feedback,bridgeBoss,attack});
        node.FlushMobHits();
        Check(feedbackHP==30 && Hp[bridgeBoss]==30 && hostEvent==Strike(),
            "Concierge feedback read 30 HP, sent the 40 HP strike, and retained HUD-facing 30 HP before any new host message");
        var earlyBoss = Blank<Behemoth>();
        incomingTarget=earlyBoss;
        receive(new[]{(NetNode.MobHit)recent[7]!},0,1,false);
        Lethal(earlyBoss);
        Check(Hp[earlyBoss]==30, "Concierge keeps the reliable 30 HP before its first full snapshot");
        incomingTarget=bridgeBoss;
        var heal=new NetNode.MobHit(1,51,60,0,0,"Behemoth",1234);
        receive(new[]{heal},0,1,false);
        Lethal(bridgeBoss);
        Check(Hp[bridgeBoss]==60, "a later authoritative heal replaces 30 with 60 HP");
        typeof(NetNode).GetField("ID",Any)!.SetValue(node,1);
        ModEntry.clients[0]=peer; ModEntry.clientIds[0]=2;
        hostHero=Blank<Hero>(); typeof(ModEntry).GetField("me",Any)!.SetValue(null,hostHero);
        sync.GetField("s_levelIdentityToken", Any)!.SetValue(null, 1234);
        var collector=Blank<Collector>();
        var king=Blank<KingsHand>();
        void Attack(Mob target,dc.Entity attacker,bool flask,dc.Entity expected,string expectedEvent)
        {
            SetRole("Client"); localAttack=true; buff=flask; hitSource=attacker; Hp[target]=50;
            Lethal(target); M(sync,"Hook_Mob_onDamage").Invoke(Blank<Sync>(),new object[]{feedback,target,attack});
            node.FlushMobHits();
            Check(hostEvent==expectedEvent && wireEvent==expectedEvent,target.GetType().Name+" encodes actual source "+wireEvent);
            if(!NetNode.TryParseCombatEvents($"51,0,0,0,1234,{target.GetType().Name}\u00A7{rawEvent}",true,2,out var strikes,out _))throw new Exception("parse failed");
            incomingTarget=target; Hp[target]=50; calls=0; observedSource=observedTarget=null;
            SetRole("Host"); receive(strikes!,0,1,false);
            Check(calls==1 && ReferenceEquals(observedSource,expected) && ReferenceEquals(observedTarget,target) && observedDamage==40,
                target.GetType().Name+" client 2 reaches its native hit once with "+expected.GetType().Name);
        }
        Attack(collector, clientHero,false,peer,Strike());
        Check(lastHits==0,"Collector rejects a remote Hero without flask");
        Attack(collector, clientHero,true,peer,Strike("F"));
        Check(lastHits==1,"client-only flask invokes native onLastHit exactly once");
        turretsPresent=true;
        Attack(king,turret,false,turret,Strike("T731"));
        Check(rewards==1,"Throne native closure receives the matching peer turret");
        turretsPresent=false;
        Attack(king,turret,false,peer,Strike("T731"));
        Check(rewards==1,"missing presentation turret waits for host native completion");
        M(sync,"CompleteHostStoryReward").Invoke(null,new object?[]{51,Level});
        M(sync,"CompleteHostStoryReward").Invoke(null,new object?[]{51,Level});
        Check(rewards==2,"absent presentation turret retains the accepted native reward once");
        Attack(king,clientHero,false,peer,Strike());
        Check(rewards==2,"ordinary Hero finish grants no turret reward");
        var finish = M(sync, "StoryFinisher").CreateDelegate<Func<int,int,char>>();
        var complete = M(sync, "CompleteHostStoryReward").CreateDelegate<Action<int,dc.pr.Level>>();
        var die = M(sync, "ApplyIncomingMobDies").CreateDelegate<Action<IReadOnlyList<NetNode.MobDie>>>();
        var encode = M(sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec", true)!, "BuildMobDieLine");
        var done = (HashSet<Mob>)sync.GetField("clientCompletedAuthoritativeBossDeaths", Any)!.GetValue(null)!;
        Patch(sync,"ResolveMobFromDieLocked",nameof(Resolve));
        void Receipt(Mob boss, int id, char kind)
        {
            SetRole("Client"); incomingTarget = boss; done.Add(boss);
            var ctor = typeof(NetNode.MobDie).GetConstructors().Single(c => c.GetParameters().Length == 7);
            var message = ctor.Invoke(new object[]{1,id,0d,0d,1234,boss.GetType().Name,kind});
            var wire = ((string)encode.Invoke(null,new[]{message})!).TrimEnd();
            object?[] fields = {wire.Substring("MOBDIE|".Length),1,false,null};
            Check(wire.EndsWith("|"+kind) && (bool)M(typeof(NetNode),"TryParseMobDiePayload").Invoke(null,fields)!,
                boss.GetType().Name+" terminal wire carries "+kind);
            var packet=(NetNode.MobDie)fields[3]!;
            int count=granted.Count;
            die(new[]{packet,packet}); die(new[]{packet});
            Check(granted.Skip(count).SequenceEqual(new[]{kind}),
                boss.GetType().Name+" replica receives "+kind+" once across duplicated and resent terminal notices");
        }
        Attack(king,turret,false,peer,Strike("T731"));
        Check(finish(51,1234)=='T' && finish(51,1235)=='\0',"Throne reward bound to its generation");
        complete(51,Level);
        Receipt(king,71,'T');
        var death=Blank<dc.en.mob.boss.death.Death>();
        foreach(var cat in new[]{"CatAttack","SpawnCat"})
        {
            itemKind=cat;
            Attack(death,clientHero,false,peer,Strike("C"));
            int count=granted.Count;
            complete(51,Level); complete(51,Level);
            Check(finish(51,1234)=='C' && granted.Skip(count).SequenceEqual(new[]{'C'}),
                "accepted client "+cat+" triggers the host Death feat once");
        }
        Receipt(death,72,'C');
        foreach (var mode in new[]{"training","rush"})
        {
            training=mode=="training"; rush=mode=="rush";
            Attack(death,clientHero,false,peer,Strike("C"));
            Check(finish(51,1234)=='\0',"Death excludes "+mode+" from the cat feat");
        }
        training=rush=false; itemKind="Other";
        Attack(death,clientHero,false,peer,Strike());
        Check(finish(51,1234)=='\0',"unrelated weapon earns no cat feat");
        var beast=Blank<DookuBeast>(); weapon=Blank<dc.tool.weap.VampireKiller>(); accepted=false;
        Attack(beast,clientHero,false,peer,Strike("V"));
        Check(finish(51,1234)=='\0',"rejected Vampire Killer hit records no reward");
        accepted=true;
        Attack(beast,clientHero,false,peer,Strike("V"));
        int old=granted.Count; complete(51,Level); complete(51,Level);
        Check(finish(51,1234)=='V' && granted.Skip(old).SequenceEqual(new[]{'V'}),"accepted Vampire Killer earns one host feat");
        Receipt(beast,73,'V');
        Receipt(king,74,'W');
        SetRole("Client");
        localAttack=false;
        foreach (var target in new Mob[]{Blank<Queen>(),Blank<Dooku>(),Blank<DookuBeast>(),Blank<dc.en.mob.boss.death.Death>(),Blank<Medusa>(),Blank<Collector>()})
        {
            Lethal(target);
            Check(isBoss(target) && Hp[target]==30,"deferred "+target.GetType().Name+" to host");
        }
        Watch(false);
        CheckGrid();
        Console.WriteLine($"STORY DEATH AUTHORITY PASS {checks}/{checks}");
    }
}
