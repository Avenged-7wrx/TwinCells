using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hl.types;
using dc.pr;
using dc.tool;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using DeadCellsMultiplayerMod;
using File=System.IO.File;
using Path=System.IO.Path;
using Math=System.Math;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Level=dc.pr.Level;

public static partial class SharedLootFix1
{
    static void EndRow() => DrainEnd();
    static Entity[] Living() => Enumerable.Range(0,floor.length).Select(i=>floor.getDyn(i)).OfType<Entity>().Where(e=>!e.destroyed).ToArray();
    static void Append(ArrayObj list,object value) { int n=0;PairNativeFixture.Push(list,value,ref n); }
    static void Call(NativeLoot n,string method,Delegate original,params object[] args)
    {
        // On the parent DLL an absent subscription means the native callback runs directly.
        var m=typeof(NativeLoot).GetMethod(method,BindingFlags.NonPublic|BindingFlags.Instance);
        if(m==null) original.DynamicInvoke(args);
        else m.Invoke(n,new object[]{original}.Concat(args).ToArray());
    }
    static void Init(NativeLoot n,Entity e)=>Call(n,"Init",(Hook_Entity.orig_init)(_=>{}),e);
    static GenericCell CellAt(int x)
    {
        var e=Blank<GenericCell>();PairNativeFixture.Set(e,level,"_level");
        PairNativeFixture.Set(e,x,"cx");PairNativeFixture.Set(e,5,"cy");
        PairNativeFixture.Set(e,1d,"scale");PairNativeFixture.Set(e,17,"value");Append(floor,e);return e;
    }
    public static bool ReplicaCell(GenericCell __instance,Level __0,int __1,int __2,
        HaxeProxy.Runtime.Ref<bool> __3,HaxeProxy.Runtime.Ref<double> __4,int? __5)
    {
        PairNativeFixture.Set(__instance,__0,"_level");PairNativeFixture.Set(__instance,__1,"cx");
        PairNativeFixture.Set(__instance,__2,"cy");PairNativeFixture.Set(__instance,!__3.IsNull && __3.value,"disableStats");
        PairNativeFixture.Set(__instance,__4.IsNull ? 1d : __4.value,"scale");PairNativeFixture.Set(__instance,__5,"colorOverride");
        Append(floor,__instance);return false;
    }
    public static bool GoldOnFloor(GoldOre __instance) { Append(floor,__instance); return true; }
    static GoldOre GoldAt(int x,int value)
    {
        var e=Coin(value); PairNativeFixture.Set(e,x,"cx");PairNativeFixture.Set(e,5,"cy");return e;
    }
    static void ChestRoll(NativeLoot n,int x)
    {
        var chest=Blank<TreasureChest>();PairNativeFixture.Set(chest,4,"cx");PairNativeFixture.Set(chest,5,"cy");
        Call(n,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>Init(n,CellAt(x))),chest,null,0);
        n.FinishCreates();
    }
    public static bool SyncSetting(ref bool __result){__result=false;return false;}
    public static bool IsFixtureMob(Mob __0,ref bool __result){__result=PairNativeFixture.Get<int>(__0,"net")>0;return false;}
    public static bool IdentifyMob(Mob __0,ref int __1,ref bool __result)
    {__1=PairNativeFixture.Get<int>(__0,"net");__result=__1>0;return false;}
    // Keep an unrelated queued death in the same native array; deliver in reverse enqueue order.
    static void MobRoll(NativeLoot n,int x)
    {
        var queue=Blank<ArrayObj>();PairNativeFixture.Set(level,queue,"newLoots");
        var mob=Blank<Mob>();PairNativeFixture.Set(mob,level,"_level");
        var other=Blank<Mob>();PairNativeFixture.Set(other,level,"_level");
        PairNativeFixture.Set(mob,42,"net");PairNativeFixture.Set(other,19,"net");
        var row=Blank<Hashlink.Virtuals.virtual_cx_cy_k_t_<double>>();var row2=Blank<Hashlink.Virtuals.virtual_cx_cy_k_t_<double>>();
        Call(n,"DropMobLoot",(Hook_Mob.orig_dropLoot)(_=>Append(queue,row)),mob);
        Call(n,"DropMobLoot",(Hook_Mob.orig_dropLoot)(_=>Append(queue,row2)),other);
        Call(n,"DrainMobLoot",(Hook_Level.orig_updatedDelayedLoots)(_=>{
            Call(n,"RemoveQueueEntry",(Hook_ArrayObj.orig_remove)((_,_)=>true),queue,row2);
            Call(n,"RemoveQueueEntry",(Hook_ArrayObj.orig_remove)((_,_)=>true),queue,row);
            Hook__Loot.orig_create factory=(_,_,_,_)=>{var actor=GoldAt(x,11);Init(n,actor);return actor;};
            Call(n,"Create",factory,Blank<LootType.MoneyGold>(),level,x,5);
        }),level);
    }
    static void ProducerOrder(NetNode host,NetNode client,bool mob,bool first,int shift)
    {
        Action<NativeLoot,int> roll=mob?MobRoll:ChestRoll;
        var h=Open(host);roll(h.Native,4);h.Channel.Flush();
        var wire=Sent.Single(l=>l.StartsWith("LOOT_SPAWN|"));var id=wire.Split('|')[1];
        EndRow();
        var c=Open(client);
        if(first)c.Channel.Receive(c.Link,1,wire);
        roll(c.Native,4+shift);
        if(!first)c.Channel.Receive(c.Link,1,wire);
        var living=Living();
        bool bound=living.Length==1 && c.Native.TryOccurrence(living[0],out var found) && id==found;
        Check(bound && living[0].cx==4 && !c.Channel.Faulted,
            $"producer={(mob?"mob":"chest")} hostFirst={first} shift={shift} living={living.Length} hostIdBound={bound} wire={wire}");
    }
    static void LocalMob(NetNode client)
    {
        var c=Open(client);
        using var sock=new System.Net.Sockets.TcpClient();Set(client,"_client",sock);
        try {
            var mob=Blank<Mob>();PairNativeFixture.Set(mob,level,"_level");Want(!MS.IsSyncMob(mob),"unsynced mob required");
            var item=Blank<InventItem>();PairNativeFixture.Set(item,Blank<InventItemKind.Active>(),"kind");
            var drop=Blank<ItemDrop>();PairNativeFixture.Set(drop,item,"item");PairNativeFixture.Set(drop,level,"_level");
            MS.Hook_Mob_onDie(_=>Call(c.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),drop),mob);
            c.Channel.Flush();
            Check(!drop.destroyed && !c.Native.TryOccurrence(drop,out _) && Sent.Count==0,
                $"unsynced mob equipment alive={!drop.destroyed} records={Sent.Count}");
        } finally { Set(client,"_client",null); }
    }

    static void FloorTwins(NetNode host,NetNode client)
    {
        var h=Open(host);Init(h.Native,GoldAt(4,11));Init(h.Native,GoldAt(4,11));h.Channel.Flush();
        var records=Sent.Where(l=>l.StartsWith("LOOT_SPAWN|")).ToArray();EndRow();
        var c=Open(client);
        foreach(var line in records)c.Channel.Receive(c.Link,1,line);
        Init(c.Native,GoldAt(4,11));Init(c.Native,GoldAt(4,11));
        var actors=Living();
        var ids=actors.Select(e=>c.Native.TryOccurrence(e,out var id)?id:null).ToHashSet();
        Check(actors.Length==2 && ids.SetEquals(records.Select(l=>l.Split('|')[1])),
            $"anonymous identical host-first rewards published={records.Length} actors={actors.Length} distinctBindings={ids.Count(id=>id!=null)}");
    }
    static void Recut(NetNode client)
    {
        var c=Open(client);var writes=new List<string>();var h=new LootChannel(true,Coop,writes.Add,(_,_)=>{},_=>{});
        var link=new object();h.Enter(World,link);h.Flush();writes.Clear();
        string[] Request(){
            c.Channel.Reopen(World,c.Link);Sent.Clear();c.Channel.Flush();
            foreach(var l in Sent)h.Receive(link,2,l);
            writes.Clear();
            for(int i=0;i<120 && !h.Settled;i++) h.Flush();
            h.Flush(); return writes.ToArray();
        }
        int a=h.Author(Gold with {Value=11});var old=Request();
        h.Retire(a);int b=h.Author(Gold with {Value=22});var fresh=Request();
        foreach(var l in old)c.Channel.Receive(c.Link,1,l);
        bool premature=c.Channel.Settled;
        foreach(var l in fresh.Concat(old))c.Channel.Receive(c.Link,1,l);
        bool stale=c.Native.HasActor(c.Channel.Occurrence(a)), latest=c.Native.HasActor(c.Channel.Occurrence(b));
        Check(!premature && !stale && latest && c.Channel.Settled && Living().Length==1,
            $"recut oldSettled={premature} client11={stale} client22={latest} living={Living().Length} host=22");
    }
    static void Filtered(NetNode client)
    {
        var c=Open(client);ModEntry._net=client;
        var cs=typeof(CoopSyncFixes);var table=AccessTools.Field(cs,"WorldJoins").GetValue(null);
        var join=table.GetType().GetMethod("GetOrCreateValue").Invoke(table,new object[]{client});
        var manifest=Activator.CreateInstance(AccessTools.Inner(cs,"MobManifest"),true);
        Set(manifest,"Generation",23);Set(manifest,"HighWatermark",50);
        Set(join,"ManifestApplied",true);Set(join,"Manifest",manifest);
        var filter=typeof(NetNode).GetMethod("TryConsumeMobRegistry");
        Hooks.Patch(filter,postfix:new HarmonyMethod(cs,"FilterDeadRegistryEntries"));
        Hooks.Patch(filter,postfix:new HarmonyMethod(cs,"FenceSnapshotRegistry"));
        var q=Get<NetNode.PendingQueue<NetNode.MobRegistryEntry>>(client,"_pendingMobRegistry");
        q.AddBounded(new NetNode.MobRegistryEntry(40,23,"fixture",0,0),256);
        MS.ConsumeIncomingMobRegistry(client);
        string spawn="LOOT_SPAWN|"+World.Scope+":22|"+Gold.Encode(),door="INTERDOOR|1|10|20|open|0|fixture";
        Framed(client,spawn);Framed(client,door);
        var first=client.RunOneReceive(false);var second=client.RunOneReceive(false);
        for(int i=2;i<60;i++)client.RunOneReceive(false);
        int held=GetInbox(client).Count;
        bool visible=c.Native.HasActor(c.Channel.Occurrence(22));
        if(client.TryConsumeInterDoorEvents(out var doors))NetNode.ReleaseConsumedList(doors);
        EndRow();Open(client);
        bool pending=client.HasEarlierLootEffects();
        Check(first==spawn && second==door && held==0 && visible && !pending,
            $"filtered head first={first?.Split('|')[0]??"held"} next={second?.Split('|')[0]??"held"} after60={held} replacementPending={pending}");
    }
    static Hook_GenericCell.orig_pickUp cellVm;
    static bool cellVmInstalled;
    public static bool FixtureCellVm(GenericCell __instance,Hero __0)
    {
        PairNativeDrops.PickUpCell(cellVm,__instance,__0);
        return false;
    }
    static Hero BindCellVm(Hook_GenericCell.orig_pickUp reward)
    {
        if(!cellVmInstalled) {
            Props(typeof(Hero),"cells");
            Stub(typeof(GenericCell),"pickUp",typeof(SharedLootFix1),nameof(FixtureCellVm));
            cellVmInstalled=true;
        }
        var hero=Blank<Hero>();PairNativeFixture.Set(hero,level,"_level");PairNativeFixture.Set(game,hero,"hero");
        cellVm=(c,h)=>{h.cells+=c.value;reward(c,h);};
        return hero;
    }
    static void EarlyPickup(NetNode host)
    {
        var h=Open(host);var cell=CellAt(4);PairNativeFixture.Set(cell,1,"value");Init(h.Native,cell);
        PairNativeFixture.Set(cell,17,"value");PairNativeFixture.Set(cell,true,"disableStats");
        string before=null;int credits=0;
        Hook_GenericCell.orig_pickUp award=(e,_)=>{
            h.Native.TryOccurrence(e,out before);credits+=e.value;
            Call(h.Native,"Destroy",(Hook_Entity.orig_destroy)(a=>a.destroy()),e);
        };
        var oldHero=game.hero;var hero=BindCellVm(award);cell.magnetedTo=hero;cell.pickUp(hero);
        h.Native.FinishCreates();h.Channel.Flush();var records=Sent.Where(l=>l.StartsWith("LOOT_SPAWN|")).ToArray();
        PairNativeFixture.Set(game,oldHero,"hero");
        Check(before!=null && credits==17 && records.Length==1 && records[0].Contains(before+"|4|4|5|17|1|"),
            $"pre-flush credits={credits} boundAtNativeCredit={before!=null} spawn={records.Length} id={before}");
    }
    static void Evidence(NetNode host,NetNode client,string dir)
    {
        var h=Open(host);
        h.Channel.TracePickups=true; // Capture the same receipts as the COOP_PROBE floor witness.
        for(int i=0;i<2;i++)Observe(h.Native,GoldAt(4,1));h.Channel.Flush();
        var logs=Trace.Where(s=>s.StartsWith("author id=")).ToArray();
        var lines=Sent.Where(l=>l.StartsWith("LOOT_SPAWN|")).ToArray();
        var ids=lines.Select(l=>l.Split('|')[1]).ToArray();
        File.WriteAllLines(Path.Combine(dir,"host.log"),logs.Select(s=>"[SharedLoot] "+s));
        var method=typeof(SharedLootRun).GetMethod("ObserveFloor",BindingFlags.Static|BindingFlags.NonPublic);
        void Capture(bool isHost,string name){
            if(method==null)return;
            var args=new object[]{isHost,4,5,isHost?ids:Array.Empty<string>()};
            // M2 BETA1 B4: the floor witness is an audit probe action: refused without COOP_PROBE, read under it.
            Want(RefusedWithoutProbe(()=>method.Invoke(null,args)),"floor witness without COOP_PROBE refused");
            var read=AsProbe(()=>(string)method.Invoke(null,args));
            using var json=JsonDocument.Parse(read);
            var row=new {id=name,ok=true,processId=Environment.ProcessId,processStartTicks=1,fixture=json.RootElement};
            File.WriteAllText(Path.Combine(dir,name+".json"),JsonSerializer.Serialize(row));
        }
        Capture(true,"host-floor");EndRow();var c=Open(client);
        c.Channel.TracePickups=true;
        foreach(var l in lines)c.Channel.Receive(c.Link,1,l);
        Capture(false,"client-floor");
        File.WriteAllLines(Path.Combine(dir,"client.log"),Trace.Where(s=>s.StartsWith("materialized id=")).Select(s=>"[SharedLoot] "+s));
        File.WriteAllLines(Path.Combine(dir,"manifest.csv"),new[]{"kind,x,y,value","Gold,4,5,1","Gold,4,5,1"});
        File.WriteAllText(Path.Combine(dir,"scope.txt"),World.Scope);
        GoldAt(4,1);Capture(false,"client-extra");
        Check(method!=null && Living().Length==3,$"witness host=2 client={Living().Length} matchingReceipts={lines.Length} physicalProbe={method!=null}");
    }

    static int resumed, early;
    public static bool RecordCellCredit(GenericCell __instance)
    {
        if (!SharedLootRun.TryOccurrence(__instance,out _)) early++;
        resumed++; __instance.destroy(); return false;
    }
    static void WaitingCell(NetNode host,NetNode client)
    {
        var h=Open(host);Init(h.Native,CellAt(4));h.Native.FinishCreates();h.Channel.Flush();
        var wire=Sent.Single(l=>l.StartsWith("LOOT_SPAWN|"));EndRow();
        var c=Open(client);var cell=CellAt(4);var hero=Blank<Hero>();Init(c.Native,cell);
        PairNativeFixture.Set(hero,level,"_level");
        var method=typeof(PairNativeDrops).GetMethod("PickUpCell",BindingFlags.Static|BindingFlags.NonPublic);
        Hook_GenericCell.orig_pickUp award=(e,_)=>RecordCellCredit(e);
        if(method==null) award(cell,hero); else method.Invoke(null,new object[]{award,cell,hero});
        int atRequest=resumed;
        c.Channel.Receive(c.Link,1,wire);c.Native.FinishCreates();c.Native.FinishCreates();
        Check(atRequest==0 && resumed==1 && early==0,
            $"client cell credits before SPAWN={atRequest} after binding={resumed-atRequest} unboundCredits={early}");
    }
    static (double Us,double Bytes) Sample(Action action,int calls)
    {
        long start=Stopwatch.GetTimestamp(), b=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<calls;i++)action();
        long end=Stopwatch.GetTimestamp(), a=GC.GetAllocatedBytesForCurrentThread();
        return ((end-start)*1_000_000d/Stopwatch.Frequency/calls,(a-b)/(double)calls);
    }
    static double Percentile(List<double> a,double fraction) => a.OrderBy(v=>v).ElementAt((int)Math.Ceiling(fraction*a.Count)-1);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static long MeasureSteadyFrames(int frames,out long frameBytes,out int allocationFrames)
    {
        frameBytes=0;
        allocationFrames=0;
        long before=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<frames;i++)
        {
            long b=GC.GetAllocatedBytesForCurrentThread();
            SharedLootRun.Frame();
            long delta=GC.GetAllocatedBytesForCurrentThread()-b;
            if(delta!=0) allocationFrames++;
            frameBytes+=delta;
        }
        return GC.GetAllocatedBytesForCurrentThread()-before;
    }
    static void Costs(NetNode host,NetNode client)
    {
        Trace.EnsureCapacity(9000);Sent.EnsureCapacity(32);
        for(int i=0;i<20000;i++)SharedLootRun.Frame();
        var off=Sample(SharedLootRun.Frame,1000000);
        Check(off.Bytes==0 && adds==0 && removes==0,FormattableString.Invariant(
            $"fresh mode-off frames=1000000 bytes={off.Bytes*1000000:F0} hooks={adds-removes} ns/frame={1000*off.Us:F3}"));
        var h=Open(host);h.Channel.Disconnect();
        for(int i=0;i<4096;i++)Observe(h.Native,Coin(1));
        var link=new object();string ready="LOOT_READY|"+World.Scope;
        Action request=()=>{h.Channel.Disconnect();h.Channel.Enter(World,link);h.Channel.Flush();Sent.Clear();h.Channel.Receive(link,2,ready);};
        for(int i=0;i<6;i++)request();
        var us=new List<double>();var bytes=new List<double>();
        for(int i=0;i<7;i++){var m=Sample(request,4);us.Add(m.Us);bytes.Add(m.Bytes);}
        double readyUs=Percentile(us,.5), readyBytes=Percentile(bytes,.5);
        Console.WriteLine(FormattableString.Invariant($"READY 4096 median_us={readyUs:F3} B/op={readyBytes:F1} n=7x4"));
        var slices=new List<double>();var alloc=new List<double>();int maxLines=0, delivered=0;
        Action frame=()=>h.Channel.Flush();
        double coldMax=0;
        for(int i=0;i<12000 && !h.Channel.Settled;i++)
        {
            Sent.Clear();coldMax=Math.Max(coldMax,Sample(frame,1).Us);
        }
        Console.WriteLine(FormattableString.Invariant($"first complete cut, unwarmed scan/emission max_us={coldMax:F3}"));
        Want(h.Channel.Settled,"warm-up cut did not settle");request();
        for(int i=0;i<12000 && !h.Channel.Settled;i++)
        {
            Sent.Clear();var m=Sample(frame,1);slices.Add(m.Us);alloc.Add(m.Bytes);
            maxLines=Math.Max(maxLines,Sent.Count);delivered+=Sent.Count(l=>l.StartsWith("LOOT_SPAWN|"));
        }
        Console.WriteLine(FormattableString.Invariant($"cut frames={slices.Count} spawns={delivered} maxLines={maxLines} slice_p50_us={Percentile(slices,.5):F3} p99_us={Percentile(slices,.99):F3} max_us={slices.Max():F3} max_B={alloc.Max():F0}"));
        Want(h.Channel.Settled && maxLines<=8 && delivered==4096,"incomplete cut");
        EndRow();var c=Open(client);
        for(int i=0;i<4096;i++)Observe(c.Native,Coin(1));
        int next=0;var miss=Gold with {X=0,Y=0,Value=2};
        Action drop=()=>c.Native.Materialize(level,c.Channel.Occurrence(++next),miss);
        us.Clear();bytes.Clear();for(int i=0;i<6;i++)drop();
        for(int i=0;i<7;i++){var m=Sample(drop,4);us.Add(m.Us);bytes.Add(m.Bytes);}
        double missUs=Percentile(us,.5);
        Console.WriteLine(FormattableString.Invariant($"MISS 4096 median_us={missUs:F3} B/op={Percentile(bytes,.5):F1} n=7x4"));
        long warm=Stopwatch.GetTimestamp();
        do {
            MeasureSteadyFrames(25000,out _,out _);
        } while(Stopwatch.GetElapsedTime(warm).TotalSeconds<2);
        long begin=Stopwatch.GetTimestamp(), steadyBytes=MeasureSteadyFrames(1000000,out long frameBytes,out int allocationFrames);
        double steadyUs=Stopwatch.GetElapsedTime(begin).TotalMicroseconds/1000000;
        Console.WriteLine(FormattableString.Invariant($"steady client million us/frame={steadyUs:F3} bytes={steadyBytes} insideFrameBytes={frameBytes} framesWithAllocation={allocationFrames}"));
        EndRow();
        Check(readyUs<500 && readyBytes<8192 && Percentile(slices,.99)<1000 && missUs<100 && steadyBytes==0 && frameBytes==0,
            "budgets READY <500 us and <8192 B; cut slice p99 <1000 us; matching miss <100 us; steady 0 B");
    }
    public static void RunFix2(NetNode host,NetNode client,string dir,bool measure)
    {
        Fixtures();Props(typeof(Level),"newLoots boss");Props(typeof(TreasureChest),"popIdx");
        Hooks.Patch(typeof(GenericCell).GetConstructors().Single(c=>c.GetParameters().Length==6),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(ReplicaCell)));
        Hooks.Patch(typeof(GoldOre).GetConstructors().Single(c=>c.GetParameters().Length==5),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GoldOnFloor)){priority=Priority.First});
        Stub(typeof(Loot),"destroy",typeof(SharedLootFix1),nameof(Destroy));
        Hooks.Patch(typeof(Loot).GetConstructors().Single(c=>c.GetParameters().Length==3),prefix:new HarmonyMethod(typeof(PairNativeFixture),"Skip"));
        if(measure){Costs(host,client);return;}
        Hooks.Patch(AccessTools.PropertyGetter(typeof(MultiplayerSettingsStorage),"EnableMobsSync"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(SyncSetting)));
        Row("unsynchronized-death",()=>LocalMob(client));
        Hooks.Patch(AccessTools.Method(typeof(MS),"IsSyncMob"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(IsFixtureMob)));
        Hooks.Patch(AccessTools.Method(typeof(MS),"TryGetMobSyncId"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(IdentifyMob)));
        foreach(bool mob in new[]{false,true})foreach(bool first in new[]{false,true})foreach(int shift in new[]{0,1})
            Row($"producer-mob{mob}-hostFirst{first}-shift{shift}",()=>ProducerOrder(host,client,mob,first,shift));
        Row("anonymous-floor-twins",()=>FloorTwins(host,client));
        Row("recut",()=>Recut(client));Row("pre-flush",()=>EarlyPickup(host));
        Stub(typeof(GenericCell),"pickUp",typeof(SharedLootFix1),nameof(RecordCellCredit));
        Row("client-deferred-credit",()=>WaitingCell(host,client));Row("native-evidence",()=>Evidence(host,client,dir));
        Row("filtered-registry",()=>Filtered(client));
        Console.WriteLine($"fix2 behavioral rows pass={passed} fail={failed}");Want(failed==0,"fix2 regression failures");
    }
}
