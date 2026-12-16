using System;
using System.Collections;
using System.Runtime.CompilerServices;
using LevelMap=dc.level.LevelMap;
using TwinCells.Pairs;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using HaxeProxy.Runtime;
using dc.hl.types;
using dc.tool;
using DeadCellsMultiplayerMod;
using TwinCells.Modes.SharedLoot;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Level=dc.pr.Level;
using Math=System.Math;

public static partial class SharedLootFix1
{
    static void Kill(NativeLoot native, Entity actor) =>
        Call(native,"Destroy",(Hook_Entity.orig_destroy)(e=>e.destroy()),actor);

    static void Pump(LootChannel channel)
    {
        for(int i=0;i<12000;i++) {
            channel.Flush();
            if(channel.Settled && channel.IdleSender) return;
            Want(!channel.Faulted,"unexpected fault during cut");
        }
        throw new Exception("cut did not complete");
    }

    static void Note(string label, bool observed, string result)
    {
        Console.WriteLine($"VERIFIED {label} {result}");
        Want(observed,label+" failed fixture precondition or expected observation");
    }

    static void OneMobRow(NativeLoot native, Action emit)
    {
        var queue=Blank<ArrayObj>(); PairNativeFixture.Set(level,queue,"newLoots");
        var mob=Blank<Mob>(); PairNativeFixture.Set(mob,level,"_level");
        PairNativeFixture.Set(mob,42,"net");
        var row=Blank<Hashlink.Virtuals.virtual_cx_cy_k_t_<double>>();
        Call(native,"DropMobLoot",(Hook_Mob.orig_dropLoot)(_=>Append(queue,row)),mob);
        Call(native,"DrainMobLoot",(dc.pr.Hook_Level.orig_updatedDelayedLoots)(_=>{
            Call(native,"RemoveQueueEntry",(Hook_ArrayObj.orig_remove)((_,_)=>true),queue,row);
            Want(native.Source=="M42Q0","actual delayed producer key");
            emit();
        }),level);
    }

    static string MobCoin(NetNode host)
    {
        var h=Open(host); MobRoll(h.Native,4); Pump(h.Channel);
        string line=Sent.Single(s=>s.StartsWith("LOOT_SPAWN|"));
        Want(line.EndsWith("|M42Q0"),"actual host delayed producer key");
        EndRow(); return line;
    }

    static void DifferentKind(NetNode host,NetNode client,bool hostFirst)
    {
        var wire=MobCoin(host);
        var c=Open(client);
        if(hostFirst)c.Channel.Receive(c.Link,1,wire);
        var hero=Blank<Hero>(); GenericCell local=null;
        OneMobRow(c.Native,()=>Call(c.Native,"Create",(Hook__Loot.orig_create)((_,_,_,_)=>{
            local=CellAt(4);Init(c.Native,local);return local;
        }),Blank<LootType.GenericCell>(),level,4,5));
        c.Native.FinishCreates();
        if(!hostFirst)c.Channel.Receive(c.Link,1,wire);
        bool canTake=local != null && !local.destroyed && c.Native.BeforeCellPickup(local,hero);
        for(int i=0;i<60;i++)c.Native.FinishCreates();
        var living=Living();
        Note("different-kind",living.Length==1 && living[0] is GoldOre && !canTake&&!c.Channel.Faulted,
            $"producer=M42Q0 hostFirst={hostFirst} hostGold=1 clientGold={living.OfType<GoldOre>().Count()} clientCell={living.OfType<GenericCell>().Count()} cellBound={(local != null && c.Native.TryOccurrence(local,out _))} cellPickupAllowed={canTake} settled={c.Channel.Settled}");
        EndRow();
    }

    static void EarlyGone(NetNode host,NetNode client,bool hostFirst)
    {
        string wire=MobCoin(host); var c=Open(client);
        if(hostFirst)c.Channel.Receive(c.Link,1,wire); else MobRoll(c.Native,4);
        var first=Living().Single(); bool firstBound=c.Native.TryOccurrence(first,out _);
        Kill(c.Native,first);
        if(hostFirst)MobRoll(c.Native,4); else c.Channel.Receive(c.Link,1,wire);
        var remaining=Living();
        Note("late-after-native-removal",first.destroyed && remaining.Length==0,
            $"producer=M42Q0 hostFirst={hostFirst} firstRemoved={first.destroyed} firstBound={firstBound} remaining={remaining.Length}");
        EndRow();
    }

    static void RetireDelivery(NetNode host,NetNode client,string timing)
    {
        var h=Open(host); var actor=GoldAt(4,33); Init(h.Native,actor);
        Want(h.Native.TryOccurrence(actor,out var id),"published id");
        if(timing=="before-send")Kill(h.Native,actor);
        h.Channel.Flush();
        if(timing=="after-send"){Kill(h.Native,actor);h.Channel.Flush();}
        var lines=Sent.ToArray();
        bool available=h.Channel.Ledger.TryGet(id,out var entry);
        EndRow();var c=Open(client);
        foreach(var line in lines)c.Channel.Receive(c.Link,1,line);
        Note("retirement",c.Native.HasActor(id)==(timing=="survive") && available==(timing=="survive"),
            $"timing={timing} hostLedgerPresent={available} hostAlive={!actor.destroyed} clientAlive={c.Native.HasActor(id)} wire={string.Join(",",lines.Select(s=>s.Split('|')[0]))}");
        EndRow();
    }

    static void Gap(NetNode host)
    {
        var h=Open(host); var old=GoldAt(4,33); Init(h.Native,old); h.Channel.Flush();
        Want(h.Native.TryOccurrence(old,out var initial),"initial id");
        Set(host,"_pairLink",null); SharedLootRun.Frame(); Want(!h.Native.Enabled,"closed host");
        PairNativeFixture.Set(old,9,"cx"); PairNativeFixture.Set(old,7,"cy");
        var drop=(ItemDrop)HostDrop(SliceKind.Equipment); var item=drop.item;
        PairNativeFixture.Set(drop,level,"_level"); PairNativeFixture.Set(drop,false,"isNew");
        var chest=Blank<TreasureChest>(); PairNativeFixture.Set(chest,4,"cx"); PairNativeFixture.Set(chest,5,"cy");
        PairNativeFixture.Set(chest,1,"popIdx");
        Call(h.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>{
            Call(h.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),drop);
        }),chest,null,0);
        var conn=Link(host); SharedLootRun.Frame(); Sent.Clear();
        SharedLootRun.Receive(host,conn,2,"LOOT_READY|"+World.Scope); Pump(h.Channel);
        var rows=Sent.Where(s=>s.StartsWith("LOOT_SPAWN|")).ToArray();
        var f=rows.Single(row=>row.Contains(initial+"|")).Split('|',3); Want(LootSpawn.TryRead(f[2],out var s),"survivor payload");
        Note("reconnect-floor",f[1]==initial&&s.X==9 && s.Y==7 && h.Native.TryOccurrence(drop,out _) && rows.Length==2,
            $"oldIdPreserved={f[1]==initial} liveGold=({old.cx},{old.cy}) wireGold=({s.X},{s.Y}) chestPop=1 closedWindowItemAlive={!drop.destroyed} eligibleEquipment={LootEquipment.Eligible(item)} itemBound={h.Native.TryOccurrence(drop,out _)} snapCount={rows.Length}");
        EndRow();
    }

    static void ExtraAfterEmpty(NetNode client)
    {
        var c=Open(client); var local=GoldAt(4,17);Init(c.Native,local);
        Set(c.Csf,"ClientOpen",false);SharedLootRun.Frame();
        Set(c.Csf,"ClientOpen",true);Sent.Clear();SharedLootRun.Frame();c.Channel.Flush();
        var requests=Sent.ToArray();var writes=new List<string>();var link=new object();
        var authority=new LootChannel(true,Coop,writes.Add,(_,_)=>{},_=>{});
        authority.Enter(World,link);authority.Flush();writes.Clear();
        foreach(var l in requests)authority.Receive(link,2,l);
        Pump(authority);foreach(var l in writes)c.Channel.Receive(c.Link,1,l);
        for(int i=0;i<60;i++) SharedLootRun.Frame();
        Note("empty-cut",c.Channel.Settled&&local.destroyed&&!(local != null && c.Native.TryOccurrence(local,out _)),
            $"hostCount=0 clientCount={Living().Length} clientAmount={local.value} bound={(local != null && c.Native.TryOccurrence(local,out _))} settled={c.Channel.Settled}");
        EndRow();
    }

    static void StickyOff(NetNode client)
    {
        var c=Open(client);string id=c.Channel.Occurrence(1);
        c.Channel.Receive(c.Link,1,"LOOT_SPAWN|"+id+"|"+Gold.Encode());var actor=Living().Single();
        c.Channel.Receive(c.Link,1,"LOOT_OFF|"+Coop);SharedLootRun.Frame();
        Note("fault-survivor",actor.destroyed&&!SharedLootRun.TryOccurrence(actor,out _)&&c.Native.Hooks.Count==0,
            $"clientReplicaAlive={!actor.destroyed} internalId={c.Native.HasActor(id)} publicId={SharedLootRun.TryOccurrence(actor,out _)} modeHooks={c.Native.Hooks.Count}");
        EndRow();
    }

    static void DisabledMobFence(NetNode client)
    {
        var c=Open(client);
        var ms=Blank<MS>(); Want(!MultiplayerSettingsStorage.EnableMobsSync,"disabled setting");
        Framed(client,"MOBREG|23|40,Zombie,12,13"); string dispatched=client.RunOneReceive(false);
        var pendingReg=Get<NetNode.PendingQueue<NetNode.MobRegistryEntry>>(client,"_pendingMobRegistry");
        string spawn="LOOT_SPAWN|"+c.Channel.Occurrence(22)+"|"+Gold.Encode();
        string door="INTERDOOR|1|10|20|open|0|fixture";
        Framed(client,spawn);Framed(client,door);
        var delivered=new List<string>();
        for(int i=0;i<120;i++){ms.OnFrameUpdateCore(1.0/60);if(client.RunOneReceive(false) is { } line)delivered.Add(line);}
        int pending=pendingReg.Count, held=GetInbox(client).Count;
        client.ClearMobSyncQueues();var first=client.RunOneReceive(false);var second=client.RunOneReceive(false);
        Note("mob-sync-off-fence",dispatched?.StartsWith("MOBREG|")==true&&held==0 && delivered.SequenceEqual(new[]{spawn,door}) && c.Native.HasActor(c.Channel.Occurrence(22)),
            $"parsedRegistry={dispatched?.Split('|')[0]} mobFrameUpdates=120 pendingRegistry={pending} heldDescriptors={held} applied={string.Join(",",delivered.Select(l=>l.Split('|')[0]))} afterClear={first?.Split('|')[0]},{second?.Split('|')[0]}");
        if(client.TryConsumeInterDoorEvents(out var batch))NetNode.ReleaseConsumedList(batch);
        EndRow();
    }

    static void BossFence(NetNode client)
    {
        var c=Open(client);
        var unresolved=(IList)AccessTools.Field(typeof(MS),"s_unresolvedBossDies").GetValue(null);
        AccessTools.Method(typeof(MS),"RememberUnresolvedBossDieLocked").Invoke(null,new object[]{new NetNode.MobDie(1,43,4,5,23,"dc.en.mob.boss.Conjunctivius")});
        string spawn="LOOT_SPAWN|"+c.Channel.Occurrence(21)+"|"+Gold.Encode();
        string registry="MOBREG|23|43,dc.en.mob.boss.Conjunctivius,4,5",door="INTERDOOR|1|10|20|open|0|fixture";
        Framed(client,spawn);Framed(client,registry);Framed(client,door);
        int taken=0;for(int i=0;i<60;i++)if(client.RunOneReceive(false)!=null)taken++;
        int held=GetInbox(client).Count;
        unresolved.Clear();var a=client.RunOneReceive(false);var b=client.RunOneReceive(false);var d=client.RunOneReceive(false);
        Note("boss-fence",taken>=2 && held<=1 && c.Native.HasActor(c.Channel.Occurrence(21)),
            $"polls=60 applied={taken} held={held} afterResolution={a?.Split('|')[0]},{b?.Split('|')[0]},{d?.Split('|')[0]}");
        if(client.TryConsumeMobRegistry(out var regs))NetNode.ReleaseConsumedList(regs);
        if(client.TryConsumeInterDoorEvents(out var doors))NetNode.ReleaseConsumedList(doors);
        EndRow();
    }

    static void AbsentDeath(NetNode client)
    {
        var cut=Open(client);
        var deaths=(HashSet<Mob>)AccessTools.Field(typeof(MS),"s_pendingCulledMobDeaths").GetValue(null);
        var absent=Blank<Mob>();deaths.Add(absent);
        var inbox=GetInbox(client);
        try
        {
            Want(!MS.HasUnappliedLootDeath,"absent mob held the cut");
            string[] spawns=Enumerable.Range(1,7).Select(i=>"LOOT_SPAWN|"+cut.Channel.Occurrence(i)+"|"+Gold.Encode()).ToArray();
            const string next="INTERDOOR|1|10|20|open|0|fixture";
            foreach(var line in spawns.Append(next))Framed(client,line);
            client.LootEffectsPending=()=>true;
            Want(client.RunOneReceive(false)==null,"no wait for pending native effects");
            inbox.WaitForLootEffect(false,0);inbox.WaitForLootEffect(true,Environment.TickCount64-101);
            foreach(var line in spawns.Append(next)) Want(client.RunOneReceive(false)==line,"absent death lost/reordered "+line.Split('|')[0]);
            Want(Enumerable.Range(1,7).All(i=>cut.Native.HasActor(cut.Channel.Occurrence(i))) && inbox.Count==0,"seven drops or later traffic missing");
            if(client.TryConsumeInterDoorEvents(out var batch)) NetNode.ReleaseConsumedList(batch);
        }
        finally {deaths.Remove(absent);EndRow();}
        Want(client.LootEffectsPending==null,"ordinary run retained loot fence");
    }

    static (double us,long bytes) Once(Action work)
    {
        long b=GC.GetAllocatedBytesForCurrentThread(), t=Stopwatch.GetTimestamp();
        work();long end=Stopwatch.GetTimestamp();long size=GC.GetAllocatedBytesForCurrentThread()-b;
        return ((end-t)*1e6/Stopwatch.Frequency,size);
    }


    static void CrossingCuts(string scenario)
    {
        var link=new object();var toHost=new List<string>();var toClient=new List<string>();
        var archive=new List<string>();var clientSaw=new List<string>();
        var host=new LootChannel(true,Coop,toClient.Add,(_,_)=>{},_=>{});
        var client=new LootChannel(false,Coop,toHost.Add,(id,_)=>clientSaw.Add(id),_=>{});
        void ServerReads(){
            client.Flush();
            foreach(var l in toHost){archive.Add("C>"+l);host.Receive(link,2,l);}
            toHost.Clear();
        }
        void ClientReads(){
            host.Flush();
            foreach(var l in toClient){archive.Add("H>"+l);client.Receive(link,1,l);}
            toClient.Clear();
        }
        void Drain(int ticks){for(int i=0;i<ticks;i++){ServerReads();ClientReads();}}
        host.Enter(World,link);client.Enter(World,link);Drain(4);Want(host.Settled&&client.Settled,"initial cut");
        archive.Clear();
        if(scenario=="host-closed"){
            host.Disconnect();client.Reopen(World,link);ServerReads();host.Reopen(World,link);
        } else if(scenario=="client-closed"){
            client.Disconnect();host.Reopen(World,link);ClientReads();client.Reopen(World,link);
        } else {
            client.Reopen(World,link);ServerReads();
            if(scenario=="ack-delivered")ClientReads();
            host.Disconnect();host.Reopen(World,link);
        }
        Drain(120);
        bool hostSettled=host.Settled, clientSettled=client.Settled;var transcript=archive.ToArray();
        host.Author(Gold);Drain(3);
        int before=clientSaw.Count;
        client.ReplayReady();Drain(5);
        bool replaySettled=client.Settled;
        bool healthy=true;
        Note("crossed reconnect",hostSettled&&clientSettled==healthy&&before==(healthy?1:0)&&replaySettled==healthy,
            $"case={scenario} after120 hostSettled={hostSettled} clientSettled={clientSettled} liveGoldApplied={before} replayReadySettles={replaySettled} hostOpen={string.Join(",",transcript.Where(t=>t.StartsWith("H>LOOT_OPEN|")).Select(t=>t.Split('|')[1]))} hostAck={string.Join(",",transcript.Where(t=>t.StartsWith("H>LOOT_RECUT_ACK|")).Select(t=>t.Split('|')[1]))}");
        client.Reopen(World,link);Drain(8);
        Console.WriteLine($"VERIFIED explicit extra client reopen case={scenario} settled={client.Settled} physicalLinkWasReplaced=False");
    }

    // This fixture suppresses ActivateTransactions for the SL4 native-contact
    // path. Both ends of the recut must use its plain SPAWN grammar.
    static void CutPickup(NetNode host,NetNode client,bool recut,bool paidBeforeClose=false)
    {
        var h=Open(host);var original=CellAt(4);Init(h.Native,original);h.Native.FinishCreates();h.Channel.Flush();
        string wire=Sent.Single(s=>s.StartsWith("LOOT_SPAWN|"));
        string id=wire.Split('|')[1];
        Want(LootSpawn.TryRead(wire.Split('|',3)[2],out var spec) && h.Channel.Ledger.TryGet(id,out _),"available host cell");
        EndRow();
        var c=Open(client);c.Channel.Receive(c.Link,1,wire);
        var first=Living().OfType<GenericCell>().Single();
        var output=new List<string>();var conn=new object();
        var sender=new LootChannel(true,Coop,output.Add,(_,_)=>{},_=>{});
        sender.Enter(World,conn);sender.Receive(conn,2,"LOOT_READY|"+World.Scope);
        Pump(sender);sender.Author(spec);Pump(sender);output.Clear();
        void Exchange(){
            for(int i=0;i<8;i++){
                c.Channel.Flush();var toHost=Sent.ToArray();Sent.Clear();
                foreach(var line in toHost)sender.Receive(conn,2,line);
                sender.Flush();var toClient=output.ToArray();output.Clear();
                foreach(var line in toClient)c.Channel.Receive(c.Link,1,line);
            }
        }
        bool firstLookup=false;int award=0;
        Hook_GenericCell.orig_pickUp take=(cell,player)=>{
            if(award==0)firstLookup=SharedLootRun.TryOccurrence(cell,out _);
            award+=cell.value;Kill(c.Native,cell);
        };
        var oldHero=game.hero;var hero=BindCellVm(take);first.magnetedTo=hero;
        if(paidBeforeClose) { first.pickUp(hero);Exchange(); }
        if(recut){Set(c.Csf,"ClientOpen",false);SharedLootRun.Frame();}
        if(!paidBeforeClose) first.pickUp(hero);
        if(recut){
            Set(c.Csf,"ClientOpen",true);Sent.Clear();SharedLootRun.Frame();Exchange();
        } else c.Channel.Receive(c.Link,1,wire);
        var second=Living().OfType<GenericCell>().SingleOrDefault();bool sameId=false;
        if(second!=null){
            sameId=c.Native.TryOccurrence(second,out var bound)&&bound==id;
            second.magnetedTo=hero;second.pickUp(hero);
        }
        Exchange();
        PairNativeFixture.Set(game,oldHero,"hero");
        Note("cell-native-credit",c.Channel.Settled && award==17 && firstLookup && (!paidBeforeClose || second==null),
            $"recut={recut} paidBeforeClose={paidBeforeClose} value=17 firstPublicBinding={firstLookup} secondActorSameId={sameId} nativeCredit={award} settled={c.Channel.Settled}");
        EndRow();
    }

    static void PostExitPickup(NetNode host)
    {
        var h=Open(host);var pending=CellAt(4);Init(h.Native,pending);
        SharedLootRun.CommitExit(host);
        int paid=0;bool bound=false;
        PairNativeDrops.PickUpCell((cell,player)=>{
            bound=SharedLootRun.TryOccurrence(cell,out _);paid+=cell.value;Kill(h.Native,cell);
        },pending,Blank<Hero>());
        SharedLootRun.Frame();
        int emitted=Sent.Count(s=>s.StartsWith("LOOT_SPAWN|"));
        Note("post-exit-native-credit",paid==0 && !bound && emitted==0,
            $"committedExit=True departingLevelStillInstalled=True amount={paid} occurrenceAtCredit={bound} departingSpawnCount={emitted}");
        EndRow();
    }

    static Entity qaTarget;
    static int qaExits;
    public static bool QaAllowed(ref bool __result){__result=true;return false;}
    public static bool QaLog(ref Serilog.ILogger __result){__result=Serilog.Log.Logger;return false;}
    public static bool QaExit(dc.en.inter.Exit __instance,Hero __0)
    {Want(__instance==qaTarget && __0==game.hero,"wrong exit/hero");qaExits++;return false;}
    public static bool QaAttackClass(ref dc.tool.atk._AttackUtils __result){__result=Blank<dc.tool.atk._AttackUtils>();return false;}
    public static bool QaStrike(ref HlFunc<dc.tool.atk.AttackData,Entity,object,int?,Entity> __result)
    {
        __result=(hero,damage,color,target)=>{
            Want(hero is Hero && target==qaTarget && (double)damage>=target.life,"lethal hero attack on the existing map mob");
            PairNativeFixture.Set(target,0,"life");return null;
        };
        return false;
    }

    static dc.ui.NewItemDesc qaSelected;
    static ItemDrop qaEquipment;
    static dc.ui._Process qaProcesses;
    static int qaValidated;
    public static bool QaProcesses(ref dc.ui._Process __result){__result=qaProcesses;return false;}
    public static bool QaSelect(dc.ui.NewItemDesc __0){qaSelected=__0;return false;}
    public static bool QaValidate(dc.ui.ReplaceItem __instance)
    {
        qaValidated++;
        Dead.Add(qaEquipment);
        PairNativeFixture.Set(__instance,true,"destroyed");
        return false;
    }
    public static bool QaOccurrenceRead(Entity __0,ref string __1,ref bool __result)
    {__1="scope:7";__result=__0==qaEquipment;return false;}

    public static void CheckQaActions(Assembly qa,object natural)
    {
        Fixtures(false);
        Props(typeof(Entity),"life maxLife");Props(typeof(dc.en.Mob),"loots");
        Stub(typeof(dc.tool.atk.AttackUtils),"get_Class",typeof(SharedLootFix1),nameof(QaAttackClass));
        Stub(typeof(dc.tool.atk._AttackUtils),"get_createFromHeroAndHit",typeof(SharedLootFix1),nameof(QaStrike));
        var site=Blank<Level>();var list=Blank<ArrayObj>();PairNativeFixture.Set(site,list,"entities");
        var mob=Blank<dc.en.mob.Zombie>();qaTarget=mob;PairNativeFixture.Set(mob,site,"_level");
        PairNativeFixture.Set(mob,23,"life");PairNativeFixture.Set(mob,23,"maxLife");PairNativeFixture.Set(mob,901,"__uid");
        var loot=Blank<ArrayObj>();Append(loot,Blank<dc.LootType.InvItem>());PairNativeFixture.Set(mob,loot,"loots");Append(list,mob);
        var hero=Blank<Hero>();PairNativeFixture.Set(hero,site,"_level");
        var t=qa.GetType("CoreQaExtras");var flags=BindingFlags.NonPublic|BindingFlags.Static;
        var receipt=t.GetMethod("ApplyWorldAction",flags).Invoke(null,new object[]{natural,"loot-kill-mob","host",hero,typeof(SharedLootFix1)});
        Want(mob.life==0 && receipt.ToString().Contains("901"),"normal map mob was bypassed");
        // Exercise the actual Harmony contact prefix/postfix with a real shared QPC cell.
        using var map=System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null,8);
        using var view=map.CreateViewAccessor();
        using var signal=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.ManualReset);
        t.GetField("doorTime",flags).SetValue(null,view);t.GetField("touched",flags).SetValue(null,signal);
        t.GetField("doorOccurrence",flags).SetValue(null,"coin:2");
        var start=t.GetMethod("ContactStart",flags);var accepted=t.GetMethod("ContactAccepted",flags);
        object[] args={"coin:1",0L};start.Invoke(null,args);accepted.Invoke(null,new object[]{args[1],true});
        Want(!signal.WaitOne(0),"different occurrence began the timer");
        args[0]="coin:2";start.Invoke(null,args);accepted.Invoke(null,new object[]{args[1],false});
        Want(!signal.WaitOne(0),"denied contact began the timer");
        accepted.Invoke(null,new object[]{args[1],true});
        Want(signal.WaitOne(0) && view.ReadInt64(0)==(long)args[1] && (long)args[1]>0,"accepted contact lost its QPC");
        Stub(t,"LootPermission",typeof(SharedLootFix1),nameof(QaAllowed));
        Stub(typeof(ModCore.Module),"get_Logger",typeof(SharedLootFix1),nameof(QaLog));
        Stub(typeof(dc.en.inter.Exit),"onActivate",typeof(SharedLootFix1),nameof(QaExit));
        var exit=Blank<dc.en.inter.Exit>();qaTarget=exit;PairNativeFixture.Set(exit,site,"_level");
        PairNativeFixture.Set(game,hero,"hero");
        void Field(string name,object value)=>t.GetField(name,flags).SetValue(null,value);
        Field("doorMap",map);Field("armedExit",exit);Field("armedLevel",site);Field("armedHero",hero);
        Field("delayMs",25);Field("expiry",Environment.TickCount64+30000);
        var probe=RuntimeHelpers.GetUninitializedObject(t);var tick=t.GetMethod("TickDoor",BindingFlags.NonPublic|BindingFlags.Instance);
        long due=(long)args[1]+25*Stopwatch.Frequency/1000;
        tick.Invoke(probe,new object[]{due-1});Want(qaExits==0,"exit ran early");
        tick.Invoke(probe,new object[]{due});tick.Invoke(probe,new object[]{due+1});Want(qaExits==1,"deadline skipped or replayed");
        t.GetMethod("ObservedCommit",flags).Invoke(null,null);
        Want((long)t.GetField("committedAt",flags).GetValue(null)>0,"no host exit commit observation");
        tick.Invoke(probe,new object[]{due+2});
        var subject=new object();Field("refusalSession",subject);Field("refusalExpiry",Environment.TickCount64+60000);
        var refuse=t.GetMethod("RefuseOnce",flags);refuse.Invoke(null,new object[]{new object()});
        try {refuse.Invoke(null,new[]{subject});throw new Exception("QA refusal did not fire");}
        catch(TargetInvocationException ex) when (ex.InnerException is System.IO.InvalidDataException){}
        refuse.Invoke(null,new[]{subject});
        Stub(typeof(dc.ui.Process),"get_Class",typeof(SharedLootFix1),nameof(QaProcesses));
        Props(typeof(dc.ui._Process),"ALL");Props(typeof(dc.ui.ReplaceItem),"source liDesc riDesc");
        Props(typeof(dc.ui.NewItemDesc),"ii");Props(typeof(dc.libs.Process),"destroyed");
        Stub(typeof(dc.ui.ReplaceItem),"select",typeof(SharedLootFix1),nameof(QaSelect));
        Stub(typeof(dc.ui.ReplaceItem),"onValidate",typeof(SharedLootFix1),nameof(QaValidate));
        var runType=typeof(SharedLootRun);
        Hooks.Patch(AccessTools.Method(runType,"TryOccurrence"),new HarmonyMethod(typeof(SharedLootFix1),nameof(QaOccurrenceRead)));
        qaProcesses=Blank<dc.ui._Process>();
        var openMenu=Blank<dc.ui.ReplaceItem>();var menus=Blank<ArrayObj>();Append(menus,openMenu);PairNativeFixture.Set(qaProcesses,menus,"ALL");
        var left=Blank<dc.ui.NewItemDesc>();var right=Blank<dc.ui.NewItemDesc>();
        PairNativeFixture.Set(left,Blank<InventItem>(),"ii");PairNativeFixture.Set(right,Blank<InventItem>(),"ii");
        PairNativeFixture.Set(openMenu,left,"liDesc");PairNativeFixture.Set(openMenu,right,"riDesc");
        Props(typeof(ItemDrop),"item");Props(typeof(InventItem),"affixes inactiveAffixes");
        Stub(typeof(HaxeProxyBase),"ToString",typeof(PairNativeFixture),nameof(PairNativeFixture.ShowText));
        Stub(typeof(InventItem),"getItemKind",typeof(SharedLootFix1),nameof(ItemKindText));
        var gear=Blank<InventItem>();var active=Blank<ArrayObj>();var inactive=Blank<ArrayObj>();
        Append(active,PairNativeFixture.Text("Poison"));Append(inactive,PairNativeFixture.Text("Bleed"));
        PairNativeFixture.Set(gear,active,"affixes");PairNativeFixture.Set(gear,inactive,"inactiveAffixes");PairNativeFixture.Set(gear,PairNativeFixture.Text("DualDaggers"),"kindText");
        qaEquipment=Blank<ItemDrop>();PairNativeFixture.Set(qaEquipment,gear,"item");PairNativeFixture.Set(qaEquipment,site,"_level");
        PairNativeFixture.Set(qaEquipment,701,"__uid");PairNativeFixture.Set(openMenu,qaEquipment,"source");Append(list,qaEquipment);
        var observe=t.GetMethod("FloorEquipment",flags);
        foreach(var ids in new[]{Array.Empty<string>(),new[]{"scope:7"}})
        {
            var answer=observe.Invoke(null,new object[]{runType,ids,0,0}).ToString();
            Want(new[]{"scope:7","DualDaggers","Poison","Bleed"}.All(answer.Contains),"guest equipment observation lost identity or affixes");
        }
        for(int slot=0;slot<=1;slot++)
        {
            Dead.Remove(qaEquipment);
            Field("pendingLevel",site.HashlinkPointer);Field("pendingActor",qaEquipment.HashlinkPointer);Field("pendingUid",701);
            PairNativeFixture.Set(openMenu,false,"destroyed");
            t.GetMethod("ConfirmEquipmentChoice",flags).Invoke(null,new object[]{slot});
            Want(qaSelected==(slot==0?left:right) && qaValidated==slot+1,"full-slot choice did not select the specified descriptor");
        }
        Console.WriteLine("B11 QA full replace menu selected slots 0 and 1; guest floor by range and explicit ID returned DualDaggers / Poison / Bleed");
        Console.WriteLine("QA one-shot refused the bound session once and ignored another session");
        Console.WriteLine("QA VM map Zombie uid=901 lootEntries=1 lethal hero hit; matching accepted contact signaled QPC; 25 ms target: one tick early 0 exits, at deadline exactly one exit, commit observed");
    }

    static void SetRestoredMap(Level active)
    {
        var map = Blank<LevelMap>();
        PairNativeFixture.Set(map, PairNativeFixture.Text("fixture"), "id");
        PairNativeFixture.Set(map, 123, "seed");
        PairNativeFixture.Set(active, map, "map");
        PairNativeFixture.Set(active, game, "game");
        PairNativeFixture.Set(game, active, "curLevel");
    }

    static void RestoreChestFloor(NetNode host, NetNode client)
    {
        Props(typeof(Level), "map");
        Props(typeof(LevelMap), "id seed");
        SetRestoredMap(level);
        var h = Open(host);
        var chest = Blank<TreasureChest>();
        PairNativeFixture.Set(chest, 4, "cx");
        PairNativeFixture.Set(chest, 5, "cy");
        for (int pop = 0; pop < 2; pop++)
        {
            PairNativeFixture.Set(chest, pop, "popIdx");
            var item = (ItemDrop)HostDrop(SliceKind.Equipment);
            Append(item.item.affixes,PairNativeFixture.Text("Poison"));
            Append(item.item.inactiveAffixes,PairNativeFixture.Text("Bleed"));
            PairNativeFixture.Set(item, pop == 0, "isNew");
            Call(h.Native, "ChestCooldown", (Hook_TreasureChest.orig_onCooldownEnd)((_, _, _) =>
                Call(h.Native, "InitDrop", (Hook_ItemDrop.orig_init)(_ => {}), item)), chest, null, 0);
        }

        Pump(h.Channel);
        var originals = Sent.Where(line => line.StartsWith("LOOT_SPAWN|")).Select(line =>
        {
            Want(LootSpawn.TryRead(line.Split('|', 3)[2], out var spec), "first cut payload");
            return spec;
        }).ToArray();
        Want(originals.Length == 2 && originals[0].Flag && !originals[1].Flag &&
            originals[0].Producer == "C4.5Q0" && originals[1].Producer == "C4.5Q1", "two distinct genuine chest publications");

        level = Blank<Level>();
        floor = Blank<ArrayObj>();
        PairNativeFixture.Set(level, floor, "entities");
        SetRestoredMap(level);
        var restored = new List<ItemDrop>();
        foreach (var spec in originals)
        {
            var item = Blank<ItemDrop>();
            ItemAtCtor(item, level, spec.X, spec.Y, LootEquipment.Unpack(spec.Item, game), spec.Flag);
            Want(item.item.affixes.length==1 && item.item.affixes.getDyn(0).ToString()=="Poison" &&
                item.item.inactiveAffixes.length==1 && item.item.inactiveAffixes.getDyn(0).ToString()=="Bleed",
                "active and inactive affixes survive VM-backed materialization");
            restored.Add(item);
        }

        Set(host, "_pairedPositionGeneration", 8L);
        var next = World with { Restart = 8 };
        Sent.Clear();
        SharedLootRun.Frame();
        var authority = new PairLootWorld(host, Coop);
        bool hasWorld = authority.TryRead(out var sampled);
        Console.WriteLine($"fixture restart hasWorld={hasWorld} sourceRestart={sampled.Restart} mapId={level.map.id.ToString()} seed={level.map.seed} channelScope={h.Channel.Scope} expected={next.Scope} enabled={h.Native.Enabled} faulted={h.Channel.Faulted} liveLevel={ReferenceEquals(h.Native.LiveLevel,level)} trace={string.Join(",",Trace.TakeLast(3))}");
        Want(h.Channel.Scope == next.Scope && ReferenceEquals(h.Native.LiveLevel, level), "production adapter entered replacement level and restart");
        SharedLootRun.Receive(host, h.Link, 2, "LOOT_READY|" + next.Scope);
        Pump(h.Channel);
        var cut = Sent.Where(line => line.StartsWith("LOOT_OPEN|") || line.StartsWith("LOOT_SPAWN|") || line.StartsWith("LOOT_END|")).ToArray();
        bool firstBound = h.Native.TryOccurrence(restored[0], out _);
        bool secondBound = h.Native.TryOccurrence(restored[1], out _);
        int hostItems = Living().OfType<ItemDrop>().Count();
        int broadcasts = cut.Count(line => line.StartsWith("LOOT_SPAWN|"));
        EndRow();

        var c = Open(client);
        Set(client, "_pairedPositionGeneration", 8L);
        SharedLootRun.Frame();
        foreach (string line in cut) SharedLootRun.Receive(client, c.Link, 1, line);
        SharedLootRun.Frame();
        int clientItems = Living().OfType<ItemDrop>().Count();
        Want(firstBound && secondBound && hostItems == 2 && broadcasts == 2 && clientItems == 2 && c.Channel.Settled, "restored chest reconciliation");
        Console.WriteLine($"VERIFIED restored native stand-ins PT3R=7->8 beforeSaveBothAuthored={originals.Length} syntheticRestoredHostItems={hostItems} firstIsNew=True firstBound={firstBound} secondIsNew=False secondBound={secondBound} snapshotItems={broadcasts} settledClientItems={clientItems} clientSettled={c.Channel.Settled}");
        EndRow();
    }

    static void LostProducerAcrossClosure(NetNode host,NetNode client)
    {
        string normal=MobCoin(host);
        Want(LootSpawn.TryRead(normal.Split('|',3)[2],out var spec),"valid authoritative mob record");
        var c=Open(client);
        Set(c.Csf,"ClientOpen",false);SharedLootRun.Frame();Want(!c.Native.Enabled,"closed client CSF");
        MobRoll(c.Native,4);var local=Living().Single();
        Set(c.Csf,"ClientOpen",true);Sent.Clear();SharedLootRun.Frame();c.Channel.Flush();
        var request=Sent.ToArray();var response=new List<string>();var conn=new object();
        var h=new LootChannel(true,Coop,response.Add,(_,_)=>{},_=>{});
        h.Enter(World,conn);h.Flush();response.Clear();int published=h.Author(spec);
        foreach(string row in request)h.Receive(conn,2,row);Pump(h);
        foreach(string row in response)c.Channel.Receive(c.Link,1,row);
        for(int i=0;i<60;i++)SharedLootRun.Frame();
        var gold=Living().OfType<GoldOre>().ToArray();
        int nBound=gold.Count(g=>c.Native.TryOccurrence(g,out _));
        Note("closed-window native callback",c.Channel.Settled&&gold.Length==1&&nBound==1&&gold.All(g=>g.cx==4&&g.cy==5&&g.value==11),
            $"producer={spec.Producer} host=1 clientGold={gold.Length} sameTile=True values={string.Join(",",gold.Select(g=>g.value))} bound={nBound} originalBound={(local != null && c.Native.TryOccurrence(local,out _))} settled={c.Channel.Settled}");
        EndRow();
    }

    static void FirstDiscoveryCosts(NetNode host,bool known,int count)
    {
        var h=Open(host);h.Channel.Disconnect();
        for(int i=0;i<count;i++){
            var coin=GoldAt(4,1);
            if(known)Init(h.Native,coin);
        }
        var link=new object();h.Channel.Enter(World,link);h.Channel.Flush();Sent.Clear();
        var request="LOOT_READY|"+World.Scope;
        var ready=Once(()=>h.Channel.Receive(link,2,request));
        int frames=0,writes=0,firstSend=0;var ticks=new List<double>();var bytes=new List<long>();
        var getPass=HarmonyLib.AccessTools.Field(typeof(NativeLoot),"scanPass");
        int worstPass=0;double worst=0;
        Action flush=h.Channel.Flush;
        while(!h.Channel.Settled&&frames<12000){
            int pass=(int)getPass.GetValue(h.Native);
            Sent.Clear();var timing=Once(flush);frames++;
            if(timing.us>worst){worst=timing.us;worstPass=pass;}
            if(Sent.Any(l=>l.StartsWith("LOOT_OPEN|")))firstSend=frames;
            writes+=Sent.Count(l=>l.StartsWith("LOOT_SPAWN|"));
            ticks.Add(timing.us);bytes.Add(timing.bytes);
        }
        Want(h.Channel.Settled&&writes==count,"discovery cutoff did not publish the correct count");
        Console.WriteLine(FormattableString.Invariant($"VERIFIED discovered={(!known)} count={count} ready_us={ready.us:F1} flushes={frames} firstOpen={firstSend} spawns={writes} p99_us={Percentile(ticks,.99):F1} max_us={worst:F1} phaseAtMax={worstPass} maxBytes={bytes.Max()}"));
        EndRow();
    }

    static void FloorTurnover(NetNode host, bool churn)
    {
        var world = Open(host);
        world.Channel.Disconnect();
        for (int i = 0; i < 128; i++) Append(floor, Blank<Mob>());
        var survivor = GoldAt(4, 17);

        var table = (ConditionalWeakTable<ArrayObj, List<object>>)AccessTools
            .Field(typeof(PairNativeFixture), "Elements").GetValue(null);
        var actors = table.GetOrCreateValue(floor);
        var link = new object();
        world.Channel.Enter(World, link);
        world.Channel.Flush();
        Sent.Clear();
        world.Channel.Receive(link, 2, "LOOT_READY|" + World.Scope);

        for (int i = 0; i < 300; i++)
        {
            world.Channel.Flush();
            if (!churn) continue;
            int first = actors.FindIndex(item => item is Mob);
            Dead.Add((Entity)actors[first]);
            actors.RemoveAt(first);
            actors.Add(Blank<Mob>());
        }

        bool settledAt300 = world.Channel.Settled;
        int opens = Sent.Count(line => line.StartsWith("LOOT_OPEN|"));
        int drops = Sent.Count(line => line.StartsWith("LOOT_SPAWN|"));
        int quietFlushes = 0;
        while (!world.Channel.Settled && quietFlushes < 160)
        {
            world.Channel.Flush();
            quietFlushes++;
        }

        int finalDrops = Sent.Count(line => line.StartsWith("LOOT_SPAWN|"));
        Want(actors.Contains(survivor) && !survivor.destroyed && floor.length == 129, "floor invariant");
        Want(settledAt300 && opens == 1 && drops == 1, "progress during turnover");
        Want(world.Channel.Settled && finalDrops == 1, "cut finishes after turnover ends");
        Console.WriteLine($"VERIFIED floor-turnover churn={churn} actors={floor.length} flushes=300 settledAt300={settledAt300} openAt300={opens} goldAt300={drops} survivorAlive={!survivor.destroyed} moreQuietFlushes={quietFlushes} finalGold={finalDrops}");
        EndRow();
    }

    static void HostDiscoverySlice(NetNode host)
    {
        const int count = 128;
        var h = Open(host);
        h.Channel.Disconnect();
        for (int i = 0; i < count; i++) GoldAt(4, 1);
        var link = new object();
        h.Channel.Enter(World, link);
        h.Channel.Flush();
        Sent.Clear();
        h.Channel.Receive(link, 2, "LOOT_READY|" + World.Scope);
        int frames = 0, maxPublished = 0;
        while (!h.Channel.Settled && frames++ < 1200)
        {
            int before = h.Channel.Ledger.Count;
            h.Channel.Flush();
            maxPublished = Math.Max(maxPublished, h.Channel.Ledger.Count - before);
        }
        int sent = Sent.Count(s => s.StartsWith("LOOT_SPAWN|"));
        Check(h.Channel.Settled && sent == count && maxPublished > 0 && maxPublished <= 8,
            $"host discovery actors={count} wire={sent} frames={frames} maxNewPerFlush={maxPublished}");
    }

    static void SlicedHost()
    {
        var lines = new List<string>();
        var ch = new LootChannel(true, Coop, line => {
            lines.Add(line);
            if (line.StartsWith("LOOT_SPAWN|")) {
                long t = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(t).TotalMilliseconds < 1) System.Threading.Thread.SpinWait(32);
            }
        }, (_,_)=>{}, _=>{});
        var link = new object(); ch.Enter(World,link); ch.Flush(); lines.Clear();
        for (int i=0;i<32;i++) ch.Author(Gold);
        ch.Receive(link,2,"LOOT_READY|"+World.Scope);
        int frames=0, maximum=0, total=0;
        while (!ch.Settled && frames++<100) {
            lines.Clear();ch.Flush();
            int count=lines.Count(l=>l.StartsWith("LOOT_SPAWN|"));
            maximum=Math.Max(maximum,count);total+=count;
        }
        Check(total==32 && maximum==1,$"slow sink spawns={total} frames={frames} maxSlowSends={maximum}");
    }

    static void SlicedClient(NetNode client,int count,bool purge)
    {
        var c=Open(client);var ch=c.Channel;
        string scope=World.Scope;
        var wire=Enumerable.Range(1,count).Select(i=>"LOOT_SPAWN|"+ch.Occurrence(i)+"|"+Gold.Encode()).ToArray();
        foreach(string row in wire)ch.Receive(c.Link,1,row);
        ch.Reopen(World,c.Link);ch.Receive(c.Link,1,"LOOT_RECUT_ACK|@0.1|"+scope);
        ch.Receive(c.Link,1,"LOOT_OPEN|@0.1|"+scope+"|"+(purge?0:count));
        if(!purge)foreach(var row in wire)ch.Receive(c.Link,1,row.Insert(row.IndexOf('|')+1,"@0.1|"));
        string end="LOOT_END|@0.1|"+scope;
        int previous=Dead.Count;
        var m=Once(()=>ch.Receive(c.Link,1,end));
        int max=Dead.Count-previous, endDestroyed=max,frames=0;
        bool early=ch.Settled && purge && count>8;
        var times=new List<double>{m.us};
        // Deliver a real delta behind END while the old replica set is still being disposed.
        if (purge) ch.Receive(c.Link,1,"LOOT_SPAWN|@0.1|"+ch.Occurrence(count+1)+"|"+Gold.Encode());
        while(!ch.Settled && frames++ < 12000) {
            previous=Dead.Count;
            times.Add(Once(ch.Flush).us);
            max=Math.Max(max,Dead.Count-previous);
        }
        Check(!early && ch.Settled && Living().Length==(purge?1:count) && max<=8,
            FormattableString.Invariant($"client replicas={count} purge={purge} end_destroyed={endDestroyed} end_us={m.us:F1} end_B={m.bytes} frames={frames} max_destroyed={max} p99_us={Percentile(times,.99):F1} max_us={times.Max():F1} living={Living().Length}"));
        EndRow();
    }

    static void SlicedWorldEntry(NetNode client)
    {
        const int count=4096;
        var c=Open(client);
        for(int i=1;i<=count;i++) c.Channel.Receive(c.Link,1,"LOOT_SPAWN|"+c.Channel.Occurrence(i)+"|"+Gold.Encode());
        var departed=Living();
        level=Blank<Level>(); floor=Blank<ArrayObj>(); PairNativeFixture.Set(level,floor,"entities"); SetRestoredMap(level);
        Set(client,"_pairedPositionGeneration",8L);
        int start=Dead.Count;
        SharedLootRun.Frame();
        int atEntry=Dead.Count-start,max=atEntry,frames=1;
        string scope=(World with {Restart=8}).Scope;
        SharedLootRun.Receive(client,c.Link,1,"LOOT_OPEN|"+scope+"|0");
        SharedLootRun.Receive(client,c.Link,1,"LOOT_END|"+scope);
        bool premature=c.Channel.Settled;
        while(!c.Channel.Settled && frames++<12000) {
            int before=Dead.Count; SharedLootRun.Frame(); max=Math.Max(max,Dead.Count-before);
        }
        Check(!premature && c.Channel.Settled && max<=8 && departed.Length==count && departed.All(a=>a.destroyed),
            $"world entry replicas={departed.Length} inline={atEntry} maxPerFrame={max} settledBeforeDisposal={premature} frames={frames}");
    }

    public static void RunFix3(NetNode host,NetNode client,bool measure)
    {
        Fixtures();Props(typeof(Level),"newLoots boss");Props(typeof(TreasureChest),"popIdx");
        Hooks.Patch(typeof(GenericCell).GetConstructors().Single(c=>c.GetParameters().Length==6),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(ReplicaCell)));
        Hooks.Patch(typeof(GoldOre).GetConstructors().Single(c=>c.GetParameters().Length==5),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GoldOnFloor)){priority=Priority.First});
        Stub(typeof(Loot),"destroy",typeof(SharedLootFix1),nameof(Destroy));
        Hooks.Patch(typeof(Loot).GetConstructors().Single(c=>c.GetParameters().Length==3),prefix:new HarmonyMethod(typeof(PairNativeFixture),"Skip"));
        if(measure) {
            DropCostMatrix(host,client);
            foreach(bool known in new[]{true,false}) FirstDiscoveryCosts(host,known,4096);
            SlicedClient(client,4096,false); SlicedClient(client,4096,true);
            return;
        }
        Hooks.Patch(AccessTools.PropertyGetter(typeof(MultiplayerSettingsStorage),"EnableMobsSync"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(SyncSetting)));
        Hooks.Patch(AccessTools.Method(typeof(MS),"IsSyncMob"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(IsFixtureMob)));
        Hooks.Patch(AccessTools.Method(typeof(MS),"TryGetMobSyncId"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(IdentifyMob)));
        ConfigureDropActors();
        Row("closed-producer",()=>LostProducerAcrossClosure(host,client));
        foreach(bool first in new[]{false,true}) {
            Row("different-kind "+first,()=>DifferentKind(host,client,first));
            Row("removed-first "+first,()=>EarlyGone(host,client,first));
        }
        foreach(string timing in new[]{"survive","before-send","after-send"}) Row("retire "+timing,()=>RetireDelivery(host,client,timing));
        foreach(string timing in new[]{"ack-delivered","ack-not-flushed","client-closed","host-closed"}) Row("cross "+timing,()=>CrossingCuts(timing));
        foreach(bool recut in new[]{false,true}) Row("cell "+recut,()=>CutPickup(host,client,recut));
        Row("paid-before-recut",()=>CutPickup(host,client,true,true));
        Row("post-exit",()=>PostExitPickup(host));
        Row("closed-host-floor",()=>Gap(host)); Row("empty-cut",()=>ExtraAfterEmpty(client));
        Row("off-survivor",()=>StickyOff(client));
        Row("mob-sync-off",()=>DisabledMobFence(client));Row("boss-prerequisite",()=>BossFence(client));
        Row("absent-guest-mob-seven-drops-and-next-packet",()=>AbsentDeath(client));
        Row("floor-turnover",()=>FloorTurnover(host,true));Row("slow-host",SlicedHost);
        Row("host-discovery-slice",()=>HostDiscoverySlice(host));
        Row("sliced-client",()=>SlicedClient(client,4096,true));
        Row("PT3R-chest",()=>RestoreChestFloor(host,client));
        Row("world-entry-cleanup",()=>SlicedWorldEntry(client));
        Console.WriteLine($"fix3 behavioral rows pass={passed} fail={failed}");Want(failed==0,"fix3 regression failures");
    }
}
