using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using TwinCells.Difficulty;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using TwinCells.Restart;

// NET13 PAIRA. A run must always be able to end and to start again: who is present, the state of the pair link and
// the state of the save decide what a death, a pause Restart, an ending and the Boss Rush door do on the host.
// Compile beside PairNativeFixture. The native world, the title transition and the socket are stand-ins. Every
// decision, the pair store, the exchange and the launch coordinator are the shipped ones.
public static partial class PairNativeFixture
{
    const string SaveHint = "last save";
    static readonly List<string> endFinals = new();
    static readonly List<(NetNode Net, bool Closing, bool InRun)> endTitles = new();
    static bool endPreviousLive, endBoundary;
    static int endBoundarySeed;
    static TaskCompletionSource endWorker;
    static SmokeLog endLog;
    static Action endWrite; // Main.writeSave
    static readonly Queue<string> endToGuest = new();

    public static bool EndPrevious(ref bool __result) { __result = endPreviousLive; return false; }
    public static bool EndFinal(string __0) { endFinals.Add(__0); return false; }
    // Boot.returnToMainMenu disposes the world, and the new title runs the mod's own exit rule first.
    static bool endFading; // Boot.returnToMainMenu fades out first, and the world runs on until then
    public static bool EndTitle()
    {
        endTitles.Add((LobbySession.NetRef, LobbySession.ClosingClientWorld, LobbySession._inActualRun));
        if (endFading) return false;
        nativeGame = null;
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        LobbySession.ClosingClientWorld = false;
        return false;
    }
    public static bool EndRelease()
    {
        var role = LobbySession._role;
        LobbySession.NetRef = null;
        ModEntry._net = null;
        LobbySession._role = NetRole.None;
        RunLaunchCoordinator.OnRoleChanged(role, NetRole.None);
        return false;
    }
    static dc.libs.Process smokeProcess; // Main.curProcess
    public static bool EndMain(ref dc.Main __result) { __result = Blank<dc.Main>(); __result.curProcess = smokeProcess; return false; }
    public static bool EndWrite(ref bool __result) { endWrite?.Invoke(); __result = !savePutOff; return false; }
    public static bool EndToGuest(string __1, ref Task __result) { endToGuest.Enqueue(__1.TrimEnd()); __result = Task.CompletedTask; return false; }
    public static bool EndSameRun(int __0)
    {
        if (endThrough) return false;
        if (!endBoundary) return true;
        endBoundarySeed = __0;
        throw new RestartRoute("boundary");
    }

    static void InstallRunEnd()
    {
        Install();
        // GameProxy's Param0 and Param1 accessors are named get_65536 and get_65537.
        Properties(typeof(dc.LaunchMode.NewGame),"65536 65537");
        IsolateNodes();
        Properties(typeof(dc.Entity), "xr yr _targetable destroyed spr");
        InstallDowned();
        // The all-down restart must reach the real boundary gate.
        Hooks.Unpatch(typeof(LobbySession).GetMethod("BeginHostWorld", All), HarmonyPatchType.Prefix, Hooks.Id);
        var hud = typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI);
        Hooks.Unpatch(hud.GetMethod("PushSystemMessage", All), HarmonyPatchType.Prefix, Hooks.Id);
        Stub(hud, "PushSystemMessage", nameof(SmokeNotice));
        Properties(typeof(dc.Main), "user curProcess waitToSave");
        Properties(typeof(dc.UserStats), "bossRushData");
        Stub(typeof(Game), "isTraining", nameof(InsideTraining));
        Stub(typeof(Game), "isScoring", nameof(InsideDaily));
        Properties(typeof(dc.libs.Process), "paused destroyed");
        Properties(typeof(Game), "wasModalPause");
        Stub(typeof(Game), "resume", nameof(MenuResume));
        Stub(typeof(Level), "playMusic", nameof(MenuMusic));
        Stub(typeof(dc.Main), "get_Class", nameof(SmokeMainClass));
        Stub(typeof(dc._Main), "get_ME", nameof(EndMain));
        Stub(typeof(dc.Main), "writeSave", nameof(EndWrite));
        Stub(typeof(dc.tool.Save), "get_Class", nameof(SmokeSaveClass));
        Stub(typeof(dc.tool._Save), "get_tryLoad", nameof(SmokeLoad));
        Stub(typeof(NetNode), "SendLineToSteamClientSafe", nameof(EndToGuest));
        Stub(typeof(TwinCells.UI.GameLanguage), "IsRussian", nameof(SmokeLanguage));
        Stub(typeof(LobbySession), "Localize", nameof(ExitLocalize));
        Stub(typeof(LobbySession), "ForceExitToMainMenu", nameof(EndTitle));
        Stub(typeof(LobbySession), "PublishLobbyDifficulty", nameof(Skip));
        Stub(typeof(LobbySession), "RequestLobbyMenuRefresh", nameof(Skip));
        Stub(typeof(LobbySession), "ResetSteamState", nameof(Skip));
        Stub(typeof(LobbySession), "GetTitleScreen", nameof(Skip));
        Properties(typeof(dc.ui.Confirmation), "from");
        Stub(typeof(LobbySession), "IsConfirmedPauseRestart", nameof(FixtureTrue));
        Stub(typeof(LobbySession), "PrepareCurrentWorldForRestartTransition", nameof(Skip));
        Stub(typeof(ModEntry), "IsPreviousWorldLive", nameof(EndPrevious));
        Stub(typeof(ModEntry), "ReleaseSessionOwner", nameof(EndRelease));
        Stub(typeof(NetNode), "SendControlAndFlush", nameof(EndFinal));
        Stub(typeof(GameDataSync), "BeginSameRunRestart", nameof(EndSameRun));
        Stub(typeof(MUser), "UpdateCoopRunSeed", nameof(FixtureTrue));
    }

    // What the constructor of ModEntry makes and these rows touch.
    static readonly string[] EntryCollections = {"_remoteDowned","_scratchRemoteActiveIds","_scratchStaleRemoteIds",
        "_remoteReviveVisibilityGraceUntilTicks","_downedAnnouncements","_pendingBossCineApplyByLevel","_suppressBossCineEchoByLevel",
        "_completedBossCineLevels","_appliedBossHeroTeleportLevels","_remoteDownedCines","_scratchStaleCorpseIds","_safeReviveAnchors"};
    static void FillEntry(ModEntry entry)
    {
        foreach (var name in EntryCollections)
        {
            var field = typeof(ModEntry).GetField(name, All);
            field.SetValue(entry, field.FieldType.IsArray ? Array.CreateInstance(field.FieldType.GetElementType(), 32) : Activator.CreateInstance(field.FieldType));
        }
    }

    // One host seat in a live run. partner: together, gone (connection lost), lobby (reconnected, waits in the pair
    // lobby), left (went to the title, the connection stays) or none (an ordinary slot).
    sealed class EndSeat
    {
        internal readonly NetNode Net;
        internal Game Game;
        internal readonly PairSession Pair;
        internal readonly PairIdentity Ids;
        internal readonly dc.Main Main = Blank<dc.Main>();
        internal PairWorker Worker;
        TaskCompletionSource finished;
        readonly ModEntry entry = Blank<ModEntry>();
        readonly Action<NetNode> maintain;
        internal int Launches;

        internal EndSeat(string partner, int loot = 0, bool draft = true, bool rush = false)
        {
            endTitles.Clear(); endFinals.Clear(); smokeNotices.Clear(); smokeRussian = false;
            endPreviousLive = true;
            LobbySession.ClearStorageNotice();
            LobbySession.ClosingClientWorld = false;
            LobbySession._deathRestartCooldownUntil = DateTime.MinValue;
            LobbySession.ResetRunLaunchCompatStateLocked();
            Static(typeof(LobbySession), "_pendingRefusal", null);
            Net = Node(true);
            Net.LastLiveWorld = Game = nativeGame = Player(2);
            LinkWorld(Game);
            Main.user = Game.user;
            entry.game = Game;
            typeof(ModCore.Module).GetField("<Logger>k__BackingField", All).SetValue(entry, Serilog.Log.Logger);
            Field(entry, "_netRole", NetRole.Host);
            FillEntry(entry);
            maintain = typeof(ModEntry).GetMethod("MaintainLocalFakeDeath", All).CreateDelegate<Action<NetNode>>(entry);
            typeof(ModEntry).GetProperty("Instance", All).SetValue(null, entry);
            ModEntry._net = Net; ModEntry.me = Game.hero;
            Array.Clear(ModEntry.clientIds);
            RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Host);
            LobbySession._role = NetRole.Host;
            if (partner != "none")
            {
                Ids = new(PlayerId.Lan(Guid.NewGuid()), PlayerId.Lan(Guid.NewGuid()));
                PairMode.Request();
                Pair = PairMode.Bind(Path.Combine(root, Guid.NewGuid().ToString("N")), Ids, true);
                Pair.AcceptPlay("-", Guid.NewGuid().ToString("N"), false, loot * 17);
                if (draft) Draft(loot);
                Link(true);
            }
            string kind=rush?"dc.LaunchMode+BossRush":LiveKind;
            var run = RunLaunchCoordinator.CreateOrReuseHostDescriptor(777, 1, kind, rush?"BossRushZone":"PrisonStart", null, 0, 0, 0, 1, 2, 0);
            Net.SendRunLaunchCommit(run);
            Net.SendRunLaunchExecute(RunLaunchCoordinator.MarkHostExecute(run));
            Net.SendSeed(1, 777, kind);
            RunLaunchCoordinator.MarkLocalLoading(1, "fixture-run-end");
            Net.SendRunLevelReady(RunLaunchCoordinator.MarkLocalPlaying(run.InitialLevelId));
            LobbySession._inActualRun = true;
            CoopDifficultyHooks.Session.EndRun("fixture");
            CoopDifficultyHooks.Session.BeginRun(CoopDifficulty.Normal, loot, "new");
            Partner(partner);
        }

        // The level-entry save of this floor. The partner has not confirmed it.
        void Draft(int loot)
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            var hero = NativeHero.Capture(Ids.Local, Game);
            if (loot == 0) Pair.Save([1], new("PrisonCourtyard",17,4,2,false,now,2), hero);
            else Pair.Save([1], new("PrisonCourtyard",17,4,2,false,now,2,1), hero, loot: new(1,17,7),
                proof: new(Guid.NewGuid(), new string('a',64)));
            Pair.Flush();
        }

        internal void Link(bool playing)
        {
            var link = new NetNode.PairLink(new object());
            link.Worker = Worker = InlineWorker(LiveExchange(playing), out finished);
            endWorker = finished;
            link.Boundary = playing ? null : "lobby";
            _ = typeof(NetNode).GetProperty("PairLock", All).GetValue(Net);
            Field(Net, "_pairLink", link);
        }

        internal void Partner(string state)
        {
            var clients = (IDictionary)typeof(NetNode).GetField("_steamClients", All).GetValue(Net);
            clients.Clear();
            bool connected = state is not ("gone" or "none");
            if (connected)
            {
                var peer = new NetNode.SteamClientConnection(new Steamworks.CSteamID(42), 2);
                peer.TryCompleteHandshake();
                clients[2] = peer;
            }
            Field(Net, "_connectedClientCount", connected ? 1 : 0);
            if (state is "gone" or "lobby")
            {
                finished.TrySetResult(); // a stopped worker returns
                Net.RetirePair(Net.CurrentPairLink?.Peer);
                RunLaunchCoordinator.OnRemoteDisconnected(NetRole.Host);
                if (!PairMode.Retiring.Wait(5000)) throw new Exception("pair link did not retire");
            }
            if (state == "lobby") Link(false);
            if (state == "left") typeof(PairExchange).GetField("PartnerLeft", All)?.SetValue(Worker.Current, true);
        }

        internal int Commands => ((BlockingCollection<Action<PairExchange>>)typeof(PairWorker).GetField("work", All).GetValue(Worker)).Count;

        internal void WriteSave()
        {
            Pair.Save([3], new("PrisonCourtyard",17,4,2,false,DateTimeOffset.UtcNow.ToString("O"),2), NativeHero.Capture(Ids.Local, Game));
        }

        internal void Fall()
        {
            typeof(ModEntry).GetMethod("EnterLocalFakeDeath", All).Invoke(entry, new object[]{Game.hero, Net});
            downLines.Clear();
        }

        internal void PartnerDown()
        {
            var map = typeof(ModEntry).GetField("_remoteDowned", All);
            var state = Activator.CreateInstance(map.FieldType.GetGenericArguments()[1], true);
            Field(state, "LevelId", Game.curLevel.map.id.ToString());
            Field(state, "UpdatedAtTicks", FixtureTicks());
            ((IDictionary)map.GetValue(entry))[2] = state;
        }

        // The hero update keeps calling this while the hero lies down.
        internal void LieFor(int milliseconds)
        {
            for (int t = 0; t < milliseconds && (endTitles.Count == 0 || endFading); t += 50, nowMs += 50)
            {
                if (LobbySession.NetRef == Net) maintain(Net);
                // The one second between two restart attempts passes on the fixture clock too.
                if (t % 1000 == 0 && LobbySession._deathRestartCooldownUntil != DateTime.MinValue)
                    LobbySession._deathRestartCooldownUntil = DateTime.UtcNow.AddMilliseconds(-1);
                EndPump();
            }
        }

        // User.endMainGame and Main.writeSave run before the one launch of every ending.
        internal void EndRun()
        {
            Game.user.mainGame = null; Game.user.mainGameData = null;
            if (Pair == null) return;
            Pair.Save([9], new("",0,0,2,false,DateTimeOffset.UtcNow.ToString("O")), null, FixtureProfile(2));
            Pair.Flush();
        }

        internal void Launch(bool? fast, double? duration, bool reachesNewGame = true)
        {
            LobbySession.OnMainLaunchGame((_,_,f,d) => {
                if (f != fast || d != duration) throw new Exception("launch arguments changed");
                Launches++;
                if (!reachesNewGame) return;
                endPreviousLive = false; // Main.transition dropped the old world before User.newGame
                NewGame();
            }, Main, Blank<dc.LaunchMode.NewGame>(), fast, duration);
            EndPump();
        }

        internal string Boundary;
        internal void NewGame()
        {
            endBoundary = true; endBoundarySeed = 0;
            try { GameDataSync.user_hook_new_game((_,_,_,_,_,_) => throw new Exception("fresh lobby launch"), Blank<dc.User>(), 41, null, false, false, Blank<dc.LaunchMode.NewGame>()); }
            catch (RestartRoute) { }
            finally { endBoundary = false; }
            Boundary = ReadBoundary();
        }
        internal string ReadBoundary()
        {
            var restart = typeof(NetNode).GetField("_hostRestart", All).GetValue(Net);
            return restart == null ? null : (string)restart.GetType().GetField("Begin", All).GetValue(restart);
        }

        internal string Popup => typeof(LobbySession).GetField("_pendingRefusal", All).GetValue(null) is { } notice
            ? notice.GetType().GetField("Title", All).GetValue(notice) + "|" + notice.GetType().GetField("Detail", All).GetValue(notice) +
              "|" + notice.GetType().GetField("Body", All).GetValue(notice) : null;
        internal bool PopupForHost => typeof(LobbySession).GetField("_pendingRefusal", All).GetValue(null) is { } notice &&
            (bool)notice.GetType().GetField("Hosted", All).GetValue(notice);
        internal string LobbyLine => (string)typeof(LobbySession).GetField("_storageNotice", All).GetValue(null);
        internal string HeldNode => typeof(LobbySession).GetField("restartPairNode", All).GetValue(null) == null ? "free" : "held";
    }

    static void Static(Type type, string name, object value) => type.GetField(name, All).SetValue(null, value);

    static PairExchange LiveExchange(bool playing)
    {
        var exchange = Blank<PairExchange>();
        Field(exchange, "playing", playing);
        Field(exchange, "worldAdmitted", playing);
        Field(exchange, "view", new PairView(PairCopy.Ready));
        return exchange;
    }

    // A worker without its thread. The rows run its mailbox themselves.
    static PairWorker InlineWorker(PairExchange exchange, out TaskCompletionSource finished)
    {
        var worker = Blank<PairWorker>();
        Field(worker, "work", new BlockingCollection<Action<PairExchange>>(48));
        finished = new();
        Field(worker, "<Finished>k__BackingField", finished.Task);
        Field(worker, "current", exchange);
        return worker;
    }

    static T CallNode<T>(NetNode net, string method, params object[] args) => (T)typeof(NetNode).GetMethod(method, All).Invoke(net, args);
    static void SetLink(NetNode net, NetNode.PairLink link)
    {
        _ = typeof(NetNode).GetProperty("PairLock", All).GetValue(net);
        Field(net, "_pairLink", link);
    }

    // Both seats of one running pair world: two stores, two exchanges and the link code of two nodes. Every line enters
    // through the reader of the node that receives it.
    sealed partial class EndPair : IDisposable
    {
        internal readonly EndSeat Seat;
        internal readonly NetNode Guest;
        internal int GuestExits;
        readonly PairSession guest;
        readonly PairExchange h, g;
        readonly PairWorker guestWorker;
        readonly TaskCompletionSource guestFinished;
        readonly NetNode.SteamClientConnection peer;
        readonly Queue<(bool ToHost,string Line)> wire = new();

        internal EndPair(EndSeat seat, Func<HeroRecord> hero = null)
        {
            Seat = seat;
            downLines.Clear(); endToGuest.Clear();
            guest = new PairSession(new PairStore(Path.Combine(root, Guid.NewGuid().ToString("N")), new(seat.Ids.Peer, seat.Ids.Local),
                TwinCells.Startup.EnvironmentPins.HlbootSha256), false);
            PairExchange End(bool host, PlayerId local) => new(host, new(host, local, p => new(local, p)), _ => host ? seat.Pair : guest,
                line => wire.Enqueue((!host, line)), _ => {}, (_, reply) => reply(hero?.Invoke()), (_,_) => {}, _ => {});
            h = End(true, seat.Ids.Local); g = End(false, seat.Ids.Peer);
            h.Start(); g.Start();
            while (wire.TryDequeue(out var frame)) (frame.ToHost ? h : g).Receive(frame.Line);
            foreach (var end in new[]{h,g})
                foreach (var (name, value) in new[]{("playing",true),("worldAdmitted",true),("safe",false),("peerSafe",false)}) Field(end, name, value);

            peer = (NetNode.SteamClientConnection)((IDictionary)typeof(NetNode).GetField("_steamClients", All).GetValue(seat.Net))[2];
            var link = new NetNode.PairLink(peer) { Worker = seat.Worker, Boundary = null };
            Field(seat.Worker, "current", h);
            SetLink(seat.Net, link);
            void OnMain(Action action) => CallNode<object>(seat.Net, "OnPairMain", link, action);
            h.ExitRequested = () => OnMain(LobbySession.PairReturnToTitle);
            h.PauseRestart = name => OnMain(() => LobbySession.PausePairRestart(seat.Net, name));

            Guest = Node(false);
            Field(Guest, "ID", 2); Field(Guest, "_pairWelcome", true);
            guestWorker = InlineWorker(g, out guestFinished);
            SetLink(Guest, new NetNode.PairLink(null) { Worker = guestWorker, Boundary = null });
            g.ExitRequested = () => GuestExits++;
            LobbySession.NetRef = seat.Net;
        }

        void On(NetNode net, Action action)
        {
            LobbySession.NetRef = net;
            try { action(); }
            finally { LobbySession.NetRef = Seat.Net; }
        }

        // The worker's own failure path, up to the end of its thread.
        internal void Stop(bool host)
        {
            var (net, end) = host ? (Seat.Net, h) : (Guest, g);
            end.Fail("fixture");
            On(net, () => CallNode<object>(net, "PairFailure", "fixture", host ? peer : null));
            (host ? endWorker : guestFinished).TrySetResult();
        }

        static bool Run(PairWorker worker, PairExchange end)
        {
            bool any = false;
            var work = (BlockingCollection<Action<PairExchange>>)typeof(PairWorker).GetField("work", All).GetValue(worker);
            while (!(bool)typeof(PairWorker).GetField("stopping", All).GetValue(worker) && work.TryTake(out var action)) { action(end); any = true; }
            return any;
        }
        internal void RunHost() => Run(Seat.Worker, h);

        internal void Leave(bool host)
        {
            var net = host ? Seat.Net : Guest;
            On(net, net.PairAtTitle);
        }

        // readHost false leaves what arrives in the host's mailbox.
        internal void Deliver(bool readHost = true)
        {
            for (int i = 0; i < 400; i++)
            {
                bool any = (readHost && Run(Seat.Worker, h)) | Run(guestWorker, g);
                while (downLines.TryDequeue(out var line)) if (line.StartsWith("PAIR_")) wire.Enqueue((true, line));
                while (endToGuest.TryDequeue(out var line)) if (line.StartsWith("PAIR_")) wire.Enqueue((false, line));
                if (wire.TryDequeue(out var frame))
                    On(frame.ToHost ? Seat.Net : Guest, () => CallNode<object>(frame.ToHost ? Seat.Net : Guest, "ApplyPairLine", frame.Line, frame.ToHost ? peer : null));
                else if (!any) return;
            }
            throw new Exception("PAIR did not quiesce");
        }
        internal bool HostKnows => typeof(PairExchange).GetField("PartnerLeft", All)?.GetValue(h) is true;
        internal bool GuestPlaying => g.Playing;
        internal void ToHost(string line) => On(Seat.Net, () => CallNode<object>(Seat.Net, "ApplyPairLine", line, peer));

        public void Dispose() { guestFinished.TrySetResult(); guest.Dispose(); }
    }

    static void EndPump()
    {
        using (MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
        MainThreadPump.ProcessMainThreadQueue();
    }

    static string Seat(EndSeat s) => $"titles={endTitles.Count} launches={s.Launches} session={(LobbySession.NetRef == s.Net ? "open" : "ended")} " +
        $"final=[{string.Join(",", endFinals)}] hold={s.HeldNode} phase={SessionPhase()} notices=[{string.Join(" | ", smokeNotices)}] lobby=[{s.LobbyLine}] popup=[{s.Popup}]";

    // One unwrapped HUD line without a glyph filter. The longest text known to fit there is NotifyPairPaused.
    static void Fits(string text)
    {
        bool russian = text.Any(c => c is >= 'А' and <= 'я');
        if (text.Length > (russian ? 107 : 98) || text.Any(c => c >= 0x80 && c is < (char)0x400 or > (char)0x4FF)) throw new Exception("the text does not fit on the HUD: " + text);
    }

    // The host is at the title once, the session stays open and the pair lobby says why.
    static void AtLobby(EndSeat s, string text, string draft)
    {
        Console.WriteLine("  " + Seat(s));
        Check(endTitles.Count == 1 && endTitles[0].Net == s.Net && !endTitles[0].Closing && LobbySession.NetRef == s.Net && endFinals.Count == 0,
            "host reaches the title once with his session open");
        Check(!LobbySession._inActualRun && SessionPhase() == "Lobby" && s.HeldNode == "free" && CoopDifficultyHooks.Session.Run == CoopDifficulty.Unset,
            "the run is over and the lobby is free");
        Check(s.LobbyLine != null && s.LobbyLine.Contains(text) && smokeNotices.Count(n => n == s.LobbyLine) == 1, "one reason, in the run and in the lobby");
        Fits(s.LobbyLine);
        Check(s.Pair.Store.Waiting()?.Hash == draft && s.Pair.Store.Head == null, "the waiting save is untouched");
    }

    // The session is over as well. The next title shows the reason in a popup.
    static void AtTitle(EndSeat s, string text)
    {
        Console.WriteLine("  " + Seat(s));
        Check(endTitles.Count == 1 && endTitles[0].Net == null && endTitles[0].Closing && LobbySession.NetRef == null,
            "host reaches the title once, nothing can be saved or launched on the way");
        Check(s.Popup != null && s.Popup.Contains(text) && smokeNotices.Any(n => n.Contains(text)), "the title says why");
        foreach (var part in s.Popup.Split('|')) Fits(part);
    }

    public static void RunPairRunEnd(string directory)
    {
        root = directory;
        var errors = new List<string>();
        int rows = 0;
        var log = endLog = new SmokeLog();
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
        LobbySession._log = Serilog.Log.Logger;
        void Row(string name, Action body)
        {
            rows++;
            Console.WriteLine("ROW " + name);
            try { body(); Console.WriteLine("PASS " + name); }
            catch (Exception e) { errors.Add(name); Console.WriteLine("FAIL " + name + " " + e.GetBaseException().Message + "\n" + e.GetBaseException().StackTrace); }
            finally
            {
                foreach (var line in log.Lines.Where(l => l.Contains("recovered from error"))) Console.WriteLine("LOG " + line);
                log.Lines.Clear();
                foreach (var field in new[]{"restartPairNode","pausedPairGame","afterPairCheckpoint"}) Static(typeof(LobbySession), field, null);
                endWrite = null; smokeLoad = null; liveLoot.SetValue(null, null);
                CoopDifficultyHooks.Session.EndRun("fixture");
                endWorker?.TrySetResult();
                PairMode.Leave(); LobbySession.NetRef = null; LobbySession._inActualRun = false;
                if (!PairMode.Retiring.Wait(10000)) throw new Exception("pair session did not retire");
                EndPump();
                var role = LobbySession._role == NetRole.Client ? NetRole.Client : NetRole.Host;
                LobbySession._role = NetRole.None; RunLaunchCoordinator.OnRoleChanged(role, NetRole.None);
            }
        }
        try
        {
            InstallRunEnd();
            InstallWaysOut();
            foreach (int loot in new[]{0,1})
            {
                foreach (string partner in new[]{"gone","lobby","left"})
                foreach (bool whileDown in new[]{false,true})
                    Row($"C9 C42 death partner={partner} whileDown={whileDown} loot={loot}", () => DeathAlone(partner, whileDown, loot));
                foreach (string partner in new[]{"gone","lobby","left"})
                {
                    Row($"C42 pause Restart partner={partner} loot={loot}", () => PauseAlone(partner, loot));
                    Row($"C10 ending partner={partner} loot={loot}", () => EndingAlone(partner, loot));
                }
                Row($"C10 vanilla death or ending after the session closed loot={loot}", () => EndingClosed(loot));
                Row($"C26 ending with the partner loot={loot}", () => EndingTogether(loot));
                Row($"C26 the guest confirms an ending loot={loot}", () => ConfirmEnding(loot, false));
                Row($"C26 the guest confirms an ending from the lobby loot={loot}", () => ConfirmEnding(loot, true));
                foreach (string before in new[]{"first run","run","finished run"})
                {
                    Row($"C26 a guest who lost the connection confirms the ending later loot={loot} before={before}", () => ConfirmReturned(loot, before, false));
                    Row($"C26 a guest who waits in the lobby confirms the ending loot={loot} before={before}", () => ConfirmReturned(loot, before, true));
                }
            }
            Row("C26 what a returning guest does not confirm", ReturnedRefuses);
            Row("C9 control: both down together", DeathTogether);
            foreach (bool stopped in new[]{false,true})
                Row($"C9 control: a partner in the world can still help exchangeStopped={stopped}", () => PartnerStillHere(stopped));
            foreach (int loot in new[]{0,1})
            foreach (string side in new[]{"host","guest"})
            foreach (bool whileDown in new[]{false,true})
                Row($"C9 C42 death, exchange stopped on the {side}, partner at the title whileDown={whileDown} loot={loot}", () => DeathStopped(side, whileDown, loot));
            foreach (string side in new[]{"host","guest"})
            {
                Row($"C9 the host follows a partner who leaves, exchange stopped on the {side}", () => FollowStopped(side));
                Row($"C9 the guest follows a host who leaves, exchange stopped on the {side}", () => GuestFollowsStopped(side));
            }
            foreach (string state in new[]{"downed","in a restart hold"})
                Row($"C9 a host {state} follows a partner who leaves, once", () => FollowWhileFading(state));
            Row("C9 an exchange that stops with EXIT unread", ExitUnread);
            Row("C42 link lost between the release and the restart", ReleaseThenLost);
            foreach (bool ended in new[]{false,true})
                Row($"C42 link lost between the release and the launch ended={ended}", () => ReleaseThenNoLaunch(ended));
            foreach (bool ended in new[]{false,true})
                Row($"C10 link lost between the launch and the new world ended={ended}", () => LostInLaunch(ended));
            Row("C10 refused launch inside a pending restart", RefusedPendingRestart);
            Row("C10 refused launch out of a live pair world", RefusedLiveWorld);
            foreach (string why in new[]{"dropped","rejoined","stopped","timeout"})
            foreach (bool ended in new[]{false,true})
                Row($"C10 restart hold ends by {why} ended={ended}", () => HoldEnds(why, ended));
            foreach (string why in new[]{"stopped","timeout"})
                Row($"C15 the guest's hold ends by {why}", () => GuestHoldEnds(why));
            foreach (string save in new[]{"ordinary","ordinary refused","loot"})
            foreach (string order in new[]{"exit action first","menu tick first","exit before the hold","exchange stopped"})
            foreach (bool ended in new[]{false,true})
                Row($"C15 the partner leaves during the hold ended={ended} save={save}, {order}", () => HoldPartnerLeaves(order, ended, save));
            Row("C15 leaving during the hold frees the lobby", HoldLeft);
            Row("C15 a hold that outlives its run", HoldOutsideRun);
            foreach (double duration in new[]{0.2,1.5}) // credits, then the Time Keeper, fountain and lighthouse exits
                Row($"C28 the next run has its own seed duration={duration}", () => FreshSeed(duration));
            Row("C28 control: pause Restart and all-down keep the seed", SameSeed);
            WaysOut(Row);
            GoneRows(Row);
            GuestSeedStubs();
            foreach (bool rush in new[]{true,false})
            {
                string route=rush?"Boss Rush #2363":"Richter #25330";
                string begin=null;
                Row("LAST2 "+route+" host",()=>begin=LiveLoadSave(rush));
                foreach(bool old in new[]{true,false})
                {
                    Row($"LAST2 {route} guest old={old}",()=>GuestSeed(false,rush,old,begin));
                    if (rush) Row($"FIX1.0 host first guest old={old}",()=>GuestSeed(false,true,old,begin,hostFirst:true));
                }
            }
            Row("LAST2 solo host keeps native LoadSave",()=>LiveLoadSave(false,true));
            foreach(bool training in new[]{true,false})
                Row($"FIX1.3 {(training?"Training":"Daily")} exit after join",()=>SoloDoor(true,false,training,inside:true));
            Row("C28 the guest adopts the seed of the next run", () => GuestSeed(false));
            Row("C28 the first level of the next run completes a continued launch", () => GuestSeed(true));
            Row("ordinary restart that can never start", OrdinaryRefused);
            Row("Russian texts", RussianTexts);
            Row("C10 Boss Rush door", BossRushDoor);
            foreach (bool training in new[]{true,false})
                Row($"FIX1.4 {(training?"Training":"Daily")} pair after loss",()=>SoloDoor(true,true,training,gone:true));
            RestRows(Row);
            RefusalRows(Row);
            foreach (bool host in new[]{true,false})
            foreach (bool pair in new[]{false,true})
            foreach (bool training in new[]{true,false})
                Row($"LAST5 {(training?"Training":"Daily")} host={host} pair={pair}",()=>SoloDoor(host,pair,training));
            Stub(typeof(LobbySession),"PrepareUserForCustomModeLaunch",nameof(FixtureTrue));
            foreach (bool host in new[]{true,false})
            foreach (bool custom in new[]{true,false})
                Row($"LAST4 restart host={host} custom={custom}",()=>LaunchRules(host,custom));
        }
        finally { foreach (var p in Buffers) Marshal.FreeHGlobal(p); }
        Console.WriteLine($"PAIR-RUN-END passed={rows - errors.Count}/{rows} checks={checks}");
        if (errors.Count != 0) throw new Exception(string.Join("; ", errors));
    }

    static void DeathAlone(string partner, bool whileDown, int loot)
    {
        var s = new EndSeat(whileDown ? "together" : partner, loot);
        var draft = s.Pair.Store.Waiting().Hash;
        long captures = s.Pair.Captures;
        nowMs = 20000;
        s.Fall();
        if (whileDown) { s.LieFor(500); s.Partner(partner); }
        s.LieFor(12000);
        AtLobby(s, SaveHint, draft);
        Check(s.Pair.Captures == captures, "the downed hero was not saved");
    }

    static void PauseAlone(string partner, int loot)
    {
        var s = new EndSeat(partner, loot);
        var draft = s.Pair.Store.Waiting().Hash;
        s.Launch(null, null);
        Check(s.Launches == 0 && endTitles.Count==0 && !s.Game.paused && LobbySession._inActualRun &&
            s.Pair.Store.Waiting()?.Hash==draft && !s.Pair.NativeLoadFailed && smokeNotices.Any(n=>n.Contains("partner")),
            "pause refusal explains the missing partner and preserves the playable world");
    }

    static void EndingAlone(string partner, int loot)
    {
        var s = new EndSeat(partner, loot);
        s.EndRun();
        var draft = s.Pair.Store.Waiting();
        Check(!draft.Manifest.HasRun, "the ending saved a finished run");
        s.Launch(true, 0.2);
        Check(s.Launches == 0, "no native launch without the partner");
        AtLobby(s, "run is over", draft.Hash);
    }

    static void EndingClosed(int loot)
    {
        var s = new EndSeat("gone", loot);
        EndRelease();
        LobbySession._inActualRun = false;
        s.EndRun();
        var draft = s.Pair.Store.Waiting().Hash;
        s.Launch(true, 1.5);
        Check(s.Launches == 0, "no native launch without a session");
        AtTitle(s, "run is over");
        Check(smokeNotices.Count == 1, "one reason only");
        Check(!PairMode.Enabled, "the title left the pair");
        PairMode.Request();
        var again = PairMode.Bind(s.Pair.Store.Root[..s.Pair.Store.Root.IndexOf(Path.Combine("TwinCells","Pairs"), StringComparison.Ordinal)], s.Ids, true);
        Check(again.Store.Waiting()?.Hash == draft, "the result of the run waits for the partner");
    }

    static void DeathTogether()
    {
        var s = new EndSeat("together");
        nowMs = 20000;
        s.PartnerDown(); s.Fall();
        s.LieFor(3000);
        Console.WriteLine("  " + Seat(s) + " commands=" + s.Commands);
        Check(endTitles.Count == 0 && s.HeldNode == "held" && s.Commands == 1, "both players hold for one restart");
    }

    // Only the save exchange can have stopped. The partner still stands beside the host and can revive him.
    static void PartnerStillHere(bool stopped)
    {
        var s = new EndSeat("together");
        if (stopped) typeof(PairProblem).GetMethod("Raise", All).Invoke(typeof(NetNode).GetField("_pairProblem", All).GetValue(s.Net), new object[]{"fixture"});
        nowMs = 20000;
        s.Fall();
        s.LieFor(12000);
        Console.WriteLine("  " + Seat(s) + " commands=" + s.Commands);
        Check(endTitles.Count == 0 && s.HeldNode == "free" && s.Commands == 0 && smokeNotices.Count == 0 && LobbySession._inActualRun,
            "the downed host waits for the partner beside him");
    }

    static void LiveLoot(EndSeat s) =>
        liveLoot.SetValue(null, Activator.CreateInstance(typeof(SharedLootRun), All, null, new object[]{s.Net, s.Pair.CoopId}, null));

    static bool Until(Func<bool> done)
    {
        for (int i = 0; i < 300 && !done(); i++) { EndPump(); System.Threading.Thread.Sleep(10); }
        return done();
    }

    // The save exchange of one PC has stopped, then the partner leaves for the title. The host cannot save the world on
    // his way out either, so he stays in it, and goes down.
    static void DeathStopped(string side, bool whileDown, int loot)
    {
        var s = new EndSeat("together", loot);
        if (loot == 1) LiveLoot(s);
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        pair.Stop(side == "host");
        nowMs = 20000;
        if (whileDown) { s.Fall(); s.LieFor(3000); }
        Check(endTitles.Count == 0 && s.HeldNode == "free", "the host waits while his partner is in the world");
        pair.Leave(host: false); pair.Deliver();
        EndPump();
        Console.WriteLine("  " + Seat(s) + $" knows={pair.HostKnows}");
        if (!whileDown) s.Fall();
        s.LieFor(12000);
        AtLobby(s, SaveHint, draft);
    }

    // EXIT takes the host along, as it does on a healthy exchange. An ordinary world is saved on the way.
    static void FollowStopped(string side)
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        endWrite = s.WriteSave;
        pair.Stop(side == "host");
        EndPump();
        Check(endTitles.Count == 0, "the run goes on without the exchange");
        pair.Leave(host: false); pair.Deliver();
        Until(() => endTitles.Count != 0);
        EndPump();
        Console.WriteLine("  " + Seat(s) + $" knows={pair.HostKnows}");
        Check(endTitles.Count == 1 && LobbySession.NetRef == s.Net && endFinals.Count == 0 && SessionPhase() == "Lobby",
            "the host reaches the title once with his session open");
        Check(s.Pair.Store.Waiting() is { Manifest.HasRun: true } saved && saved.Hash != draft && !smokeNotices.Any(n => n.Contains("save failed")),
            "with the newest world saved");
    }

    // The host lies downed or waits in a restart hold when his partner leaves on a healthy link. His world is saved, and
    // while it fades out neither the all-down timer nor the end of the hold may start a second way to the title.
    static void FollowWhileFading(string state)
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        var draft = s.Pair.Store.Waiting().Hash;
        endWrite = s.WriteSave;
        nowMs = 20000;
        if (state == "downed") { s.Fall(); s.LieFor(3000); }
        else { LobbySession.BeforePairRestart(s.Net, () => { }); pair.RunHost(); EndPump(); LobbySession.TickMenu(0); EndPump(); }
        endFading = true;
        try
        {
            pair.Leave(host: false); pair.Deliver();
            Until(() => { if (state != "downed") LobbySession.TickMenu(0); return endTitles.Count != 0; });
            if (state == "downed") s.LieFor(3000);
            else { s.Partner("gone"); for (int i = 0; i < 20; i++) { LobbySession.TickMenu(0); EndPump(); } }
        }
        finally { endFading = false; }
        Console.WriteLine("  " + Seat(s));
        Check(endTitles.Count == 1 && !smokeNotices.Any(n => n.Contains(SaveHint)), "one way to the title and no second reason");
        EndTitle();
        Check(LobbySession.NetRef == s.Net && SessionPhase() == "Lobby" && s.HeldNode == "free" && s.LobbyLine == null, "the lobby opens without a wrong reason");
        Check(s.Pair.Store.Waiting() is { Manifest.HasRun: true } saved && saved.Hash != draft, "with the newest world saved");
    }

    static void GuestFollowsStopped(string side)
    {
        var s = new EndSeat("together");
        using var pair = new EndPair(s);
        pair.Stop(side == "host");
        pair.Leave(host: true); pair.Deliver();
        Console.WriteLine($"  exits={pair.GuestExits} hostPlaying={s.Worker.Current.Playing}");
        Check(pair.GuestExits == 1 && !s.Worker.Current.Playing, "the guest is told once that the host has left the world");
        pair.Deliver();
        CallNode<object>(pair.Guest, "PairFailure", "again", null);
        Check(pair.GuestExits == 1, "later lines do not repeat it");
    }

    static bool Together(NetNode net) => typeof(NetNode).GetProperty("PairTogether", All)?.GetValue(net) is true;

    static void ExitUnread()
    {
        var s = new EndSeat("together");
        using (var pair = new EndPair(s))
        {
            pair.Leave(host: false); pair.Deliver(readHost: false);
            Check(!pair.HostKnows, "EXIT is still in the mailbox");
            pair.Stop(host: true);
            Check(pair.HostKnows && !Together(s.Net), "an exchange that stops now still learns it");
        }
        // The same connection can start another run. The EXIT of the run before says nothing about that one.
        PairMode.Leave();
        s = new EndSeat("together");
        using (var pair = new EndPair(s))
        {
            Field(s.Worker.Current, "playing", false);
            pair.Leave(host: false); pair.Deliver();
            pair.ToHost("PAIR_PLAY_ACK|-|-|-|-|0|1");
            pair.RunHost();
            Field(s.Worker.Current, "playing", true);
            pair.Stop(host: true);
            Check(!pair.HostKnows && Together(s.Net), "an EXIT of the run before does not count");
        }
        // The title's own command can be lost the same way.
        PairMode.Leave();
        s = new EndSeat("together");
        using (var pair = new EndPair(s))
        {
            pair.Leave(host: false);
            pair.Stop(host: false); pair.Deliver();
            Check(pair.HostKnows && !pair.GuestPlaying, "a title that the stopped exchange never saw is still announced");
        }
    }

    // Both released the hold, the native launch fades out, and the link goes before User.newGame.
    static void LostInLaunch(bool ended)
    {
        var s = new EndSeat("together");
        if (ended) s.EndRun();
        s.Launch(ended ? true : null, ended ? 0.2 : null, reachesNewGame: false);
        Confirm(s);
        LobbySession.FinishPairRestart(s.Net);
        EndPump();
        Check(s.Launches == 1 && s.Pair.ProfileLaunch, "both confirmed the launch");
        smokeNotices.Clear();
        nativeGame = null; endPreviousLive = false; // Main.transition has dropped the old world
        s.Partner("gone");
        smokeLoad = () => Blank<dc.User>();
        var made = PairNativeIO.GameHook((_,_) => { s.NewGame(); return null; }, s.Main, Blank<dc.LaunchMode.NewGame>());
        // The transition's own factory: a launch without a world ends at a new title.
        LobbySession.ReturnPairToLobby(s.Net);
        smokeProcess = Blank<dc.pr.TitleScreen>();
        try { EndPump(); }
        finally { smokeProcess = null; }
        Console.WriteLine("  " + Seat(s) + $" failed={s.Pair.NativeLoadFailed} armed={s.Pair.ProfileLaunch}");
        Check(made == null && LobbySession.NetRef == s.Net && endFinals.Count == 0 && endTitles.Count == 0 && SessionPhase() == "Lobby",
            "the host is in the lobby, without a second title");
        Check(smokeNotices.Count == 1 && smokeNotices[0].Contains(ended ? "run is over" : SaveHint) && s.LobbyLine == smokeNotices[0],
            "the reason is the partner, not the save");
        // He reconnects. The confirmed save is there and nothing has to be opened again.
        var head = s.Pair.Revision;
        Check(!s.Pair.NativeLoadFailed && !s.Pair.HasPending && s.Pair.Reconcile(head) == PairChoice.Same, "the save is ready for the partner's return");
        s.Pair.BeginNewGame();
        Check(s.Pair.ProfileLaunch, "the next run can start");
    }

    static void EndingTogether(int loot)
    {
        var s = new EndSeat("together", loot);
        s.EndRun();
        s.Launch(true, 0.2);
        Console.WriteLine("  " + Seat(s) + " commands=" + s.Commands);
        Check(s.Launches == 0 && endTitles.Count == 0 && s.HeldNode == "held" && s.Commands == 1 && LobbySession._inActualRun,
            "both players hold before the next run");
        Confirm(s);
        LobbySession.FinishPairRestart(s.Net);
        EndPump();
        Console.WriteLine("  " + Seat(s) + $" boundary={s.Boundary} profile={s.Pair.ProfileLaunch}");
        Check(s.Launches == 1 && endTitles.Count == 0 && s.HeldNode == "free" && s.Pair.ProfileLaunch && s.Net.RestartPending,
            "the confirmed save starts the next run for both");
        Check(!s.Pair.Store.Head.Manifest.HasRun && !s.Pair.HasPending, "the ending is the save both players confirmed");
        Seeds(s, fresh: true);
    }

    // The partner's answer and the exchange of the new HEAD, as the restart hold delivers them.
    static void Confirm(EndSeat s)
    {
        var q = s.Pair.Confirmation();
        s.Pair.ConfirmPeer(s.Ids.Peer, q.World, q.Summary.Run, q.Summary.Seed, q.Challenge,
            (q.HasRun ? NativeHero.Capture(s.Ids.Peer, Player(5)) : HeroRecord.Starter(s.Ids.Peer) with { Profile = FixtureProfile(5) }).Encode());
        s.Pair.Flush();
        s.Pair.Reconcile(s.Pair.Revision);
    }

    static void Seeds(EndSeat s, bool fresh)
    {
        int seed = s.Net.HostRestartRunSeed;
        var run = RunLaunchCoordinator.GetCurrentHostDescriptor();
        RunLaunchWireCodec.TryDecodeCommit((string)typeof(NetNode).GetField("_cachedHostRunCommitPayload", All).GetValue(s.Net), out var joiner, out _);
        var cached = (int?)typeof(NetNode).GetField("_cachedHostSeed", All).GetValue(s.Net);
        Console.WriteLine($"  seed={seed} boundary={s.Boundary} descriptor={run?.Sequence}/{run?.RunSeed} joiner={joiner?.RunSeed}/{cached} known={LobbySession._serverSeed}");
        Check(fresh ? seed != 777 && seed > 0 : seed == 777, fresh ? "the next run has a new seed" : "the restart keeps its seed");
        Check(s.Boundary == null || s.Boundary.StartsWith($"RESTART|begin|1|{seed}|"), "the guest gets the same seed");
        Check(run.Sequence == 1 && run.RunSeed == seed && joiner.HasSameIdentity(run) && joiner.RunSeed == seed && cached == seed,
            "a later join and a later restart use this seed");
        RunLaunchCoordinator.TryGetActiveRunSeedForNativeRestart(out int again, out _);
        Check(again == seed, "a pause Restart of this run keeps it");
    }

    static void FreshSeed(double duration)
    {
        var s = new EndSeat("none");
        s.EndRun();
        s.Launch(true, duration);
        Console.WriteLine("  " + Seat(s));
        Check(s.Launches == 1 && endTitles.Count == 0 && s.Net.RestartPending, "an ordinary ending starts the next run at once");
        Seeds(s, fresh: true);
    }

    static void SameSeed()
    {
        var s = new EndSeat("none");
        s.Launch(null, null);
        Check(s.Launches == 1 && ReferenceEquals(s.Net.ManualRestartDepartingWorld, s.Game), "the pause Restart launches");
        Seeds(s, fresh: false);
        // A launch that never reached User.newGame must not mark a later Restart as the next run.
        s = new EndSeat("none");
        var (game, data) = (s.Game.user.mainGame, s.Game.user.mainGameData);
        s.EndRun(); s.Launch(true, 0.2, reachesNewGame: false);
        (s.Game.user.mainGame, s.Game.user.mainGameData) = (game, data);
        s.Launch(null, null);
        Check(s.Launches == 2, "the pause Restart follows a launch that failed");
        Seeds(s, fresh: false);
        s = new EndSeat("none");
        nowMs = 20000;
        s.Fall(); s.LieFor(3000);
        Check(s.Net.HostDeathLaunchDue && s.Net.RestartPending && endTitles.Count == 0, "the all-down restart starts");
        Seeds(s, fresh: false);
    }

    static void ReleaseThenLost()
    {
        var s = new EndSeat("together");
        var draft = s.Pair.Store.Waiting().Hash;
        nowMs = 20000;
        s.PartnerDown(); s.Fall(); s.LieFor(3000);
        Check(s.HeldNode == "held", "the hold started");
        s.Partner("gone");
        LobbySession.FinishPairRestart(s.Net);
        EndPump();
        AtLobby(s, SaveHint, draft);
    }

    // The same for the two launches that the game itself has asked for.
    static void ReleaseThenNoLaunch(bool ended)
    {
        var s = new EndSeat("together");
        if (ended) s.EndRun();
        s.Launch(ended ? true : null, ended ? 0.2 : null);
        Confirm(s);
        s.Partner("gone");
        smokeNotices.Clear();
        LobbySession.FinishPairRestart(s.Net);
        EndPump();
        Console.WriteLine("  " + Seat(s));
        if (!ended)
        {
            Check(s.Launches==0 && endTitles.Count==0 && !s.Game.paused && LobbySession._inActualRun && !s.Pair.NativeLoadFailed &&
                s.HeldNode=="free" && smokeNotices.Any(n=>n.Contains("partner")), "lost partner cancels pause Restart in place");
            return;
        }
        Check(s.Launches == 0 && endTitles.Count == 1 && LobbySession.NetRef == s.Net && endFinals.Count == 0 && s.HeldNode == "free" && !s.Pair.NativeLoadFailed,
            "host reaches the title once with his session open");
        Check(smokeNotices.Count(n => n == s.LobbyLine) == 1 && s.LobbyLine.Contains("run is over") && !smokeNotices.Any(n => n.Contains("Could not load")),
            "one reason, and it is the partner");
    }

    static void RefusedPendingRestart()
    {
        var s = new EndSeat("together");
        Field(s.Net, "_restartPending", 1);
        s.Net.HostLoadingGeneration = 1;
        s.Launch(true, null); // RestartCurrentWorldWithLoading, entry save still unconfirmed
        Console.WriteLine($"  {Seat(s)} failure={s.Net.HostRestartFailure}");
        Check(s.Launches == 0 && s.Net.HostRestartFailure == "native-launch" && endTitles.Count == 0,
            "the pending restart fails at once instead of after its time limit");
    }

    static void RefusedLiveWorld()
    {
        var s = new EndSeat("together");
        var draft = s.Pair.Store.Waiting().Hash;
        // Training, Daily and Boss Rush launch out of the run's world. The pair has no save for them.
        LobbySession.OnMainLaunchGame((_,_,_,_) => s.Launches++, s.Main, Blank<dc.LaunchMode.LoadSave>(), null, null);
        EndPump();
        Check(s.Launches == 0, "the launch is refused");
        AtLobby(s, SaveHint, draft);
        Check(smokeNotices.Count == 1, "one reason only");
    }

    static void HoldEnds(string why, bool ended)
    {
        var s = new EndSeat("together");
        if (ended) s.EndRun();
        var text = ended ? "run is over" : SaveHint;
        var draft = s.Pair.Store.Waiting().Hash;
        int continued = 0;
        LobbySession.BeforePairRestart(s.Net, () => continued++);
        LobbySession.PausePairRestart(s.Net, "restart-1");
        Check(s.Game.paused, "the world waits");
        LobbySession.TickMenu(0);
        Check(s.HeldNode == "held" && endTitles.Count == 0, "a fresh hold goes on");
        if (why == "dropped") s.Partner("gone");
        if (why == "rejoined") s.Partner("lobby");
        if (why == "stopped") CallNode<object>(s.Net, "PairFailure", "fixture", null);
        if (why == "timeout") Static(typeof(LobbySession), "pairHoldStarted", Environment.TickCount64 - 90001);
        LobbySession.TickMenu(0);
        EndPump();
        Check(continued == 0 && !s.Game.paused && s.HeldNode == "free", "the hold is gone without a launch");
        Check(!smokeNotices.Any(n => n.Contains("run continues")), "nobody is told that the run goes on");
        if (why is "dropped" or "rejoined") { AtLobby(s, text, draft); return; }
        AtTitle(s, text);
        Check(s.PopupForHost && endFinals.SequenceEqual(new[]{"KICK"}), "the connected partner is told");
    }

    // The guest is still connected, but his part of the hold cannot end any more.
    static void GuestHoldEnds(string why)
    {
        foreach (bool russian in new[]{false,true})
        {
            endTitles.Clear(); endFinals.Clear(); smokeNotices.Clear(); smokeRussian = russian;
            LobbySession.ClosingClientWorld = false;
            Static(typeof(LobbySession), "_pendingRefusal", null);
            var net = Node(false);
            Field(net, "ID", 2); Field(net, "_hasRemote", true);
            var game = nativeGame = Player(5);
            LinkWorld(game);
            ModEntry._net = net; LobbySession._role = NetRole.Client;
            RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Client);
            PairMode.Request();
            PairMode.Bind(Path.Combine(root, Guid.NewGuid().ToString("N")), new(PlayerId.Lan(Guid.NewGuid()), PlayerId.Lan(Guid.NewGuid())), false);
            SetLink(net, new NetNode.PairLink(null) { Worker = InlineWorker(LiveExchange(true), out endWorker), Boundary = null });
            LobbySession._inActualRun = true;
            LobbySession.PausePairRestart(net, "restart-1");
            LobbySession.TickMenu(0);
            Check(game.paused && endTitles.Count == 0, "a fresh hold goes on");
            if (why == "stopped") CallNode<object>(net, "PairFailure", "fixture", null);
            else Static(typeof(LobbySession), "pairHoldStarted", Environment.TickCount64 - 90001);
            LobbySession.TickMenu(0);
            EndPump();
            var notice = typeof(LobbySession).GetField("_pendingRefusal", All).GetValue(null);
            string Text(string name) => (string)notice?.GetType().GetField(name, All).GetValue(notice);
            Console.WriteLine($"  titles={endTitles.Count} session={(LobbySession.NetRef == null ? "ended" : "open")} popup=[{Text("Title")}|{Text("Detail")}] notices=[{string.Join(" | ", smokeNotices)}]");
            Check(endTitles.Count == 1 && LobbySession.NetRef == null && !game.paused, "the guest reaches the title once, free of the hold");
            Fits(Text("Title") ?? ""); Fits(Text("Detail") ?? "");
            Check(notice != null && Text("Detail").Contains(russian ? "Подключитесь снова" : "Join again") && Text("Title").Any(c => c is >= 'А' and <= 'я') == russian &&
                smokeNotices.SequenceEqual(new[]{Text("Detail")}) && !(bool)notice.GetType().GetField("Hosted", All).GetValue(notice), "the title says why and leads to the join menu");
            endWorker.TrySetResult();
            PairMode.Leave();
            if (!PairMode.Retiring.Wait(10000)) throw new Exception("pair session did not retire");
        }
    }

    // Save & Quit of the partner meets the hold of the host. Nobody is left who could confirm it. The host saves and
    // follows, or follows without that save when it is refused (Shared Loot has none without the partner's cut).
    static void HoldPartnerLeaves(string order, bool ended, string save)
    {
        var s = new EndSeat("together", save == "loot" ? 1 : 0);
        if (save == "loot") LiveLoot(s);
        if (ended) s.EndRun();
        using var pair = new EndPair(s);
        if (save == "ordinary") endWrite = ended ? s.EndRun : s.WriteSave;
        var draft = s.Pair.Store.Waiting().Hash;
        long captures = s.Pair.Captures;
        int continued = 0;
        bool exitFirst = order == "exit before the hold";
        if (exitFirst) { pair.Leave(host: false); pair.Deliver(readHost: false); }
        LobbySession.BeforePairRestart(s.Net, () => continued++);
        pair.RunHost();
        EndPump();
        if (!exitFirst)
        {
            LobbySession.TickMenu(0); EndPump();
            Check(s.Game.paused && s.HeldNode == "held" && endTitles.Count == 0, "the world waits for the partner");
            pair.Leave(host: false); pair.Deliver(readHost: order != "exchange stopped");
            if (order == "exchange stopped") pair.Stop(host: true);
            // The title comes some frames after the exit. The two actions of these frames can run in either order.
            if (order == "menu tick first") { LobbySession.TickMenu(0); MainThreadPump.ProcessMainThreadQueue(); }
        }
        if (!Until(() => { LobbySession.TickMenu(0); return endTitles.Count != 0; })) Console.WriteLine("  " + Seat(s));
        EndPump();
        Check(continued == 0 && !s.Game.paused, "the world is not left frozen");
        if (save == "ordinary")
        {
            Console.WriteLine("  " + Seat(s));
            Check(endTitles.Count == 1 && LobbySession.NetRef == s.Net && endFinals.Count == 0 && SessionPhase() == "Lobby" && s.HeldNode == "free",
                "the host reaches the title once with his session open");
            Check(s.Pair.Captures == captures + 1 && s.Pair.Store.Waiting() is { } saved && saved.Hash != draft && saved.Manifest.HasRun != ended &&
                !smokeNotices.Any(n => n.Contains("save failed")), "with one more save on the way");
            return;
        }
        AtLobby(s, ended ? "run is over" : SaveHint, draft);
        Check(s.Pair.Captures == captures && smokeNotices.Count == 1, "no other save and no other message on the way");
    }

    static void HoldLeft()
    {
        var s = new EndSeat("together");
        int continued = 0;
        LobbySession.BeforePairRestart(s.Net, () => continued++);
        LobbySession.PausePairRestart(s.Net, "restart-1");
        nativeGame = null;
        LobbySession.TryDisconnectWhenReturningToMainMenu(); // Save & Quit, the title opens
        bool free = (bool)typeof(LobbySession).GetMethod("CanChangeDifficulty", All).Invoke(null, null);
        Console.WriteLine($"  {Seat(s)} boundary={s.Net.CurrentPairLink?.Boundary} free={free}");
        Check(s.HeldNode == "free" && free && s.Net.CurrentPairLink.Boundary == "lobby", "both lobbies are usable at once");
        Static(typeof(LobbySession), "pairHoldStarted", Environment.TickCount64 - 90001);
        LobbySession.TickMenu(0);
        EndPump();
        Check(LobbySession.NetRef == s.Net && endFinals.Count == 0 && endTitles.Count == 0 && continued == 0, "the lobby stays open after 90 s");
    }

    static void HoldOutsideRun()
    {
        var s = new EndSeat("together");
        LobbySession.BeforePairRestart(s.Net, () => { });
        LobbySession._inActualRun = false;
        Static(typeof(LobbySession), "pairHoldStarted", Environment.TickCount64 - 90001);
        LobbySession.TickMenu(0);
        EndPump();
        Console.WriteLine("  " + Seat(s));
        Check(s.HeldNode == "free" && LobbySession.NetRef == s.Net && endFinals.Count == 0 && endTitles.Count == 0,
            "an old hold is dropped and the lobby stays connected");
    }

    static void OrdinaryRefused()
    {
        var s = new EndSeat("none");
        RunLaunchCoordinator.OnRoleChanged(NetRole.Host, NetRole.None);
        RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Host); // the run has lost its launch
        nowMs = 20000;
        s.Fall();
        s.LieFor(4000);
        Check(endTitles.Count == 0, "a short refusal is retried");
        s.LieFor(60000);
        AtTitle(s, "could not restart");
        Check(endFinals.SequenceEqual(new[]{"KICK"}), "a connected guest is told");
    }

    static void RussianTexts()
    {
        foreach (string row in new[]{"death","ending","hold","ended hold","other launch"})
        {
            var s = new EndSeat(row.Contains("hold") || row == "other launch" ? "together" : "gone");
            if (row == "ended hold") s.EndRun();
            smokeRussian = true;
            if (row == "death") { nowMs = 20000; s.Fall(); s.LieFor(12000); }
            if (row == "ending") { s.EndRun(); s.Launch(true, 0.2); }
            if (row == "other launch") { LobbySession.OnMainLaunchGame((_,_,_,_) => s.Launches++, s.Main, Blank<dc.LaunchMode.LoadSave>(), null, null); EndPump(); }
            if (row.Contains("hold"))
            {
                LobbySession.BeforePairRestart(s.Net, () => { });
                Static(typeof(LobbySession), "pairHoldStarted", Environment.TickCount64 - 90001);
                LobbySession.TickMenu(0); EndPump();
            }
            var text = s.LobbyLine ?? s.Popup ?? "";
            Console.WriteLine($"  {row}: {text}");
            Check(endTitles.Count == 1 && text.Any(c => c is >= 'А' and <= 'я') && text.Split('|').All(part => !part.Any(c => c is >= 'a' and <= 'z')),
                "Russian reason for " + row);
            foreach (var part in text.Split('|')) Fits(part);
            PairMode.Leave();
        }
    }

    // Two real stores and exchanges. The host has finished the run, the guest is still in it.
    static void ConfirmEnding(int mode, bool fromLobby)
    {
        string path = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var a = PlayerId.Steam(0x0110000100000000UL + 39734273UL);
        var b = PlayerId.Steam(0x0110000100000000UL + 39734274UL);
        var game = nativeGame = Player(5);
        LinkWorld(game);
        var profile = FixtureProfile(5);
        var wire = new Queue<(bool ToHost,string Line)>();
        PairSession host = null, guest = null;
        PairExchange h = null, g = null;
        int released = 0, exits = 0;
        PairMode.Request();
        PairExchange End(bool left, PlayerId local)
        {
            var end = new PairExchange(left, new(left,local,p => new(local,p)),
                p => left ? host ??= new PairSession(new PairStore(Path.Combine(path,"host"),p,TwinCells.Startup.EnvironmentPins.HlbootSha256),true)
                          : guest ??= PairMode.Bind(Path.Combine(path,"guest"),p,false),
                line => wire.Enqueue((!left,line)), _ => {},
                (ask,reply) => MainThreadPump.EnqueueMainThreadCoalesced("pair:hero", () => reply(PairNativeIO.CaptureConfirmation(ask))),
                (_,_) => {}, _ => {});
            end.LaunchOptions = () => new(17,mode,CoopDifficulty.Normal,mode,CoopDifficulty.Normal);
            end.CanStartLoot = _ => true;
            end.ExitRequested = () => exits++;
            return end;
        }
        using var hostEnd = h = End(true, a);
        using var guestEnd = g = End(false, b);
        h.PauseRestart = name => h.Boundary(true, name);
        g.PauseRestart = name => g.Boundary(true, name);
        h.ReleaseRestart = () => { released++; h.Boundary(false, "-"); };
        g.ReleaseRestart = () => { released++; g.Boundary(false, "-"); };
        void Drain()
        {
            for (int i = 0; i < 50; i++)
            {
                for (int n = 0; wire.TryDequeue(out var frame); n++)
                {
                    if (n >= 4000) throw new Exception("PAIR did not quiesce");
                    (frame.ToHost ? h : g).Receive(frame.Line);
                }
                EndPump();
                if (wire.Count == 0) return;
            }
            throw new Exception("PAIR did not quiesce");
        }
        h.Start(); g.Start(); Drain();
        using var lease = host;
        LobbySession._inActualRun = true;
        h.Play(false); Drain();
        if (!h.Playing || !g.Playing || !PairNativeIO.Ready(game, game.hero)) throw new Exception("launch agreement");
        var world = guest.CoopId;
        // The save of the finished run: no hero, only the host's profile.
        void Ending()
        {
            host.Save([9], new("",0,0,2,false,DateTimeOffset.UtcNow.ToString("O")), null, FixtureProfile(2));
            h.Refresh(); Drain();
        }
        Ending();
        if (fromLobby)
        {
            PairNativeIO.CaptureDepartingGuest(game.user); // PAIR_EXIT takes the guest to the title
            nativeGame = null; LobbySession._inActualRun = false;
            h.AtTitle(); Drain(); g.AtTitle(); Drain();
            Check(exits >= 1, "the guest follows the host to the lobby");
        }
        else { h.HoldRestart(); Drain(); }
        Console.WriteLine($"  released={released} host={h.View.Status}/{h.View.Unattested} pending={host.HasPending} generation={host.Store.Head?.Manifest.Generation} hasRun={host.Store.Head?.Manifest.HasRun} guest={g.View.Status} same={guest.Revision == host.Revision}");
        Check(!host.HasPending && host.Store.Head is { Manifest.HasRun: false } head && guest.Revision == host.Revision &&
            h.View.Status == PairCopy.Ready && g.View.Status == PairCopy.Ready, "both players hold the finished run");
        Check(HeroRecord.Read(host.Store.Head.Files[b.HeroFile],b) is { Fields: null } personal && personal.Profile == profile, "with the guest's own profile");
        Check(released == (fromLobby ? 0 : 2), "both leave the hold together");
        host.BeginNewGame(); guest.BeginNewGame();
        Check(host.ProfileLaunch && guest.ProfileLaunch, "the next run can start on both PCs");
        var question = new PairConfirmation(Guid.NewGuid(),"draft","author",world,1,false,new("",0,0,2,false,""));
        Check(PairNativeIO.CaptureConfirmation(question with { World = Guid.NewGuid().ToString("N") }) == null, "another pair world is not confirmed");
        if (fromLobby) return;
        // The next run hands out the death rewards of both profiles. The guest's own copy still shows his.
        host.FinishProfile(); guest.FinishProfile();
        var spawned = new List<WorldDrop>();
        host.DeliverDrops(FixtureProfile(2), "PrisonStart", d => { spawned.Add(d); return spawned.Count; });
        released = 0;
        Ending(); h.HoldRestart(); Drain();
        var paid = HeroRecord.Read(host.Store.Head.Files[b.HeroFile],b).Profile;
        Console.WriteLine($"  second ending released={released} generation={host.Store.Head.Manifest.Generation} rewards={spawned.Count(d => d.Owner == b.Value)} live={NativeProjection.Profile(game.user).DeathMoney} saved={paid.DeathMoney}/{paid.DeathCells}/{paid.DeathItem}");
        Check(released == 2 && host.Store.Head.Manifest.Generation == 2 && guest.Revision == host.Revision && spawned.Count(d => d.Owner == b.Value) == 3 &&
            paid == profile with { DeathMoney = 0, DeathCells = 0, DeathItem = null }, "a second ending does not pay the same rewards again");
        nativeGame = Player(5);
        Check(PairNativeIO.CaptureConfirmation(question) == null, "a world this pair did not load is not confirmed");
        g.AtTitle(); h.Receive(LastExit(wire));
        var left = typeof(PairExchange).GetField("PartnerLeft", All)?.GetValue(h);
        Check(left is true && h.Playing, "the host knows that the partner has left the world");
    }

    // The guest lost the connection. The host finished the run alone, and both meet in the lobby on a new connection:
    // the guest's session, its world and what it remembers of them are gone. before: the last save both players hold.
    // sameLink: he only left for the title, without a record of his hero (Shared Loot quits that way), and the host did
    // not follow, because his own save on the way out was refused.
    static void ConfirmReturned(int mode, string before, bool sameLink)
    {
        string path = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var a = PlayerId.Steam(0x0110000100000000UL + 39734273UL);
        var b = PlayerId.Steam(0x0110000100000000UL + 39734274UL);
        var game = nativeGame = Player(5);
        LinkWorld(game);
        var profile = FixtureProfile(5);
        NativeProjection.ApplyProfile(game.user, profile);
        PairSession host = null, guest = null;
        PairExchange h = null, g = null;
        var wire = new Queue<(bool ToHost,string Line)>();
        PairMode.Request();
        PairExchange End(bool left, PlayerId local) => new(left, new(left,local,p => new(local,p)),
            p => left ? host ??= new PairSession(new PairStore(Path.Combine(path,"host"),p,TwinCells.Startup.EnvironmentPins.HlbootSha256),true)
                      : guest ??= PairMode.Bind(Path.Combine(path,"guest"),p,false),
            line => wire.Enqueue((!left,line)), _ => {},
            (ask,reply) => MainThreadPump.EnqueueMainThreadCoalesced("pair:hero", () => reply(PairNativeIO.CaptureConfirmation(ask))),
            (_,_) => {}, _ => {})
            { LaunchOptions = () => new(17,mode,CoopDifficulty.Normal,mode,CoopDifficulty.Normal), CanStartLoot = _ => true };
        void Connect() { h = End(true, a); g = End(false, b); h.Start(); g.Start(); Drain(); }
        void Drain()
        {
            for (int i = 0; i < 50; i++)
            {
                for (int n = 0; wire.TryDequeue(out var frame); n++)
                {
                    if (n >= 4000) throw new Exception("PAIR did not quiesce");
                    (frame.ToHost ? h : g).Receive(frame.Line);
                }
                EndPump();
                if (wire.Count == 0) return;
            }
            throw new Exception("PAIR did not quiesce");
        }
        void Finish()
        {
            host.Save([9], new("",0,0,2,false,DateTimeOffset.UtcNow.ToString("O")), null, FixtureProfile(2));
            h.Refresh(); Drain();
        }
        void AtTitle() { nativeGame = null; LobbySession._inActualRun = false; h.AtTitle(); Drain(); g.AtTitle(); Drain(); }
        void Start()
        {
            LobbySession._inActualRun = true; nativeGame = game;
            h.Play(false); Drain();
            if (!h.Playing || !g.Playing || !PairNativeIO.Ready(game, game.hero)) throw new Exception("launch agreement");
        }
        Connect();
        using var lease = host;
        if (before != "first run")
        {
            Start();
            if (before == "finished run") Finish();
            else if (mode == 0) { host.Save([1], new("PrisonCourtyard",17,4,2,false,DateTimeOffset.UtcNow.ToString("O"),2), NativeHero.Capture(a, Player(2))); h.Refresh(); Drain(); }
            else
            {
                var cut = Guid.NewGuid();
                var digest = guest.FreezeHero(cut,17,4,NativeHero.Capture(b,game));
                host.Save([1], new("PrisonCourtyard",17,4,2,false,DateTimeOffset.UtcNow.ToString("O"),2,1), NativeHero.Capture(a, Player(2)),
                    loot: new(1,17,7), proof: new(cut,digest));
                h.Refresh(); Drain();
            }
            PairNativeIO.CaptureDepartingGuest(game.user);
            AtTitle();
            if (host.HasPending || guest.Revision != host.Revision || host.Store.Head?.Manifest.HasRun != (before == "run")) throw new Exception("no common save");
        }
        Start();
        var world = host.CoopId;
        // The next run hands out the death rewards that the save before it holds for both players.
        var spawned = new List<WorldDrop>();
        if (before != "first run") host.DeliverDrops(FixtureProfile(2), "PrisonStart", d => { spawned.Add(d); return spawned.Count; });
        var head = host.Revision;
        nativeGame = null; LobbySession._inActualRun = false;
        if (sameLink)
        {
            g.AtTitle(); Drain();
            Finish();
            h.AtTitle(); Drain();
        }
        else
        {
            // The link goes. The guest's title drops the session.
            h.Abandon(); g.Abandon(); wire.Clear();
            host.PeerDisconnected(); guest.PeerDisconnected();
            host.Save([9], new("",0,0,2,false,DateTimeOffset.UtcNow.ToString("O")), null, FixtureProfile(2)); host.Flush();
            PairMode.Leave(); guest = null; PairMode.Request();
            Connect();
        }
        Console.WriteLine($"  host={h.View.Status}/{h.View.Unattested} pending={host.HasPending} generation={host.Store.Head?.Manifest.Generation} hasRun={host.Store.Head?.Manifest.HasRun} guest={g.View.Status} same={guest.Revision == host.Revision}");
        Check(!host.HasPending && host.Revision != head && host.Store.Head is { Manifest: { HasRun: false } done } && done.CoopId == world && done.Parent == head &&
            guest.Revision == host.Revision && h.View.Status == PairCopy.Ready && g.View.Status == PairCopy.Ready, "both players hold the finished run");
        var own = HeroRecord.Read(host.Store.Head.Files[b.HeroFile], b);
        Console.WriteLine($"  rewards={spawned.Count(d => d.Owner == b.Value)} saved={own.Profile} tickets={own.Tickets != null}");
        Check(own.Fields == null && own.Profile == (before == "first run" ? new PersonalProfile(0,0,0,null,"PrisonerDefault","BaseFlame")
            : profile with { DeathMoney = 0, DeathCells = 0, DeathItem = null }) && spawned.Count(d => d.Owner == b.Value) == (before == "first run" ? 0 : 3),
            "with the guest's own profile and no reward that this run has paid");
        host.BeginNewGame(); guest.BeginNewGame();
        Check(host.ProfileLaunch && guest.ProfileLaunch, "the next run can start on both PCs");
        h.Dispose(); g.Dispose();
    }

    static void ReturnedRefuses()
    {
        var ids = new PairIdentity(PlayerId.Lan(Guid.NewGuid()), PlayerId.Lan(Guid.NewGuid()));
        PairMode.Request();
        PairMode.Bind(Path.Combine(root, Guid.NewGuid().ToString("N")), ids, false);
        nativeGame = null; LobbySession._inActualRun = false;
        var question = new PairConfirmation(Guid.NewGuid(),"draft",ids.Peer.Value,Guid.NewGuid().ToString("N"),1,false,new("",0,0,2,false,""));
        Check(PairNativeIO.CaptureConfirmation(question) is { Fields: null, Profile: not null }, "the partner's finished first run");
        Check(PairNativeIO.CaptureConfirmation(question with { Generation = 2 }) == null, "not a save whose predecessor this PC lacks");
        Check(PairNativeIO.CaptureConfirmation(question with { Author = ids.Local.Value }) == null, "not a save this player wrote");
        Check(PairNativeIO.CaptureConfirmation(question with { HasRun = true, Summary = new("PrisonStart",17,4,2,false,"") }) == null, "not a run");
        LobbySession._inActualRun = true;
        Check(PairNativeIO.CaptureConfirmation(question) == null, "not from inside another world");
    }

    static string LastExit(Queue<(bool ToHost,string Line)> wire) => wire.Last(f => f.ToHost && f.Line.StartsWith("PAIR_EXIT|")).Line;

    // The boundary carries the new seed. The guest's own descriptor must follow it, or a later door cancel or an
    // audit of the running launch would name the finished run.
    static void GuestSeedStubs()
    {
        foreach (var name in new[]{"SendHeroSkin","SendHeroHeadSkin","CaptureOriginalUserData","SendBossRune"})
            Stub(typeof(GameDataSync), name, nameof(Skip));
        Stub(typeof(GameDataSync), "BuildSameRunRestartLaunchMode", nameof(PauseMode));
        Stub(typeof(LobbySession), "RestartCurrentWorldWithLoading", nameof(PauseLoad));
        Stub(typeof(ModEntry), "ResetDownedPlayersForRestart", nameof(Skip));
    }

    // completes: a continued run has no first level in its launch until the host generates one. When that is the
    // start of the next run, its RUNCOMMIT follows BEGIN and reaches the guest before the seed is installed there.
    static void LaunchRules(bool host,bool custom)
    {
        var s=new EndSeat("none");
        if(!host) LobbySession.NetRef=ModEntry._net=Node(false);
        nativeGame=null; // #8397 disposed the old world. #5644 read an unrelated local slot.
        var launch=Blank<dc.LaunchMode.NewGame>();
        Set(launch,custom,"65536"); Set(launch,!custom,"65537");
        GameDataSync.BeginSameRunRestart(777);
        bool ran=false;
        try
        {
            GameDataSync.user_hook_new_game((_,seed,_,stream,mode,g)=>{
                Console.WriteLine($"  seed={seed} custom={mode} stream={stream}");
                ran=seed==777 && mode==custom && stream!=custom && g is dc.LaunchMode.NewGame actual &&
                    actual.Param0==mode && actual.Param1==stream;
            },Blank<dc.User>(),41,null,custom,!custom,launch);
            Check(ran,"custom and stream come from this launch");
        }
        finally { GameDataSync.CancelSameRunRestart(); }
    }

    static string LiveLoadSave(bool rush, bool solo=false)
    {
        var s=new EndSeat("none",rush:rush);
        if(!solo) { s.Partner("together"); PeerInRun(s); }
        var original=s.Main.user.mainGame;
        void Launch()=>LobbySession.OnMainLaunchGame((_,_,_,_)=>s.Launches++,s.Main,Blank<dc.LaunchMode.LoadSave>(),null,null);
        Launch();
        if(solo) { Check(s.Launches==1 && !s.Net.RestartPending,"solo LoadSave unchanged"); return null; }
        Launch(); // second confirmation while the restart owns the world
        Console.WriteLine($"  local loads={s.Launches} due={s.Net.HostDeathLaunchDue} seed={s.Net.HostRestartRunSeed}");
        Check(s.Launches==0 && s.Net.HostDeathLaunchDue && s.Net.RestartPending && s.Net.HostRestartRunSeed==777 &&
            s.Main.user.mainGame==original && s.Net.HostRestartFailure==null,"one shared restart with the host seed");
        string begin=s.ReadBoundary();
        Check(begin!=null && begin.StartsWith("RESTART|begin|1|777|"),"host sent the next seed once");
        int before=hostPauseLoads;
        typeof(LobbySession).GetMethod("AdvanceRestart",All).Invoke(null,new object[]{s.Net});
        Check(hostPauseLoads==before+1 && s.Net.HostRestartFailure==null,"PrisonStart restart reaches the native launch");
        GameDataSync.CancelSameRunRestart();
        return begin;
    }

    static int returnSequence;
    static void GuestSeed(bool completes, bool? rush=null, bool old=false, string begin=null, bool hostFirst=false)
    {
        var net = Node(false);
        Field(net, "ID", 2);
        var entry = Blank<ModEntry>(); entry.game = nativeGame = Player(5);
        typeof(ModEntry).GetProperty("Instance", All).SetValue(null, entry);
        var run = new RunLaunchDescriptor(Guid.NewGuid(), 1, 1, BuildInfo.NetworkProtocolVersion, 777,
            rush==true?"dc.LaunchMode+BossRush":LiveKind, rush==true?"BossRushZone":"PrisonStart", null, 0, 0, rush==true, 0, 1, rush==true?777:0, 0, 0,
            "", "", 0, "", 2, 0);
        RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Client); LobbySession._role = NetRole.Client;
        typeof(NetNode).GetMethod("NoteIncomingHandshakeLine", All).Invoke(net, new object[]{NetNode.BuildWelcomeLine().Trim()});
        PauseDispatch(net, RestartWire.Baseline(0,0,0), 1);
        Check(RunLaunchCoordinator.TryAcceptRemoteDescriptor(run, null, true, out _, out _, out _) &&
            RunLaunchCoordinator.TryAcceptRemoteExecute(new(run.SessionId, 1, 1), out _), "guest is in the first run");
        RunLaunchCoordinator.MarkLocalLoading(1, "fixture"); RunLaunchCoordinator.MarkLocalPlaying(run.InitialLevelId);
        LobbySession._inActualRun = true;
        int guestWrites=0, guestRequests=0;
        if (rush!=null)
        {
            smokeNotices.Clear();
            var main=Blank<dc.Main>(); main.user=entry.game.user;
            var slot=main.user.mainGame=old?Player(3):null;
            int local=0;
            if (rush==true)
            {
                // #2363 writes before LoadSave only on a PC that actually used the keeper.
                // Count the original full-world writer separately from the request to save.
                Field(entry,"_netRole",NetRole.Client);
                typeof(ModCore.Module).GetField("<Logger>k__BackingField",All).SetValue(entry,Serilog.Log.Logger);
                var save=typeof(ModEntry).GetMethod("SaveWorld",All).CreateDelegate<dc.tool.Hook__Save.hook_save>(entry);
                endWrite=()=>{ guestRequests++; save((_,_)=>guestWrites++,main.user,false); };
                if (!hostFirst) main.writeSave();
            }
            if (!hostFirst) LobbySession.OnMainLaunchGame((_,_,_,_)=>local++,main,Blank<dc.LaunchMode.LoadSave>(),null,null);
            Check(local==0 && main.user.mainGame==slot && Notices("host")== (hostFirst?0:1),"guest waits without reading the slot");
        }
        int restartSeed=rush.HasValue?777:4242;
        int seedAt = ++returnSequence, graphAt = 24 + seedAt; // the process keeps the last sequence of the row before
        string graph = "{\"LevelId\":\"PrisonStart\",\"Seq\":" + graphAt + ",\"PostGraphRandSeed\":53,\"Nodes\":[{\"Uid\":\"root\",\"RType\":\"start\"}]}";
        var commit = completes ? RunLaunchWireCodec.BuildCommitLine(run with { RunSeed = restartSeed, InitialLevelSeed = 37 }).Trim() : null;
        int refused = endLog.Lines.Count(l => l.Contains("Rejected host commit"));
        foreach (var line in new[]{begin ?? RestartWire.Begin(1,restartSeed,0,0), commit, RestartWire.Seed(1,seedAt,37), RestartWire.Graph(1,graphAt,graph)})
            if (line != null) { PauseDispatch(net, line, 1); EndPump(); }
        refused = endLog.Lines.Count(l => l.Contains("Rejected host commit")) - refused;
        int loads = guestPauseLoads;
        typeof(LobbySession).GetMethod("AdvanceRestart", All).Invoke(null, new object[]{net});
        var now = RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        Console.WriteLine($"  phase={net.Restart.Phase} loads={guestPauseLoads - loads} remoteSeed={LobbySession._remoteSeed} descriptor={now?.Sequence}/{now?.RunSeed}/{now?.InitialLevelSeed} refused={refused}");
        Check(refused == 0 && now != null && now.InitialLevelSeed == (completes ? 37 : null), "the launch of the next run is not refused");
        Check(guestPauseLoads == loads + 1 && LobbySession._remoteSeed == restartSeed && now.HasSameIdentity(run) && now.RunSeed == restartSeed,
            "the guest's run identity carries the new seed");
        if (rush==true)
            Check(guestRequests==(hostFirst?0:1) && guestWrites==0,
                $"guest #2363 requests={guestRequests} replicated world writes={guestWrites}");
    }

    public static bool InsideTraining(Game __instance,ref bool __result) { __result=Get<bool>(__instance,"training"); return false; }
    public static bool InsideDaily(Game __instance,ref bool __result) { __result=Get<bool>(__instance,"daily"); return false; }

    static void SoloDoor(bool host,bool pair,bool training,bool inside=false,bool gone=false)
    {
        var s=new EndSeat(pair?"together":"none",draft:false);
        if (inside) Set(s.Game,true,training?"training":"daily"); // entered alone
        if (!pair) { s.Partner("together"); if (inside) PeerInRun(s); }
        if (gone) s.Partner("gone");
        var node=host?s.Net:Node(false);
        if(!host) Field(node,"_hasRemote",true);
        LobbySession.NetRef=ModEntry._net=node;
        var sync=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Coordinator);
        int calls=0,writes=0;
        endWrite=()=>{ writes++; if(pair) s.WriteSave(); };
        void Callback(dc.Entity door)
        {
            calls++;
            if (!inside && !gone) return;
            // #24843 / #24591: save, inspect the door's game, launch LoadSave only from inside.
            s.Main.writeSave();
            var world=door._level.game;
            bool returning=training?world.isTraining():world.isScoring();
            dc.LaunchMode mode=returning?Blank<dc.LaunchMode.LoadSave>():
                training?Blank<dc.LaunchMode.NewTrainingGame>():Blank<dc.LaunchMode.NewScoringGame>();
            LobbySession.OnMainLaunchGame((_,_,_,_)=>s.Launches++,s.Main,mode,null,null);
        }
        void Activate()
        {
            if(training)
            {
                var door=Blank<dc.en.inter.TrainingDoor>(); door._level=s.Game.curLevel;
                dc.en.inter.Hook_TrainingDoor.orig_onActivate orig=(d,_,_)=>Callback(d);
                var hook=Coordinator.GetMethod("Hook_TrainingDoor_onActivate",All);
                if(hook==null) orig(door,s.Game.hero,false);
                else hook.Invoke(sync,new object[]{orig,door,s.Game.hero,false});
            }
            else
            {
                var door=Blank<dc.en.inter.ScoringDoor>(); door._level=s.Game.curLevel;
                dc.en.inter.Hook_ScoringDoor.orig_onActivate orig=(d,_,_)=>Callback(d);
                var hook=Coordinator.GetMethod("Hook_ScoringDoor_onActivate",All);
                if(hook==null) orig(door,s.Game.hero,false);
                else hook.Invoke(sync,new object[]{orig,door,s.Game.hero,false});
            }
        }
        try
        {
            if(inside || gone)
            {
                smokeNotices.Clear(); Activate(); EndPump();
                Console.WriteLine($"  calls={calls} writes={writes} restart={node.HostDeathLaunchDue} {Seat(s)}");
                if(inside)
                    Check(calls==1 && writes==1 && s.Launches==0 && node.HostDeathLaunchDue &&
                        node.HostRestartRunSeed==777 && endTitles.Count==0,"one save then the shared restart");
                else
                    Check(calls==0 && writes==0 && !s.Pair.HasPending && endTitles.Count==0 && Notices("solo")==1 &&
                        !node.RestartPending && LobbySession.IsInActualRun(),"still playing alone, no door save or launch");
                return;
            }
            foreach(var (lang,word) in new[]{("en","solo"),("ru","одиноч"),("es","solitario")})
            {
                noticeLanguage=lang; smokeRussian=lang=="ru"; smokeNotices.Clear();
                Activate();
                Check(calls==0 && smokeNotices.Count==1 && smokeNotices[0].Contains(word) && smokeNotices[0].Length<98 &&
                    endTitles.Count==0 && !s.Net.RestartPending,"refused before native save and launch "+lang);
            }
            if(host) s.Partner("none"); else Field(node,"_hasRemote",false);
            smokeNotices.Clear(); Activate();
            Check(pair ? calls==0 && smokeNotices.Count==1 : calls==1 && smokeNotices.Count==0,
                "without a peer only a manual slot can enter");
        }
        finally { noticeLanguage="en"; smokeRussian=false; }
    }

    static void BossRushDoor()
    {
        InstallRouteFixture();
        var hud = typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI);
        Hooks.Unpatch(hud.GetMethod("PushSystemMessage", All), HarmonyPatchType.Prefix, Hooks.Id);
        Stub(hud, "PushSystemMessage", nameof(SmokeNotice));
        foreach (bool pair in new[]{true,false})
        foreach (bool hostPress in new[]{true,false})
        {
            ResetRush();
            smokeNotices.Clear(); smokeRussian = false;
            var host = new ExitPeer(true, false, false, "PrisonStart");
            var guest = new ExitPeer(false, false, false, "PrisonStart");
            SetRoute(host, "BossRush", false); SetRoute(guest, "BossRush", false);
            using var wire = new ExitWire(host, guest, true, true);
            host.Refresh(); guest.Refresh();
            HostLiveRun(host);
            if (pair)
            {
                PairMode.Request();
                PairMode.Bind(Path.Combine(root, Guid.NewGuid().ToString("N")), new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())), true);
            }
            var presser = hostPress ? host : guest;
            smokeNotices.Clear();
            PressRoute(presser);
            var pressed = (bool)Coordinator.GetField("_localPressed", All).GetValue(presser.Sync);
            var told = smokeNotices.Count(n => n.Contains("Boss Rush") && n.Contains("Pair progress"));
            smokeNotices.ForEach(Fits);
            Console.WriteLine($"  pair={pair} host={hostPress} pressed={pressed} precommit={LobbySession._precommittedHostSeedSequence} crossings={presser.Crossings} phase={SessionPhase()} told={told}");
            Check(presser.Crossings == 0 && (pair
                ? !pressed && LobbySession._precommittedHostSeedSequence == 0 && SessionPhase() == "Playing" && told == 1
                : pressed && told == 0 && (LobbySession._precommittedHostSeedSequence > 0) == hostPress),
                pair ? "the door stays shut in a pair run and says why" : "an ordinary Boss Rush door still waits for the partner");
            if (pair)
            {
                smokeRussian = true; smokeNotices.Clear();
                PressRoute(presser);
                smokeRussian = false;
                Check(smokeNotices.Count == 1 && smokeNotices[0].Any(c => c is >= 'А' and <= 'я'), "in Russian too");
                Fits(smokeNotices[0]);
            }
            // The game itself answers a locked door.
            Set((dc.en.inter.door.BossRushDoor)routeDoors[presser], true, "locked");
            smokeNotices.Clear();
            Coordinator.GetField("_localPressed", All).SetValue(presser.Sync, false);
            if (pair)
            {
                try { PressRoute(presser); } catch (Exception) { } // CrossRoute stands for the native locked-door scene
                Check(!smokeNotices.Any(n => n.Contains("Pair progress")), "a locked door is left to the game");
            }
            PairMode.Leave();
        }
    }
}
