using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootWireTests
{
    private const string Coop = "00000000000000000000000000000001";
    private static LootWorld World(int level = 1, long generation = 0) =>
        new(Coop, generation, new CsfLootEpoch("00000000000000000000000000000002", level, level, 42, "fixture", 123));
    private static LootSpawn Gold(int n) => new(SliceKind.Gold, 4, 5, n, false, 1, null, "-");

    public static void TestWorldKeyAndOccurrenceProperties(TestContext ctx)
    {
        var ids = new HashSet<string>();
        var keys = new HashSet<string>();
        var link = new object();
        for (int generation = 0; generation < 5; generation++)
            for (int room = 1; room <= 12; room++)
            {
                var world = World(room, generation);
                Need(world.Valid && world.Key == World(room, generation).Key && keys.Add(world.Key));
                Need(world.Scope != (world with { Coop = world.Ticket.Run }).Scope);
                Need(world.Key != (world with { Ticket = world.Ticket with { Floor = 43 } }).Key);
                var host = new LootChannel(true, Coop, _ => { }, (_,_) => throw new Exception(), _ => { });
                host.Enter(world, link);
                for (int n = 1; n <= 24; n++)
                {
                    Need(host.Author(Gold(8)) == n && ids.Add(world.Scope + ":" + n));
                    host.Enter(world, link);
                }
            }
        ctx.Note($"distinct keys={keys.Count} ids={ids.Count} repeated same-location, same-value drops");
    }

    public static void TestCutReplayAndReconnect(TestContext ctx)
    {
        var sent = new List<string>();
        var applied = new List<string>();
        var host = new LootChannel(true, Coop, sent.Add, (_,_) => throw new Exception(), _ => { });
        var client = new LootChannel(false, Coop, _ => { }, (id, _) => applied.Add(id), _ => { });
        var link = new object();
        var w = World();
        host.Enter(w, link);
        host.Flush(); sent.Clear(); // host world-ready invitation
        client.Enter(w, link);
        for (int i = 0; i < 420; i++) host.Author(Gold(i));
        host.Retire(2);
        host.Receive(link, 1, "LOOT_READY|" + w.Scope);
        host.Flush(); Need(sent.Count == 0);
        host.Receive(link, 2, "LOOT_READY|" + w.Scope);
        host.Author(Gold(999)); // delta must follow the cut
        host.Receive(link, 2, "LOOT_READY|" + w.Scope);
        void Deliver()
        {
            do {
                sent.Clear(); host.Flush();
                Need(sent.Count <= LootWire.SendsPerFrame);
                foreach (string line in sent) client.Receive(link, 1, line);
            } while (sent.Count != 0);
        }
        Deliver();
        Need(applied.Count == 420 && applied.Distinct().Count() == 420);
        Need(applied[^1] == w.Scope + ":421" && !applied.Contains(w.Scope + ":2"));
        host.Receive(link, 2, "LOOT_READY|" + w.Scope); host.Flush();
        Need(host.SnapshotReceipts == 1 && sent.Count == 0 && !client.Faulted);
        object old = link; link = new object();
        host.Disconnect(); client.Disconnect(); host.Enter(w, link); client.Enter(w, link);
        host.Receive(old, 2, "LOOT_READY|" + w.Scope);
        host.Receive(link, 2, "LOOT_READY|" + w.Scope); Deliver();
        Need(host.SnapshotReceipts == 2 && applied.Count == 420 && !client.Faulted);
        var next = World(1,1);
        host.Enter(next, link); client.Enter(next, link);
        client.Receive(link, 1, "LOOT_SPAWN|" + w.Scope + ":422|" + Gold(1).Encode());
        host.Author(Gold(22)); host.Receive(link, 2, "LOOT_READY|" + next.Scope); Deliver();
        Need(applied.Count == 421 && applied[^1] == next.Scope + ":1");
    }

    public static void TestOutboxOverflowTurnsBothPeersOff(TestContext ctx)
    {
        var link = new object(); var w = World();
        var sent = new List<string>(); int deliveries = 0;
        var client = new LootChannel(false, Coop, _ => { }, (_,_) => deliveries++, _ => { });
        var host = new LootChannel(true, Coop, sent.Add, (_,_) => { }, _ => { });
        client.Enter(w, link); host.Enter(w, link); host.Flush(); sent.Clear();
        host.Receive(link, 2, "LOOT_READY|" + w.Scope);
        for (int i = 0; i < 256; i++) host.Author(Gold(1));
        Need(!host.Faulted);
        host.Author(Gold(2)); host.Flush();
        Need(host.Faulted && sent.SequenceEqual(new[]{"LOOT_OFF|" + Coop}));
        client.Receive(link, 1, sent[0]); Need(client.Faulted);
        host.Flush(); Need(sent.Count == 1 && deliveries == 0);
        var inbox = new TwinCells.Network.ReceiveInbox();
        Need(inbox.Admit("INTERDOOR|still-open",0,null,0,false,false,out _,out _) == TwinCells.Network.ReceiveInbox.Result.Accepted);
    }

    public static void TestWireBoundsAndCategoryTable(TestContext ctx)
    {
        Need(LootWire.Fits(new string('a',8191),new string('b',7680)));
        Need(!LootWire.Fits(new string('a',8192),"") && !LootWire.Fits("x",new string('я',3841)));
        Need(!LootWire.Fits("LOOT_SPAWN|bad\nline","") && !LootWire.Fits("x\0",""));
        foreach (var k in Enum.GetValues<SliceKind>())
        {
            Need(LootWire.Ported(k,false,false) == (k != SliceKind.Other));
            Need(!LootWire.Ported(k,true,false) && !LootWire.Ported(k,false,true));
        }
        foreach (var s in new[]{ Gold(10), Gold(1) with { Kind = SliceKind.Cell, Flag = true, Scale = 1.5, Color = -1 },
            Gold(7) with { Kind = SliceKind.Gem }, Gold(0) with { Kind = SliceKind.Equipment, Item = "AQ==" } })
            Need(s.Valid && LootSpawn.TryRead(s.Encode(),out var round) && s == round);
        foreach (string bad in new[]{"0|0|0|0|1|1|-|-","4|0|0|5|0|NaN|-|-","3|999999|0|1|1|1|-|-","1|0|0|0|0|1|-|!"})
            Need(!LootSpawn.TryRead(bad,out _));
        Need(LootWire.IsItem(Convert.ToBase64String(new byte[4096])) && !LootWire.IsItem(Convert.ToBase64String(new byte[4097])));
    }

    public static void TestClaimCapacityPerPlayerAndReplay(TestContext ctx)
    {
        var sender = new LootClaimWindow();
        var ledger = new LootLedger(Coop);
        Need(ledger.BeginWorld(1));
        var entries = new List<LootLedger.Entry>();
        for (int i=0; i<18; i++) { Need(ledger.TrySpawn("src"+i,LootKind.Gold,new string('a',64),out var e)); entries.Add(e); }
        for (int i=0; i<16; i++)
        {
            Need(sender.TryOpen(entries[i].Id));
            Need(ledger.TryReserve("r"+i,entries[i].Id,1,1,ClaimAction.PickUp,0,1,out _));
        }
        Need(!sender.TryOpen(entries[16].Id) && !ledger.TryReserve("r16",entries[16].Id,1,1,ClaimAction.PickUp,0,2,out _));
        Need(ledger.TryReserve("r0",entries[0].Id,1,1,ClaimAction.PickUp,0,2,out var prev));
        Need(ledger.TryReserve("p2",entries[17].Id,2,1,ClaimAction.PickUp,0,2,out _));
        Need(ledger.MarkNativeStarted(entries[0].Id, prev.Lease));
        Need(ledger.Commit(entries[0].Id,prev.Lease,0,out _) && sender.Settle(entries[0].Id));
        Need(sender.TryOpen(entries[16].Id) && ledger.TryReserve("r16",entries[16].Id,1,1,ClaimAction.PickUp,0,3,out _));
    }

    public static void TestSettledWorldIdleWindow(TestContext ctx)
    {
        var world = World();
        var link = new object();
        var toHost = new Queue<string>();
        var toClient = new Queue<string>();
        var host = new LootChannel(true, Coop, toClient.Enqueue, (_, _) => throw new Exception(), _ => { });
        var client = new LootChannel(false, Coop, toHost.Enqueue, (_, _) => { }, _ => { });
        host.Enter(world, link);
        client.Enter(world, link);
        for (int i = 0; i < 4; i++)
        {
            host.Flush(); client.Flush();
            while (toHost.TryDequeue(out var a)) host.Receive(link, 2, a);
            while (toClient.TryDequeue(out var b)) client.Receive(link, 1, b);
        }
        Need(host.SnapshotReceipts == 1 && !host.Faulted && !client.Faulted);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int frames = 0;
        while (watch.ElapsedMilliseconds < 15000)
        {
            host.Flush(); client.Flush(); frames++;
            System.Threading.Thread.Sleep(15);
        }
        Need(toHost.Count == 0 && toClient.Count == 0);
        ctx.Note($"active settled idle={watch.ElapsedMilliseconds} ms frames={frames} host lines=0 client lines=0");
    }

    public static void TestModeOffHotTagsAllocateZero(TestContext ctx)
    {
        string[] hot = ["HEADANIM|2|Idle", "MOBMOVE|1|2", "MOBEPOCH|epoch|MOBMOVE|1", "LEVEL|2|X", "2|10|20", "CHAT|2|Hi"];
        void Probe(int loops)
        {
            for (int i = 0; i < loops; i++)
                foreach (string line in hot) if (LootWire.Family(line)) throw new Exception(line);
        }
        Probe(20000);
        long start = GC.GetAllocatedBytesForCurrentThread(); Probe(100000);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Need(bytes == 0); ctx.Note($"mode-off hot classifier {hot.Length * 100000} calls allocated={bytes} B");
    }
}
