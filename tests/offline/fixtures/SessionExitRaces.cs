using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using TwinCells.Restart;
using dc.pr;
using dc;
using dc.en;
using dc.en.inter.door;
using DeadCellsMultiplayerMod.AdvancedCoop;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using DeadCellsMultiplayerMod.PortableCore;
using HaxeProxy.Runtime;

public static class SessionExitRaces
{
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly Harmony hooks = new("TwinCells.Offline.SessionExitRaces");
    static readonly System.Type lobby = typeof(LobbySession);
    static readonly System.Type fixture = typeof(SessionTeardown);
    static int releases, releasesWithOwner, titleRequests, connectCalls;
    static string scratch;
    static User localUser;
    static bool saveAtExit;
    static int popups, forwardedAtExit;
    static bool slotChanged;
    static int nativeStarts;
    static int cells;
    static Main fakeMain;
    static dc.pr._Game gameClass;
    static Game mapGame;
    static Hero mapHero;
    static Level mapLevel;
    static dc.level.LevelMap localMap;
    static int roomLookups;
    static TitleScreen titleScreen;
    static readonly ManualResetEventSlim resolving = new(false), resolved = new(false);
    static readonly ManualResetEventSlim allowResolve = new(false);
    static int oldReplies;
    static int joinStarts;
    static bool failLookup;
    static int joinCompletions, errorMenus;
    static Exception completionError;
    static readonly System.Collections.Generic.List<string> menuText = new();
    static ulong joinDestination;
    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Require(bool ok, string detail)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) throw new InvalidOperationException(detail);
    }
    static object Invoke(System.Type t, object target, string name, params object[] args) =>
        t.GetMethod(name, All).Invoke(target, args);
    static object Fixture(string name, params object[] args) => Invoke(fixture, null, name, args);
    static void Patch(MethodBase m, string p) =>
        hooks.Patch(m, prefix: new HarmonyMethod(typeof(SessionExitRaces).GetMethod(p, All)));
    static void CountRelease()
    {
        releases++;
        if (LobbySession.NetRef != null || ModEntry._net != null) releasesWithOwner++;
    }
    static bool Title()
    {
        titleRequests++;
        if (saveAtExit)
        {
            forwardedAtExit = Save();
            Console.WriteLine($"At native-title request: closing={Closing()} role={LobbySession.CurrentRole} multiplayerStore={LobbySession.ShouldUseMultiplayerSaveStore()} saveCallsForwarded={forwardedAtExit}");
            ProbeSlot();
        }
        return false;
    }
    static int Save() => (int)Fixture("InvokeSave", false);
    static string Closing() => lobby.GetField("ClosingClientWorld",All)?.GetValue(null)?.ToString() ?? "absent";
    static void ProbeSlot()
    {
        const int chosen=3;
        var path=Path.Combine(scratch,$"user_{chosen}.dat");
        File.WriteAllText(path,"personal-fixture-before");
        int names=0;
        dc.tool.Hook__Save.orig_save write=(_,onlyGameData)=>{
            if (TwinCells.Pairs.PairMode.Enabled || LobbySession.ShouldUseMultiplayerSaveStore())
                return;
            var originalName=(dc.String)RuntimeHelpers.GetUninitializedObject(typeof(dc.String));
            dc.tool.Hook__Save.orig_fileName filename=slot=>{
                if (slot != chosen) throw new InvalidOperationException("Wrong slot");
                names++;
                return originalName;
            };
            if (ReferenceEquals(LobbySession.Hook__Save_fileName(filename,chosen),originalName))
                File.WriteAllText(path,"departing-client-fixture");
        };
        Invoke(typeof(ModEntry),ModEntry.Instance,"Hook__Save_save",write,SessionTeardown.SaveUser,false);
        slotChanged = File.ReadAllText(path) != "personal-fixture-before";
        Console.WriteLine($"Save and filename hooks during handoff: originalSoloNameCalls={names} scratchSoloSlotChanged={slotChanged}");
    }
    static NetNode Start(NetRole role) => (NetNode)Fixture("Start", role);
    static void ResetTitle()
    {
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        LobbySession.ResetOriginalMainMenuUiState();
    }
    static void Counts(string name) =>
        Console.WriteLine($"{name}: teardown={releases} withOwner={releasesWithOwner} titleRequests={titleRequests}");
    static void ClearCounts() { releases = releasesWithOwner = titleRequests = 0; }
    static bool Timeout(CancellationToken cancellationToken, ref ValueTask __result)
    {
        connectCalls++;
        // The socket never connects. Wait for the real per-attempt timer supplied by production.
        __result = new ValueTask(Task.Delay(TimeoutInfinite, cancellationToken));
        return false;
    }
    static bool Refused(ref ValueTask __result)
    {
        connectCalls++;
        __result=new ValueTask(Task.FromException(new SocketException((int)SocketError.ConnectionRefused)));
        return false;
    }
    static int reads;
    static bool SilentRead(CancellationToken cancellationToken, ref ValueTask<int> __result)
    {
        reads++;
        __result=new ValueTask<int>(WaitForClose(cancellationToken));
        return false;
    }
    static async Task<int> WaitForClose(CancellationToken token)
    {
        await Task.Delay(TimeoutInfinite,token);
        return 0;
    }
    const int TimeoutInfinite = -1;
    static bool ReadUser(ref User __result) { __result=localUser; return false; }
    static bool Skip() => false;
    static bool TitleNativeStart() { nativeStarts++; return false; }
    static void ProvideMain(ref Main __result) => __result=fakeMain;
    static bool GetCells(ref int __result) { __result=cells; return false; }
    static bool SetCells(int __0) { cells=__0; return false; }
    static void ProvideGameClass(ref dc.pr._Game __result) => __result=gameClass;
    static bool ReadGame(ref Game __result) { __result=mapGame; return false; }
    static bool ReadHero(ref Hero __result) { __result=mapHero; return false; }
    static void ProvideLevel(ref Level __result) => __result=mapLevel;
    static bool ReadMap(ref dc.level.LevelMap __result) { __result=localMap; return false; }
    static bool NoRoom() { roomLookups++; return false; }
    static bool MatchedWorld(ref bool __result) { __result=true; return false; }
    static bool ReadTitle(ref TitleScreen __result) { __result=titleScreen; return false; }
    static bool Popup() { popups++; return false; }
    static void ObserveFailurePopup()
    {
        titleScreen=Blank<TitleScreen>();
        Patch(lobby.GetMethod("GetTitleScreen",All),nameof(ReadTitle));
        Patch(lobby.GetMethod("ShowLobbyNotFoundPopup",All),nameof(Popup));
        Patch(lobby.GetMethod("ShowClientWaitingMenu",All),nameof(Skip));
    }
    static bool ResolveInvite(ulong lobbyId, ref SteamConnect.JoinLobbyResult result, ref bool __result)
    {
        if (lobbyId==101)
        {
            resolving.Set();
            if (!allowResolve.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Resolve interval");
        }
        result = failLookup
            ? new SteamConnect.JoinLobbyResult { LobbyId=lobbyId, Error="lobby not found" }
            : new SteamConnect.JoinLobbyResult { Success=true, LobbyId=lobbyId, HostSteamId=lobbyId+20 };
        __result=!failLookup;
        if (lobbyId==101) resolved.Set();
        return false;
    }
    static bool MockJoinStart(NetRole role, ref bool __result)
    {
        joinStarts++;
        joinDestination=LobbySession._steamHostSteamId;
        Start(role);
        __result=true;
        return false;
    }
    static void ApplyingInvite(SteamConnect.JoinLobbyResult join)
    {
        if (join.LobbyId==101) oldReplies++;
    }

    static void FailedTcpJoin()
    {
        var node = Start(NetRole.Client);
        typeof(NetNode).GetField("_useSteamTransport", All).SetValue(node,false);
        var socketConnect = typeof(TcpClient).GetMethod("ConnectAsync", new[]{ typeof(IPAddress), typeof(int), typeof(CancellationToken) });
        Patch(socketConnect, nameof(Timeout));
        ObserveFailurePopup();
        using var lifetime = new CancellationTokenSource();
        ClearCounts();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var connectTask = (Task)Invoke(typeof(NetNode), node, "ConnectWithRetryAsync", lifetime.Token);
        connectTask.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        for (int i=0; i<10; i++)
        {
            MainThreadPump.ProcessNetworkFrame();
            MainThreadPump.ProcessMainThreadQueue();
        }
        Console.WriteLine($"TCP connect timed out: actualDeadlineMs={timer.ElapsedMilliseconds} attempts={connectCalls} lifetimeCancelled={lifetime.IsCancellationRequested} role={LobbySession.CurrentRole} nodeRetained={ReferenceEquals(node,LobbySession.NetRef)} saveCallsForwarded={Save()}");
        Counts("TCP timeout");
        Require(connectCalls == 3 && !lifetime.IsCancellationRequested && releasesWithOwner == 1 &&
            LobbySession.NetRef == null && Save() == 1 && popups == 1, $"connect attempts={connectCalls} retired={releasesWithOwner} failurePopups={popups}");
        ResetTitle();
    }

    static void DropDuringLaunch()
    {
        var node = Start(NetRole.Client);
        GameDataSync.ReceiveBossRune("0");
        LobbySession.ReceiveGeneratePayload("{\"launchAction\":\"NewGame\",\"levelDesc\":{\"LevelId\":\"PrisonStart\"}}");
        Fixture("Deliver",Guid.NewGuid(),1,false);
        GameDataSync.ReceiveLevelSeed(node,"PrisonStart|7|77");
        GameDataSync.ReceiveLevelGraph(node,"{\"LevelId\":\"PrisonStart\",\"Seq\":7,\"Nodes\":[{\"Uid\":\"root\"}]}");
        Console.WriteLine($"Client launch inputs: phase={LobbySession._clientLaunchPhase} gen={LobbySession._genArrived} seed={LobbySession._seedArrived} graph={GameDataSync.HasPendingRemoteLevelGraph("PrisonStart")} rune={GameDataSync.HasRemoteBossRune()} structured={LobbySession.CanAutoStartStructuredClientLaunchLocked()} intent={RunLaunchCoordinator.GetPendingLaunchIntent().Action}");
        if (!LobbySession.TryClaimClientAutoStartLocked()) throw new InvalidOperationException("Native launch claim did not arm");
        Patch(typeof(TitleScreen).GetMethod("startNewGame",All),nameof(TitleNativeStart));
        LobbySession.TryLaunchNewGame((TitleScreen)RuntimeHelpers.GetUninitializedObject(typeof(TitleScreen)),false,false);
        if (nativeStarts!=1 || !RunLaunchCoordinator.HasLocalQueued(1)) throw new InvalidOperationException("Native launch was not invoked");
        bool inRun = LobbySession.IsInActualRun();
        ClearCounts();
        Invoke(typeof(NetNode),node,"CleanupClient");
        Fixture("Drain");
        Console.WriteLine($"Host loss after native launch, before hero ready: nativeStarts={nativeStarts} inRunBefore={inRun} closing={Closing()} countdown={LobbySession._hostDisconnectCountdownActive} titleRequests={titleRequests} multiplayerStore={LobbySession.ShouldUseMultiplayerSaveStore()} saveCallsForwarded={Save()}");
        Counts("Host drop during first load");
        ProbeSlot();
        Require(titleRequests == 1 && releasesWithOwner == 1 && LobbySession.ShouldUseMultiplayerSaveStore() &&
            Save() == 0 && !slotChanged, "first load returned to title with personal slot protected");
        ResetTitle();
    }

    static void SilentHandshake(bool complete)
    {
        var client=Start(NetRole.Client);
        typeof(NetNode).GetField("_useSteamTransport",All).SetValue(client,false);
        typeof(NetNode).GetField("_client",All).SetValue(client,RuntimeHelpers.GetUninitializedObject(typeof(TcpClient)));
        var stream=(NetworkStream)RuntimeHelpers.GetUninitializedObject(typeof(NetworkStream));
        var method=typeof(NetworkStream).GetMethod("ReadAsync",new[]{typeof(Memory<byte>),typeof(CancellationToken)});
        Patch(method,nameof(SilentRead));
        ObserveFailurePopup();
        using var lifetime=new CancellationTokenSource();
        ClearCounts();
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var task=(Task)Invoke(typeof(NetNode),client,"RecvLoop",stream,lifetime.Token,1,null);
        if (complete)
        {
            string welcome=NetNode.BuildWelcomeLine().TrimEnd();
            Invoke(typeof(NetNode),client,"NoteIncomingHandshakeLine",welcome);
            client.HandleLine(welcome,1,out _);
            Invoke(typeof(NetNode),client,"TryHandleRestartTraffic",RestartWire.Baseline(0,0,0),1);
            client.HandleLine("ID|2",1,out _);
            Require(client.id == 2, "handshake control accepted guest ID 2");
        }
        while (!task.IsCompleted && timer.ElapsedMilliseconds<(complete ? 9250 : 11000))
        {
            MainThreadPump.ProcessNetworkFrame();
            MainThreadPump.ProcessMainThreadQueue();
            Thread.Sleep(10);
        }
        Fixture("Drain");
        Console.WriteLine($"TCP accepted without WELCOME/ID: ms={timer.ElapsedMilliseconds} reads={reads} waiting={!task.IsCompleted} role={LobbySession.CurrentRole} handshakeComplete={client.HasRemote} ownedTeardowns={releasesWithOwner} saveCallsForwarded={Save()}");
        bool expected = complete ? !task.IsCompleted && releasesWithOwner == 0 && popups == 0 :
            task.IsCompleted && reads == 1 && releasesWithOwner == 1 && popups == 1 && LobbySession.NetRef == null && Save() == 1;
        lifetime.Cancel();
        task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Fixture("Drain");
        Counts("Silent TCP explicit close");
        Require(expected && releasesWithOwner == 1, $"handshake complete={complete} failurePopups={popups} totalRetired={releasesWithOwner}");
    }

    static void RestartLoading()
    {
        var node = Start(NetRole.Client);
        LobbySession.MarkInRun();
        var mod = ModEntry.Instance;
        mod.game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        localUser = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        Patch(typeof(Game).GetMethod("get_user",All), nameof(ReadUser));
        Patch(typeof(GameDataSync).GetMethod("RestoreRemoteUserData",All),nameof(Skip));
        Patch(typeof(LobbySession).GetMethod("RestartCurrentWorldWithLoading",All),nameof(Skip));
        // Feed the same reducer objects and validated graph produced by the transport adapter.
        var now = Environment.TickCount64;
        var machine = node.Restart;
        var graph = new GameDataSync.LevelGraphSync();
        machine.Receive(new(RestartKind.Baseline,0),null,now);
        machine.Receive(new(RestartKind.Begin,1,77),null,now);
        machine.Receive(new(RestartKind.Seed,1,Sequence:1,Rng:41),null,now);
        machine.Receive(new(RestartKind.Graph,1,Sequence:1,Payload:"graph"),graph,now);
        typeof(NetNode).GetField("_restartPending",All).SetValue(node,1);
        ClearCounts();
        Invoke(lobby,null,"AdvanceRestart",node);
        Console.WriteLine($"PT3R before host loss: restart={machine.Phase} previousPhase={machine.FailedPhase} inRun={LobbySession.IsInActualRun()} launch={LobbySession._clientLaunchPhase}");
        if (machine.Phase != RestartPhase.Loading || LobbySession.IsInActualRun())
            throw new InvalidOperationException("Loading setup did not follow AdvanceRestart");
        saveAtExit=true;
        Invoke(typeof(NetNode),node,"CleanupClient");
        Fixture("Drain");
        saveAtExit=false;
        Counts("PT3R disconnect during loading");
        mod.game=null;
        Require(titleRequests == 1 && releasesWithOwner == 1 && forwardedAtExit == 0 && !slotChanged &&
            LobbySession.ShouldUseMultiplayerSaveStore(), "PT3R returned to title with personal slot protected");
        ResetTitle();
    }

    static void LateJoinAbort(bool missingRoom=false)
    {
        var node=Start(NetRole.Client);
        LobbySession.MarkInRun();
        typeof(NetNode).GetField("_hasRemote",All).SetValue(node,true);
        var part=typeof(CoopSyncFixes);
        var context=Activator.CreateInstance(part.GetNestedType("JoinContext",All),true);
        context.GetType().GetField("LateJoin",All).SetValue(context,true);
        var connections=part.GetField("ClientConnections",All).GetValue(null);
        connections.GetType().GetMethod("Add").Invoke(connections,new[]{(object)node,context});
        var state=Activator.CreateInstance(part.GetNestedType("WorldJoin",All),true);
        state.GetType().GetField("Started",All).SetValue(state,Environment.TickCount64-(missingRoom?25:121000));
        if (missingRoom)
        {
            state.GetType().GetField("Accepted",All).SetValue(state,true);
            var header=state.GetType().GetField("Header",All);
            header.SetValue(state,Activator.CreateInstance(header.FieldType,true));
            header.FieldType.GetField("Level",All).SetValue(header.GetValue(state),"SewerShort");
            gameClass=(dc.pr._Game)RuntimeHelpers.GetUninitializedObject(typeof(dc.pr._Game));
            mapGame=(Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            mapHero=(Hero)RuntimeHelpers.GetUninitializedObject(typeof(Hero));
            mapLevel=(Level)RuntimeHelpers.GetUninitializedObject(typeof(Level));
            localMap=(dc.level.LevelMap)RuntimeHelpers.GetUninitializedObject(typeof(dc.level.LevelMap));
            hooks.Patch(typeof(Game).GetMethod("get_Class",All),postfix:new HarmonyMethod(typeof(SessionExitRaces).GetMethod(nameof(ProvideGameClass),All)));
            hooks.Patch(typeof(Entity).GetMethod("get__level",All),postfix:new HarmonyMethod(typeof(SessionExitRaces).GetMethod(nameof(ProvideLevel),All)));
            Patch(typeof(dc.pr._Game).GetMethod("get_ME",All),nameof(ReadGame));
            Patch(typeof(Game).GetMethod("get_hero",All),nameof(ReadHero));
            Patch(typeof(Game).GetMethod("get_curCine",All),nameof(Skip));
            Patch(typeof(Level).GetMethod("get_map",All),nameof(ReadMap));
            Patch(typeof(dc.level.LevelMap).GetMethod("getRoomAt",All),nameof(NoRoom));
            Patch(part.GetMethod("AtWorldTarget",All),nameof(MatchedWorld));
            Patch(typeof(ModEntry).GetMethod("IsLocalBossIntroCineActive",All),nameof(Skip));
        }
        var table=part.GetField("WorldJoins",All).GetValue(null);
        table.GetType().GetMethod("Add").Invoke(table,new[]{(object)node,state});
        // All of these precede the transfer timeout. No native render, mob or UI work is needed.
        foreach (var name in new[]{"RefreshPlayerColors","ObserveCommittedSecretRoot","TickNativeRoutes","TickWireNotices","EnsureClientActivation","TickHostJoinLeases","TickNativeTransitionGates","TickClientRoute"})
            Patch(part.GetMethod(name,All),nameof(Skip));
        var logger=part.GetField("Log",All);
        if (logger!=null) logger.SetValue(null,Serilog.Log.Logger);
        ClearCounts();
        ((CoopSyncFixes)RuntimeHelpers.GetUninitializedObject(part)).OnFrameUpdate(0.016);
        Fixture("Drain");
        if (LobbySession.NetRef != null || LobbySession.CurrentRole != NetRole.None || (missingRoom && roomLookups!=1))
            throw new InvalidOperationException("The late-join failure handler was not reached");
        Console.WriteLine($"Live late-join {(missingRoom?"approved spawn missing a room":"transfer timeout")}: roomLookups={roomLookups} role={LobbySession.CurrentRole} closing={Closing()} countdown={LobbySession._hostDisconnectCountdownActive} titleRequests={titleRequests} saveCallsForwarded={Save()}");
        Counts(missingRoom ? "Late join spawn failure" : "Late join timeout");
        Require(titleRequests == 1 && releasesWithOwner == 1 && Save() == 0 &&
            LobbySession.ShouldUseMultiplayerSaveStore(), "failed transfer exited once with its world protected");
        ResetTitle();
    }

    // A1 and A3. A guest outside a run has no HUD: its reason is one menu notice, never a toast.
    static int hudToasts, joinMenus;
    static bool russian, panelVisible = true;
    static void CountToast() => hudToasts++;
    static bool Russian(ref bool __result) { __result=russian; return false; }
    static bool PanelVisible(ref bool __result) { __result=panelVisible; return false; }
    static bool JoinMenu() { joinMenus++; return false; }
    static object Pending => lobby.GetField("_pendingRefusal",All).GetValue(null);
    static string[] Panel() => ((System.Collections.Generic.List<ConnectionUI.PendingInfo>)typeof(ConnectionUI)
        .GetField("PendingInfos",All).GetValue(null)).ConvertAll(i=>i.Text).ToArray();
    static void ObserveNotices()
    {
        titleScreen=Blank<TitleScreen>();
        LobbySession.StoreTitleScreen(titleScreen);
        Patch(typeof(TitleScreen).GetMethod("clearMenu",All),nameof(Skip));
        Patch(typeof(_ConnectionUI).GetMethod("ShouldAutoHideConnectionUI",All),nameof(Skip));
        Patch(typeof(ConnectionUI).GetProperty("set_visible",All).GetMethod,nameof(PanelVisible));
        Patch(typeof(TwinCells.UI.GameLanguage).GetMethod("IsRussian",All),nameof(Russian));
        Patch(lobby.GetMethod("ShowJoinTransportMenu",All),nameof(JoinMenu));
        Patch(lobby.GetMethod("ShowClientWaitingMenu",All),nameof(Skip));
        hooks.Patch(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI).GetMethod("PushSystemMessage",All),
            prefix:new HarmonyMethod(typeof(SessionExitRaces).GetMethod(nameof(CountToast),All),Priority.First));
        hudToasts=joinMenus=0;
        ((System.Collections.IList)typeof(ConnectionUI).GetField("PendingInfos",All).GetValue(null)).Clear();
    }
    // Menu frames: the critical queue, the UI queue, then the notice retry that is due every 250 ms.
    static void MenuFrames()
    {
        for (int i=0;i<3;i++)
        {
            Fixture("Drain");
            MainThreadPump.ProcessMainThreadQueue();
            if (Pending is { } waiting) waiting.GetType().GetField("RetryAt",All).SetValue(waiting,0L);
            LobbySession.UpdateHostDisconnectCountdown();
        }
        MainThreadPump.ProcessMainThreadQueue();
    }
    static void CloseNotice()
    {
        var buttons=(System.Collections.Generic.List<ConnectionUI.PendingButton>)typeof(ConnectionUI).GetField("PendingButtons",All).GetValue(null);
        Require(buttons.Count==1 && buttons[0].Label=="OK" && Pending==null,"one notice with one OK button is on screen");
        ((System.Collections.IList)typeof(ConnectionUI).GetField("PendingInfos",All).GetValue(null)).Clear();
        buttons[0].OnClick();
        MenuFrames();
        Require(joinMenus==1 && Panel().Length==0 && Pending==null,"OK returns to the join menu and the notice does not come back");
    }

    const string SyncFailed="Level failed to synchronize with the host. Return to the menu and rejoin.";
    static void AbortOutsideRun(bool loading)
    {
        ObserveNotices();
        var node=Start(NetRole.Client);
        LobbySession._inClientWaitingMenu=true;
        if (loading) LobbySession._clientLaunchPhase=LobbySession.ClientLaunchPhase.Starting;
        ClearCounts();
        LobbySession.AbortClientWorldSync("World join timed out");
        LobbySession.AbortClientWorldSync("World join timed out");
        MenuFrames();
        if (loading)
        {
            // The first load still owns the old title. Nothing may be drawn there.
            Require(titleRequests==1 && Pending!=null && Panel().Length==0 && LobbySession.ClosingClientWorld,"a first load holds its notice for the next title");
            ResetTitle();
            MenuFrames();
        }
        Console.WriteLine($"Abort outside a run loading={loading}: titleRequests={titleRequests} toasts={hudToasts} panel=[{string.Join(" / ",Panel())}] role={LobbySession.CurrentRole}");
        Require(LobbySession.NetRef==null && !node.IsAlive && releasesWithOwner==1 && titleRequests==(loading ? 1 : 0) &&
            hudToasts==0 && Panel().Length==1 && Panel()[0]==SyncFailed && !LobbySession.ClosingClientWorld && !LobbySession._inClientWaitingMenu,
            "the abort reason is one menu notice");
        CloseNotice();
        ResetTitle();
    }

    static void AbortInRun()
    {
        ObserveNotices();
        Start(NetRole.Client);
        LobbySession.MarkInRun();
        ClearCounts();
        LobbySession.AbortClientWorldSync("lost graph");
        LobbySession.AbortClientWorldSync("lost graph");
        MenuFrames();
        // The world and its HUD close in the same call, so a toast could not be read.
        Require(titleRequests==1 && Pending!=null && Panel().Length==0 && LobbySession.ClosingClientWorld,"the closing run holds its notice for the title");
        ResetTitle();
        MenuFrames();
        Console.WriteLine($"Abort in a run: titleRequests={titleRequests} toasts={hudToasts} panel=[{string.Join(" / ",Panel())}]");
        Require(LobbySession.NetRef==null && titleRequests==1 && releasesWithOwner==1 && hudToasts==0 && Panel().Length==1 && Panel()[0]==SyncFailed,
            "an abort in a run gives its reason once, at the title");
        CloseNotice();
        ResetTitle();
    }

    static void SoloContinue(string which)
    {
        ObserveNotices();
        russian=which=="solo-continue-ru";
        var node=Start(NetRole.Client);
        LobbySession._inClientWaitingMenu=true;
        bool pair=which=="solo-continue-pair";
        if (pair) TwinCells.Pairs.PairMode.Request();
        var farewell=typeof(NetNode).GetField("_finalControlWrite",All);
        farewell.SetValue(node,null); // the transportless node is built with one
        ClearCounts();
        var session=Guid.NewGuid();
        var run=new RunLaunchDescriptor(session,1,1,BuildInfo.NetworkProtocolVersion,404,RunLaunchDescriptor.ContinueKind,"Promenade",null,
            0,0,false,0,0,0,0,0,"","",0,"Promenade",2,0);
        LobbySession.ReceiveGeneratePayload("{\"launchAction\":\"LoadSave\",\"levelDesc\":{\"LevelId\":\"Promenade\"}}");
        LobbySession.TickMenu(0);
        Require(node.IsAlive && Pending==null,"a host that only selected Continue keeps its lobby");
        LobbySession.ReceiveRunLaunchCommitPayload(RunLaunchWireCodec.EncodeCommitPayload(run));
        LobbySession.TickMenu(0);
        if (pair)
        {
            Require(node.IsAlive && Pending==null && releasesWithOwner==0,"pair progress keeps its own Continue");
            TwinCells.Pairs.PairMode.Leave();
            LobbySession.StopNetworkFromMenu();
            return;
        }
        LobbySession.TickMenu(0);
        bool bye=farewell.GetValue(node)!=null;
        MenuFrames();
        var text=Panel();
        Console.WriteLine($"Solo Continue {which}: BYE={bye} titleRequests={titleRequests} toasts={hudToasts} panel=[{string.Join(" / ",text)}]");
        Require(LobbySession.NetRef==null && !node.IsAlive && bye && releasesWithOwner==1 && titleRequests==0 && hudToasts==0 &&
            !LobbySession.ClosingClientWorld && !LobbySession._inClientWaitingMenu, "the guest left the lobby cleanly on the first menu tick after RUNCOMMIT");
        Require(text.Length==3 && text[1]==(russian ? "Хост продолжает своё одиночное сохранение." : "The host is playing a continued solo save.") &&
            text[2].Contains(russian ? "Прогресс пары" : "Pair progress") && text[2].Contains(russian ? "новый забег" : "new run"),
            "the notice names the reason and both ways out");
        CloseNotice();
        ResetTitle();
    }

    // The guest accepted another Steam invite while this host was loading. The old host's solo Continue or a failed
    // sync ends the old lobby only: no notice about it, and the selected join goes on.
    static void LeaveForInvite(bool abort)
    {
        ObserveNotices();
        typeof(ModEntry).GetField("_ready",All).SetValue(ModEntry.Instance,true);
        Patch(lobby.GetMethod("PrepareSteamJoinConnectionUiOnly",All),nameof(Skip));
        Patch(lobby.GetMethod("ApplySteamPersonaUsername",All),nameof(Skip));
        Patch(typeof(SteamConnect).GetMethod("TryResolveJoinEndpointFromLobbyId",All),nameof(ResolveInvite));
        Patch(lobby.GetMethod("StartNetwork",All),nameof(MockJoinStart));
        var old=Start(NetRole.Client);
        LobbySession._inClientWaitingMenu=true;
        LobbySession.ReceiveGeneratePayload("{\"launchAction\":\"LoadSave\",\"levelDesc\":{\"LevelId\":\"Promenade\"}}");
        LobbySession.HandleSteamOverlayJoinRequest(101);
        if (!resolving.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("No invite request");
        ClearCounts();
        if (abort) LobbySession.AbortClientWorldSync("World join timed out");
        else
        {
            LobbySession.ReceiveRunLaunchCommitPayload(RunLaunchWireCodec.EncodeCommitPayload(new RunLaunchDescriptor(Guid.NewGuid(),1,1,
                BuildInfo.NetworkProtocolVersion,404,RunLaunchDescriptor.ContinueKind,"Promenade",null,0,0,false,0,0,0,0,0,"","",0,"Promenade",2,0)));
            LobbySession.TickMenu(0);
        }
        MenuFrames();
        bool left=LobbySession.NetRef==null && !old.IsAlive && releasesWithOwner==1 && titleRequests==0;
        bool quiet=Pending==null && Panel().Length==0 && hudToasts==0;
        allowResolve.Set();
        if (!resolved.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("No invite resolution");
        var timer=System.Diagnostics.Stopwatch.StartNew();
        while (joinStarts==0 && timer.ElapsedMilliseconds<4000) { MainThreadPump.ProcessMainThreadQueue(); Thread.Sleep(2); }
        MenuFrames();
        Console.WriteLine($"Old lobby ended during an accepted invite abort={abort}: left={left} quiet={quiet} joinStarts={joinStarts} destination={joinDestination} panel=[{string.Join(" / ",Panel())}]");
        Require(left && quiet && joinStarts==1 && joinDestination==121 && LobbySession.NetRef is { IsAlive: true } && Pending==null && Panel().Length==0,
            "the accepted invite survived the end of the old lobby and the player got no notice about it");
        LobbySession.StopNetworkFromMenu();
    }

    static void QueuedBossRune(bool waitAtTitle)
    {
        var old=Start(NetRole.Client);
        fakeMain=(Main)RuntimeHelpers.GetUninitializedObject(typeof(Main));
        localUser=(User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        hooks.Patch(typeof(dc._Main).GetMethod("get_ME",All),postfix:new HarmonyMethod(typeof(SessionExitRaces).GetMethod(nameof(ProvideMain),All)));
        Patch(typeof(Main).GetMethod("get_user",All),nameof(ReadUser));
        foreach (var name in new[]{"get_heroSkin","get_heroHeadSkin","get_game"}) Patch(typeof(User).GetMethod(name,All),nameof(Skip));
        Patch(typeof(User).GetMethod("get_bossRuneActivated",All),nameof(GetCells));
        Patch(typeof(User).GetMethod("set_bossRuneActivated",All),nameof(SetCells));
        Patch(typeof(User).GetMethod("br_setActivated",All),nameof(SetCells));
        cells=1;
        if (!old.HandleLine("BOSSRUNE|4",1,out _)) throw new InvalidOperationException("Rune not accepted");
        LobbySession.StopNetworkFromMenu();
        if (waitAtTitle)
        {
            ResetTitle();
            Fixture("Drain");
            Console.WriteLine($"Solo title after disconnect: role={LobbySession.CurrentRole} cells={cells} saveCallsForwarded={Save()}");
        }
        var host=Start(NetRole.Host);
        int before=cells;
        Fixture("Drain");
        GameDataSync.SendBossRune(localUser,host);
        if (!GameDataSync.TryGetHostBossRune(out var hostCells)) throw new InvalidOperationException("No host snapshot");
        Console.WriteLine($"Queued rune after rehost: previousClientAlive={old.IsAlive} currentRole={LobbySession.CurrentRole} localBeforeDrain={before} localAfterDrain={cells} newHostAdvertises={hostCells}");
        Require(cells == 1 && hostCells == 1, "preserved local and advertised Boss Cells");
    }

    // A guest who has joined again knows nothing of the last run (ClearPairCaches). The first level graph of the Continue has to bring him the
    // rune, although this process has told the same number before. Without it he waits in the lobby for good
    // (IsPendingLaunchReadyForAutoStartLocked).
    static int runesTold;
    static void CountRune() => runesTold++;
    static void RuneAfterRejoin()
    {
        localUser=Blank<User>(); cells=2;
        Patch(typeof(User).GetMethod("get_bossRuneActivated",All),nameof(GetCells));
        Patch(typeof(GameDataSync).GetMethod("SendLevelGraph",All),nameof(Skip));
        Patch(typeof(NetNode).GetMethod("SendBossRune",All),nameof(CountRune));
        var hook=typeof(ModEntry).GetMethod("Hook_LevelGen_generateGraph",All);
        var native=System.Linq.Expressions.Expression.Lambda(hook.GetParameters()[0].ParameterType,
            System.Linq.Expressions.Expression.Constant(null,hook.ReturnType),
            Array.ConvertAll(hook.GetParameters()[0].ParameterType.GetMethod("Invoke").GetParameters(),p=>System.Linq.Expressions.Expression.Parameter(p.ParameterType))).Compile();
        object Told() => typeof(NetNode).GetField("_cachedHostBossRune",All).GetValue(LobbySession.NetRef);
        void Continue()
        {
            typeof(ModEntry).GetField("levelId",All).SetValue(ModEntry.Instance,"PrisonStart");
            typeof(ModEntry).GetField("_netRole",All).SetValue(ModEntry.Instance,NetRole.Host);
            var args=new object[hook.GetParameters().Length]; args[0]=native; args[2]=localUser;
            hook.Invoke(ModEntry.Instance,args);
        }
        var host=Start(NetRole.Host);
        Continue();
        Require(Equals(Told(),2) && runesTold==1,$"the first run tells the rune ({Told() ?? "nothing"})");
        Continue();
        Require(runesTold==1,"the next level says nothing new");
        Invoke(typeof(NetNode),host,"ClearPairCaches");
        Continue();
        Require(Equals(Told(),2) && runesTold==2,$"the guest has joined again, and the Continue tells him ({Told() ?? "nothing"})");
        LobbySession.StopNetworkFromMenu(); Fixture("Drain");
        Start(NetRole.Host);
        Continue();
        Require(Equals(Told(),2) && runesTold==3,$"so it does after the host has closed his lobby and hosted again ({Told() ?? "nothing"})");
        cells=3; Continue();
        Require(Equals(Told(),3) && runesTold==4,"a new number goes out at once");
    }

    // The countdown after a lost host holds on to the native game. DCCM hands out another wrapper of it after a garbage collection, and the guest
    // then stayed in the dead world: "client already left the run" (3 of 8 cuts in pair runs).
    static readonly ConditionalWeakTable<object,object> addresses=new();
    static bool Address(object __instance,ref nint __result) { __result=addresses.TryGetValue(__instance,out var at) ? (nint)at : 0; return false; }
    static Game Wrapper(nint at) { var game=Blank<Game>(); addresses.Add(game,at); return game; }
    static void CountdownWrapper()
    {
        hooks.Patch(typeof(Game).GetMethod("get_Class",All),postfix:new HarmonyMethod(typeof(SessionExitRaces).GetMethod(nameof(BlankGameClass),All)));
        Patch(typeof(dc.pr._Game).GetMethod("get_ME",All),nameof(ReadGame));
        Patch(typeof(dc.libs.Process).GetMethod("get_destroyed",All),nameof(Skip));
        Patch(typeof(HaxeProxyBase).GetMethod("get_HashlinkPointer",All),nameof(Address));
        bool Stays(nint at) { mapGame=Wrapper(at); GC.Collect(); GC.WaitForPendingFinalizers(); return LobbySession.IsHostDisconnectCountdownGameStillActive(); }
        [MethodImpl(MethodImplOptions.NoInlining)] static void Begin() { mapGame=Wrapper(77); LobbySession.CaptureHostDisconnectCountdownGame(); }
        Begin();
        Require(LobbySession.IsHostDisconnectCountdownGameStillActive(),"the guest stands in the world of the lost host");
        Require(Stays(77),"another wrapper of the same game is still that world");
        Require(!Stays(78),"another game is not");
        mapGame=null;
        Require(!LobbySession.IsHostDisconnectCountdownGameStillActive(),"and the title is not");
        LobbySession.ResetHostDisconnectCountdown();
    }

    static void PumpUntil(Func<bool> ready)
    {
        var timer=System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && timer.ElapsedMilliseconds<4000)
        {
            MainThreadPump.ProcessMainThreadQueue();
            Thread.Sleep(2);
        }
        if (!ready()) throw new TimeoutException("Main thread handoff");
    }

    static void OverlayCompletion(bool twoInvites)
    {
        titleScreen=(TitleScreen)RuntimeHelpers.GetUninitializedObject(typeof(TitleScreen));
        typeof(ModEntry).GetField("_ready",All).SetValue(ModEntry.Instance,true);
        Patch(lobby.GetMethod("GetTitleScreen",All),nameof(ReadTitle));
        Patch(lobby.GetMethod("PrepareSteamJoinConnectionUiOnly",All),nameof(Skip));
        Patch(lobby.GetMethod("ApplySteamPersonaUsername",All),nameof(Skip));
        Patch(lobby.GetMethod("ShowClientWaitingMenu",All),nameof(Skip));
        Patch(typeof(_ConnectionUI).GetMethod("ShouldAutoHideConnectionUI",All),nameof(Skip));
        Patch(typeof(ConnectionUI).GetMethod("NotifyConnectionsChanged",All),nameof(Skip));
        Patch(typeof(SteamConnect).GetMethod("TryResolveJoinEndpointFromLobbyId",All),nameof(ResolveInvite));
        Patch(lobby.GetMethod("StartNetwork",All),nameof(MockJoinStart));
        Patch(lobby.GetMethod("ApplySteamJoinResult",All),nameof(ApplyingInvite));
        LobbySession.HandleSteamOverlayJoinRequest(101);
        if (!resolving.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("No invite request");
        NetNode replacement;
        if (twoInvites)
        {
            LobbySession.HandleSteamOverlayJoinRequest(202);
            PumpUntil(()=>joinStarts==1);
            replacement=LobbySession.NetRef;
            Console.WriteLine($"Newer invite completed: selectedDestination={joinDestination} currentRole={LobbySession.CurrentRole} alive={replacement.IsAlive}");
        }
        else
        {
            LobbySession.StopNetworkFromMenu();
            LobbySession._menuSelection=NetRole.Host;
            LobbySession._menuTransport=LobbySession.ConnectionTransport.Lan;
            replacement=Start(NetRole.Host);
        }
        ClearCounts();
        int started=joinStarts;
        allowResolve.Set();
        if (!resolved.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("No invite resolution");
        // The resolver signals before posting the reply. Drain through that actual post,
        // even when a superseded result correctly produces no network start.
        PumpUntil(()=>oldReplies==1);
        Console.WriteLine($"Old Steam invite completion after {(twoInvites ? "newer invite" : "cancel and LAN rehost")}: replacementAlive={replacement.IsAlive} currentRole={LobbySession.CurrentRole} ownedTeardowns={releasesWithOwner} clientStartRequests={joinStarts} oldInviteDestination={joinDestination}");
        Require(ReferenceEquals(replacement,LobbySession.NetRef) && replacement.IsAlive && joinStarts == started &&
            releasesWithOwner == 0 && (!twoInvites || joinDestination == 222), "late Steam reply preserved selected owner");
    }

    static void HostPeerLeft()
    {
        var host=Start(NetRole.Host);
        var peers=(System.Collections.IDictionary)typeof(NetNode).GetField("_steamClients",All).GetValue(host);
        var peer=(NetNode.SteamClientConnection)peers[2];
        peer.TryCompleteHandshake();
        typeof(NetNode).GetField("_hasRemote",All).SetValue(host,true);
        typeof(NetNode).GetField("_connectedClientCount",All).SetValue(host,1);
        LobbySession.SetAuthoritativePendingNewGameLaunch(true,true);
        LobbySession.MarkInRun();
        GameDataSync.Seed=713;
        LobbySession._serverSeedSequence=17;
        ClearCounts();
        host.CleanupHostSteamClient(peer);
        Fixture("Drain");
        bool mode=LobbySession.TryGetAuthoritativePendingNewGameLaunch(out var custom,out var stream);
        Console.WriteLine($"Last peer left live host: connected={NetNode.ConnectedClientCount} sameHost={ReferenceEquals(host,LobbySession.NetRef) && host.IsAlive} inRun={LobbySession.IsInActualRun()} role={LobbySession.CurrentRole} seed={GameDataSync.Seed} mode={mode && custom && stream} saveCallsForwarded={Save()} ownedTeardowns={releasesWithOwner}");
        Require(ReferenceEquals(host,LobbySession.NetRef) && host.IsAlive && LobbySession.IsInActualRun() &&
            GameDataSync.Seed == 713 && LobbySession._serverSeedSequence == 17 && mode && custom && stream &&
            Save() == 1 && releasesWithOwner == 0, "guest departure preserved host sequence, run and writable slot");
    }

    static void CountsByPath()
    {
        foreach (var name in new[]{"drop-lobby","drop-run","kick","kick-run","sync-abort","menu","quit","pt3r","failed-Steam","TCP-refused"})
        {
            var client=Start(NetRole.Client);
            if (name=="drop-run" || name=="sync-abort" || name=="kick-run") LobbySession.MarkInRun();
            ClearCounts();
            switch (name)
            {
                case "kick": case "kick-run":
                    if (client.HandleLine("KICK",1,out _)) throw new InvalidOperationException("KICK did not stop");
                    goto case "drop-lobby";
                case "drop-lobby": case "drop-run":
                    Invoke(typeof(NetNode),client,"CleanupClient");
                    Invoke(typeof(NetNode),client,"CleanupClient");
                    break;
                case "sync-abort": LobbySession.AbortClientWorldSync("lost graph"); break;
                case "menu": LobbySession.StopNetworkFromMenu(); break;
                case "quit":
                    fixture.GetField("levelId",All).SetValue(null,"Quit");
                    LobbySession.WrapQuitCallbackIfNeeded((dc.String)RuntimeHelpers.GetUninitializedObject(typeof(dc.String)),()=>{})();
                    break;
                case "pt3r": Invoke(lobby,null,"ExitRestart",client,1L,"loading","fixture"); break;
                case "failed-Steam":
                    ((Task)Invoke(typeof(NetNode),client,"ConnectWithRetrySteamBridgeAsync",CancellationToken.None)).GetAwaiter().GetResult();
                    break;
                case "TCP-refused":
                    typeof(NetNode).GetField("_useSteamTransport",All).SetValue(client,false);
                    var method=typeof(TcpClient).GetMethod("ConnectAsync",new[]{typeof(IPAddress),typeof(int),typeof(CancellationToken)});
                    Patch(method,nameof(Refused));
                    ((Task)Invoke(typeof(NetNode),client,"ConnectWithRetryAsync",CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(25)).GetAwaiter().GetResult();
                    break;
            }
            Fixture("Drain");
            for (int i=0;i<8;i++) MainThreadPump.ProcessMainThreadQueue();
            ResetTitle();
            Console.WriteLine($"{name}: role={LobbySession.CurrentRole} bothRefsCleared={ModEntry._net==null && LobbySession.NetRef==null} releaseCalls={releases} ownedTeardowns={releasesWithOwner} titleRequests={titleRequests}");
            if (releases != 1 || releasesWithOwner != 1 || LobbySession.NetRef != null || ModEntry._net != null || LobbySession.CurrentRole != NetRole.None)
                throw new InvalidOperationException(name+" release failed");
        }
        Console.WriteLine($"TCP refusals before failure was delivered: {connectCalls}");
    }

    static void CheckRecovery(string name)
    {
        if (LobbySession.NetRef != null) LobbySession.StopNetworkFromMenu();
        ResetTitle();
        Fixture("Play",name,true,false);
        Fixture("Play",name,false,false);
        var host=Start(NetRole.Host);
        int hostWrites=Save();
        bool hostMode=LobbySession.TryGetAuthoritativePendingNewGameLaunch(out _,out _);
        LobbySession.StopNetworkFromMenu();
        var client=Start(NetRole.Client);
        int clientWrites=Save();
        bool clientMode=LobbySession.TryGetAuthoritativePendingNewGameLaunch(out _,out _);
        int failed=(int)fixture.GetField("failures",All).GetValue(null);
        Console.WriteLine($"After explicit title recovery: path={name} freshHost={host!=client && !host.IsAlive} rehostWrites={hostWrites} hostPendingMode={hostMode} newClientAlive={client.IsAlive} rejoinWrites={clientWrites} clientPendingMode={clientMode} soloFailures={failed}");
        if (hostWrites!=1 || hostMode || !client.IsAlive || clientWrites!=0 || clientMode || failed!=0)
            throw new InvalidOperationException("Recovery control failed");
    }

    static int progressCalls, dataWrites, deathsApplied;
    static bool Progress() { progressCalls++; return false; }
    static bool CustomWrite(ref bool __result) { dataWrites++; __result=true; return false; }
    static bool Death() { deathsApplied++; return false; }
    static void QueueUserChanges(NetNode node)
    {
        node.HandleLine("RUNEPROG|LadderKey",1,out _);
        node.HandleLine("CGDATA|e30=",1,out _);
        GameDataSync.TriggerRemoteDeath();
    }

    static void QueuedApplications()
    {
        Patch(typeof(CoopAdvancedHardening).GetMethod("ApplyPendingPermanentProgress",All),nameof(Progress));
        Patch(lobby.GetMethod("TryWriteLocalCustomGameDataJson",All),nameof(CustomWrite));
        Patch(typeof(GameDataSync).GetMethod("ApplyRemoteDeath",All),nameof(Death));
        var client=Start(NetRole.Client);
        QueueUserChanges(client);
        Fixture("Drain");
        Require((progressCalls,dataWrites,deathsApplied)==(1,1,1), "live client applied each queued change");
        QueueUserChanges(client);
        var next=Start(NetRole.Client);
        // A newly selected host or client can already have its own pending file.
        LobbySession._pendingRemoteCustomGameDataJson="replacement";
        Fixture("Drain");
        Require(next.IsAlive && (progressCalls,dataWrites,deathsApplied)==(1,1,1),
            $"retired client callback totals progress={progressCalls} customWrites={dataWrites} deaths={deathsApplied}");
    }

    static void Watermark()
    {
        Start(NetRole.Client);
        Fixture("Deliver",Guid.NewGuid(),2,false);
        LobbySession.MarkInRun();
        LobbySession.NotifyRemoteDisconnected(NetRole.Client);
        ResetTitle();
        int retired=LobbySession._consumedRemoteSeedSequence;
        Start(NetRole.Client);
        var fresh=Guid.NewGuid();
        Fixture("Deliver",fresh,1,false);
        LobbySession.MarkInRun();
        Fixture("Deliver",fresh,2,true);
        Require(retired==0 && LobbySession.HasPendingRemoteBossRushLaunch(),
            $"after retirement watermark={retired} new session sequence 2 pending={LobbySession.HasPendingRemoteBossRushLaunch()}");
    }

    static HlFunc<dc.libs.Process> deferredFactory;
    static int nativeTransitions, gameFactories, titleFactories;
    static void NativeTransition(HlFunc<dc.libs.Process> next)
    {
        Hook_Main.orig_transition orig=(_,_,make,_,_,_)=>{ nativeTransitions++; deferredFactory=make; };
        var hook=lobby.GetMethod("OnClientLaunchTransition",All)?.CreateDelegate<Hook_Main.hook_transition>();
        if (hook==null) orig(null,null,next,default,null,null);
        else hook(orig,null,null,next,default,null,null);
    }
    static void BootClass(ref dc._Boot __result) => __result=Blank<dc._Boot>();
    static bool BootInstance(ref Boot __result) { __result=Blank<Boot>(); return false; }
    static bool NativeReturn()
    {
        titleRequests++;
        NativeTransition(()=>{ titleFactories++; ResetTitle(); return null; });
        return false;
    }
    static void DeferredLoad(bool duringCreation)
    {
        var old=Start(NetRole.Client);
        LobbySession._clientLaunchPhase=LobbySession.ClientLaunchPhase.Starting;
        HlAction oldTitleCallback=null;
        Hook_TitleScreen.orig_close close=(_,after)=>oldTitleCallback=after;
        var titleHook=lobby.GetMethod("OnClientTitleClose",All)?.CreateDelegate<Hook_TitleScreen.hook_close>();
        int starts=0;
        HlAction launch=()=>starts++;
        if (titleHook==null) close(null,launch); else titleHook(close,null,launch);
        hooks.Patch(typeof(Boot).GetMethod("get_Class",All),postfix:new HarmonyMethod(typeof(SessionExitRaces),nameof(BootClass)));
        Patch(typeof(dc._Boot).GetMethod("get_ME",All),nameof(BootInstance));
        Patch(typeof(Boot).GetMethod("returnToMainMenu",All),nameof(NativeReturn));
        int saves=-1;
        LobbySession.OnMainLaunchGame((_,_,_,_)=>NativeTransition(()=>{
            gameFactories++;
            if (duringCreation)
            {
                Invoke(typeof(NetNode),old,"CleanupClient");
                Fixture("Drain");
                saves=Save();
            }
            return null;
        }),
            null,Blank<LaunchMode.NewGame>(),false,0.8);
        var nativeWork=deferredFactory;
        if (duringCreation)
        {
            nativeWork();
            Fixture("Drain");
            if (deferredFactory!=nativeWork) deferredFactory();
        }
        else
        {
            Invoke(typeof(NetNode),old,"CleanupClient");
            Fixture("Drain");
            saves=Save();
            nativeWork();
        }
        oldTitleCallback(); // May run after the title callback or after an immediate new lobby.
        Require(titleRequests==1 && nativeTransitions==(duringCreation ? 2 : 1) && titleFactories==1 && gameFactories==(duringCreation ? 1 : 0) &&
            starts==0 && saves==0 && Save()==1,
            $"deferred native transitions={nativeTransitions} titleFactories={titleFactories} gameFactories={gameFactories} staleStarts={starts} savesBeforeTitle={saves}");
    }

    static string doorExchange => Environment.GetEnvironmentVariable("TC_TEST_DOOR");
    static void Publish(string name,string data)
    {
        string dest=Path.Combine(doorExchange,name);
        File.WriteAllText(dest+".part",data);
        File.Move(dest+".part",dest);
    }
    static string ReadPeer(string name)
    {
        var file=Path.Combine(doorExchange,name);
        // The rename of a new file can still hold it for a moment.
        string text=null;
        if (!SpinWait.SpinUntil(()=>{
            try { text=File.Exists(file) ? File.ReadAllText(file) : null; }
            catch (IOException) { }
            return text!=null;
        },TimeSpan.FromSeconds(45))) throw new TimeoutException(name);
        return text;
    }
    static string receipt, commitLine, execLine, exitLine;
    static int receiptCount, exitCount, chosenSeed, nativeDoors;
    static int doorReady, flushedDoorReceipts;
    static void ObserveReady(RunLevelReady ready)
    {
        if (ready.Sequence == 2) doorReady++;
    }
    static void ObserveQueued(RunLaunchQueued queued, bool flush)
    {
        if (queued.Sequence == 2 && flush) flushedDoorReceipts++;
    }
    static Entity lookupDoor;
    static int oldDoors;
    const string PriorDestination = "Ossuary";
    static dc.String priorDestination;
    static bool ReadPriorDestination(ref dc.String __result) { __result=priorDestination; return false; }
    static bool ReadPriorLength(dc.String __instance,ref int __result)
    {
        if (!ReferenceEquals(__instance,priorDestination)) return true;
        __result=PriorDestination.Length;
        return false;
    }
    static bool RecordWire(string line,ref Task __result)
    {
        line=line.TrimEnd();
        if (line.StartsWith("RUNQUEUED|")) {receipt=line; receiptCount++;}
        if (line.StartsWith("RUNCOMMIT|")) commitLine=line;
        if (line.StartsWith("RUNEXEC|")) execLine=line;
        if (line.StartsWith("EXITCOMMIT|")) {exitLine=line; exitCount++;}
        __result=Task.CompletedTask;
        return false;
    }
    static bool LocateDoor(ref Entity __result) {__result=lookupDoor; return false;}
    static bool EnterDoor()
    {
        if (lookupDoor?.GetType()==typeof(dc.en.inter.Exit)) {oldDoors++; return false;}
        GameDataSync.user_hook_new_game((_,seed,_,_,_,_)=>{nativeDoors++; chosenSeed=seed;},
            Blank<User>(),41,null,false,false,Blank<LaunchMode.NewGame>());
        return false;
    }
    static void BossDoor(bool host,bool returning,bool beforeHero)
    {
        var exits=Blank<LevelExitSync>();
        typeof(LevelExitSync).GetField("_log",All).SetValue(exits,Serilog.Log.Logger);
        var hero=Blank<Hero>();
        var level=Blank<Level>();
        var testDoor=Blank<BossRushDoor>();
        // These commits arrive at a plain door before any scene or selector is open.
        mapGame=Blank<Game>();
        Patch(typeof(Level).GetMethod("get_game",All),nameof(ReadGame));
        Patch(typeof(Game).GetMethod("get_curCine",All),nameof(Skip));
        Patch(typeof(BossRushDoor).GetMethod("get_isCustomBossRushUIOpen",All),nameof(Skip));
        Patch(typeof(NetNode).GetMethod("SendLineSafe",All),nameof(RecordWire));
        Patch(typeof(NetNode).GetMethod("PublishHostWorldLocked",All),nameof(RecordWire));
        Patch(lobby.GetMethod("StartHostRunLaunchBeacon",All),nameof(Skip));
        Patch(typeof(LevelExitSync).GetMethod("FindExitTargetByCoordinates",All),nameof(LocateDoor));
        Patch(typeof(LevelExitSync).GetMethod("InvokeExitTargetActivate",All),nameof(EnterDoor));
        Patch(typeof(ModEntry).GetMethod("PrepareRemoteKingsForLevelTransition",All),nameof(Skip));
        foreach (var name in new[]{"SendHeroSkin","SendHeroHeadSkin","SendSerializerSync","CaptureOriginalUserData","SendBossRune"})
            Patch(typeof(GameDataSync).GetMethod(name,All),nameof(Skip));
        if (returning)
        {
            var old=Start(NetRole.Client);
            Fixture("Deliver",Guid.NewGuid(),2,false);
            LobbySession.MarkInRun();
            lookupDoor=Blank<dc.en.inter.Exit>();
            priorDestination=Blank<dc.String>();
            Patch(typeof(dc.en.inter.Exit).GetMethod("get_destLevel",All),nameof(ReadPriorDestination));
            Patch(typeof(dc.String).GetMethod("get_length",All),nameof(ReadPriorLength));
            old.HandleLine("EXITCOMMIT|8|0|0||"+PriorDestination,1,out _);
            Invoke(typeof(LevelExitSync),exits,"ConsumeExitTransitionCommits",old,hero,level);
            Require(oldDoors==1,"prior session applied EXITCOMMIT 8 before rejoin");
            LobbySession.NotifyRemoteDisconnected(NetRole.Client);
            ResetTitle();
        }
        lookupDoor=testDoor;
        var node=Start(host ? NetRole.Host : NetRole.Client);
        Patch(typeof(NetNode).GetMethod("SendRunLevelReady",All),nameof(ObserveReady));
        Patch(typeof(NetNode).GetMethod("SendRunLaunchQueued",All),nameof(ObserveQueued));
        typeof(NetNode).GetField("_hasRemote",All).SetValue(node,true);
        typeof(NetNode).GetField("_connectedClientCount",All).SetValue(node,1);
        if (host)
        {
            LobbySession.RegisterHostRunSeed(404,RunLaunchDescriptor.NewGameKind,"fixture");
            LobbySession.CommitHostRunLaunchFromHook(404,1,RunLaunchDescriptor.NewGameKind);
            var ordinary=commitLine+"\n"+execLine;
            LobbySession.MarkRunLaunchLoading(1,"fixture");
            LobbySession.MarkInRun();
            Require(LobbySession.PrecommitHostBossRushRunSeed("door",0,0,out int seed,out int seq) &&
                commitLine!=null && execLine!=null, "host sent executable Boss Rush descriptor");
            bool early=exits.TryBeginCoordinatedTransition(node,testDoor,hero);
            Publish("launch",ordinary+"\n"+commitLine+"\n"+execLine);
            var queued=ReadPeer("queued");
            if (queued!="none") node.HandleLine(queued,2,out _);
            bool admitted=exits.TryBeginCoordinatedTransition(node,testDoor,hero);
            if (admitted) Invoke(typeof(LevelExitSync),exits,"TriggerExitTransition",testDoor,hero,null);
            Publish("exit",exitLine ?? "none");
            Require(!early && admitted && exitCount==1 && nativeDoors==1 && seq==2 && seed==chosenSeed,
                $"host beforeReceipt={early} committed={admitted} EXITCOMMIT={exitCount} nativeDoors={nativeDoors} seed={chosenSeed} expected={seed}");
            Require(doorReady==0,"host announced no door RUNREADY before the new hero");
            LobbySession.MarkInRun();
            Require(doorReady==1,"host announced door RUNREADY for sequence 2 after the new hero");
            return;
        }
        var lines=ReadPeer("launch").Split('\n');
        node.HandleLine(lines[0],1,out _); node.HandleLine(lines[1],1,out _);
        if (!beforeHero) LobbySession.MarkInRun();
        node.HandleLine(lines[2],1,out _); node.HandleLine(lines[3],1,out _);
        if (beforeHero) LobbySession.MarkInRun();
        node.HandleLine(lines[3],1,out _); // repeated execute for the same identity
        bool independent=exits.TryBeginCoordinatedTransition(node,testDoor,hero);
        Require(doorReady==0 && flushedDoorReceipts==0 && LobbySession.HasPendingRemoteBossRushLaunch(),
            "old hero and repeated execute reserve the door seed without flushing RUNQUEUED or announcing door RUNREADY");
        Publish("queued",receipt ?? "none");
        var decision=ReadPeer("exit");
        var descriptor=RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        if (decision!="none")
        {
            for (int i=0;i<2;i++)
            {
                node.HandleLine(decision,1,out _);
                Invoke(typeof(LevelExitSync),exits,"ConsumeExitTransitionCommits",node,hero,level);
            }
        }
        Require(!independent && receiptCount==1 && nativeDoors==1 && chosenSeed==descriptor.RunSeed,
            $"client returning={returning} independent={independent} RUNQUEUED={receiptCount} duplicateCommitNativeDoors={nativeDoors} seed={chosenSeed} expected={descriptor.RunSeed}");
        LobbySession.MarkInRun();
        Require(doorReady==1 && !LobbySession.HasPendingRemoteBossRushLaunch(),
            "client announced door RUNREADY for sequence 2 after consuming the seed and entering the new hero");
    }

    // Session fix 3 replays. The real part 19 capability and stamped-ID handlers are installed.
    static readonly System.Threading.Channels.Channel<byte[]> lanWire=System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
    static int lanReads, baselineAcks, remoteConnected, worldAborts, worldRequests;
    static bool ReadLanWire(Memory<byte> buffer,CancellationToken cancellationToken,ref ValueTask<int> __result)
    {
        Interlocked.Increment(ref lanReads);
        __result=ReadLanFrame(buffer,cancellationToken);
        return false;
    }
    static async ValueTask<int> ReadLanFrame(Memory<byte> buffer,CancellationToken token)
    {
        var data=await lanWire.Reader.ReadAsync(token).ConfigureAwait(false);
        data.AsMemory().CopyTo(buffer);
        return data.Length;
    }
    static void FrameLan(string line)
    {
        int prior=Volatile.Read(ref lanReads);
        lanWire.Writer.TryWrite(System.Text.Encoding.UTF8.GetBytes(line.TrimEnd()+"\n"));
        // The receiver asks for the next chunk only after it dispatched this line.
        if (!SpinWait.SpinUntil(()=>Volatile.Read(ref lanReads)>prior,5000)) throw new TimeoutException("receiver did not frame "+line);
    }
    static bool WriteToHost(string line,ref Task __result)
    {
        if (line.StartsWith("RESTART|ack|",StringComparison.Ordinal)) baselineAcks++;
        if (line.StartsWith("CSFJGET|",StringComparison.Ordinal)) worldRequests++;
        __result=Task.CompletedTask;
        return false;
    }
    static bool RemoteConnected() { remoteConnected++; return false; }
    static void CountWorldAbort() { worldAborts++; }
    static void BlankGameClass(ref dc.pr._Game __result) => __result=Blank<dc.pr._Game>();
    static void InstallJoinCodec()
    {
        var part=typeof(CoopSyncFixes);
        var assembly=part.Assembly;
        using var reader=new StreamReader(assembly.GetManifestResourceStream("TwinCells.PatchMethods.tsv"));
        var layout=Invoke(assembly.GetType("TwinCells.Platform.PatchCounterLayout"),null,"Parse",(object)reader.ReadToEnd().Split('\n'));
        Invoke(assembly.GetType("TwinCells.Platform.PatchCounters"),null,"Configure",layout,false);
        Invoke(assembly.GetType("TwinCells.Platform.HookHub"),null,"Begin",Enum.Parse(assembly.GetType("TwinCells.Platform.ModuleId"),"SyncFixes"));
        Invoke(part,null,"InitializeJoinProtocol",new Harmony("local.deadcells.syncfixes.1"));
    }
    static string StampedId(bool late,Guid session,int id=2)
    {
        var json="{\"v\":1,\"nonce\":\""+Guid.NewGuid()+"\",\"late\":"+(late?"true":"false")+",\"session\":\""+session+"\",\"run\":33,\"seq\":1}";
        return $"ID|{id}|CSFJOIN1|"+Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));
    }

    static void UnassignableLanId()
    {
        var client=Start(NetRole.Client);
        typeof(NetNode).GetField("_useSteamTransport",All).SetValue(client,false);
        typeof(NetNode).GetField("_client",All).SetValue(client,Blank<TcpClient>());
        Patch(typeof(NetworkStream).GetMethod("ReadAsync",new[]{typeof(Memory<byte>),typeof(CancellationToken)}),nameof(ReadLanWire));
        Patch(typeof(NetNode).GetMethod("SendLineToStreamSafe",All),nameof(WriteToHost));
        Patch(lobby.GetMethod("NotifyRemoteConnected",All),nameof(RemoteConnected));
        ObserveFailurePopup();
        InstallJoinCodec();
        using var lifetime=new CancellationTokenSource();
        ClearCounts();
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var loop=(Task)Invoke(typeof(NetNode),client,"RecvLoop",Blank<NetworkStream>(),lifetime.Token,1,null);
        if (!SpinWait.SpinUntil(()=>Volatile.Read(ref lanReads)>0,2000)) throw new TimeoutException("receive loop did not start");
        FrameLan(NetNode.BuildWelcomeLine());
        FrameLan(RestartWire.Baseline(0,0,0));
        long baselineMs=timer.ElapsedMilliseconds;
        // A host slot outside the two-player range never completes admission, on either thread.
        FrameLan(StampedId(false,Guid.NewGuid(),9));
        while (!loop.IsCompleted && timer.ElapsedMilliseconds<12000)
        {
            MainThreadPump.ProcessNetworkFrame();
            MainThreadPump.ProcessMainThreadQueue();
            Thread.Sleep(10);
        }
        for (int i=0;i<8;i++) { MainThreadPump.ProcessNetworkFrame(); MainThreadPump.ProcessMainThreadQueue(); }
        Fixture("Drain");
        Console.WriteLine($"LAN join with unassignable ID 9: baselineMs={baselineMs} closedMs={timer.ElapsedMilliseconds} id={client.id} role={LobbySession.CurrentRole} receiveOpen={!loop.IsCompleted} connected={remoteConnected} failurePopups={popups} ownedTeardowns={releasesWithOwner}");
        bool ok=loop.IsCompleted && client.id==0 && LobbySession.NetRef==null && remoteConnected==0 && popups==1 && releasesWithOwner==1 &&
            timer.ElapsedMilliseconds-baselineMs>=7900;
        lifetime.Cancel();
        Require(ok,"an unassignable guest ID kept the 8 s admission timeout");
    }

    static void StalledLanJoin()
    {
        var client=Start(NetRole.Client);
        typeof(NetNode).GetField("_useSteamTransport",All).SetValue(client,false);
        typeof(NetNode).GetField("_client",All).SetValue(client,Blank<TcpClient>());
        Patch(typeof(NetworkStream).GetMethod("ReadAsync",new[]{typeof(Memory<byte>),typeof(CancellationToken)}),nameof(ReadLanWire));
        Patch(typeof(NetNode).GetMethod("SendLineToStreamSafe",All),nameof(WriteToHost));
        Patch(lobby.GetMethod("NotifyRemoteConnected",All),nameof(RemoteConnected));
        ObserveFailurePopup();
        InstallJoinCodec();
        using var lifetime=new CancellationTokenSource();
        ClearCounts();
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var loop=(Task)Invoke(typeof(NetNode),client,"RecvLoop",Blank<NetworkStream>(),lifetime.Token,1,null);
        if (!SpinWait.SpinUntil(()=>Volatile.Read(ref lanReads)>0,2000)) throw new TimeoutException("receive loop did not start");
        // The host answers at once. The game thread applies none of these lines yet.
        FrameLan(NetNode.BuildWelcomeLine());
        FrameLan(RestartWire.Baseline(0,0,0));
        long baselineMs=timer.ElapsedMilliseconds;
        FrameLan(StampedId(false,Guid.NewGuid()));
        long idMs=timer.ElapsedMilliseconds;
        // A level load or hitch outlasts the 8 s window that starts at the baseline.
        Thread.Sleep(9300);
        for (int i=0;i<8;i++)
        {
            MainThreadPump.ProcessNetworkFrame();
            MainThreadPump.ProcessMainThreadQueue();
            Thread.Sleep(10);
        }
        Fixture("Drain");
        Console.WriteLine($"LAN join, game thread stalled: baselineMs={baselineMs} idFramedMs={idMs} appliedMs={timer.ElapsedMilliseconds} ACK={baselineAcks} id={client.id} role={LobbySession.CurrentRole} owner={ReferenceEquals(client,LobbySession.NetRef)} receiveOpen={!loop.IsCompleted} connected={remoteConnected} failurePopups={popups} ownedTeardowns={releasesWithOwner}");
        bool ok=baselineAcks==1 && client.id==2 && LobbySession.CurrentRole==NetRole.Client && ReferenceEquals(client,LobbySession.NetRef) &&
            !loop.IsCompleted && remoteConnected==1 && popups==0 && releasesWithOwner==0;
        lifetime.Cancel();
        loop.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Require(ok,"received WELCOME, baseline and guest ID survived a 9.3 s game-thread stall");
    }

    static void ObserveJoinCompletion(Exception __exception)
    {
        joinCompletions++;
        completionError = __exception;
    }
    static bool RecordInfo(string __0) { menuText.Add(__0); return false; }
    static bool RecordMenu() { errorMenus++; return false; }

    static void InviteWhilePreviousHostLeaves(bool drops, bool failed = false)
    {
        var previous=Start(NetRole.Client); // the player is still in the previous lobby
        ObserveFailurePopup();
        typeof(ModEntry).GetField("_ready",All).SetValue(ModEntry.Instance,true);
        Patch(lobby.GetMethod("PrepareSteamJoinConnectionUiOnly",All),nameof(Skip));
        Patch(lobby.GetMethod("ApplySteamPersonaUsername",All),nameof(Skip));
        Patch(typeof(_ConnectionUI).GetMethod("ShouldAutoHideConnectionUI",All),nameof(Skip));
        Patch(typeof(ConnectionUI).GetMethod("NotifyConnectionsChanged",All),nameof(Skip));
        Patch(typeof(SteamConnect).GetMethod("TryResolveJoinEndpointFromLobbyId",All),nameof(ResolveInvite));
        Patch(lobby.GetMethod("StartNetwork",All),nameof(MockJoinStart));
        Patch(lobby.GetMethod("ApplySteamJoinResult",All),nameof(ApplyingInvite));
        if (failed)
        {
            failLookup = true;
            hooks.Patch(lobby.GetMethod("FinishSteamJoin",All), finalizer:
                new HarmonyMethod(typeof(SessionExitRaces).GetMethod(nameof(ObserveJoinCompletion),All)));
            Patch(typeof(TitleScreen).GetMethod("clearMenu",All),nameof(Skip));
            foreach (var name in new[] { "UiBegin", "UiButton", "RemoveMenuItems", "SetIsMainMenu", "GetIsMainMenu" })
                Patch(lobby.GetMethod(name,All),nameof(Skip));
            Patch(lobby.GetMethod("UiInfo",All),nameof(RecordInfo));
            Patch(lobby.GetMethod("UiCommit",All),nameof(RecordMenu));
        }
        LobbySession.HandleSteamOverlayJoinRequest(101);
        if (!resolving.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("No invite request");
        ClearCounts();
        if (drops)
        {
            // The previous host disconnects while Steam resolves the selected lobby.
            Invoke(typeof(NetNode),previous,"CleanupClient");
            Fixture("Drain");
        }
        allowResolve.Set();
        if (!resolved.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("No invite resolution");
        PumpUntil(()=>oldReplies==1);
        for (int i=0;i<8;i++) MainThreadPump.ProcessMainThreadQueue();
        var selected=LobbySession.NetRef;
        if (failed)
        {
            Console.WriteLine($"Failed Steam lookup: replies={oldReplies} completions={joinCompletions} starts={joinStarts} menus={errorMenus} text=[{string.Join(" / ",menuText)}] exception={completionError?.GetType().Name ?? "none"}");
            Require(oldReplies==1 && joinCompletions==1 && completionError==null && joinStarts==0 && selected==null &&
                popups==0 && errorMenus==1 && menuText.Contains("Steam join failed") &&
                menuText.Contains("Could not open this lobby. Check Steam and try again."), "failure message committed to the menu once after the old host left");
            return;
        }
        Console.WriteLine($"Selected Steam invite, previous host {(drops?"left":"stayed")} during lookup: previousCurrent={ReferenceEquals(previous,selected)} clientStartRequests={joinStarts} destination={joinDestination} role={LobbySession.CurrentRole} transport={LobbySession._menuTransport} ownedTeardowns={releasesWithOwner} failurePopups={popups}");
        Require(joinStarts==1 && joinDestination==121 && selected!=null && !ReferenceEquals(selected,previous) && selected.IsAlive &&
            LobbySession.CurrentRole==NetRole.Client && releasesWithOwner==1 && popups==0, "selected Steam lobby opened once after the previous node retired");
    }

    static void TransferExpiresDuringRestart(bool expiryFirst)
    {
        var client=Start(NetRole.Client);
        typeof(NetNode).GetField("_useSteamTransport",All).SetValue(client,false);
        typeof(NetNode).GetField("_client",All).SetValue(client,Blank<TcpClient>());
        Patch(typeof(NetNode).GetMethod("SendLineToStreamSafe",All),nameof(WriteToHost));
        Patch(typeof(NetNode).GetMethod("SendLineSafe",All),nameof(WriteToHost));
        Patch(lobby.GetMethod("NotifyRemoteConnected",All),nameof(RemoteConnected));
        var part=typeof(CoopSyncFixes);
        InstallJoinCodec();
        void Frame(string line)
        {
            using var stream=new MemoryStream(System.Text.Encoding.UTF8.GetBytes(line.TrimEnd()+"\n"));
            ((Task)Invoke(typeof(NetNode),client,"ReadIncomingLinesLoop",stream,1,null,CancellationToken.None)).GetAwaiter().GetResult();
            for (int i=0;i<6;i++) { MainThreadPump.ProcessNetworkFrame(); MainThreadPump.ProcessMainThreadQueue(); }
        }
        Frame(NetNode.BuildWelcomeLine());
        Frame(RestartWire.Baseline(0,0,0));
        var session=Guid.NewGuid();
        Frame(StampedId(true,session));
        Require(client.id==2 && client.HasRemote,"host assigned the stamped late-join ID");
        // M2 BETA1 B1: plus the m2-sl5 CoopDifficulty and CoopMode fields (Normal = 2, Ordinary = 0).
        var descriptor=new RunLaunchDescriptor(session,33,1,BuildInfo.NetworkProtocolVersion,17,RunLaunchDescriptor.NewGameKind,"PrisonStart",23.0,0,0,false,0,0,0,0,0,"","",0,"",2,0);
        Frame(RunLaunchWireCodec.BuildCommitLine(descriptor));
        Require(RunLaunchCoordinator.GetCurrentRemoteDescriptor()?.SessionId==session,"host RUNCOMMIT for the joined run accepted");
        LobbySession.MarkInRun();
        object[] pending={client,null};
        if (!(bool)Invoke(part,null,"PendingWorld",pending)) throw new InvalidOperationException("No late-join transfer");
        var world=pending[1];
        hooks.Patch(typeof(Game).GetMethod("get_Class",All),postfix:new HarmonyMethod(typeof(SessionExitRaces).GetMethod(nameof(BlankGameClass),All)));
        Patch(typeof(dc.pr._Game).GetMethod("get_ME",All),nameof(Skip));
        // The transfer for the departing world reaches its 120 s deadline on the next frame.
        world.GetType().GetField("Started",All).SetValue(world,Environment.TickCount64-121000);
        world.GetType().GetField("NextRequest",All).SetValue(world,Environment.TickCount64+10000);
        foreach (var name in new[]{"RefreshPlayerColors","ObserveCommittedSecretRoot","TickNativeRoutes","TickWireNotices","EnsureClientActivation","TickHostJoinLeases","TickNativeTransitionGates","TickClientRoute"})
            Patch(part.GetMethod(name,All),nameof(Skip));
        var logger=part.GetField("Log",All);
        if (logger!=null) logger.SetValue(null,Serilog.Log.Logger);
        hooks.Patch(lobby.GetMethod("AbortClientWorldSync",All),new HarmonyMethod(typeof(SessionExitRaces).GetMethod(nameof(CountWorldAbort),All)));
        var module=(CoopSyncFixes)RuntimeHelpers.GetUninitializedObject(part);
        ClearCounts();
        if (expiryFirst) module.OnFrameUpdate(0.016); // Ordinary exit queued; BEGIN arrives before its callback runs.
        Frame("RESTART|begin|1|77|0|0");
        Require(client.RestartPending,"host restart begin pending");
        for (int i=0;i<6;i++) { module.OnFrameUpdate(0.016); MainThreadPump.ProcessMainThreadQueue(); }
        bool rejected=CoopSyncFixes.RejectedConnections.TryGetValue(client,out _);
        int pendingAborts=worldAborts;
        Frame("LSEED|PrisonStart|1|41|1");
        Frame("LGRAPH|R|1|1|{\"LevelId\":\"PrisonStart\",\"Seq\":1,\"PostGraphRandSeed\":41,\"Nodes\":[{\"Uid\":\"root\",\"RType\":\"start\"}]}");
        var machine=client.Restart;
        long now=Environment.TickCount64;
        bool committed=GameDataSync.TryClaimRestart(client,now,true) && machine.StartLoading(1,now) && machine.RecordSeed(1,1,now) &&
            machine.RecordGraph(1,1,now) && machine.TryCommit(1,true,now);
        Require(committed,"PT3R committed the host seed and graph");
        client.ClearRestartPending();
        Frame("EXITCOMMIT|5|0|0|PrisonStart|");
        client.TryConsumeExitTransitionCommits(out var doors);
        int accepted=doors?.Count ?? 0;
        for (int i=0;i<5;i++) { module.OnFrameUpdate(0.016); MainThreadPump.ProcessMainThreadQueue(); }
        Fixture("Drain");
        Console.WriteLine($"Late-join transfer expired during PT3R: rejected={rejected} abortsInSixPendingFrames={pendingAborts} committed={committed} nextC1Doors={accepted} abortsInFiveCommittedFrames={worldAborts-pendingAborts} worldRequests={worldRequests} role={LobbySession.CurrentRole} owner={ReferenceEquals(client,LobbySession.NetRef)} titleRequests={titleRequests} ownedTeardowns={releasesWithOwner}");
        Require(!rejected && pendingAborts==1 && accepted==1 && worldAborts==1 && LobbySession.CurrentRole==NetRole.Client &&
            ReferenceEquals(client,LobbySession.NetRef) && titleRequests==0 && releasesWithOwner==0,
            "expired transfer aborted once and the next world accepted the host's C1 door");
    }

    public static void Run(string path,string which)
    {
        scratch=path;
        Fixture("Install");
        fixture.GetField("folder",All).SetValue(null,path);
        if (typeof(ModEntry).GetMethod("ReleaseSessionOwner",All) is { } release)
            Patch(release,nameof(CountRelease));
        if (which!="firstload-deferred" && which!="firstload-creating") Patch(lobby.GetMethod("ForceExitToMainMenu",All),nameof(Title));
        switch (which)
        {
            case "tcp": FailedTcpJoin(); break;
            case "tcp-handshake": case "tcp-complete": SilentHandshake(which=="tcp-complete"); break;
            case "firstload": DropDuringLaunch(); break;
            case "firstload-deferred": case "firstload-creating": DeferredLoad(which=="firstload-creating"); break;
            case "pt3r": RestartLoading(); break;
            case "latejoin": LateJoinAbort(); break;
            case "latejoin-spawn": LateJoinAbort(true); break;
            case "abort-lobby": case "abort-loading": AbortOutsideRun(which=="abort-loading"); break;
            case "abort-run": AbortInRun(); break;
            case "solo-continue": case "solo-continue-ru": case "solo-continue-pair": SoloContinue(which); break;
            case "solo-continue-invite": case "abort-invite": LeaveForInvite(which=="abort-invite"); break;
            case "rune": QueuedBossRune(false); break;
            case "rune-title": QueuedBossRune(true); break;
            case "rune-rejoin": RuneAfterRejoin(); break;
            case "countdown-wrapper": CountdownWrapper(); return;
            case "queued": QueuedApplications(); break;
            case "watermark": Watermark(); break;
            case "boss-host": case "boss-fresh": case "boss-return": case "boss-before-hero":
                BossDoor(which=="boss-host",which=="boss-return",which=="boss-before-hero"); return;
            case "steam": OverlayCompletion(false); break;
            case "invites": OverlayCompletion(true); break;
            case "host": HostPeerLeft(); break;
            case "counts": CountsByPath(); break;
            // Each of these sessions stays open; the exit recovery control does not apply.
            case "lan-stalled-id": StalledLanJoin(); return;
            case "lan-bad-id": UnassignableLanId(); return;
            case "steam-drop": case "steam-stays": case "steam-drop-fail":
                InviteWhilePreviousHostLeaves(which!="steam-stays",which=="steam-drop-fail"); return;
            case "transfer-pt3r": case "transfer-before-begin": TransferExpiresDuringRestart(which=="transfer-before-begin"); return;
            case "quit":
                Start(NetRole.Client);
                fixture.GetField("levelId",All).SetValue(null,"Quit");
                ClearCounts();
                LobbySession.WrapQuitCallbackIfNeeded((dc.String)RuntimeHelpers.GetUninitializedObject(typeof(dc.String)),()=>{})();
                ModEntry.ShutdownMultiplayerForProcessExit("fixture");
                Counts("Wrapped quit plus process exit");
                Require(releasesWithOwner==1 && LobbySession.NetRef==null && ModEntry._net==null,
                    "quit callback and process exit retired one owner");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(which));
        }
        if (which!="host" && which!="counts") CheckRecovery(which);
    }
}
