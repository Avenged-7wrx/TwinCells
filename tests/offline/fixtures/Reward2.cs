using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using TwinCells.Pairs;
using TwinCells.Difficulty;

// The two game instances share a fixture process. Swap the process globals at
// each boundary, but keep separate sessions, stores, actor lists and wallets.
public static partial class PairNativeFixture
{
    static bool Reward2Item(string __0, ref InventItem __result)
    {
        __result=Blank<InventItem>(); Set(__result,__0,"rewardName"); return false;
    }

    // Keep the real SaveWorld client guard. Only the live Shared Loot floor is simulated.
    static int armedExits;
    static bool Reward2Arm(PairSession __0, ref bool __result)
    {
        __result=__0.LootRevision>0;
        if(__result) armedExits++;
        return false;
    }

    public static void RunReward2(string directory)
    {
        root=directory;
        Serilog.Log.Logger=new Serilog.LoggerConfiguration().WriteTo.Sink(endLog=new SmokeLog()).CreateLogger();
        LobbySession._log=Serilog.Log.Logger;
        InstallRunEnd(); InstallWaysOut();
        Properties(typeof(ItemDrop),"item"); Properties(typeof(GoldOre),"value"); Properties(typeof(GenericCell),"value");
        Stub(typeof(ItemDrop).GetConstructors()[0],nameof(NewItem));
        Stub(typeof(GoldOre).GetConstructors()[0],nameof(NewGold));
        Stub(typeof(GenericCell).GetConstructors()[0],nameof(NewCells));
        foreach(var type in new[]{typeof(dc.Entity),typeof(ItemDrop),typeof(GoldOre),typeof(GenericCell)})
            if(type.GetMethod("init",All|BindingFlags.DeclaredOnly) is {} init) Stub(init,nameof(Skip));
        Stub(typeof(PairNativeDrops),"BossItem",nameof(Reward2Item));
        Stub(smokeLoot,"ArmDeparture",nameof(Reward2Arm));
        int failed=0, rows=0;
        foreach(int mode in new[]{0,1})
        foreach(string route in new[]{"death","host","guest","king","away","reset","cancel","refused","title","dispose","fade","swap","swap-guest"})
        {
            string label=$"mode={mode} route={route}"; rows++;
            try { RewardCycle(mode,route); Console.WriteLine("PASS REWARD2 "+label); }
            catch(Exception e)
            {
                failed++; Console.WriteLine("FAIL REWARD2 "+label+" "+e.GetBaseException());
                foreach(var msg in endLog.Lines.TakeLast(4))Console.WriteLine("  "+msg);
            }
            finally
            {
                endLog.Lines.Clear();
                Static(typeof(PairNativeIO),"captured",null);
                foreach(var field in new[]{"restartPairNode","pausedPairGame","afterPairCheckpoint"})
                    Static(typeof(LobbySession),field,null);
                Static(typeof(LobbySession),"_launchingRestart",false);
                endWorker?.TrySetResult(); PairMode.Leave();
                LobbySession.NetRef=null; LobbySession._inActualRun=false;
                EndPump(); CoopDifficultyHooks.Session.EndRun("fixture");
                LobbySession._role=NetRole.None; RunLaunchCoordinator.OnRoleChanged(NetRole.Host,NetRole.None);
            }
        }
        foreach(var p in Buffers)Marshal.FreeHGlobal(p);
        Console.WriteLine($"REWARD2 rows={rows} failed={failed}");
        if(failed!=0) throw new Exception($"REWARD2 {failed} failures");
    }

    static void RewardCycle(int mode,string route)
    {
        bool away=route is "away" or "fade", swap=route is "swap" or "swap-guest";
        bool shared=mode==1, credits=route=="king" || away || swap, ending=credits || route=="reset";
        var s=new EndSeat("together",mode,draft:false);
        PeerInRun(s);
        using var seats=new EndPair(s);
        seats.Begin(mode);
        var host=s.Pair; var guest=seats.Other;
        var a=s.Ids.Local; var b=s.Ids.Peer;
        var ga=s.Game; var gb=Player(5); LinkWorld(gb);
        var pick=PickupHandler<Hook_GoldOre.hook_pickUp>(typeof(Hook_GoldOre.orig_pickUp));
        int capH=route=="guest"?250:500, capG=route=="guest"?500:250;
        // Keep replaying the base after a wrong amount. Protocol/fixture failures
        // still stop the row immediately, since the next launch needs a valid save.
        var misses=new List<string>();
        void Expect(bool ok,string message)
        {
            if(ok) Check(true,message);
            else { misses.Add(message); Console.WriteLine("MISMATCH "+message); }
        }
        void Focus(bool left)
        {
            var game=left?ga:gb;
            FocusRest(left?s.Net:seats.Guest,left?host:guest,game);
            LobbySession._role=left?NetRole.Host:NetRole.Client;
            LobbySession._inActualRun=true;
            PairNativeIO.RestoreReady(game,game.hero);
        }
        void Clear(Game game,int cap)
        {
            game.curLevel.entities=VmList(); game.hero.cells=0; game.data.money=0;
            game.user.deathItem=null; game.user.deathMoney=game.user.deathCells=0;
            Set(game.user.itemMeta,cap,"reserve");
            game.data.mainLevel=game.curLevel.map.id=Text("PrisonStart");
        }
        void Agree(PairConfirmation q,HeroRecord personal)
        {
            host.ConfirmPeer(b,host.CoopId,q.Summary.Run,q.Summary.Seed,q.Challenge,personal.Encode());
            host.Flush(); var r=host.Store.Head;
            guest.Import(r); guest.Reconcile(r.Hash); guest.Reconcile(r.Hash); host.Reconcile(r.Hash);
            Check(host.Revision==guest.Revision && !host.HasPending,"both heads g"+r.Manifest.Generation);
        }
        HeroRecord Draft()
        {
            Focus(false);
            var peer=NativeHero.Capture(b,gb);
            Focus(true);
            var local=NativeHero.Capture(a,ga);
            var summary=new PairSummary("PrisonStart",17,4,2,false,DateTimeOffset.UtcNow.ToString("O"),2,mode);
            if(shared)
            {
                var cut=Guid.NewGuid();
                var digest=guest.FreezeHero(cut,17,4,peer);
                host.Save([1],summary,local,loot:new(1,17,ga.data.money),proof:new(cut,digest));
                return guest.FrozenHero(host.Confirmation());
            }
            host.Save([1],summary,local);
            return peer;
        }
        void Save()
        {
            var answer=Draft(); Agree(host.Confirmation(),answer);
        }
        void GuestQuit()
        {
            Focus(false);
            var entry=ModEntry.Instance;
            typeof(ModCore.Module).GetField("<Logger>k__BackingField",All).SetValue(entry,Serilog.Log.Logger);
            var save=typeof(ModEntry).GetMethod("SaveWorld",All).CreateDelegate<Hook__Save.hook_save>(entry);
            armedExits=0;
            save((_,_)=>throw new Exception("guest wrote world"),gb.user,false);
            Check(armedExits==(shared?1:0),"Save & Quit armed on a live shared floor only");
            if(shared) Check(typeof(PairNativeIO).GetField("captured",All).GetValue(null)==null,"no uncut disk departure");
        }
        Game Open(bool left,bool resume=false)
        {
            var pair=left?host:guest;
            var game=Player(left?2:5); LinkWorld(game); Clear(game,left?capH:capG);
            FocusRest(left?s.Net:seats.Guest,pair,game);
            var h=pair.LoadingHero();
            NativeProjection.ApplyProfile(game.user,h.Profile);
            PairNativeDrops.Loaded(pair,null);
            PairNativeIO.GetGame((_,_)=>game,null,resume?(dc.LaunchMode)Blank<dc.LaunchMode.LoadSave>():Blank<dc.LaunchMode.NewGame>());
            if(resume) pair.RestoreLocal(17,4,(_,saved)=>{game.data.money=saved.Fields.Money;game.hero.cells=saved.Fields.Cells;},v=>game.data.money=v);
            pair.PartnerLoadEnded();
            return game;
        }
        void Ready(bool left)
        {
            Focus(left);
            var game=left?ga:gb;
            for(int n=0;n<3;n++) if(!PairNativeIO.Ready(game,game.hero)) throw new Exception("Ready refused");
        }
        void Resume()
        {
            foreach(var pair in new[]{host,guest})
            {
                Check(pair.CanContinue(out _),"Continue admitted");
                pair.AcceptPlay(pair.Revision,pair.CoopId,true);
                pair.BeginContinue();
            }
            gb=Open(false,true); ga=Open(true,true); Ready(true); Ready(false);
        }
        void Launch(bool left)
        {
            Focus(left);
            var game=left?ga:gb;
            var node=left?s.Net:seats.Guest;
            node.RestartPreviousWorld=game;
            var main=Blank<dc.Main>(); main.user=game.user;
            Static(typeof(LobbySession),"_launchingRestart",true);
            int launches=0;
            try { LobbySession.OnMainLaunchGame((_,_,_,_)=>launches++,main,Blank<dc.LaunchMode.NewGame>(),null,null); }
            finally { Static(typeof(LobbySession),"_launchingRestart",false); }
            if(launches!=1 || !PairMode.Current.ProfileLaunch) throw new Exception("missing launch "+left);
        }
        try
        {
            Clear(ga,capH); Clear(gb,capG); Save();
            host.BeginNewGame(); guest.BeginNewGame();
            gb=Open(false); ga=Open(true); Ready(false); Ready(true);
            if(shared && route=="fade")
            {
                var atCut=Draft(); var running=host.Confirmation();
                gb.hero.cells+=9;
                GuestQuit();
                var frozen=guest.FrozenHero(running);
                Check(frozen.Encode().SequenceEqual(atCut.Encode()) && frozen.Fields.Cells!=gb.hero.cells,
                    "Save & Quit preserved the running cut byte for byte");
                Agree(running,frozen);
            }
            if(route is "cancel" or "refused" or "title" or "dispose")
            {
                ga.data.money=831; gb.data.money=shared?831:732;
                s.Game=s.Net.LastLiveWorld=ga; s.Main.user=ga.user; seats.Guest.LastLiveWorld=gb;
                var answer=Draft(); var q=host.Confirmation();
                s.Launch(null,null,false);
                Agree(q,answer); Focus(true); LobbySession.FinishPairRestart(s.Net);
                int? Reserve() => (int?)typeof(PairSession).GetField("restartMoney",All).GetValue(host);
                Check(host.ProfileLaunch && Reserve()==500,"pause restart armed");
                bool refused=false;
                try { host.SetAside(q.Draft); } catch(InvalidOperationException) { refused=true; }
                Check(refused && Reserve()==500,"set aside cannot replace a live launch");
                if(route=="dispose") host.Dispose();
                else if(route=="title") LobbySession.ReturnPairToLobby(s.Net);
                else
                {
                    smokeLoad=()=>Blank<dc.User>();
                    var made=PairNativeIO.GameHook((_,_)=>{
                        if(route=="cancel") PairNativeIO.PartnerLostAtLaunch();
                        return null;
                    },s.Main,Blank<dc.LaunchMode.NewGame>());
                    Check(made==null && host.NativeLoadFailed==(route=="refused"),"cancel vs refused factory");
                }
                bool cleared=Reserve()==null;
                if(route=="cancel")
                {
                    host.Reconcile(host.Revision);
                    Resume();
                    Console.WriteLine($"OBS cancel {mode} cleared={cleared} saved=831 purse={ga.data.money} actors={ga.curLevel.entities.length}");
                    Check(ga.data.money==831 && ga.curLevel.entities.length==0,"Continue has no cancelled reserve");
                }
                Check(cleared,"no reserve after "+route);
                return;
            }
            int bank=0;
            for(int step=1;step<=3;step++)
            {
                int h=step==1?106:step==2?831:361, g=shared?h:step==1?119:step==2?732:381;
                if(step==3 && route=="guest") { capH=0; Set(ga.user.itemMeta,capH,"reserve"); }
                int ch=step==2?0:40+step, cg=50+step;
                DeathTickets issued=null;
                ga.data.money=h; gb.data.money=g; ga.hero.cells=ch; gb.hero.cells=cg;
                s.Game=s.Net.LastLiveWorld=ga; s.Main.user=ga.user;
                seats.Guest.LastLiveWorld=gb;
                Focus(true);
                if(ending)
                {
                    if(credits)
                    {
                        ga.user.userStats.runsCompleted++; // #10364
                        ga.user.deathCells=ch;
                        if(away || route=="swap-guest") gb.user.deathItem=Text("GreedShield");
                        if(away) { GuestQuit(); Focus(true); }
                        if(route=="swap") ga.user.deathItem=Text("GreedShield");
                    }
                    ga.user.deathMoney=Math.Min(capH,h); // #246
                    ga.user.mainGame=null; ga.user.mainGameData=null;
                    var put=typeof(PairNativeIO).GetMethod("Put",All).CreateDelegate<Hook__File.hook_saveBytes>();
                    PairNativeIO.Save((u,d)=> {
                        NativeProjection.WriteUser((_,_)=>{},u,null); WriteModded();
                        put((_,_)=>throw new Exception("escaped save"),Text(host.Prefix+PairStore.World),Blob([9]));
                    },ga.user,false);
                    var question=host.Confirmation()??throw new Exception("no ending draft");
                    s.Launch(true,0.2,false);
                    Check(host.HasPending && s.Launches==step-1,"ending waits");
                    Focus(false);
                    if(away)
                    {
                        nativeGame=null; LobbySession._inActualRun=route=="fade";
                    }
                    else { gb.hero.life=0; gb.paused=true; gb.curLevel.map.id=Text("OtherRoom"); }
                    var answer=PairNativeIO.CaptureConfirmation(question);
                    if(away) Check(answer?.Profile?.DeathCells==cg && answer.Profile.DeathItem=="GreedShield",
                        "departing hero kept cells and item");
                    issued=answer.Tickets;
                    Agree(question,answer);
                    Focus(true); LobbySession.FinishPairRestart(s.Net);
                    if(!host.ProfileLaunch) throw new Exception("ending not released");
                }
                else
                {
                    var answer=Draft(); var q=host.Confirmation();
                    if(route=="host") s.Launch(null,null,false);
                    else if(route=="guest") LobbySession.RestartAtGuestRequest(s.Net,RunLaunchCoordinator.GetPlayingRunSequence());
                    else
                    {
                        ga.hero.life=gb.hero.life=0;
                        if(!LobbySession.QueueHostRestart(s.Net,777))throw new Exception("all down refused");
                    }
                    Check(host.HasPending && !host.ProfileLaunch && s.HeldNode=="held","waiting before "+route);
                    Agree(q,answer); Focus(true); LobbySession.FinishPairRestart(s.Net);
                    if(route!="host")
                    {
                        Check(s.Net.HostDeathLaunchDue,"restart queued");
                        s.Net.HostDeathLaunchDue=false;
                        Launch(true);
                        long generation=s.Net.HostLoadingGeneration;
                        var run=RunLaunchCoordinator.GetCurrentHostDescriptor();
                        s.Net.SendLevelSeed("PrisonStart",37);
                        s.Net.SendLevelGraph("PrisonStart","""{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root","RType":"start"}]}""",25+step,53);
                        Check(s.Net.FinishHostRestart(generation,ready:new(run.SessionId,run.RunId,run.Sequence,"PrisonStart")),"host live");
                        var peer=((System.Collections.IDictionary)typeof(NetNode).GetField("_steamClients",All).GetValue(s.Net))[2];
                        Field(peer,"ReadyGeneration",generation);
                        s.Net.HostLoadingGeneration=0; s.Net.HostRestartFailure=null;
                    }
                    s.Net.ManualRestartDepartingWorld=null;
                }
                Launch(false);
                gb=Open(false); ga=Open(true);
                Ready(false); Ready(true);
                if(swap)
                {
                    Save(); // Entry checkpoint before the delayed exchange.
                    bool left=route=="swap";
                    var game=left?ga:gb;
                    Focus(left);
                    int Items(Game g) => Enumerable.Range(0,g.curLevel.entities.length).Count(i=>g.curLevel.entities.getDyn(i) is ItemDrop);
                    var drop=Enumerable.Range(0,game.curLevel.entities.length).Select(i=>game.curLevel.entities.getDyn(i)).OfType<ItemDrop>().Single();
                    PairNativeDrops.ActivateItem((_,_,_)=>{},drop,game.hero,false);
                    drop.destroyed=true; // ReplaceItem completes after onActivate, before the next save.
                    Launch(true); Launch(false);
                    gb=Open(false); ga=Open(true); Ready(false); Ready(true);
                    Check(Items(ga)+Items(gb)==0,"completed exchange did not reissue the item");
                    return;
                }
                if(route=="away" && step==2)
                {
                    Save();
                    var unclaimed=HeroRecord.Read(host.Store.Head.Files[b.HeroFile],b);
                    Expect(unclaimed.Profile.DeathItem=="GreedShield" && unclaimed.Tickets?.Item is Guid t && t!=Guid.Empty &&
                        unclaimed.Tickets==issued && !(host.Store.Head.Manifest.Drops??[]).Any(x=>x.Owner==b.Value),
                        "pending guest tickets unchanged and only on owner");
                    Resume();
                    Focus(false);
                    Expect(issued!=null && NativeHero.Capture(b,gb).Tickets==issued,"same full guest tickets after Continue");
                }
                int Pay(bool left)
                {
                    Focus(left);
                    var game=left?ga:gb;
                    int count=game.curLevel.entities.length;
                    for(int i=0;i<count;i++)
                    {
                        var actor=(dc.Entity)game.curLevel.entities.getDyn(i);
                        if(!PairNativeDrops.OwnsActor(actor))throw new Exception("foreign actor");
                        if(actor is GoldOre gold)
                            pick((d,hero)=>{game.data.money+=d.value;d.destroyed=true;},gold,game.hero);
                        else if(actor is GenericCell cell)
                            PairNativeDrops.PickUpCell((d,hero)=>{hero.cells+=d.value;d.destroyed=true;},cell,game.hero);
                        else if(actor is ItemDrop item)
                        {
                            Expect(!left && Get<string>(item.item,"rewardName")=="GreedShield","guest item on guest");
                            PairNativeDrops.ActivateItem((d,hero,lp)=>d.destroyed=true,item,game.hero,false);
                        }
                    }
                    Ready(left);
                    if(count!=game.curLevel.entities.length)throw new Exception("second Ready minted");
                    return count;
                }
                int na=Pay(true), nb=Pay(false);
                bank=ga.data.money+gb.data.money;
                Console.WriteLine($"OBS {route} {mode} #{step} actors={na}/{nb} money={ga.data.money}/{gb.data.money} cells={ga.hero.cells}/{gb.hero.cells}");
                int eh=Math.Min(h,capH), eg=shared||route=="reset"?0:Math.Min(g,capG);
                Expect(ga.data.money==eh && gb.data.money==eg && ga.hero.cells==(credits?ch:0) && gb.hero.cells==(credits?cg:0) &&
                    na==(eh>0?1:0)+(credits&&ch>0?1:0) && nb==(eg>0?1:0)+(credits?1:0)+(away?1:0),"one payment into the correct purse");
                if(shared) ga.data.money=gb.data.money=bank; // the bank projection itself is covered in SharedLootTransactions
                if(route=="king" && step==3)
                {
                    Launch(true); Launch(false);
                    gb=Open(false); ga=Open(true); Ready(true); Ready(false);
                    int againH=Pay(true), againG=Pay(false);
                    Expect(againH==1 && againG==(shared?0:1) && ga.hero.cells==0 && gb.hero.cells==0 &&
                        ga.data.money==eh && gb.data.money==eg,"restart before checkpoint did not replay credits");
                    if(shared) ga.data.money=gb.data.money=bank;
                }
                Save();
            }
            int before=minted;
            var purse=(ga.data.money,gb.data.money,ga.hero.cells,gb.hero.cells);
            Resume();
            Check(minted==before && purse==(ga.data.money,gb.data.money,ga.hero.cells,gb.hero.cells),"Continue exact purses and no reissue");
            if(misses.Count>0)throw new Exception(string.Join(", ",misses));
        }
        finally { Static(typeof(PairMode),"current",host); LobbySession.NetRef=s.Net; }
    }
}
