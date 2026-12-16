using System;
using System.Collections;
using System.Linq;
using System.IO;
using System.Text.Json;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hl.types;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Level=dc.pr.Level;

public static partial class SharedLootFix1
{
    static int bossEffects, exitEffects, storyAwards;
    public static bool RecordStoryAward(char __1)
    {
        Want(__1 == 'T', "incorrect finisher marker");
        storyAwards++;
        return false;
    }
    static bool throneReward;
    static Mob registered;
    static Entity nativeExit;
    public static bool SpawnBoss(string __0,ref Mob __result)
    {
        Want(__0 == (throneReward ? "dc.en.mob.boss.KingsHand" : "dc.en.mob.boss.Beholder"),
            "registry requested the wrong native boss");
        registered = throneReward ? Blank<dc.en.mob.boss.KingsHand>() : Blank<dc.en.mob.boss.Beholder>();
        PairNativeFixture.Set(registered,level,"_level");
        PairNativeFixture.Set(registered,43,"net");
        __result=registered;
        return false;
    }
    public static bool ApplyBoss(){bossEffects++;return false;}
    public static bool FindNativeExit(ref Entity __result){__result=nativeExit;return false;}
    public static bool Transition(){exitEffects++;return false;}
    static void NativeFixtureExit()
    {
        Props(typeof(Exit),"destLevel"); Props(typeof(dc.String),"length");
        nativeExit=Blank<Exit>();
        PairNativeFixture.Set(nativeExit,level,"_level");
        PairNativeFixture.Set(nativeExit,PairNativeFixture.Text("next"),"destLevel");
    }
    static int doorCells;
    public static bool CollectDoorCell(GenericCell __instance,Hero __0)
    {
        Hook_GenericCell.orig_pickUp reward=(v,h)=>{h.cells+=v.value;doorCells+=v.value;KillAt(peer,v);};
        pairHooks["Hook_GenericCell.pickUp"].DynamicInvoke(reward,__instance,__0);
        return false;
    }
    static void OtherGame(string row)
    {
        if(row=="Restart"){RestartFloor();return;}
        SeatOn(peer);
        Stub(typeof(LevelExitSync),"FindExitTargetByCoordinates",typeof(SharedLootFix1),nameof(FindNativeExit));
        Stub(typeof(LevelExitSync),"TriggerExitTransition",typeof(SharedLootFix1),nameof(Transition));
        var exits=Blank<LevelExitSync>();Set(exits,"_log",Serilog.Log.Logger);Set(exits,"_pairDoor",new PairDoorWindow());
        var hero=Blank<Hero>();NativeFixtureExit();
        void ConsumeExit()=>AccessTools.Method(typeof(LevelExitSync),"ConsumeExitTransitionCommits").Invoke(exits,new object[]{peer.Net,hero,level});
        string commit="EXITCOMMIT|6|4|5|fixture|next";
        if(row=="SameFrameDoor"){
            hero=RoleHero(peer);
            PairNativeFixture.Set(hero,level,"_level");
            Roll(peer,SliceKind.Cell);Roll(server,SliceKind.Cell);
            SeatOn(peer);
            var local=Living().OfType<GenericCell>().Single();
            Hooks.Patch(AccessTools.Method(typeof(GenericCell),"pickUp"),
                prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(CollectDoorCell)){priority=Priority.First+100});
            local.pickUp(hero);KillAt(peer,local);
            var spawn=FrameLines(server).Single();
            Want(spawn.StartsWith("LOOT_SPAWN|") && !local.destroyed && doorCells==0,"one native contact before SPAWN");
            Ingress(peer,spawn);Ingress(peer,commit);
            Want(peer.Net.RunOneReceive(false)==spawn && peer.Net.RunOneReceive(false)==commit,"same-drain SPAWN then EXITCOMMIT");
            ConsumeExit();
            int early=exitEffects;
            SharedLootRun.Frame();ConsumeExit();
            DeliverPickup(peer);ConsumeExit();
            Result(early==0 && doorCells==17 && exitEffects==1,
                $"same drain firstTransitions={early} cells={doorCells} finalTransitions={exitEffects}");
            return;
        }
        if(row is "Boss" or "BossAnimation" or "BossReward"){
            // The Throne turret finisher can arrive before the actor. Count the native grant behind the real ledger.
            throneReward = row == "BossReward";
            string bossType = throneReward ? "dc.en.mob.boss.KingsHand" : "dc.en.mob.boss.Beholder";
            if (throneReward)
            {
                MS.SelectStoryRewardRun(peer.Net, ticket.Run);
                Stub(typeof(MS), "GrantStoryReward", typeof(SharedLootFix1), nameof(RecordStoryAward));
            }
            AccessTools.Field(typeof(MS),"s_levelIdentityReady").SetValue(null,true);
            Props(AccessTools.PropertyGetter(typeof(Level),"ftime").DeclaringType,"ftime");
            Props(typeof(Mob),"type");
            Props(typeof(Level),"entitiesByClass"); Props(typeof(Entity),"onDieDone");
            Stub(typeof(MS),"TryCreateClientMobReplica",typeof(SharedLootFix1),nameof(SpawnBoss));
            Stub(typeof(MS),"RunClientAuthoritativeBossDeath",typeof(SharedLootFix1),nameof(ApplyBoss));
            Hooks.Patch(AccessTools.Method(typeof(NetNode),"TryHandleMobTrafficLineCore"),prefix:new HarmonyMethod(typeof(CoopSyncFixes),"ValidateWireReceive"),
                postfix:new HarmonyMethod(typeof(CoopSyncFixes),"PreserveWireRelay"),finalizer:new HarmonyMethod(typeof(CoopSyncFixes),"ReleaseWireReceive"));
            string nonce=ConnectionNonce();
            string prefix=$"MOBEPOCH|{ticket.Run},{ticket.Epoch},{ticket.Generation},{ticket.Floor},{nonce}|";
            string death=prefix+MobWireCodec.BuildMobDieLine(
                new NetNode.MobDie(1,43,4,5,23,bossType,throneReward ? 'T' : default)).TrimEnd();
            string reg=prefix+MobWireCodec.BuildMobRegistryLine(23,
                new[]{new NetNode.MobRegistryEntry(43,23,bossType,4,5,
                    throneReward ? new NetNode.MobSpawn(1,4,5,1,"KingsHand",null) : default)}).TrimEnd();
            string stale="LOOT_SPAWN|"+peer.Channel.Occurrence(31)+"|"+Gold.Encode();
            string animation = null;
            if (row == "BossAnimation")
            {
                SeatOn(server);
                Init(server.Native,GoldAt(30,37));
                stale = FrameLines(server).Single(line => line.StartsWith("LOOT_SPAWN|"));
                Set(server.Net,"_realtimePacketBudget",new DeadCellsMultiplayerMod.Network.NetPacketBudget(96*1024,16.0));
                server.Net.SendAnim("idle",0,true);
                animation = readWire(true).Single(line => line.StartsWith("ANIM|"));
            }
            foreach(var record in new[]{death,throneReward ? death : null,commit,stale,animation,reg})
                if(record != null) Ingress(peer,record);
            Want(peer.Net.RunOneReceive(false)==death,"framed boss death");MS.ConsumeIncomingMobDies(peer.Net);
            if (throneReward)
            {
                Want(storyAwards == 1, "story reward missed before delayed registry");
                Want(peer.Net.RunOneReceive(false) == death, "duplicate reward frame");
                MS.ConsumeIncomingMobDies(peer.Net);
                Want(storyAwards == 1, "repeated MOBDIE paid twice");
            }
            var unresolved=(IList)AccessTools.Field(typeof(MS),"s_unresolvedBossDies").GetValue(null);
            Want(unresolved.Count==1,"missing native boss");
            Want(peer.Net.RunOneReceive(false)==commit,"exit intake");ConsumeExit();
            int early=exitEffects;
            Console.WriteLine($"OBSERVED before registry death={bossEffects} transition={early} unresolved={unresolved.Count}");
            Want(early==0&&bossEffects==0,"exit overtook missing boss");
            var retry=AccessTools.Method(typeof(MS),"RetryUnresolvedBossDies");
            retry.Invoke(null,new object[]{901d,23});
            Want(unresolved.Count==1,"same-generation death expired while the exit waited");
            string taken=peer.Net.RunOneReceive(false);
            Want(taken==reg,"fenced registry was not admitted");
            MS.ConsumeIncomingMobRegistry(peer.Net);
            Want(registered!=null,"registry did not create its native actor");
            retry.Invoke(null,new object[]{920d,23});
            ConsumeExit();string last=peer.Net.RunOneReceive(false);
            bool animationInOrder = animation == null || peer.Net.RunOneReceive(false) == animation;
            if (throneReward)
            {
                Want(storyAwards == 1, "registry retry repeated story payout");
                Console.WriteLine($"BossReward deathsReceived=2 awards={storyAwards} nativeDeaths={bossEffects} earlyExits={early} exits={exitEffects}");
            }
            Result(bossEffects==1&&exitEffects==1&&last==stale&&animationInOrder&&Living().Length==0&&unresolved.Count==0,
                $"after registry death={bossEffects} transition={exitEffects} unresolved={unresolved.Count} oldActors={Living().Length}");
            return;
        }
        SeatOn(server);
        for(int i=0;i<29;i++){var g=(Gem)HostDrop(SliceKind.Gem);PairNativeFixture.Set(g,13,"value");Init(server.Native,g);}
        PumpGame();SeatOn(peer);var lastGem=Living().Last();
        if(row=="GemOff"){Ingress(peer,"LOOT_OFF|"+peer.Pair.CoopId);peer.Net.RunOneReceive(false);}
        else {Ingress(peer,commit);Want(peer.Net.RunOneReceive(false)==commit,"exit receipt");ConsumeExit();Want(exitEffects==1,"accepted exit");}
        int immediate=Contact(peer,Living().First()).Money;
        SharedLootRun.Frame();Want(!lastGem.destroyed,"need surviving replica");int later=Contact(peer,lastGem).Money;
        Result(immediate==0&&later==0,$"{row} boundaryMoney={immediate} nextFrameMoney={later} hooks={peer.Native.Hooks.Count}");
    }

    static string ConnectionNonce()
    {
        using var doc=JsonDocument.Parse(Convert.FromBase64String(peerId.Trim().Split('|').Last()));
        return doc.RootElement.GetProperty("nonce").GetString();
    }
    sealed record SavedItem(int Uid,int Perma,bool Fresh);
    static readonly SavedItem[] chestFloor={new(131,8001,true),new(132,8002,false)};
    static ItemDrop FloorItem(SavedItem s)
    {
        var d=(ItemDrop)HostDrop(SliceKind.Equipment);
        PairNativeFixture.Set(d,s.Uid,"__uid");PairNativeFixture.Set(d,s.Fresh,"isNew");PairNativeFixture.Set(d.item,s.Perma,"permanentId");
        return d;
    }
    static ItemDrop[] ChestPops()
    {
        SeatOn(server);
        return chestFloor.Select((s,i)=>{
            var chest=Blank<TreasureChest>();PairNativeFixture.Set(chest,4,"cx");PairNativeFixture.Set(chest,5,"cy");PairNativeFixture.Set(chest,i,"popIdx");
            var d=FloorItem(s);
            Call(server.Native,"ChestCooldown",(Hook_TreasureChest.orig_onCooldownEnd)((_,_,_)=>Call(server.Native,"InitDrop",(Hook_ItemDrop.orig_init)(_=>{}),d)),chest,null,0);
            return d;
        }).ToArray();
    }
    static HeroRecord SavedHero(PlayerId id)=>new(1,id.Value,new(new(1,2,2,[1]),["fixture"],1,10,1,71,100,2,3,4,1,0,1,new(1,3,4,5,6,7,8),new([1],[])));
    static ItemDrop[] loadedActors;
    public static void LoadConfirmedFloor()
    {
        var pair=server.Pair;
        // The native original supplies the decoded test world. The launch hook arms
        // the confirmed PAIR revision before decode, as it does on a cold LoadSave.
        Hook_Main.orig_launchGame decode=(_,_,_,_)=>{
            var bytes=pair.Content(PairStore.World);
            pair.RememberLoadedLootFloor();
            loadedActors=JsonSerializer.Deserialize<SavedItem[]>(bytes).Select(FloorItem).ToArray();
            pair.RestoreLocal(123,9,(_,r)=>Want(r.Player==pair.Players.Local.Value,"restored local hero"),bank=>Want(bank==10,"restored floor bank"));
        };
        AccessTools.Method(typeof(LobbySession),"LaunchAfterPairCheckpoint").Invoke(null,
            new object[]{decode,null,Blank<LaunchMode.LoadSave>(),null,null,server.Net,null,false});
    }
    static void ColdGame(int generation,string path)
    {
        SeatOn(server);var pair=server.Pair;
        ItemDrop[] actors;
        if(generation==1){PumpGame();actors=ChestPops();}
        else{
            actors=loadedActors;
            SharedLootRun.Frame();
        }
        if(generation<=2){
            var summary=new PairSummary("fixture",123,9,0,false,DateTimeOffset.UnixEpoch.ToString("O"),2,1){LootOrigins=SharedLootRun.SaveOrigins("fixture")};
            Want(server.Net.PairCheckpointReady,"real PAIR checkpoint unavailable");
            byte[] image=JsonSerializer.SerializeToUtf8Bytes(actors.Select(d=>new SavedItem(d.__uid,d.item.permanentId,d.isNew)).ToArray());
            pair.Save(image,summary,SavedHero(pair.Players.Local),loot:new(1,pair.LootRevision,10),
                proof:new(Guid.NewGuid(),PairFiles.Hash(SavedHero(pair.Players.Peer).Encode())));
            pair.ConfirmPeer(pair.Players.Peer,pair.CoopId,9,123,pair.PendingChallenge.Value,SavedHero(pair.Players.Peer).Encode());pair.Flush();
            var head=pair.Store.Head;peer.Pair.Store.Import(head.Hash,head.Header,head.Files);peer.Pair.Store.Reconcile(head.Hash);
            Console.WriteLine($"OBSERVED cold generation={generation} atSaveSettled={server.Channel.Settled} physicalItems={actors.Length} confirmedOrigins={head.Manifest.Summary.LootOrigins?.Count??0}");
            Want(actors.Length==2&&(generation!=1||head.Manifest.Summary.LootOrigins?.Count==2),"initial confirmed chest floor");
        }else{
            PumpGame();SeatOn(server);int count=actors.Count(d=>server.Native.TryOccurrence(d,out _));SeatOn(peer);
            Result(count==2&&Living().Length==2,$"second cold Continue bound={count} clientPhysical={Living().Length}");
        }
    }
    static Action<Seat> restartNativeHero;
    static void RestartFloor()
    {
        var old=ChestPops();
        Ingress(server,"RESTART|ready|0|"+hostDescriptor.Sequence);
        long gen=server.Net.BeginHostRestart(123);
        Want(gen>0&&server.Net.RestartPending,"host restart not armed");
        SharedLootRun.Frame();
        foreach(var item in old)KillAt(server,item);
        server.Level=Blank<Level>();server.Floor=Blank<ArrayObj>();SeatOn(server);
        restartNativeHero?.Invoke(server);
        var restored=chestFloor.Select(FloorItem).ToArray();
        const string graph="{\"LevelId\":\"PrisonStart\",\"Seq\":25,\"PostGraphRandSeed\":53,\"Nodes\":[{\"Uid\":\"root\",\"RType\":\"start\"}]}";
        server.Net.SendLevelSeed("PrisonStart",37);
        server.Net.SendLevelGraph("PrisonStart",graph,25,53);
        var ready=new DeadCellsMultiplayerMod.PortableCore.RunLevelReady(
            hostDescriptor.SessionId,hostDescriptor.RunId,hostDescriptor.Sequence,"PrisonStart");
        Want(server.Net.FinishHostRestart(gen,ready:ready),"host seed/graph commit failed");
        var wire=readWire(true);
        foreach(string line in wire)
            if(line.StartsWith("RESTART|begin|") || line.StartsWith("LSEED|PrisonStart|") || line.StartsWith("LGRAPH|R|"))
                Ingress(peer,line);
        SeatOn(peer);
        for(int i=0;i<32 && peer.Net.RunOneReceive(false)!=null;i++){}
        var restart=peer.Net.Restart;
        long now=Environment.TickCount64;
        Want(GameDataSync.TryClaimRestart(peer.Net,now,true)&&restart.StartLoading(gen,now),
            $"client restart claim phase={restart.Phase} failure={restart.Failure} wire={string.Join(",",wire.Select(l=>l.Split('|')[0]))} seed={restart.SeedSequence} graph={restart.GraphSequence}");
        peer.Level=Blank<Level>();peer.Floor=Blank<ArrayObj>();
        Want(restart.RecordSeed(gen,restart.SeedSequence,now)&&restart.RecordGraph(gen,restart.GraphSequence,now)&&
            restart.TryCommit(gen,true,now),"client world callbacks did not commit");
        peer.Net.ClearRestartPending();
        if (restartNativeHero != null) { SeatOn(peer); restartNativeHero(peer); }
        PumpGame();
        int bound=restored.Count(e=>server.Native.TryOccurrence(e,out _));
        Result(bound==2,$"restart generation={gen} host/client={server.Net.LootRestartGeneration}/{peer.Net.LootRestartGeneration} old floor destroyed, restored slots={bound}/2");
    }
}
