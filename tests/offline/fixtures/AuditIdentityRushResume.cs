using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;

// A Boss Rush door commit raised from a live run, then cancelled or released before its native load.
// Real coordinator, LevelExitSync, NetNode caches and User.newGame/Main.launchGame hooks; route markers replace
// only the restart branch bodies and the native world preparation.
public static partial class PairNativeFixture
{
    const string LiveKind = "dc.LaunchMode+NewGame";
    static bool restartProbe, fixtureInRun;
    static int deathRestartSeed;
    public static bool SameRunRestart() => throw new RestartRoute("same-run");
    public static bool FreshRestart() { if (restartProbe) throw new RestartRoute("fresh"); return true; }
    public static bool FixtureInRun(ref bool __result) { __result = fixtureInRun; return false; }
    public static bool FixtureTrue(ref bool __result) { __result = true; return false; }
    public static bool RecordDeathRestart(int __1, ref bool __result) { deathRestartSeed = __1; __result = true; return false; }
    public static bool PrecommitConsumed(string __0)
    {
        if (restartProbe && LobbySession._precommittedHostSeed.HasValue) throw new RestartRoute("bossrush-consume:" + __0);
        return true;
    }
    static bool clientProbe;
    public static bool ClientRejected() => throw new RestartRoute("client-restart-rejected");
    public static bool ClientConsumes() { if (clientProbe) throw new RestartRoute("client-consumes-remote-launch"); return true; }

    static void InstallRestartRoutes()
    {
        Stub(typeof(LobbySession), "IsInActualRun", nameof(FixtureInRun));
        Stub(typeof(ModEntry), "ResetClientSlots", nameof(Skip));
        Stub(typeof(LobbySession), "BeginNativeHostRestart", nameof(SameRunRestart));
        Stub(typeof(LobbySession), "RegisterHostRunSeed", nameof(FreshRestart));
        Stub(typeof(LobbySession), "Localize", nameof(ExitLocalize));
    }

    static string SessionPhase() => RunLaunchCoordinator.GetSessionSnapshot().Phase.ToString();
    static object HostCache(ExitPeer host, string field) => typeof(NetNode).GetField(field, All).GetValue(host.Net);

    // The host's live run: committed, executed, loaded and playing, with its replay cache.
    static RunLaunchDescriptor HostLiveRun(ExitPeer host)
    {
        host.Focus(); LaunchRole(NetRole.Host);
        LobbySession._serverSeedSequence = 1;
        // M2 BETA1 B1: m2-sl5 made the co-op difficulty and mode required descriptor fields; an ordinary run at the
        // default level (Normal = 2, Ordinary = 0).
        var run = RunLaunchCoordinator.CreateOrReuseHostDescriptor(777, 1, LiveKind, "PrisonStart", null, 0, 0, 0, 1,
            coopDifficulty: 2, coopMode: 0);
        host.Net.SendRunLaunchCommit(run);
        host.Net.SendRunLaunchExecute(RunLaunchCoordinator.MarkHostExecute(run));
        host.Net.SendSeed(1, 777, LiveKind);
        RunLaunchCoordinator.MarkLocalLoading(1, "fixture-live-run");
        host.Net.SendRunLevelReady(RunLaunchCoordinator.MarkLocalPlaying("PrisonStart"));
        host.Entry.game = host.Game;
        if (host.Game.user == null) host.Game.user = Blank<dc.User>();
        return run;
    }

    // The pause-menu Restart reaches User.newGame; report the branch the shipped hook selects.
    static string HostRestartRoute(ExitPeer host)
    {
        host.Focus(); LaunchRole(NetRole.Host);
        restartProbe = true;
        try { GameDataSync.user_hook_new_game((_,_,_,_,_,_) => {}, null, 47, null, false, false, Blank<dc.LaunchMode.NewGame>()); }
        catch (RestartRoute observed) { return observed.Message; }
        catch (TargetInvocationException t) when (t.InnerException is RestartRoute r) { return r.Message; }
        finally { restartProbe = false; }
        return "no restart branch observed";
    }

    static string DeathRestart(ExitPeer host)
    {
        host.Focus(); LaunchRole(NetRole.Host);
        deathRestartSeed = -1;
        LobbySession._deathRestartCooldownUntil = DateTime.MinValue;
        return LobbySession.QueueHostRestartFromDeath() ? "queued seed=" + deathRestartSeed : "not-queued";
    }

    // The host's restart boundary keeps a partner whose world-ready receipt names the live run. A partner outside
    // it is closed as a racing peer (the detached Steam SDK refuses the close, which also counts as dropped).
    static string BoundaryKeepsPartner(ExitPeer host, bool steam)
    {
        host.Focus(); LaunchRole(NetRole.Host);
        var peer = ((IDictionary)typeof(NetNode).GetField(steam ? "_steamClients" : "_clients", All).GetValue(host.Net))[2];
        ((HashSet<object>)typeof(NetNode).GetField("_worldReplayed", All).GetValue(host.Net)).Add(peer);
        Field(peer, "ReadyGeneration", 0L);
        Field(peer, "ReadyRunSequence", 1);
        try
        {
            long generation = host.Net.BeginHostRestart(777);
            var restart = typeof(NetNode).GetField("_hostRestart", All).GetValue(host.Net);
            return generation > 0 && restart != null &&
                ((HashSet<object>)restart.GetType().GetField("Peers", All).GetValue(restart)).Contains(peer) ? "kept" : "dropped";
        }
        catch (Exception ex) { return "dropped:" + (ex.InnerException ?? ex).GetType().Name; }
    }

    static void AuditRushResume()
    {
        InstallRouteFixture();
        InstallRestartRoutes();
        Stub(typeof(LobbySession), "QueueHostRestart", nameof(RecordDeathRestart));
        var failures = new List<string>();
        foreach (var scenario in new[] {"downed-host main client-left", "downed-host Z client-left", "downed-host main revived", "living-host gate-timeout",
            "living-host re-armed-after-expiry gate-timeout"})
        foreach (bool steam in new[] {false, true})
        {
            ResetRush();
            bool hostDown = scenario.StartsWith("downed");
            var host = new ExitPeer(true, scenario.Contains(" Z "), false, "PrisonStart");
            var client = new ExitPeer(false, false, false, "PrisonStart");
            SetRoute(host, "BossRush", false); SetRoute(client, "BossRush", false);
            using var wire = new ExitWire(host, client, steam, true);
            host.Refresh(); client.Refresh();
            var live = HostLiveRun(host);
            var liveCommit = (string)HostCache(host, "_cachedHostRunCommitPayload");
            string clientAt(int pressed) =>
                $"EXITREADY|2|18|7|{pressed}|{pressed}|0|0|PrisonStart|b={CoopBranchVisibilityPatch.TokenFor(client.Game.curLevel, out _)}";
            int armed;
            string armedPhase;
            if (hostDown)
            {
                host.Down = true; client.RemoteDown();
                PressRoute(client); host.ReadReady(wire.Read(false, "EXITREADY")); host.Follow();
                armed = LobbySession._precommittedHostSeedSequence; armedPhase = SessionPhase();
                if (scenario.EndsWith("client-left")) { host.ReadReady(clientAt(0)); host.Follow(); }
                else { host.Down = false; host.Follow(); }
            }
            else
            {
                if (scenario.Contains("re-armed"))
                {
                    // The host's first door commit (seq 2) outlives its 300 s TTL without a cancel; the next press re-arms.
                    PressRoute(host);
                    LobbySession._precommittedHostSeedExpiresAtTicks = 1;
                }
                // Both stand at the door, the client's RUNQUEUED never arrives, and the host's 15 s gate expires.
                host.ReadReady(clientAt(1));
                PressRoute(host);
                armed = LobbySession._precommittedHostSeedSequence; armedPhase = SessionPhase();
                bool holding = ((string)Coordinator.GetField("_bossRushGateDoorKey", All).GetValue(host.Sync)).Length > 0;
                if (!holding) throw new Exception("host Boss Rush gate did not start");
                Field(host.Sync, "_bossRushGateStartTicks", Stopwatch.GetTimestamp() - Stopwatch.Frequency * 16);
                PressRoute(host);
            }
            var resumed = RunLaunchCoordinator.GetCurrentHostDescriptor();
            string phase = SessionPhase();
            bool pending = LobbySession.HasPrecommittedHostBossRushLaunch();
            var cacheSequence = (int?)HostCache(host, "_cachedHostRunLaunchSequence");
            bool cacheRestored = cacheSequence == 1 && (string)HostCache(host, "_cachedHostRunCommitPayload") == liveCommit &&
                (int?)HostCache(host, "_cachedHostSeed") == 777 && (int?)HostCache(host, "_cachedHostRunSeedSequence") == 1 &&
                HostCache(host, "_cachedHostRunExecutePayload") != null && HostCache(host, "_cachedHostRunReadyPayload") != null;
            string death = DeathRestart(host);
            string manual = HostRestartRoute(host);
            string boundary = BoundaryKeepsPartner(host, steam);
            string row = $"{scenario} {(steam ? "Steam" : "TCP")}";
            Console.WriteLine($"RUSH-RESUME {row} armedSeq={armed} armedPhase={armedPhase} phase={phase} pending={pending} " +
                $"descriptor={(resumed == null ? "null" : $"seq={resumed.Sequence}/seed={resumed.RunSeed}/bossRush={resumed.BossRush}")} " +
                $"cacheSeq={(cacheSequence?.ToString() ?? "null")} cacheRestored={cacheRestored} death=[{death}] pauseRestart={manual} " +
                $"restartBoundary={boundary} commits={host.Net.NextExitTransitionSequence}");
            if (armed != (scenario.Contains("re-armed") ? 3 : 2) || armedPhase != "TransitionCommitted" || phase != "Playing" || pending || resumed == null ||
                !resumed.HasSameIdentity(live) || resumed.RunSeed != 777 || !cacheRestored || death != "queued seed=777" ||
                manual != "same-run" || boundary != "kept" || host.Net.NextExitTransitionSequence != 0 ||
                host.Penalties + host.Switches + host.Crossings != 0)
                failures.Add(row);
        }
        Stub(typeof(LobbySession), "RejectNativeClientRestart", nameof(ClientRejected));
        Stub(typeof(LobbySession), "TryConsumeNextRemoteRunSeed", nameof(ClientConsumes));
        var clientFailures = new List<string>();
        foreach (bool steam in new[] {false, true})
            if (!CheckClientResume(steam)) clientFailures.Add(steam ? "Steam" : "TCP");
        Check(failures.Count == 0, "cancelled Boss Rush door commit resumes the live run on the host: " + string.Join("; ", failures));
        Check(clientFailures.Count == 0, "client resumes the live run after the host cancels its Boss Rush door commit: " +
            string.Join("; ", clientFailures));
    }

    // The client accepted the same door commit in the live run and queued it at its gate; the host cancels.
    static bool CheckClientResume(bool steam)
    {
        ResetRush();
        var host = new ExitPeer(true, false, false, "PrisonStart");
        var client = new ExitPeer(false, false, false, "PrisonStart");
        using var wire = new ExitWire(host, client, steam, true);
        host.Focus(); LaunchRole(NetRole.Host);
        var run = RunLaunchCoordinator.CreateOrReuseHostDescriptor(777, 1, LiveKind, "PrisonStart", null, 0, 0, 0, 1,
            coopDifficulty: 2, coopMode: 0);
        var runExecute = RunLaunchCoordinator.MarkHostExecute(run);
        var rush = RunLaunchCoordinator.CreateOrReuseHostDescriptor(12345, 2, "dc.LaunchMode+BossRush", "BossRushZone",
            null, 0, 0, 0, 1, coopDifficulty: 2, coopMode: 0, route: "normal");
        var rushExecute = RunLaunchCoordinator.MarkHostExecute(rush);
        var cancel = new RunLaunchCancel(rush.SessionId, rush.RunId, rush.Sequence, "fixture door commit cancelled");

        RunLaunchCoordinator.OnRoleChanged(NetRole.Host, NetRole.Client);
        client.Focus();
        LobbySession._role = NetRole.Client;
        try
        {
            // M2 BETA1 B1: the m2-sl5 signature; no pair link, and the ordinary launch matches (as before the pair gate).
            RunLaunchCoordinator.TryAcceptRemoteDescriptor(run, null, true, out _, out _, out _);
            RunLaunchCoordinator.TryAcceptRemoteExecute(runExecute, out _);
            if (!LobbySession.TryConsumeNextRemoteRunSeed(out _, out _, out _)) throw new Exception("client live run not consumed");
            RunLaunchCoordinator.MarkLocalLoading(1, "fixture-client-live-run");
            RunLaunchCoordinator.MarkLocalPlaying("PrisonStart");
            LobbySession._inActualRun = true;
            LobbySession.ReceiveRunLaunchCommitPayload(RunLaunchWireCodec.EncodeCommitPayload(rush));
            LobbySession.ReceiveRunLaunchExecutePayload(RunLaunchWireCodec.EncodeExecutePayload(rushExecute));
            bool gate = LobbySession.TryBeginLocalBossRushLoad(out _);
            string armedPhase = SessionPhase();
            var line = RunLaunchWireCodec.BuildCancelLine(cancel);
            LobbySession.ReceiveRunLaunchCancelPayload(line.Substring(line.IndexOf('|') + 1));
            var remote = RunLaunchCoordinator.GetCurrentRemoteDescriptor();
            bool active = RunLaunchCoordinator.TryGetActiveRunSeedForNativeRestart(out int activeSeed, out _);
            bool rushPending = LobbySession.HasPendingRemoteBossRushLaunch() || LobbySession.TryGetPendingRemoteBossRushSeed(out _);
            string ownRestart;
            clientProbe = true;
            try { GameDataSync.user_hook_new_game((_,_,_,_,_,_) => {}, null, 47, null, false, false, Blank<dc.LaunchMode.NewGame>()); ownRestart = "no restart branch observed"; }
            catch (RestartRoute observed) { ownRestart = observed.Message; }
            catch (TargetInvocationException t) when (t.InnerException is RestartRoute r) { ownRestart = r.Message; }
            finally { clientProbe = false; }
            Console.WriteLine($"RUSH-RESUME client {(steam ? "Steam" : "TCP")} gate={gate} armedPhase={armedPhase} phase={SessionPhase()} " +
                $"remote={(remote == null ? "null" : $"seq={remote.Sequence}/seed={remote.RunSeed}")} remoteSeed={LobbySession._remoteSeed?.ToString() ?? "null"} " +
                $"activeRestartSeed={(active ? activeSeed.ToString() : "none")} rushPending={rushPending} ownNativeRestart={ownRestart}");
            return gate && armedPhase == "TransitionCommitted" && SessionPhase() == "Playing" && remote != null && remote.HasSameIdentity(run) &&
                LobbySession._remoteSeed == 777 && active && activeSeed == 777 && !rushPending && ownRestart == "client-restart-rejected";
        }
        finally
        {
            LobbySession._role = NetRole.None;
            LobbySession._inActualRun = false;
        }
    }

    // Opens the pause menu's confirmed Restart on the host (Main.launchGame) and reports whether the shipped hook
    // prepared the co-op same-run restart.
    static bool PauseRestart(ExitPeer host)
    {
        host.Focus(); LaunchRole(NetRole.Host);
        host.Net.LastLiveWorld = host.Game;
        host.Net.ManualRestartDepartingWorld = null;
        int launches = 0;
        fixtureInRun = true;
        try { LobbySession.OnMainLaunchGame((_,_,_,_) => launches++, null, Blank<dc.LaunchMode.NewGame>(), null, null); }
        finally { fixtureInRun = false; }
        bool prepared = launches == 1 && ReferenceEquals(host.Net.ManualRestartDepartingWorld, host.Game);
        host.Net.ManualRestartDepartingWorld = null;
        return prepared;
    }

    static void AuditRushRestart()
    {
        InstallRouteFixture();
        InstallRestartRoutes();
        Stub(typeof(LobbySession), "QueueHostRestart", nameof(RecordDeathRestart));
        Stub(typeof(LobbySession), "IsConfirmedPauseRestart", nameof(FixtureTrue));
        Stub(typeof(ModEntry), "IsPreviousWorldLive", nameof(FixtureTrue));
        Stub(typeof(LobbySession), "PrepareCurrentWorldForRestartTransition", nameof(Skip));
        Stub(typeof(LobbySession), "TryConsumePrecommittedHostRunSeed", nameof(PrecommitConsumed));
        Console.WriteLine($"RUSH-RESTART pairMode={TwinCells.Pairs.PairMode.Enabled}");
        var failures = new List<string>();
        foreach (var scenario in new[] {"living-host pressed-and-left pause", "downed-host client-queued pause", "precommit-expired pause", "living-host pressed-and-left all-down"})
        foreach (bool steam in new[] {false, true})
        {
            ResetRush();
            bool hostDown = scenario.StartsWith("downed");
            var host = new ExitPeer(true, false, false, "PrisonStart");
            var client = new ExitPeer(false, false, false, "PrisonStart");
            SetRoute(host, "BossRush", false); SetRoute(client, "BossRush", false);
            using var wire = new ExitWire(host, client, steam, true);
            host.Refresh(); client.Refresh();
            var live = HostLiveRun(host);
            bool queued = false;
            if (hostDown)
            {
                host.Down = true; client.RemoteDown();
                PressRoute(client); host.ReadReady(wire.Read(false, "EXITREADY")); host.Follow();
                PressRoute(client);                       // client gate -> RUNQUEUED inside the 15 s wait
                queued = RunLaunchCoordinator.HasClientQueued(LobbySession._precommittedHostSeedSequence);
            }
            else
                PressRoute(host);                         // alone at the door; the partner never comes
            if (scenario.StartsWith("precommit-expired"))
                LobbySession._precommittedHostSeedExpiresAtTicks = 1;
            string armedPhase = SessionPhase();
            string decision;
            if (scenario.EndsWith("all-down"))
                decision = DeathRestart(host);
            else
                decision = (PauseRestart(host) ? "prepared " : "unprepared ") + HostRestartRoute(host);
            var resumed = RunLaunchCoordinator.GetCurrentHostDescriptor();
            string row = $"{scenario} {(steam ? "Steam" : "TCP")}";
            Console.WriteLine($"RUSH-RESTART {row} queued={queued} armedPhase={armedPhase} decision=[{decision}] phase={SessionPhase()} " +
                $"pending={LobbySession.HasPrecommittedHostBossRushLaunch()} descriptor={(resumed == null ? "null" : $"seq={resumed.Sequence}/seed={resumed.RunSeed}")}");
            string expected = scenario.EndsWith("all-down") ? "queued seed=777" : "prepared same-run";
            if (armedPhase != "TransitionCommitted" || (hostDown && !queued) || decision != expected || SessionPhase() != "Playing" ||
                LobbySession.HasPrecommittedHostBossRushLaunch() || resumed == null || !resumed.HasSameIdentity(live))
                failures.Add(row);
        }
        Check(failures.Count == 0, "a confirmed restart or all-down restart releases a pending Boss Rush door commit: " + string.Join("; ", failures));
    }
}
