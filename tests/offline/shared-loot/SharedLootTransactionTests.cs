using System;
using System.Collections.Generic;
using System.Linq;
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootTransactionTests
{
    const string Run="00000000000000000000000000000002", Coop="00000000000000000000000000000001";
    static readonly string Scope=new LootWorld(Coop,7,new(Run,9,23,42,"floor",1)).Scope;
    static readonly string Id=Scope+":1", Lease=Run+":L1";
    static bool Read(string line,out LootRecord record)
    {
        int split=line.IndexOf('|');
        return LootWire.TryRecord(line.AsSpan(0,split),line.AsSpan(split+1),Scope,out record);
    }

    public static void TestCandidateGrammarAndStrictBounds(TestContext ctx)
    {
        var cell = new LootSpawn(SliceKind.Cell,4,5,17,true,1.5,23,"-");
        var coin = new LootSpawn(SliceKind.Gold,4,5,10,false,1,null,"-");
        var rows = new LootRecord[]{
            new(LootOp.Spawn,Id,Revision:3,Offer:"p:1:0",Spawn:cell),
            new(LootOp.Claim,Id,"p:1",Revision:1,Action:ClaimAction.Recycle),
            new(LootOp.Grant,Id,"p:1",Lease,2,Recipient:2,Action:ClaimAction.Recycle),
            new(LootOp.Done,Id,"p:1",Lease,Outcome:"applied",Children:2),
            new(LootOp.Commit,Id,"p:1",Lease,3,7,2,ClaimAction.Recycle),
            new(LootOp.Deny,Id,"h:1",Revision:2,Order:8,Reason:"busy",Availability:"R"),
            new(LootOp.Applied,Id,"p:1",Lease,Part:"child:1",Outcome:"applied"),
            new(LootOp.Quarantine,Id,"p:1",Lease,3,9,Part:"pickup",Reason:"timeout"),
            new(LootOp.Retire,Id,Revision:2,Reason:"lost"),
            new(LootOp.Offer,Scope,Offer:"p:1:1",Parent:"p:1~"+Lease,Ordinal:1,Spawn:coin)
        };
        foreach (var row in rows)
        {
            string line=row.Encode();
            Need(Read(line,out var parsed)&&parsed==row,line);
            Need(!Read(line+"|extra",out _)&&!Read(line+"\n",out _),"trailing fields "+row.Op);
            Need(!Read(line.Replace(Scope,Scope+"0",StringComparison.Ordinal),out _),"foreign scope "+row.Op);
        }
        foreach(string broken in new[]{rows[1].Encode().Replace("|1|R","|0|R"),rows[1].Encode().Replace("|R","|Buy"),
            rows[2].Encode().Replace(":L1",":L0"),rows[3].Encode().Replace("|2","|65"),rows[4].Encode().Replace("|3|","|9223372036854775808|"),
            rows[9].Encode().Replace("p:1:1","p:2:1"),rows[9].Encode().Replace("p:1:1","p:1:0"),
            "LOOT_SPAWN|"+Id+"|1|-|2|0|0|1|0|1|-|-|C1Q0"})
            Need(!Read(broken,out _),broken);
        Need(LootWire.Fits(new string('x',8191),new string('x',7680)) &&
            !LootWire.Fits(new string('x',8192),"") && !LootWire.Fits("LOOT_DONE",new string('é',3841)));
        Need(!Read("LOOT_OFFER|"+Scope+"|"+new string('x',7681),out _));
    }

    sealed class RemotePickerEffects : ILootEffects
    {
        public int Consumed, Opening, OpeningReads, Money, Captures;
        public bool Busy, HoldProjection;
        public bool WaitingThrough(long boundary) => Busy;
        public string FreezeHero(Guid cut) { Captures++; return new string('a',64); }
        public int? OpeningMoney() { OpeningReads++; return Opening; }
        public bool ProjectMoney(int bank) { if (HoldProjection) return false; Money=bank; return true; }
        public bool CanReserve(string id,ClaimAction action)=>action==ClaimAction.PickUp;
        public LootRecord? Pick(LootRecord grant,LootSpawn spawn)=>throw new Exception("peer grant ran on host");
        public string GiveCells(int amount,bool disableStats)=>throw new Exception("wrong reward kind");
        public void Release(string id){}
        public void Consume(string id)=>Consumed++;
    }

    sealed class BurstEffects : ILootEffects
    {
        public readonly List<int> Picks = new();
        public int Awarded, Released;
        public bool Busy;
        public bool WaitingThrough(long boundary) => Busy;
        public bool CanReserve(string id, ClaimAction action) => true;
        public LootRecord? Pick(LootRecord grant, LootSpawn spawn)
        {
            Picks.Add(spawn.X);
            return LootChannel.Transactions.Witness(grant, "applied", cells:spawn.Value);
        }
        public string GiveCells(int amount, bool disableStats) { Awarded += amount; return "applied"; }
        public void Release(string id) => Released++;
        public void Consume(string id) { }
    }

    public static void TestLootFrameBudgetAndProbeReceipts(TestContext ctx)
    {
        foreach (bool probe in new[] { false, true })
        {
            var world = new LootWorld(Coop,7,new(Run,9,23,42,"floor",1));
            var host = new BurstEffects();
            var guest = new BurstEffects();
            var a = new Queue<string>();
            var b = new Queue<string>();
            var log = new List<string>();
            var h = new LootChannel(true,Coop,a.Enqueue,(_,_)=>{},log.Add) { TracePickups=probe };
            var g = new LootChannel(false,Coop,b.Enqueue,(_,_)=>{},log.Add) { TracePickups=probe };
            var th = h.InjectTransactions(host,()=>0,true);
            var tg = g.InjectTransactions(guest,()=>0,true);
            object link = new();
            void Drain()
            {
                for (int i=0;i<16;i++)
                {
                    h.FlushUntil(long.MaxValue);
                    g.FlushUntil(long.MaxValue);
                    while (b.TryDequeue(out var reply)) h.Receive(link,2,reply.TrimEnd('\n'));
                    while (a.TryDequeue(out var row)) g.Receive(link,1,row.TrimEnd('\n'));
                }
                Need(h.Settled && g.Settled && !h.Faulted && !g.Faulted, "both settled");
            }
            h.Enter(world,link);
            g.Enter(world,link);
            for (int i=1;i<=12;i++) Need(h.Author(new(SliceKind.Cell,i,2,1,false,1,null,"-"))==i);
            Drain();
            for (int i=1;i<=8;i++) Need(th.Request(h.Occurrence(i),ClaimAction.PickUp));
            host.Busy = true;
            h.FlushUntil(0);
            Need(host.Picks.Count==0, "earlier effects block even first claim");
            host.Busy = false;
            for (int i=1;i<=8;i++)
            {
                h.FlushUntil(0);
                Need(host.Picks.SequenceEqual(Enumerable.Range(1,i)), "expired flush must advance one in FIFO order");
                if (i<8) Need(h.NeedsFrame, "queued pickups require another frame");
            }
            Drain();
            Need(guest.Awarded==8 && guest.Picks.Count==0, "all eight awarded once");
            foreach (string prefix in new[]{"author id=", "materialized id=", "picked id="})
                Need(log.Count(x=>x.StartsWith(prefix,StringComparison.Ordinal))==(probe ? (prefix=="picked id=" ? 16 : 12) : 0), prefix);

            // A later peer claim cannot pass a deferred local intent on receive.
            Need(th.Request(h.Occurrence(9),ClaimAction.PickUp) && th.Request(h.Occurrence(10),ClaimAction.PickUp));
            h.FlushUntil(0);
            Need(tg.Request(h.Occurrence(10),ClaimAction.PickUp));
            g.FlushUntil(long.MaxValue);
            Drain();
            Need(host.Picks.Count==10 && guest.Picks.Count==0 && guest.Awarded==10, "host before later claim");

            // Lost grant. Replay the claim, then duplicate the late grant and DONE.
            Need(tg.Request(h.Occurrence(11),ClaimAction.PickUp));
            g.FlushUntil(long.MaxValue);
            string claim = b.Dequeue().TrimEnd('\n');
            h.Receive(link,2,claim);
            h.FlushUntil(long.MaxValue);
            string grant = a.Dequeue().TrimEnd('\n');
            h.Receive(link,2,claim);
            h.FlushUntil(long.MaxValue);
            Need(a.Dequeue().TrimEnd('\n')==grant);
            g.Receive(link,1,grant);
            g.Receive(link,1,grant);
            Drain();
            Need(guest.Picks.SequenceEqual(new[]{11}) && host.Awarded==1, "retry never pays twice");
            Need(th.Request(h.Occurrence(12),ClaimAction.PickUp));
            var old = link;
            h.Disconnect();
            g.Disconnect();
            link = new object();
            var next = world with { Ticket=world.Ticket with { Floor=43 } };
            h.Enter(next,link);
            g.Enter(next,link);
            Drain();
            g.Receive(old,1,grant);
            h.Receive(link,2,claim);
            Drain();
            Need(host.Picks.Count==10 && guest.Picks.Count==1 && host.Released>0 &&
                host.Awarded==1 && guest.Awarded==10, "cut discards pending intent and rejects old floor and link");

            // A whole outstanding window can span more than one normal send batch.
            for (int i=1;i<=16;i++) Need(h.Author(new(SliceKind.Cell,i,2,1,false,1,null,"-"))==i);
            Drain();
            for (int i=1;i<=16;i++) Need(th.Request(h.Occurrence(i),ClaimAction.PickUp));
            h.FlushUntil(0);
            Need(tg.Request(h.Occurrence(16),ClaimAction.PickUp));
            g.FlushUntil(long.MaxValue);
            h.Receive(link,2,b.Dequeue().TrimEnd('\n'));
            Drain();
            Need(host.Picks.Skip(10).SequenceEqual(Enumerable.Range(1,16)) &&
                guest.Picks.Count==1 && guest.Awarded==26, "no overtaking beyond the first batch");
        }
    }

    public static void TestLootSaveFenceAndOpeningAck(TestContext ctx)
    {
        long clock=0;
        var world=new LootWorld(Coop,7,new(Run,9,23,42,"floor",1));
        var h=new RemotePickerEffects {Opening=70};
        var c=new RemotePickerEffects {Opening=211,HoldProjection=true};
        var a=new List<string>(); var b=new List<string>();
        var host=new LootChannel(true,Coop,a.Add,(_,_)=>{},_=>{}) {RequireWalletAck=true};
        var peer=new LootChannel(false,Coop,b.Add,(_,_)=>{},_=>{}) {RequireWalletAck=true};
        var sender=host.InjectTransactions(h,()=>clock);
        var receiver=peer.InjectTransactions(c,()=>clock);
        var link=new object();
        host.Enter(world,link); peer.Enter(world,link);
        bool Poll() => sender.PollSave(out _,out _,out _);
        void Forward()
        {
            host.FlushUntil(long.MaxValue);
            foreach(var r in a) peer.Receive(link,1,r);
            a.Clear();
        }
        void Back()
        {
            peer.FlushUntil(long.MaxValue);
            foreach(var r in b) host.Receive(link,2,r);
            b.Clear();
        }
        Back(); Forward(); Back();
        Need(!host.Settled && !peer.Settled && !Poll(),"opening projection blocked");
        c.HoldProjection=false;
        peer.FlushUntil(long.MaxValue);
        Need(peer.Settled && !host.Settled && c.Money==70 && b.Single().EndsWith("|open|0.0"));
        Back();
        Need(host.Settled && host.Ledger!.WalletRevision==0,"opening acknowledgement");
        h.Busy=true;
        Need(!Poll() && sender.Saving && host.IdleSender,"older gameplay effect");
        h.Busy=false;
        Need(!Poll() && !Poll());
        host.FlushUntil(long.MaxValue);
        Need(a.Count==1 && a[0].Contains("|save|"),"coalesce");
        c.Busy=true;
        Forward(); Back();
        Need(c.Captures==0 && !Poll(),"client still busy");
        c.Busy=false;
        peer.ObserveMoney(3);
        Back(); Forward();
        Need(!Poll() && c.Captures==0,"pre-ack money must reseal");
        Forward();
        peer.FlushUntil(long.MaxValue);
        string stale=b.Single();
        Need(c.Captures==1 && stale.Contains("|saved|"));
        host.Receive(link,2,stale[..^1]+"!");
        Need(!Poll(),"bad proof");
        Back();
        Need(sender.PollSave(out var id,out var proof,out var bank) && bank==73 &&
            proof==new string('a',64) && sender.StillFrozen(id),"confirmed watermark");
        host.ObserveMoney(-3);
        Need(!sender.StillFrozen(id),"invalidated after host change");
        Forward(); Need(!Poll()); Forward();
        host.Receive(link,2,stale);
        Need(!Poll(),"late previous save");
        Back();
        Need(sender.PollSave(out var next,out _,out bank) && bank==70 && id!=next && c.Captures==2);
        sender.ReleaseSave(); Forward();
        Need(!receiver.Saving && !sender.Saving,"resume");
        Need(host.Author(new(SliceKind.Gold,4,5,11,false,1,null,"-"))==1);
        Forward();
        host.Receive(link,2,new LootRecord(LootOp.Claim,Id,"p:1",Revision:1).Encode());
        host.FlushUntil(long.MaxValue);
        Need(a.Single().StartsWith("LOOT_GRANT|") && !Poll() && host.IdleSender,"lease pending");
        clock=LootLedger.LeaseDurationMs+1;
        a.Clear(); host.FlushUntil(long.MaxValue);
        Need(a.Any(r=>r.StartsWith("LOOT_QUARANTINE|")) && h.Consumed==1 && sender.SaveExpired);
        sender.ReleaseSave();
        Need(!Poll() && !host.IdleSender,"new request after lease retirement");
    }

    public static void TestWalletReceiveBudgetAndFifo(TestContext ctx)
    {
        var link=new object();
        var effects=new RemotePickerEffects {Opening=8};
        var sent=new List<string>();
        var host=new LootChannel(true,Coop,sent.Add,(_,_)=>{},_=>{});
        host.InjectTransactions(effects,()=>0);
        host.Enter(new(Coop,7,new(Run,9,23,42,"floor",1)),link);
        host.Receive(link,2,"LOOT_READY|"+Scope);
        host.FlushUntil(long.MaxValue);
        sent.Clear();
        var coin=new LootSpawn(SliceKind.Gold,4,5,10,false,1,null,"-");
        for(int i=0;i<LootWire.SendsPerFrame;i++) Need(host.Author(coin)>0);
        host.FlushUntil(long.MaxValue);
        host.Receive(link,2,"LOOT_GAIN|"+Scope+"|10");
        host.FinishReceive();
        Need(effects.Money==10 && sent.Count==LootWire.SendsPerFrame && host.NeedsFrame,"ninth send or late HUD");
        sent.Clear();
        host.FlushUntil(long.MaxValue);
        Need(sent.Single().EndsWith("|1|10|8|10|0|0"),"wallet lost at capacity");
        sent.Clear();
        Need(host.Author(coin)>0);
        host.Receive(link,2,"LOOT_SPEND|"+Scope+"|1|3");
        host.FinishReceive();
        Need(effects.Money==7 && sent.Count==0,"jumped the FIFO");
        host.FlushUntil(long.MaxValue);
        Need(sent.Count==2 && sent[0].StartsWith("LOOT_SPAWN|") && sent[1].EndsWith("|2|7|8|10|0|1"));
        sent.Clear();
        effects.HoldProjection=true;
        host.Receive(link,2,"LOOT_GAIN|"+Scope+"|11");
        host.FinishReceive();
        Need(effects.Money==7 && sent.Count==0 && host.NeedsFrame,"published without a live hero");
        effects.HoldProjection=false;
        host.FlushUntil(long.MaxValue);
        host.FinishReceive();
        Need(effects.Money==8 && sent.Single().EndsWith("|3|8|8|11|0|1"),"retry or duplicate");
    }

    public static void TestWalletDebitGapAndPhysicalRelink(TestContext ctx)
    {
        var world=new LootWorld(Coop,7,new(Run,9,23,42,"floor",1));
        var effects=new RemotePickerEffects {Opening=8};
        var sent=new List<string>();
        var host=new LootChannel(true,Coop,sent.Add,(_,_)=>{},_=>{});
        host.InjectTransactions(effects,()=>0);
        var oldLink=new object();
        var newLink=new object();
        void Open(object link)
        {
            host.Enter(world,link);
            host.Receive(link,2,"LOOT_READY|"+Scope);
            host.FlushUntil(long.MaxValue);
        }
        void Report(object link,int seat,string fields) => host.Receive(link,seat,fields.Replace("@",Scope));
        string Latest(string fields) => "LOOT_WALLET|"+Scope+"|"+fields;
        Open(oldLink);
        Need(sent.Contains(Latest("0|8|8|8|0|0")) && effects.OpeningReads==1);
        sent.Clear();
        Report(oldLink,1,"LOOT_SPEND|@|1|6");
        Report(oldLink,2,"LOOT_SPEND|@|1|0");
        Report(oldLink,2,"LOOT_GAIN|@|9223372036854775808");
        Report(oldLink,2,"LOOT_SPEND|@|2|6");
        host.FlushUntil(long.MaxValue);
        Need(sent.SequenceEqual(new[]{Latest("0|8|8|8|0|0")}),"gap must request unchanged absolute wallet");
        Report(oldLink,2,"LOOT_SPEND|@|1|6");
        Report(oldLink,2,"LOOT_SPEND|@|2|6");
        Report(oldLink,2,"LOOT_SPEND|@|2|6");
        host.FlushUntil(long.MaxValue);
        Need(sent[^1]==Latest("2|0|8|8|0|2") && effects.Money==0,"clamp acknowledged exactly once");
        host.Disconnect();
        Open(newLink);
        Need(effects.OpeningReads==1 && sent[^1]==Latest("2|0|8|8|0|2"));
        Report(oldLink,2,"LOOT_GAIN|@|67");
        Report(newLink,3,"LOOT_GAIN|@|11");
        host.FlushUntil(long.MaxValue);
        Need(sent[^1]==Latest("3|3|8|11|0|2") && effects.Money==3,"retired physical link accepted");
        var bank=host.Ledger!;
        Report(newLink,3,"LOOT_GAIN|@|9223372036854775807");
        Need(host.Faulted && bank.Balance==3 && bank.CreditCursor(2)==11 && bank.WalletRevision==3,"overflow advanced state");
    }

    public static void TestWalletRebasesEarlyReportsAndRepairsDrift(TestContext ctx)
    {
        var world=new LootWorld(Coop,7,new(Run,9,23,42,"floor",1));
        var effects=new RemotePickerEffects {Opening=73,Money=73};
        var sent=new List<string>();
        var peer=new LootChannel(false,Coop,sent.Add,(_,_)=>{},_=>{});
        peer.InjectTransactions(effects,()=>0);
        var link=new object();
        void Receive(string record) => peer.Receive(link,1,record.Replace("@",Scope));
        void DeliverWallet(string fields) => Receive("LOOT_WALLET|@|"+fields);
        peer.Enter(world,link);
        peer.ObserveMoney(4); peer.ObserveMoney(1); peer.ObserveMoney(-2); peer.ObserveMoney(3);
        Receive("LOOT_OPEN|@|0"); Receive("LOOT_END|@");
        peer.FlushUntil(long.MaxValue); sent.Clear();
        Need(!peer.Settled && effects.OpeningReads==0);
        DeliverWallet("0|8|8|8|0"); DeliverWallet("0|-1|8|8|0|0");
        DeliverWallet("0|"+new string('0',7700)+"8|8|8|0|0");
        peer.Receive(link,2,"LOOT_WALLET|"+Scope+"|0|67|67|67|0|0");
        Need(!peer.Settled && effects.Money==73,"invalid or peer-sourced opening");
        DeliverWallet("0|8|8|8|0|0");
        peer.FlushUntil(long.MaxValue);
        string[] reports={"LOOT_GAIN|"+Scope+"|13","LOOT_SPEND|"+Scope+"|1|2","LOOT_GAIN|"+Scope+"|16"};
        // The opening balance is 8. The reports the host has not seen yet (+5, -2, +3) stay on the guest's counter (audit 2, C24).
        Need(sent.SequenceEqual(reports) && peer.Settled && effects.Money==14,"unconfirmed reports left the counter");
        sent.Clear();
        DeliverWallet("1|13|8|13|0|0");
        peer.FlushUntil(long.MaxValue);
        Need(sent.SequenceEqual(reports.Skip(1)),"lost order of surviving debit and gain");
        Need(effects.Money==14,"a partial confirmation moved the counter");
        DeliverWallet("3|14|8|16|0|1");
        effects.Money=91;
        DeliverWallet("1|13|8|13|0|0");
        Need(effects.Money==91,"stale revision repaired drift");
        DeliverWallet("3|14|8|16|0|1");
        Need(effects.Money==14);
        DeliverWallet("3|15|8|16|0|1");
        Need(peer.Faulted && effects.Money==14,"conflicting balance projected");
    }

    public static void TestCommitWalletEnvelopeAndReplay(TestContext ctx)
    {
        var world=new LootWorld(Coop,7,new(Run,9,23,42,"floor",1));
        var effects=new RemotePickerEffects();
        int removed=0;
        var peer=new LootChannel(false,Coop,_=>{},(_,_)=>{},_=>{}) { Despawn=_=>removed++ };
        peer.InjectTransactions(effects,()=>0,frameRecords:true);
        var link=new object();
        peer.Enter(world,link);
        void Receive(string line) => peer.Receive(link,1,line);
        Receive("LOOT_OPEN|"+Scope+"|0"); Receive("LOOT_END|"+Scope);
        Receive("LOOT_WALLET|"+Scope+"|0|8|8|8|0|0");
        var gold=new LootSpawn(SliceKind.Gold,4,5,7,false,1,null,"-");
        Receive(new LootRecord(LootOp.Spawn,Id,Revision:1,Spawn:gold).Encode());
        var packed=LootWire.PackScope(Scope)!;
        string terminal=new LootRecord(LootOp.Commit,Id,"h:1",Lease,3,1,1,Credit:7).Encode("\n",packed+":1");
        var wallet=new LootWallet(1,15,8,8,0,0);
        foreach (var snapshot in new[]{wallet,new LootWallet(2,12,8,8,1,0),new LootWallet(3,14,9,13,1,2)})
        foreach (bool folded in new[]{false,true})
        {
            var suffix=new LootWalletSuffix(packed,snapshot,folded);
            byte[] buffer=new byte[terminal.Length+suffix.Capacity];
            int prefix=System.Text.Encoding.UTF8.GetBytes(folded ? terminal[..^1] : terminal,buffer);
            int length=prefix+suffix.Write(buffer.AsSpan(prefix));
            Need(System.Text.Encoding.UTF8.GetString(buffer,0,length)==suffix.AppendTo(terminal),"TCP and Steam encodings differ");
        }
        string line=new LootWalletSuffix(packed,wallet,true).AppendTo(terminal).TrimEnd('\n');
        peer.Receive(new object(),1,line);
        Receive(line.Replace(packed,LootWire.PackScope((world with {Restart=8}).Scope)));
        Receive(line.Replace("!1:15","!01:15")); Receive(line+"|0"); Receive(line.Replace(":15:8",":15:8:0"));
        Receive(line.Replace("h:1", "invalid")); Receive(line+"\0");
        Need(effects.Money==8 && removed==0 && !peer.Faulted,"malformed or foreign compound applied");
        Receive(line); Receive(line);
        Need(effects.Money==15 && removed==1 && peer.Settled,"duplicate terminal consumed twice");
        Receive(new LootWalletSuffix(packed,new LootWallet(2,12,8,8,1,0),true).AppendTo(terminal).TrimEnd('\n'));
        Receive(line);
        Need(effects.Money==12 && removed==1 && !peer.Faulted,"old compound rewound the bank");
    }

    public static void TestWalletBurstWithPartialAcknowledgements(TestContext ctx)
    {
        var world=new LootWorld(Coop,7,new(Run,9,23,42,"floor",1));
        var hostWire=new List<string>(); var clientWire=new List<string>();
        var h=new RemotePickerEffects(); var c=new RemotePickerEffects();
        var host=new LootChannel(true,Coop,hostWire.Add,(_,_)=>{},_=>{});
        var peer=new LootChannel(false,Coop,clientWire.Add,(_,_)=>{},_=>{});
        host.InjectTransactions(h,()=>0); peer.InjectTransactions(c,()=>0);
        var link=new object();
        host.Enter(world,link); peer.Enter(world,link);
        void Frame()
        {
            peer.FlushUntil(long.MaxValue);
            Need(clientWire.Count<=LootWire.SendsPerFrame);
            foreach(string record in clientWire) host.Receive(link,2,record);
            clientWire.Clear();
            host.FlushUntil(long.MaxValue);
            Need(hostWire.Count<=LootWire.SendsPerFrame);
            foreach(string record in hostWire) peer.Receive(link,1,record);
            hostWire.Clear();
        }
        for(int i=0;i<4;i++) Frame();
        Need(host.Settled && peer.Settled);
        for(int i=0;i<120;i++){peer.ObserveMoney(3);peer.ObserveMoney(-2);}
        for(int i=0;i<64;i++) Frame();
        Need(!host.Faulted && !peer.Faulted && host.Ledger!.WalletRevision==240 &&
            host.Ledger.Balance==120 && host.Ledger.CreditCursor(2)==360 && c.Money==120 && !peer.NeedsFrame,
            "partial wallet acknowledgements overflowed or replayed a valid 240-report burst");
    }

    public static void TestCompactClaimIdentityAndEquipmentBound(TestContext ctx)
    {
        string compact = LootWire.PackScope(Scope)!;
        Need(LootWire.ExpandScope(compact) == Scope);
        var claim = new LootRecord(LootOp.Grant, Id, "p:14", Lease, 2, Recipient:2);
        string wire = claim.Encode("",compact+":1");
        Need(wire.Contains("|:L1|") && Read(wire,out var same) && same == claim);
        Need(!Read(wire.Replace(compact, compact+"0", StringComparison.Ordinal),out _));
        Need(!Read(wire.Replace(":L1",":L01",StringComparison.Ordinal),out _));
        var image = Convert.ToBase64String(new byte[LootWire.ItemBytes]);
        var item = new LootSpawn(SliceKind.Equipment,1,2,0,false,1,null,image);
        var spawn = new LootRecord(LootOp.Spawn,Id,Revision:1,Spawn:item);
        string packed = spawn.Encode();
        Need(packed.Length < 512 && Read(packed,out var decoded) && decoded == spawn);
        var offer = new LootRecord(LootOp.Offer,Scope,Offer:"p:14:0",Parent:"p:14~"+Lease,Spawn:item);
        Need(Read(offer.Encode(),out var decodedOffer) && decodedOffer == offer);
        var field = packed[(packed.LastIndexOf('|')+1)..];
        Need(field[0] == '!' && !LootSpawn.TryRead((item with { Item = field }).Encode(),out _));
        var compressed = Convert.FromBase64String(field[1..]);
        string bad = "!" + Convert.ToBase64String(compressed.Append((byte)0).ToArray());
        Need(!Read(packed.Replace(field,bad,StringComparison.Ordinal),out _));
        Need(!Read(packed[..^4],out _));
        var oversized = new byte[LootWire.ItemBytes+1];
        var output = new byte[128];
        Need(System.IO.Compression.BrotliEncoder.TryCompress(oversized,output,out int size,quality:1,window:12));
        Need(!Read(packed.Replace(field,"!"+Convert.ToBase64String(output,0,size),StringComparison.Ordinal),out _));
    }

    public static void TestNumberedReceiptsCheckpointInIssueOrder(TestContext ctx)
    {
        var world = new LootWorld(Coop,7,new(Run,9,23,42,"floor",1));
        var ledger = new LootLedger(world,numbered:true);
        string[] keys = ["p:65536","h:65536","h:1025","h:1","p:1","p:01","ordinarykey"];
        foreach (var key in keys)
        {
            int member = key[0] == 'h' ? 1 : 2;
            Need(ledger.TrySpawn(key,LootKind.Gold,new string('A',64),out var entry));
            Need(ledger.TryGrant(key,entry!.Id,member,1,ClaimAction.PickUp,0,out var lease,out _));
            Need(ledger.CommitRevision(entry.Id,lease,1,out _));
        }
        Need(ledger.TryCheckpoint(out var checkpoint) && checkpoint!.Requests.Select(r=>r.Request).SequenceEqual(keys));
        Need(LootLedger.TryRestore(checkpoint,out var restored) && restored!.RequestCount == keys.Length);
        foreach (var receipt in checkpoint!.Requests)
            Need(restored!.CommitRevision(receipt.Id,receipt.Lease,1,out var revision) && revision == receipt.Revision);
        Need(restored!.Balance == keys.Length);
    }

    public static void TestCancelledLeasePublishesCurrentRevision(TestContext ctx)
    {
        var wire=new List<string>();
        var effects=new RemotePickerEffects();
        var host=new LootChannel(true,Coop,wire.Add,(_,_)=>{},_=>{});
        host.InjectTransactions(effects,()=>0);
        var link=new object();
        var world=new LootWorld(Coop,7,new(Run,9,23,42,"floor",1));
        host.Enter(world,link);
        host.Receive(link,2,"LOOT_READY|"+Scope);
        host.FlushUntil(long.MaxValue);
        var gold=new LootSpawn(SliceKind.Gold,4,5,11,false,1,null,"-");
        Need(host.Author(gold)==1);
        host.FlushUntil(long.MaxValue);
        LootRecord Return(LootRecord sent){
            wire.Clear();
            host.Receive(link,2,sent.Encode());
            host.FlushUntil(long.MaxValue);
            Need((wire.Count==1 || wire.Count==2 && wire[1].StartsWith("LOOT_WALLET|"+Scope+"|1|11|0|0|0|0")) &&
                Read(wire[0],out _),sent.Op.ToString());
            Read(wire[0],out var reply);
            return reply;
        }
        var first=new LootRecord(LootOp.Claim,Id,"p:1",Revision:1);
        var grant=Return(first);
        Need(grant.Op==LootOp.Grant && grant.Revision==2);
        wire.Clear(); host.Retire(1);host.FlushUntil(long.MaxValue);
        Need(wire.Count==0 && host.Ledger!.TryGet(Id,out var reserved) && reserved.State==LootState.Reserved);
        var none=LootChannel.Transactions.Witness(grant,"none");
        var cancel=Return(none);
        Need(cancel.Op==LootOp.Deny && cancel.Reason=="cancel" && cancel.Availability=="A" && cancel.Revision==3);
        Need(Return(first)==cancel && Return(none)==cancel && host.Ledger!.Balance==0 && effects.Consumed==0);
        wire.Clear();host.Reopen(world,link);host.Receive(link,2,"LOOT_READY|"+Scope);host.FlushUntil(long.MaxValue);
        Need(wire.Any(s=>s.StartsWith("LOOT_SPAWN|@1.0|"+Id+"|3|-|",StringComparison.Ordinal)),"recut omitted reopened revision");
        Need(Return(first with { Request="p:2" }).Reason=="stale");
        var second=Return(first with { Request="p:3",Revision=3 });
        Need(second.Op==LootOp.Grant && second.Lease!=grant.Lease && second.Revision==4);
        var applied=LootChannel.Transactions.Witness(second,"applied",credit:11);
        var commit=Return(applied);
        Need(commit.Op==LootOp.Commit && commit.Revision==5 && Return(none)==cancel && Return(applied)==commit &&
            host.Ledger!.Balance==11 && effects.Consumed==1);
        Need(host.Author(gold)==2);host.FlushUntil(long.MaxValue);wire.Clear();
        host.Retire(2);host.Retire(2);host.FlushUntil(long.MaxValue);
        Need(wire.Count==1 && wire[0]=="LOOT_RETIRE|@1.0|"+Scope+":2|2|lost");
    }
}
