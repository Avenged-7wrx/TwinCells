using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Steamworks;

public static partial class SteamLifecycleProbe
{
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
