using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Serilog;
using Steamworks;
using TwinCells.Pairs;
using QuitHook = dc.steam.Hook__Api.orig_shutdown;

// The normal way out of the game. Boot.onExit shuts Steam down as soon as the quit is accepted, and a later SDK call of
// this process is an access violation. A stand-in for the SDK writes down every call and refuses it after the shutdown.
// The session, its packet reader, its writer and its teardown are the real ones. No Steam client or game is used.
// New product members are looked up by name, so that the same source also runs against an older build.
public static class SteamExit
{
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const ulong HostAccount = 0x0110000100000000UL + 39734373UL, GuestAccount = 0x0110000100000000UL + 39734474UL, Lobby = 481;
    static readonly Harmony hooks = new("TwinCells.Offline.SteamExit");
    static readonly System.Type entry = typeof(ModEntry), lobby = typeof(LobbySession), node = typeof(NetNode), bridgeType = typeof(SteamP2PInProcessBridge);
    static readonly List<string> failures = new();

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Check(bool ok, string detail)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add(detail);
    }
    static object Invoke(System.Type type, object target, string name, params object[] args)
    {
        try { return type.GetMethod(name, All).Invoke(target, args); }
        catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
    }
    static object Fixture(string name, params object[] args) => Invoke(typeof(SessionTeardown), null, name, args);
    static object Get(object target, string field) => target.GetType().GetField(field, All).GetValue(target);
    static void Set(object target, string field, object value) => target.GetType().GetField(field, All).SetValue(target, value);
    static FieldInfo Static(string field) => entry.GetField(field, All);
    static object Gate => Static("s_steamCallbackPumpLock").GetValue(null);
    static bool Gone => Static("s_steamGone")?.GetValue(null) is true;

    // ---- The SDK
    static volatile bool down;
    static int inside;
    static readonly ConcurrentQueue<string> calls = new(), late = new(), onGame = new();
    static readonly ConcurrentDictionary<string, long> done = new(); // when Steam had answered the first call of each name
    [ThreadStatic] static bool elsewhere;      // the SDK thread of the fallback process, which has a Steam client of its own
    static volatile bool inHook;               // the game thread is in the hook of the mod
    static int gameThread;
    static volatile Action<string> park;       // a call that Steam does not answer
    static volatile bool refuseClose, answers; // CloseP2PSession is refused; a lobby and a friend are there
    static readonly ConcurrentQueue<(ulong Peer, string Line)> sent = new();

    static void Call(string name)
    {
        if (elsewhere)
        {
            park?.Invoke(name);
            done.TryAdd(name, Stopwatch.GetTimestamp());
            return;
        }
        Interlocked.Increment(ref inside);
        try
        {
            if (down)
            {
                late.Enqueue($"{name} on {(Thread.CurrentThread.IsThreadPoolThread ? "the pool" : Thread.CurrentThread.IsBackground ? "the packet reader" : "the game thread")}");
                throw new AccessViolationException(name + " in the unloaded Steam client");
            }
            calls.Enqueue(name);
            if (inHook && Environment.CurrentManagedThreadId == gameThread) onGame.Enqueue(name);
            park?.Invoke(name);
            done.TryAdd(name, Stopwatch.GetTimestamp());
        }
        finally { Interlocked.Decrement(ref inside); }
    }
    static bool SdkVoid(MethodBase __originalMethod) { Call(__originalMethod.Name); return false; }
    static bool SdkTrue(MethodBase __originalMethod, ref bool __result) { Call(__originalMethod.Name); __result = true; return false; }
    static bool SdkFalse(MethodBase __originalMethod, ref bool __result) { Call(__originalMethod.Name); __result = false; return false; }
    static bool SdkCount(MethodBase __originalMethod, ref int __result) { Call(__originalMethod.Name); __result = answers ? 1 : 0; return false; }
    static bool SdkText(MethodBase __originalMethod, ref string __result) { Call(__originalMethod.Name); __result = ""; return false; }
    static bool SdkAccount(MethodBase __originalMethod, ref CSteamID __result) { Call(__originalMethod.Name); __result = new CSteamID(HostAccount); return false; }
    static bool SdkRequest(MethodBase __originalMethod, ref SteamAPICall_t __result) { Call(__originalMethod.Name); __result = new SteamAPICall_t(73); return false; }
    static bool SdkApp(MethodBase __originalMethod, ref AppId_t __result) { Call(__originalMethod.Name); __result = new AppId_t(588650); return false; }
    static bool SdkClose(MethodBase __originalMethod, ref bool __result) { Call(__originalMethod.Name); __result = !refuseClose; return false; }
    static bool SdkState(MethodBase __originalMethod, ref bool __result) { Call(__originalMethod.Name); __result = refuseClose; return false; }
    static bool SdkLeave(MethodBase __originalMethod, CSteamID __0) { Call(__originalMethod.Name + " " + __0.m_SteamID); return false; }
    static bool SdkSend(MethodBase __originalMethod, CSteamID __0, byte[] __1, ref bool __result)
    {
        var line = Encoding.UTF8.GetString(__1).TrimEnd();
        Call(line is "KICK" or "BYE" ? line : __originalMethod.Name);
        sent.Enqueue((__0.m_SteamID, line));
        __result = true;
        return false;
    }

    static void InstallSdk()
    {
        void Patch(System.Type type, string stub, params string[] names)
        {
            foreach (var name in names)
                hooks.Patch(type.GetMethods(BindingFlags.Static | BindingFlags.Public).Single(m => m.Name == name),
                    prefix: new HarmonyMethod(typeof(SteamExit).GetMethod(stub, All)) { priority = Priority.First });
        }
        Patch(typeof(SteamNetworking), nameof(SdkSend), "SendP2PPacket");
        Patch(typeof(SteamNetworking), nameof(SdkFalse), "IsP2PPacketAvailable", "ReadP2PPacket");
        Patch(typeof(SteamNetworking), nameof(SdkClose), "CloseP2PSessionWithUser");
        Patch(typeof(SteamNetworking), nameof(SdkState), "GetP2PSessionState");
        Patch(typeof(SteamNetworking), nameof(SdkTrue), "AcceptP2PSessionWithUser");
        Patch(typeof(SteamMatchmaking), nameof(SdkLeave), "LeaveLobby");
        Patch(typeof(SteamMatchmaking), nameof(SdkRequest), "JoinLobby", "CreateLobby");
        Patch(typeof(SteamMatchmaking), nameof(SdkAccount), "GetLobbyOwner", "GetLobbyMemberByIndex");
        Patch(typeof(SteamMatchmaking), nameof(SdkCount), "GetNumLobbyMembers");
        Patch(typeof(SteamMatchmaking), nameof(SdkTrue), "SetLobbyJoinable", "SetLobbyType", "SetLobbyData");
        Patch(typeof(SteamFriends), nameof(SdkVoid), "ClearRichPresence", "ActivateGameOverlay", "ActivateGameOverlayInviteDialog");
        Patch(typeof(SteamFriends), nameof(SdkTrue), "SetRichPresence");
        Patch(typeof(SteamFriends), nameof(SdkFalse), "GetFriendGamePlayed");
        Patch(typeof(SteamFriends), nameof(SdkCount), "GetFriendCount");
        Patch(typeof(SteamFriends), nameof(SdkAccount), "GetFriendByIndex");
        Patch(typeof(SteamFriends), nameof(SdkText), "GetFriendPersonaName", "GetPersonaName", "GetFriendRichPresence");
        Patch(typeof(SteamUser), nameof(SdkAccount), "GetSteamID");
        Patch(typeof(SteamUser), nameof(SdkTrue), "BLoggedOn");
        Patch(typeof(SteamApps), nameof(SdkCount), "GetLaunchCommandLine");
        Patch(typeof(SteamApps), nameof(SdkText), "GetLaunchQueryParam");
        Patch(typeof(SteamUtils), nameof(SdkApp), "GetAppID");
        Patch(typeof(SteamAPI), nameof(SdkVoid), "RunCallbacks");
        Patch(typeof(SteamAPI), nameof(SdkTrue), "Init");
    }

    // ---- The game
    sealed class Sink : Serilog.Core.ILogEventSink
    {
        internal readonly ConcurrentQueue<string> Lines = new();
        internal volatile Action<string> Park; // a line that the disk does not take
        public void Emit(Serilog.Events.LogEvent e)
        {
            var line = e.RenderMessage().Replace("\"", "") + (e.Exception == null ? "" : " " + e.Exception.Message);
            Park?.Invoke(line);
            Lines.Enqueue(line);
        }
    }
    static readonly Sink log = new();
    static bool Logged(string part) => log.Lines.Any(l => l.Contains(part));

    static int natives;
    static long hookMs;
    static int callsBefore;
    static readonly QuitHook NativeShutdown = () =>
    {
        natives++;
        if (Volatile.Read(ref inside) != 0) late.Enqueue("a call that was still inside the client when it was unloaded");
        callsBefore = calls.Count;
        down = true;
    };

    // steam.$Api.shutdown with whatever the mod has hooked on it. The static row checks that the hook is subscribed.
    static MethodInfo Hook() => entry.GetMethods(All).SingleOrDefault(m => m.GetParameters() is [var p] && p.ParameterType == typeof(QuitHook));
    static void SteamShutdown()
    {
        var clock = Stopwatch.StartNew();
        inHook = true;
        if (Hook() is { } hook) hook.Invoke(null, new object[] { NativeShutdown });
        else NativeShutdown();
        inHook = false;
        hookMs = clock.ElapsedMilliseconds;
    }
    static void ProcessExit() => Invoke(entry, null, "OnSteamProcessExit", null, EventArgs.Empty);

    // What can refuse a quit: a scene in the game, the story save of the mod, a pad that has not been reset yet.
    static bool sceneRuns, storyPending, padBusy;
    static int bootQuits, mainQuits;
    static bool StoryBarrier(ref bool __result) { __result = !storyPending; return false; }
    static bool PadAllows(ref bool __result) { __result = !padBusy; return false; }
    static bool English(ref bool __result) { __result = false; return false; }
    static void InstallQuit()
    {
        void Patch(System.Type type, string method, string stub) => hooks.Patch(type.GetMethod(method, All), new HarmonyMethod(typeof(SteamExit), stub));
        Patch(typeof(TwinCells.Story.ManualStoryRuntime), "Barrier", nameof(StoryBarrier));
        Patch(typeof(DualSenseFeedback), "AllowExit", nameof(PadAllows));
        Patch(typeof(TwinCells.UI.GameLanguage), "IsRussian", nameof(English));
    }

    // Boot.onExit (#6132): Main.onExit saves or refuses, then steam.$Api.shutdown, then true. The mod has a hook of its own
    // on both. The main loop ends, sys_exit tells the core mod and raises ProcessExit. The reader polls every 2 to 6 ms in between.
    static bool Quit()
    {
        bool accepted = DualSenseHooks.AroundExit(_ =>
        {
            bootQuits++;
            if (!TwinCells.Story.ManualStoryRuntime.OnExit(_ => { mainQuits++; return !sceneRuns; }, null)) return false;
            SteamShutdown();
            return true;
        }, null);
        if (!accepted) return false;
        Thread.Sleep(100);
        ProcessExit();
        Thread.Sleep(50);
        return true;
    }
    static void Report(string what) =>
        Console.WriteLine($"{what}: hookMs={hookMs} natives={natives} gone={Gone} before=[{string.Join(",", calls.Take(callsBefore).Where(c => c != "IsP2PPacketAvailable").Distinct().TakeLast(12))}] " +
            $"late={late.Count} [{string.Join(" / ", late.Distinct().Take(6))}] log=[{string.Join(" / ", log.Lines.Where(l => l.Contains("shutdown") || l.Contains("left open")))}]");

    static NetNode Start(NetRole role)
    {
        var made = (NetNode)Fixture("Start", role);
        ((IDictionary)Get(made, "_steamClients")).Clear();
        ((IDictionary)Get(made, "_steamClientIdsBySteam")).Clear();
        ((HashSet<int>)Get(made, "_usedClientIds")).Clear();
        Set(made, "_finalControlWrite", null); // the transportless node is built with one
        return made;
    }
    static void Seat(NetNode made, NetRole role)
    {
        if (role == NetRole.Host)
        {
            if (!(bool)Invoke(node, made, "TryGetOrRegisterSteamClient", new CSteamID(GuestAccount), null)) throw new Exception("seat");
            foreach (NetNode.SteamClientConnection seat in ((IDictionary)Get(made, "_steamClients")).Values) seat.TryCompleteHandshake();
            return;
        }
        Set(made, "_steamHostId", new CSteamID(HostAccount));
        Set(made, "_hasRemote", true);
        Set(made, "ID", 2);
    }
    static SteamP2PInProcessBridge Bridge(NetRole role) => (SteamP2PInProcessBridge)Activator.CreateInstance(bridgeType, All, null, new object[] {
        role, role == NetRole.Client ? HostAccount : 0UL,
        role == NetRole.Host ? new SteamConnect.HostLobbyResult { Success = true, LobbyId = Lobby } : null }, null);

    // As StartSteamHost and StartSteamClient leave it: the bridge, its reader on a thread of its own and the keep-alive.
    static NetNode InProcess(NetRole role, bool seated = true)
    {
        var made = Start(role);
        var bridge = Bridge(role);
        Set(made, "_steamBridge", bridge);
        LobbySession._steamLobbyId = Lobby;
        var token = ((CancellationTokenSource)Get(made, "_cts")).Token;
        if (seated) Seat(made, role);
        if (seated && role == NetRole.Host) ((ConcurrentDictionary<ulong, byte>)Get(bridge, "_acceptedPeers"))[GuestAccount] = 0;
        Set(made, "_nextSteamStateTicks", 1L);
        Set(made, "_steamTransportTask", Task.Run(() => (Task)Invoke(node, made, "SteamBridgeLoop", token)));
        Set(made, "_steamKeepAliveTask", Task.Run(() => (Task)Invoke(node, made, "SteamKeepAliveLoop", token)));
        if (!SpinWait.SpinUntil(() => calls.Count(c => c == "IsP2PPacketAvailable") > 10, 5000)) throw new Exception("the packet reader never polled");
        return made;
    }

    static void Clean(string what, bool closed = true)
    {
        Report(what);
        Check(late.IsEmpty, $"{what}: nothing calls the Steam client after the game has unloaded it");
        Check(natives == (closed ? 1 : 0), closed ? $"{what}: the game shuts Steam down once" : $"{what}: the Steam client stays loaded for the process exit");
        Check(LobbySession.NetRef == null && ModEntry._net == null, $"{what}: the session has ended");
        Check(onGame.IsEmpty, $"{what}: the game thread makes no Steam call itself, each one has the time limit ({string.Join(",", onGame)})");
    }
    static void Finished(string what)
    {
        Check(Logged("multiplayer shutdown complete (steam_shutdown)") && Logged("multiplayer shutdown complete (process_exit)"),
            $"{what}: the log has the teardown and the process exit");
        Check(hookMs < 1500, $"{what}: the quit waits {hookMs} ms");
    }

    // One player closes the window or picks Quit. In a run, in the lobby, with and without a partner.
    static void Session(NetRole role, string where)
    {
        bool host = role == NetRole.Host, alone = where == "alone";
        InProcess(role, !alone);
        if (where == "run") LobbySession.MarkInRun();
        else if (where == "load") LobbySession._clientLaunchPhase = LobbySession.ClientLaunchPhase.Starting;
        string what = $"{role} {where}", goodbye = host ? "KICK" : "BYE";
        Quit();
        Clean(what);
        Finished(what);
        var before = calls.Take(callsBefore).ToList();
        ulong peer = host ? GuestAccount : HostAccount;
        if (!alone)
        {
            Check(sent.Count(s => s == (peer, goodbye)) == 1 && before.Contains(goodbye), $"{what}: the partner is told with one {goodbye} while Steam is alive");
            Check(before.IndexOf("CloseP2PSessionWithUser") > before.IndexOf(goodbye), $"{what}: the Steam session is closed after it");
        }
        Check(before.Contains("LeaveLobby " + Lobby), $"{what}: the lobby is left");
        if (host) Check(before.Contains("ClearRichPresence"), $"{what}: friends no longer see Join Game");
    }

    static void Title()
    {
        Quit();
        Clean("title without a session");
        Finished("title without a session");
        // Not reachable in the pinned game: nothing runs Boot.onExit again after it was accepted.
        SteamShutdown();
        Check(natives == 1 && late.IsEmpty, "a second shutdown does not reach Steam again");
    }

    // The hooks of the mod on Boot.onExit and Main.onExit run for a quit that is then refused. The game goes on, and so must
    // the session. Every refusal comes before the Steam shutdown.
    static void Refused()
    {
        var host = InProcess(NetRole.Host);
        LobbySession.MarkInRun();
        void Refuse(string why, int boot, int main)
        {
            bootQuits = mainQuits = 0;
            bool closed = Quit();
            Check(!closed && bootQuits == boot && mainQuits == main, $"{why}: the quit is refused (Boot.onExit={bootQuits} Main.onExit={mainQuits})");
            Check(ReferenceEquals(LobbySession.NetRef, host) && host.IsAlive && !ModEntry.ProcessExitStarted && !Gone && natives == 0, $"{why}: the session stays");
            int polls = calls.Count;
            Check(SpinWait.SpinUntil(() => calls.Count > polls + 20, 3000) && !sent.Any(s => s.Line == "KICK") && !calls.Any(c => c.StartsWith("LeaveLobby")), $"{why}: the reader goes on, and nobody is told anything");
        }
        sceneRuns = true;
        Refuse("a scene", 1, 1);
        sceneRuns = false;
        var pad = typeof(DualSenseHooks).GetField("s_feedback", All);
        pad.SetValue(null, Blank<DualSenseFeedback>());
        padBusy = true;
        Refuse("a pad that is not reset yet", 0, 0);
        pad.SetValue(null, null);
        padBusy = false;
        storyPending = true;
        Refuse("a story that is not saved", 1, 0);
        // The second press within ten seconds closes the game without the story save.
        Check(Quit() && mainQuits == 1, "the next quit is accepted");
        Clean("the quit after a refused one");
        Finished("the quit after a refused one");
        Check(sent.Count(s => s.Line == "KICK") == 1, "the partner is told once");
    }

    // Steam does not answer the final write. The game must still end, and nothing may be unloaded under that call.
    static void Hung()
    {
        InProcess(NetRole.Host);
        LobbySession.MarkInRun();
        using var release = new ManualResetEventSlim();
        park = name => { if (name == "KICK") release.Wait(20000); };
        var clock = Stopwatch.StartNew();
        SteamShutdown();
        bool open = !down;
        Check(clock.ElapsedMilliseconds < 4000, $"the quit goes on after {clock.ElapsedMilliseconds} ms");
        Check(open && !Gone, "the client is not unloaded under a running call, and the SDK stays usable for it");
        Check(Logged("multiplayer shutdown timed out (steam_shutdown)") && Logged("left open"), "the log says why");
        clock.Restart();
        ProcessExit();
        Check(clock.ElapsedMilliseconds < 200, "the process exit does not wait for it again");
        park = null;
        release.Set();
        Thread.Sleep(600);
        Clean("a hung Steam call", closed: false);
    }

    // The pair worker asks for the members of the lobby while the player leaves, and Steam takes answerMs for that. The
    // goodbye waits behind the question. The quit comes at once (0), so long after the way to the title, or not at all (-1).
    // In the fallback process both wait for its one SDK thread.
    static void Stalled(NetRole role, int answerMs, int quitMs, bool fallback = false)
    {
        bool host = role == NetRole.Host, title = quitMs != 0;
        string goodbye = host ? "KICK" : "BYE", end = fallback ? FallbackEnd : "CloseP2PSessionWithUser",
            what = $"Steam answers {(fallback ? "the fallback process of " : "")}{role} after {answerMs} ms{(title ? quitMs < 0 ? ", only the title" : $", quit {quitMs} ms after the title" : "")}";
        var made = fallback ? Forked(role, out _) : InProcess(role);
        var bridge = Get(made, "_steamBridge");
        using var asked = new ManualResetEventSlim();
        using var answer = new ManualResetEventSlim();
        park = name => { if (name == "GetNumLobbyMembers") { asked.Set(); answer.Wait(20000); } };
        _ = Task.Run(() => Invoke(node, made, "ProvePairMember", null, HostAccount, Lobby, HostAccount, host ? 2 : 1));
        if (!asked.Wait(3000)) throw new Exception("the pair worker never asked");
        // The fallback process stops at its closed event pipe. The pool closes that a moment after _disposed is set.
        var pipe = fallback ? (Events)Get(bridge, "_eventReader") : null;
        var clock = Stopwatch.StartNew();
        var steam = new Thread(() =>
        {
            if (!title) SpinWait.SpinUntil(() => ModEntry.ProcessExitStarted); // the 2 s of the quit start here
            Thread.Sleep(answerMs);
            answer.Set();
        }) { IsBackground = true };
        steam.Start();
        if (title)
        {
            LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
            Check(clock.ElapsedMilliseconds < 1000 && LobbySession.NetRef == null, $"{what}: the way to the title does not wait for Steam ({clock.ElapsedMilliseconds} ms)");
        }
        if (quitMs < 0)
        {
            SpinWait.SpinUntil(() => fallback ? pipe.Closed : !((SteamP2PInProcessBridge)bridge).IsRunning, 5000);
            Check(clock.ElapsedMilliseconds is > 1200 and < 1900, $"{what}: the old session is let go after {clock.ElapsedMilliseconds} ms, as before");
            answer.Set();
            Check((fallback ? SpinWait.SpinUntil(() => done.ContainsKey(end), 3000) : SteamP2PInProcessBridge.PendingRetirement.Wait(3000)) && !sent.Any(s => s.Line == goodbye), $"{what}: the next session can start, and nothing old is sent");
            return;
        }
        while (clock.ElapsedMilliseconds < quitMs) Thread.Sleep(1);
        Quit();
        steam.Join();
        bool fits = answerMs < 1750;
        if (fits) SpinWait.SpinUntil(() => done.ContainsKey(end), 3000);
        // Otherwise the 2 s are over before the packet has had its 250 ms, and the client has to stay loaded.
        Clean(what, closed: fits);
        Check(hookMs < 2600, $"{what}: the quit waits {hookMs} ms");
        Check(sent.Count(s => s == (host ? GuestAccount : HostAccount, goodbye)) == 1, $"{what}: the partner is told with one {goodbye}");
        if (!fits) return; // the end of the process cuts this linger short, and that is not shown here
        double linger = done.TryGetValue(goodbye, out long said) && done.TryGetValue(end, out long closed) ? Stopwatch.GetElapsedTime(said, closed).TotalMilliseconds : 0;
        Check(linger >= 240, $"{what}: the Steam session stays open for {linger:0} ms after that");
    }

    // The log does not take the counters of the last frames. The pool writes them, and the game thread must not wait for good.
    static void SlowLog()
    {
        InProcess(NetRole.Host);
        LobbySession.MarkInRun();
        using var busy = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        log.Park = line => { if (line.StartsWith("[NetTraffic]") || line.StartsWith("[TwinCells.Perf]")) { busy.Set(); release.Wait(6000); } };
        AccessTools.Field(typeof(DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics), "_lastFlushTicks").SetValue(null, 0L);
        DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics.TryFlush(Log.Logger, "Host");
        if (!busy.Wait(3000)) throw new Exception("no counters");
        Quit();
        Clean("a log that hangs on the counters");
        Check(hookMs < 2600, $"a log that hangs on the counters: the quit waits {hookMs} ms");
        Check(sent.Count(s => s.Line == "KICK") == 1 && Logged("multiplayer shutdown complete (steam_shutdown)"), "a log that hangs on the counters: the session ends as usual");
        release.Set();
    }

    // The teardown is through, but another call still holds the SDK, or the pad worker is asking Steam Input.
    static void Busy()
    {
        var retire = entry.GetMethod("TryRetireSteam", All);
        if (retire == null) { Check(false, "the shutdown takes the SDK lock"); return; }
        var sdl = typeof(TwinCells.Platform.DualSenseSdl);
        bool PadGone() => sdl.GetField("s_steamGone", All).GetValue(null) is true;
        foreach (var (name, gate) in new[] { ("SDK", Gate), ("pad", sdl.GetField("SteamGate", All).GetValue(null)) })
        {
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() => { lock (gate) { held.Set(); release.Wait(); } }) { IsBackground = true };
            holder.Start();
            held.Wait();
            var clock = Stopwatch.StartNew();
            bool taken = (bool)retire.Invoke(null, null);
            Check(!taken && !Gone && !PadGone() && clock.ElapsedMilliseconds < 1500, $"a held {name} lock ends the wait after {clock.ElapsedMilliseconds} ms and marks nothing (SDK={Gone} pad={PadGone()})");
            release.Set();
            holder.Join();
        }
        Check((bool)retire.Invoke(null, null) && Gone && PadGone(), "free locks mark the SDK as gone for both");
    }

    // The Steam session of the partner closes only at the second try, one second later.
    static void SlowClose(bool never)
    {
        InProcess(NetRole.Host);
        refuseClose = true;
        int closes = 0;
        if (!never) park = name => { if (name == "CloseP2PSessionWithUser" && Interlocked.Increment(ref closes) > 2) refuseClose = false; };
        Quit();
        string what = never ? "a session that never closes" : "a session that closes late";
        Clean(what, closed: !never);
        Check(hookMs < 3500, $"{what}: the quit waits {hookMs} ms");
        if (never) { Thread.Sleep(2500); Check(late.IsEmpty, "the retry stays harmless"); }
    }

    // Every other way into the SDK, after it is gone. They may still be under way on the pool or on the pair worker.
    static void LateCallers()
    {
        var alive = InProcess(NetRole.Host);
        var owner = bridgeType.GetField("s_sdkOwner", All);
        Quit();
        Clean("late callers");
        Static("s_steamApiReady").SetValue(null, true);
        Static("s_steamOverlayCallbackPending").SetValue(null, true);
        Static("s_nextSteamLaunchPollTicks").SetValue(null, 0L);
        Console.WriteLine($"SDK calls so far: {calls.Count}");
        void Try(string name, Action call)
        {
            string error = "";
            var run = Task.Run(() => { try { call(); } catch (Exception ex) { error = ex.GetBaseException().Message; } });
            bool ended = run.Wait(6000);
            Check(ended && late.IsEmpty, $"{name} does not reach the client (ended={ended} {error})");
            late.Clear();
        }
        // The caller needs a proper no as well. Anything thrown here is a failure.
        void Denied(string name, Func<bool> no)
        {
            string answer = "no answer";
            Try(name, () => { try { answer = no() ? "no" : "yes"; } catch (Exception ex) { answer = ex.GetBaseException().Message; } });
            Check(answer == "no", $"{name} is turned down ({answer})");
        }
        Try("the friend list", () => SteamConnect.GetJoinableFriendLobbies());
        Try("a lobby join", () => SteamConnect.JoinLobbyBestEffort(5));
        Try("a lobby leave", () => SteamConnect.LeaveLobby(5));
        Try("the friends overlay", () => SteamConnect.TryOpenFriendsOverlay(out _));
        Try("the invite overlay", () => SteamConnect.TryOpenInviteOverlay(5, out _));
        Try("the callback pump and the launch data", () => ModEntry.PumpSteamCallbacksForOverlay());
        Denied("a new start of the SDK", () => !ModEntry.EnsureSteamApiForNetworking("late"));
        Static("s_steamApiReady").SetValue(null, false);
        Denied("SteamAPI.Init", () => !ModEntry.EnsureSteamApiForNetworking("late"));
        Static("s_steamApiReady").SetValue(null, true);
        Denied("a new Steam host", () => !SteamP2PInProcessBridge.TryStartHost(1, "127.0.0.1", default, out var b, out _) && b == null);
        Denied("a new Steam guest", () => !SteamP2PInProcessBridge.TryStartClient(new CSteamID(HostAccount), out var b, out _) && b == null);
        // Nobody may take a made-up value for an answer of Steam.
        bool ran = false, refused = false;
        try { ModEntry.RunSteamNetworkingSerialized(() => ran = true); }
        catch (InvalidOperationException) { refused = true; }
        ModEntry.RunSteamNetworkingSerialized(() => { ran = true; });
        Check(refused && !ran, "a call with a result throws and one without is skipped");

        // A bridge that still owns the SDK.
        down = false;
        SetGone(false);
        var bridge = Bridge(NetRole.Host);
        ((ConcurrentDictionary<ulong, byte>)Get(bridge, "_acceptedPeers"))[GuestAccount] = 0;
        down = true;
        SetGone(true);
        Try("a packet poll", () => bridge.TryReadPacket(out _));
        Try("a packet write", () => bridge.SendTrackedAsync(GuestAccount, EP2PSend.k_EP2PSendReliable, 1, Encoding.UTF8.GetBytes("PING\n")).Wait(2000));
        Try("a session close", () => bridge.ClosePeerAsync(GuestAccount).Wait(2000));
        Try("the session state", () => bridge.SampleSessionState(GuestAccount));
        Try("the lobby check", () => bridge.SampleLobby());
        Try("the presence", () => { bridge.TrySetRichPresence("connect", "+connect_lobby 481", out _); bridge.TryClearRichPresence(out _); });
        Try("a session request", () => Invoke(bridgeType, bridge, "OnSessionRequest", new P2PSessionRequest_t { m_steamIDRemote = new CSteamID(GuestAccount) }));
        // The pair worker looks for the partner in the lobby.
        var guest = Start(NetRole.Client);
        Set(guest, "_steamBridge", bridge);
        Seat(guest, NetRole.Client);
        Try("the pair check", () =>
        {
            var check = Task.Run(() => Invoke(node, guest, "ProvePairMember", null, HostAccount, Lobby, HostAccount, 1));
            Thread.Sleep(400);
            LobbySession.NetRef = null; // the session ends, and the check with it
            ((IAsyncResult)check).AsyncWaitHandle.WaitOne(3000);
        });
        Set(guest, "_steamBridge", null);
        Try("a late close of the bridge", () => bridge.Dispose());
        Check(SteamP2PInProcessBridge.PendingRetirement.Wait(3000), "nobody waits for a session that Steam can no longer close");
        Pad();
        Presence();
    }
    static void SetGone(bool value) => Static("s_steamGone")?.SetValue(null, value);

    // DualSense: the output worker asks Steam Input whether it owns the pad.
    static void Pad()
    {
        var sdl = typeof(TwinCells.Platform.DualSenseSdl);
        var retire = sdl.GetMethod("TryRetireSteam", All);
        if (retire == null) { Check(false, "the pad worker knows that the SDK is gone"); return; }
        var pad = Blank<TwinCells.Platform.DualSenseSdl>();
        int asked = 0;
        Action<string> padPark = null;
        // Its three entry points are native delegates of private types.
        var entries = new[] { "_steamPipe", "_steamInput", "_steamSettings" };
        foreach (var field in entries)
        {
            var type = sdl.GetField(field, All).FieldType;
            var signature = type.GetMethod("Invoke");
            var args = signature.GetParameters().Select(p => System.Linq.Expressions.Expression.Parameter(p.ParameterType)).ToArray();
            Action ask = () => { Interlocked.Increment(ref asked); padPark?.Invoke(field); };
            var body = System.Linq.Expressions.Expression.Block(System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(ask)),
                System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.Constant(1L), signature.ReturnType));
            Set(pad, field, System.Linq.Expressions.Expression.Lambda(type, body, args).Compile());
        }
        // The library that owns the delegates is this process's own, so that the reader keeps them.
        var library = System.Runtime.InteropServices.NativeLibrary.Load(Environment.GetEnvironmentVariable("TC_TEST_STEAM_API"));
        Set(pad, "_steamModule", library);
        bool Owns() => ((TwinCells.Platform.ISdlPadApi)pad).SteamOwnsPlayStation;
        var gone = sdl.GetField("s_steamGone", All);
        gone.SetValue(null, false);
        Check(Owns() && asked == 3, "the pad worker asks Steam Input while Steam is alive");
        // The quit comes while the worker is inside one of the three calls.
        foreach (var entryPoint in entries)
        {
            using var inCall = new ManualResetEventSlim();
            using var answer = new ManualResetEventSlim();
            padPark = field => { if (field == entryPoint) { inCall.Set(); answer.Wait(5000); } };
            var worker = Task.Run(Owns);
            bool started = inCall.Wait(3000), taken = (bool)retire.Invoke(null, new object[] { 100 });
            Check(started && !taken && gone.GetValue(null) is false, $"the client is not unloaded while the pad worker is inside {entryPoint[1..]}");
            answer.Set();
            worker.Wait();
            gone.SetValue(null, false);
        }
        padPark = null;
        Check((bool)retire.Invoke(null, new object[] { 500 }), "the quit takes the pad's lock");
        asked = 0;
        Owns();
        Check(asked == 0, "the pad worker asks nobody after that");
    }

    // The invite runtime repeats the presence from its frame. It sits in the worker assembly.
    static void Presence()
    {
        var file = Environment.GetEnvironmentVariable("TC_TEST_STEAM_WORKER");
        var runtime = Assembly.LoadFrom(file).GetType("CoopSteamPresenceProposal.SteamInviteRuntime", true);
        void Field(string name, object value) => runtime.GetField(name, All).SetValue(null, value);
        Field("Original", entry.Assembly);
        Field("FrameThread", Environment.CurrentManagedThreadId);
        runtime.GetProperty("ParentReady", All).SetValue(null, true);
        uint App() => (uint)runtime.GetMethod("ActiveAppId", All).Invoke(null, null);
        down = false;
        SetGone(false);
        Check(App() == 588650, "the invite runtime sees the game while Steam is alive");
        down = true;
        SetGone(true);
        Check(App() == 0 && late.IsEmpty, "the invite runtime asks nobody after that");
        late.Clear();
    }

    // Many threads are in and out of the SDK while the game quits. Twenty sessions, one after the other.
    static void Storm()
    {
        for (int round = 0; round < 20 && late.IsEmpty; round++)
        {
            down = false;
            SetGone(false);
            natives = 0;
            calls.Clear();
            foreach (var field in new[] { "s_multiplayerShutdownStarted", "s_steamCallbackShutdown" }) Static(field).SetValue(null, 0);
            Static("s_multiplayerShutdownDone")?.SetValue(null, false);
            Static("s_steamApiReady").SetValue(null, true);
            var made = InProcess(round % 2 == 0 ? NetRole.Host : NetRole.Client);
            using var stop = new CancellationTokenSource();
            var threads = new Action[]
            {
                () => SteamConnect.LeaveLobby(7),
                () => SteamConnect.JoinLobbyBestEffort(7),
                () => SteamConnect.GetJoinableFriendLobbies(),
                () => Invoke(node, made, "TrySendSteamKeepAlive")
            }.Select(work => new Thread(() => { while (!stop.IsCancellationRequested) { try { work(); } catch { } Thread.Yield(); } }) { IsBackground = true }).ToArray();
            foreach (var t in threads) t.Start();
            Thread.Sleep(5 + round * 3);
            SteamShutdown();
            Thread.Sleep(30);
            ProcessExit();
            stop.Cancel();
            foreach (var t in threads) t.Join();
            if (natives != 1) { Check(false, $"round {round}: natives={natives} hookMs={hookMs}"); break; }
        }
        Report("storm");
        Check(late.IsEmpty, "no thread reaches the client after it was unloaded, 20 quits under load");
    }

    // Pair progress over the Steam client of the game. The host's last draft is still being written, the guest's last hero is
    // stored by ProcessClosing (a hook of the real save has captured him), and the pair worker still asks the lobby for its partner.
    static void Pair(NetRole role, string folder)
    {
        bool host = role == NetRole.Host;
        var made = InProcess(role);
        LobbySession.MarkInRun();
        PairMode.Request();
        var players = new PairIdentity(PlayerId.Lan(Guid.NewGuid()), PlayerId.Lan(Guid.NewGuid()));
        var pair = PairMode.Bind(Path.Combine(folder, "save"), players, host);
        var world = Guid.NewGuid().ToString("N");
        pair.AcceptPlay("-", world, false, 0);
        int durable = 0;
        pair.Store.Checkpoint = point =>
        {
            if (point == "before-waiting") Thread.Sleep(600);
            if (point == "after-waiting") Interlocked.Increment(ref durable);
        };
        var hero = HeroRecord.Starter(players.Local) with { Profile = new(7, 806, 17, null, null, null) };
        if (host) pair.Save(new byte[] { 2 }, new("", 0, 0, 0, false, DateTimeOffset.UtcNow.ToString("O")), null, hero.Profile);
        else
        {
            var record = typeof(PairNativeIO).GetNestedType("DepartingHero", All);
            typeof(PairNativeIO).GetField("captured", All).SetValue(null,
                Activator.CreateInstance(record, All, null, new object[] { pair.Store, world, 17, 4, "Ossuary", hero, ModEntry.BootFrame, 0 }, null));
        }
        // The partner is not in the lobby yet, so the check goes on until the session ends.
        var link = new NetNode.PairLink(new object());
        Set(made, "_pairLink", link);
        var worker = new PairWorker(() =>
        {
            Invoke(node, made, "ProvePairMember", null, HostAccount, Lobby, HostAccount, host ? 2 : 1);
            throw new InvalidOperationException("no partner");
        }, _ => { });
        link.Worker = worker;
        Check(SpinWait.SpinUntil(() => calls.Contains("GetNumLobbyMembers"), 3000), "the pair worker asks for the lobby members");
        Quit();
        Invoke(typeof(PairNativeIO), null, "ProcessClosing", null, EventArgs.Empty);
        string what = $"pair {role}";
        Clean(what);
        Check(Logged("multiplayer shutdown complete (steam_shutdown)") && hookMs < 1900, $"{what}: the quit waits {hookMs} ms");
        Check(sent.Count(s => s.Line == (host ? "KICK" : "BYE")) == 1 && calls.Take(callsBefore).Contains(host ? "KICK" : "BYE"), $"{what}: the partner is told while Steam is alive");
        Check(worker.Finished.IsCompleted && PairMode.Bound == null && PairMode.Retiring.IsCompleted && pair.Store.Closed, $"{what}: the worker has returned and the pair files are free");
        if (host) Check(durable == 1 && pair.Store.Waiting()?.Files[PairStore.World][0] == 2, $"{what}: the save of the quit is on the disk");
        else
        {
            var file = Path.Combine(pair.Store.Root, "local-departure.json");
            Check(File.Exists(file) && File.ReadAllText(file).Contains(world), $"{what}: his departure record is on the disk");
        }
    }

    // The player quits while his lobby is being created, or while an accepted invite waits for the next frame.
    static void Joining()
    {
        LobbySession._menuSelection = NetRole.Host;
        LobbySession._menuTransport = LobbySession.ConnectionTransport.Steam;
        Static("s_steamApiReady").SetValue(null, true);
        int published = 0;
        Invoke(lobby, null, "BeginSteamMenuStart", NetRole.Host, (Action)(() => published++));
        var pending = lobby.GetField("_steamPending", All);
        Check(SpinWait.SpinUntil(() => { Invoke(lobby, null, "PollSteamMenuStart"); Thread.Sleep(5); return calls.Contains("CreateLobby"); }, 8000), "Steam is asked for a lobby");
        Invoke(entry, null, "EnqueueAndProcessOverlayJoin", 731UL, "GameLobbyJoinRequested_t");
        Quit();
        Clean("a quit while a lobby is being created");
        Finished("a quit while a lobby is being created");
        Check(pending.GetValue(null) == null && published == 0, "the pending host start is dropped");
    }

    // Steam has made the lobby, but the menu has not taken it yet: a single frame lies between the two. Steam may even be
    // busy with the leave. The game thread must not wait for it.
    static void Untaken(bool hung)
    {
        LobbySession._menuSelection = NetRole.Host;
        LobbySession._menuTransport = LobbySession.ConnectionTransport.Steam;
        Static("s_steamApiReady").SetValue(null, true);
        Invoke(lobby, null, "BeginSteamMenuStart", NetRole.Host, (Action)(() => { }));
        var pending = lobby.GetField("_steamPending", All);
        if (!SpinWait.SpinUntil(() => { Invoke(lobby, null, "PollSteamMenuStart"); Thread.Sleep(5); return calls.Contains("CreateLobby"); }, 8000)) throw new Exception("no lobby request");
        var made = Get(Get(pending.GetValue(null), "Start"), "_lobby");
        Invoke(made.GetType(), made, "OnCreated", new LobbyCreated_t { m_eResult = EResult.k_EResultOK, m_ulSteamIDLobby = 732 }, false);
        using var release = new ManualResetEventSlim();
        if (hung) park = name => { if (name == "LeaveLobby 732") release.Wait(8000); };
        string what = hung ? "a hung leave of a lobby that nobody took" : "a lobby that nobody took";
        Quit();
        Check(calls.Contains("LeaveLobby 732"), $"{what}: it is left while Steam is alive");
        Check(pending.GetValue(null) == null, $"{what}: the pending host start is dropped");
        if (!hung) { Clean(what); Finished(what); return; }
        Check(hookMs < 3000, $"{what}: the quit waits {hookMs} ms");
        Check(Logged("multiplayer shutdown timed out (steam_shutdown)") && Logged("left open"), $"{what}: the log says why");
        release.Set();
        Thread.Sleep(300);
        Clean(what, closed: false);
    }

    // ---- LAN and the fallback process. Neither uses the SDK of this process, but both now end inside the same hook.
    static string ReadAll(NetworkStream stream, int ms)
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        stream.ReadTimeout = ms;
        try { for (int n; (n = stream.Read(buffer, 0, buffer.Length)) > 0;) text.Append(Encoding.UTF8.GetString(buffer, 0, n)); }
        catch (IOException) { }
        return text.ToString();
    }
    static void Lan(NetRole role)
    {
        bool host = role == NetRole.Host;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        peer.Connect((IPEndPoint)listener.LocalEndpoint);
        var own = listener.AcceptTcpClient();
        listener.Stop();
        var made = Start(role);
        Set(made, "_useSteamTransport", false);
        if (host)
        {
            var seat = new NetNode.ClientConnection(own, 2);
            seat.TryCompleteHandshake();
            ((IDictionary)Get(made, "_clients"))[2] = seat;
        }
        else
        {
            Set(made, "_client", own);
            Set(made, "_stream", own.GetStream());
        }
        Set(made, "_hasRemote", true);
        LobbySession.MarkInRun();
        Quit();
        string heard = ReadAll(peer.GetStream(), 2000), what = $"LAN {role}";
        Clean(what);
        Finished(what);
        Check(heard.Split('\n').Count(l => l == (host ? "KICK" : "BYE")) == 1, $"{what}: the partner is told ({heard.Trim()})");
    }

    sealed class Events() : StreamReader(Stream.Null)
    {
        readonly System.Threading.Channels.Channel<string> lines = System.Threading.Channels.Channel.CreateUnbounded<string>();
        volatile bool closed;
    internal bool Closed => closed;
        internal void Feed(string line)
        {
            if (closed) throw new IOException("nobody reads the event pipe");
            lines.Writer.TryWrite(line);
        }
        public override async Task<string> ReadLineAsync() => await lines.Reader.ReadAsync();
        protected override void Dispose(bool disposing) => closed = true;
    }
    sealed class Commands() : StreamWriter(Stream.Null)
    {
        internal readonly ConcurrentQueue<WorkerCommand> Seen = new();
        internal readonly BlockingCollection<WorkerCommand> Pipe = new();
        public override void WriteLine(string json)
        {
            var command = Newtonsoft.Json.JsonConvert.DeserializeObject<WorkerCommand>(json);
            Seen.Enqueue(command);
            Pipe.Add(command);
        }
    }
    sealed class Answers(Events events) : StreamWriter(Stream.Null)
    {
        public override void WriteLine(string json) => events.Feed(json);
    }
    // The fallback process answers for its own SDK. One thread takes the commands in order with the real handler. A stop or an
    // event that nobody reads ends it, and its Steam client goes with it.
    const string FallbackEnd = "the end of the fallback process";
    static void FallbackProcess(NetRole role, Commands commands, Events events)
    {
        elsewhere = true;
        bool host = role == NetRole.Host;
        var handle = typeof(SteamP2PWorker).GetMethod("HandleOrderedCommand", All);
        var args = new object[] { null, new Answers(events), host ? "host" : "client", host ? 0UL : HostAccount, host ? Lobby : 0UL, true, new HashSet<ulong>() };
        try
        {
            while (args[5] is true)
            {
                args[0] = commands.Pipe.Take();
                handle.Invoke(null, args);
            }
        }
        catch (TargetInvocationException ex) { Console.WriteLine($"the fallback process ends: {ex.GetBaseException().Message}"); }
        done.TryAdd(FallbackEnd, Stopwatch.GetTimestamp());
    }
    static NetNode Forked(NetRole role, out Commands commands)
    {
        var made = Start(role);
        var bridge = Blank<SteamP2PWorkerBridge>();
        var events = new Events();
        var pipe = commands = new Commands();
        Set(bridge, "_commandSync", new object());
        Set(bridge, "_warnings", new ConcurrentQueue<string>());
        Set(bridge, "_sessionFailSteamIds", new ConcurrentQueue<ulong>());
        Set(bridge, "_readerCts", new CancellationTokenSource());
        Set(bridge, "_packets", System.Threading.Channels.Channel.CreateUnbounded<SteamP2PWorkerPacket>());
        Set(bridge, "_eventReader", events);
        Set(bridge, "_commandWriter", commands);
        Set(bridge, "<HostLobbyResult>k__BackingField", new SteamConnect.HostLobbyResult { Success = true, LobbyId = Lobby });
        Set(made, "_steamBridge", bridge);
        _ = (Task)Invoke(typeof(SteamP2PWorkerBridge), bridge, "EventReaderLoop", CancellationToken.None);
        new Thread(() => FallbackProcess(role, pipe, events)) { IsBackground = true }.Start();
        Seat(made, role);
        return made;
    }
    static void Fallback(NetRole role)
    {
        bool host = role == NetRole.Host;
        Forked(role, out var commands);
        LobbySession.MarkInRun();
        Quit();
        string what = $"fallback process {role}";
        Clean(what);
        Finished(what);
        SpinWait.SpinUntil(() => commands.Seen.Any(c => c.Type == "stop"), 1000);
        var seen = commands.Seen.Select(c => c.Type == "send" ? Encoding.UTF8.GetString(Convert.FromBase64String(c.Payload)).TrimEnd() : c.Type).ToList();
        Console.WriteLine($"commands to the fallback process: {string.Join(",", seen)}");
        Check(seen.IndexOf(host ? "KICK" : "BYE") is >= 0 and var said && seen.LastIndexOf("stop") > said, $"{what}: it sends the goodbye and is stopped after it");
    }

    public static int Run(string folder, string which)
    {
        Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(log).CreateLogger();
        gameThread = Environment.CurrentManagedThreadId;
        Fixture("Install");
        typeof(SessionTeardown).GetField("folder", All).SetValue(null, folder);
        InstallSdk();
        InstallQuit();
        switch (which)
        {
            case "host-run": Session(NetRole.Host, "run"); break;
            case "guest-run": Session(NetRole.Client, "run"); break;
            case "host-lobby": Session(NetRole.Host, "lobby"); break;
            case "guest-lobby": Session(NetRole.Client, "lobby"); break;
            case "guest-load": Session(NetRole.Client, "load"); break;
            case "host-alone": Session(NetRole.Host, "alone"); break;
            case "title": Title(); break;
            case "refused": Refused(); break;
            case "hung": Hung(); break;
            case "stalled-host": Stalled(NetRole.Host, 1400, 0); break;
            case "stalled-guest": Stalled(NetRole.Client, 1400, 0); break;
            case "stalled-short": Stalled(NetRole.Host, 1120, 0); break; // the goodbye goes out while the old wait was already at its end
            case "stalled-late": Stalled(NetRole.Client, 1900, 0); break;
            case "title-stalled": Stalled(NetRole.Host, 3000, -1); break;
            case "title-quit": Stalled(NetRole.Host, 1600, 500); break;
            case "title-quit-late": Stalled(NetRole.Client, 1600, 1050); break; // the first wait is over, its linger is not
            case "fallback-stalled-host": Stalled(NetRole.Host, 1400, 0, fallback: true); break;
            case "fallback-stalled-guest": Stalled(NetRole.Client, 1400, 0, fallback: true); break;
            case "fallback-title-stalled": Stalled(NetRole.Host, 3000, -1, fallback: true); break;
            case "fallback-title-quit": Stalled(NetRole.Client, 1600, 500, fallback: true); break;
            case "slow-log": SlowLog(); break;
            case "busy": Busy(); break;
            case "slow-close": SlowClose(never: false); break;
            case "no-close": SlowClose(never: true); break;
            case "late": LateCallers(); break;
            case "storm": Storm(); break;
            case "joining": Joining(); break;
            case "untaken": Untaken(hung: false); break;
            case "untaken-hung": Untaken(hung: true); break;
            case "pair-host": Pair(NetRole.Host, folder); break;
            case "pair-guest": Pair(NetRole.Client, folder); break;
            case "lan-host": Lan(NetRole.Host); break;
            case "lan-guest": Lan(NetRole.Client); break;
            case "fallback-host": Fallback(NetRole.Host); break;
            case "fallback-guest": Fallback(NetRole.Client); break;
            default: throw new ArgumentOutOfRangeException(nameof(which));
        }
        Console.WriteLine($"{which}: {(failures.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", failures))}");
        return failures.Count;
    }
}
