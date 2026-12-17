using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using Bytes=dc.haxe.io.Bytes;

// Extension of the archived SL4 four-actor, three-process floor test. The
// native serializer and PAIR door are the same. Since protocol 110 the proposal
// must wait for a live CSF scope and an acknowledged money and hero cut.
public static partial class SharedLootFix1
{
    static int coldWrites;
    static readonly Dictionary<Seat,(dc.User User,GameData Data,Hero Hero)> coldPlayers=new();

    public static void ColdBoot()
    {
        fullProtocol=true;
        GameBoot();
        Props(typeof(Game),"user");
        Props(typeof(Hero),"inventory");
        Props(typeof(Inventory),"items");
        Props(typeof(dc.User),"mainGame mainGameData userId deathMoney deathCells deathItem heroSkin heroHeadSkin bossRuneActivated");
        Props(typeof(GameData),"money mainLevel cells healings life maxLife tacticTier brutalityTier survivalTier curseCounter inventory blueprints itemPermaId gameSeed curRunId isCustom heroInfection infectionTier trapHitCount killCount maxKillCount corruptedHealingKillCount debt perkResetCount");
        Props(typeof(Bytes),"b length");
        Hooks.Patch(typeof(Inventory).GetConstructors().Single(c=>c.GetParameters().Length==0),
            prefix:new HarmonyMethod(typeof(PairNativeFixture),nameof(PairNativeFixture.Skip)));
        Stub(typeof(Hero),"hudSetMoney",typeof(PairNativeFixture),nameof(PairNativeFixture.Skip));
        Stub(typeof(NativeHero),"Capture",typeof(SharedLootFix1),nameof(ColdPersonal));
        Stub(typeof(SharedLootRun),"RetrySave",typeof(SharedLootFix1),nameof(ColdRetry));
        switchNativeSeat=seat=>{
            if(!coldPlayers.TryGetValue(seat,out var player))
            {
                player=(Blank<dc.User>(),Blank<GameData>(),Blank<Hero>());
                PairNativeFixture.Set(player.User,game,"mainGame");
                PairNativeFixture.Set(player.Data,PairNativeFixture.Text("fixture"),"mainLevel");
                PairNativeFixture.Set(player.Data,123,"gameSeed");
                PairNativeFixture.Set(player.Data,9,"curRunId");
                PairNativeFixture.Set(player.Data,70,"money");
                PairNativeFixture.Set(player.Hero,seat.Level,"_level");
                var inventory=Blank<Inventory>();
                PairNativeFixture.Set(inventory,Blank<dc.hl.types.ArrayObj>(),"items");
                PairNativeFixture.Set(player.Hero,inventory,"inventory");
                coldPlayers.Add(seat,player);
            }
            PairNativeFixture.Set(game,player.User,"user");
            PairNativeFixture.Set(game,player.Data,"data");
            PairNativeFixture.Set(game,player.Hero,"hero");
        };
    }

    static bool ColdPersonal(PlayerId __0,ref HeroRecord __result)
    {
        Want(__0==activeSeat.Pair.Players.Local,"wrong local capture");
        if(activeSeat==peer) peerNativeCaptures++;
        __result=SavedHero(__0);
        return false;
    }

    static void ProjectCold(PairSession pair)
    {
        game.data.money=pair.Host?7:211;
        pair.RestoreLocal(123,9,(id,record)=>Want(id.Value==record.Player,"restored hero"),
            bank=>SharedLootRun.RestoreBank(pair,game,bank));
        Want(game.data.money==70 && !pair.AwaitingLootHero,"cold projection");
    }

    public static void LoadColdFloor()
    {
        var pair=server.Pair;
        Hook_Main.orig_launchGame decode=(_,_,_,_)=>{
            byte[] image=pair.Content(PairStore.World);
            pair.RememberLoadedLootFloor();
            reviewLoaded=JsonSerializer.Deserialize<EvidenceDrop[]>(image).Select(DropImage).ToArray();
            ProjectCold(pair);
        };
        AccessTools.Method(typeof(LobbySession),"LaunchAfterPairCheckpoint").Invoke(null,
            new object[]{decode,null,Blank<LaunchMode.LoadSave>(),null,null,server.Net,null,false});
    }

    static void ColdRequest()
    {
        SeatOn(server);
        string previous=server.Pair.Revision;
        PairNativeIO.Save((u,d)=>throw new Exception("synchronous lobby save"),game.user,false);
        Want(server.Pair.PendingChallenge==null && server.Pair.Revision==previous &&
            Get<bool>(server.Run,"saveRequested"),"the writer must defer without a capture");
    }

    static bool ColdRetry(dc.User __0,bool __1)
    {
        var pair=server.Pair;
        var data=game.data;
        var hero=game.hero;
        Want(activeSeat==server && __0==game.user && !__1 && server.Channel.Settled && peer.Channel.Settled,
            "unsafe save retry");
        var physical=LootOnly().OfType<ItemDrop>().Select(d=>new EvidenceDrop(d.__uid,d.item.permanentId,d.isNew,0)).ToArray();
        Want(physical.Length==4,"save world census");
        var put=AccessTools.Method(typeof(PairNativeIO),"Put").CreateDelegate<Hook__File.hook_saveBytes>();
        PairNativeIO.Save((u,only)=>{
            PairNativeFixture.WriteModded();
            NativeProjection.WriteUser((_,_)=>{},u,null);
            NativeProjection.WriteData((_,_)=>{},data,null);
            NativeProjection.WriteHero((_,_)=>throw new Exception("unprojected hero"),hero,null);
            put((_,_)=>throw new Exception("escaped disposable PAIR"),PairNativeFixture.Text(pair.Prefix+PairStore.World),
                PairNativeFixture.ImageForReview(JsonSerializer.SerializeToUtf8Bytes(physical)));
        },__0,__1);
        coldWrites++;
        return false;
    }

    static void FinishColdWrite()
    {
        for(int i=0;i<180 && coldWrites==0;i++)
        {
            Deliver(peer,FrameLines(server));
            Deliver(server,FrameLines(peer));
        }
        SeatOn(server);
        var pair=server.Pair;
        pair.Flush();
        Want(coldWrites==1 && peerNativeCaptures==1 && pair.PendingChallenge.HasValue,
            $"one fresh paired cut writes={coldWrites} peer={peerNativeCaptures} pending={pair.PendingChallenge.HasValue} fault={server.Channel.Faulted}/{peer.Channel.Faulted}");
        var q=pair.Confirmation();
        Want(q?.LootCut!=null && NativeProjection.SawHero && NativeProjection.UserCount>0 &&
            NativeProjection.DataCount>0,"projection or proof absent");
        wireSaveDraft=q.Draft;
        Evidence($"production native writer projectedUser={NativeProjection.UserCount} data={NativeProjection.DataCount} hero={NativeProjection.SawHero} checkpointReady={server.Net.PairCheckpointReady} physical=4 waiting={pair.HasPending}");
    }

    public static void BeginColdCheckpoint()
    {
        SeatOn(server);
        for(int i=0;i<60;i++) SharedLootRun.Frame();
        bool published=CoopSyncFixes.TryReadLootEpoch(server.Net,out _);
        Want(!published && server.Channel.Scope==null && !server.Pair.NeedsRestore,"unexpected publication order");
        Evidence($"both RUNACK endpoints complete hostFrames=60 physicalEpoch={published} currentScope={server.Channel.Scope!=null} hostRestored={!server.Pair.NeedsRestore}");
        ColdRequest();
        for(int i=0;i<8;i++) SharedLootRun.Frame();
        Want(!server.Pair.HasPending && coldWrites==0 && peerNativeCaptures==0,"pre-epoch draft");
        Evidence("pre-epoch save deferred writes=0 captures=0");
        SeatOn(peer);
        peer.Pair.BeginContinue();
        ProjectCold(peer.Pair);
    }

    public static void CompleteColdCheckpoint()
    {
        AdmitDeferredPeer();
        FinishColdWrite();
    }

    public static void ColdProcess(int generation)
    {
        if(generation==1)
        {
            PumpGame(); MakeChest(); ColdRequest(); FinishColdWrite();
            var pair=server.Pair;
            var frozen=peer.Pair.FrozenHero(pair.Confirmation());
            Want(frozen!=null,"missing peer record");
            pair.ConfirmPeer(pair.Players.Peer,pair.CoopId,9,123,pair.PendingChallenge.Value,frozen.Encode());
            pair.Flush();
            var head=pair.Store.Head;
            Want(PairStore.Playable(head,out var saved) && saved.Bank==70 && head.Manifest.Summary.LootOrigins?.Count==3,"first cut");
            peer.Pair.Store.Import(head.Hash,head.Header,head.Files);
            peer.Pair.Store.Reconcile(head.Hash);
            return;
        }
        Want(generation==3,"unexpected generator");
        SeatOn(peer);
        peer.Pair.BeginContinue();
        ProjectCold(peer.Pair);
        ColdWriter("ColdWriterWireRecovered",generation);
    }
}
