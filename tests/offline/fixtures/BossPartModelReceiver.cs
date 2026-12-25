using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.hl.types;
using dc.pr;
using Entity = dc.Entity;
using Room = dc.level.Room;
using LevelMap = dc.level.LevelMap;

// Detached native endpoints and release registry, manifest, state and death ingress shared by the model and lifecycle replays.
public static partial class BossReplicaOwnerChecks
{
    static int sequence, onDies;
    static List<char> grants = new();
    static Room room = null !;
    public static bool ReadRoom(ref Room __result)
    {
        __result = room;
        return false;
    }

    public static bool ReviewDeath(Mob __instance)
    {
        if (modelRunning)
            physicalDeaths.Add(__instance);
        onDies++;
        __instance.onDieDone = true;
        __instance.life = 0;
        return false;
    }

    public static bool ReviewGrant(Level __0, char __1)
    {
        grants.Add(__1);
        return false;
    }

    public static bool TypeOfMob(Mob __0, ref string __result)
    {
        __result = Kind(__0.GetType());
        return false;
    }

    public static bool ReviewSignature(Mob __0, ref string __result)
    {
        __result = Sig(__0.GetType());
        return false;
    }

    static readonly List<(Mob Part, string Skill)> receivedStrokes = new();
    public static bool ReviewAttack(Mob __0, string __1)
    {
        Strokes.Add(__1);
        receivedStrokes.Add((__0, __1));
        return false;
    }

    // Detach newly exercised Hashlink endpoints; candidate code still chooses the owner,
    // native constructor, side and roster slot and drives init and retirement.
    public static bool ConstructHand(HandBase __instance, Giant __0, bool __1)
    {
        constructions++;
        __instance._level = __0._level;
        __instance.giant = __0;
        __instance.right = __1;
        __instance.visible = true;
        return false;
    }

    public static bool ConstructEye(Eye __instance, Giant __0)
    {
        constructions++;
        __instance._level = __0._level;
        __instance.giant = __0;
        __instance.visible = true;
        return false;
    }

    static bool arena = true;
    public static bool ActiveRoom(ref bool __result)
    {
        __result = arena;
        return false;
    }

    public static bool Awake(ref bool __result)
    {
        __result = false;
        return false;
    }

    static object? Fix(string m, params object? [] args) => Method(Fixes, m).Invoke(null, args);
    static object NewJoinType(string n) => Activator.CreateInstance(Fixes.GetNestedType(n, Any)!, true)!;
    static void WriteValue(object o, string n, object v) => Field(o.GetType(), n).SetValue(o, v);
    static void InsertContext(string field, object value)
    {
        var table = Field(Fixes, field).GetValue(null)!;
        table.GetType().GetMethod("Remove", Any, null, new[] { typeof(NetNode) }, null)!.Invoke(table, new object[] { net });
        Method(table.GetType(), "Add").Invoke(table, new[] { net, value });
    }

    static void BeginMode(string mode)
    {
        Reset();
        // Independent fixtures reuse literal IDs on new connections. The live game
        // clears its completed-death ledger when selecting a different run.
        Method(Field(Sync, "s_clientMobLifecycle").FieldType, "Clear").Invoke(Field(Sync, "s_clientMobLifecycle").GetValue(null), null);
        if (mode == "reconnect" || mode == "PT3R restart")
        {
            // Leave a prior publication and cue with this exact number; exercise connection
            // replacement or same-transport tracking reset before accepting the new manifest.
            Publish(811, typeof(BeholderTtcl));
            Stroke(811, "old-session");
            var previous = net;
            Reset();
            if (mode == "PT3R restart")
            {
                net = previous;
                Sync.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession", true)!.GetProperty("NetRef", Any)!.SetValue(null, net);
            }

            if (Pending.Count != 0 || QueuedStrokes != 0)
                throw new Exception("old owner wait/cue survived tracking reset");
        }

        StartFixtureConnection();
        Strokes.Clear();
        receivedStrokes.Clear();
        grants.Clear();
        onDies = 0;
    }

    static void StartFixtureConnection()
    {
        Field(Mod, "_net").SetValue(null, net);
        room = Blank<Room>();
        room.id = 7;
        var context = NewJoinType("JoinContext");
        WriteValue(context, "Nonce", "offline-" + (++sequence));
        InsertContext("ClientConnections", context);
        foreach (var n in new[]
        {
            "States",
            "Moves",
            "Hits",
            "Dies",
            "Attacks",
            "Draws",
            "Registry"
        }

        )
        {
            var field = Field(typeof(NetNode), "_pendingMob" + n);
            field.SetValue(net, Activator.CreateInstance(field.FieldType, Any, null, new object[] { 128 }, null));
        }

    }

    static object Manifest(NetNode.MobRegistryEntry[] entries, bool dead = false, int hp = 80, char reward = (char)0, string? run = null, HashSet<int>? deadIds = null)
    {
        var join = PrepareFixtureManifest(entries, dead, hp, reward, run, deadIds);
        Fix("ApplyJoinManifest", join);
        BindFixtureTicket(sequence);
        if (!(bool)Field(join.GetType(), "ManifestApplied").GetValue(join)! || !(bool)Fix("OpenClientWire", net, join)!)
            throw new Exception("wire did not open");
        return join;
    }

    // Direct manifest replays detach the reliable CSFTICKET delivery between adoption and FINISH.
    static void BindFixtureTicket(long transfer)
    {
        var states = Field(Fixes, "WireStates").GetValue(null)!;
        var state = Method(states.GetType(), "GetOrCreateValue").Invoke(states, new[] { net })!;
        var ticket = Field(state.GetType(), "ClientTicket").GetValue(state)!;
        WriteValue(ticket, "Transfer", transfer);
        WriteValue(ticket, "Index", (ulong)transfer);
    }

    static object PrepareFixtureManifest(NetNode.MobRegistryEntry[] entries, bool dead, int hp, char reward, string? run, HashSet<int>? deadIds)
    {
        var doc = NewJoinType("MobManifest");
        WriteValue(doc, "Generation", Generation);
        WriteValue(doc, "HighWatermark", 900);
        var list = (IList)Field(doc.GetType(), "Entries").GetValue(doc)!;
        foreach (var e in entries)
        {
            var b = NewJoinType("MobBirth");
            WriteValue(b, "Id", e.NetId);
            WriteValue(b, "BirthId", e.NetId);
            WriteValue(b, "Type", e.Type);
            WriteValue(b, "Spawn", e.Spawn);
            WriteValue(b, "StoryReward", reward);
            WriteValue(b, "BossSlot", e.BossSlot);
            WriteValue(b, "BossOwner", e.BossOwner);
            WriteValue(b, "HurtParent", e.HurtParent);
            if (e.Activation is { } state) WriteValue(b, "Activation", state);
            bool gone = dead || deadIds?.Contains(e.NetId) == true;
            WriteValue(b, "Dead", gone);
            WriteValue(b, "Life", gone ? 0 : hp);
            WriteValue(b, "MaxLife", 100);
            WriteValue(b, "X", e.X);
            WriteValue(b, "Y", e.Y);
            WriteValue(b, "CurrentX", e.X);
            WriteValue(b, "CurrentY", e.Y);
            list.Add(b);
        }

        var header = NewJoinType("WorldHeader");
        WriteValue(header, "Generation", Generation);
        WriteValue(header, "Epoch", (long)sequence);
        WriteValue(header, "TransferId", (long)sequence);
        WriteValue(net, "_clientBaselineReceived", 1);
        WriteValue(header, "HostRunNonce", run ?? ("offline-run-" + sequence));
        var join = NewJoinType("WorldJoin");
        WriteValue(join, "Header", header);
        WriteValue(join, "Manifest", doc);
        InsertContext("WorldJoins", join);
        return join;
    }

    static void RegistryBatch(params NetNode.MobRegistryEntry[] entries)
    {
        publications = entries.ToList();
        Call("ConsumeIncomingMobRegistry", net);
    }

    static void Snap(int id, string signature, int life)
    {
        Call("ApplyIncomingHostMobStates", (object)new[] { new NetNode.MobStateSnapshot(id, 96, 144, 1, life, 100, "", signature, generation: Generation) });
    }

    static void Die(int id, string signature, char reward = '\0')
    {
        Call("ApplyIncomingMobDies", (object)new[] { new NetNode.MobDie(1, id, 96, 144, Generation, signature, reward) });
    }

    static Mob? ById(int id) => Map("IdToMob")[id] as Mob;
    static Mob Make(Type type) => (Mob)Method(typeof(BossReplicaOwnerChecks), "Actor").MakeGenericMethod(type).Invoke(null, null)!;
    static string Kind(Type type) => typeof(HandBase).IsAssignableFrom(type) ? "GiantHand" : type == typeof(Eye) ? "GiantEye" : type.Name;
    static string Sig(Type type) => Kind(type) + "|" + type.Name;
    static bool Linked(Mob mob, Entity owner) => mob switch
    {
        BeholderTtcl t => t.bldr == owner,
        HandBase h => h.giant == owner,
        Eye e => e.giant == owner,
        AmazonBase a => a.manager == owner,
        Dooku d => d.manager == owner,
        DookuBeast d => d.manager == owner,
        Archer => true,
        _ => false
    };
    static void Later()
    {
        frame += 1;
        Roster("OwnerBindingsReady");
        Due();
        Call("RetryPendingClientBossAttacks");
        Call("RetirePublishedReplicasLocked");
    }

    private static void InstallLifecycleFixture()
    {
        Install();
        Fields(typeof(Mob), "elite", "type", "loots");
        Fields(typeof(Room), "id");
        Fields(typeof(HandBase), "giant", "right");
        Fields(typeof(Eye), "giant");
        Fields(typeof(Giant), "leftHand", "rightHand", "eye");
        Fields(typeof(Giant), "hands", "body");
        foreach (var t in new[]
        {
            typeof(Hand),
            typeof(SecondaryHand),
            typeof(Eye)
        }

        )
        {
            Patch(t.GetConstructors(Any).Single(c => c.GetParameters()[0].ParameterType == typeof(Giant)), t == typeof(Eye) ? nameof(ConstructEye) : nameof(ConstructHand));
        }

        foreach (var m in new[]
        {
            typeof(Hand),
            typeof(SecondaryHand),
            typeof(Eye)
        }.Select(t => Method(t, "init")).GroupBy(m => m.MetadataToken).Select(g => g.First()))
            Patch(m, nameof(Init));
        foreach (var m in OwnedParts.Select(t => Method(t, "destroy")).GroupBy(m => m.MetadataToken).Select(g => g.First()))
            if (m.MetadataToken != Method(typeof(Mob), "destroy").MetadataToken)
                Patch(m, nameof(Destroy));
        Patch(typeof(LevelMap), "getRoomAt", nameof(ReadRoom));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase), "ToString", nameof(StringValue));
        Hooks.Unpatch(Method(Sync, "BuildMobStateTypeSignature"), Method(typeof(BossReplicaOwnerChecks), nameof(Signature)));
        Patch(Sync, "BuildMobStateTypeSignature", nameof(ReviewSignature));
        Patch(Sync, "GetMobTypeIdSafe", nameof(TypeOfMob));
        Patch(Sync, "TryQueueClientMobAttack", nameof(ReviewAttack));
        Patch(Sync, "GrantStoryReward", nameof(ReviewGrant));
        Patch(Sync, "IsMobCulledLocally", nameof(Awake));
        Patch(typeof(AmazonBase), "inBossRoom", nameof(ActiveRoom));
        foreach (var m in new[]
        {
            typeof(Mob),
            typeof(BeholderTtcl),
            typeof(Hand),
            typeof(Eye),
            typeof(AmazonBrutal),
            typeof(AmazonTactic),
            typeof(AmazonSurvival),
            typeof(Dooku),
            typeof(DookuBeast),
            typeof(KingsHand),
            typeof(dc.en.mob.boss.death.Death),
            typeof(Archer)
        }.Select(t => Method(t, "onDie")).GroupBy(m => m.MetadataToken).Select(g => g.First()))
            Patch(m, nameof(ReviewDeath));
        foreach (var n in new[]
        {
            "AtWorldTarget",
            "ValidWireHeader",
            "LocalActivationCurrent"
        }

        )
            Patch(Fixes, n, nameof(SyncMob));
    }

    static void Require(bool ok, string detail)
    {
        if (!ok)
            throw new Exception(detail);
    }

    static readonly Type Tt = typeof(BeholderTtcl);
    static int Side(Type[] kinds, int i) => typeof(HandBase).IsAssignableFrom(kinds[i]) ? (i > 0 && kinds[i - 1] == kinds[i] ? 2 : 1) : 0;
    static Mob[] GiantShells(Giant g, Type[] kinds)
    {
        var shells = new List<Mob>();
        var hands = new List<Entity>();
        for (int i = 0; i < kinds.Length; i++)
        {
            if (!IsHand(kinds[i]))
                continue;
            var m = Make(kinds[i]);
            m.__uid = ++nextFixtureUid;
            m._level = null;
            m.initDone = m.visible = false;
            Call("Hook_Level_registerEntity", (Hook_Level.orig_registerEntity)((_, _) => {}), level, m);
            m._level = level;
            m.initDone = true;
            m.visible = m.isOnScreen = true;
            m.isOutOfGame = false;
            if (m is HandBase handPart)
                handPart.giant = g;
            else
                ((Eye)m).giant = g;
            if (m is HandBase h)
            {
                h.right = Side(kinds, i) == 2;
                hands.Add(m);
            }

            if (m is Hand hand)
            {
                if (hand.right)
                    g.rightHand = hand;
                else
                    g.leftHand = hand;
            }

            if (m is Eye eye)
                g.eye = eye;
            if (m is SecondaryHand) Roster("HoldUnlessBound", m);
            shells.Add(m);
        }

        Bucket(77, hands.ToArray());
        g.hands = Buckets[77];
        Roster("GiantReady", g);
        return shells.ToArray();
    }

    static bool Active(Mob m) => !m.destroyed && !m.onDieDone && m.life > 0 && m.visible && !m.isOutOfGame;
    static void LocalFactory(Entity owner, int count)
    {
        if (owner is Beholder body)
        {
            int before = factoryCalls;
            body.createTentacles(count, count > 3);
            Require(factoryCalls == before, "autonomous tentacle factory executed");
        }
    }

    static void Terminal(NetNode.MobRegistryEntry r) => Die(r.NetId, r.Type);
    static void HDelta(NetNode.MobRegistryEntry r, int hp)
    {
        var hits = new[]
        {
            new NetNode.MobHit(1, r.NetId, hp, 96, 144, r.Type, Generation, 0)
        };
        Sync.GetMethod("ApplyIncomingMobHits", Any, null, new[] { typeof(IReadOnlyList<NetNode.MobHit>), typeof(bool) }, null)!.Invoke(null, new object[] { hits, false });
    }

    static bool IsHand(Type t) => typeof(HandBase).IsAssignableFrom(t) || t == typeof(Eye);
    static readonly Type[] OwnedParts =
    {
        typeof(BeholderTtcl),
        typeof(Hand),
        typeof(SecondaryHand),
        typeof(Eye),
        typeof(AmazonBrutal),
        typeof(AmazonSurvival),
        typeof(AmazonTactic),
        typeof(Dooku),
        typeof(DookuBeast)
    };
}
