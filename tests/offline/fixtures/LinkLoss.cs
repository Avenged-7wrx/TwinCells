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
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using GetText = ModCore.Modules.GetText;
using Steamworks;
using TwinCells.Restart;

// A lost, dropped or replaced connection. The real readers, seats and menu code run over a managed
// Steam bridge or a loopback socket. No Steam client, game process or player file is used.
// New product members are looked up by name, so that the same source also runs against an older build.
public static class LinkLoss
{
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const ulong HostAccount = 101, GuestAccount = 202;
    static readonly Harmony hooks = new("TwinCells.Offline.LinkLoss");
    static readonly System.Type lobby = typeof(LobbySession), fixture = typeof(SessionTeardown), netNode = typeof(NetNode);
    static readonly List<string> failures = new();
    static TitleScreen title;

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
    static object Fixture(string name, params object[] args) => Invoke(fixture, null, name, args);
    static object Get(object target, string field) => target.GetType().GetField(field, All).GetValue(target);
    static void Set(object target, string field, object value) => target.GetType().GetField(field, All).SetValue(target, value);
    static void Patch(MethodBase method, string prefix) =>
        hooks.Patch(method, prefix: new HarmonyMethod(typeof(LinkLoss).GetMethod(prefix, All)) { priority = Priority.First });
    static bool Skip() => false;
    static bool Until(Func<bool> done, int ms)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Frame();
            if (done()) return true;
            Thread.Sleep(5);
        } while (clock.ElapsedMilliseconds < ms);
        return done();
    }
    static void Frame()
    {
        using (MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
        MainThreadPump.ProcessMainThreadQueue();
    }
    static void Frames(int ms) { var clock = Stopwatch.StartNew(); while (clock.ElapsedMilliseconds < ms) { Frame(); Thread.Sleep(5); } }

    // What one side of the Steam bridge sees. A test feeds packets and failure callbacks, and reads the sends in order.
    sealed class Link(ulong local) : ISteamP2PBridge
    {
        internal readonly ConcurrentQueue<SteamP2PWorkerPacket> In = new();
        internal readonly ConcurrentQueue<ulong> Fails = new();
        internal readonly ConcurrentQueue<(long At, ulong To, string Line)> Out = new();
        internal readonly ConcurrentQueue<(long At, ulong Peer)> Closed = new();
        internal long DisposedAt;
        internal volatile bool Sealed;
        public bool IsRunning => DisposedAt == 0;
        public SteamConnect.HostLobbyResult HostLobbyResult { get; set; }
        public ulong LocalSteamId => local;
        public bool TrySend(ulong to, EP2PSend mode, int channel, byte[] payload, out string error)
        {
            error = "";
            if (Sealed) return false;
            Out.Enqueue((Stopwatch.GetTimestamp(), to, Encoding.UTF8.GetString(payload).TrimEnd()));
            return true;
        }
        public bool TrySendPosition(ulong peer, int channel, byte[] payload, out Task<bool> written)
        {
            written = Task.FromResult(true);
            return TrySend(peer, EP2PSend.k_EP2PSendUnreliable, channel, payload, out _);
        }
        public Task<bool> SendTrackedAsync(ulong to, EP2PSend mode, int channel, byte[] payload) =>
            Task.FromResult(TrySend(to, mode, channel, payload, out _));
        public void SetReliableFailureHandler(Action<ulong> handler) { }
        public void SealWrites() => Sealed = true;
        public bool TryClosePeer(ulong peer) { Closed.Enqueue((Stopwatch.GetTimestamp(), peer)); return true; }
        public Task<bool> ClosePeerAsync(ulong peer) => Task.FromResult(TryClosePeer(peer));
        public bool TrySetRichPresence(string key, string value, out string error) { error = ""; return true; }
        public bool TryClearRichPresence(out string error) { error = ""; return true; }
        public bool TryReadPacket(out SteamP2PWorkerPacket packet) => In.TryDequeue(out packet);
        public bool TryReadWarning(out string warning) { warning = ""; return false; }
        public bool TryReadSessionFail(out ulong account) => Fails.TryDequeue(out account);
        public void Dispose() { if (DisposedAt == 0) DisposedAt = Stopwatch.GetTimestamp(); }

        internal void Feed(ulong from, int channel, string line) => In.Enqueue(new(from, channel, line + "\n"));
        internal string[] Lines(ulong to) => Out.Where(o => o.To == to).Select(o => o.Line).ToArray();
        internal int Count(ulong to, string prefix) => Lines(to).Count(l => l.StartsWith(prefix, StringComparison.Ordinal));
        internal long At(string line) => Out.First(o => o.Line == line).At;
    }
    static double Between(long from, long to) => to == 0 ? -1 : Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;

    static int connects, disconnects;
    static readonly List<string> toasts = new();
    static void CountConnect() => connects++;
    static void CountDisconnect() => disconnects++;
    static void Toast(string __0) => toasts.Add(__0);

    static NetNode Node(NetRole role, Link link)
    {
        var node = (NetNode)Fixture("Start", role);
        ((IDictionary)Get(node, "_steamClients")).Clear();
        ((IDictionary)Get(node, "_steamClientIdsBySteam")).Clear();
        ((HashSet<int>)Get(node, "_usedClientIds")).Clear();
        Set(node, "_finalControlWrite", null); // the transportless node is built with one
        Set(node, "_steamBridge", link);
        if (role == NetRole.Client) Set(node, "_steamHostId", new CSteamID(HostAccount));
        connects = disconnects = 0;
        toasts.Clear();
        return node;
    }
    static Task Read(NetNode node, Link link) => Task.Factory.StartNew(() =>
        (Task)Invoke(netNode, node, "ReadSteamPackets", link, ((CancellationTokenSource)Get(node, "_cts")).Token),
        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    static void End(Task reader) { try { reader.Wait(3000); } catch (AggregateException) { } } // cancelled with its node
    static NetNode.SteamClientConnection Seat(NetNode host) =>
        ((IDictionary)Get(host, "_steamClients")).Values.Cast<NetNode.SteamClientConnection>()
            .FirstOrDefault(p => p.SteamId.m_SteamID == GuestAccount);
    static string Hello(NetNode node) => ((string)Invoke(netNode, node, "HelloOffer")).TrimEnd();
    static string Welcome(NetNode node) => ((string)Invoke(netNode, node, "WelcomeOffer")).TrimEnd();
    static void ObserveLobby()
    {
        hooks.Patch(lobby.GetMethod("NotifyRemoteConnected", All), postfix: new HarmonyMethod(typeof(LinkLoss).GetMethod(nameof(CountConnect), All)));
        hooks.Patch(lobby.GetMethod("NotifyRemoteDisconnected", All), prefix: new HarmonyMethod(typeof(LinkLoss).GetMethod(nameof(CountDisconnect), All)));
        hooks.Patch(typeof(MultiplayerUI).GetMethod("PushSystemMessage", All),
            prefix: new HarmonyMethod(typeof(LinkLoss).GetMethod(nameof(Toast), All)) { priority = Priority.First });
    }
    static void Seated(NetNode host)
    {
        Check((bool)Invoke(netNode, host, "TryGetOrRegisterSteamClient", new CSteamID(GuestAccount), null), "seat");
        Seat(host).TryCompleteHandshake();
    }
    static bool Replayed(NetNode host, object seat) { lock (Get(host, "_hostCacheSync")) return ((HashSet<object>)Get(host, "_worldReplayed")).Contains(seat); }

    // The guest of a normal session: compatible HELLO, baseline receipt, whole replay, keep-alive.
    static NetNode.SteamClientConnection Join(NetNode host, Link link, bool alive = true)
    {
        link.Feed(GuestAccount, 0, Hello(host));
        if (!Until(() => Seat(host) is { HandshakeComplete: true } && link.Count(GuestAccount, "RESTART|baseline|") > 0, 4000))
            throw new TimeoutException("guest was not admitted");
        link.Feed(GuestAccount, 0, RestartWire.BaselineAck(0));
        var seat = Seat(host);
        if (!Until(() => Replayed(host, seat), 4000)) throw new TimeoutException("replay did not finish");
        if (alive) { link.Feed(GuestAccount, 0, "PING"); Frames(60); }
        return seat;
    }

    // C31. The host drops a guest whose own link still works.
    static void Stranger()
    {
        ObserveLobby();
        var link = new Link(HostAccount);
        var host = Node(NetRole.Host, link);
        var reader = Read(host, link);
        var seat = Join(host, link);
        host.CleanupHostSteamClient(seat);
        Check(Until(() => disconnects == 1 && !((IDictionary)Get(host, "_steamClientIdsBySteam")).Contains(GuestAccount), 3000), "the host dropped the guest");
        link.Out.Clear();
        for (int i = 0; i < 30; i++) { link.Feed(GuestAccount, 0, i % 10 == 0 ? "PING" : $"2|{i}|0|1|PrisonStart|{900 + i}|0|0|0"); Frames(10); }
        Console.WriteLine($"dropped guest keeps playing: seat={Seat(host) != null} lines=[{string.Join(" , ", link.Lines(GuestAccount).Select(l => l[..Math.Min(24, l.Length)]))}]");
        Check(Seat(host) == null && link.Count(GuestAccount, "WELCOME") == 0, "a pose or keep-alive does not take a seat");
        Check(link.Lines(GuestAccount).SequenceEqual(new[] { "KICK" }), "the dropped guest is told once with KICK");
        Frames(1100);
        link.Feed(GuestAccount, 0, "BYE");
        Frames(60);
        Check(link.Count(GuestAccount, "KICK") == 1, "a goodbye gets no answer");
        link.Feed(GuestAccount, 0, "PING");
        Frames(60);
        Check(link.Count(GuestAccount, "KICK") == 2, "a guest that missed the first KICK is told again");
        link.Out.Clear();
        link.Feed(GuestAccount, 0, Hello(host));
        Check(Until(() => Seat(host) is { HandshakeComplete: true } && link.Count(GuestAccount, "WELCOME") > 0, 3000) &&
            link.Count(GuestAccount, "KICK") == 0 && !ReferenceEquals(Seat(host), seat), "the same account joins again with HELLO");
        host.Dispose();
        End(reader);
    }

    // C31. A KICK for the previous session can still arrive while the guest is joining again.
    static void StaleKick()
    {
        ObserveLobby();
        var link = new Link(GuestAccount);
        var guest = Node(NetRole.Client, link);
        Set(guest, "_hasRemote", false);
        var reader = Read(guest, link);
        link.Feed(HostAccount, 1, "KICK");
        Frames(200);
        Check(ReferenceEquals(LobbySession.NetRef, guest) && guest.IsAlive && disconnects == 0, "a KICK before WELCOME does not end the new join");
        link.Feed(HostAccount, 1, Welcome(guest));
        link.Feed(HostAccount, 1, RestartWire.Baseline(0, 0, 0));
        link.Feed(HostAccount, 1, "ID|2");
        Check(Until(() => guest.id == 2, 3000), "the join goes on");
        link.Feed(HostAccount, 1, "KICK");
        Check(Until(() => LobbySession.NetRef == null && disconnects == 1, 3000), "a KICK in the session ends it");
        Frames(300);
        Check(link.Count(HostAccount, "BYE") == 0, "the guest does not answer a KICK");
        End(reader);
    }

    // C32. The guest's process is new, but the host still holds its old seat.
    static void Returned(bool retry)
    {
        ObserveLobby();
        var link = new Link(HostAccount);
        var host = Node(NetRole.Host, link);
        var reader = Read(host, link);
        var old = Join(host, link, alive: !retry);
        if (!retry)
        {
            Frames(3200); // later than any repeated HELLO of the old process
            for (int i = 0; i < 5; i++) { link.Feed(GuestAccount, 0, $"2|{i}|0|1|PrisonStart|{18000 + i}|3|0|0"); Frames(10); }
            Check(Until(() => Position(host) == 18004, 2000), "the old process moved for ten minutes");
        }
        link.Out.Clear();
        connects = disconnects = 0;
        link.Feed(GuestAccount, 0, Hello(host));
        Until(() => link.Count(GuestAccount, "RESTART|baseline|") > 0, 4000);
        var next = Seat(host);
        Console.WriteLine($"HELLO on a finished seat retry={retry}: sameSeat={ReferenceEquals(old, next)} left={disconnects} joined={connects} closed={link.Closed.Count} lines=[{string.Join(" , ", link.Lines(GuestAccount).Select(l => l[..Math.Min(20, l.Length)]))}]");
        if (retry)
        {
            Check(ReferenceEquals(old, next) && disconnects == 0, "a repeated HELLO before the first keep-alive stays on its seat");
            host.Dispose();
            End(reader);
            return;
        }
        Check(next != null && !ReferenceEquals(old, next) && next.AssignedId == old.AssignedId, "the new process has its own seat");
        Check(old.Retired && disconnects == 1 && Until(() => connects == 1, 2000), "the lobby saw the guest leave, then join");
        Check(link.Closed.IsEmpty, "the open Steam session of the new process stays open");
        Check(link.Count(GuestAccount, "WELCOME") > 0 && link.Count(GuestAccount, "RESTART|baseline|") > 0, "the new process gets WELCOME and a baseline");
        link.Feed(GuestAccount, 0, RestartWire.BaselineAck(0));
        Check(next != null && Until(() => Replayed(host, next) && link.Count(GuestAccount, "ID|") == 1, 4000), "the new process gets its ID and the whole replay");
        link.Feed(GuestAccount, 0, "2|7|0|1|PrisonStart|1|0|0|0");
        Check(Until(() => Position(host) == 1, 2000), "the first pose of the new process moves the partner");
        host.Dispose();
        End(reader);
    }
    // C34 after C32. The new seat took over the open Steam session, so a failure callback is about its own queue.
    static void ReturnedOutage()
    {
        ObserveLobby();
        var link = new Link(HostAccount);
        var host = Node(NetRole.Host, link);
        var reader = Read(host, link);
        var old = Join(host, link);
        Frames(3200);
        link.Feed(GuestAccount, 0, Hello(host));
        if (!Until(() => Seat(host) is { HandshakeComplete: true } s && !ReferenceEquals(s, old), 4000)) throw new TimeoutException("the guest did not return");
        link.Feed(GuestAccount, 0, RestartWire.BaselineAck(0));
        link.Feed(GuestAccount, 0, "PING");
        Frames(3000);
        var next = Seat(host);
        disconnects = 0;
        link.Out.Clear();
        link.Fails.Enqueue(GuestAccount);
        for (int i = 0; i < 60 && disconnects == 0; i++) { link.Feed(GuestAccount, 0, "PING"); Frames(100); }
        Console.WriteLine($"failure on a returned seat: left={disconnects} kept={ReferenceEquals(Seat(host), next)} out=[{string.Join(" , ", link.Lines(GuestAccount))}]");
        Check(disconnects == 1 && next.Retired, "a failure report ends a seat that took over an open Steam session, however young it is");
        link.Feed(GuestAccount, 0, "PING");
        Frames(60);
        Check(link.Count(GuestAccount, "KICK") >= 1, "the guest is told to join again");
        host.Dispose();
        End(reader);
    }
    // The ID arrives in the pause between two attempts. A HELLO after it would look like a new process to the host.
    static void NoLateHello()
    {
        ObserveLobby();
        ObserveMenu();
        var link = new Link(GuestAccount);
        var guest = Node(NetRole.Client, link);
        Set(guest, "_hasRemote", false);
        var reader = Read(guest, link);
        var attempts = (Task)Invoke(netNode, guest, "ConnectWithRetrySteamBridgeAsync", CancellationToken.None);
        Frames(6400);
        link.Feed(HostAccount, 1, Welcome(guest));
        link.Feed(HostAccount, 1, RestartWire.Baseline(0, 0, 0));
        link.Feed(HostAccount, 1, "ID|2");
        Check(Until(() => guest.id == 2, 1000) && link.Count(HostAccount, "HELLO|") == 1, "the first answer came after the first wait");
        Check(Until(() => attempts.IsCompleted, 4000) && connects == 1 && link.Count(HostAccount, "HELLO|") == 1, "a guest with an ID does not say HELLO again");
        guest.Dispose();
        End(reader);
    }
    static long Position(NetNode host)
    {
        lock (Get(host, "_sync"))
        {
            var remotes = (IDictionary)Get(host, "_remotes");
            return remotes.Contains(2) ? Convert.ToInt64(remotes[2].GetType().GetField("LastPositionSequence", All)?.GetValue(remotes[2]) ??
                remotes[2].GetType().GetProperty("LastPositionSequence", All).GetValue(remotes[2])) : -1;
        }
    }

    // C34. Steam reports the session as failed: everything queued is gone. Then the link comes back.
    static void Outage(NetRole role)
    {
        ObserveLobby();
        ObserveMenu();
        bool host = role == NetRole.Host;
        var link = new Link(host ? HostAccount : GuestAccount);
        var node = Node(role, link);
        ulong peer = host ? GuestAccount : HostAccount;
        int channel = host ? 0 : 1;
        var reader = Read(node, link);
        object seat = null;
        if (host) seat = Join(node, link);
        else
        {
            Set(node, "_hasRemote", false);
            link.Feed(peer, channel, Welcome(node));
            link.Feed(peer, channel, RestartWire.Baseline(0, 0, 0));
            link.Feed(peer, channel, "ID|2");
            Check(Until(() => node.id == 2, 3000), "the guest is in");
        }
        LobbySession.MarkInRun();

        // A callback for a session that this process has just replaced: no silence on the new one.
        link.Feed(peer, channel, "PING");
        Frames(60);
        link.Fails.Enqueue(peer);
        for (int i = 0; i < 55; i++) { link.Feed(peer, channel, "PING"); Frames(100); }
        Check(disconnects == 0 && (host ? ReferenceEquals(Seat(node), seat) : node.IsAlive), "a late callback of the previous session does not end a young one");

        // The real thing: a long silence, the callback, and traffic again right after it.
        Frames(10600);
        link.Out.Clear();
        link.Feed(peer, channel, "PING");
        link.Fails.Enqueue(peer);
        for (int i = 0; i < 60 && disconnects == 0; i++) { link.Feed(peer, channel, "PING"); Frames(100); }
        Console.WriteLine($"outage role={role}: left={disconnects} toasts=[{string.Join(" / ", toasts)}] out=[{string.Join(" , ", link.Lines(peer))}]");
        Check(disconnects == 1, "the session ends although packets arrive again");
        Frames(400);
        if (host)
        {
            Check(Seat(node) == null && node.IsAlive && toasts.Any(t => t.Contains("disconnected")), "the host drops the seat, says so and keeps its run");
            link.Feed(peer, channel, "PING");
            Frames(60);
            Check(link.Count(peer, "KICK") >= 1, "the guest that is back is told to join again");
            node.Dispose();
        }
        else
        {
            Check(LobbySession.NetRef == null && LobbySession._hostDisconnectCountdownActive, "the guest leaves the world");
            Check(toasts.Any(t => t.Contains("Connection to the host was lost")), "the guest reads that the connection was lost");
            Check(link.Count(peer, "BYE") == 1, "the guest says goodbye to a host that is still there");
        }
        End(reader);
    }

    // C33. Every end tells the other side while the transport is still open.
    static void Controls()
    {
        ObserveLobby();
        ObserveMenu();
        foreach (var role in new[] { NetRole.Host, NetRole.Client })
        foreach (var exit in new[] { LobbySession.SessionExit.Menu, LobbySession.SessionExit.WorldExit, LobbySession.SessionExit.Replacement, LobbySession.SessionExit.ProcessExit })
        {
            bool host = role == NetRole.Host;
            var link = new Link(host ? HostAccount : GuestAccount);
            var node = Node(role, link);
            string line = host ? "KICK" : "BYE";
            ulong peer = host ? GuestAccount : HostAccount;
            if (host) Seated(node);
            else { Set(node, "_hasRemote", true); Set(node, "ID", 2); }
            LobbySession.EndNetworkSession(exit);
            bool sent = SpinWait.SpinUntil(() => link.DisposedAt != 0, 3000) && link.Count(peer, line) == 1;
            double linger = sent ? Between(link.At(line), link.DisposedAt) : -1;
            Check(sent, $"{role} {exit} sends {line}");
            Check(linger >= 200 && linger < 1500, $"{role} {exit} keeps the session open for the packet in flight ({linger:F0} ms)");
            LobbySession.ResetOriginalMainMenuUiState();
        }
        // The guest gives up on its own: no KICK was received, so the host still holds the seat.
        var lost = new Link(GuestAccount);
        var guest = Node(NetRole.Client, lost);
        Set(guest, "_hasRemote", true);
        Set(guest, "ID", 2);
        Invoke(netNode, guest, "CleanupClient");
        Until(() => lost.DisposedAt != 0, 3000);
        Check(lost.Count(HostAccount, "BYE") == 1 && lost.Closed.All(c => Between(lost.At("BYE"), c.At) >= 200),
            "a guest that ends a broken session says goodbye before it closes");
        // Nothing to say without a session.
        var idle = new Link(GuestAccount);
        guest = Node(NetRole.Client, idle);
        Set(guest, "_hasRemote", false);
        long began = Stopwatch.GetTimestamp();
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
        Check(SpinWait.SpinUntil(() => idle.DisposedAt != 0, 3000) && idle.Out.IsEmpty && Between(began, idle.DisposedAt) < 200,
            "a join that never connected closes at once");
        LobbySession.ResetOriginalMainMenuUiState();
    }

    // ---- LAN. Real loopback sockets, the peer is a raw protocol speaker.
    static string ReadLine(NetworkStream stream, StringBuilder pending, int ms)
    {
        var clock = Stopwatch.StartNew();
        var buffer = new byte[4096];
        while (true)
        {
            var text = pending.ToString();
            int end = text.IndexOf('\n');
            if (end >= 0) { pending.Remove(0, end + 1); return text[..end].TrimEnd('\r'); }
            int left = ms - (int)clock.ElapsedMilliseconds;
            if (left <= 0) return null;
            stream.ReadTimeout = left;
            int n;
            try { n = stream.Read(buffer, 0, buffer.Length); }
            catch (IOException) { return stream.Socket.Connected && clock.ElapsedMilliseconds >= ms - 5 ? null : "<closed>"; }
            if (n == 0) return "<closed>";
            pending.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }
    }
    static void Write(NetworkStream stream, string line) => stream.Write(Encoding.UTF8.GetBytes(line.TrimEnd() + "\n"));

    // C39. The host's game thread is inside a level load when the guest connects.
    static void SlowHost()
    {
        ObserveLobby();
        NetNode host = null;
        Invoke(typeof(ModEntry), ModEntry.Instance, "StartHostCore",
            (Action)(() => ModEntry._net = host = NetNode.CreateHost(Serilog.Log.Logger, new IPEndPoint(IPAddress.Loopback, 0))));
        using var guest = new TcpClient();
        guest.NoDelay = true;
        guest.Connect(host.ListenerEndpoint);
        var stream = guest.GetStream();
        var pending = new StringBuilder();
        Write(stream, Hello(host));
        var clock = Stopwatch.StartNew();
        bool closed = false, welcome = false;
        int baselines = 0;
        while (clock.ElapsedMilliseconds < 13000 && !closed)
        {
            // No frame runs here. The guest's receiver keeps answering.
            var line = ReadLine(stream, pending, 500);
            if (line == null) continue;
            closed = line == "<closed>";
            welcome |= line.StartsWith("WELCOME|", StringComparison.Ordinal);
            if (line.StartsWith("RESTART|baseline|", StringComparison.Ordinal)) { baselines++; Write(stream, RestartWire.BaselineAck(0)); }
        }
        Console.WriteLine($"host loading: ms={clock.ElapsedMilliseconds} closed={closed} welcome={welcome} baselines={baselines}");
        Check(!closed && welcome && baselines > 0, "a host load of 13 s does not throw the guest out");
        string id = null;
        clock.Restart();
        while (id == null && !closed && clock.ElapsedMilliseconds < 4000)
        {
            Frame();
            var line = ReadLine(stream, pending, 20);
            closed = line == "<closed>";
            if (line?.StartsWith("ID|", StringComparison.Ordinal) == true) id = line;
        }
        Frames(200);
        Check(id != null && connects == 1, "the guest is in as soon as the load ends");
        // A connection that never says HELLO keeps the short limit.
        using var silent = new TcpClient();
        silent.Connect(host.ListenerEndpoint);
        var quiet = new StringBuilder();
        clock.Restart();
        string last = "";
        while (last != "<closed>" && clock.ElapsedMilliseconds < 12000) { Frame(); last = ReadLine(silent.GetStream(), quiet, 200) ?? ""; }
        Check(last == "<closed>" && clock.ElapsedMilliseconds is > 7000 and < 10500, $"a connection without HELLO is closed after 8 s ({clock.ElapsedMilliseconds} ms)");
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
    }

    static void SlowHostGuest()
    {
        ObserveLobby();
        ObserveMenu();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        NetNode guest = null;
        Invoke(typeof(ModEntry), ModEntry.Instance, "StartClientCore",
            (Action)(() => ModEntry._net = guest = NetNode.CreateClient(Serilog.Log.Logger, (IPEndPoint)listener.LocalEndpoint)));
        LobbySession._inClientWaitingMenu = true;
        using var peer = listener.AcceptTcpClient();
        peer.NoDelay = true;
        var stream = peer.GetStream();
        var pending = new StringBuilder();
        Check(ReadLine(stream, pending, 3000)?.StartsWith("HELLO|", StringComparison.Ordinal) == true, "the guest says HELLO");
        Write(stream, Welcome(guest));
        Write(stream, RestartWire.Baseline(0, 0, 0));
        Frames(13000);
        Check(guest.IsAlive && ReferenceEquals(LobbySession.NetRef, guest) && disconnects == 0, "the guest waits 13 s for a host that is loading");
        if (guest.IsAlive)
        {
            Write(stream, "ID|2");
            Check(Until(() => guest.id == 2 && connects == 1, 3000), "the guest is in as soon as the host answers");
        }
        listener.Stop();
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
    }

    // C35. The pair worker waits for its own line in the same reliable queue.
    static string pairFolder;
    static bool PairPins(ref string __result) { __result = Path.Combine(pairFolder, "pair-identity", "peers"); return false; }
    static bool SaveRoot(ref string __result) { __result = Path.Combine(pairFolder, "save"); return false; }
    static void PairStall()
    {
        ObserveLobby();
        pairFolder = (string)fixture.GetField("folder", All).GetValue(null);
        Patch(lobby.GetMethod("get_PairPins", All), nameof(PairPins));
        Patch(lobby.GetMethod("GetSaveRootPath", All), nameof(SaveRoot));
        NetNode host = null;
        Invoke(typeof(ModEntry), ModEntry.Instance, "StartHostCore",
            (Action)(() => ModEntry._net = host = NetNode.CreateHost(Serilog.Log.Logger, new IPEndPoint(IPAddress.Loopback, 0))));
        using var guest = new TcpClient();
        guest.NoDelay = true;
        guest.Connect(host.ListenerEndpoint);
        var stream = guest.GetStream();
        var pending = new StringBuilder();
        string Await(string prefix, int ms)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < ms)
            {
                Frame();
                var line = ReadLine(stream, pending, 20);
                if (line == "<closed>") return null;
                if (line?.StartsWith("RESTART|baseline|", StringComparison.Ordinal) == true) Write(stream, RestartWire.BaselineAck(0));
                if (line?.StartsWith(prefix, StringComparison.Ordinal) == true) return line;
            }
            return null;
        }
        Write(stream, Hello(host));
        if (Await("ID|", 5000) == null) throw new TimeoutException("guest was not admitted");
        Frames(300);
        var seat = ((IDictionary)Get(host, "_clients")).Values.Cast<NetNode.ClientConnection>().Single();
        TwinCells.Pairs.PairMode.Request();
        // The guest's Wi-Fi is gone: the socket accepts nothing, but TCP keeps the connection.
        seat.SendLock.Wait();
        var stall = Stopwatch.StartNew();
        host.StartPair();
        Frames(12000);
        Console.WriteLine($"pair line stalled for {stall.ElapsedMilliseconds} ms: failed={host.PairFailed} detail={host.PairPanel.Detail} partner={host.HasRemote}");
        Check(!host.PairFailed && host.PairLinked && host.HasRemote, "a stall of 12 s does not stop the pair exchange");
        seat.SendLock.Release();
        Check(Await("PAIR_ID|", 4000) != null, "the pair line arrives after the stall");
        // The longer wait must not hold back the end of a session.
        host.RetirePair(seat);
        seat.SendLock.Wait();
        host.StartPair();
        Frames(300);
        stall.Restart();
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
        Check(TwinCells.Pairs.PairMode.Retiring.Wait(5000), $"the end of the session releases a stalled pair line ({stall.ElapsedMilliseconds} ms)");
        TwinCells.Pairs.PairMode.Leave();
    }

    // ---- The fallback Steam process
    static SteamP2PWorkerBridge WorkerBridge(NetNode node, out Lines events, out MemoryStream commands)
    {
        var bridge = Blank<SteamP2PWorkerBridge>();
        Set(bridge, "_commandSync", new object());
        Set(bridge, "_warnings", new ConcurrentQueue<string>());
        Set(bridge, "_sessionFailSteamIds", new ConcurrentQueue<ulong>());
        Set(bridge, "_readerCts", new CancellationTokenSource());
        Set(bridge, "_packets", System.Threading.Channels.Channel.CreateUnbounded<SteamP2PWorkerPacket>());
        Set(bridge, "_eventReader", events = new Lines());
        Set(bridge, "_commandWriter", new StreamWriter(commands = new MemoryStream(), new UTF8Encoding(false)));
        Set(bridge, "<HostLobbyResult>k__BackingField", new SteamConnect.HostLobbyResult { Success = true, LobbyId = 481 });
        Set(node, "_steamBridge", bridge);
        return bridge;
    }
    sealed class Lines() : StreamReader(Stream.Null)
    {
        readonly System.Threading.Channels.Channel<string> lines = System.Threading.Channels.Channel.CreateUnbounded<string>();
        internal void Feed(string line) => lines.Writer.TryWrite(line);
        public override async Task<string> ReadLineAsync() => await lines.Reader.ReadAsync();
    }
    static bool loggedOn;
    static ulong owner, joinedLobby, leftLobby;
    static bool LoggedOn(ref bool __result) { __result = loggedOn; return false; }
    static bool Owner(ref CSteamID __result) { __result = new CSteamID(owner); return false; }
    static bool SdkJoin(CSteamID __0, ref SteamAPICall_t __result) { joinedLobby = __0.m_SteamID; __result = default; return false; }
    static bool SdkLeave(CSteamID __0) { leftLobby = __0.m_SteamID; return false; }

    // C37. Steam closed the lobby of a host on the fallback process. That process lives on.
    static void WorkerLobbyLost(string where)
    {
        ObserveLobby();
        ObserveMenu();
        Patch(typeof(SteamUser).GetMethod("BLoggedOn", All), nameof(LoggedOn));
        Patch(typeof(SteamMatchmaking).GetMethod("GetLobbyOwner", All), nameof(Owner));
        var watch = typeof(SteamP2PWorker).GetMethod("WatchLobby", All);
        if (watch == null) { Check(false, "the fallback process watches its lobby"); return; }
        var next = typeof(SteamP2PWorker).GetField("_nextLobbyCheck", All);
        using var output = new MemoryStream();
        using var writer = new StreamWriter(output, new UTF8Encoding(false));
        void Sample(bool online, ulong now)
        {
            (loggedOn, owner) = (online, now);
            if ((long)next.GetValue(null) != long.MaxValue) next.SetValue(null, 0L);
            watch.Invoke(null, new object[] { writer, 481UL, HostAccount });
        }
        Sample(true, HostAccount); Sample(true, HostAccount);
        Sample(false, 0); Sample(false, 0); Sample(false, 0);
        Sample(true, 0); Sample(true, HostAccount); Sample(true, 0);
        Check(output.Length == 0, "a healthy lobby, an offline client and one missing answer are no lost lobby");
        Sample(true, 0); Sample(true, 0); Sample(true, 0);
        var told = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Console.WriteLine($"fallback process reports: {string.Join(" / ", told)}");
        Check(told.Length == 1, "the lost lobby is reported once");

        var host = Node(NetRole.Host, new Link(HostAccount));
        var bridge = WorkerBridge(host, out var events, out var commands);
        LobbySession._steamLobbyId = 481;
        LobbySession._menuSelection = NetRole.Host;
        bool run = where == "run", partner = where == "partner";
        LobbySession._inHostStatusMenu = !run;
        if (run) LobbySession.MarkInRun();
        if (partner) Seated(host);
        ClearPanel();
        var pipe = (Task)Invoke(typeof(SteamP2PWorkerBridge), bridge, "EventReaderLoop", CancellationToken.None);
        var reader = Task.Run(() => (Task)Invoke(netNode, host, "ReadSteamPackets", bridge, ((CancellationTokenSource)Get(host, "_cts")).Token));
        events.Feed(told[0]);
        Until(() => toasts.Count > 0 || Panel().Length > 0, 3000);
        MenuFrames();
        Console.WriteLine($"fallback lobby lost {where}: panel=[{string.Join(" / ", Panel())}] toasts=[{string.Join(" / ", toasts)}] session={LobbySession.NetRef != null}");
        if (run || partner)
        {
            // Otherwise friends still see Join Game, and the presence runtime repeats the dead lobby every 30 s.
            SpinWait.SpinUntil(() => commands.Length > 0, 1000);
            Check(!bridge.HostLobbyResult.Success && LobbySession._steamLobbyId == 0 &&
                Encoding.UTF8.GetString(commands.ToArray()).Contains("clearRichPresence"), "the closed lobby is no longer offered to friends");
        }
        if (run)
            Check(toasts.Count(t => t.Contains("lobby", StringComparison.OrdinalIgnoreCase)) == 1 && ReferenceEquals(LobbySession.NetRef, host) && host.IsAlive,
                "a host in a run reads it once and plays on");
        else if (partner)
        {
            Check(ReferenceEquals(LobbySession.NetRef, host) && host.IsAlive && toasts.Count == 0 && Panel().Any(t => t.Contains("lobby closed", StringComparison.OrdinalIgnoreCase)),
                "a connected partner is not thrown out, the page says that nobody else can join");
            ClearPanel();
            Invoke(netNode, host, "CleanupHostSteamClient", Seat(host));
            Until(() => LobbySession.NetRef == null || Panel().Any(t => t.Contains("disconnected")), 3000);
            MenuFrames();
            Console.WriteLine($"then the partner leaves: panel=[{string.Join(" / ", Panel())}] session={LobbySession.NetRef != null}");
            Check(LobbySession.NetRef == null && Panel().Any(t => t.Contains("lobby closed", StringComparison.OrdinalIgnoreCase)) && Buttons.Count == 1,
                "when he leaves, the empty session ends with the reason");
            if (Buttons.Count == 1) Buttons[0].OnClick();
            Check(hostPages == 1, "OK returns to the hosting page");
        }
        else
        {
            Check(LobbySession.NetRef == null && Panel().Any(t => t.Contains("lobby closed", StringComparison.OrdinalIgnoreCase)) && Buttons.Count == 1, "the lobby page ends with the reason");
            if (Buttons.Count == 1) Buttons[0].OnClick();
            Check(hostPages == 1, "OK returns to the hosting page");
        }
        if (LobbySession.NetRef != null) LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
        End(reader);
    }

    // One frame of the game with its menu tick, as ModEntry.OnFrameUpdate runs it.
    static void Ticks(int count) { for (int i = 0; i < count; i++) { Frame(); LobbySession.TickMenu(0); MenuFrames(); } }

    // XFIXA X7. The lobby closes in a pair run, then the partner drops, and the run of the host ends. His session is still
    // open, so he lands in the pair lobby, where he is told to meet a partner who can never join.
    static void ClosedPairLobby(bool died)
    {
        ObserveLobby();
        ObserveMenu();
        Patch(netNode.GetMethod("StartPair", All), nameof(Skip));
        Patch(lobby.GetMethod("PublishLobbyDifficulty", All), nameof(Skip));
        var link = new Link(HostAccount);
        var host = Node(NetRole.Host, link);
        if (!died) link.HostLobbyResult = new SteamConnect.HostLobbyResult { Success = true, LobbyId = 481 };
        TwinCells.Pairs.PairMode.Request();
        Seated(host);
        LobbySession._steamLobbyId = 481;
        LobbySession._menuSelection = NetRole.Host;
        LobbySession.MarkInRun();
        LobbySession.StoreTitleScreen(null);
        ClearPanel();
        if (died) Invoke(netNode, host, "OnReliableSteamWriteFailed", 0UL);
        else { link.HostLobbyResult.Success = false; Invoke(netNode, host, "NotifyHostLobbyLost"); }
        Ticks(3);
        Check(ReferenceEquals(LobbySession.NetRef, host) && toasts.Count(t => t.Contains("lobby closed")) == 1, "the run goes on, and the host reads that the lobby is closed");
        if (Seat(host) is { } partner) host.CleanupHostSteamClient(partner); // a dead process has already lost him
        Ticks(3);
        Check(ReferenceEquals(LobbySession.NetRef, host) && !host.HasRemote && LobbySession.IsInActualRun() && Panel().Length == 0, "the partner drops, the run still goes on");
        // Nobody can help the host any more. LeaveRun keeps the session, and the title returns it to the pair lobby.
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        LobbySession.ResetOriginalMainMenuUiState();
        LobbySession.StoreTitleScreen(title);
        LobbySession._menuSelection = NetRole.Host;
        ClearPanel();
        Ticks(3);
        Console.WriteLine($"pair lobby without a Steam lobby died={died}: panel=[{string.Join(" / ", Panel())}] session={LobbySession.NetRef != null}");
        Check(LobbySession.NetRef == null && !host.IsAlive && Panel().Any(t => t.Contains("lobby closed")) && Panel().Any(t => t.Contains("Host the lobby again")) && Buttons.Count == 1,
            "the host reads that he has to host again");
        if (Buttons.Count == 1) Buttons[0].OnClick();
        Check(hostPages == 1, "OK leads to the hosting page");
        // Control: a pair lobby whose Steam lobby is open waits for the partner.
        ClearPanel();
        link = new Link(HostAccount) { HostLobbyResult = new SteamConnect.HostLobbyResult { Success = true, LobbyId = 482 } };
        host = Node(NetRole.Host, link);
        TwinCells.Pairs.PairMode.Request();
        LobbySession.MarkInRun();
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        LobbySession.ResetOriginalMainMenuUiState();
        Ticks(3);
        Check(ReferenceEquals(LobbySession.NetRef, host) && host.IsAlive && !Panel().Any(t => t.Contains("closed")), "an open lobby waits for the partner");
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
        TwinCells.Pairs.PairMode.Leave();
    }

    // XFIXA X13. The native save chooser lies over the page. A reason that is drawn under it is replaced when it closes.
    static int statusPages, waitingPages;
    static bool StatusPage() { statusPages++; return false; }
    static bool WaitingPage() { waitingPages++; return false; }
    static void UnderChooser(NetRole role)
    {
        ObserveLobby();
        ObserveMenu();
        bool host = role == NetRole.Host;
        var kind = lobby.GetField("_multiplayerSaveMenuKind", All);
        Patch(lobby.GetMethod("ShowHostStatusMenu", All), nameof(StatusPage));
        Patch(lobby.GetMethod("ShowClientWaitingMenu", All), nameof(WaitingPage));
        Patch(lobby.GetMethod("NotifyMultiplayerSaveSlotChanged", All), nameof(Skip));
        void Open()
        {
            kind.SetValue(null, Enum.Parse(kind.FieldType, "MultiplayerSlots"));
            lobby.GetField("_multiplayerSaveMenuReturnRole", All).SetValue(null, role);
            ClearPanel();
            statusPages = waitingPages = 0;
        }
        void Close()
        {
            ClearPanel(); // ShowHostStatusMenu and the join page start with an empty page of their own
            Invoke(lobby, null, "Hook_TitleScreen_onLeavingSaveMenu", (Hook_TitleScreen.orig_onLeavingSaveMenu)(_ => { }), title);
        }
        foreach (bool steam in host ? new[] { true } : new[] { false, true })
        {
            var link = new Link(host ? HostAccount : GuestAccount);
            var node = Node(role, link);
            LobbySession._menuSelection = role;
            LobbySession._menuTransport = steam ? LobbySession.ConnectionTransport.Steam : LobbySession.ConnectionTransport.Lan;
            if (!host) Set(node, "_useSteamTransport", steam);
            Open();
            if (host) LobbySession.NotifySteamHostLost(); else LobbySession.NotifyClientConnectFailed(LobbySession.JoinFailure.NoAnswer);
            Ticks(2);
            string word = host ? "lobby closed" : "did not answer";
            Check(LobbySession.NetRef == null, $"{role} steam={steam}: the session has ended while the chooser is open");
            Close();
            int pages = hostPages;
            Check(statusPages == 0 && waitingPages == 0, $"{role} steam={steam}: no lobby page of a dead session comes back");
            Ticks(2);
            Console.WriteLine($"chooser closed {role} steam={steam}: panel=[{string.Join(" / ", Panel())}] status={statusPages} host={hostPages} join={joinPages}");
            Check(Panel().Any(t => t.Contains(word)) && Buttons.Count == 1, $"{role} steam={steam}: then the reason is on the screen");
            int before = joinPages;
            if (Buttons.Count == 1) Buttons[0].OnClick();
            Check(host ? hostPages == pages + 1 : steam ? joinPages == before + 1 : lanPages == 1, $"{role} steam={steam}: OK leads to the right page");
        }
        // Control: the session is alive, so its page comes back.
        var alive = Node(role, new Link(host ? HostAccount : GuestAccount));
        Open(); Close(); Ticks(2);
        Check(ReferenceEquals(LobbySession.NetRef, alive) && statusPages == (host ? 1 : 0) && waitingPages == (host ? 0 : 1) && Panel().Length == 0, $"{role}: a living lobby comes back after the chooser");
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
    }

    // C38. The pair check of a guest on the fallback process asks that process, so that process has to join the lobby.
    static void WorkerMember()
    {
        Patch(typeof(SteamMatchmaking).GetMethod("JoinLobby", All), nameof(SdkJoin));
        Patch(typeof(SteamMatchmaking).GetMethod("LeaveLobby", All), nameof(SdkLeave));
        Patch(typeof(SteamFriends).GetMethod("ClearRichPresence", All), nameof(Skip));
        var guest = Guest(new Link(GuestAccount));
        WorkerBridge(guest, out _, out var commands);
        Invoke(lobby, null, "PublishSteamClient", title, new SteamConnect.JoinLobbyResult { Success = true, LobbyId = 731, HostSteamId = 101 });
        SpinWait.SpinUntil(() => commands.Length > 0, 1000);
        var sent = Encoding.UTF8.GetString(commands.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Console.WriteLine($"commands to the fallback process: {string.Join(" / ", sent)}");
        var ordered = typeof(SteamP2PWorker).GetMethod("HandleOrderedCommand", All);
        void Run(string json) => ordered.Invoke(null, new object[] { Newtonsoft.Json.JsonConvert.DeserializeObject<WorkerCommand>(json),
            new StreamWriter(new MemoryStream()), "client", 101UL, 0UL, true, new HashSet<ulong>() });
        foreach (var line in sent) Run(line);
        Check(sent.Length == 1 && joinedLobby == 731, "the fallback process of a guest joins the lobby");
        Run("{\"Type\":\"stop\"}");
        Check(leftLobby == 731, "it leaves the lobby when it stops");
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
    }

    // ---- Menu texts
    static int joinPages, lanPages, hostPages;
    static bool JoinPage() { joinPages++; return false; }
    static bool HostPage() { hostPages++; return false; }
    static bool LanPage(NetRole __1) { lanPages++; return false; }
    static bool Visible(ref bool __result) { __result = true; return false; }
    static dc.ui.HUD hud;
    static bool hudHidden;
    static bool HudClass(ref dc.ui._HUD __result) { __result = Blank<dc.ui._HUD>(); return false; }
    static bool Hud(ref dc.ui.HUD __result) { __result = hud; return false; }
    static bool HudHidden(ref bool __result) { __result = hudHidden; return false; }
    static bool russian;
    static bool English(ref bool __result) { __result = russian; return false; }
    static bool Yes(ref bool __result) { __result = true; return false; }
    static int titles;
    static bool Title() { titles++; return false; }
    static bool Echo(string __0, ref string __result) { __result = __0; return false; }
    static bool menuObserved;
    static void ObserveMenu()
    {
        if (menuObserved) return;
        menuObserved = true;
        title = Blank<TitleScreen>();
        LobbySession.StoreTitleScreen(title);
        Patch(typeof(TitleScreen).GetMethod("clearMenu", All), nameof(Skip));
        Patch(typeof(_ConnectionUI).GetMethod("ShouldAutoHideConnectionUI", All), nameof(Skip));
        Patch(typeof(ConnectionUI).GetProperty("set_visible", All).GetMethod, nameof(Visible));
        Patch(typeof(TwinCells.UI.GameLanguage).GetMethod("IsRussian", All), nameof(English));
        Patch(lobby.GetMethod("ShowJoinTransportMenu", All), nameof(JoinPage));
        Patch(lobby.GetMethod("ShowHostTransportMenu", All), nameof(HostPage));
        Patch(lobby.GetMethod("ShowConnectionMenu", All), nameof(LanPage));
        Patch(lobby.GetMethod("ForceExitToMainMenu", All), nameof(Title));
        typeof(ModCore.Module<GetText>).GetField("instance", All).SetValue(null, Blank<GetText>());
        Patch(typeof(GetText).GetMethod("GetString", new[] { typeof(string) }), nameof(Echo));
        foreach (var name in new[] { "SetIsMainMenu", "GetIsMainMenu", "RemoveMenuItems" }) Patch(lobby.GetMethod(name, All), nameof(Skip));
        ClearPanel();
    }
    static IList Infos => (IList)typeof(ConnectionUI).GetField("PendingInfos", All).GetValue(null);
    static List<ConnectionUI.PendingButton> Buttons => (List<ConnectionUI.PendingButton>)typeof(ConnectionUI).GetField("PendingButtons", All).GetValue(null);
    static string[] Panel() => Infos.Cast<ConnectionUI.PendingInfo>().Select(i => i.Text).ToArray();
    static object Notice => lobby.GetField("_pendingRefusal", All).GetValue(null);
    static void ClearPanel() { Infos.Clear(); Buttons.Clear(); joinPages = lanPages = hostPages = titles = 0; toasts.Clear(); }
    static void MenuFrames()
    {
        for (int i = 0; i < 4; i++)
        {
            Frame();
            if (Notice is { } waiting) waiting.GetType().GetField("RetryAt", All).SetValue(waiting, 0L);
            LobbySession.UpdateHostDisconnectCountdown();
        }
        Frame();
    }
    static NetNode Guest(Link link)
    {
        var guest = Node(NetRole.Client, link);
        Set(guest, "_hasRemote", true);
        Set(guest, "ID", 2);
        LobbySession._menuSelection = NetRole.Client;
        LobbySession._menuTransport = LobbySession.ConnectionTransport.Steam;
        return guest;
    }

    // C40. The reason and the page behind OK.
    static void Reasons()
    {
        ObserveLobby();
        ObserveMenu();
        var fail = lobby.GetMethod("NotifyClientConnectFailed", All);
        void Failed(string reason, bool steam, string[] words)
        {
            var link = new Link(GuestAccount);
            var guest = Guest(link);
            Set(guest, "_useSteamTransport", steam);
            if (!steam)
            {
                Set(guest, "_destEp", new IPEndPoint(IPAddress.Parse("192.0.2.10"), 1234));
                LobbySession._menuTransport = LobbySession.ConnectionTransport.Lan;
            }
            ClearPanel();
            var parameter = fail.GetParameters().FirstOrDefault();
            fail.Invoke(null, parameter == null ? null : new[] { Enum.Parse(parameter.ParameterType, reason) });
            var text = string.Join(" / ", Panel());
            Console.WriteLine($"join failed reason={reason} steam={steam}: [{text}] buttons={string.Join(",", Buttons.Select(b => b.Label))}");
            Check(words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)) && !text.Contains("Can't find lobby"), $"{reason} is named");
            Check(Buttons.Count == 1, "one button");
            if (Buttons.Count == 1) Buttons[0].OnClick();
            Check(steam ? joinPages == 1 && lanPages == 0 : lanPages == 1 && joinPages == 0, $"{reason}: OK returns to the {(steam ? "Steam" : "LAN")} page");
            LobbySession.ResetOriginalMainMenuUiState();
        }
        Failed("NoAnswer", true, new[] { "host", "answer" });
        Failed("SameAccount", true, new[] { "same Steam account" });
        Failed("Unreachable", false, new[] { "192.0.2.10:1234", "firewall" });
        Failed("Handshake", false, new[] { "did not finish" });

        // The real Steam path of two PCs on one account.
        var own = new Link(HostAccount);
        var same = Guest(own);
        Set(same, "_hasRemote", false);
        Set(same, "ID", 0);
        ClearPanel();
        Invoke(netNode, same, "ConnectWithRetrySteamBridgeAsync", CancellationToken.None);
        Until(() => Panel().Length > 0, 2000);
        Check(string.Join(" ", Panel()).Contains("same Steam account"), "one Steam account on both PCs is named");
        LobbySession.ResetOriginalMainMenuUiState();

        // A closed port on the host.
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var ep = (IPEndPoint)closed.LocalEndpoint;
        closed.Stop();
        ClearPanel();
        Invoke(typeof(ModEntry), ModEntry.Instance, "StartClientCore", (Action)(() => ModEntry._net = NetNode.CreateClient(Serilog.Log.Logger, ep)));
        Until(() => Panel().Length > 0, 25000);
        Console.WriteLine($"closed port: [{string.Join(" / ", Panel())}]");
        Check(string.Join(" ", Panel()).Contains(ep.ToString()), "the address and port that did not answer are named");
        LobbySession.ResetOriginalMainMenuUiState();

        // An invite that cannot be resolved must not send the player to a console.
        foreach (var (error, word) in new[] { ("Steam lobby host data is unavailable", "invite"), ("Steam lobby code does not exist", "code"),
            ("Cannot join your own Steam lobby", "own"), ("Steam API init failed. Ensure Steam client is running", "Steam is"), ("something else", "again") })
        {
            ClearPanel();
            Invoke(lobby, null, "FinishSteamJoin", title, false, new SteamConnect.JoinLobbyResult { LobbyId = 9, Error = error }, true);
            var text = string.Join(" / ", Panel());
            Check(!text.Contains("console", StringComparison.OrdinalIgnoreCase) && text.Contains(word, StringComparison.OrdinalIgnoreCase), $"invite failure \"{error}\": {text}");
        }
    }

    // C51. Outside a run there is no HUD.
    static void MenuNotices()
    {
        ObserveLobby();
        ObserveMenu();
        void Expect(string what, string word, int pages)
        {
            var text = Panel();
            Console.WriteLine($"{what}: panel=[{string.Join(" / ", text)}] toasts=[{string.Join(" / ", toasts)}] titles={titles}");
            Check(text.Any(t => t.Contains(word, StringComparison.OrdinalIgnoreCase)) && toasts.Count == 0, $"{what}: one menu notice, no toast");
            Check(Buttons.Count == 1 && Notice == null, $"{what}: one OK button");
            int before = joinPages + hostPages;
            if (Buttons.Count == 1) { var ok = Buttons[0]; Infos.Clear(); ok.OnClick(); MenuFrames(); }
            Check(joinPages + hostPages == before + pages && Panel().Length == 0, $"{what}: OK leaves the notice for good");
            LobbySession.ResetOriginalMainMenuUiState();
            ClearPanel();
        }

        var guest = Guest(new Link(GuestAccount));
        LobbySession._inClientWaitingMenu = true;
        ClearPanel();
        Invoke(netNode, guest, "CleanupClient");
        MenuFrames();
        Expect("host leaves a waiting guest", "host", 1);

        guest = Guest(new Link(GuestAccount));
        LobbySession._clientLaunchPhase = LobbySession.ClientLaunchPhase.Starting;
        ClearPanel();
        Invoke(netNode, guest, "CleanupClient");
        MenuFrames();
        Check(titles == 1 && Panel().Length == 0 && Notice != null, "a loading guest keeps the reason until the title");
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        LobbySession.ResetOriginalMainMenuUiState();
        MenuFrames();
        Expect("host leaves a loading guest", "host", 1);

        hud = Blank<dc.ui.HUD>();
        Patch(typeof(dc.ui.HUD).GetProperty("Class", All).GetMethod, nameof(HudClass));
        Patch(typeof(dc.ui._HUD).GetProperty("ME", All).GetMethod, nameof(Hud));
        Patch(typeof(dc.ui.HUD).GetProperty("isHidden", All).GetMethod, nameof(HudHidden));
        guest = Guest(new Link(GuestAccount));
        LobbySession.MarkInRun();
        ClearPanel();
        Invoke(netNode, guest, "CleanupClient");
        MenuFrames();
        Check(toasts.Count(t => t.Contains("host", StringComparison.OrdinalIgnoreCase)) == 1 && Panel().Length == 0 && Notice == null, "in a run the reason stays on the HUD");
        LobbySession.ResetOriginalMainMenuUiState();

        hud = null;
        Check(typeof(MultiplayerUI).GetProperty("SystemMessagesVisible", All)?.GetValue(null) is false, "without a HUD nobody reads a line on it");
        hud = Blank<dc.ui.HUD>();

        // His pause menu is open, or the map, a shop, a scene. The HUD is hidden behind it, with every line of the countdown.
        // The title that this run was started from is closed, but the mod can still hold it.
        var closed = Blank<TitleScreen>();
        foreach (bool leaves in new[] { false, true })
        {
            string how = leaves ? "and he quits himself during the countdown" : "until the countdown is over";
            guest = Guest(new Link(GuestAccount));
            LobbySession.MarkInRun();
            LobbySession.StoreTitleScreen(closed);
            ClearPanel();
            hudHidden = true;
            Invoke(netNode, guest, "CleanupClient");
            MenuFrames();
            Check(LobbySession._hostDisconnectCountdownActive && Panel().Length == 0 && titles == 0, $"pause menu open, {how}: the run goes on for the countdown");
            if (!leaves)
            {
                lobby.GetField("_hostDisconnectCountdownUntil", All).SetValue(null, DateTime.UtcNow);
                MenuFrames();
                Check(titles == 1 && Panel().Length == 0, "the countdown ends at the title");
            }
            else
            {
                // His game is gone, and the next frames still come before the new title.
                lobby.GetField("_hostDisconnectCountdownGame", All).SetValue(null, Blank<Game>());
                MenuFrames();
                Check(!LobbySession._hostDisconnectCountdownActive && Panel().Length == 0 && Notice != null, "his own quit ends the countdown, and the closed title gets no menu");
            }
            ClearPanel();
            hudHidden = false;
            OpenTitle();
            Expect($"pause menu open, {how}", "host was lost", 1);
        }
        GC.KeepAlive(closed);

        // The host refused this guest and already said why.
        guest = Guest(new Link(GuestAccount));
        LobbySession._inClientWaitingMenu = true;
        Set(guest, "_peerRefusalShown", 1);
        ClearPanel();
        Invoke(netNode, guest, "CleanupClient");
        MenuFrames();
        Check(toasts.Count == 0 && Panel().Length == 0 && Notice == null, "a refused guest reads only the refusal");
        LobbySession.ResetOriginalMainMenuUiState();

        void OpenTitle()
        {
            LobbySession.TryDisconnectWhenReturningToMainMenu();
            LobbySession.ResetOriginalMainMenuUiState();
            LobbySession.StoreTitleScreen(title);
            MenuFrames();
        }
        foreach (var role in new[] { NetRole.Host, NetRole.Client })
        {
            var node = Node(role, new Link(role == NetRole.Host ? HostAccount : GuestAccount));
            LobbySession.MarkInRun();
            ClearPanel();
            Invoke(lobby, null, "ExitRestart", node, 1L, "loading", "loading-timeout");
            Check(titles == 1, $"{role}: a failed restart returns to the title");
            OpenTitle();
            Check(Panel().Any(t => t.Contains(role == NetRole.Host ? "host again" : "connect again")), $"{role}: the notice says what this player can do next");
            Expect($"{role} restart failed", "restart", 1);
        }

        // The level of a door did not arrive. The run ends at once, and so does its HUD.
        guest = Guest(new Link(GuestAccount));
        LobbySession.MarkInRun();
        ClearPanel();
        LobbySession.AbortClientWorldSync("fixture level seed timeout");
        MenuFrames();
        Check(titles == 1 && Panel().Length == 0 && !guest.IsAlive, "a failed level sync leaves the run, the closed title stays empty");
        OpenTitle();
        Expect("level sync failed in a run", "synchronize", 1);

        // The host cancels the launch while the guest waits on its lobby page.
        foreach (bool ru in new[] { false, true })
        {
            russian = ru;
            guest = Guest(new Link(GuestAccount));
            LobbySession._inClientWaitingMenu = true;
            ClearPanel();
            var session = Guid.NewGuid();
            Fixture("Deliver", session, 1, false);
            LobbySession.ReceiveRunLaunchCancelPayload(RunLaunchWireCodec.BuildCancelLine(new RunLaunchCancel(session, 1, 1, "host_cancelled")).Split('|', 2)[1].TrimEnd());
            MenuFrames();
            var line = Panel().FirstOrDefault(t => t.Contains(ru ? "отменил" : "cancel", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"cancelled launch ru={ru}: panel=[{string.Join(" / ", Panel())}] toasts=[{string.Join(" / ", toasts)}]");
            Check(toasts.Count == 0 && line != null && guest.IsAlive, $"cancelled launch: the waiting page says so in {(ru ? "Russian" : "English")}");
            LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
            LobbySession.ResetOriginalMainMenuUiState();
        }
        russian = false;

        Patch(typeof(SteamConnect).GetMethod("TryOpenFriendsOverlay", All), nameof(Yes));
        ClearPanel();
        LobbySession.OpenSteamFriendsJoinOverlay(title);
        Check(toasts.Count == 0 && Panel().Any(t => t.Contains("Join Game")) && Buttons.Count == 1, "the Steam friends hint is on the page");
    }

    // C51, C37. The other half of a reason: the host is on its lobby page, where no toast can be drawn.
    static bool Compatible(ref bool __result, ref string __0) { __result = true; __0 = ""; return false; }
    static bool Label(ref string __result) { __result = "label"; return false; }
    static void HostPageLines()
    {
        ObserveLobby();
        ObserveMenu();
        foreach (var name in new[] { "PublishLobbyDifficulty", "DrawHostDifficulty", "ResolveCurrentSaveIsCustom" }) Patch(lobby.GetMethod(name, All), nameof(Skip));
        Patch(lobby.GetMethod("GetContinueButtonLabel", All), nameof(Label));
        Patch(lobby.GetMethod("IsHostContinueCompatible", All), nameof(Compatible));
        Patch(netNode.GetMethod("StartPair", All), nameof(Skip));
        var link = new Link(HostAccount);
        var host = Node(NetRole.Host, link);
        var reader = Read(host, link);
        void Show()
        {
            LobbySession._menuSelection = NetRole.Host;
            LobbySession._menuTransport = LobbySession.ConnectionTransport.Steam;
            LobbySession.ShowHostStatusMenu(title);
        }
        bool Says(string word) => Panel().Any(t => t.Contains(word, StringComparison.OrdinalIgnoreCase));
        foreach (bool pair in new[] { false, true })
        {
            if (pair) TwinCells.Pairs.PairMode.Request();
            Join(host, link);
            Show();
            ClearPanel();
            Show();
            Check(Panel().Length > 1 && !Says("disconnected"), $"pair={pair}: the page is drawn and says nothing about an earlier partner");
            int left = disconnects;
            link.Feed(GuestAccount, 0, "BYE");
            Until(() => disconnects == left + 1, 3000);
            MenuFrames();
            Console.WriteLine($"partner leaves the lobby pair={pair}: panel=[{string.Join(" / ", Panel())}] toasts=[{string.Join(" / ", toasts)}]");
            Check(disconnects == left + 1 && Says("disconnected from the server") && toasts.Count == 0, $"pair={pair}: the host page says that the partner left");
            Until(() => !((IDictionary)Get(host, "_steamClientIdsBySteam")).Contains(GuestAccount), 3000);
        }
        // The reopened Steam lobby uses the same line. Pair progress draws its own page.
        if (lobby.GetMethod("TellLobby", All) == null) Check(false, "the pair page draws a session line");
        else
        {
            Invoke(lobby, null, "TellLobby", "a new lobby is open");
            MenuFrames();
            Check(Says("a new lobby is open") && toasts.Count == 0, "the pair page draws a session line");
        }
        // Back, then another lobby.
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
        TwinCells.Pairs.PairMode.Leave();
        lobby.GetField("_pairOptions", All).SetValue(null, false);
        End(reader);
        Node(NetRole.Host, new Link(HostAccount));
        ClearPanel();
        Show();
        Console.WriteLine($"next lobby: panel=[{string.Join(" / ", Panel())}]");
        Check(Panel().Length > 1 && !Says("new lobby") && !Says("disconnected"), "the next lobby starts without the old line");
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
    }

    // C41. The second process that holds the lobby is gone.
    static void HostWorkerDies(bool run)
    {
        ObserveLobby();
        ObserveMenu();
        var link = new Link(HostAccount);
        var host = Node(NetRole.Host, link);
        LobbySession._menuSelection = NetRole.Host;
        LobbySession._inHostStatusMenu = !run;
        if (run) LobbySession.MarkInRun();
        ClearPanel();
        Invoke(netNode, host, "OnReliableSteamWriteFailed", 0UL);
        MenuFrames();
        Console.WriteLine($"host worker died run={run}: panel=[{string.Join(" / ", Panel())}] toasts=[{string.Join(" / ", toasts)}] role={LobbySession.CurrentRole}");
        if (run)
            Check(toasts.Count(t => t.Contains("lobby", StringComparison.OrdinalIgnoreCase)) == 1 && ReferenceEquals(LobbySession.NetRef, host) && LobbySession.IsInActualRun(),
                "the host keeps its run and reads that the lobby is closed");
        else
        {
            Check(LobbySession.NetRef == null && Panel().Length > 0 && Buttons.Count == 1, "the host lobby page ends with a reason");
            if (Buttons.Count == 1) Buttons[0].OnClick();
            Check(hostPages == 1, "OK returns to the hosting page");
        }
    }

    // C36. An invite accepted in the middle of a run.
    static int resolves, saves;
    static readonly ManualResetEventSlim resolved = new();
    static bool Resolve(ulong __0, ref SteamConnect.JoinLobbyResult __1, ref bool __result)
    {
        Interlocked.Increment(ref resolves);
        __1 = new() { LobbyId = __0, Error = "fixture" };
        __result = false;
        resolved.Set();
        return false;
    }
    static Game world;
    static bool closedWorld;
    static void GameClass(ref dc.pr._Game __result) => __result = Blank<dc.pr._Game>();
    static bool World(ref Game __result) { __result = world; return false; }
    static bool Closed(ref bool __result) { __result = closedWorld; return false; }
    static void InviteInRun(NetRole role)
    {
        ObserveLobby();
        ObserveMenu();
        hooks.Patch(typeof(Game).GetMethod("get_Class", All), postfix: new HarmonyMethod(typeof(LinkLoss).GetMethod(nameof(GameClass), All)));
        Patch(typeof(dc.pr._Game).GetMethod("get_ME", All), nameof(World));
        Patch(AccessTools.GetDeclaredMember(typeof(Game).GetMethod("get_destroyed", All)), nameof(Closed));
        world = Blank<Game>();
        Patch(typeof(SteamConnect).GetMethod("TryResolveJoinEndpointFromLobbyId", All), nameof(Resolve));
        Patch(lobby.GetMethod("PrepareSteamJoinConnectionUiOnly", All), nameof(Skip));
        Patch(lobby.GetMethod("ApplySteamPersonaUsername", All), nameof(Skip));
        var link = new Link(role == NetRole.Host ? HostAccount : GuestAccount);
        var node = Node(role, link);
        Set(node, "_hasRemote", true);
        if (role == NetRole.Host) Seated(node);
        LobbySession.MarkInRun();
        LobbySession._steamLobbyId = 481;
        ClearPanel();
        void Accept(ulong id) => Invoke(typeof(ModEntry), null, "EnqueueAndProcessOverlayJoin", id, "GameLobbyJoinRequested_t");
        void Settle() { Frames(150); }
        void Forget() => typeof(ModEntry).GetField("s_lastOverlayJoinTicks", All).SetValue(null, 0L);

        Accept(481); Settle();
        Check(ReferenceEquals(LobbySession.NetRef, node) && node.IsAlive && resolves == 0 && titles == 0, "an invite to the lobby of this run changes nothing");
        toasts.Clear();
        Accept(731); Settle();
        Console.WriteLine($"first accept role={role}: alive={node.IsAlive} titles={titles} resolves={resolves} toasts=[{string.Join(" / ", toasts)}]");
        Check(ReferenceEquals(LobbySession.NetRef, node) && node.IsAlive && titles == 0 && resolves == 0, "the first accept does not touch the run");
        Check(toasts.Count(t => t.Contains("again", StringComparison.OrdinalIgnoreCase) && t.Contains("20")) == 1, "the player reads how to confirm");
        // Steam repeats one accept through its launch data, also after the short duplicate window.
        Forget();
        Invoke(typeof(ModEntry), null, "EnqueueAndProcessOverlayJoin", 731UL, "SteamApps.GetLaunchQueryParam"); Settle();
        Check(node.IsAlive && titles == 0, "the launch data of the same accept is no second accept");
        Forget();
        Accept(999); Settle();
        Check(node.IsAlive && titles == 0, "another lobby starts its own confirmation");
        Forget();
        Accept(731); Settle();
        Check(node.IsAlive && titles == 0, "going back to the first lobby does too");
        var until = lobby.GetField("_inviteConfirmUntil", All);
        until?.SetValue(null, Environment.TickCount64 - 1);
        Forget();
        Accept(731); Settle();
        Check(until != null && node.IsAlive && titles == 0, "an accept after the 20 s asks again");
        Forget();
        Accept(731); Settle();
        Check(titles == 1 && resolves == 0 && LobbySession._pendingOverlayJoinLobbyId == 731, "the second accept in time leaves through the title and keeps the invite");
        // The native title opens now.
        closedWorld = true;
        LobbySession.TryDisconnectWhenReturningToMainMenu();
        LobbySession.ResetOriginalMainMenuUiState();
        LobbySession.StoreTitleScreen(title);
        LobbySession.ProcessPendingOverlayJoinRequest(title);
        Check(resolved.Wait(3000) && resolves == 1 && LobbySession._pendingOverlayJoinLobbyId == null, "the title joins the invited lobby once");
        ulong partner = role == NetRole.Host ? GuestAccount : HostAccount;
        string goodbye = role == NetRole.Host ? "KICK" : "BYE";
        Check(SpinWait.SpinUntil(() => link.DisposedAt != 0, 3000) && link.Count(partner, goodbye) == 1 && link.At(goodbye) < link.DisposedAt,
            "the partner was told once, before the link closed");
        Frames(100);

        // The run flag outlives a solo run. At the title one accept is enough.
        world = null;
        LobbySession._inActualRun = true;
        Forget();
        toasts.Clear();
        Accept(888);
        Check(Until(() => resolves == 2, 3000) && toasts.Count == 0, "at the title an invite joins at once, also after a solo run");
        Frames(100);

        // A kept invite does not fire at some later title.
        LobbySession._pendingOverlayJoinLobbyId = 555;
        lobby.GetField("_pendingOverlayJoinUntil", All)?.SetValue(null, Environment.TickCount64 - 1);
        LobbySession.ProcessPendingOverlayJoinRequest(title);
        Frames(100);
        Check(resolves == 2 && LobbySession._pendingOverlayJoinLobbyId == null, "an old invite is dropped");
    }

    // XFIXA X6. A scene, a dialog or a popup is open at the second accept. Native code saves nothing then (User.prepareSave), so
    // the player leaves when it is over, and the save of the pause menu runs first.
    static bool sceneOpen;
    static readonly List<string> order = new();
    static bool SceneOpen(ref bool __result) { __result = sceneOpen; return false; }
    static bool WriteSave(ref bool __result) { order.Add(sceneOpen ? "refused save" : "save"); __result = !sceneOpen; return false; }
    static bool Leave() { order.Add("title"); titles++; return false; }
    static void MainClass(ref dc._Main __result) => __result = Blank<dc._Main>();
    static bool MainInstance(ref dc.Main __result) { __result = Blank<dc.Main>(); return false; }
    static void InviteInScene(NetRole role)
    {
        ObserveLobby();
        ObserveMenu();
        hooks.Unpatch(lobby.GetMethod("ForceExitToMainMenu", All), HarmonyPatchType.Prefix, hooks.Id);
        Patch(lobby.GetMethod("ForceExitToMainMenu", All), nameof(Leave));
        var node = Node(role, new Link(role == NetRole.Host ? HostAccount : GuestAccount));
        hooks.Patch(typeof(Game).GetMethod("get_Class", All), postfix: new HarmonyMethod(typeof(LinkLoss).GetMethod(nameof(GameClass), All)));
        Patch(typeof(dc.pr._Game).GetMethod("get_ME", All), nameof(World));
        Patch(AccessTools.GetDeclaredMember(typeof(Game).GetMethod("get_destroyed", All)), nameof(Closed));
        Patch(typeof(Game).GetMethod("hasCinematic", All), nameof(SceneOpen));
        hooks.Patch(typeof(dc.Main).GetMethod("get_Class", All), postfix: new HarmonyMethod(typeof(LinkLoss).GetMethod(nameof(MainClass), All)));
        Patch(typeof(dc._Main).GetMethod("get_ME", All), nameof(MainInstance));
        Patch(typeof(dc.Main).GetMethod("writeSave", All), nameof(WriteSave));
        world = Blank<Game>();
        LobbySession.MarkInRun();
        LobbySession._steamLobbyId = 481;
        void Accept(ulong id) { LobbySession.HandleSteamOverlayJoinRequest(id); Ticks(1); }
        ClearPanel(); order.Clear();
        sceneOpen = true;
        Accept(731); Accept(731); Ticks(10);
        Console.WriteLine($"scene open role={role}: order=[{string.Join(",", order)}] toasts=[{string.Join(" / ", toasts)}]");
        Check(order.Count == 0 && node.IsAlive, "the scene is not cut off, and nothing pretends to save");
        Check(toasts.Count(t => t.Contains("after this scene")) == 1, "the player reads when he leaves");
        Accept(731);
        Check(order.Count == 0 && toasts.Count(t => t.Contains("20")) == 1 && toasts.Count(t => t.Contains("after this scene")) == 2, "a third accept does not start the question again");
        // Longer than the time a kept invite lives. The pressed accept is not lost.
        lobby.GetField("_pendingOverlayJoinUntil", All).SetValue(null, Environment.TickCount64 - 1);
        Ticks(2);
        sceneOpen = false;
        Ticks(3);
        Console.WriteLine($"scene over role={role}: order=[{string.Join(",", order)}] kept={LobbySession._pendingOverlayJoinLobbyId}");
        Check(order.SequenceEqual(new[] { "save", "title" }) && LobbySession._pendingOverlayJoinLobbyId == 731, "then he saves and leaves, once, with the invite");
        Check(Environment.TickCount64 < (long)lobby.GetField("_pendingOverlayJoinUntil", All).GetValue(null), "the title can still take it");
        // The run ended by itself first, and its title has taken the invite.
        LobbySession._pendingOverlayJoinLobbyId = null; order.Clear(); toasts.Clear();
        sceneOpen = true; Accept(999); Accept(999);
        LobbySession._pendingOverlayJoinLobbyId = null;
        sceneOpen = false; Ticks(5);
        Check(order.Count == 0, "a title that was faster ends the wait");
        world = null;
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
    }

    // C38. Steam publishes a lobby membership a moment after the join.
    static int memberChecks, memberJoins, memberAfter;
    static bool Member(ref bool __result) { __result = Interlocked.Increment(ref memberChecks) > memberAfter; return false; }
    static bool JoinLobby(ulong __0) { if (__0 == 731) memberJoins++; return false; }
    static bool Started(ref bool __result) { __result = true; return false; }
    static void Membership()
    {
        ObserveLobby();
        ObserveMenu();
        Patch(typeof(SteamConnect).GetMethod("JoinLobbyBestEffort", All), nameof(JoinLobby));
        Patch(lobby.GetMethod("StartNetwork", All), nameof(Started));
        Patch(lobby.GetMethod("ShowClientWaitingMenu", All), nameof(Skip));
        Invoke(lobby, null, "PublishSteamClient", title, new SteamConnect.JoinLobbyResult { Success = true, LobbyId = 731, HostSteamId = 101 });
        Check(memberJoins == 1, "a guest who came by invite or code joins the lobby in this process");
        WorkerMember();

        Patch(typeof(SteamP2PWorkerBridge).GetMethod("IsPairMember", All), nameof(Member));
        const ulong hostId = 0x0110000100000000UL + 39734373UL, guestId = 0x0110000100000000UL + 39734474UL;
        var link = new Link(guestId);
        var guest = Guest(link);
        Set(guest, "_steamHostId", new CSteamID(hostId));
        Set(guest, "_observedPairHost", hostId);
        var proof = netNode.GetMethod("ProvePairMember", All);
        if (proof == null) { Check(false, "the membership check is repeated"); return; }
        memberAfter = 4;
        var clock = Stopwatch.StartNew();
        var players = (TwinCells.Pairs.PairIdentity)Invoke(netNode, guest, "ProvePairMember", null, hostId, 731UL, hostId, 1);
        Check(players.Peer.Value == $"steam:{hostId}" && memberChecks == 5 && clock.ElapsedMilliseconds is > 500 and < 4000,
            $"a membership that appears after {clock.ElapsedMilliseconds} ms is accepted (checks={memberChecks})");
        memberChecks = 0;
        memberAfter = int.MaxValue;
        clock.Restart();
        string message = "";
        try { Invoke(netNode, guest, "ProvePairMember", null, hostId, 731UL, hostId, 1); }
        catch (InvalidOperationException ex) { message = ex.Message; }
        Check(message.Contains("Steam lobby") && clock.ElapsedMilliseconds is > 3000 and < 9000, $"a guest that never appears is refused after {clock.ElapsedMilliseconds} ms: {message}");
        memberChecks = 0;
        var ending = Task.Run(() => { try { Invoke(netNode, guest, "ProvePairMember", null, hostId, 731UL, hostId, 1); return "accepted"; } catch (Exception ex) { return ex.GetType().Name; } });
        Thread.Sleep(300);
        LobbySession.EndNetworkSession(LobbySession.SessionExit.Menu);
        Check(ending.Wait(1500), "the check ends with its session");
    }

    public static int Run(string folder, string which)
    {
        Fixture("Install");
        fixture.GetField("folder", All).SetValue(null, folder);
        switch (which)
        {
            case "stranger": Stranger(); break;
            case "stale-kick": StaleKick(); break;
            case "returned": case "hello-retry": Returned(which == "hello-retry"); break;
            case "late-id": NoLateHello(); break;
            case "returned-outage": ReturnedOutage(); break;
            case "pair-stall": PairStall(); break;
            case "host-page": HostPageLines(); break;
            case "worker-closed-lobby": case "worker-closed-run": case "worker-closed-partner": WorkerLobbyLost(which["worker-closed-".Length..]); break;
            case "outage-host": case "outage-guest": Outage(which == "outage-host" ? NetRole.Host : NetRole.Client); break;
            case "controls": Controls(); break;
            case "slow-host": SlowHost(); break;
            case "slow-host-guest": SlowHostGuest(); break;
            case "reasons": Reasons(); break;
            case "menu": MenuNotices(); break;
            case "worker-lobby": case "worker-run": HostWorkerDies(which == "worker-run"); break;
            case "invite-host": case "invite-guest": InviteInRun(which == "invite-host" ? NetRole.Host : NetRole.Client); break;
            case "invite-scene-host": case "invite-scene-guest": InviteInScene(which == "invite-scene-host" ? NetRole.Host : NetRole.Client); break;
            case "worker-closed-pair": case "worker-died-pair": ClosedPairLobby(which == "worker-died-pair"); break;
            case "chooser-host": case "chooser-guest": UnderChooser(which == "chooser-host" ? NetRole.Host : NetRole.Client); break;
            case "member": Membership(); break;
            default: throw new ArgumentOutOfRangeException(nameof(which));
        }
        Console.WriteLine($"{which}: {(failures.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", failures))}");
        return failures.Count;
    }
}
