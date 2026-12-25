using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Steamworks;

public static partial class SteamLifecycleProbe
{

    // Exercise the real Steamworks.NET registration and callback dispatch without a native SDK.
    static int menuThread, createCalls, setupCalls, workerCalls, workerStops, badThread, pumps;
    static bool forceWorker, failWorker;
    static object? candidate;
    static readonly ManualResetEventSlim workerEntered = new(), workerRelease = new();
    const ulong MenuHandle = 73;

    static bool MenuAvailable(ref bool __result) { __result = !forceWorker; return false; }
    static bool MenuIp(ref string __result) { __result = "127.0.0.1"; return false; }
    static bool MenuCreate(ELobbyType __0, ref SteamAPICall_t __result)
    {
        if (Environment.CurrentManagedThreadId != menuThread) badThread++;
        Check(__0 == ELobbyType.k_ELobbyTypePrivate, "advertised a lobby before admission");
        createCalls++;
        __result = new SteamAPICall_t(MenuHandle);
        return false;
    }
    static bool MenuSetup(ref bool __result)
    {
        if (Environment.CurrentManagedThreadId != menuThread) badThread++;
        setupCalls++;
        __result = true;
        return false;
    }
    static bool NoNestedPump() { pumps++; throw new Exception("synchronous lobby pump"); }
    static bool MenuWorker(object[] __args, ref bool __result)
    {
        if (Environment.CurrentManagedThreadId == menuThread) { badThread++; return false; }
        int attempt = Interlocked.Increment(ref workerCalls);
        __result = attempt == 2;
        if (__result)
        {
            workerEntered.Set();
            Check(workerRelease.Wait(10000), "worker blocked the menu");
        }
        if (failWorker) __result = false;
        __args[5] = __result ? candidate! : null!;
        __args[6] = __result ? "" : "retry";
        return false;
    }
    static Action? publishMenu;
    static bool MenuPublish() { publishMenu!(); return false; }
    static bool MenuStop() { Interlocked.Increment(ref workerStops); return false; }

    static void DeliverLobby()
    {
        var dispatcher = typeof(SteamAPI).Assembly.GetType("Steamworks.CallbackDispatcher", true)!;
        var calls = (System.Collections.IDictionary)dispatcher.GetField("m_registeredCallResults", Static)!.GetValue(null)!;
        var bucket = (System.Collections.IList)calls[MenuHandle]!;
        Check(bucket?.Count == 1, "CallResult did not survive pending frames");
        var result = bucket![0]!;
        calls.Remove(MenuHandle);
        var data = new LobbyCreated_t { m_eResult = EResult.k_EResultOK, m_ulSteamIDLobby = 731UL };
        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<LobbyCreated_t>());
        try
        {
            Marshal.StructureToPtr(data, ptr, false);
            result.GetType().GetMethod("OnRunCallResult", Instance)!.Invoke(result, new object[] { ptr, false, MenuHandle });
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public static void OverlayMenu(object node, bool enabled)
    {
        var entry = node.GetType().Assembly.GetType("DeadCellsMultiplayerMod.ModEntry")!;
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dccm_overlay_join_fired.txt");
        Check(!System.IO.File.Exists(path), "fixture requires private empty temp");
        Environment.SetEnvironmentVariable("COOP_PROBE", enabled ? "1" : null);
        entry.GetMethod("OnGameLobbyJoinRequested", Static)!.Invoke(null, new object[] { default(GameLobbyJoinRequested_t) });
        object rich = default(GameRichPresenceJoinRequested_t);
        rich.GetType().GetField("m_rgchConnect_", Instance)!.SetValue(rich, new byte[256]);
        entry.GetMethod("OnGameRichPresenceJoinRequested", Static)!.Invoke(null, new[] { rich });
        Check(!System.IO.File.Exists(path), "diagnostic file written inside callback");
        var pump = entry.Assembly.GetType("DeadCellsMultiplayerMod.MainThreadPump")!;
        var queue = pump.GetField("_mainThreadQueue", Static)!.GetValue(null)!;
        object?[] item = { null };
        int actions = 0;
        while ((bool)queue.GetType().GetMethod("TryDequeue")!.Invoke(queue, item)!)
        {
            ((Action)Get(item[0]!, "Action"))();
            actions++;
        }
        Check(enabled ? actions > 0 && System.IO.File.Exists(path) : actions == 0 && !System.IO.File.Exists(path),
            "probe must gate the deferred diagnostic");
        Console.WriteLine($"probe={enabled} callbackWrites=0 queued={actions}");
    }

    public static void PollMenu(object node, string scenario)
    {
        PrepareShutdown(node);
        Install4(node);
        var mod = node.GetType().Assembly;
        Type ModType(string name) => mod.GetType("DeadCellsMultiplayerMod." + name, true)!;
        var session = ModType("LobbySession");
        var worker = ModType("SteamP2PWorkerBridge");
        var connect = ModType("SteamConnect");
        var h = new Harmony("TwinCells.Offline.Menu.Poll");
        void Patch(Type t, string name, string stub) => h.Patch(t.GetMethod(name, Static | Instance)!,
            prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), stub));
        Patch(ModType("ModEntry"), "EnsureSteamApiForNetworking", nameof(MenuAvailable));
        Patch(session, "GetTitleScreen", nameof(Skip));
        Patch(connect, "ResolveBestHostIp", nameof(MenuIp));
        Patch(connect, "RunWorkerSteamCallbacks", nameof(NoNestedPump));
        Patch(typeof(SteamMatchmaking), "CreateLobby", nameof(MenuCreate));
        foreach (var name in new[] { "SetLobbyJoinable", "SetLobbyType", "SetLobbyData" })
            Patch(typeof(SteamMatchmaking), name, nameof(MenuSetup));
        Patch(typeof(SteamFriends), "GetPersonaName", nameof(Skip));
        Patch(typeof(SteamUser), "GetSteamID", nameof(SteamUserId));
        Patch(typeof(Callback<P2PSessionRequest_t>), "Create", nameof(Skip));
        Patch(typeof(Callback<P2PSessionConnectFail_t>), "Create", nameof(Skip));
        Patch(worker, "TryStart", nameof(MenuWorker));
        Patch(worker, "Dispose", nameof(MenuStop));
        Patch(worker, "get_IsRunning", nameof(SteamAvailable));
        foreach (var name in new[] { "SteamBridgeLoop", "SteamKeepAliveLoop", "ConnectWithRetrySteamBridgeAsync" })
            Patch(node.GetType(), name, nameof(SkipReplay));

        menuThread = Environment.CurrentManagedThreadId;
        forceWorker = scenario.StartsWith("Worker");
        failWorker = scenario.Contains("Failure");
        bool host = !scenario.EndsWith("Client");
        bool cancel = scenario.Contains("Cancel"), replace = scenario.Contains("Replace");
        string role = host ? "Host" : "Client";
        var selected = Enum.Parse(Get(node, "_role").GetType(), role);
        Set(node, "_role", selected);
        Set(node, "_steamBridge", null);
        Set(node, "_steamHostId", new CSteamID(host ? 0UL : 202UL));
        session.GetProperty("NetRef", Static)!.SetValue(null, null);
        FieldInfo Field(string name) => session.GetField(name, Static)!;
        Field("_menuSelection").SetValue(null, selected);
        Field("_menuTransport").SetValue(null, Enum.Parse(Field("_menuTransport").FieldType, "Steam"));
        Field("_steamHostSteamId").SetValue(null, host ? 0UL : 202UL);
        candidate = EmptyBridge(node, "SteamP2PWorkerBridge");
        Set(candidate, "_commandSync", new object());
        Set(candidate, "_warnings", new ConcurrentQueue<string>());
        var lobby = Activator.CreateInstance(candidate.GetType().GetProperty("HostLobbyResult")!.PropertyType)!;
        lobby.GetType().GetProperty("Success")!.SetValue(lobby, true);
        lobby.GetType().GetProperty("LobbyId")!.SetValue(lobby, 731UL);
        Set(candidate, "<HostLobbyResult>k__BackingField", lobby);

        int published = 0, polls = 0;
        void Publish()
        {
            Check(Environment.CurrentManagedThreadId == menuThread, "published outside menu");
            published++;
            Call(node, "StartSteam" + role);
            session.GetProperty("NetRef", Static)!.SetValue(null, node);
        }
        var tick = session.GetMethod("TickMenu", Static)!.CreateDelegate<Action<double>>();
        Check(session.GetMethod("PollSteamMenuStart", Static) != null, "missing per-frame Steam start path");
        void Tick() { polls++; tick(1.0 / 60); }
        void Cancel()
        {
            if (replace)
                session.GetMethod("DeferSteamHandoff", Static)!.Invoke(null, new object[] { selected, (Action)Publish });
            else
                session.GetMethod("ResetSteamState", Static)!.Invoke(null, null);
            Tick();
        }
        // Use the real selection, generation and TickMenu wiring. Stub the title widgets
        // and substitute the managed node at the final UI publication boundary only.
        publishMenu = Publish;
        Patch(session, "PublishSteam" + role, nameof(MenuPublish));
        Patch(session, "PrepareSteamJoinConnectionUiOnly", nameof(Skip));
        Patch(session, "ApplySteamPersonaUsername", nameof(Skip));
        if (host)
            session.GetMethod("StartSteamHost", Static)!.Invoke(null, new object?[] { null,
                Enum.Parse(Field("_steamLobbyVisibility").FieldType, "FriendsOnly") });
        else
        {
            var entry = ModType("ModEntry");
            entry.GetProperty("Instance", Static)!.SetValue(null, RuntimeHelpers.GetUninitializedObject(entry));
            object join = Activator.CreateInstance(connect.GetNestedType("JoinLobbyResult", Static)!)!;
            join.GetType().GetProperty("HostSteamId")!.SetValue(join, 202UL);
            join.GetType().GetProperty("LobbyId")!.SetValue(join, 731UL);
            session.GetMethod("ApplySteamJoinResult", Static)!.Invoke(null, new object?[] {
                Field("_steamStartRequest").GetValue(null), null, true, join, true });
        }
        Check(Field("_steamPending").GetValue(null) != null, "selection bypassed per-frame staging");
        Check(SpinWait.SpinUntil(() => { Tick(); return forceWorker ? workerEntered.IsSet : createCalls > 0; }, 8000),
            "start did not reach SDK/second worker attempt");
        for (int i = 0; i < 5; i++) Tick();
        Check(published == 0 && setupCalls == 0 && Get(node, "_steamBridge") == null, "early publish");
        if (scenario.Contains("Before")) Cancel();
        if (forceWorker)
        {
            workerRelease.Set();
            if (replace)
            {
                // Supersede a completed but still unclaimed worker, before its first poll.
                var pending = Field("_steamPending").GetValue(null)!;
                Wait((Task)Get(Get(pending, "Start"), "_worker"));
            }
            Check(workerCalls == 2 && badThread == 0, "retry ran on menu thread");
        }
        else
        {
            DeliverLobby();
            Check(published == 0 && setupCalls == 0, "Steam callback published before poll");
        }
        if ((cancel || replace) && !scenario.Contains("Before")) Cancel();
        Tick();
        if (forceWorker)
            Check(SpinWait.SpinUntil(() => { Tick(); return failWorker ? Field("_steamPending").GetValue(null) == null :
                cancel || replace ? Volatile.Read(ref workerStops) > 0 : published > 0; }, 5000),
                "worker candidate was lost");
        int expected = cancel || replace || failWorker ? 0 : 1;
        Check(published == expected, "completion missed its first poll or a stale request published");
        Tick(); Tick();
        Check(published == expected && badThread == 0 && pumps == 0 && createCalls == (forceWorker ? 0 : 1),
            "duplicate start, nested pump or wrong owner");
        Check(setupCalls == (forceWorker ? 0 : expected * 13), "unexpected lobby metadata");
        Check((Get(node, "_steamBridge") != null) == (expected == 1), "bridge publication");
        Check(forceWorker ? workerStops == (failWorker ? 0 : 1 - expected) && (expected == 0 || ReferenceEquals(Get(node, "_steamBridge"), candidate))
            : leaves.Count == 1 - expected && (expected == 1 || leaves.TryPeek(out var id) && id == 731UL), "candidate cleanup");
        if (host || cancel || replace)
        {
            string? window = null;
            void Observe(string line)
            {
                if (line.Contains(" menuGapMsMax=")) { Check(window == null, "duplicate menu window"); window = line; }
            }
            mod.GetType("TwinCells.Diagnostics.PerfCounters")!.GetMethod("TryFlush", Static)!
                .Invoke(null, new object[] { (Action<string>)Observe, role, 5L * Stopwatch.Frequency });
            Check(window != null && window.Contains(" cancelCleanups=" + (cancel || replace ? 1 : 0)),
                "wrong cancellation accounting");
            if (host)
            {
                Check(!window!.Contains(" menuGapMsMax=0 "), "menu gap not sampled");
                Check(window.Contains(" lobbyReadyMs=0 ") == (expected == 0), "wrong readiness sample");
            }
            Console.WriteLine(window);
        }
        Console.WriteLine($"role={role} polls={polls} creates={createCalls} setup={setupCalls} retries={workerCalls} publishes={published} leaves={leaves.Count} stops={workerStops} wrongThread={badThread} nestedPumps={pumps}");
    }

    static ulong lobbyOwner;
    static bool loggedOn;
    static int presence;
    static bool LoggedOn(ref bool __result) { __result = loggedOn; return false; }
    static bool Owner(CSteamID __0, ref CSteamID __result) { __result = new CSteamID(__0.m_SteamID == 481UL ? lobbyOwner : 909UL); return false; }
    static bool Presence(string __0, string __1, ref bool __result) { if (__0 == "connect" && __1 == "+connect_lobby 731") presence++; __result = true; return false; }

    // The host keeps its run while its Steam client is offline for ten minutes. Steam has closed the lobby meanwhile.
    public static void LostLobby(object node)
    {
        PrepareShutdown(node);
        Set(node, "_cts", new CancellationTokenSource());
        var bridge = Native4(node);
        var mod = bridge.GetType().Assembly;
        Type ModType(string name) => mod.GetType("DeadCellsMultiplayerMod." + name, true)!;
        var session = ModType("LobbySession");
        var connect = ModType("SteamConnect");
        var h = new Harmony("TwinCells.Offline.Menu.LostLobby");
        void Patch(Type t, string name, string stub) => h.Patch(t.GetMethod(name, Static | Instance)!,
            prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), stub));
        Patch(ModType("ModEntry"), "EnsureSteamApiForNetworking", nameof(SteamAvailable));
        Patch(connect, "RunWorkerSteamCallbacks", nameof(NoNestedPump));
        Patch(typeof(SteamMatchmaking), "CreateLobby", nameof(MenuCreate));
        foreach (var name in new[] { "SetLobbyJoinable", "SetLobbyType", "SetLobbyData" }) Patch(typeof(SteamMatchmaking), name, nameof(MenuSetup));
        Patch(typeof(SteamMatchmaking), "GetLobbyOwner", nameof(Owner));
        Patch(typeof(SteamUser), "BLoggedOn", nameof(LoggedOn));
        Patch(typeof(SteamUser), "GetSteamID", nameof(SteamUserId));
        Patch(typeof(SteamFriends), "GetPersonaName", nameof(Skip));
        Patch(typeof(SteamFriends), "SetRichPresence", nameof(Presence));
        Patch(session, "GetTitleScreen", nameof(Skip));
        if (session.GetMethod("InWorld", Static) != null) Patch(session, "InWorld", nameof(Skip));
        menuThread = Environment.CurrentManagedThreadId;
        const ulong local = 909UL;
        Set(bridge, "<LocalSteamId>k__BackingField", local);
        var lobby = Activator.CreateInstance(bridge.GetType().GetProperty("HostLobbyResult")!.PropertyType)!;
        foreach (var (name, value) in new (string, object)[] { ("Success", true), ("LobbyId", 481UL), ("HostPort", 1234), ("HostIp", "127.0.0.1") })
            lobby.GetType().GetProperty(name)!.SetValue(lobby, value);
        Set(bridge, "<HostLobbyResult>k__BackingField", lobby);
        FieldInfo Field(string name) => session.GetField(name, Static)!;
        Field("_steamLobbyId").SetValue(null, 481UL);
        leaves.Clear();
        ulong Published() => (ulong)bridge.GetType().GetProperty("HostLobbyResult")!.GetValue(bridge)!.GetType().GetProperty("LobbyId")!
            .GetValue(bridge.GetType().GetProperty("HostLobbyResult")!.GetValue(bridge))!;
        var tick = session.GetMethod("TickMenu", Static)!.CreateDelegate<Action<double>>();
        // The packet reader samples every 5 s. Move its clock instead of waiting.
        void Sample()
        {
            Set(node, "_nextSteamStateTicks", 1L);
            Call(node, "SampleSteamState", bridge);
            for (int i = 0; i < 3; i++) tick(1.0 / 60);
        }
        loggedOn = true; lobbyOwner = local;
        Sample(); Sample(); Sample();
        Check(createCalls == 0, "a healthy lobby was replaced");
        loggedOn = false; lobbyOwner = 0;
        Sample(); Sample(); Sample();
        Check(createCalls == 0, "an offline client cannot make a lobby");
        loggedOn = true;
        Sample();
        Check(createCalls == 0, "one missing answer is no lost lobby");
        lobbyOwner = local; Sample(); lobbyOwner = 0; Sample();
        Check(createCalls == 0, "the count did not start again");
        Sample();
        Console.WriteLine($"lost lobby: creates={createCalls} published={Published()}");
        Check(createCalls == 1 && Published() == 481UL && setupCalls == 0, "the lost lobby was not noticed");
        Sample(); Sample();
        Check(createCalls == 1, "a second lobby was requested while the first is pending");
        DeliverLobby();
        tick(1.0 / 60);
        Check(SpinWait.SpinUntil(() => leaves.Count == 1, 3000) && leaves.TryPeek(out var left) && left == 481UL, "the old lobby was not left once");
        var notice = (session.GetField("_lobbyLine", Static) ?? Field("_pairNotice")).GetValue(null) as string;
        Console.WriteLine($"new lobby: published={Published()} session={Field("_steamLobbyId").GetValue(null)} code={Field("_steamLobbyCode").GetValue(null)} presence={presence} setup={setupCalls} badThread={badThread} notice={notice}");
        Check(Published() == 731UL && Equals(Field("_steamLobbyId").GetValue(null), 731UL) && ((string)Field("_steamLobbyCode").GetValue(null)!).Length > 0 &&
            presence == 1 && setupCalls == 13 && badThread == 0 && pumps == 0, "the new lobby was not published for the live session");
        Check(notice?.Contains("lobby", StringComparison.OrdinalIgnoreCase) == true, "the host was not told");
        Check(ReferenceEquals(session.GetProperty("NetRef", Static)!.GetValue(null), node) && !(bool)bridge.GetType().GetProperty("_disposed", Instance)!.GetValue(bridge)!,
            "the live session was replaced");
        Sample(); Sample();
        Check(createCalls == 1, "the new lobby was replaced again");
    }

    static Task Retirement(Type bridge) => (Task)bridge.GetProperty("PendingRetirement", Static)!.GetValue(null)!;

    public static void RejectedHandoff(object oldNode, object replacement, bool absent)
    {
        PrepareShutdown(oldNode);
        PrepareShutdown(replacement);
        var client = Enum.Parse(Get(oldNode, "_role").GetType(), "Client");
        Set(oldNode, "_role", client);
        var old = Native4(oldNode);
        Set(old, "_hostSteamId", 202UL);
        Set(oldNode, "_steamHostId", new CSteamID(202));
        var bridge = old.GetType();
        var mod = bridge.Assembly;
        PatchSteamFactories(mod);
        sessionPresent = true;
        incomingControl = Encoding.UTF8.GetBytes("KICK\n");
        int oldCloses = 0, newCloses = 0, callerCloses = 0;
        bool release = false, joined = false;
        int caller = Environment.CurrentManagedThreadId;
        sdkClose = id =>
        {
            Check(id == 202, "close targeted another account");
            if (Environment.CurrentManagedThreadId == caller) Interlocked.Increment(ref callerCloses);
            if (Volatile.Read(ref joined)) { Interlocked.Increment(ref newCloses); return true; }
            Interlocked.Increment(ref oldCloses);
            if (!Volatile.Read(ref release)) return false;
            Interlocked.Exchange(ref incomingControl, null);
            sessionPresent = false;
            return !absent; // In the absence case only the SDK state query can confirm closure.
        };
        ((IDisposable)oldNode).Dispose();
        var pending = Retirement(bridge);
        var start = bridge.GetMethod("TryStartClient", Static)!;
        object?[] args = { new CSteamID(202), null, null };
        using var entered = new ManualResetEventSlim();
        var factory = Task.Run(() =>
        {
            entered.Set();
            Check((bool)start.Invoke(null, args)!, "replacement client factory failed");
            Volatile.Write(ref joined, true);
        });
        Check(entered.Wait(3000) && SpinWait.SpinUntil(() => Volatile.Read(ref oldCloses) >= 2, 3000),
            "factory and rejected SDK close did not overlap");
        bool early = factory.Wait(200);
        bool fenced = !pending.IsCompleted && ReferenceEquals(bridge.GetField("s_sdkOwner", Static)!.GetValue(null), old);
        Volatile.Write(ref release, true);
        Wait(factory);
        Wait(pending);
        var next = args[1]!;
        Set(replacement, "_steamBridge", next);
        Set(replacement, "_role", client);
        Set(replacement, "_steamHostId", new CSteamID(202));
        Set(replacement, "_hasRemote", false);
        Set(replacement, "ID", 0);
        mod.GetType("DeadCellsMultiplayerMod.LobbySession")!.GetProperty("NetRef", Static)!.SetValue(null, replacement);
        object?[] read = { null };
        string stale = string.Empty;
        if ((bool)Call(next, "TryReadPacket", read)!)
        {
            stale = (string)read[0]!.GetType().GetField("Payload")!.GetValue(read[0])!;
            Wait((Task)Call(replacement, "ProcessIncomingSteamPayloadAsync", stale, 1, null, CancellationToken.None)!);
            Check(Call(replacement, "RunOneReceive", false) is string, "old KICK missed real ingress");
            DrainBridge(next);
        }
        incomingPeer = 202;
        bool fresh = (bool)Call(next, "TryReadPacket", read)! &&
            (string)read[0]!.GetType().GetField("Payload")!.GetValue(read[0])! == "x";
        Console.WriteLine($"handoff: confirmation={(absent ? "absent" : "accepted")} ownerFenced={fenced} startedEarly={early} oldCloses={oldCloses} callerCloses={callerCloses} unreadOldControl={stale.TrimEnd()} replacementCloses={newCloses} firstFreshPacket={fresh}");
        Check(fenced && !early && oldCloses >= 3 && callerCloses == 0 && stale.Length == 0 && newCloses == 0 && fresh,
            "unconfirmed Steam close released the replacement join");
        ((IDisposable)next).Dispose();
        Wait(Retirement(bridge));
    }

    static readonly ManualResetEventSlim allowPreparation = new(), prepared = new();
    static int initCaller, preparationThread, preparations, callerPreparations;
    static double preparationMs;
    static object? hostBridge;

    public static void BeforePreparation(out long __state)
    {
        preparationThread = Environment.CurrentManagedThreadId;
        Interlocked.Increment(ref preparations);
        if (preparationThread == initCaller) Interlocked.Increment(ref callerPreparations);
        else Check(allowPreparation.Wait(5000), "host startup held the preparation worker");
        __state = Stopwatch.GetTimestamp();
    }
    public static void AfterPreparation(long __state)
    {
        preparationMs = Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
        prepared.Set();
    }
    public static bool StubHostStart(object[] __args, ref bool __result)
    {
        __args[3] = hostBridge!; __args[4] = string.Empty; __result = true; return false;
    }

    public static void StartupPreparation(object live, object peer, bool sampleHost)
    {
        PrepareShutdown(live);
        Register(live, peer);
        hostBridge = Native4(live);
        var node = live.GetType();
        var mod = node.Assembly;
        var entry = mod.GetType("DeadCellsMultiplayerMod.ModEntry")!;
        var session = mod.GetType("DeadCellsMultiplayerMod.LobbySession")!;
        var lobby = session.GetField("_steamLobbyId", Static)!;
        var seed = mod.GetType("DeadCellsMultiplayerMod.GameDataSync")!.GetField("Seed", Static)!;
        var sent = mod.GetType("DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics")!.GetField("_sentLines", Static)!;
        lobby.SetValue(null, 731UL);
        seed.SetValue(null, 514);
        var traffic = sent.GetValue(null);
        int sdkCalls = 0;
        sdkSend = (_, _, _) => { Interlocked.Increment(ref sdkCalls); return false; };
        sdkClose = _ => { Interlocked.Increment(ref sdkCalls); return false; };
        var h = new Harmony("TwinCells.Offline.Fix6.Startup");
        HarmonyMethod Stub(string name) => new(typeof(SteamLifecycleProbe), name);
        void Patch(Type type, string name, string stub) => h.Patch(type.GetMethod(name, Static | Instance)!, prefix: Stub(stub));
        Patch(entry, "TryEnsureSteamApiInitialized", nameof(Skip));
        Patch(entry, "TryParseConnectLobbyFromCommandLine", nameof(Skip));
        Patch(session, "SetRole", nameof(Skip));
        h.Patch(node.GetMethod("WarmMenuExit", Static)!, prefix: Stub(nameof(BeforePreparation)), postfix: Stub(nameof(AfterPreparation)));
        if (sampleHost)
        {
            var lobbyResult = Activator.CreateInstance(hostBridge.GetType().GetProperty("HostLobbyResult")!.PropertyType)!;
            lobbyResult.GetType().GetProperty("Success")!.SetValue(lobbyResult, true);
            Set(hostBridge, "<HostLobbyResult>k__BackingField", lobbyResult);
            Patch(hostBridge.GetType(), "TryStartHost", nameof(StubHostStart));
            Patch(mod.GetType("DeadCellsMultiplayerMod.SteamP2PWorkerBridge")!, "TryStart", nameof(Skip));
            Patch(mod.GetType("DeadCellsMultiplayerMod.SteamConnect")!, "ResolveBestHostIp", nameof(Skip));
            Patch(node, "SteamBridgeLoop", nameof(SkipReplay));
            Patch(node, "SteamKeepAliveLoop", nameof(SkipReplay));
        }
        var init = entry.GetMethod("OnGameEndInit")!.CreateDelegate<Action>(RuntimeHelpers.GetUninitializedObject(entry));
        initCaller = Environment.CurrentManagedThreadId;
        long begin = Stopwatch.GetTimestamp();
        init();
        double initMs = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        init();
        if (sampleHost)
        {
            var start = node.GetMethod("StartSteamHost", Instance)!.CreateDelegate<Action>(live);
            begin = Stopwatch.GetTimestamp();
            start();
            Console.WriteLine(FormattableString.Invariant($"host startup: stubTransportCallerMs={Stopwatch.GetElapsedTime(begin).TotalMilliseconds:F3} warmupCallerCalls={callerPreparations}"));
            Check(ReferenceEquals(Get(live, "_steamBridge"), hostBridge), "managed host start failed");
        }
        allowPreparation.Set();
        Check(prepared.Wait(5000), "game initialization did not queue menu preparation");
        bool preserved = Equals(lobby.GetValue(null), 731UL) && Equals(seed.GetValue(null), 514) &&
            Equals(sent.GetValue(null), traffic) && ReferenceEquals(session.GetProperty("NetRef", Static)!.GetValue(null), live) &&
            ReferenceEquals(hostBridge.GetType().GetField("s_sdkOwner", Static)!.GetValue(null), hostBridge) && !Retired(peer);
        Console.WriteLine(FormattableString.Invariant($"initialization: callerMs={initMs:F3} callerThread={initCaller} preparationThread={preparationThread} preparationMs={preparationMs:F3} preparations={preparations} sdkCalls={sdkCalls} lobbyLeaves={leaves.Count} liveStatePreserved={preserved}"));
        Check(preparations == 1 && callerPreparations == 0 && preserved && sdkCalls == 0 && leaves.IsEmpty,
            "preparation was duplicated, ran on the caller or touched the live session");
    }

    static ulong invited;
    static bool ResolveInvited(object[] __args, ref bool __result)
    {
        var join = Activator.CreateInstance(resolved!)!;
        resolved!.GetProperty("Success")!.SetValue(join, true);
        resolved.GetProperty("LobbyId")!.SetValue(join, invited);
        resolved.GetProperty("HostSteamId")!.SetValue(join, 303UL);
        __args[1] = join;
        __result = true;
        return false;
    }
    static Type? resolved;
    static bool StartNetworkStub(object?[] __args, ref bool __result)
    {
        // The first call only schedules the transport. Publish as PollSteamMenuStart would.
        __result = __args[2] == null;
        if (!__result) scheduled = __args[2];
        return false;
    }
    static object? scheduled;

    // The guest waits in lobby 481, which it entered from the in-game friend list. An accepted invite (or
    // hosting) replaces that node. The old lobby is left once, on a worker, and never the new one.
    public static void LobbySwap(object oldNode, bool hosts, bool same)
    {
        PrepareShutdown(oldNode);
        var mod = oldNode.GetType().Assembly;
        var entry = mod.GetType("DeadCellsMultiplayerMod.ModEntry")!;
        var session = mod.GetType("DeadCellsMultiplayerMod.LobbySession")!;
        var connect = mod.GetType("DeadCellsMultiplayerMod.SteamConnect")!;
        resolved = connect.GetNestedType("JoinLobbyResult", Static)!;
        var instance = RuntimeHelpers.GetUninitializedObject(entry);
        Set(instance, "_ready", true);
        entry.GetProperty("Instance", Static)!.SetValue(null, instance);
        entry.GetField("_net", Static)!.SetValue(null, oldNode);
        Set(oldNode, "_cts", new CancellationTokenSource());
        var role = Get(oldNode, "_role").GetType();
        Set(oldNode, "_role", Enum.Parse(role, "Client"));
        Set(Native4(oldNode), "_hostSteamId", 202UL);
        sdkClose = _ => true;
        leaves.Clear();
        FieldInfo Field(string name) => session.GetField(name, Static)!;
        var lobby = Field("_steamLobbyId");
        lobby.SetValue(null, 481UL);
        Field("_menuTransport").SetValue(null, Enum.Parse(Field("_menuTransport").FieldType, "Steam"));
        Field("_menuSelection").SetValue(null, Enum.Parse(role, "Client"));
        var titleType = session.GetMethod("GetTitleScreen", Static)!.ReturnType;
        var title = RuntimeHelpers.GetUninitializedObject(titleType);
        session.GetMethod("StoreTitleScreen", Static)!.Invoke(null, new[] { title });
        var h = new Harmony("TwinCells.Offline.Menu.Swap");
        void Patch(Type t, string name, string stub) => h.Patch(t.GetMethod(name, Static | Instance)!,
            prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), stub));
        foreach (var name in new[] { "PrepareSteamJoinConnectionUiOnly", "ApplySteamPersonaUsername", "ShowClientWaitingMenu", "BeginSteamHost" })
            Patch(session, name, nameof(Skip));
        Patch(mod.GetType("DeadCellsMultiplayerMod.MultiplayerModUI.Connection._ConnectionUI")!, "ShouldAutoHideConnectionUI", nameof(Skip));
        Patch(connect, "TryResolveJoinEndpointFromLobbyId", nameof(ResolveInvited));
        Patch(session, "StartNetwork", nameof(StartNetworkStub));
        var pump = mod.GetType("DeadCellsMultiplayerMod.MainThreadPump")!;
        var queue = pump.GetField("_mainThreadQueue", Static)!.GetValue(null)!;
        void Pump()
        {
            object?[] item = { null };
            while ((bool)queue.GetType().GetMethod("TryDequeue")!.Invoke(queue, item)!)
                (Get(item[0]!, "Action") as Action)?.Invoke();
        }
        object gate = entry.GetField("s_steamCallbackPumpLock", Static)!.GetValue(null)!;
        int menu = Environment.CurrentManagedThreadId;
        ulong next = same ? 481UL : 731UL;
        // Park the SDK gate, as a slow callback pump would. The menu thread must not wait for LeaveLobby.
        using var parked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pumpThread = new Thread(() => { lock (gate) { parked.Set(); release.Wait(5000); } }) { IsBackground = true };
        long started;
        if (hosts)
        {
            Field("_menuSelection").SetValue(null, Enum.Parse(role, "Host"));
            pumpThread.Start(); parked.Wait(2000);
            started = Stopwatch.GetTimestamp();
            session.GetMethod("StartSteamHost", Static)!.Invoke(null, new[] { title, Enum.Parse(Field("_steamLobbyVisibility").FieldType, "FriendsOnly") });
        }
        else
        {
            invited = next;
            session.GetMethod("HandleSteamOverlayJoinRequest", Static)!.Invoke(null, new object[] { next });
            Check(Equals(lobby.GetValue(null), 481UL), "the lookup dropped the previous lobby id");
            Check(SpinWait.SpinUntil(() => ((System.Collections.ICollection)queue).Count > 0, 3000), "the invite was not resolved");
            pumpThread.Start(); parked.Wait(2000);
            started = Stopwatch.GetTimestamp();
            Pump();
        }
        double callerMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        bool heldLeave = leaves.IsEmpty;
        bool detached = entry.GetField("_net", Static)!.GetValue(null) == null;
        if (!hosts)
        {
            release.Set();
            Check(SpinWait.SpinUntil(() => !leaves.IsEmpty, 3000), "the replaced guest never left its lobby");
            // The bridge of the old node retires first. Then the new lobby is published.
            SpinWait.SpinUntil(() => { Pump(); return scheduled != null; }, 5000);
            Check(scheduled != null, "the selected join did not start");
            session.GetMethod("PublishSteamClient", Static)!.Invoke(null, new[] { title, scheduled });
        }
        if (same)
        {
            // An invite to the lobby the guest already waits in. A worker that runs only after the
            // same id is published again must not take the guest out of it.
            var late = (Action)session.GetMethod("TakeSteamCleanup", Static)!.Invoke(null, new object[] { 0UL })!;
            lobby.SetValue(null, next);
            late();
        }
        release.Set();
        pumpThread.Join(3000);
        SpinWait.SpinUntil(() => leaves.Count > 1, 300);
        Console.WriteLine(FormattableString.Invariant($"swap toHost={hosts} same={same}: leaves=[{string.Join(",", leaves)}] published={lobby.GetValue(null)} detached={detached} callerMs={callerMs:F1} leftWhileSdkBusy={!heldLeave}"));
        Check(detached && heldLeave && callerMs < 1000, "the menu thread waited for Steam or left inline");
        Check(leaves.Count == 1 && leaves.TryPeek(out var id) && id == 481UL, "LeaveLobby must run once for the replaced lobby only");
        Check(hosts || Equals(lobby.GetValue(null), next), "the selected lobby id was lost");
    }

    public static void TitleHandoff(object oldNode, bool host, bool cancel)
    {
        PrepareShutdown(oldNode);
        var node = oldNode.GetType();
        node.GetMethod("WarmMenuExit", Static)!.Invoke(null, null);
        var mod = node.Assembly;
        var entry = mod.GetType("DeadCellsMultiplayerMod.ModEntry")!;
        var instance = RuntimeHelpers.GetUninitializedObject(entry);
        Set(instance, "_ready", true);
        entry.GetProperty("Instance", Static)!.SetValue(null, instance);
        entry.GetField("_net", Static)!.SetValue(null, oldNode);
        Set(oldNode, "_cts", new CancellationTokenSource());
        var role = Get(oldNode, "_role").GetType();
        Set(oldNode, "_role", Enum.Parse(role, host ? "Client" : "Host"));
        var old = Native4(oldNode);
        Set(old, "_hostSteamId", host ? 202UL : 0UL);
        if (!host) ((ConcurrentDictionary<ulong, byte>)Get(old, "_acceptedPeers"))[202] = 0;
        var bridge = old.GetType();
        PatchSteamFactories(mod);
        testLobby = Activator.CreateInstance(bridge.GetProperty("HostLobbyResult")!.PropertyType)!;
        testLobby.GetType().GetProperty("Success")!.SetValue(testLobby, true);
        var session = mod.GetType("DeadCellsMultiplayerMod.LobbySession")!;
        var selected = Enum.Parse(role, host ? "Host" : "Client");
        session.GetField("_menuSelection", Static)!.SetValue(null, selected);
        var transport = session.GetField("_menuTransport", Static)!;
        transport.SetValue(null, Enum.Parse(transport.FieldType, "Steam"));
        using var closing = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        sdkClose = _ => { closing.Set(); Thread.Sleep(150); closed.Set(); return true; };
        object? next = null;
        int starts = 0;
        double factoryMs = 0;
        void Start()
        {
            var factory = bridge.GetMethod(host ? "TryStartHost" : "TryStartClient", Static)!;
            object?[] args = host ? new object?[] { 12345, "127.0.0.1", Enum.ToObject(factory.GetParameters()[2].ParameterType, 0), null, null }
                : new object?[] { new CSteamID(202), null, null };
            long begin = Stopwatch.GetTimestamp();
            Check((bool)factory.Invoke(null, args)!, "deferred factory failed");
            factoryMs = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            next = args[^2];
            starts++;
        }
        Check(Retirement(bridge).IsCompleted, "old owner already retiring");
        var defer = session.GetMethod("DeferSteamHandoff", Static)!;
        long startTime = Stopwatch.GetTimestamp();
        bool deferred = (bool)defer.Invoke(null, new object[] { selected, (Action)Start })!;
        if (!deferred)
        {
            // Same fallback as the title's StartHostCore/StartClientCore on d30bc8c.
            ((IDisposable)oldNode).Dispose();
            Start();
        }
        double callerMs = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
        bool returnedBeforeClose = !closed.IsSet;
        bool detached = entry.GetField("_net", Static)!.GetValue(null) == null &&
            session.GetProperty("NetRef", Static)!.GetValue(null) == null;
        if (cancel) session.GetMethod("ResetSteamState", Static)!.Invoke(null, null);
        Check(closing.Wait(3000) && closed.Wait(3000), "old owner never closed");
        if (deferred)
        {
            var pump = mod.GetType("DeadCellsMultiplayerMod.MainThreadPump")!;
            var queue = pump.GetField("_mainThreadQueue", Static)!.GetValue(null)!;
            var dequeue = queue.GetType().GetMethod("TryDequeue")!;
            object?[] item = { null };
            Check(SpinWait.SpinUntil(() => (bool)dequeue.Invoke(queue, item)!, 3000), "deferred start never reached the menu");
            ((Action)Get(item[0]!, "Action"))();
        }
        Console.WriteLine(FormattableString.Invariant($"title replacement: role={selected} cancel={cancel} injectedCloseMs=150 callerMs={callerMs:F3} deferred={deferred} detached={detached} returnedBeforeClose={returnedBeforeClose} starts={starts} resumedFactoryMs={factoryMs:F3}"));
        Check(deferred && detached && returnedBeforeClose && callerMs < 100 && starts == (cancel ? 0 : 1), "title factory crossed the close hold");
        if (next is IDisposable disposable) { disposable.Dispose(); Wait(Retirement(bridge)); }
    }
}
