using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using dc;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HarmonyLib;
using TwinCells.Restart;

public static partial class PairNativeFixture
{
    static int guestPauseLoads, hostPauseLoads, cancelWaits;
    static dc.en.Hero pauseReadyHero;
    public static bool PauseMode(ref LaunchMode __result) { __result = Blank<LaunchMode.NewGame>(); return false; }
    public static bool PauseLoad()
    {
        if (LobbySession.NetRef.IsHost) hostPauseLoads++; else guestPauseLoads++;
        return false;
    }
    public static bool PauseHero(dc.pr.Game __0, ref dc.en.Hero __1, ref bool __result)
    {
        __1 = pauseReadyHero;
        __result = __1 != null && !ReferenceEquals(__1._level.game, __0);
        return false;
    }
    static void NewPauseHero()
    {
        pauseReadyHero = Blank<dc.en.Hero>();
        pauseReadyHero._level = FixtureLevel(false);
        pauseReadyHero._level.game = Blank<dc.pr.Game>();
    }
    public static void ObserveCancelWait(string payload)
    {
        if (payload.StartsWith("RUNCANCEL|", StringComparison.Ordinal)) cancelWaits++;
    }

    // The two detached peers share a process. Save each coordinator's own state-machine instance
    // while the other peer is focused. Transport nodes, write queues and all frames stay live.
    static Action SaveLaunchCoordinator()
    {
        var saved = typeof(RunLaunchCoordinator).GetFields(All).Where(f => f.IsStatic && !f.IsInitOnly && !f.IsLiteral)
            .Select(f => (field: f, value: f.GetValue(null))).ToArray();
        return () => { foreach (var item in saved) item.field.SetValue(null, item.value); };
    }
    static void PauseDispatch(NetNode net, string line, int sender, object peer = null)
    {
        var result = (ValueTask)typeof(NetNode).GetMethod("DispatchTransportLine", All)
            .Invoke(net, new object[] { line, sender, peer });
        result.AsTask().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
    }
    static void AuditGuestPauseTcp() => GuestPause(false);
    static void AuditGuestPauseSteam() => GuestPause(true);
    static void AuditBlockedCancel() => GuestPause(false, true);
    static void AuditDoorCancelTcp() => GuestPause(false, realCancel: true);
    static void AuditDoorCancelSteam() => GuestPause(true, realCancel: true);

    static int CancelToastCount()
    {
        var queue = (IEnumerable)typeof(MultiplayerUI).GetField("PendingSystemMessages", All).GetValue(null);
        return queue.Cast<object>().Count(item =>
            (string)item.GetType().GetField("Text", All).GetValue(item) == "Host cancelled the co-op run launch.");
    }

    static void GuestPause(bool steam, bool hostCancelOnly = false, bool realCancel = false)
    {
        InstallRouteFixture();
        Hooks.Unpatch(typeof(MultiplayerUI).GetMethod(nameof(MultiplayerUI.PushSystemMessage)),
            HarmonyPatchType.Prefix, Hooks.Id);
        Stub(typeof(LobbySession), "IsConfirmedPauseRestart", nameof(FixtureTrue));
        Stub(typeof(ModEntry), "IsPreviousWorldLive", nameof(FixtureTrue));
        Stub(typeof(LobbySession), "Localize", nameof(ExitLocalize));
        Stub(typeof(ModEntry), "ResetClientSlots", nameof(Skip));
        Stub(typeof(ModEntry), "ResetDownedPlayersForRestart", nameof(Skip));
        Stub(typeof(User), "pickDeathItem", nameof(Skip));
        foreach (var method in new[] { "SendHeroSkin", "SendHeroHeadSkin", "CaptureOriginalUserData", "SendBossRune" })
            Stub(typeof(GameDataSync), method, nameof(Skip));
        Stub(typeof(GameDataSync), "BuildSameRunRestartLaunchMode", nameof(PauseMode));
        Stub(typeof(LobbySession), "RestartCurrentWorldWithLoading", nameof(PauseLoad));
        Stub(typeof(ModEntry), "TryGetRestartHero", nameof(PauseHero));
        Stub(typeof(NetNode), "WaitControlWrite", nameof(ObserveCancelWait));
        ResetRush();
        var host = new ExitPeer(true, false, false, "PrisonStart");
        var guest = new ExitPeer(false, false, false, "PrisonStart");
        SetRoute(host, "BossRush", false);
        SetRoute(guest, "BossRush", false);
        using var wire = new ExitWire(host, guest, steam, true);
        host.Refresh(); guest.Refresh();
        var peer = ((IDictionary)typeof(NetNode).GetField(steam ? "_steamClients" : "_clients", All).GetValue(host.Net))[2];
        ((System.Collections.Generic.HashSet<object>)typeof(NetNode).GetField("_worldReplayed", All).GetValue(host.Net)).Add(peer);
        Field(peer, "ReadyGeneration", 0L);
        Field(peer, "ReadyRunSequence", 1);
        var live = HostLiveRun(host);
        string Body(string frame) => frame.Substring(frame.IndexOf('|') + 1);
        var liveCommit = Body(wire.Read(true, "RUNCOMMIT"));
        var liveExec = Body(wire.Read(true, "RUNEXEC"));
        PressRoute(host);
        var doorCommit = Body(wire.Read(true, "RUNCOMMIT"));
        var doorExec = Body(wire.Read(true, "RUNEXEC"));
        host.Net.LastLiveWorld = host.Game;
        var writes = peer.GetType().GetField("WorldWrites", All).GetValue(peer);
        var tail = writes.GetType().GetField("Tail", All);
        ((Task)tail.GetValue(writes)).WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (hostCancelOnly)
        {
            host.Focus(); LaunchRole(NetRole.Host);
            tail.SetValue(writes, blocked.Task);
            try { LobbySession.ReleaseHostDoorLaunch("fixture_release"); }
            finally { blocked.SetResult(true); }
            var cancel = wire.Read(true, "RUNCANCEL");
            Console.WriteLine($"BLOCKED-CANCEL waits={cancelWaits} delivered={cancel.StartsWith("RUNCANCEL|")}");
            Check(cancelWaits == 0, "host returned with the reliable writer blocked; cancellation was delivered after release");
            return;
        }

        var restoreHost = SaveLaunchCoordinator();
        RunLaunchCoordinator.OnRoleChanged(NetRole.Host, NetRole.Client);
        guest.Focus(); LobbySession._role = NetRole.Client;
        guest.Net.LastLiveWorld = guest.Game;
        typeof(NetNode).GetMethod("NoteIncomingHandshakeLine", All).Invoke(guest.Net, new object[] {NetNode.BuildWelcomeLine().Trim()});
        PauseDispatch(guest.Net, RestartWire.Baseline(0,0,0), 1);
        LobbySession._inActualRun = false;
        RunLaunchWireCodec.TryDecodeCommit(liveCommit, out var descriptor, out _);
        RunLaunchWireCodec.TryDecodeExecute(liveExec, out var execute, out _);
        // M2 BETA1 B1: the m2-sl5 signature; no pair link, and the ordinary launch matches (as before the pair gate).
        Check(RunLaunchCoordinator.TryAcceptRemoteDescriptor(descriptor,null,true,out _,out _,out _) &&
              RunLaunchCoordinator.TryAcceptRemoteExecute(execute,out _) &&
              LobbySession.TryConsumeNextRemoteRunSeed(out var seed,out _,out _) && seed == 777, "guest loaded host seed 777");
        RunLaunchCoordinator.MarkLocalLoading(1, "fixture-live"); RunLaunchCoordinator.MarkLocalPlaying("PrisonStart");
        LobbySession._inActualRun = true;
        LobbySession.ReceiveRunLaunchCommitPayload(doorCommit);
        LobbySession.ReceiveRunLaunchExecutePayload(doorExec);
        Check(LobbySession.TryBeginLocalBossRushLoad(out _), "guest reserved host door before EXITCOMMIT");
        int notices = CancelToastCount();
        if (realCancel)
        {
            var pendingGuest = SaveLaunchCoordinator();
            restoreHost(); host.Focus(independentProcess: true); LobbySession._role = NetRole.Host;
            LobbySession.ReleaseHostDoorLaunch("boss rush launch sync timed out (waiting for friend to queue the same Boss Rush launch)");
            string cancelled = Body(wire.Read(true, "RUNCANCEL"));
            pendingGuest(); guest.Focus(independentProcess: true); LobbySession._role = NetRole.Client;
            LobbySession.ReceiveRunLaunchCancelPayload(cancelled);
            LobbySession.ReceiveRunLaunchCancelPayload(cancelled);
            Console.WriteLine($"CANCEL-HUD steam={steam} before={notices} after={CancelToastCount()}");
            Check(CancelToastCount() == notices + 1 && RunLaunchCoordinator.GetCurrentRemoteDescriptor()?.RunSeed == 777,
                "genuine host cancellation restores the run and queues its notice exactly once");
            return;
        }
        var mode = Blank<LaunchMode.NewGame>();
        int local = 0, picked = -1;
        LobbySession.OnMainLaunchGame((_,__,___,____) => GameDataSync.user_hook_new_game((u,s,t,c,m,g) =>
            { local++; picked=s; }, Blank<User>(),41,null,false,false,mode), Blank<Main>(),mode,null,null);
        Console.WriteLine($"GUEST-PAUSE steam={steam} localNewGame={local} localSeed={picked} reserved={LobbySession.HasPendingRemoteBossRushLaunch()}");
        Check(local == 0 && LobbySession.HasPendingRemoteBossRushLaunch(), "guest waits for host without entering its own newGame");
        var request = wire.Read(false, "RESTART");
        if (request.StartsWith("RESTART|ack|", StringComparison.Ordinal)) request = wire.Read(false, "RESTART");
        Check(request == "RESTART|pause|0|1", "request identifies the live generation and run");
        var restoreGuest = SaveLaunchCoordinator();
        // Switching the focused fixture process is not a network-owner replacement. Calling
        // the NetRef setter here would retire the other process's real, already-used inbox.
        restoreHost(); host.Focus(independentProcess: true); LaunchRole(NetRole.Host); LobbySession._role = NetRole.Host;
        PauseDispatch(host.Net, "RESTART|pause|1|1", 2, peer);
        PauseDispatch(host.Net, "RESTART|pause|0|2", 2, peer);
        MainThreadPump.ProcessNetworkFrame(); MainThreadPump.ProcessMainThreadQueue();
        Check(!host.Net.RestartPending && LobbySession.HasPrecommittedHostBossRushLaunch(), "stale requests leave the pending door alone");
        tail.SetValue(writes, blocked.Task);
        try
        {
            PauseDispatch(host.Net, request, 2, peer);
            PauseDispatch(host.Net, request, 2, peer);
            MainThreadPump.ProcessNetworkFrame(); MainThreadPump.ProcessMainThreadQueue();
            Console.WriteLine($"HOST-PAUSE generation={host.Net.HostLoadingGeneration} seed={host.Net.HostRestartRunSeed} waitCalls={cancelWaits}");
            Check(host.Net.HostLoadingGeneration == 1 && host.Net.HostRestartRunSeed == 777 && cancelWaits == 0,
                "one host restart began while its writer was blocked");
        }
        finally { blocked.SetResult(true); }
        var cancelFrame = wire.Read(true, "RUNCANCEL");
        var begin = wire.Read(true, "RESTART");
        Check(begin.StartsWith("RESTART|begin|1|777|"), "RUNCANCEL delivered before BEGIN for seed 777");
        void Advance(NetNode net) => typeof(LobbySession).GetMethod("AdvanceRestart",All).Invoke(null,new object[]{net});
        bool Complete(NetNode net) => (bool)typeof(LobbySession).GetMethod("TryCompleteRestart",All).Invoke(null,new object[]{net});
        Advance(host.Net);
        const string graph = "{\"LevelId\":\"PrisonStart\",\"Seq\":25,\"PostGraphRandSeed\":53,\"Nodes\":[{\"Uid\":\"root\",\"RType\":\"start\"}]}";
        host.Net.SendLevelSeed("PrisonStart",37); host.Net.SendLevelGraph("PrisonStart",graph,25,53);
        var levelSeed = wire.Read(true,"LSEED"); var levelGraph = wire.Read(true,"LGRAPH");
        NewPauseHero();
        Check(hostPauseLoads == 1 && Complete(host.Net), "host loaded and committed once");
        restoreGuest(); guest.Focus(independentProcess: true); LobbySession._role = NetRole.Client;
        LobbySession.ReceiveRunLaunchCancelPayload(Body(cancelFrame));
        Console.WriteLine($"RESTART-HUD steam={steam} before={notices} after={CancelToastCount()}");
        Check(RunLaunchCoordinator.GetCurrentRemoteDescriptor()?.RunSeed == 777, "guest restored displaced run");
        foreach (var frame in new[] {begin,levelSeed,levelGraph})
        {
            PauseDispatch(guest.Net,frame,1);
            Console.WriteLine($"PAUSE-RECEIVE {frame.TrimEnd()} phase={guest.Net.Restart.Phase} alive={guest.Net.IsAlive} owned={ReferenceEquals(guest.Net,LobbySession.NetRef)} closed={typeof(NetNode).GetField("_receiveClientClosed",All).GetValue(guest.Net)} rejects={typeof(NetNode).GetField("_restartRejects",All).GetValue(guest.Net)}");
        }
        guest.Entry.game = guest.Game; guest.Game.user = Blank<User>();
        pauseReadyHero=null; Advance(guest.Net); NewPauseHero();
        var restart = guest.Net.Restart;
        var now = Environment.TickCount64;
        bool gotSeed = restart.RecordSeed(1,1,now), gotGraph = restart.RecordGraph(1,25,now);
        bool committed = Complete(guest.Net);
        Console.WriteLine($"GUEST-END loads={guestPauseLoads} run={restart.RunSeed} pair={restart.SeedSequence}/{restart.GraphSequence} recorded={gotSeed}/{gotGraph} committed={committed} phase={restart.Phase} doors={host.Crossings+guest.Crossings} failure={restart.Failure}");
        Check(guestPauseLoads == 1 && restart.RunSeed == 777 && gotSeed && gotGraph &&
            committed && restart.Phase == RestartPhase.Committed && host.Crossings+guest.Crossings==0,
            "guest committed host seed 777, seed/graph 1/25, zero door entries");
        Check(CancelToastCount() == notices, "successful restart leaves the host-cancelled notice queue untouched");
    }
}
