// The offline PAIR fixture supplies both channels and the VM stand-ins.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using dc.en.loot;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using ModCore.Events.Interfaces.Game;
using TwinCells.Diagnostics;
using TwinCells.Modes.SharedLoot;
using TwinCells.Network;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public static partial class SharedLootFix1
{
    static Action consumeFrame;

    // Keep the real IOnFrameUpdate wrapper. Stand in only for game-side mob work.
    public static bool ConsumeFenceFrame()
    {
        consumeFrame?.Invoke();
        return false;
    }

    static void FenceLoop()
    {
        bool on = Environment.GetEnvironmentVariable("TC_RX_FENCE_LOOP") == "1";
        int failed = 0;
        void Expect(bool ok, string name)
        {
            Console.WriteLine($"LOOP {(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) failed++;
        }

        Me(peer);
        var net = peer.Net;
        var inbox = GetInbox(net);
        var pending = net.LootEffectsPending;
        var drain = (ReceiveDrain)AccessTools.Field(typeof(MainThreadPump),"NetworkDrain").GetValue(null);
        // Use the scheduler's own injected clock, independent of CPU load and game work between drains.
        var clock = typeof(ReceiveDrain).GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(f => f.FieldType == typeof(Func<long>));
        long tick = Stopwatch.GetTimestamp(), ms = Stopwatch.Frequency / 1000;
        clock.SetValue(drain, (Func<long>)(() => tick));
        var stamp = AccessTools.Field(typeof(ModEntry), "_presenceFrameStamp");
        void Next() => stamp.SetValue(null, ModEntry.BootFrame + 1);
        int Early()
        {
            Next();
            using (MainThreadPump.EnterFrame()) return MainThreadPump.ProcessNetworkFrame();
        }
        Stub(typeof(MS), "OnFrameUpdateCore", typeof(SharedLootFix1), nameof(ConsumeFenceFrame));
        IOnFrameUpdate mobs = Blank<MS>();
        void Late(Action consume = null)
        {
            consumeFrame = consume;
            mobs.OnFrameUpdate(1.0 / 60);
            consumeFrame = null;
        }
        // The production window is written on a pool thread. Keep it out of the windows read here.
        AccessTools.Field(typeof(DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics), "_lastFlushTicks").SetValue(null, long.MaxValue / 2);
        AccessTools.Method(typeof(PerfCounters), "Finish")?.Invoke(null, null);
        long window = Stopwatch.GetTimestamp();
        string Perf()
        {
            var lines = new List<string>();
            PerfCounters.TryFlush(lines.Add, "test", window += 6 * Stopwatch.Frequency);
            var row = lines.SingleOrDefault(s => s.Contains(" g=RX_FENCE ")) ?? "";
            if (row.Length != 0) Console.WriteLine(row);
            return row;
        }
        void Clear()
        {
            net.LootEffectsPending = pending;
            while (inbox.TryTake(false, out _)) inbox.Applied();
            inbox.WaitForLootEffect(false, 0);
            Perf();
        }
        // Stale admission generation makes these queue probes side-effect free.
        void Head(string line = "LOOT_READY|probe")
        {
            Want(inbox.AdmitLoot(line, line.Length + 1, line.IndexOf('|'), -1, out _, out _) ==
                ReceiveInbox.Result.Accepted, "probe admission");
        }
        while (Early() != 0) { }
        Perf();
        var flag = AccessTools.Field(typeof(TwinCells.Platform.SwitchTable.Receive), "FenceLoop");
        Expect(flag != null && (bool)flag.GetValue(null) == on, "inner switch");
        Early();
        Head();
        Late();
        Expect(inbox.Count == 1 && Perf() == "", "empty pass cannot arm a retry");
        Clear();

        bool hold = true;
        net.LootEffectsPending = () => hold;
        Head();
        Head();
        Expect(Early() == 0 && inbox.Count == 2, "fenced pass keeps both items");
        hold = false;
        using (MainThreadPump.EnterFrame()) Late();
        Expect(inbox.Count == 2, "no nested drain");
        tick += 16 * ms;
        Late();
        Expect(inbox.Count == (on ? 0 : 2), "same stamp after consumers");
        string row = Perf();
        Expect(row.Contains(" loot=1 exit=0 ") && row.Contains(on ? " extra=1 released=2 " : " extra=0 released=0 "),
            "head kind and released items");
        Head();
        Late();
        Expect(inbox.Count == (on ? 1 : 3), "successful drain disarms");
        Clear();

        int probes = 0;
        net.LootEffectsPending = () => ++probes <= 3;
        Head();
        Early();
        Late();
        Late();
        Expect(inbox.Count == 1 && probes == (on ? 3 : 1), $"two extra rounds maximum probes={probes}");
        Expect(Perf().Contains(on ? " extra=2 released=0 " : " extra=0 released=0 "), "empty retries count");
        Clear();

        foreach (bool spent in new[] { true, false })
        {
            probes = 0;
            net.LootEffectsPending = () => {
                tick += ++probes == 1 ? (spent ? ms : ms * 3 / 4) : ms - ms * 3 / 4;
                return probes == 1;
            };
            Head();
            Head();
            Early();
            Late();
            Expect(inbox.Count == (on && !spent ? 1 : 2), $"shared 1 ms spent={spent}");
            row = Perf();
            Expect(row.Contains(on && !spent ? " extra=1 released=1 " : " extra=0 released=0 ") &&
                (!on || spent || row.Contains("extraMsMax=0.25")), $"retry duration spent={spent}");
            Clear();
        }

        net.LootEffectsPending = () => hold;
        hold = true;
        Head();
        Early();
        Next();
        hold = false;
        Late();
        Expect(inbox.Count == 1, "stale frame");
        Clear();
        net.LootEffectsPending = () => hold;
        hold = true;
        Head();
        Early();
        hold = false;
        Me(server);
        Late();
        Me(peer);
        Expect(inbox.Count == 1 && Perf().Contains(" extra=0 "), "different session");
        Clear();

        hold = true;
        net.LootEffectsPending = () => hold;
        Head();
        Early();
        net.LootEffectsPending = null;
        Late();
        Expect(inbox.Count == 1 && Perf().Contains(" extra=0 "), "retired loot session");
        Clear();

        foreach (string marker in new[] { "LEVEL|fixture", "PDOWN|fixture", "RESTART|begin|1|43|0|0" })
        {
            hold = true;
            net.LootEffectsPending = () => hold;
            Head();
            // The tag length also makes the synthetic world marker inert after dequeue.
            Head(marker);
            Head();
            Early();
            hold = false;
            Late();
            Expect(inbox.Count == (on ? 1 : 3), "stop at " + marker);
            Clear();
        }

        // A critical turn can make progress after a blocked seat. If it spends the
        // full slice the pass ended at the cap, not at the earlier failed probe.
        hold = true;
        net.LootEffectsPending = () => hold;
        // A fresh head is ineligible for B15 catch-up. The synthetic clock
        // advanced during the long simulated hero update, while the real reader
        // clock may not have advanced that far yet.
        var arrival = ReceiveLog.ReaderArrival;
        try
        {
            ReceiveLog.ReaderArrival = Math.Max(tick, Stopwatch.GetTimestamp());
            Head();
        }
        finally { ReceiveLog.ReaderArrival = arrival; }
        Set(drain, "_nextTurn", 1);
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("fixture", () => tick += ms);
        int control = Early();
        hold = false;
        Late();
        Expect(control == 1 && inbox.Count == 1 && Perf() == "", "critical progress is not a fence stop");
        Clear();

        var states = Get<NetNode.PendingQueue<NetNode.MobStateSnapshot>>(net, "_pendingMobStates");
        var hits = Get<NetNode.PendingQueue<NetNode.MobHit>>(net, "_pendingMobHits");
        states.AddBounded(default, 64);
        hits.AddBounded(default, 64);
        Head("LOOT_GRANT|probe");
        Early();
        Want(net.TryConsumeMobStates(out var batch), "state missing");
        NetNode.ReleaseConsumedList(batch);
        Set(inbox, "lootWaitSince", Environment.TickCount64 - 110);
        Late();
        Expect(inbox.Count == 1 && hits.Count == 1, "no timeout shortcut for a pending hit on retry");
        inbox.WaitForLootEffect(false, 0);
        Want(net.TryConsumeMobHits(out var hitBatch), "hit missing");
        Early();
        Late();
        Expect(inbox.Count == 1, "borrowed hit list still fenced");
        NetNode.ReleaseConsumedList(hitBatch);
        Clear();

        // Exercise real claims, grants, duplicate receipts and both inventories.
        var host = Me(server);
        // A reply to an already earned cell is an explicit ordinary-pass
        // prerequisite. Use two gems for the death fence itself.
        for (int i = 0; i < 2; i++)
        {
            var gem = (Gem)HostDrop(SliceKind.Gem);
            PairNativeFixture.Set(gem, 1, "value");
            Init(server.Native, gem);
        }
        for (int i = 0; i < 6; i++) WireTurn();
        var guest = Me(peer);
        foreach (var gem in Living().OfType<Gem>().ToArray()) { gem.pickUp(guest); KillAt(peer,gem); }
        Incoming(server, Outbound(peer));
        var grants = Outbound(server);
        Want(grants.Length == 2 && grants.All(l => l.StartsWith("LOOT_GRANT|")), "two grants");
        Me(peer);
        Hooks.Patch(AccessTools.Method(typeof(NetNode),"TryHandleMobTrafficLineCore"),
            prefix:new HarmonyMethod(typeof(CoopSyncFixes),"ValidateWireReceive"),
            postfix:new HarmonyMethod(typeof(CoopSyncFixes),"PreserveWireRelay"),
            finalizer:new HarmonyMethod(typeof(CoopSyncFixes),"ReleaseWireReceive"));
        string prefix = IndexedPrefix;
        void Kill(int id) => Ingress(peer, prefix + MobWireCodec.BuildMobDieLine(
            new NetNode.MobDie(1,id,4,5,ticket.Generation,"fixture")).TrimEnd());
        Kill(43);
        Kill(44);
        foreach (var grant in grants) Ingress(peer, grant);
        Expect(Early() == 2 && clientCalls == 0 && Money == 0, "no credit before deaths");
        int killed = 0;
        Late(() => {
            if (net.TryConsumeMobDies(out var dies))
            {
                killed = dies.Count;
                NetNode.ReleaseConsumedList(dies);
            }
        });
        Expect(killed == 2 && clientCalls == (on ? 2 : 0), $"two deaths then grants in frame calls={clientCalls}");
        Early();
        var done = Outbound(peer);
        Incoming(server, done);
        var commits = Outbound(server);
        Incoming(peer, commits.Concat(commits).ToArray());
        SettleWallet();
        Me(server);
        int hostMoney = Money;
        Expect(!Living().OfType<Gem>().Any(), "both gems retired on host");
        Me(peer);
        Expect(hostMoney == 2 && Money == hostMoney && !Living().OfType<Gem>().Any() && server.Channel.Ledger.Balance == Money,
            $"wallet host={hostMoney} guest={Money} ledger={server.Channel.Ledger.Balance}");
        Me(server);
        foreach (int x in new[] { 4, 5 })
        {
            var cell = CellAt(x);
            PairNativeFixture.Set(cell, 1, "value");
            Init(server.Native, cell);
        }
        for (int i = 0; i < 6; i++) WireTurn();
        Me(peer);
        var cells = Living().OfType<GenericCell>().ToArray();
        Want(cells.Length == 2, "two published cells");
        foreach (var cell in cells) TouchCell(peer, cell);
        var claims = Outbound(peer);
        Want(claims.Length == 2 && claims.All(l => l.StartsWith("LOOT_CLAIM|")), "two claims");
        Me(server);
        var hostQueue = server.Net.LootInbox(server.Link);
        var hostHits = Get<NetNode.PendingQueue<NetNode.MobHit>>(server.Net, "_pendingMobHits");
        hostHits.AddBounded(default, 64);
        foreach (var claim in claims) Ingress(server, claim);
        Expect(Early() == 0 && hostQueue.Count == 2, "host hit before both cell claims");
        Want(server.Net.TryConsumeMobHits(out hitBatch), "host hit missing");
        NetNode.ReleaseConsumedList(hitBatch);
        Late();
        Expect(hostQueue.Count == (on ? 0 : 2), "host retry uses the peer inbox");
        Early();
        Incoming(peer, Outbound(server));
        Incoming(server, Outbound(peer));
        commits = Outbound(server);
        Incoming(peer, commits.Concat(commits).ToArray());
        SettleWallet();
        Me(server);
        int hostItems = Living().OfType<GenericCell>().Count();
        Me(peer);
        Expect(host.cells == 2 && guest.cells == 2 && hostCalls == 0 && clientCalls == 4 && partners == 2 &&
            hostItems == 0 && !Living().OfType<GenericCell>().Any(),
            $"inventory cells={host.cells}/{guest.cells} pickups={hostCalls}/{clientCalls} partners={partners}");
        Perf();

        // FIX20. A retry can move STATE from the ordered inbox to the typed
        // queue after its consumer. Boot must not take a newer MOVE ahead of it.
        hold = true;
        net.LootEffectsPending = () => hold;
        Head();
        Want(MobWireBinary.TryBuildMobStatesBinary([new NetNode.MobStateSnapshot(
            46,252,168,1,71,100,"hit","","",ticket.Generation,3)],out var repair),"fenced state encoding");
        Ingress(peer, prefix + "MOBSTATE2|" + Convert.ToBase64String(repair!));
        Early();
        hold = false;
        Late();
        net.LootEffectsPending = pending;
        Expect(states.Count == (on ? 1 : 0) && inbox.Count == (on ? 0 : 2), "ordered STATE after fence");
        string Motion(double x, int dir, double time) => MobMoveBinary.TryBuildMovesLine(
            [new NetNode.MobMoveSnapshot(46,x,168,dir,"",ticket.Generation,time,2,1)],ticket.Floor,out var row)
            ? prefix + row!.TrimEnd() : throw new Exception("move encoding");
        Ingress(peer, Motion(254,-1,4));
        Next();
        bool took = net.TryConsumeEarlyMobMoves(out var moves);
        Expect(!took, "Boot cannot overtake the late STATE");
        if (took) NetNode.ReleaseConsumedList(moves);
        Early();
        Want(net.TryConsumeMobStates(out batch), "late STATE missing");
        NetNode.ReleaseConsumedList(batch);
        bool hasMove = net.TryConsumeMobMoves(out moves);
        Expect(hasMove && moves.Count == 1 && moves[0].Time == 4, "MOVE retained for normal consumer");
        if (hasMove) NetNode.ReleaseConsumedList(moves);
        Ingress(peer, Motion(260,1,5));
        Expect(net.TryConsumeEarlyMobMoves(out moves) && moves[0].Time == 5, "early MOVE resumes");
        NetNode.ReleaseConsumedList(moves);
        Perf();

        Kill(45);
        Ingress(peer, "EXITCOMMIT|6|4|5|fixture|next");
        Head();
        Expect(Early() == 1 && inbox.Count == 2, "exit held behind death");
        Want(net.TryConsumeMobDies(out var lastDeath), "missing death");
        NetNode.ReleaseConsumedList(lastDeath);
        Late();
        Expect(inbox.Count == (on ? 1 : 2) && Perf().Contains(" loot=0 exit=1 "), "retry stops at exit commit");
        if (inbox.Count == 2) net.RunOneReceive(false);
        Want(net.TryConsumeExitTransitionCommits(out var exits), "missing exit commit");
        Expect(exits.Count == 1 && inbox.Count == 1, "loot stays behind held exit");
        NetNode.ReleaseConsumedList(exits);
        Early();
        Expect(inbox.Count == 0, "next pass after exit");
        Want(failed == 0, $"fence loop failures={failed}");
    }
}
