using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Steamworks;

public static partial class SteamLifecycleProbe
{
    static Func<ulong, string, EP2PSend, bool> sdkSend = (_, _, _) => true;
    static Func<ulong, bool> sdkClose = _ => true;
    static bool sessionPresent;
    static ulong incomingPeer;
    static byte[]? incomingControl;
    public static bool Available4(ref uint __0, int __1, ref bool __result)
    {
        if (Volatile.Read(ref incomingControl) is byte[] control)
        {
            __0 = (uint)control.Length; __result = __1 == 1; return false;
        }
        __0 = 1; __result = incomingPeer != 0; return false;
    }
    public static bool Read4(byte[] __0, ref uint __2, ref CSteamID __3, int __4, ref bool __result)
    {
        if (__4 == 1 && Interlocked.Exchange(ref incomingControl, null) is byte[] control)
        {
            control.CopyTo(__0, 0);
            __2 = (uint)control.Length; __3 = new CSteamID(202); __result = true; return false;
        }
        __0[0] = (byte)'x'; __2 = 1; __3 = new CSteamID(incomingPeer); __result = incomingPeer != 0;
        incomingPeer = 0; return false;
    }
    static readonly ConcurrentQueue<ulong> leaves = new();
    static bool patched;
    public static bool Send4(CSteamID __0, byte[] __1, EP2PSend __3, ref bool __result)
    {
        __result = sdkSend(__0.m_SteamID, Encoding.UTF8.GetString(__1).TrimEnd(), __3);
        return false;
    }
    public static bool Close4(CSteamID __0, ref bool __result) { __result = sdkClose(__0.m_SteamID); return false; }
    public static bool State4(ref bool __result) { __result = sessionPresent; return false; }
    public static bool Leave4(CSteamID __0) { leaves.Enqueue(__0.m_SteamID); return false; }

    static void Install4(object node)
    {
        if (patched) return;
        var harmony = new Harmony("TwinCells.Offline.Fix4");
        void Patch(Type t, string name, string stub) => harmony.Patch(t.GetMethod(name, Static)!,
            prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), stub) { priority = Priority.First });
        Patch(typeof(SteamNetworking), "SendP2PPacket", nameof(Send4));
        Patch(typeof(SteamNetworking), "CloseP2PSessionWithUser", nameof(Close4));
        Patch(typeof(SteamNetworking), "GetP2PSessionState", nameof(State4));
        Patch(typeof(SteamNetworking), "IsP2PPacketAvailable", nameof(Available4));
        Patch(typeof(SteamNetworking), "ReadP2PPacket", nameof(Read4));
        Patch(typeof(SteamMatchmaking), "LeaveLobby", nameof(Leave4));
        Patch(typeof(SteamAPI), "RunCallbacks", nameof(Skip));
        Patch(typeof(SteamFriends), "ClearRichPresence", nameof(Skip));
        harmony.Patch(node.GetType().GetMethod("SendInitialStateToSteamClient", Instance)!,
            prefix: new HarmonyMethod(typeof(SteamLifecycleProbe), nameof(SkipReplay)));
        installed = true; // Native() shares the same managed SDK entry points.
        patched = true;
    }

    static object Native4(object node)
    {
        Install4(node);
        var bridge = Native(node);
        Set(bridge, "_role", Get(node, "_role"));
        return bridge;
    }

    static void Register(object node, object peer)
    {
        int id = (int)peer.GetType().GetProperty("AssignedId")!.GetValue(peer)!;
        ulong account = ((CSteamID)peer.GetType().GetProperty("SteamId")!.GetValue(peer)!).m_SteamID;
        ((IDictionary)Get(node, "_steamClients"))[id] = peer;
        ((IDictionary)Get(node, "_steamClientIdsBySteam"))[account] = id;
        ((HashSet<int>)Get(node, "_usedClientIds")).Add(id);
    }

    public static void WarmHostExit(object node)
    {
        Install4(node);
        var mod = node.GetType().Assembly;
        var session = mod.GetType("DeadCellsMultiplayerMod.LobbySession")!;
        var lobby = session.GetField("_steamLobbyId", Static)!;
        var seed = mod.GetType("DeadCellsMultiplayerMod.GameDataSync")!.GetField("Seed", Static)!;
        var traffic = mod.GetType("DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics")!.GetField("_sentLines", Static)!;
        var owner = mod.GetType("DeadCellsMultiplayerMod.SteamP2PInProcessBridge")!.GetField("s_sdkOwner", Static)!;
        var published = session.GetProperty("NetRef", Static)!;
        var liveOwner = owner.GetValue(null);
        int sdk = 0;
        sdkSend = (_, _, _) => { Interlocked.Increment(ref sdk); return false; };
        sdkClose = _ => { Interlocked.Increment(ref sdk); return false; };
        leaves.Clear();
        var previousLobby = lobby.GetValue(null);
        var previousSeed = seed.GetValue(null);
        try
        {
            lobby.SetValue(null, 731UL); seed.SetValue(null, 514);
            var lines = traffic.GetValue(null);
            node.GetType().GetMethod("WarmMenuExit", Static)!.Invoke(null, null);
            Check(sdk == 0 && leaves.IsEmpty && Equals(lines, traffic.GetValue(null)) &&
                Equals(731UL, lobby.GetValue(null)) && Equals(514, seed.GetValue(null)) &&
                ReferenceEquals(node, published.GetValue(null)) && ReferenceEquals(liveOwner, owner.GetValue(null)),
                "host warm-up changed the active session");
            Console.WriteLine("host warm-up: SDK sends/closes=0 lobby leaves=0 traffic, seed, lobby, owner and NetRef preserved");
        }
        finally { lobby.SetValue(null, previousLobby); seed.SetValue(null, previousSeed); }
    }

    public static bool Menu4(object node, object peer, string line, int delay, bool warmup, bool holdCache)
    {
        PrepareShutdown(node);
        bool host = line.StartsWith("KICK", StringComparison.Ordinal);
        if (host) Register(node, peer);
        else
        {
            Set(node, "_role", Enum.Parse(Get(node, "_role").GetType(), "Client"));
            Set(node, "_hasRemote", true);
            Set(node, "_steamHostId", new CSteamID(202));
        }
        var bridge = Native4(node);
        if (!host) Set(bridge, "_hostSteamId", 202UL);
        var session = node.GetType().Assembly.GetType("DeadCellsMultiplayerMod.LobbySession")!;
        session.GetField("_steamLobbyId", Static)!.SetValue(null, 481UL);
        var reset = session.GetMethod("ResetSteamState", Static)!.CreateDelegate<Action>();
        var control = node.GetType().GetMethod("SendControlAndFlush")!.CreateDelegate<Action<string, int>>(node);
        using var entered = new ManualResetEventSlim();
        using var start = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        leaves.Clear();
        int finalCount = 0, earlyLeave = 0;
        void Hold() { entered.Set(); Check(release.Wait(4000), "parked SDK timed out"); }
        sdkSend = (_, text, _) =>
        {
            if (text == "hold-before")
            {
                if (holdCache) lock (Get(node, "_hostCacheSync")) Hold();
                else Hold();
            }
            if (text == line.TrimEnd())
            {
                if (!leaves.IsEmpty) Interlocked.Exchange(ref earlyLeave, 1);
                Interlocked.Increment(ref finalCount);
            }
            return true;
        };
        sdkClose = _ => true;
        Check(Send(bridge, 202, "hold-before") && entered.Wait(3000), "SDK head did not park");
        var releaser = new Thread(() => { start.Wait(); Thread.Sleep(delay); release.Set(); }) { IsBackground = true };
        releaser.Start();
        start.Set();
        long begin = Stopwatch.GetTimestamp();
        control(line, 500);
        double enqueued = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        ((IDisposable)node).Dispose();
        double detached = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        reset();
        double elapsed = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        releaser.Join();
        ((Task)Call(Get(bridge, "_outbound"), "WhenDrained")!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(SpinWait.SpinUntil(() => leaves.Contains(481UL), 3000), "captured lobby never left");
        Console.WriteLine(FormattableString.Invariant(
            $"menu {(warmup ? "warmup" : "sample")} {line.Replace("\n", "\\n")} SDK hold={delay} ms caller={elapsed:F3} ms enqueue={enqueued:F3} ms throughDispose={detached:F3} ms cacheHeld={holdCache} sdkFinal={finalCount} lobbyLeaves={leaves.Count} leftBeforeFinal={earlyLeave}"));
        return (warmup || elapsed < 1) && finalCount == 1 && leaves.Count == 1 && earlyLeave == 0;
    }

    public static bool Recovery4(object node, object peer, string scenario)
    {
        var bridge = Native4(node);
        Register(node, peer);
        var active = (IDictionary)Get(node, "_steamClients");
        var addresses = (IDictionary)Get(node, "_steamClientIdsBySteam");
        var slots = (HashSet<int>)Get(node, "_usedClientIds");
        var handler = node.GetType().GetMethod("OnReliableSteamWriteFailed", Instance)!;
        Call(bridge, "SetReliableFailureHandler", handler.CreateDelegate(typeof(Action<ulong>), node));
        var attempts = new ConcurrentQueue<string>();
        var accepted = new ConcurrentQueue<string>();
        int closeCalls = 0, tries = 0;
        sessionPresent = scenario is "retry close" or "unconfirmed close";
        sdkClose = _ => Interlocked.Increment(ref closeCalls) > 1 && scenario == "retry close";
        sdkSend = (_, text, mode) =>
        {
            attempts.Enqueue(text + "/" + mode);
            if (text.StartsWith("PING", StringComparison.Ordinal)) return false;
            if (text == "MOBDIE|first" && (Interlocked.Increment(ref tries) == 1 || scenario != "recover")) return false;
            accepted.Enqueue(text);
            return true;
        };
        bool Rejoin() => (bool)Call(node, "TryGetOrRegisterSteamClient", new CSteamID(202), null)!;
        void Drain() => ((Task)Call(bridge, "WhenDrained")!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        try
        {
            if (scenario == "keepalive") Call(node, "TrySendSteamKeepAlive");
            else
            {
                ((Task)Call(node, "BroadcastLineSafe", "MOBDIE|first")!).GetAwaiter().GetResult();
                ((Task)Call(node, "BroadcastLineSafe", "MOBDIE|next")!).GetAwaiter().GetResult();
            }
            Drain();
            var retiring = scenario is "absent" or "retry close" or "unconfirmed close";
            if (retiring || (scenario == "keepalive" && attempts.Any(x => x.EndsWith("/k_EP2PSendReliable"))))
                SpinWait.SpinUntil(() => Volatile.Read(ref closeCalls) > 0, 1000);
            bool released = SpinWait.SpinUntil(() => { lock (Get(node, "_clientsLock")) return !addresses.Contains(202UL) && !slots.Contains(2); }, retiring ? 1200 : 0);
            bool retired = (bool)peer.GetType().GetProperty("Retired")!.GetValue(peer)!;
            bool rejoined = Rejoin() && Rejoin();
            bool same = ReferenceEquals(active[2], peer);
            if (retiring && rejoined && !same)
            {
                ((Task)Call(node, "BroadcastLineSafe", "MOBDIE|rejoined")!).GetAwaiter().GetResult();
                Drain();
            }
            Console.WriteLine($"{scenario}: attempts={string.Join(",", attempts)} accepted={string.Join(",", accepted)} sdkCloses={closeCalls} retired={retired} released={released} rejoin={rejoined} samePeer={same}");
            return scenario switch
            {
                "keepalive" => attempts.Count == 1 && attempts.Single().EndsWith("/k_EP2PSendUnreliable") && !retired && same,
                "recover" => tries == 2 && accepted.SequenceEqual(new[] { "MOBDIE|first", "MOBDIE|next" }) && !retired && same,
                "unconfirmed close" => tries == 3 && accepted.IsEmpty && retired && !released && !rejoined && (bool)bridge.GetType().GetProperty("IsRunning")!.GetValue(bridge)!,
                _ => tries == 3 && accepted.SequenceEqual(new[] {"MOBDIE|rejoined"}) && retired && released &&
                    rejoined && !same && slots.SetEquals(new[] {2})
            };
        }
        finally { ((IDisposable)bridge).Dispose(); }
    }

    public static bool ClientKeepalive4(object node)
    {
        Set(node, "_role", Enum.Parse(Get(node, "_role").GetType(), "Client"));
        Set(node, "_steamHostId", new CSteamID(202));
        Set(node, "_hasRemote", true);
        Set(node, "ID", 2);
        var bridge = Native4(node);
        Set(bridge, "_hostSteamId", 202UL);
        int calls = 0, failures = 0;
        EP2PSend seen = default;
        sdkSend = (_, text, mode) => { if (text == "PING") calls++; seen = mode; return false; };
        Call(bridge, "SetReliableFailureHandler", (Action<ulong>)(_ => Interlocked.Increment(ref failures)));
        Call(node, "TrySendSteamKeepAlive");
        ((Task)Call(bridge, "WhenDrained")!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        ((IDisposable)bridge).Dispose();
        Console.WriteLine($"client keepalive: SDK calls={calls} mode={seen} retirement callbacks={failures}");
        return calls == 1 && seen == EP2PSend.k_EP2PSendUnreliable && failures == 0;
    }

    public static bool ReplacementRejoin4(object fresh)
    {
        var bridge = Native4(fresh);
        var accepted = new ConcurrentQueue<string>();
        sdkSend = (id, text, _) => { accepted.Enqueue($"{id} {text}"); return true; };
        sdkClose = _ => true;
        bool registered = (bool)Call(fresh, "TryGetOrRegisterSteamClient", new CSteamID(202), null)!;
        ((Task)Call(fresh, "BroadcastLineSafe", "MOBDIE|rehosted")!).GetAwaiter().GetResult();
        ((Task)Call(bridge, "WhenDrained")!).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        ((IDisposable)bridge).Dispose();
        Console.WriteLine($"fresh host: account 202 slot={((IDictionary)Get(fresh, "_steamClientIdsBySteam"))[202UL]} accepted={string.Join(",", accepted)}");
        return registered && (int)((IDictionary)Get(fresh, "_steamClientIdsBySteam"))[202UL]! == 2 &&
            accepted.SequenceEqual(new[] {"202 MOBDIE|rehosted"});
    }

    sealed class ParkedClose : NetworkStream
    {
        ParkedClose() : base(null!) { }
        internal ManualResetEventSlim Entered = null!, Release = null!;
        internal static ParkedClose Create()
        {
            var s = (ParkedClose)RuntimeHelpers.GetUninitializedObject(typeof(ParkedClose));
            s.Entered = new(); s.Release = new(); return s;
        }
        protected override void Dispose(bool disposing) { Entered.Set(); Release.Wait(4000); }
    }

    public static bool Rebind4(object node)
    {
        PrepareShutdown(node);
        Set(node, "_useSteamTransport", false);
        Set(node, "_steamBridge", null);
        using var old = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        old.Start();
        var endpoint = (IPEndPoint)old.LocalEndpoint;
        Set(node, "_listener", old);
        var type = node.GetType().GetNestedType("ClientConnection", BindingFlags.NonPublic)!;
        var peer = RuntimeHelpers.GetUninitializedObject(type);
        var stream = ParkedClose.Create();
        Set(peer, "<Stream>k__BackingField", stream);
        ((IDictionary)Get(node, "_clients"))[2] = peer;
        try
        {
            ((IDisposable)node).Dispose();
            Check(stream.Entered.Wait(3000), "old peer close never started");
            using var replacement = new TcpListener(endpoint) { ExclusiveAddressUse = true };
            try { replacement.Start(); Console.WriteLine("TCP same-port bind succeeded while old peer close was parked"); return true; }
            catch (SocketException ex) { Console.WriteLine($"TCP same-port bind failed: {ex.SocketErrorCode}"); return false; }
        }
        finally { stream.Release.Set(); }
    }

    public static bool Handoff4(object oldNode, object newNode, object oldOnly, object shared)
    {
        var old = Native4(oldNode);
        var next = Native4(newNode);
        var owner = old.GetType().GetField("s_sdkOwner", Static)!;
        var gate = old.GetType().Assembly.GetType("DeadCellsMultiplayerMod.ModEntry")!.GetField("s_steamCallbackPumpLock", Static)!.GetValue(null)!;
        var oldPeers = (ConcurrentDictionary<ulong,byte>)Get(old, "_acceptedPeers");
        var nextPeers = (ConcurrentDictionary<ulong,byte>)Get(next, "_acceptedPeers");
        oldPeers[101] = oldPeers[202] = 0;
        nextPeers[303] = 0;
        Set(next, "_receiveBuffer", new byte[65536]);
        Register(oldNode, oldOnly);
        Register(oldNode, shared);
        PrepareShutdown(oldNode);
        var lobby = Activator.CreateInstance(old.GetType().GetProperty("HostLobbyResult")!.PropertyType)!;
        lobby.GetType().GetProperty("LobbyId")!.SetValue(lobby, 481UL);
        Set(old, "<HostLobbyResult>k__BackingField", lobby);
        var closes = new ConcurrentQueue<ulong>();
        sdkClose = id => { closes.Enqueue(id); return true; };
        var kicks = new ConcurrentQueue<ulong>();
        sdkSend = (id, text, _) => { if (text == "KICK") kicks.Enqueue(id); return true; };
        leaves.Clear();
        lock (gate)
        {
            owner.SetValue(null, old);
            Call(oldNode, "SendControlAndFlush", "KICK", 500);
            ((IDisposable)oldNode).Dispose();
        }
        var handoff = (Task)old.GetType().GetProperty("PendingRetirement", Static)!.GetValue(null)!;
        handoff.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(leaves.Contains(481UL) && owner.GetValue(null) == null, "handoff preceded old cleanup");
        var firstCloses = closes.ToArray();
        owner.SetValue(null, next);
        incomingPeer = 202;
        Check((bool)Call(next, "TryReadPacket", (object?)null)!, "shared peer's packet was not read");
        ((IDisposable)next).Dispose();
        Check(SpinWait.SpinUntil(() => owner.GetValue(null) == null, 3000), "replacement failed to stop");
        Console.WriteLine($"Steam handoff final KICK={string.Join(",", kicks)}; old closes={string.Join(",", firstCloses)}; total={string.Join(",", closes)}");
        return kicks.OrderBy(id => id).SequenceEqual(new ulong[] {101,202}) &&
            firstCloses.OrderBy(id => id).SequenceEqual(new ulong[] {101,202}) &&
            closes.OrderBy(id => id).SequenceEqual(new ulong[] {101,202,202,303});
    }
}
