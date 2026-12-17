global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.IO;
global using System.Threading;
using TwinCells.Modes.SharedLoot;

// Real SL5 channels and transaction/fence logic. Only the native hero and the
// physical transport are doubles. No sleeps, synthetic ACKs or grant injection.
public static class B11Paired
{
    sealed class Hero : ILootEffects
    {
        public int Cells, Money = 20;
        public bool CanReserve(string id, ClaimAction action) => action == ClaimAction.PickUp;
        public int? OpeningMoney() => Money;
        public bool ProjectMoney(int bank) { Money = bank; return true; }
        public string GiveCells(int amount, bool flag) { Cells += amount; return "applied"; }
        public LootRecord? Pick(LootRecord grant, LootSpawn spawn)
        {
            Cells += spawn.Value;
            return LootChannel.Transactions.Witness(grant,"applied",cells:spawn.Value);
        }
        public void Release(string id) {}
        public void Consume(string id) {}
    }

    static void Check(bool ok,string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    public static void Run()
    {
        foreach (var mode in new[]{"p1","window"})
        {
            const string coop = "00000000000000000000000000000001";
            var world = new LootWorld(coop,7,new("00000000000000000000000000000002",9,23,42,"floor",1));
            var h = new Hero();
            var g = new Hero();
            var toGuest = new Queue<string>();
            var toHost = new Queue<string>();
            var host = new LootChannel(true,coop,toGuest.Enqueue,(_,_)=>{},_=>{}) { RequireWalletAck=true };
            var guest = new LootChannel(false,coop,toHost.Enqueue,(_,_)=>{},_=>{}) { RequireWalletAck=true };
            var ht = host.InjectTransactions(h,()=>0,true);
            var gt = guest.InjectTransactions(g,()=>0,true);
            var link = new object();
            void Enter() { host.Enter(world,link); guest.Enter(world,link); }
            void Flush() { host.FlushUntil(long.MaxValue); guest.FlushUntil(long.MaxValue); }
            void Settle()
            {
                for (int i=0; i<20; i++)
                {
                    Flush();
                    while (toHost.TryDequeue(out var a)) host.Receive(link,2,a.TrimEnd());
                    while (toGuest.TryDequeue(out var b)) guest.Receive(link,1,b.TrimEnd());
                }
                Check(host.Settled && guest.Settled && !guest.Faulted && !host.Faulted,"SL5 handshake");
            }
            Enter();
            Settle();
            var cell = new LootSpawn(SliceKind.Cell,4,5,1,false,1,null,"-");
            var first = host.Occurrence(host.Author(cell));
            var second = host.Occurrence(host.Author(cell));
            Settle();
            Check(gt.ClientReady(true) && !gt.Request(first,ClaimAction.PickUp) && !gt.Request(second,ClaimAction.PickUp),
                "Ready-first must close guest intake");
            Check(gt.ClientReady(false),"cancel old Ready");
            var trial = new DoorTrial(mode,first,second,Console.WriteLine);
            var client = new DoorTrial(mode,first,second,Console.WriteLine);
            client.Touch(id => gt.Request(id,ClaimAction.PickUp), () => {
                Flush();
                Check(gt.ClientReady(true),"Ready after both real claims");
            });
            Check(toHost.Count==2,"two claims before Ready");
            while (toHost.TryDequeue(out var wire))
            {
                int split = wire.IndexOf('|');
                Check(LootWire.TryRecord(wire.AsSpan(0,split),wire.TrimEnd().AsSpan(split+1),world.Scope,out var row,ht)
                    && row.Op==LootOp.Claim,"compact claim decode");
                if (trial.Hold(row.Id,row.Request,()=>ht.Receive(row,2))) client.WatchDenial(row.Request);
                else ht.Receive(row,2);
            }
            Check(!ht.HostDoor("4:5"),"no transition before effects or ACK");
            Settle();
            if (mode=="p1")
            {
                Check(!ht.HostDoor("4:5"),"no transition before first fence");
                Settle();
                object ReadTx(string name) => typeof(LootChannel.Transactions).GetField(name,
                    System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance).GetValue(gt);
                var local = (Dictionary<string,LootRecord>)ReadTx("local");
                Check((bool)ReadTx("pendingAck") && local.Count==1 && local.ContainsKey(second) &&
                    client.WitnessFence((long)ReadTx("cut"),local[second].Request) && !ht.HostDoor("4:5"),
                    "the guest must really be waiting at a fence with the second claim unpaid");
            }
            Check(trial.Release(true)==(mode=="p1"),"only P1 holds a claim");
            Flush();
            int denied=0;
            foreach (string line in toGuest.Where(l=>l.StartsWith("LOOT_DENY|")))
            {
                Check(LootWire.TryRecord("LOOT_DENY",line.TrimEnd().AsSpan(10),world.Scope,out var r,gt) &&
                    client.Denied(r.Id,r.Request,r.Reason,r.Availability),"expected exact closed/A");
                denied++;
            }
            bool crossed = false;
            if (mode=="p1")
            {
                for (int i=0; i<8 && !crossed; i++) { Settle(); crossed = ht.HostDoor("4:5"); }
            }
            else
            {
                long tick=105;
                bool early=false;
                trial.DriveWindow(100,1000,()=>tick,()=> {
                    Settle();
                    if (!ht.HostDoor("4:5")) return false;
                    if (DoorTrial.TooEarly(100,tick,1000)) { early=true; return false; }
                    return crossed=true;
                },()=>tick++);
                Check(early && tick==125 && DoorTrial.InWindow(100,105,tick,1000),"synthetic clock, real SL5 ACK");
            }
            int expected = mode=="p1" ? 1 : 2;
            Check(crossed && denied==2-expected && h.Cells==expected && g.Cells==expected,"drained door");
            Check(host.Ledger.TryGet(first,out var a) && a.Owner==2 && a.State==LootState.Claimed &&
                host.Ledger.TryGet(second,out var b) && b.State==(denied==1 ? LootState.Available : LootState.Claimed)
                && b.Owner==(denied==1 ? 0 : 2),"issuing ledger");
            Console.WriteLine($"PASS SL5 {mode} Ready-first=0/2 contact-first=2/2 cells={h.Cells}/{g.Cells} closed-A={denied} door=ACK");
            ht.CancelDoor();
            gt.CancelDoor();
            guest.ObserveMoney(6);
            Settle();
            Wallet Read() => new(link,host.Scope,host.Ledger.WalletRevision,host.Ledger.Balance,g.Money);
            var before = Read();
            Check(before.Bank==26 && before.Revision>0,"non-trivial wallet");
            var reconnect = new LinkTrial(before,mode=="window",_=>{});
            void Cut() { guest.Disconnect(); host.Disconnect(); }
            reconnect.Drop(Cut,Cut,()=>{ link=new object(); Enter(); });
            reconnect.Poll(true,true);
            Settle();
            var after = Read();
            Check(reconnect.Compare(after),"new link changed wallet");
            Console.WriteLine($"PASS SL5 link replacement {before.Values} -> {after.Values}");
        }
    }
}
