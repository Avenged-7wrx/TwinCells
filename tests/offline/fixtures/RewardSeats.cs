using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using InventItem=dc.tool.InventItem;
using DeadCellsMultiplayerMod;
using TwinCells.Pairs;

// Same proxy heap and ending boundary as PairRunEnd. The guest has its own store.
// The native constructors, opening scene and pickup effects are stand-ins.
public static partial class PairNativeFixture
{
    static int items;
    public static bool RewardItem(string __0,ref InventItem __result)
    {
        if(__0!="Item2" && __0!="Item5") throw new Exception("wrong death item");
        items++;
        __result=Blank<InventItem>();return false;
    }
    public static bool RewardInit() { RewardFix.RewardReturn(0); return false; }

    sealed class RefusalSink : Serilog.Core.ILogEventSink
    {
        public int Loads;
        public Exception Fault;
        public void Emit(Serilog.Events.LogEvent e)
        {
            if(!e.MessageTemplate.Text.Contains("[SaveGuard]") ||
                !e.Properties.TryGetValue("Operation",out var op) || op is not Serilog.Events.ScalarValue {Value:"Load"})return;
            Loads++;
            Fault=e.Exception;
        }
    }

    public static void RewardSeats(string work, int mode, bool archive)
    {
        root=work;
        endLog=new SmokeLog();
        var sink=new RefusalSink();
        Serilog.Log.Logger=new Serilog.LoggerConfiguration().WriteTo.Sink(endLog).WriteTo.Sink(sink).CreateLogger();
        LobbySession._log=Serilog.Log.Logger;
        InstallRunEnd();InstallWaysOut();
        Properties(typeof(ItemDrop),"item");Properties(typeof(GoldOre),"value");Properties(typeof(GenericCell),"value");
        Stub(typeof(ItemDrop).GetConstructors()[0],nameof(NewItem));
        Stub(typeof(GoldOre).GetConstructors()[0],nameof(NewGold));
        Stub(typeof(GenericCell).GetConstructors()[0],nameof(NewCells));
        foreach(var type in new[]{typeof(dc.Entity),typeof(ItemDrop),typeof(GoldOre),typeof(GenericCell)})
            if(type.GetMethod("init",All|BindingFlags.DeclaredOnly) is {} init) Stub(init,nameof(RewardInit));
        Stub(typeof(PairNativeDrops),"BossItem",nameof(RewardItem));
        try
        {
            PairSession host;
            if(archive)
            {
                var copy=Path.Combine(root,"Host");
                var folder=Directory.GetDirectories(PairStore.VersionedRoot(copy)).Single();
                var hash=File.ReadAllText(Path.Combine(folder,"HEAD")).Trim().Split('-').Last();
                var heroes=Directory.GetFiles(Path.Combine(folder,"generations",hash),"hero-*.json")
                    .Select(x=>PairFiles.Decode<HeroRecord>(File.ReadAllBytes(x))).ToArray();
                var owner=heroes.Single(h=>h.Profile.DeathCells==40);
                Check(owner.Tickets.Cells.ToString()=="926f97b1-4c29-4b38-b90d-3f2464442238","archived ticket intact");
                PairMode.Request();
                host=PairMode.Bind(copy,new(PlayerId.Parse(owner.Player),PlayerId.Parse(heroes.Single(h=>h!=owner).Player)),true);
                Check(host.Store.Head.Hash==hash && host.Store.Head.Manifest.Generation==31,"loaded g31 unchanged");
                host.Reconcile(hash);
                host.AcceptPlay(hash,Guid.NewGuid().ToString("N"),false,mode*17);
                host.BeginNewGame();
            }
            else
            {
                var seat=new EndSeat("together",mode);
                seat.EndRun();
                seat.Launch(true,0.2);
                Confirm(seat);
                LobbySession.FinishPairRestart(seat.Net);
                EndPump();
                host=seat.Pair;
                Check(seat.Launches==1 && host.ProfileLaunch && !host.Store.Head.Manifest.HasRun,
                    "ending confirmed, new game released");
            }
            using var guest=new PairSession(new PairStore(Path.Combine(root,"Client"),
                new(host.Players.Peer,host.Players.Local),host.Store.Head.Manifest.Game),false);
            ReplayRewards(host,guest,mode,archive);
            Check(sink.Loads==0,"no load refusal in the run");
            try { throw new IOException("logging control"); }
            catch(IOException e)
            {
                PairNativeIO.LoadFailed(e);
                Check(sink.Loads==1 && sink.Fault==e && e.StackTrace.Contains(nameof(RewardSeats)),
                    "one load refusal carries the original exception and stack");
            }
        }
        finally
        {
            endWorker?.TrySetResult();
            PairMode.Leave();
            foreach(var p in Buffers)Marshal.FreeHGlobal(p);
        }
    }

    static void ReplayRewards(PairSession host,PairSession guest,int mode,bool archive)
    {
        var a=host.Players.Local;var b=host.Players.Peer;
        int expected=archive?1:6;
        void Sync()
        {
            var r=host.Store.Head;
            if(guest.Revision!=r.Hash) { guest.Import(r);guest.Reconcile(r.Hash); }
            guest.Reconcile(r.Hash);
            if(!host.ProfileLaunch)host.Reconcile(r.Hash);
            Check(host.Revision==guest.Revision,"both heads agree g"+r.Manifest.Generation);
        }
        Sync();
        guest.AcceptPlay(guest.Revision,host.CoopId,false,mode*17);
        guest.BeginNewGame();
        var expectedTickets=new[]{host.LoadingHero(),guest.LoadingHero()}.SelectMany(h=>Enum.GetValues<DeathReward>()
            .Select(k=>(h.Player,k,id:h.Tickets?.Get(k)??Guid.Empty))).Where(t=>t.id!=Guid.Empty).ToHashSet();
        Check(expectedTickets.Count==expected,"waiting tickets on both seats");
        for(int step=0;step<6;step++)
        {
            string row=step switch {0=>"opening",4=>"new game",5=>"Continue",_=>"restart "+step};
            bool resume=step==5;
            if(step!=0)
            {
                var world=resume?host.CoopId:Guid.NewGuid().ToString("N");
                foreach(var seat in new[]{host,guest})
                {
                    seat.AcceptPlay(seat.Revision,world,resume,mode*17);
                    if(resume)seat.BeginContinue();else seat.BeginNewGame();
                }
            }
            Game Load(PairSession pair,int marker)
            {
                var game=Player(marker);LinkWorld(game);game.curLevel.entities=VmList();
                var p=pair.LoadingHero().Profile;
                if(resume)pair.RestoreLocal(17,4,(_,h)=>p=h.Profile,v=>game.data.money=v);
                else pair.FinishProfile();
                NativeProjection.ApplyProfile(game.user,p);
                pair.PartnerLoadEnded();
                return game;
            }
            var ga=Load(host,2);var gb=Load(guest,5);
            nativeGame=ga;
            // The ending retires the old link. Rejoin on the new world's agreed HEAD.
            if(step==0 && !archive)
            {
                host.Reconcile(guest.Revision);
                host.AcceptPlay(guest.Revision,guest.CoopId,false,mode*17);
                host.PartnerLoadEnded();
            }
            Check(host.CoopId==guest.CoopId,row+" agreed world");
            guest.GuestRewardsReduced=(_,p)=>NativeProjection.ApplyProfile(gb.user,p);
            PairNativeDrops.Loaded(host,null);
            for(int ready=0;ready<3;ready++)
            {
                Check(PairNativeIO.Ready(ga,ga.hero) && !host.NativeLoadFailed,row+" Ready "+ready);
                guest.DeliverDrops(NativeProjection.Profile(gb.user),"PrisonCourtyard",_=>throw new Exception("guest minted"));
            }
            Check(minted==expected && ga.curLevel.entities.length==(step==0?expected:0) && gb.curLevel.entities.length==0,
                row+" exact actor count "+minted);
            if(step==0)
            {
                var actors=Enumerable.Range(0,expected).Select(i=>(dc.Entity)ga.curLevel.entities.getDyn(i)).ToArray();
                Check(items==(archive?0:2) && actors.OfType<GoldOre>().Select(x=>x.value).Order().SequenceEqual(archive?Array.Empty<int>():new[]{14,35})
                    && actors.OfType<GenericCell>().Select(x=>x.value).Order().SequenceEqual(archive?new[]{40}:new[]{3,6}),"exact items, money and cells");
                foreach(var actor in actors)
                    typeof(PairNativeDrops).GetMethod("Took",All).Invoke(null,new object[]{actor,false});
            }
            var own=NativeHero.Capture(a,ga);
            var peer=guest.TagLocal(NativeHero.Capture(b,gb));
            var summary=new PairSummary("PrisonCourtyard",17,4,2,false,DateTimeOffset.UtcNow.ToString("O"),2,mode);
            if(mode==1)
            {
                var cut=Guid.NewGuid();
                var digest=guest.FreezeHero(cut,17,4,peer);
                host.Save([1],summary,own,loot:new(1,17,100),proof:new(cut,digest));
            }
            else host.Save([1],summary,own);
            var q=host.Confirmation()??throw new Exception("missing confirmation");
            host.ConfirmPeer(b,host.CoopId,4,17,q.Challenge,(mode==1?guest.FrozenHero(q)??throw new Exception("missing guest cut"):peer).Encode());
            host.Flush();Sync();
            var head=host.Store.Head;
            if(step==0)Check(head.Manifest.Drops.Length==expected && head.Manifest.Drops.All(d=>d.Taken &&
                expectedTickets.Remove((d.Owner,d.Kind,d.Ticket))) && expectedTickets.Count==0,"one taken receipt per exact ticket");
            Check(new[]{a,b}.All(id=>HeroRecord.Read(head.Files[id.HeroFile],id) is
                {Tickets:null,Profile:{DeathItem:null,DeathMoney:0,DeathCells:0}}) && host.CanContinue(out _) && guest.CanContinue(out _),
                row+" both owners cleared and Continue available");
        }
        Console.WriteLine($"PASS REWARD SEATS mode={mode} archive={archive} mints={minted}");
    }
}
