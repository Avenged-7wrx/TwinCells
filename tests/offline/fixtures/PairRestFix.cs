using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using dc.pr;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Pairs;
using TwinCells.Restart;

public static partial class PairNativeFixture
{
    static dc.ui.Confirmation restartYes;
    static int menuResumes, musicStarts;
    public static bool MenuResume(Game __instance)
    {
        menuResumes++;
        __instance.paused = __instance.wasModalPause = false; // #672
        return false;
    }
    public static bool MenuMusic(Level __instance) { if (__instance==nativeGame.curLevel) musicStarts++; return false; }

    static void PauseMenu(Game game, bool quit=false)
    {
        menuResumes=musicStarts=0;
        game.wasModalPause=true; // #671 still blurs when Hook_Game_pause suppresses the native pause
        if (quit) return;
        restartYes = Blank<dc.ui.Confirmation>();
        var menu = Blank<dc.ui.pause.DefaultPause>(); menu.destroyed = true;
        Set(restartYes, menu, "from");
    }

    static void CheckResumed(Game game, bool noMusic=false) =>
        Check(!game.paused && !game.wasModalPause && menuResumes==1 && musicStarts==(noMusic?0:1),
            $"menu closed paused={game.paused} modal={game.wasModalPause} resumes={menuResumes} music={musicStarts}");

    static void RestRows(Action<string,Action> row)
    {
        Hooks.Unpatch(typeof(ModEntry).GetMethod("IsPreviousWorldLive", All), HarmonyPatchType.Prefix, Hooks.Id);
        Hooks.Unpatch(typeof(LobbySession).GetMethod("IsConfirmedPauseRestart", All), HarmonyPatchType.Prefix, Hooks.Id);
        Stub(typeof(PairNativeDrops), "Ready", nameof(Skip));
        Stub(typeof(ModEntry), "TryGetRestartHero", nameof(PauseHero));
        Stub(smokeLoot, "IsFrozen", nameof(SmokeFrozen));
        Stub(typeof(dc.en.Hero), "hudSetMoney", nameof(Skip));
        foreach (bool guest in new[]{false,true})
            row($"F1 split rooms guest={guest}", () => RestPause("apart",1,guest));
        row("F1 return and cut after RELEASE", () => RestPause("reunited",1,false));
        row("F2 restore guest after request", () => RestPause("requested",0,true));
        row("F2 restore host during wait", () => RestPause("waiting",1,false));
        row("F2 restore host after refusal", () => RestRefusal("gone"));
        row("F2 restore held ordinary quit", () => RestRefusal("quit"));
        row("F3 cancelled Steam host", () => RestRefusal("cancelled"));
        row("F3 ended session", () => RestRefusal("closed"));
        row("F4 both down during cut wait", () => RestPause("down",1,false));
        row("F5 stopped exchange", () => RestRefusal("stopped"));
        row("F5 guest stopped exchange", () => RestPause("stopped",0,true));
        Stub(typeof(LobbyText),"get_Lang",nameof(NoticeLanguage));
        foreach (string answer in new[]{"silent","hold","begin","ending","late begin","floor change","link","lobby","downed","ru","es"})
            row("F6 guest response "+answer, () => RestPause(answer,0,true));
        foreach (int loot in new[]{0,1})
        foreach (bool guest in new[]{false,true})
        foreach (string start in new[]{"new","continue","floor","death"})
            row($"R1 {start} loot={loot} guest={guest}", () => RestPause(start, loot, guest));
        foreach (string language in new[]{"en","ru","es"})
            row("LAST6 R1 timed out loot choice "+language, () => RestPause("timeout",1,false,language));
        row("R1 new save after RELEASE", () => RestPause("late",0,false));
        row("N6 no old music on host restart", () => RestPause("music",0,false));
        foreach(string variant in new[]{"unattested","answered","other floor","no exit","expired","load refused"})
            row("R4 arrival " + variant, () => RestArrival(variant));
        Stub(typeof(dc.User), "pickDeathItem", nameof(Skip));
        Stub(typeof(GameDataSync), "SendSerializerSync", nameof(Skip));
        foreach(bool restart in new[]{true,false})
            row($"R2 failed native game restart={restart}", () => RestFactory(restart));
        // Let the pinned launch re-enter the shipped launch hook, even with a menu in Process.ALL.
        Hooks.Unpatch(typeof(LobbySession).GetMethod("RestartCurrentWorldWithLoading", All), HarmonyPatchType.Prefix, Hooks.Id);
        Stub(typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization),"BeforeClientShaderLaunch",nameof(Skip));
        Stub(typeof(dc.Main),"launchGame",nameof(RestNativeLaunch));
        foreach (bool manual in new[]{false,true})
        {
            row($"F0 guest Yes after BEGIN manual={manual}", () => RestPause(manual?"manual":"pending",0,true));
            row($"N1 guest Yes after claim manual={manual}", () => RestPause(manual?"manual fade":"fade",0,true));
            row($"N1 host Yes during fade manual={manual}", () => HostFade(manual));
            row($"N1 host Yes after guest request manual={manual}", () => HostFade(manual,requested:true));
        }
        row("N1 guest restart from the host's seed after an ending", () => RestPause("host seed",0,true));
        row("N2 death cut after RELEASE", () => RestPause("death cut",1,false));
        row("N3 Back during HOLD", () => RestPause("back",1,false));
        row("N3 Back during EXIT write", BackDuringExit);
        Stub(typeof(LobbySession),"CanLaunchHostDifficulty",nameof(FixtureTrue)); // both consented in the lobby
        row("FIX1.5 Continue after failed pause Restart", ContinueAfterFailedRestart);
        Stub(typeof(PairSession),"StoryBarrier",nameof(JournalFailure));
        foreach (string reason in new[]{"story","story offline"})
            row("N4 "+reason, () => RestRefusal(reason));
        row("N4 story guest", () => RestPause("story",0,true));
    }

    public static bool JournalFailure() => throw new IOException("fixture journal flush failed");
    static int pinnedLaunches, restartSequence=50;
    public static bool RestNativeLaunch(dc.Main __instance, dc.LaunchMode __0, bool? __1, double? __2)
    {
        __instance.user=nativeGame.user;
        LobbySession.OnMainLaunchGame((_,_,_,_)=>pinnedLaunches++,__instance,__0,__1,__2);
        return false;
    }

    static void HostFade(bool manual, bool requested=false)
    {
        var s=new EndSeat(manual?"none":"together",draft:false);
        if (manual) s.Partner("together");
        PeerInRun(s);
        Populated(s.Game,"PrisonStart",9);
        void Yes()
        {
            ((dc.ui.pause.DefaultPause)restartYes.from).destroyed=true;
            if (manual) s.Main.writeSave(); else RestSave(s.Game);
            s.Launch(null,null,reachesNewGame:false);
        }
        try
        {
            PauseMenu(s.Game);
            if (requested)
            {
                ((dc.ui.pause.DefaultPause)restartYes.from).destroyed=false;
                LobbySession.RestartAtGuestRequest(s.Net,1);
                if (!manual) LobbySession.FinishPairRestart(s.Net);
                Check(s.Net.RestartPending && s.Net.HostDeathLaunchDue,"guest request owns the next launch");
                pinnedLaunches=0;
                pauseReadyHero=null;
                Ticks(1);
                Yes();
                Check(pinnedLaunches==1 && s.Launches==0 && s.Net.HostRestartFailure==null && endTitles.Count==0 &&
                    (manual || s.Pair.ProfileLaunch && !s.Pair.NativeLoadFailed),"only the guest-requested launch runs");
                CheckResumed(s.Game,noMusic:true);
                return;
            }
            Yes();
            if (!manual) { Confirm(s); LobbySession.FinishPairRestart(s.Net); }
            Check(s.Launches==1 && s.Net.ManualRestartDepartingWorld==s.Game && !s.Net.RestartPending,
                "first transition before User.newGame");
            PauseMenu(s.Game);
            Yes();
            Console.WriteLine($"  {Seat(s)} failed={s.Pair?.NativeLoadFailed}");
            Check(s.Launches==1 && endTitles.Count==0 && smokeNotices.Count==0 && s.Net.ManualRestartDepartingWorld==s.Game &&
                (manual || s.Pair.ProfileLaunch && !s.Pair.NativeLoadFailed),"second Yes disturbed the departing launch");
            CheckResumed(s.Game,noMusic:true);
        }
        finally { restartYes=null; }
    }

    static void BackUnderHold(Game game)
    {
        Check(game.wasModalPause && game.paused,"open menu when hold takes ownership");
        game.resume(); // Back, #672
        Check(!game.paused && !game.wasModalPause,"native resume cleared pause");
        LobbySession.TickMenu(0);
        Check(game.paused && !game.wasModalPause && menuResumes==1 && endTitles.Count==0,"Back escaped the hold");
    }

    static void BackDuringExit()
    {
        var s=new EndSeat("together",draft:false);
        using var seats=new EndPair(s);
        seats.Begin(0);
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Field(s.Pair,"writer",gate.Task); // the real exit draft chains behind this writer
        endWrite=s.WriteSave;
        PauseMenu(s.Game,quit:true);
        try
        {
            seats.Leave(false); seats.Deliver(); EndPump();
            Check(s.Pair.ExitPending && !s.Pair.ExitWriter.IsCompleted,"waiting on the partner exit draft");
            BackUnderHold(s.Game);
        }
        finally { gate.TrySetResult(); Until(()=>endTitles.Count!=0); }
        Check(endTitles.Count==1 && !s.Game.paused && !s.Pair.ExitPending,"durable exit releases once");
    }

    static void StopExchange(NetNode net)
    {
        ((PairProblem)typeof(NetNode).GetField("_pairProblem",All).GetValue(net)).Raise("fixture");
        Check(net.PairFailed && net.PairTogether,"exchange stopped with partner present");
    }

    static void CheckStopped()
    {
        Fits(smokeNotices.Single());
        Check(Notices("host again")==1 && Notices("try again")==0, "stopped exchange: "+smokeNotices.Single());
    }

    static void RestRefusal(string reason)
    {
        var s=new EndSeat(reason is "stopped" or "quit" or "story" ? "together" : "gone");
        using var stop=new System.Threading.CancellationTokenSource();
        if (reason is "cancelled" or "story offline")
        {
            stop.Cancel();
            Field(s.Net,"_useSteamTransport",true);
            Field(s.Net,"_cts",stop);
        }
        if (reason=="closed") LobbySession.NetRef=null;
        if (reason=="stopped") StopExchange(s.Net);
        s.Game.paused=LobbySession.NetRef?.IsAlive!=true;
        if (reason is "cancelled" or "closed") Check(s.Game.paused,"native pause after session loss");
        bool quit=reason=="quit";
        PauseMenu(s.Game,quit);
        try
        {
            if (quit)
            {
                s.Main.curProcess=s.Game;
                sceneOpen=s.Main.waitToSave=true;
                typeof(LobbySession).GetMethod("OnClientLaunchTransition",All).CreateDelegate<dc.Hook_Main.hook_transition>()(
                    (_,_,_,_,_,_)=>s.Launches++,s.Main,null,null,HaxeProxy.Runtime.Ref<bool>.Null,null,default);
            }
            else
            {
                if (reason.StartsWith("story"))
                {
                    Static(typeof(TwinCells.Story.ManualStoryRuntime),"lastFailure",null);
                    RestSave(s.Game);
                }
                s.Launch(null,null,reachesNewGame:false);
                if (reason.StartsWith("story")) Check(Notices("Story progress")==1,"story journal refused launch");
            }
            Check(s.Launches==0 && endTitles.Count==0 && smokeNotices.Count==1 && s.HeldNode=="free","one refusal in the run");
            if (reason=="stopped") CheckStopped();
            CheckResumed(s.Game,quit);
        }
        finally { restartYes=null; sceneOpen=false; }
    }

    static void PendingYes(EndPair seats, Game game, bool manual, bool late)
    {
        var guest=seats.Guest;
        if (manual)
        {
            Static(typeof(PairMode),"current",null);
            PairMode.Leave();
            SetLink(guest,null);
        }
        var menu=(dc.ui.pause.DefaultPause)restartYes.from;
        menu.destroyed=false;
        PauseDispatch(guest,RestartWire.Begin(1,777,0,0),1);
        EndPump();
        Check(guest.RestartPending && guest.Restart.Phase==RestartPhase.Collecting &&
            LobbySession.IsInActualRun() && PairMode.Enabled!=manual,"BEGIN before seed and graph");
        int launches=0;
        var main=Blank<dc.Main>(); main.user=game.user;
        void Yes()
        {
            menu.destroyed=true;
            RestSave(game);
            LobbySession.OnMainLaunchGame((_,_,_,_)=>launches++,main,Blank<dc.LaunchMode.NewGame>(),null,null);
        }
        if (!late) Yes();
        int seq=++restartSequence;
        string graph="{\"LevelId\":\"PrisonStart\",\"Seq\":"+seq+",\"PostGraphRandSeed\":53,\"Nodes\":[{\"Uid\":\"root\",\"RType\":\"start\"}]}";
        PauseDispatch(guest,RestartWire.Seed(1,seq,37),1);
        PauseDispatch(guest,RestartWire.Graph(1,seq,graph),1);
        EndPump();
        pinnedLaunches=0;
        LobbySession.TickMenu(0);
        Check(guest.Restart.Phase==RestartPhase.Loading && !LobbySession.IsInActualRun() && pinnedLaunches==1,
            $"claim must reach Main.launchGame once: {guest.Restart.Phase} {guest.Restart.Failure} launches={pinnedLaunches}");
        if (late) Yes();
        Console.WriteLine($"  menu={launches} pinned={pinnedLaunches} failed={seats.Other.NativeLoadFailed} phase={guest.Restart.Phase}");
        Check(launches==0 && guest.Restart.Phase==RestartPhase.Loading && (manual || seats.Other.ProfileLaunch) &&
            !seats.Other.NativeLoadFailed && !downLines.Any(x=>x.StartsWith("RESTART|pause|")) && endTitles.Count==0,
            "only the pinned launch runs");
        CheckResumed(game,noMusic:true);
    }

    static string noticeLanguage="en";
    public static bool NoticeLanguage(ref string __result) { __result=noticeLanguage; return false; }

    static void GuestAnswer(NetNode guest, string answer)
    {
        Check(Notices("Restart requested")==1 && Notices("Restart unavailable")==0, "request sent, no early refusal");
        var deadline=typeof(NetNode).GetField("PauseRequestDeadline",All);
        Check((long)deadline.GetValue(guest)-Environment.TickCount64 is > 7000 and <= 8000,"guest waits eight seconds");
        if (answer=="hold")
        {
            LobbySession.PausePairRestart(guest,"fixture");
            LobbySession.FinishPairRestart(guest);
        }
        if (answer=="begin") PauseDispatch(guest,RestartWire.Begin(1,777,0,0),1);
        if (answer=="ending") typeof(ModEntry).GetMethod("ReceiveHostScene",All).Invoke(ModEntry.Instance,
            new object[]{guest,"PrisonStart","@run-ending"});
        if (answer=="floor change")
        {
            var old=nativeGame.curLevel;
            Populated(nativeGame,"Ossuary",13);
            // Stop at the native onLevelChanged. Rendering the replacement is outside this replay.
            try { ModEntry.Instance.hook_level_changed((_,_)=>throw new RestartRoute("floor"),nativeGame.hero,old); }
            catch (RestartRoute) { }
        }
        if (answer=="downed") typeof(ModEntry).GetMethod("EnterLocalFakeDeath",All).Invoke(ModEntry.Instance,new object[]{nativeGame.hero,guest});
        if (answer=="link") guest.RetirePair(null);
        if (answer=="lobby") LobbySession.ReturnPairToLobby(guest);
        if ((long)deadline.GetValue(guest)!=0)
            deadline.SetValue(guest,Environment.TickCount64-1);
        int before=smokeNotices.Count;
        noticeLanguage=answer is "es" or "ru" ? answer : "en";
        smokeRussian=answer=="ru";
        try { Ticks(2); }
        finally { noticeLanguage="en"; smokeRussian=false; }
        if (answer=="late begin")
        {
            LobbySession.PausePairRestart(guest,"fixture");
            LobbySession.FinishPairRestart(guest);
            PauseDispatch(guest,RestartWire.Begin(1,777,0,0),1);
            Ticks(1);
            Check(guest.RestartPending,"a late BEGIN still wins");
        }
        string expected=answer switch {
            "silent" or "hold" or "late begin"=>"The host hasn't answered yet.",
            "ru"=>"Хост пока не ответил.",
            "es"=>"El anfitrión aún no ha respondido.",
            _=>null
        };
        Check(smokeNotices.Skip(before).SequenceEqual(expected==null ? Array.Empty<string>() : new[]{expected}) &&
            (long)deadline.GetValue(guest)==0 && endTitles.Count==0 && !PairMode.Current.NativeLoadFailed,
            "one notice only for an unanswered request: "+string.Join(" | ",smokeNotices));
    }

    // A PAIR worker on each seat. Hold the host's main-thread callback so that the last
    // cut can arrive between RELEASE on the worker and FinishPairRestart on the game thread.
    sealed partial class EndPair
    {
        internal PairSession Other => guest;
        internal int Releases;
        internal void Begin(int mode)
        {
            var id = Guid.NewGuid().ToString("N");
            Seat.Pair.AcceptPlay("-", id, false, mode * 17);
            guest.AcceptPlay("-", id, false, mode * 17);
            g.PauseRestart = name => g.Boundary(true, name);
            g.ReleaseRestart = () => { Releases++; g.Boundary(false, "-"); };
            h.ReleaseRestart = () => On(Seat.Net, () => CallNode<object>(Seat.Net, "OnPairMain", Seat.Net.CurrentPairLink,
                (Action)(() => LobbySession.FinishPairRestart(Seat.Net))));
        }
        internal void Checkpoint()
        {
            h.HoldRestart();
            for (int i=0; i<5; i++) { EndPump(); Deliver(); }
            Check(Seat.Pair.Revision != null && Seat.Pair.Revision == guest.Revision && !Seat.Pair.HasPending &&
                Releases == 1, $"initial checkpoint host={h.View.Status} peer={g.View.Status} releases={Releases}");
            Releases = 0;
        }
        internal void Door(string level, string variant)
        {
            h.ExitRequested = null; // hold the host in the stairs until the two arrival saves below
            typeof(PairExchange).GetMethod("BeginArrival", All)?.Invoke(h,new object[]{level});
            if (variant=="expired") typeof(PairExchange).GetField("arrival",All)?.SetValue(h,(Seat.Pair.CoopId,level,0L));
            if (variant=="load refused")
            {
                Field(h,"playResume",true); Field(g,"playResume",true);
                guest.NativeLoadFailed=true;
            }
            if (variant!="no exit") { Leave(false); Deliver(); Check(h.PartnerLeft, "guest EXIT"); }
        }
        internal void Lobby(bool exit)
        {
            h.AtTitle();
            if(!exit) g.AtTitle();
            Deliver();
            Console.WriteLine($"  lobby={h.View.Status}/{g.View.Status} aside={h.View.Aside} pending={Seat.Pair.HasPending}");
        }
        internal void Request(string line) => PauseDispatch(Seat.Net, line, 2, peer);
        internal void AfterDeath(NetNode node, Game replacement)
        {
            const string graph = """{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"root","RType":"start"}]}""";
            long now = Environment.TickCount64;
            if (node.IsHost)
            {
                Check(LobbySession.QueueHostRestartFromDeath(), "all down");
                for (int i=0; i<5; i++) { EndPump(); Deliver(); }
                Check(node.HostDeathLaunchDue && Releases==1, "death hold");
                Releases=0;
                typeof(LobbySession).GetMethod("AdvanceRestart",All).Invoke(null,new object[]{node});
                node.SendLevelSeed("PrisonStart",37); node.SendLevelGraph("PrisonStart",graph,25,53);
            }
            else
            {
                Field(node,"_restartPending",1);
                var m=node.Restart;
                foreach(var line in new[]{RestartWire.Begin(1,777,0,0),RestartWire.Seed(1,1,37),RestartWire.Graph(1,25,graph)})
                {
                    RestartWire.Decode(line,out var p);
                    m.Receive(p,p.Kind==RestartKind.Graph ? new GameDataSync.LevelGraphSync{PostGraphRandSeed=53} : null,now);
                }
                Check(m.TryClaim(now,0,0,true) && m.StartLoading(1,now) && m.RecordSeed(1,1,now) && m.RecordGraph(1,25,now), "death receipt");
            }
            pauseReadyHero=replacement.hero;
            Check((bool)typeof(LobbySession).GetMethod("TryCompleteRestart",All).Invoke(null,new object[]{node}), "death commit");
            if(node.IsHost) Field(peer,"ReadyGeneration",1L);
        }
    }

    static void FocusRest(NetNode net, PairSession pair, Game game)
    {
        Static(typeof(PairMode), "current", pair);
        LobbySession.NetRef = ModEntry._net = net;
        ModEntry.Instance.game = nativeGame = game;
        ModEntry.me = game.hero;
    }

    static void RestSave(Game game)
    {
        var put = typeof(PairNativeIO).GetMethod("Put", All).CreateDelegate<dc.tool.Hook__File.hook_saveBytes>();
        var save = typeof(ModEntry).GetMethod("Hook__Save_save", All).CreateDelegate<dc.tool.Hook__Save.hook_save>(ModEntry.Instance);
        save((u,d) => put((_,_) => throw new Exception("manual write"), Text(PairMode.Current.Prefix + PairStore.World),
            Blob(NativeFile(u,d))), game.user, false);
    }

    static Game RestLoad(NetNode net, PairSession session, Game game, bool resume)
    {
        FocusRest(net, session, game);
        if (session.LootRevision > 0) liveLoot.SetValue(null, Activator.CreateInstance(smokeLoot, All, null, new object[]{net,session.CoopId},null));
        if (resume)
        {
            net.LastLiveWorld = null;
            session.AcceptPlay(session.Revision, session.CoopId, true);
            session.BeginContinue();
            smokeLoad = () => PairNativeIO.TryLoad(() => PairNativeIO.ReadSave(x => ParseFile(x,true), Blob(session.Content(PairStore.World))));
            var main = Blank<dc.Main>();
            PairNativeIO.CheckContinue(main, session);
            var read = typeof(PairNativeIO).GetMethod("TryLoadHook", All).CreateDelegate<dc.tool.Hook__Save.hook_tryLoad>();
            game = PairNativeIO.GameHook((_,_) => read(() => throw new Exception("second decode")).mainGame, main, Blank<dc.LaunchMode.LoadSave>());
            FocusRest(net, session, game);
        }
        typeof(ModEntry).GetMethod("MarkReadyHero", All).Invoke(ModEntry.Instance, new object[]{game,game.hero});
        Check(!session.NativeLoadFailed && !session.NeedsRestore && game.hero.cells == (session.Host ? 22 : 55), "restored local hero");
        return game;
    }

    sealed class FactoryLog : Serilog.Core.ILogEventSink
    {
        internal readonly List<Exception> Errors = new();
        public void Emit(Serilog.Events.LogEvent e) { if(e.Exception!=null) Errors.Add(e.Exception); }
    }

    static void RestFactory(bool restart)
    {
        var s = new EndSeat("together");
        Confirm(s); PeerInRun(s);
        var revision = s.Pair.Revision;
        s.Pair.BeginNewGame();
        var mode = Blank<dc.LaunchMode.NewGame>();
        var title = s.Main.user;
        var broken = Player(3);
        broken.hero=null;
        smokeLoad=()=>broken.user;
        nativeGame=null;
        if (restart)
        {
            s.Net.HostLoadingGeneration=s.Net.BeginHostRestart(777);
            s.Net.HostLaunchTime=Environment.TickCount64;
            GameDataSync.BeginSameRunRestart(777);
        }
        else
        {
            LobbySession._inActualRun=false;
            RunLaunchCoordinator.OnRoleChanged(NetRole.Host,NetRole.None);
            RunLaunchCoordinator.OnRoleChanged(NetRole.None,NetRole.Host);
        }
        int calls=0;
        var error=new InvalidOperationException("paddingLeft",new Exception("resize"));
        var sink=new FactoryLog();
        var saved=Serilog.Log.Logger;
        var old=typeof(GameDataSync).GetField("_log",All).GetValue(null);
        using var logger=new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        Serilog.Log.Logger=logger; Static(typeof(GameDataSync),"_log",logger);
        Game result;
        bool escaped=false;
        try
        {
            result=PairNativeIO.GameHook((main,_)=>{
                main.user=broken.user;
                try { GameDataSync.user_hook_new_game((_,_,_,_,_,_)=>{calls++; throw error;},broken.user,777,null,false,false,mode); }
                catch { escaped=true; throw; }
                return broken; // #5646:156 and #5644:79 can still read User.game
            },s.Main,mode);
        }
        finally { Serilog.Log.Logger=saved; Static(typeof(GameDataSync),"_log",old); GameDataSync.CancelSameRunRestart(); }
        if(!restart)
        {
            smokeProcess=Blank<TitleScreen>(); // the destination installed its fallback before the queue drains
            try { EndPump(); } finally { smokeProcess=null; }
        }
        Console.WriteLine($"  calls={calls} returned={result!=null} logged={sink.Errors.Contains(error)} escaped={escaped} titles={endTitles.Count} failure={s.Net.HostRestartFailure}");
        Check(calls==1 && result==null && !escaped && sink.Errors.Contains(error) && error.StackTrace!=null && s.Main.user==title &&
            s.Pair.NativeLoadFailed && endTitles.Count==0 && (restart ? s.Net.HostRestartFailure=="native-new-game" : Notices("Could not load")==1),
            "one return owner, original error and no half-game");
        Check(PairNativeIO.GameHook((_,_)=>{ calls++; return broken; },s.Main,mode)==null && calls==1,"failed launch fenced");
        PairMode.Leave(); PairMode.Request();
        var next=PairMode.Bind(s.Pair.Store.Root[..s.Pair.Store.Root.IndexOf(Path.Combine("TwinCells","Pairs"),StringComparison.Ordinal)],s.Ids,true);
        next.Reconcile(revision); next.BeginNewGame();
        var fresh=Player(4); smokeLoad=()=>fresh.user;
        Check(PairNativeIO.GameHook((_,_)=>fresh,s.Main,mode)==fresh && !next.NativeLoadFailed && next.Revision==revision,"clean next start");
    }

    // EndFix runs the mask bytecode. Here follow EXIT across the actual exchange before the title.
    static void RefusalRows(Action<string,Action> row)
    {
        foreach (string cause in new[]{"Ready","InitHook","partner before control","partner in run"})
            row("LAST1 exit "+cause, () => RefusalExit(cause));
        foreach (bool host in new[]{true,false})
            row($"FIX1.1 New plain EXIT host={host}",()=>OpeningExit(host));
        row("FIX1.2 lost link before Ready",OpeningLoss);
    }

    static void OpeningExit(bool host)
    {
        var s=new EndSeat("together",draft:false); PeerInRun(s);
        var other=Player(5); LinkWorld(other);
        using var seats=new EndPair(s);
        seats.Begin(0);
        var node=host?s.Net:seats.Guest;
        var world=host?s.Game:other;
        var pair=host?s.Pair:seats.Other;
        LobbySession._inActualRun=false; node.AwaitingReadyHero=true;
        world.curCine=Blank<dc.cine.GiantDisapeared>(); smokeProcess=world; endFading=true;
        try
        {
            seats.WatchGuestExit();
            seats.Leave(!host); seats.Deliver(); // real AtTitle -> plain EXIT, no playResume
            FocusRest(node,pair,world);
            EndPump();
            world.curCine=null;
            if(node.AwaitingReadyHero)
                typeof(ModEntry).GetMethod("MarkReadyHero",All).Invoke(ModEntry.Instance,new object[]{world,world.hero});
            EndPump(); seats.Deliver();
            Console.WriteLine($"  titles={endTitles.Count} inRun={LobbySession.IsInActualRun()} playing={node.PairPlaying} notice={s.LobbyLine}");
            Check(endTitles.Count==1 && endTitles[0].Net==node && !node.PairPlaying && !LobbySession.IsInActualRun() &&
                !node.AwaitingReadyHero && !pair.NativeLoadFailed && Notices("partner")==1 && s.LobbyLine==smokeNotices.Single(),
                "plain exit retires PLAY before control and explains why once");
        }
        finally { endFading=false; smokeProcess=null; FocusRest(s.Net,s.Pair,s.Game); }
    }

    static void OpeningLoss()
    {
        var s=new EndSeat("together",draft:false);
        LobbySession._inActualRun=false; s.Net.AwaitingReadyHero=true;
        smokeProcess=s.Game; endFading=true;
        try
        {
            s.Partner("gone");
            Check(PairMode.Enabled && PairMode.Bound==null,"worker retired the session during the opening");
            typeof(ModEntry).GetMethod("MarkReadyHero",All).Invoke(ModEntry.Instance,new object[]{s.Game,s.Game.hero});
            EndPump(); EndPump();
            Console.WriteLine("  "+Seat(s));
            Check(endTitles.Count==1 && !s.Net.AwaitingReadyHero && !LobbySession.IsInActualRun() && SessionPhase()=="Lobby" &&
                smokeNotices.Count==1 && Notices("partner")==1,"one explained exit from the live ownerless Game");
        }
        finally { endFading=false; smokeProcess=null; }
    }

    static void ContinueAfterFailedRestart()
    {
        var s=new EndSeat("together",draft:false); PeerInRun(s);
        Populated(s.Game,"PrisonStart",9);
        PauseMenu(s.Game);
        try
        {
            RestSave(s.Game); s.Launch(null,null,reachesNewGame:false);
            Confirm(s); LobbySession.FinishPairRestart(s.Net); EndPump();
        }
        finally { restartYes=null; }
        Check(s.Launches==1 && s.Net.ManualRestartDepartingWorld==s.Game && !s.Net.RestartPending,"pause launch before claim");
        var revision=s.Pair.Revision;
        var saveRoot=s.Pair.Store.Root[..s.Pair.Store.Root.IndexOf(Path.Combine("TwinCells","Pairs"),StringComparison.Ordinal)];
        nativeGame=null; smokeLoad=()=>null; // Main.transition has disposed the old world
        var failed=PairNativeIO.GameHook((_,_)=>throw new Exception("unexpected creation"),s.Main,Blank<dc.LaunchMode.NewGame>());
        Check(failed==null && s.Pair.NativeLoadFailed,"checkpoint read refused before User.newGame");
        LobbySession.ReturnPairToLobby(s.Net); // ClientWorldExit's null destination installs a title
        smokeProcess=Blank<TitleScreen>();
        try
        {
            EndPump(); s.Partner("gone"); s.Partner("together"); s.Link(true);
            var next=PairMode.Bind(saveRoot,s.Ids,true);
            next.Reconcile(revision); next.AcceptPlay(revision,next.Store.Head.Manifest.CoopId,true);
            smokeLoad=()=>PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),Blob(next.Content(PairStore.World))));
            LobbySession.OnMainLaunchGame((_,_,_,_)=>s.Launches++,s.Main,Blank<dc.LaunchMode.LoadSave>(),null,null);
            Console.WriteLine($"  launches={s.Launches} old={s.Net.ManualRestartDepartingWorld!=null} restoring={next.NeedsRestore}");
            Check(s.Launches==2 && next.NeedsRestore && !next.NativeLoadFailed && s.Net.ManualRestartDepartingWorld==null &&
                next.Revision==revision,"same node launches Continue from the confirmed checkpoint");
        }
        finally { smokeProcess=null; }
    }

    sealed partial class EndPair
    {
        internal int Refusals;
        internal void WatchGuestExit() => g.ExitRequested=()=>CallNode<object>(Guest,"OnPairMain",Guest.CurrentPairLink,
            (Action)LobbySession.PairReturnToTitle);
        internal void ArmContinue()
        {
            Field(h,"playResume",true); Field(g,"playResume",true);
            g.LoadRefused=()=>Refusals++;
            h.LoadRefused=()=>CallNode<object>(Seat.Net,"OnPairMain",Seat.Net.CurrentPairLink,
                (Action)(()=>LobbySession.PartnerLoadRefused(Seat.Net)));
        }
    }

    static void RefusalExit(string cause)
    {
        var s=new EndSeat("together",draft:false); PeerInRun(s);
        var other=Player(5);
        Populated(s.Game,"PrisonStart",9); Populated(other,"PrisonStart",9);
        using var seats=new EndPair(s,()=>NativeHero.Capture(s.Ids.Peer,other));
        seats.Begin(0);
        RestSave(s.Game); seats.Checkpoint(); seats.ArmContinue();
        var head=s.Pair.Revision;
        bool inRun=cause=="partner in run";
        if (!inRun) s.Pair.BeginContinue(); // no verified decode: real RestoreReady / PrepareHero must refuse
        LobbySession._inActualRun=inRun;
        s.Net.AwaitingReadyHero=!inRun;
        smokeProcess=s.Game;
        int init=0;
        endFading=true;
        try
        {
            if(cause=="InitHook")
                typeof(PairNativeIO).GetMethod("InitHook",All).CreateDelegate<dc.en.Hook_Hero.hook_init>()(_=>init++,s.Game.hero);
            else if(cause.StartsWith("partner")) { seats.Other.NativeLoadFailed=true; seats.Leave(false); seats.Deliver(); }
            else typeof(ModEntry).GetMethod("MarkReadyHero",All).Invoke(ModEntry.Instance,new object[]{s.Game,s.Game.hero});
            EndPump(); EndPump(); seats.Deliver();
            Console.WriteLine($"  exits={endTitles.Count} refusals={seats.Refusals} phase={SessionPhase()} notice={s.LobbyLine}");
            Check(endTitles.Count==1 && !s.Net.PairPlaying && SessionPhase()=="Lobby","retire PLAY before the title");
            Check((cause.StartsWith("partner") || seats.Refusals==1) &&
                (cause!="InitHook" || init==1) && s.LobbyLine?.Contains("Could not load")==true &&
                Notices("Could not load")==1 && s.Pair.Store.Head.Hash==head && !s.Pair.HasPending,
                "immediate load-refused, one visible reason, checkpoint intact");
        }
        finally { endFading=false; smokeProcess=null; }
    }

    static void RestArrival(string variant)
    {
        var s=new EndSeat("together",draft:false); PeerInRun(s);
        var other=Player(5);
        Populated(s.Game,"PrisonStart",9); Populated(other,"PrisonStart",9);
        bool hasBody=true;
        using var seats=new EndPair(s,()=>hasBody ? NativeHero.Capture(s.Ids.Peer,other) : null);
        seats.Begin(0);
        RestSave(s.Game); seats.Checkpoint();
        var before=s.Pair.Revision;
        bool exit=variant!="no exit";
        seats.Door(variant=="other floor" ? "Ossuary" : "T_Courtyard",variant);
        Populated(s.Game,"T_Courtyard",13);
        hasBody=variant=="answered";
        if(hasBody) Populated(other,"T_Courtyard",13);
        RestSave(s.Game); s.Pair.Flush(); seats.Deliver();
        s.Game.data.money+=10;
        RestSave(s.Game); s.Pair.Flush(); seats.Deliver();
        seats.Lobby(exit);
        if(variant=="unattested")
        {
            Check(s.Pair.Revision==before && seats.Other.Revision==before && !s.Pair.HasPending &&
                s.Pair.CanContinue(out _) && seats.Other.CanContinue(out _) && s.Pair.Store.AsideDrafts().Count==2,
                "stranded arrival blocks Continue");
            other=RestLoad(seats.Guest,seats.Other,other,true);
            s.Game=RestLoad(s.Net,s.Pair,s.Game,true);
            Check(s.Game.data.mainLevel.ToString()=="PrisonStart" && other.data.mainLevel.ToString()=="PrisonStart",
                "both seats restore the prior floor, with their own bodies");
        }
        else if(hasBody) Check(!s.Pair.HasPending && s.Pair.Revision!=before && seats.Other.Revision==s.Pair.Revision &&
            s.Pair.Store.AsideDrafts().Count==0,"attested arrival must publish");
        else Check(s.Pair.HasPending && s.Pair.Store.AsideDrafts().Count==0,"unrelated waiting draft moved");
    }

    static void RestPause(string start, int loot, bool client, string language="en")
    {
        var s = new EndSeat("together", loot, draft:false);
        PeerInRun(s);
        var other = Player(5);
        Populated(s.Game,"PrisonStart",9); Populated(other,"PrisonStart",9);
        HeroRecord Hero() => NativeHero.Capture(s.Ids.Peer, other);
        using var seats = new EndPair(s, Hero);
        seats.Begin(loot);
        if (loot == 1) LiveLoot(s);
        void RoomsApart(bool apart) =>
            Field(smokeLoot.GetField("channel",All).GetValue(liveLoot.GetValue(null)),"<Alone>k__BackingField",apart);
        void PumpRestart()
        {
            typeof(LobbySession).GetMethod("CheckPairRestart",All).Invoke(null,null);
            EndPump(); seats.Deliver();
        }
        void Cut()
        {
            if (loot == 1)
            {
                var run = liveLoot.GetValue(null);
                Field(run, "saveRequested", false);
                var hero = Hero();
                FreezeSmoke(run,hero.Encode(),320);
                seats.Other.FreezeHero(smokeProof.Cut,17,4,hero);
            }
            RestSave(s.Game);
            Check(s.Pair.HasPending, "full save entered PAIR");
        }
        try
        {
            Cut();
            seats.Checkpoint();
            bool resume = start is "continue" or "floor";
            var descriptor = RunLaunchCoordinator.GetCurrentHostDescriptor();
            var hostFocus = SaveLaunchCoordinator();
            RunLaunchCoordinator.OnRoleChanged(NetRole.Host,NetRole.Client);
            LobbySession._role = NetRole.Client;
            FocusRest(seats.Guest, seats.Other, other);
            typeof(NetNode).GetMethod("NoteIncomingHandshakeLine",All).Invoke(seats.Guest,new object[]{NetNode.BuildWelcomeLine().Trim()});
            PauseDispatch(seats.Guest, RestartWire.Baseline(0,0,0),1);
            Check(RunLaunchCoordinator.TryAcceptRemoteDescriptor(descriptor,null,true,out _,out _,out _) &&
                RunLaunchCoordinator.TryAcceptRemoteExecute(new(descriptor.SessionId,1,1),out _), "peer run");
            RunLaunchCoordinator.MarkLocalLoading(1,"fixture");
            if (!resume) seats.Guest.LastLiveWorld = other;
            other = RestLoad(seats.Guest, seats.Other, other, resume);
            if (start=="death") { other=Player(5); Populated(other,"PrisonStart",9); seats.AfterDeath(seats.Guest,other); FocusRest(seats.Guest,seats.Other,other); }
            if (start=="floor") Populated(other,"Ossuary",13);
            bool guestLive = ModEntry.IsPreviousWorldLive(seats.Guest);
            string request = null;
            // DefaultPause Yes #37845 ops 24/34/62. #5640 invokes the save hook before launch.
            if (client)
            {
                PauseMenu(other);
                downLines.Clear();
                if (start is "pending" or "manual" or "fade" or "manual fade")
                {
                    PendingYes(seats,other,start.StartsWith("manual"),start.EndsWith("fade"));
                    return;
                }
                if (start=="host seed")
                {
                    // The host's next run after an ending: the guest's copy is over (User.endMainGame) and no RESTART runs.
                    other.user.mainGame=null;
                    Field(ModEntry.Instance,"_netRole",NetRole.Client); Static(typeof(ModEntry),"_net",seats.Guest);
                    Check(LobbySession.IsInActualRun() && !seats.Guest.RestartPending && Game.Class.ME != null &&
                        ModEntry.Instance.RefuseGuestRunEnd(),$"a story exit is refused here: run={LobbySession.IsInActualRun()} " +
                        $"pending={seats.Guest.RestartPending} game={Game.Class.ME != null} alive={seats.Guest.IsAlive}");
                    int notices=smokeNotices.Count;
                    pinnedLaunches=0;
                    LobbySession.RestartCurrentWorldWithLoading(other,Blank<dc.LaunchMode.NewGame>());
                    Check(pinnedLaunches==1 && smokeNotices.Count==notices && !downLines.Any(x=>x.StartsWith("RESTART|pause|")),
                        "the guest's own restart must launch: "+pinnedLaunches);
                    Field(ModEntry.Instance,"_netRole",NetRole.None);
                    return;
                }
                if (start=="stopped") StopExchange(seats.Guest);
                if (start=="story") Static(typeof(TwinCells.Story.ManualStoryRuntime),"lastFailure",null);
                RestSave(other);
                var main=Blank<dc.Main>(); main.user=other.user;
                LobbySession.OnMainLaunchGame((_,_,_,_) => s.Launches++, main, Blank<dc.LaunchMode.NewGame>(),null,null);
                request = downLines.SingleOrDefault(x=>x.StartsWith("RESTART|pause|"));
                if (start=="story")
                {
                    Check(request==null && s.Launches==0 && Notices("Story progress")==1,"guest story refusal");
                    CheckResumed(other);
                    return;
                }
                if (start=="stopped")
                {
                    Check(request==null && s.Launches==0,"no request to a stopped exchange");
                    CheckStopped();
                    return;
                }
                if (start is "requested" or "silent" or "hold" or "begin" or "ending" or "late begin" or
                    "floor change" or "link" or "lobby" or "downed" or "ru" or "es")
                {
                    Check(request==RestartWire.PauseRequest(0,1).Trim() && s.Launches==0,"one request, no local launch");
                    if (start=="requested") CheckResumed(other);
                    else GuestAnswer(seats.Guest,start);
                    return;
                }
            }
            hostFocus(); LobbySession._role = NetRole.Host;
            s.Game = RestLoad(s.Net, s.Pair, s.Game, resume);
            if (start=="death") { s.Game=Player(2); Populated(s.Game,"PrisonStart",9); seats.AfterDeath(s.Net,s.Game); FocusRest(s.Net,s.Pair,s.Game); }
            if (start=="floor") Populated(s.Game,"Ossuary",13);
            s.Main.user = s.Game.user;
            if (start is "apart" or "reunited")
            {
                RoomsApart(true);
                if (client) RestSave(s.Game); // a room change already requested a host save
            }
            Console.WriteLine($"  live host={ModEntry.IsPreviousWorldLive(s.Net)} guest={guestLive} request={request}");
            if (client)
            {
                Check(request == RestartWire.PauseRequest(start=="death"?1:0,1).Trim() && s.Launches==0, "guest delegates restart");
                seats.Request(request);
                EndPump();
            }
            else
            {
                PauseMenu(s.Game);
                RestSave(s.Game);
                Check(s.Pair.HasPending == (loot==0), "synchronous ordinary save or outstanding loot cut");
                s.Launch(null,null,reachesNewGame:false);
            }
            seats.Deliver(); EndPump(); seats.Deliver();
            if (start is "waiting" or "down" or "death cut" or "back")
            {
                Check(seats.Releases==0 && s.HeldNode=="held" && !s.Game.paused && !s.Pair.HasPending,
                    "waiting for a cut with both worlds running");
                if (start=="waiting") CheckResumed(s.Game);
                else if (start=="back")
                {
                    restartYes=null;
                    PauseMenu(s.Game,quit:true); // a second pause menu while the guest finishes the choice
                    Cut();
                    PumpRestart();
                    EndPump();
                    Check(s.HeldNode=="held" && seats.Releases==0,"host has paused before RELEASE");
                    BackUnderHold(s.Game);
                }
                else
                {
                    nowMs=20000;
                    s.PartnerDown(); s.Fall(); s.LieFor(2000);
                    Check((bool)typeof(ModEntry).GetField("_allDownedRestartQueued",All).GetValue(ModEntry.Instance),"death latched");
                    if (start=="death cut")
                    {
                        restartYes=null;
                        seats.Deliver(); EndPump(); seats.Deliver();
                        Check(seats.Releases==1 && !s.Net.RestartPending && !s.Pair.HasPending,"death RELEASE before callback");
                        Cut(); // SharedLootRun.Frame before the main queue drains
                        EndPump();
                        Console.WriteLine($"  after cut pending={s.Pair.HasPending} restart={s.Net.RestartPending} hold={s.HeldNode}");
                        Check(!s.Net.RestartPending && s.HeldNode=="held" && s.Launches==0,"death launched over a pending draft");
                        for(int i=0;i<8;i++) PumpRestart();
                        Check(seats.Releases==2 && !s.Pair.HasPending && seats.Other.Revision==s.Pair.Revision &&
                            s.Pair.Store.Head.Manifest.Generation==2 && s.Net.HostDeathLaunchDue,"both confirmed the late cut");
                        pinnedLaunches=0;
                        pauseReadyHero=null;
                        Ticks(2);
                        Check(pinnedLaunches==1 && s.Launches==0 && endTitles.Count==0 && s.Pair.ProfileLaunch &&
                            s.Net.RestartPending && s.Net.HostRestartFailure==null,"one death launch and no menu launch");
                        seats.Other.BeginNewGame();
                        return;
                    }
                    Static(typeof(LobbySession),"pairHoldStarted",Environment.TickCount64-5001);
                    for(int i=0;i<8;i++) PumpRestart();
                    Check(s.Net.HostDeathLaunchDue && s.Net.RestartPending && s.Launches==0 && seats.Releases==1 &&
                        endTitles.Count==0 && Notices("Restart unavailable")==0,"death replaces waiting restart: "+Seat(s));
                    return;
                }
            }
            if (start=="timeout")
            {
                Static(typeof(LobbySession),"pairHoldStarted",Environment.TickCount64-5001);
                noticeLanguage=language; smokeRussian=language=="ru";
                try { PumpRestart(); } finally { noticeLanguage="en"; smokeRussian=false; }
                string hint=language switch { "ru"=>"предмет", "es"=>"objeto", _=>"item swap" };
                Console.WriteLine("  timeout: "+string.Join(" | ",smokeNotices));
                Check(s.Launches==0 && !s.Game.paused && seats.Releases==0 && s.HeldNode=="free" &&
                    smokeNotices.Count(n=>n.Contains(hint))==1 && endTitles.Count==0 && !s.Pair.NativeLoadFailed,
                    "timed out menu cut left the run or sent an early hold");
                return;
            }
            if(start is "late" or "reunited")
            {
                Check(seats.Releases==1 && !s.Pair.HasPending && s.Launches==0,"RELEASE before main callback");
                if (start=="reunited") RoomsApart(false);
                else RestSave(s.Game);
            }
            if (start=="apart")
                Check((bool)smokeLoot.GetField("saveRequested",All).GetValue(liveLoot.GetValue(null)) &&
                    !s.Pair.HasPending,"no new cut while apart");
            else if (!client && loot == 1 && start!="back")
            {
                Console.WriteLine($"  before cut releases={seats.Releases} hold={s.HeldNode} pending={s.Pair.HasPending}");
                Cut();
            }
            for (int i=0; i<10; i++) PumpRestart();
            Console.WriteLine("  " + Seat(s) + $" releases={seats.Releases} pending={s.Pair.HasPending} deathPath={s.Net.HostDeathLaunchDue}");
            Check(guestLive && seats.Releases==(start is "late" or "reunited"?2:1) && !s.Pair.HasPending && seats.Other.Revision==s.Pair.Revision &&
                s.Pair.Store.Head.Manifest.Generation==(client || start=="apart"?1:start=="late"?3:2) && endTitles.Count==0 && !s.Pair.NativeLoadFailed &&
                (client ? s.Net.HostDeathLaunchDue && s.Net.RestartPending : s.Launches==1 && s.Pair.ProfileLaunch),
                "one restart from the agreed checkpoint");
            if (start=="music") CheckResumed(s.Game,noMusic:true);
            seats.Other.BeginNewGame();
        }
        finally { restartYes=null; FocusRest(s.Net,s.Pair,s.Game); }
    }
}
