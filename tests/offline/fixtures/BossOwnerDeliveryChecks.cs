using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc.en;
using dc.en.active;
using dc.en.mob;
using dc.en.mob.boss;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Entity = dc.Entity;

public static partial class BossReplicaOwnerChecks
{
    private const string Tentacle = "BeholderTtcl|BeholderTtcl";
    private static readonly List<string> Strokes = new();
    private static readonly Type Mod = Sync.Assembly.GetType("DeadCellsMultiplayerMod.ModEntry", true)!;
    private static readonly Type Fixes = Sync.Assembly.GetType("CoopSyncFixes", true)!;
    private static string itemKind = "", sentHit = "";
    private static int sentHits, acceptedHits;
    private static Entity? replaySource;
    private static readonly dc.String ItemName = Blank<dc.String>();
    private static readonly _AttackUtils AttackApi = Blank<_AttackUtils>();

    public static bool RecordStroke(Mob __0, string __1)
    {
        if (__0 is not BeholderTtcl { bldr: not null }) throw new Exception("stroke dispatched without its tentacle owner");
        Strokes.Add(__1);
        return false;
    }

    public static bool TypeId(Mob __0, ref string __result) { __result = __0.GetType().Name; return false; }
    public static bool ItemKind(ref dc.String __result) { __result = ItemName; return false; }
    public static bool StringValue(object __instance, ref string __result)
    {
        if (!ReferenceEquals(__instance, ItemName)) return true;
        __result = itemKind; return false;
    }
    public static bool Coordinate(ref double __result) { __result = 96; return false; }
    static bool Sent(ref NetNode.MobEventUpdate __0, ref bool __result)
    { sentHits++; sentHit = System.Text.RegularExpressions.Regex.Replace(__0.Events[0], @"^hit2\|\d+\|", "hit2|"); return !(__result = true); }
    // The terms of a strike have their own rows in Test-HitVerdict. Only the story source matters here. The giant suites
    // compile this file without access to internals.
    static Type Combat(string name) => Sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization." + name, true)!;
    static bool Terms<T>(string? __2, ref T __result)
    { __result = (T)Activator.CreateInstance(typeof(T), 40, 0u, (byte)0, (short)0, (sbyte)0, __2)!; return false; }
    static bool Prepare(Entity __0, ref AttackData __result)
    { __result = Blank<AttackData>(); __result.source = __0; return false; }
    public static bool Api(ref _AttackUtils __result) { __result = AttackApi; return false; }
    public static bool HitApi(ref HaxeProxy.Runtime.HlAction<AttackData,Entity> __result)
    { __result = NativeFinishingHit; return false; }
    private static void NativeFinishingHit(AttackData attack, Entity target)
    {
        replaySource = attack.source;
        Hook_KingsHand.orig_tryToPreventDeath throne = (_,_,_) => { acceptedHits++; return true; };
        if (target is KingsHand king) Call("ThronePreventDeath", throne, king, attack, 30d);
        else Call("RecordWeaponFinish", target, attack, (Func<bool>)(() => { acceptedHits++; return true; }));
    }

    private static void State(int id, string type = Tentacle, int hp = 739) =>
        Call("ApplyIncomingHostMobStates", (object)new[] {
            new NetNode.MobStateSnapshot(id, 144, 168, 1, hp, 1450, "", type, generation: Generation) });
    private static void Stroke(int id, params string[] skills) =>
        Call("ApplyIncomingHostMobAttacks", (object)skills.Select(skill =>
            new NetNode.MobAttack(id, skill, false, null, 96, 144, 2, type: Tentacle, generation: Generation)).ToArray());
    private static int QueuedStrokes => ((ICollection)Field(Sync, "clientPendingBossAttacks").GetValue(null)!).Count;
    private static void Due()
    {
        Set("s_nextOwnedReplicaRetry", 0L);
        Call("RetryDeferredOwnedReplicas", net);
    }

    private static void StrokeChecks()
    {
        Reset(); Strokes.Clear();
        Publish(54, typeof(BeholderTtcl));
        string[] stroke = { "stroke", "@oldprep:stroke", "@oldcc:stroke" };
        Stroke(54, stroke);
        Check(QueuedStrokes == 3 && Strokes.Count == 0, "ID 54 holds all three host stroke cues before binding");
        Bucket(BeholderClass, Actor<Beholder>());
        Due();
        Call("RetryPendingClientBossAttacks");
        Call("RetryPendingClientBossAttacks");
        Check(Strokes.SequenceEqual(stroke) && QueuedStrokes == 0, "ID 54 dispatches queue, prepare, charge-complete once in host order");
        Stroke(54, stroke);
        Check(Strokes.SequenceEqual(stroke.Concat(stroke)), "the same three cues after binding dispatch immediately");

        Reset(); Strokes.Clear(); Publish(54, typeof(BeholderTtcl));
        for (int i = 0; i < 70; i++) Stroke(54, "stroke");
        Check(QueuedStrokes == 64, "deferred strokes share the 64-message bound");
        frame = 46; Stroke(54, "@oldcc:stroke");
        Bucket(BeholderClass, Actor<Beholder>()); Due(); Call("RetryPendingClientBossAttacks");
        Check(Strokes.Count == 64 && Strokes.Take(63).All(skill => skill == "stroke") &&
            Strokes[63] == "@oldcc:stroke", "the newest 64 cues survive the ordinary boss timeout and retain order");
        Reset(); Strokes.Clear(); Publish(54, typeof(BeholderTtcl));
        Call("ApplyIncomingHostMobAttacks", (object)new[]{8,8,7,9}.Select(seq =>
            new NetNode.MobAttack(54, "stroke"+seq, false, null, 96, 144, 2, type: Tentacle,
                generation: Generation, attackSeq: seq)).ToArray());
        Bucket(BeholderClass, Actor<Beholder>()); Due();
        Call("RememberClientBossEntityIdLocked", Map("IdToMob")[54], 55);
        Call("RetryPendingClientBossAttacks");
        Check(Strokes.SequenceEqual(new[]{"stroke8","stroke9"}), "a learned host sequence drops duplicate and superseded buffered strokes");
        Reset(); Strokes.Clear(); Publish(54, typeof(BeholderTtcl)); Stroke(54, stroke);
        Call("AcceptClientDeathLocked", 54); Bucket(BeholderClass, Actor<Beholder>());
        Due(); Call("RetryPendingClientBossAttacks"); State(54);
        Check(QueuedStrokes == 0 && Strokes.Count == 0 && !Map("IdToMob").Contains(54),
            "confirmed death cancels both buffered attacks and late live snapshots");
    }

    private static void LateOwnerChecks()
    {
        Reset();
        var elapsed = Stopwatch.StartNew();
        Publish(56, typeof(BeholderTtcl)); State(56);
        Thread.Sleep(2116);
        var body = Actor<Beholder>();
        Bucket(BeholderClass, body);
        long arrived = elapsed.ElapsedMilliseconds;
        Call("RetryDeferredOwnedReplicas",net);
        Check(arrived >= 2000 && Pending.Count == 0 && Map("IdToMob").Contains(56),
            $"ID 56 owner arrived at {arrived} ms and materialized its retained host record");
        State(56, "");
        var child = Map("IdToMob")[56] as BeholderTtcl;
        Check(child != null && child.bldr == body && child.life == 739 && child.maxLife == 1450,
            "first live 739/1450 delta after expiry restores ID 56 with its owner and cached type, without MOBREG");
        State(56); State(56);
        Check(constructions == 1 && ReferenceEquals(child, Map("IdToMob")[56]), "three live snapshots retain one tentacle and one mapping");

        Reset();
        for (int id = 100; id <= 132; id++) Publish(id, typeof(BeholderTtcl));
        Bucket(BeholderClass, Actor<Beholder>()); Due(); State(132);
        Check(Pending.Count == 0 && Map("IdToMob")[132] is BeholderTtcl { life: 739 },
            "live snapshot recovers an ID beyond the 32 speculative retry slots");
        Reset(); Publish(56, typeof(BeholderTtcl)); Retry(2116);
        var lobby = Sync.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession",true)!;
        lobby.GetProperty("NetRef",Any)!.SetValue(null,Client());
        Bucket(BeholderClass,Actor<Beholder>()); State(56);
        Check(!Map("IdToMob").Contains(56), "an expired publication cannot authorize recovery in another session");
    }

    private static void JoinChecks()
    {
        Reset();
        Field(Mod, "_net").SetValue(null, net);
        object New(string name) => Activator.CreateInstance(Fixes.GetNestedType(name, Any)!, true)!;
        void Write(object obj, string name, object value) => Field(obj.GetType(), name).SetValue(obj, value);
        var manifest = New("MobManifest"); Write(manifest, "Generation", Generation);
        var entries = (IList)Field(manifest.GetType(), "Entries").GetValue(manifest)!;
        void Live(int id, string type, int hp)
        {
            var entry = New("MobBirth");
            Write(entry,"Id",id); Write(entry,"BirthId",id); Write(entry,"Type",type);
            Write(entry,"Life",hp); Write(entry,"MaxLife",100); Write(entry,"CurrentX",144d); Write(entry,"CurrentY",168d);
            if (type == Tentacle) Write(entry, "BossOwner", (long)DefaultBossId);
            entries.Add(entry);
        }
        var body = Actor<Beholder>(); body.initDone = false;
        Map("IdToMob")[45] = body; Map("MobToId")[body] = 45; Bucket(BeholderClass, body);
        Live(45, "Beholder|Beholder", 50); Live(56, Tentacle, 50);
        var join = New("WorldJoin"); Write(join, "Manifest", manifest);
        var header = New("WorldHeader"); Write(header, "Generation", Generation); Write(join, "Header", header);
        Write(header, "TransferId", 5L); Write(net, "_clientBaselineReceived", 1);
        // The review starts after handshake and map selection. Keep the real manifest, wire
        // ticket adoption/open and actor factory; detach only external map/activation predicates.
        foreach (var filter in new[]{"AtWorldTarget","ValidWireHeader","LocalActivationCurrent"})
            Patch(Fixes, filter, nameof(SyncMob));
        var context = New("JoinContext"); Write(context,"Nonce","offline-peer");
        var connections = Field(Fixes,"ClientConnections").GetValue(null)!;
        Method(connections.GetType(),"Add").Invoke(connections,new[]{net,context});
        foreach (var name in new[]{"States","Moves","Hits","Dies","Attacks","Draws","Registry"})
        {
            var field = Field(typeof(NetNode),"_pendingMob"+name);
            field.SetValue(net,Activator.CreateInstance(field.FieldType,Any,null,new object[]{128},null));
        }
        Method(Fixes,"ApplyJoinManifest").Invoke(null,new[]{join});
        bool applied = (bool)Field(join.GetType(),"ManifestApplied").GetValue(join)!;
        var states = Field(Fixes,"WireStates").GetValue(null)!;
        var state = Method(states.GetType(),"GetOrCreateValue").Invoke(states,new[]{net})!;
        var ticket = Field(state.GetType(),"ClientTicket").GetValue(state)!;
        Write(ticket,"Transfer",5L); Write(ticket,"Index",7UL);
        bool open = (bool)Method(Fixes,"OpenClientWire").Invoke(null,new[]{net,join})!;
        Check(applied && open && net.IsAlive && body.life == 50 && Pending.Contains(56) && !Map("IdToMob").Contains(56),
            "full join applies and opens its wire with uninitialized Beholder 45 and live tentacle 56 pending");
        body.initDone = true; Due();
        var child = Map("IdToMob")[56] as BeholderTtcl;
        var target = child == null ? null : Map("clientMobTargets")[child];
        Check(Pending.Count == 0 && child?.bldr == body && child.life == 50 && child.maxLife == 100 &&
            target != null && (double)Field(target.GetType(),"X").GetValue(target)! == 144 &&
            (double)Field(target.GetType(),"Y").GetValue(target)! == 168,
            "owner initialization binds ID 56 with the manifest HP and position, without another packet");
        Field(Mod, "_net").SetValue(null, null);
    }

    private static void Track(Boss mob, int id)
    {
        Map("IdToMob")[id] = mob; Map("MobToId")[mob] = id;
        var tracked = (IList)Field(Sync,"trackedMobs").GetValue(null)!;
        Map("trackedMobIndices")[mob] = tracked.Add(mob);
        level.boss = mob;
    }

    private static void FinisherChecks()
    {
        Reset();
        Fields(typeof(AttackData),"source","sourceItem","sourceWeapon","carrier","finalDmg");
        Fields(typeof(Mob),"elite");
        Fields(typeof(Entity),"parent","_targetable");
        Fields(typeof(Level),"entities");
        Fields(typeof(dc.en.Active),"item"); Fields(typeof(InventItem),"permanentId");
        Patch(typeof(InventItem),"getItemKind",nameof(ItemKind));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase),"ToString",nameof(StringValue));
        Patch(Sync,"GetSyncX",nameof(Coordinate)); Patch(Sync,"GetSyncY",nameof(Coordinate));
        Patch(typeof(NetNode),"SendCombatRow",nameof(Sent)); Patch(Combat("HostStrikes"),"Prepare",nameof(Prepare));
        Hooks.Patch(Method(Combat("GuestStrikes"),"Terms"),
            new HarmonyLib.HarmonyMethod(Method(typeof(BossReplicaOwnerChecks),nameof(Terms)).MakeGenericMethod(Combat("StrikeTerms"))));
        var death = Actor<dc.en.mob.boss.death.Death>(); Track(death,71);
        Hero.__uid = 2;
        // The boss-only setup treats every mob as a replica. Exercise the real
        // hero-item exclusion and keep the hostile replica control in PetDamage.
        Hooks.Unpatch(Method(Sync,"IsSyncMob"),Method(typeof(BossReplicaOwnerChecks),nameof(SyncMob)));
        Fields(typeof(Entity),"_team");
        Fields(typeof(Level),"teamHero","teamMob");
        level.teamHero = Blank<dc.tool.Team>(); level.teamMob = Blank<dc.tool.Team>();
        var cat = Actor<S_Cat>(); cat.__uid = 78; cat.parent = Hero; cat._team = level.teamHero;
        var attack = Blank<AttackData>(); attack.source = cat; attack.sourceItem = Blank<InventItem>(); attack.finalDmg = 40;
        var instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Sync);
        var before = Method(Sync,"Hook_Mob_beforeTryToPreventDeath").CreateDelegate<Action<Hook_Mob.orig_beforeTryToPreventDeath,Mob,AttackData,double>>(instance);
        var damage = Method(Sync,"Hook_Mob_onDamage").CreateDelegate<Action<Hook_Mob.orig_onDamage,Mob,AttackData>>(instance);
        void CatHit()
        {
            sentHit = ""; sentHits = 0; death.life = -5;
            before((_,_,_)=>{},death,attack,30); damage((_,_)=>{},death,attack);
            Method(typeof(NetNode),"FlushMobHits").Invoke(net,null);
        }
        foreach (var kind in new[]{"CatAttack","SpawnCat"})
        {
            itemKind = kind; CatHit();
            Check(death.life == 30 && sentHits == 1 && sentHit == "hit2|40|0|0|0|C|0|0|0|0|0|0",
                "local S_Cat/"+kind+" restores Death to 30 and sends exactly one strike with its story source");
        }
        var ghost = Actor<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>(); ghost.__uid = 3;
        cat.parent = ghost; CatHit();
        Check(sentHits == 0, "a cat parented to a remote ghost sends no local hit");
        cat.parent = Hero;
        var items = (System.Runtime.CompilerServices.ConditionalWeakTable<InventItem,KingSkin>)
            Field(Sync.Assembly.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponSupport",true)!,"ItemToSource").GetValue(null)!;
        items.Add(attack.sourceItem,ghost); CatHit(); items.Remove(attack.sourceItem);
        Check(sentHits == 0, "the remote cat item binding takes precedence over its local presentation parent");
        attack.source = Hero; CatHit();
        Check(sentHits == 1 && sentHit == "hit2|40|0|0|0|C|0|0|0|0|0|0", "Hero source control retains the original hit");
        Patch(Sync, "IsSyncMob", nameof(SyncMob));

        Reset();
        Field(typeof(NetNode),"_role").SetValue(net, NetRole.Host); Field(typeof(NetNode),"ID").SetValue(net,1);
        ghost._level = level;
        ((Array)Field(Mod,"clients").GetValue(null)!).SetValue(ghost,0);
        ((int[])Field(Mod,"clientIds").GetValue(null)!)[0] = 2;
        Patch(typeof(AttackUtils),"get_Class",nameof(Api)); Patch(typeof(_AttackUtils),"get_hit",nameof(HitApi));
        var turret = Actor<Turret>(); turret.parent = ghost; turret.item = Blank<InventItem>(); turret.item.permanentId = 731;
        Bucket(88,turret); level.entities = Buckets[88];
        var king = Actor<KingsHand>(); Track(king,72);
        var dracula = Actor<DookuBeast>(); Track(dracula,73);
        void Replay(Mob boss, int id, string source, Entity expected, char reward)
        {
            object?[] parsed = {"hit|0|40|"+source,id,0d,0d,2,SignatureOf(boss.GetType()),Generation,null};
            if (!(bool)Method(typeof(NetNode),"TryParseMobHitEvent").Invoke(null,parsed)!) throw new Exception("hit parse failed");
            var hit = (NetNode.MobHit)parsed[7]!;
            if (!(bool)Call("IsKnownRemoteHitSenderOnHost",net,hit.UserId)!) throw new Exception("sender admission failed");
            var type = Sync.GetNestedType("PendingMobHitApply",Any)!;
            var update = Activator.CreateInstance(type,boss,hit.UserId,30,30,100,false,id,true,true,hit.DamageHint)!;
            type.GetProperty("Source",Any)!.SetValue(update,hit.Source);
            Map("s_storyFinishers").Remove(id);
            acceptedHits = 0; replaySource = null;
            Call("ReplayPeerHit",boss,update,false);
            Check(acceptedHits == 1 && replaySource == expected && (char)Call("StoryFinisher",id,Generation)! == reward,
                source+" targetable="+ghost._targetable+" reaches native replay with "+expected.GetType().Name+" and reward "+reward);
        }
        foreach (bool targetable in new[]{true,false})
        {
            ghost._targetable = targetable;
            Replay(king,72,"T731",turret,'T'); Replay(dracula,73,"V",ghost,'V');
        }
        ((int[])Field(Mod,"clientIds").GetValue(null)!)[0] = 0;
        Check(Call("ResolvePeerHitSource",king,2,"T731") == null, "a vacated peer slot cannot claim a turret finish");
    }

    private static void DeliveryChecks()
    {
        Patch(Sync,"GetMobTypeIdSafe",nameof(TypeId));
        Patch(Sync,"TryQueueClientMobAttack",nameof(RecordStroke));
        StrokeChecks(); LateOwnerChecks(); JoinChecks(); FinisherChecks();
        Reset();
        var owner=Actor<Beholder>(); var other=Actor<Beholder>();
        var live=Actor<BeholderTtcl>(); live.bldr=owner;
        var retired=Actor<BeholderTtcl>(); retired.bldr=owner; retired.destroyed=true;
        var survivor=Actor<BeholderTtcl>(); survivor.bldr=other;
        Bucket(TentacleClass,live,retired,survivor);
        ConfirmedDeath(owner,()=>owner.onDieDone=true);
        Call("Hook_Mob_destroy",(Hook_Mob.orig_destroy)(m=>m.destroyed=true),owner);
        Call("Hook_Level_unregisterEntity",(Hook_Level.orig_unregisterEntity)((_,_)=>{}),level,owner);
        Check(destroys==1 && live.destroyed && live.bldr==null && retired.bldr==null &&
            !survivor.destroyed && survivor.bldr==other,"overlapping death, destroy and unregister retire only the original owner's children once");
    }
}
