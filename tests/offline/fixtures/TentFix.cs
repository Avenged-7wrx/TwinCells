// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Linq;
using System.Threading;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.tool.atk;

public static partial class BossReplicaOwnerChecks
{
    // Let the host build and describe a native wave, then use a different level and
    // a separate set of wrappers for the receiver. Keep the actual registry codec.
    static NetNode.MobRegistryEntry[] HostWave(int count)
    {
        BeginMode("host");
        Field(typeof(NetNode), "_role").SetValue(net, NetRole.Host);
        Field(typeof(NetNode), "ID").SetValue(net, 1);
        var body = Actor<Beholder>();
        AuthorizeBody(body);
        body.createTentacles(count, count > 3); // #29075
        var rows = WaveActors.Select((pair, i) => {
            pair.Part.hurtParent = 12.5 + i;
            return (NetNode.MobRegistryEntry)Roster("Describe",
                new NetNode.MobRegistryEntry(100 * count + i, Generation, Tentacle, 96 + 24 * i, 41 * 24), pair.Part)!;
        }).ToArray();
        var encode = Method(Sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec", true)!, "BuildMobRegistryLine")
            .CreateDelegate<Func<int, System.Collections.Generic.IReadOnlyList<NetNode.MobRegistryEntry>, string>>();
        var decode = Method(typeof(NetNode), "TryParseMobRegistryPayload").CreateDelegate<ParseRegistry>();
        var line = encode(Generation, rows);
        Require(rows.Length == count && decode(line[(line.IndexOf('|')+1)..].TrimEnd(), out publications), "host wave");
        return publications!.ToArray();
    }

    static void Waves()
    {
        var waves = new[] { HostWave(3), HostWave(4), HostWave(5) };
        foreach (string mode in new[] { "fight", "late join", "Continue", "reconnect", "entry during wave", "lost registry" })
        {
            BeginMode(mode);
            var body = Actor<Beholder>();
            Track(body, DefaultBossId);
            body.initDone = mode != "entry during wave";
            if (mode == "Continue")
            {
                var local = Actor<BeholderTtcl>();
                local.bldr = body;
                Bucket(TentacleClass, local);
                Call("IndexClientOwner", body, DefaultBossId);
                Check(local.destroyed && local.bldr == null, "Continue removes local actor before adopting host IDs");
            }
            foreach (var rows in waves)
            {
                int before = levelActors.Count;
                if (mode == "lost registry")
                {
                    RegistryBatch(rows[..^1]);
                    Later();
                    Check(ById(rows[^1].NetId) == null, "lost row waits for republication");
                }
                else if (mode != "fight" && rows == waves[0])
                    Manifest(rows.Prepend(HostEntry(DefaultBossId, typeof(Beholder), Sig(typeof(Beholder)))).ToArray());
                else RegistryBatch(rows);
                if (!body.initDone)
                {
                    for (int i = 0; i < 30; i++) Retry(30_000);
                    Check(factoryCalls == 0, "an absent owner spends no factory attempts");
                    body.initDone = true;
                    Roster("OwnerInitialized");
                }
                for (int i = 0; i < 12; i++) { Later(); RegistryBatch(rows); }
                LocalFactory(body, rows.Length);
                bool bound = rows.All(r => ById(r.NetId) is BeholderTtcl t && t.bldr == body && Active(t) &&
                    (int?)Map("MobToId")[t] == r.NetId && t.hurtParent == r.HurtParent && t.sweepEnable == (r.BossSlot == 1));
                Check(bound && levelActors.Count == before + rows.Length && levelActors.Count(Active) == rows.Length &&
                    Buckets[32068].length == levelActors.Count && Buckets[38538].length == levelActors.Count &&
                    Pending.Count == 0, $"{mode} host={rows.Length} guest={levelActors.Count(Active)} bound={bound} constructors={levelActors.Count-before}");
                if (!bound) break; // base has no IDs to strike
                var placed = ById(rows[0].NetId)!;
                Check(rows[0].Y == 984 && placed.cy == 40 && placed.yr > 0.999 && placed.yr <= 1 &&
                    placed.cx * 24 + placed.xr * 24 == rows[0].X,
                    $"{mode} y=984 guest cy={placed.cy} yr={placed.yr:F5} above floor");
                foreach (var row in rows)
                {
                    HDelta(row, 57);
                    var target = ById(row.NetId)!;
                    object?[] lookup = { target, -1 };
                    Check(target.life == 57 && (bool)Call("TryGetMobSyncId", lookup)! && (int)lookup[1]! == row.NetId,
                        $"host hit and guest hit route {row.NetId}");
                    if (mode != "fight" || rows != waves[^1]) Terminal(row);
                }
                if (mode == "fight" && rows == waves[^1])
                    Call("Hook_Mob_destroy", (Hook_Mob.orig_destroy)(m => m.destroyed = true), body);
                else RegistryBatch(rows); // stale after MOBDIE
                Check(!levelActors.Any(Active), $"{mode} no surviving parts after phase or owner death");
            }
        }
    }

    static NetNode.MobEventUpdate reported;
    static bool CaptureStrike(ref NetNode.MobEventUpdate __0, ref bool __result)
    {
        reported = __0;
        __result = true;
        return false;
    }

    static void GuestStrike()
    {
        var rows = HostWave(3);
        BeginMode("existing client");
        Track(Actor<Beholder>(), DefaultBossId);
        RegistryBatch(rows);
        if (ById(rows[1].NetId) is not BeholderTtcl target)
        {
            Check(false, "guest cannot strike the second tentacle without an ID");
            return;
        }
        Fields(typeof(AttackData), "source", "sourceItem", "sourceWeapon", "carrier", "finalDmg");
        Patch(Sync, "GetSyncX", nameof(Coordinate));
        Patch(Sync, "GetSyncY", nameof(Coordinate));
        Patch(typeof(NetNode), "SendCombatRow", nameof(CaptureStrike));
        Hooks.Patch(Method(Combat("GuestStrikes"), "Terms"),
            new HarmonyLib.HarmonyMethod(Method(typeof(BossReplicaOwnerChecks), nameof(Terms)).MakeGenericMethod(Combat("StrikeTerms"))));
        Hero.__uid = 2;
        var attack = Blank<AttackData>();
        attack.source = Hero;
        attack.finalDmg = 40;
        var instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Sync);
        target.life = 60;
        Method(Sync,"Hook_Mob_beforeTryToPreventDeath").Invoke(instance, new object[] {
            (Hook_Mob.orig_beforeTryToPreventDeath)((_,_,_) => {}), target, attack, 100d });
        Method(Sync,"Hook_Mob_onDamage").Invoke(instance, new object[] {
            (Hook_Mob.orig_onDamage)((_,_) => {}), target, attack });
        Method(typeof(NetNode),"FlushMobHits").Invoke(net, null);
        Check(reported.Index == rows[1].NetId && reported.Generation == Generation && reported.Events.Count == 1 &&
            reported.Events[0].StartsWith("hit2|") && reported.Events[0].Contains("|40|"),
            $"guest strike reported against host tentacle {reported.Index} of {rows[1].NetId}");
    }

    static void FailedFactories()
    {
        BeginMode("existing client");
        AuthorizeBody(Actor<Beholder>());
        var part = HostEntry(710, Tt, Tentacle);
        var summon = HostEntry(711, typeof(Archer), Sig(typeof(Archer)));
        var hand = HostEntry(712, typeof(Hand), Sig(typeof(Hand))) with { BossOwner = 46 };
        AuthorizeBody(Actor<Giant>(), 46);
        failedInits.Clear();
        failInit = true;
        void Burst()
        {
            for (int j = 0; j < 8; j++)
            {
                RegistryBatch(part, summon, hand);
                Roster("OwnerChanged");
                Later();
                Call("TryCreateOrDeferPublishedReplicaLocked", net, summon, 96d, 144d, null);
            }
        }
        // The first resolution of an unrelated type can take longer than the first
        // backoff. Measure each actor separately, with no upper bound on a pause.
        Burst();
        foreach (int delay in new[] { 225, 225, 425, 425, 825, 850 })
        {
            Thread.Sleep(delay);
            Burst();
            Check(destroys == constructions && !Pending.Contains(711) &&
                ById(710) == null && ById(711) == null && ById(712) == null,
                $"tentacle + summon + hand made={constructions} discarded={destroys}");
        }
        foreach (var type in new[] { Tt, typeof(Archer), typeof(Hand) })
        {
            var times = failedInits.Where(f => f.Type == type).Select(f => f.Time).ToArray();
            Check(times.Length == 4 && times[1]-times[0] >= 200 && times[2]-times[1] >= 400 && times[3]-times[2] >= 800,
                $"{type.Name} growing pauses, attempts={times.Length}");
        }
        Check(constructions == 12 && Pending.Count == 0, $"exhausted IDs leave retry queue made={constructions} pending={Pending.Count}");
        BeginMode("existing client");
        AuthorizeBody(Actor<Beholder>());
        RegistryBatch(part);
        HDelta(part, 47);
        failInit = false;
        Thread.Sleep(225);
        Later();
        Check(constructions == 2 && destroys == 1 && ById(710)?.life == 47 && Pending.Count == 0,
            "one failed init, then a successful retry with pending host damage");
        BeginMode("reconnect");
        AuthorizeBody(Actor<Beholder>());
        RegistryBatch(part, summon);
        Check(ById(710) is BeholderTtcl && ById(711) is Archer, "fresh connection may reuse both IDs");
        foreach (bool throws in new[] { false, true })
        {
            BeginMode("existing client");
            AuthorizeBody(Actor<Beholder>());
            missClass = true;
            failCtor = throws;
            RegistryBatch(part);
            missClass = failCtor = false;
            Check(levelActors.Count == 1 && levelActors[0] is BeholderTtcl { destroyed:true, bldr:null } && ById(710) == null,
                $"discard even outside class list, constructor threw={throws}");
        }
    }

    public static void TentFix()
    {
        InstallLifecycleFixture();
        Waves();
        FailedFactories();
        GuestStrike();
        Console.WriteLine($"TENTFIX {passed}/{passed+failed}");
        if (failed != 0) throw new Exception($"{failed} tentacle checks failed");
    }
}
