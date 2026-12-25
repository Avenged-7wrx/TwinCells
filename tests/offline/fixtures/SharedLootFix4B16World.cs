using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using dc;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using TwinCells.Pairs;
using Level = dc.pr.Level;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// Runs after the same PAIR + RUNCOMMIT + CSF wire setup as SharedLootFix4World.
public static partial class SharedLootFix1
{
    const string BeholderType = "dc.en.mob.boss.Beholder";
    static object MobField(string name) => AccessTools.Field(typeof(MS), name).GetValue(null);
    static object MobCall(string name, params object[] args) => AccessTools.Method(typeof(MS), name).Invoke(null, args);
    static void StubMob(string method, string handler) => Stub(typeof(MS), method, typeof(SharedLootFix1), handler);

    public static void WorldBossCase(string row)
    {
        SetPickerVm();
        PumpGame();
        SeatOn(peer);
        AccessTools.Field(typeof(MS), "s_levelIdentityReady").SetValue(null, true);
        Props(AccessTools.PropertyGetter(typeof(Level), "ftime").DeclaringType, "ftime");
        Props(typeof(Entity), "life maxLife dir onDieDone");
        Props(typeof(Level), "entitiesByClass");
        Props(typeof(Mob), "type queuedSkill queuedOldSkill");
        if (row is "BossExpiry" or "BossMixed") { BossExpiry(row == "BossMixed"); return; }
        StubMob("GetWorldX", nameof(BossX));
        StubMob("GetWorldY", nameof(BossX));
        if (row == "BossClaim") BossClaim();
        else BossHits();
    }

    sealed class BossSink : Serilog.Core.ILogEventSink
    {
        public int Buffered, Expired;
        public void Emit(Serilog.Events.LogEvent entry)
        {
            string template = entry.MessageTemplate.Text;
            if (template.StartsWith("[MobSync] unresolved boss die buffered")) Buffered++;
            else if (template.StartsWith("[MobSync] unresolved boss die expired")) Expired++;
            else return;
            Console.WriteLine(entry.RenderMessage());
        }
    }

    static void BossExpiry(bool mixed)
    {
        var sink = new BossSink();
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        Stub(typeof(LevelExitSync), "FindExitTargetByCoordinates", typeof(SharedLootFix1), nameof(FindNativeExit));
        Stub(typeof(LevelExitSync), "TriggerExitTransition", typeof(SharedLootFix1), nameof(Transition));
        var exits = Blank<LevelExitSync>();
        Set(exits, "_log", Serilog.Log.Logger);
        var hero = Blank<Hero>();
        NativeFixtureExit();
        void Exit() => AccessTools.Method(typeof(LevelExitSync), "ConsumeExitTransitionCommits")
            .Invoke(exits, new object[] { peer.Net, hero, level });
        StubMob("TryCreateClientMobReplica", nameof(SpawnBoss));
        StubMob("RunClientAuthoritativeBossDeath", nameof(ApplyBoss));
        Hooks.Patch(AccessTools.Method(typeof(NetNode), "TryHandleMobTrafficLineCore"),
            prefix: new HarmonyMethod(typeof(CoopSyncFixes), "ValidateWireReceive"),
            postfix: new HarmonyMethod(typeof(CoopSyncFixes), "PreserveWireRelay"),
            finalizer: new HarmonyMethod(typeof(CoopSyncFixes), "ReleaseWireReceive"));
        var prefix = IndexedPrefix;
        string Death(int id) => prefix + MobWireCodec.BuildMobDieLine(new NetNode.MobDie(1, id, 4, 5, 23, BeholderType)).TrimEnd();
        const string commit = "EXITCOMMIT|6|4|5|fixture|next";
        void Retry(double frame) => MobCall("RetryUnresolvedBossDies", frame, 23);
        var pending = (IList)MobField("s_unresolvedBossDies");
        Want(peer.Net.LootEffectsPending != null, "expected Shared Loot");
        // Host sends death, resend, another boss death and the exit. Only one registry ever arrives.
        Deliver(peer, mixed ? new[] { Death(44), Death(43) } : new[] { Death(44) });
        MS.ConsumeIncomingMobDies(peer.Net);
        Want(pending.Count == (mixed ? 2 : 1), "missing unresolved death");
        PairNativeFixture.Set(level, 850d, "ftime");
        Deliver(peer, new[] { Death(44) });
        MS.ConsumeIncomingMobDies(peer.Net);
        Deliver(peer, new[] { commit });
        Retry(901);
        Exit();
        Want(pending.Count == (mixed ? 2 : 1) && peer.Net.WaitingForLootBossExit() && exitEffects == 0, "resend or early expiry");
        if (mixed)
        {
            // A registration behind the exit must still win inside the grace interval.
            var reg = prefix + MobWireCodec.BuildMobRegistryLine(23,
                new[] { new NetNode.MobRegistryEntry(43, 23, BeholderType, 4, 5) }).TrimEnd();
            Deliver(peer, new[] { reg });
            MS.ConsumeIncomingMobRegistry(peer.Net);
            Retry(920);
            Exit();
            Console.WriteLine($"W05/W11 late reg effects={bossEffects} pending={pending.Count} exits={exitEffects}");
            Want(bossEffects == 1 && pending.Count == 1 && exitEffects == 0, "late reg must settle only its own death");
            Dead.Add(registered);
        }
        Retry(1799);
        Exit();
        Want(peer.Net.WaitingForLootBossExit() && exitEffects == 0, "hold ended before the hard bound");
        Retry(1800);
        Exit();
        Retry(1816);
        Exit();
        Console.WriteLine($"W11 no reg pending={pending.Count} awaiting={MS.AwaitingLootBoss()} queued={peer.Net.HasQueuedLootExit()} effects={bossEffects} exits={exitEffects}");
        Want(!MS.AwaitingLootBoss() && !peer.Net.HasQueuedLootExit() && bossEffects == (mixed ? 1 : 0) && exitEffects == 1,
            "unresolved boss held EXITCOMMIT past the bound");
        Want(sink.Buffered == (mixed ? 2 : 1) && sink.Expired == 1, "one log per new entry and expiry");
        if (mixed) return;
        // The ordinary watchdog still expires at 900. A generation cut discards the old miss immediately.
        peer.Net.LootEffectsPending = null;
        PairNativeFixture.Set(level, 2000d, "ftime");
        MobCall("RememberUnresolvedBossDieLocked", new NetNode.MobDie(1, 45, 4, 5, 23, BeholderType));
        Retry(2899);
        Want(pending.Count == 1, "ordinary miss expired early");
        Retry(2900);
        Want(pending.Count == 0 && sink.Expired == 2, "ordinary miss waited beyond 900");
        MobCall("RememberUnresolvedBossDieLocked", new NetNode.MobDie(1, 46, 4, 5, 23, BeholderType));
        MobCall("RetryUnresolvedBossDies", 2001d, 24);
        Want(pending.Count == 0 && sink.Expired == 2, "stale generation survived");
    }

    public static bool BossX(Entity __0, ref double __result) { __result = __0.cx; return false; }
    static Mob Boss(int id, int x = 4)
    {
        var mob = Blank<dc.en.mob.boss.Beholder>();
        PairNativeFixture.Set(mob, level, "_level");
        PairNativeFixture.Set(mob, id, "net");
        PairNativeFixture.Set(mob, x, "cx");
        PairNativeFixture.Set(mob, 100, "life");
        PairNativeFixture.Set(mob, 100, "maxLife");
        PairNativeFixture.Set(mob, 1, "dir");
        return mob;
    }

    static void BossClaim()
    {
        var tracked = (IList)MobField("trackedMobs");
        var ids = (IDictionary)MobField("MobToId");
        var forward = (IDictionary)MobField("IdToMob");
        var bids = (IDictionary)MobField("s_clientEntityIdByBoss");
        int failures = 0;
        foreach (bool reversed in new[] { false, true })
        foreach (var claim in new[] { "net", "bid", "both", "forward", "none", "own-bid" })
        foreach (var mode in new[] { "typed", "unique", "near" })
        {
            tracked.Clear(); ids.Clear(); forward.Clear(); bids.Clear();
            var other = Boss(57);
            var far = Boss(61, 2000);
            if (mode == "near" && reversed) tracked.Add(far);
            tracked.Add(other);
            if (mode == "near" && !reversed) tracked.Add(far);
            if (claim == "net" || claim == "both") { ids[other] = 57; forward[57] = other; }
            if (claim == "bid" || claim == "both") bids[other] = 91;
            // MOBDIE can precede the next state after the registry lost both mappings.
            if (claim == "own-bid") bids[other] = 43 + 1;
            if (claim == "forward") forward[57] = other;
            // Another living boss must survive a missing A. An unclaimed phase replacement still binds.
            var result = mode == "typed"
                ? MobCall("ResolveMobFromDieLocked", new NetNode.MobDie(1, 43, 4, 5, 23, BeholderType))
                : MobCall("TryResolveBossDieByUniqueOrProximityLocked", 43, 4d, 5d);
            bool ok = claim == "none" || claim == "own-bid"
                ? ReferenceEquals(result, other) && ReferenceEquals(forward[43], other) && Equals(ids[other], 43)
                : (!ReferenceEquals(result, other) && !ReferenceEquals(forward[43], other) &&
                    (claim == "bid" || ReferenceEquals(forward[57], other)));
            if (!ok) { failures++; Console.WriteLine($"FAIL W05 {claim} {mode} reversed={reversed}"); }
        }
        Console.WriteLine($"W05 typed/unique/proximity x both list orders x six claims cases=36 failures={failures}");
        Want(failures == 0, "an unrelated living boss was rebound or an unclaimed replacement was lost");
    }

    static int replayCount;
    static readonly List<string> hitAcks = new(), hitLines = new();
    static bool CaptureBossAck(ref NetNode.MobEventUpdate __0, ref bool __result)
    {
        hitAcks.Add(__0.Events[0].Substring(0, __0.Events[0].LastIndexOf('|'))); // without the host clock
        hitLines.Add(MobWireCodec.BuildMobEventsLine(new[] { __0 }).TrimEnd());
        return !(__result = true);
    }
    static bool StartBossCharge(Mob __0, double __1)
    {
        replayCount++;
        int before = __0.life;
        __0.life = System.Math.Max(0, before - (int)__1);
        PairNativeFixture.Set(__0, Blank(AccessTools.Property(typeof(Mob), "queuedSkill").PropertyType), "queuedSkill");
        // HostStrikes.Answer inside the native damage callback: the replay is answered, the verdict leaves.
        var replay = AccessTools.Field(typeof(HostStrikes), "t_replay");
        var run = (HostStrikes.Replay)replay.GetValue(null);
        run.Result = new(true, before - __0.life);
        replay.SetValue(null, run);
        MS.SendVerdict(server.Net, __0, run.Actor, run.Seq, before - __0.life, 0, __0.life);
        return false;
    }
    static void BossHits()
    {
        SeatOn(server);
        ModEntry.clientIds[0] = 2;
        CsfCall("GrantPeerWire", server.Net, 2, socketPeer, header, true);
        var states = AccessTools.Field(typeof(CoopSyncFixes),"WireStates").GetValue(null);
        var wire = states.GetType().GetMethod("GetOrCreateValue").Invoke(states,new object[]{server.Net});
        var slot = Get<IDictionary>(wire,"Peers")[2];
        var mapping = Get<object>(slot,"Ticket");
        Set(slot,"Connection",socketPeer); Set(mapping,"Index",(ulong)wireTransfer); Set(mapping,"Transfer",wireTransfer);
        Set(mapping,"Restart",server.Net.LootRestartGeneration); Set(mapping,"Admission",server.Net.WireAdmission);
        Stub(typeof(MS), "TryWakeMobForForcedSimulation", typeof(PairNativeFixture), nameof(PairNativeFixture.Skip));
        StubMob("TryReplayIncomingSpecialHitReaction", nameof(StartBossCharge));
        Stub(typeof(MS), "TryApplyHostMobHitCombatRefresh", typeof(PairNativeFixture), nameof(PairNativeFixture.Skip));
        Stub(typeof(MS), "QueueHostMobDirty", typeof(PairNativeFixture), nameof(PairNativeFixture.Skip));
        Stub(typeof(MS), "TryGetChargingOldSkillId", typeof(PairNativeFixture), nameof(PairNativeFixture.Skip));
        Stub(typeof(MS), "TryGetChargingNewSkillId", typeof(PairNativeFixture), nameof(PairNativeFixture.Skip));
        Stub(typeof(NetNode), "SendCombatRow", typeof(SharedLootFix1), nameof(CaptureBossAck));
        Hooks.Patch(AccessTools.Method(typeof(NetNode), "TryHandleMobTrafficLineCore"),
            prefix: new HarmonyMethod(typeof(CoopSyncFixes), "ValidateWireReceive"),
            postfix: new HarmonyMethod(typeof(CoopSyncFixes), "PreserveWireRelay"),
            finalizer: new HarmonyMethod(typeof(CoopSyncFixes), "ReleaseWireReceive"));
        var prefix = IndexedPrefix;
        void InstallBoss(Mob actor)
        {
            var reverse = (IDictionary)MobField("MobToId");
            var list = (IList)MobField("trackedMobs");
            ((IDictionary)MobField("IdToMob"))[43] = actor;
            reverse.Clear(); reverse[actor] = 43;
            list.Clear(); list.Add(actor);
        }
        int failures = 0, strikes = 0;
        foreach (var pair in new[] { (15, 7), (7, 15), (100, 7) })
        {
            SeatOn(peer);
            var replica = Boss(43);
            replica.life = 1; // Even speculative low HP must be corrected by the host.
            var hits = new[] { pair.Item1, pair.Item2 }.Select(damage => prefix + MobWireCodec.BuildMobEventsLine(
                new[] { new NetNode.MobEventUpdate(43, 4, 5, 1, new[] { $"hit2|{++strikes}|{damage}|0|0|0|-|0|0|0|0|0|0" }, BeholderType, 23) }).TrimEnd()).ToArray();
            SeatOn(server);
            var boss = Boss(43);
            InstallBoss(boss);
            hitAcks.Clear(); hitLines.Clear();
            replayCount = 0;
            Deliver(server, hits);
            MobCall("ConsumeIncomingMobHits", server.Net);
            int expected = 100 - pair.Item1;
            SeatOn(peer);
            InstallBoss(replica);
            Deliver(peer, hitLines.Select(line => prefix + line).ToArray());
            MobCall("ConsumeIncomingMobHits", peer.Net);
            Console.WriteLine($"W03 guest->host batch={pair} replays={replayCount} life={boss.life} guest={replica.life} acknowledgements={string.Join(",", hitAcks)}");
            // The first strike starts a charge, so the second one is refused and changes no HP on either seat. HP zero
            // announces nothing: only MOBDIE may end the replica.
            if (replayCount != 1 || boss.life != expected || replica.life != (expected == 0 ? 1 : expected) || !hitAcks.SequenceEqual(new[] {
                $"hitres|2|{strikes - 1}|hit|{pair.Item1}|0|{expected}", $"hitres|2|{strikes}|{(expected == 0 ? "gone" : "none")}|0|0|-" })) failures++;
        }
        Want(failures == 0, "queued hit restored pre-consume HP");
    }
}
