// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using dc.cine;
using dc.en;
using dc.pr;
using dc.ui;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using ModCore.Utilities;
using TwinCells.Restart;
using static MenuScene;
using ArrayObj = dc.hl.types.ArrayObj;
using Scene = dc.GameCinematic;
using Proc = dc.libs.Process;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Lobby = DeadCellsMultiplayerMod.LobbySession;
using Console = System.Console;

// Same harness for the shipped base and the candidate. Replace only the game, sockets,
// native graphics and outer session cleanup. The reducer, authority, receive path and HUD are real.
public static partial class EndFixChecks
{
    static int fails, rows;
    static string seat = "";
    static void Check(bool good, string description)
    {
        if (!good) fails++;
        rows++;
        Console.WriteLine($"{(good ? "PASS" : "FAIL")} {seat} {description}");
    }
    static void Need(bool ok) { if (!ok) throw new Exception("fixture setup"); }
    static FieldInfo F(Type t, string name) => t.GetField(name, All) ?? throw new Exception(name);
    static void Set(NetNode net, string field, object value) => F(typeof(NetNode), field).SetValue(net, value);
    static object? Call(Type t, string name, object? owner, params object?[] args) =>
        t.GetMethod(name, All)!.Invoke(owner, args);

    static readonly dc.pr._Game gameClass = New<dc.pr._Game>();
    static readonly HUD hud = New<HUD>();
    static readonly MultiplayerUI ui = Blank<MultiplayerUI>();
    static readonly List<object> children = new();
    static Game game = null!;
    static bool title, crashed, continued;
    static List<object> Items(ArrayObj a) => Peek(a,"items") as List<object> ?? throw new InvalidOperationException("ArrayObj has no VM backing (#52:2)");
    static bool At(ArrayObj __instance,int __0, ref object? __result) { __result = Items(__instance)[__0]; return false; }
    static bool Remove(ArrayObj __instance,object __0, ref bool __result)
    {
        __result = Items(__instance).Remove(__0);
        Put(__instance,"length",Items(__instance).Count);
        return false;
    }
    static bool DisposeScene(Proc __instance)
    {
        if (__instance is Game world) { DisposeGame(world); return false; }
        // #623 removes a child before calling its virtual onDispose, then its callback.
        if (!children.Remove(__instance)) throw new Exception("missing child");
        if (__instance is GiantDisapeared && game.curLevel.viewport == null) crashed = true; // #13768 op7
        if (__instance is HomunculusAnal or GotoClockTower || __instance.onDisposeCb != null) continued = true;
        return false;
    }
    // Boot #6123 calls the transition hook even when Shared Loot will refuse the exit.
    static dc.Hook_Main.orig_transition? titleFade;
    static bool Title()
    {
        Transition(titleFade ?? ((_,_,_,_,_,_)=>title=true),()=>New<TitleScreen>());
        return false;
    }
    static bool End() { Lobby.NetRef = null; return false; }
    static bool Yes(ref bool __result) { __result = true; return false; }
    // #71 returns the Haxe proxy through GameProxy.GetProxy. HashlinkArray's
    // raw indexer returns its backing HashlinkObject (no typed SaveWindow cast).
    static bool RawArray(ArrayObj __instance,ref Hashlink.Proxy.Objects.HashlinkArray __result)
    {
        if (Peek(__instance,"items") == null) { __result=null!; return false; }
        __result=Blank<Hashlink.Proxy.Objects.HashlinkArray>();
        Put(__result,"owner",__instance);
        return false;
    }
    static bool RawItem(object __instance,int __0,ref object __result)
    {
        var wrapper=Items((ArrayObj)Peek(__instance,"owner")!)[__0];
        __result=typeof(HaxeProxy.Runtime.HaxeProxyBase).GetProperty("HashlinkObj",All)!.GetValue(wrapper)!;
        return false;
    }
    static bool DisplayChildren(dc.h2d.Object __instance, ref ArrayObj __result)
    { __result=ArrayOf(Kids(__instance).Cast<object>().ToArray()); return false; }
    static object BlankInfo()=>typeof(MenuScene).GetMethod("Blank",All)!.MakeGenericMethod(
        typeof(SaveWindow).GetProperty("si")!.PropertyType).Invoke(null,null)!;
    static byte[]?[] files = Array.Empty<byte[]?>();
    static ArrayObj SlotList()
    {
        // #34933: the result of reading slot bytes is the only input. Let ops
        // 31..38 write both the index and existence bit, independently of usability.
        return ArrayOf(files.Select((bytes,i)=>{
            var registers=new object?[14];
            registers[10-2]=i;
            registers[15-2]=bytes;
            return RunHL(34933,new object(),null,31,39,registers)!;
        }).ToArray());
    }
    static bool Reflow(dc.h2d.Flow __instance)
    {
        if (Peek(__instance,"onBeforeReflow")!=null) RunHL(3501,__instance,null,0,4);
        return false;
    }
    static bool ImportCtor(ControlLabel __instance,dc.String __1)
    {
        Born(__instance);
        Put(__instance,"action",20);
        Put(__instance,"tfLabel",New<dc.ui.Text>());
        __instance.tfLabel.set_text(__1);
        return false;
    }
    static int samples;
    static bool Pose(double __0, double __1, int __2, string __3)
    {
        if (__0==19 && __1==21 && __2==1 && __3=="PrisonStart") samples++;
        return false;
    }
    static int retired;
    static bool Taken(Mob __0, bool __1)
    {
        if (__1 && !__0.destroyed) retired++;
        __0.destroyed = true;
        return false;
    }
    static void Setup()
    {
        MenuScene.Install();
        void Hook(Type t, string method, string prefix) => Prefix(t.GetMethod(method, All), prefix, typeof(EndFixChecks));
        Static(typeof(Game), "Class", gameClass); Fields(typeof(dc.pr._Game), "ME");
        Fields(typeof(Game), "hero", "user", "data", "curLevel", "curCine", "controller");
        Fields(typeof(Level), "game", "map", "viewport", "ftime"); Fields(typeof(dc.level.LevelMap), "id");
        Fields(typeof(dc.Entity), "destroyed", "_level", "cd", "initDone", "life", "isOnScreen", "isOutOfGame", "lastOutOfGame");
        Fields(typeof(Hero),"awake"); Fields(typeof(dc.tool.Cooldown), "fastCheck");
        Fields(typeof(Proc), "children", "paused", "onDisposeCb", "tw", "cd", "delayer");
        Fields(typeof(Scene), "topBar", "bottomBar", "cm", "timeText", "skipTip");
        Hook(typeof(ArrayObj), "getDyn", nameof(At));
        Hook(typeof(ArrayObj), "remove", nameof(Remove));
        Hook(typeof(Proc), "disposeImmediately", nameof(DisposeScene));
        Hook(typeof(dc.Boot), "returnToMainMenu", nameof(Title));
        Hook(typeof(Lobby), "EndNetworkSession", nameof(End));
        Prefix(typeof(ModEntry).GetMethod("TryAssignProcessController", All), nameof(Skip));
        Fields(typeof(dc.Entity), "spr", "dir");
        Hook(typeof(NetNode), "TickSend", nameof(Pose));
        Hook(typeof(NetNode), "get_IsAlive", nameof(Yes)); // no socket is opened
        var hc = New<dc.ui._HUD>();
        Static(typeof(HUD), "Class", hc); Fields(typeof(dc.ui._HUD), "ME"); Put(hc, "ME", hud);
        Fields(typeof(HUD), "isHidden");
        var tc = New<dc.ui._Text>();
        Static(typeof(dc.ui.Text), "Class", tc); Fields(typeof(dc.ui._Text), "COLORS"); Put(tc, "COLORS", New<dc.haxe.ds.StringMap>());
        Prefix(typeof(dc.haxe.ds.StringMap).GetMethod("get", All), nameof(Skip));
        MultiplayerUI.flowContainer = New<dc.h2d.Flow>();
        Hook(typeof(MultiplayerUI), "EnsureSystemMessageFlow", nameof(Yes));
        Hook(typeof(ArrayObj),"get_array",nameof(RawArray));
        Hook(typeof(Hashlink.Proxy.Objects.HashlinkArray),"get_Item",nameof(RawItem));
        Hook(typeof(dc.h2d.Object),"get_children",nameof(DisplayChildren));
        Fields(typeof(SaveChoice),"curSaveId","saves","fSave","fControlLabel","title","controller");
        foreach (var name in new[]{"TrySelectPreferredMultiplayerSlot","TryCaptureDefaultSaveTitle","AttachSaveChoiceActionBridge",
            "IsActionPressed","IsLiteralXPressed","EnsureCurrentSaveChoiceTitle","CreateActionArray"})
            Prefix(typeof(Lobby).GetMethod(name,All),nameof(Skip));
        Fields(typeof(ControlLabel),"tfLabel");
        Fields(typeof(dc.ui.Text),"rawText");
        Prefix(typeof(ControlLabel).GetConstructors().Single(c=>c.GetParameters().Length==6),nameof(ImportCtor),typeof(EndFixChecks));
        Hook(typeof(dc.h2d.Flow),"reflow",nameof(Reflow));
        Methods(typeof(ControlLabel),nameof(Skip),"reflow");
        Fields(typeof(SaveWindow),"si");
        Fields(typeof(SaveWindow).GetProperty("si")!.PropertyType,"exists","index");
        Fields(typeof(Mob), "elite", "onDieDone");
        Hook(typeof(MS), "TakeAway", nameof(Taken));
        NativeSetup();
    }
    static void World(Scene scene)
    {
        game = New<Game>();
        var level = New<Level>(); var map = New<dc.level.LevelMap>();
        var hero = New<Hero>(); var cd = New<dc.tool.Cooldown>();
        Put(cd, "fastCheck", New<dc.haxe.ds.IntMap>());
        Put(hero, "awake", true); Put(hero, "initDone", true); Put(hero, "cd", cd); Put(hero, "_level", level);
        Put(level, "map", map); Put(map, "id", "PrisonStart".AsHaxeString());
        Put(level, "game", game); Put(level, "viewport", New<dc.Viewport>());
        Put(game, "user", New<dc.User>()); Put(game, "controller", New<dc.tool.ControllerAccess>());
        Put(game, "data", New<dc.tool.GameData>()); Put(game, "hero", hero); Put(game, "curLevel", level);
        Put(game, "curCine", scene); Put(gameClass, "ME", game); Put(game, "children", New<ArrayObj>()); Put(game.children, "items", children);
        Put(main,"curProcess",game);
        Put(game, "log", New<LogManager>()); Put(game, "hud", hud); Put(game, "twitchVotes", ArrayOf());
        // MenuScene supplies ArrayBase.length. #623 walks the live list from the back here.
        Put(game.children, "length", 3);
        children.Clear(); children.Add(level);
        var prior = New<GiantDisapeared>(); prior.destroyed = true;
        children.Add(prior); children.Add(scene); Put(scene, "parent", game); Put(prior, "parent", game);
        crashed = continued = title = false;
    }
    static NetNode Node(bool host)
    {
        var net = (NetNode)Activator.CreateInstance(typeof(NetNode), true)!; // transportless warmup ctor
        ((IDictionary)F(typeof(NetNode), "_steamClients").GetValue(net)!).Clear();
        Set(net, "_role", host ? NetRole.Host : NetRole.Client);
        Set(net, "ID", host ? 1 : 2);
        Set(net, "_clientBaselineReceived", 1);
        Lobby.NetRef = net; Lobby._role = host ? NetRole.Host : NetRole.Client;
        Lobby.ClosingClientWorld = false; Lobby._inActualRun = true;
        return net;
    }
    const string Graph = """{"LevelId":"PrisonStart","Seq":22,"PostGraphRandSeed":411,"Nodes":[{"Uid":"root"}]}""";
    static NetNode Load(bool host, int ms, string stage = "loading")
    {
        var n = Node(host);
        long now = Environment.TickCount64 - ms;
        n.RestartPreviousWorld = New<Game>();
        if (host)
        {
            RunLaunchCoordinator.OnRoleChanged(NetRole.None, NetRole.Host);
            RunLaunchCoordinator.CreateOrReuseHostDescriptor(57, 8, "normal", "PrisonStart", 3, 0, 0, 0, 1, 2, 0);
            n.HostLoadingGeneration = n.BeginHostRestart(57);
            Set(n,"_connectedClientCount",1); // co-op host, with a separate empty-lobby error row
            Need(n.HostLoadingGeneration == 1);
            n.HostLaunchTime = now;
            if (stage != "collecting") n.SendLevelSeed("PrisonStart", 3);
            if (stage == "loading") n.SendLevelGraph("PrisonStart", Graph, 22, 411);
            return n;
        }
        Set(n, "_restartPending", 1);
        var m = n.Restart;
        foreach (var line in new[] { RestartWire.Baseline(0,0,0), RestartWire.Begin(1,57,0,0), RestartWire.Seed(1,11,3), RestartWire.Graph(1,22,Graph) })
        {
            Need(RestartWire.Decode(line, out var p) == RestartDecode.Valid);
            Need(m.Receive(p, p.Kind == RestartKind.Graph ? new GameDataSync.LevelGraphSync { PostGraphRandSeed = 411 } : null, now) == RestartResult.Accepted);
            if (stage == "collecting" && p.Kind == RestartKind.Begin) return n;
        }
        Need(m.TryClaim(now,0,0,true));
        if (stage == "claimed") return n;
        Need(m.StartLoading(1,now) && m.RecordSeed(1,11,now) && m.RecordGraph(1,22,now));
        return n;
    }
    static bool Commit(NetNode n) => (bool)Call(typeof(Lobby),"TryCompleteRestart",null,n)!;
    static void Reader(bool host)
    {
        World(New<GiantDisapeared>());
        var n = Load(host,18000);
        Check(!ModEntry.TryGetRestartHero(game,out _) && !ModEntry.IsHeroRuntimeReadyForCoop(game,game.hero), "previous world and input fenced");
        Put(game.hero,"initDone",false);
        Check(!Commit(n), "uninitialized hero blocked");
        Put(game.hero,"initDone",true);
        bool read = Commit(n);
        n.Restart.CheckDeadline(Environment.TickCount64 + 86400000);
        Check(read && !n.RestartPending && n.LastLiveWorld == game && game.curCine != null &&
            (host || n.Restart.Phase == RestartPhase.Committed), "GiantDisapeared 18s, still reading next day");
        World(New<HomunculusAnal>());
        Check(Commit(Load(host,36000)), "homunculus 36s");
        World(New<GiantDisapeared>()); game.curCine = null!;
        Check(Commit(Load(host,46000)), "control after 46s");
    }
    static void Failure(bool host, string stage, Scene scene)
    {
        World(scene);
        var n = Load(host,61000,stage);
        F(typeof(Lobby),"_pendingRefusal").SetValue(null,null);
        if (stage != "loading") Lobby.FailNativeRestart(n,"disconnected");
        Call(typeof(Lobby),"AdvanceRestart",null,n);
        // Execute the queued Boot fade (#8397). #2355 is the first child, then even
        // siblings already marked destroyed get #623, including the previous scene.
        foreach (var child in children.ToArray())
            if (child is Level level) Put(level,"viewport",null);
            else DisposeScene((Proc)child);
        Check(title && Lobby.NetRef == null && !crashed && !continued && game.curCine == null &&
            F(typeof(Lobby),"_pendingRefusal").GetValue(null) != null, $"{stage} {scene.GetType().Name} title+notice, null={crashed}, continuation={continued}");
    }

    static void Factory(bool host, bool throws)
    {
        World(New<GiantDisapeared>());
        var n=Load(host,1000);
        F(typeof(Lobby),"_pendingRefusal").SetValue(null,null);
        var type=typeof(Lobby).GetNestedType("PendingClientLoad",All)!;
        HaxeProxy.Runtime.HlFunc<Proc> make=() => throws ? throw new InvalidOperationException("generation") : null!;
        var factory=Activator.CreateInstance(type,All,null,new object[]{n,make},null);
        bool escaped=false;
        try { Call(type,"Create",factory); }
        catch (TargetInvocationException) { escaped=true; }
        Call(typeof(Lobby),"AdvanceRestart",null,n);
        Check(!escaped && title && Lobby.NetRef==null && F(typeof(Lobby),"_pendingRefusal").GetValue(null)!=null &&
            !children.OfType<Scene>().Any(), $"factory {(throws?"throws":"returns null")} reaches title with reason");
    }
    static void ReaderPose(bool host)
    {
        World(New<GiantDisapeared>());
        var n=Load(host,18000);
        var mod=Blank<ModEntry>();
        F(typeof(ModEntry),"_netRole").SetValue(mod,host ? NetRole.Host : NetRole.Client);
        var sprite=New<dc.libs.heaps.slib.HSprite>();
        Put(sprite,"x",19.0); Put(sprite,"y",21.0); Put(game.hero,"spr",sprite); Put(game.hero,"dir",1);
        var guard=F(typeof(ModEntry),"s_remoteKingRenderDetachedForTransition");
        ModEntry._net=n; guard.SetValue(null,true);
        try
        {
            samples=0;
            Call(typeof(ModEntry),"RunFramePresence",mod);
            Need(samples==0);
            Commit(n);
            Call(typeof(ModEntry),"RunFramePresence",mod);
            Check(samples==1 && ModEntry.IsRemoteKingTransitionActive,"live reader sends POS while old avatar stays detached");
        }
        finally { guard.SetValue(null,false); ModEntry._net=null; }
    }
    static void BothReaders()
    {
        World(New<GiantDisapeared>()); var a=game; var host=Load(true,19000);
        World(New<GiantDisapeared>()); var b=game; var guest=Load(false,18000);
        bool first=Commit(guest);
        Lobby.NetRef=host; Put(gameClass,"ME",a);
        bool second=Commit(host);
        guest.Restart.CheckDeadline(Environment.TickCount64 + 86400000);
        host.HostLaunchTime-=86400000;
        Check(first && second && !host.RestartPending && !guest.RestartPending && a.curCine!=null && b.curCine!=null,
            "both readers live, guest first, neither release depends on input");
        b.curCine=null!;
        Check(ModEntry.IsHeroRuntimeReadyForCoop(b,b.hero) && !ModEntry.IsHeroRuntimeReadyForCoop(a,a.hero),
            "guest takes control while host still reads");
    }
    static string Hud(double dt=0)
    {
        Call(typeof(MultiplayerUI),"UpdateSystemMessages",ui,dt);
        return string.Join(" ",Kids(MultiplayerUI.flowContainer).Select(t => Peek(t,"text")));
    }
    static void Display(bool host)
    {
        World(New<GiantDisapeared>());
        game.curCine = null!;
        var n = Load(host,17000);
        Need(Commit(n));
        Set(n,"_useSteamTransport",false);
        int remote = host ? 2 : 1;
        NetNode.ClientConnection? peer = null;
        if (host)
        {
            peer = Blank<NetNode.ClientConnection>();
            F(peer.GetType(),"<AssignedId>k__BackingField").SetValue(peer, remote);
            F(peer.GetType(),"Receive").SetValue(peer,new TwinCells.Network.ReceiveInbox());
            peer.TryCompleteHandshake();
            ((IDictionary)F(typeof(NetNode),"_clients").GetValue(n)!).Add(remote,peer);
        }
        long hz=Stopwatch.Frequency, now=hz;
        n.MotionClock=()=>now;
        void Ping() => ((System.Threading.Tasks.ValueTask)Call(typeof(NetNode),"DispatchReceivedLine",n,"PING",now,remote,peer)!).GetAwaiter().GetResult();
        Hud(60); Ping();
        for (int i=1;i<=26;i++)
        {
            n.HandleLine($"{remote}|7|4|1|PrisonStart|{i}|1|0|1",remote,out _);
            now+=hz/10;
        }
        Check(!Hud().Contains("opening scene"),"stationary POS does not prove a scene");
        n.HandleLine($"{remote}|47|4|1|PrisonStart|27|1|0|1",remote,out _);
        Check(!Hud().Contains("opening scene"),"movement cancels inference before LEVELEPOCH");
        // A separate stationary join. An idle player can send this trace for any duration.
        var remotes=(IDictionary)F(typeof(NetNode),"_remotes").GetValue(n)!;
        remotes.Remove(remote);
        for (int i=28;i<=140;i++)
        {
            n.HandleLine($"{remote}|7|4|1|PrisonStart|{i}|1|0|1",remote,out _);
            now+=hz/10;
            if (i%30==0) Ping();
            if (i==53) Check(!Hud().Contains("opening scene"),"idle before level announcement");
        }
        Check(!Hud().Contains("opening scene"),"inference expires even with fresh POS before LEVELEPOCH");
        now+=2*hz; Ping();
        for (int i=141;i<=167;i++)
        {
            n.HandleLine($"{remote}|{i}|4|1|PrisonStart|{i}|1|0|1",remote,out _);
            now+=hz/10;
        }
        Check(!Hud().Contains("opening scene"),"motion after a gap cannot rearm expired inference");
        remotes.Remove(remote);
        Ping();
        for(int i=168;i<=193;i++)
        {
            n.HandleLine($"{remote}|7|4|1|PrisonStart|{i}|1|0|1",remote,out _);
            now+=hz/10;
        }
        Check(!Hud().Contains("opening scene"),"no false hint just before playable epoch");
        n.HandleLine($"LEVELEPOCH|{remote}|1|1|PrisonStart",remote,out _);
        Check(!Hud().Contains("opening scene"),"partner gains control");
        for (int i=194;i<=219;i++)
        {
            n.HandleLine($"{remote}|7|4|1|PrisonStart|{i}|1|0|1",remote,out _);
            now+=hz/10;
        }
        Check(!Hud().Contains("opening scene"), "stationary player after playable epoch is not a reader");
        Ping(); now+=5*hz;
        Check(!Hud().Contains("Waiting"),"TCP 5s grace");
        now+=2*hz;
        Check(!Hud().Contains("Waiting"),"H one missing heartbeat 7s");
        now+=3*hz-1;
        Check(!Hud().Contains("Waiting"),"H below 10s");
        now++;
        Check(Hud().Contains("Waiting"),"H waiting at 10s");
        now+=32*hz;
        Check(Hud(42).Contains("Waiting") && Lobby.NetRef==n && n.IsAlive,"TCP 42s still waiting");
        Ping(); Check(!Hud().Contains("Waiting"),"PING clears at once");
        Set(n,"_restartPending",1); now+=10*hz;
        LoadingHint(Ping);
        Set(n,"_restartPending",0);
        MultiplayerUI.PushSystemMessage("Saving pair progress…");
        Check(Hud().Contains("Saving pair progress..."),"HUD ASCII dots"); Hud(60);

        if (host)
        {
            ((IDictionary)F(typeof(NetNode),"_clients").GetValue(n)!).Clear();
            Put(hud,"isHidden",true);
            Lobby.NotifyRemoteDisconnected(NetRole.Host);
            Hud(35); Put(hud,"isHidden",false);
            Check(Hud().Contains("disconnected"),"hidden host learns guest left after 35s"); Hud(60);
        }
    }
    static void Slot()
    {
        var choice=New<SaveChoice>(); var flow=New<dc.h2d.Flow>();
        Put(choice,"fControlLabel",flow);
        files=new byte[]?[]{new byte[]{1},null};
        Lobby._multiplayerSaveImportControlLabel=null;
        Lobby._multiplayerSaveMenuKind=Lobby.MultiplayerSaveMenuKind.MultiplayerSlots;
        Lobby.Hook__SaveChoice___constructor__((c,_)=>{
            // #34529 installs controls while saves is empty. Resize fills it and
            // selects 0. Keep native closure captures alive after removeChild.
            RunHL(34529,c,null,88,194);
            Put(c,"fSave",New<dc.h2d.Flow>());
            RunHL(34529,c,null,219,223);
            RunHL(34529,c,null,300,302);
            RunHL(34525,c,null,1,4);
            Select(0);
        },choice,null!);
        void Select(int index)
        {
            RunHL(34515,choice,index,32,33);
            RunHL(34515,choice,null,396,399);
        }
        void Draw(int index,string? expected,string detail)
        {
            Lobby.Hook_SaveChoice_update(_=>Select(index),choice);
            flow.reflow();
            int[] keys=Kids(flow).Where(Visible).Select(x=>(int)Peek(x,"action")!).ToArray();
            var shown=Kids(flow).OfType<ControlLabel>().Where(x=>Visible(x) && Equals(Peek(x,"action"),20)).ToArray();
            string? label=shown.Length==0?null:(string?)Peek(shown[^1].tfLabel,"text");
            Check(shown.Length==(expected==null?0:1) && label==expected && keys.Count(k=>k==14)==1 && keys.Count(k=>k==16)==1,
                $"C native {detail} X={shown.Length} text={label} keys={string.Join(",",keys)}");
        }
        Draw(0,"Replace","occupied at open");
        Draw(1,"Copy your save in that slot","move to empty");
        Draw(0,"Replace","back to occupied");
        files[0]=null; choice.fSave.reflow();
        Draw(0,"Copy your save in that slot","same index rebuilt");
        files[0]=new byte[]{2};
        Lobby.SwitchSaveChoiceStore(choice,Lobby.MultiplayerSaveMenuKind.OriginalSourceSelection);
        Draw(0,null,"source");
        Lobby.SwitchSaveChoiceStore(choice,Lobby.MultiplayerSaveMenuKind.MultiplayerSlots);
        Draw(0,"Replace","return");
        Lobby._multiplayerSaveMenuKind=Lobby.MultiplayerSaveMenuKind.None;
    }
    static void Bodies(bool host)
    {
        Node(host); World(New<GiantDisapeared>()); var level=game.curLevel;
        F(typeof(MS),"currentLevel").SetValue(null,level);
        foreach (Mob body in new Mob[]{New<dc.en.mob.Runner>(),New<dc.en.mob.BatDasher>()})
        {
            int id=body is dc.en.mob.Runner?31:32;
            Put(body,"_level",level); Put(body,"isOutOfGame",true); Put(level,"ftime",1.0);
            ((IDictionary)F(typeof(MS),"MobToId").GetValue(null)!)[body]=id;
            ((IDictionary)F(typeof(MS),"IdToMob").GetValue(null)!)[id]=body;
            retired=0;
            if (!host) MS.AcceptClientDeathLocked(id);
            MS.TryDeferCulledClientMobDeath(body);
            Put(level,"ftime",180.0); MS.FlushPendingClientAuthoritativeDeaths();
            Need(retired==0);
            Put(level,"ftime",182.0); MS.FlushPendingClientAuthoritativeDeaths(); MS.FlushPendingClientAuthoritativeDeaths();
            Check(retired==0 && !body.destroyed,body.GetType().Name+" no same-room TakeAway at 182");
        }
    }
    static void ClosedPair()
    {
        World(New<GiantDisapeared>()); var n=Load(true,100);
        // The host transport survives the loss of its physical pair link.
        TwinCells.Pairs.PairMode.Request();
        try
        {
            Need(n.IsAlive && !n.PairWorldOpen && n.PairPartnerOutside);
            bool refused=!Commit(n) && n.HostRestartFailure=="disconnected";
            Call(typeof(Lobby),"AdvanceRestart",null,n);
            Check(refused && title && Lobby.NetRef==null,"D missing pair link still forbids a ready host commit");
        }
        finally { TwinCells.Pairs.PairMode.Leave(); }
    }
    public static int Run(string hlboot)
    {
        using (var input=System.IO.File.OpenRead(hlboot)) code=HashlinkNET.Bytecode.HlCode.FromStream(input);
        Setup();
        foreach (var host in new[]{true,false})
        {
            seat=host?"host":"guest";
            Reader(host);
            foreach (var phase in new[]{"collecting","claimed","loading"})
                foreach (var scene in new Scene[]{New<GiantDisapeared>(),New<HomunculusAnal>(),New<LevelTransition>(),New<GotoClockTower>(),New<GiantNoise>()})
                    Failure(host,phase,scene);
            Factory(host, false); Factory(host, true);
            Display(host);
            Slot(); Bodies(host); ReaderPose(host);
            NativeRows(host);
        }
        seat="pair"; BothReaders(); ClosedPair();
        seat="TCP"; AcceptRows();
        Prefix(typeof(ModEntry).GetMethod("ApplyDebugHeroRuntimeOptions",All),nameof(Skip));
        Prefix(typeof(TwinCells.Pairs.PairNativeDrops).GetMethod("Ready",All),nameof(Skip)); // no reward actors in this scene
        foreach (bool host in new[]{true,false})
        foreach (string cause in new[]{"Ready","InitHook","partner","plain EXIT","unbound"})
        {
            seat=host?"host":"guest";
            RefusedFade(host,cause);
        }
        seat="host";
        RushReturnRows();
        Console.WriteLine($"ENDFIX {rows} rows, {fails} failed");
        return fails;
    }
}
