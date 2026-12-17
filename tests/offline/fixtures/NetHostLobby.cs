using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using Serilog;
using Steamworks;
using TwinCells.Pairs;
using dc.level;

// The same two managed endpoints, readers, graph hooks and patched CSF world handler as ChallengeSeedJoin.
// The runner gives each group a separate process and a private folder for synthetic PAIR profiles.
public static partial class ChallengeSeedJoin
{
    static readonly string[] RunLevels = {
        "PrisonStart", "T_Courtyard", "PrisonCourtyard", "Challenge", "T_PrisonCorrupt", "PrisonCorrupt",
        "T_Ossuary", "Ossuary", "T_Bridge", "Bridge", "T_StiltVillage", "StiltVillage", "T_ClockTower",
        "ClockTower", "T_TopClockTower", "TopClockTower", "T_Castle", "Castle", "Challenge", "T_Throne", "Throne"
    };

    static Dictionary<string,string> Payloads(NetNode net, bool seeds) =>
        (Dictionary<string,string>)GetField(net, seeds ? "_cachedHostLevelSeedsByLevelId" : "_cachedHostLevelGraphsByLevelId")!;

    static void PublishLevel(NetNode net, string id, int seq, bool graphFirst = false)
    {
        string json = $"{{\"LevelId\":\"{id}\",\"Seq\":{seq},\"Nodes\":[{{\"Uid\":\"root\"}}]}}";
        if (graphFirst) net.SendLevelGraph(id, json);
        net.SendLevelSeed(id, seq);
        if (!graphFirst) net.SendLevelGraph(id, json);
    }

    static void CacheReplay()
    {
        foreach (bool graphFirst in new[] { false, true })
        {
            var net = NewNode(true, true);
            var seeds = Payloads(net, true);
            var graphs = Payloads(net, false);
            var seen = new HashSet<string>();
            int seq = 0;
            foreach (var id in RunLevels)
            {
                PublishLevel(net, id, ++seq, graphFirst);
                seen.Add(id);
                Check(seen.SetEquals(seeds.Keys) && seen.SetEquals(graphs.Keys) &&
                      seeds.GetValueOrDefault(id) == $"{id}|{seq}|{seq}" &&
                      graphs.GetValueOrDefault(id)?.Contains($"\"Seq\":{seq},") == true,
                      $"NET-01 graphFirst={graphFirst} distinct={seen.Count} current={id} cached={seeds.Count}/{graphs.Count}");
            }

            CallOn(net, "ClearHostRoomAuthorityLocked");
            var ids = Enumerable.Range(1, 70).Select(i => "room" + i).ToArray();
            for (int i = 0; i < ids.Length; i++)
            {
                // A revisit replaces the value without changing the original insertion order.
                if (i == 64) PublishLevel(net, ids[0], ++seq, graphFirst);
                PublishLevel(net, ids[i], ++seq, graphFirst);
                if (i < 63) continue;
                var expected = ids.Skip(i - 63).Take(64).ToHashSet();
                Check(expected.SetEquals(seeds.Keys) && expected.SetEquals(graphs.Keys),
                      $"NET-01 graphFirst={graphFirst} insert={i+1} keep={ids[i-63]}..{ids[i]}");
            }

            // Reuse a previous id after a cut. A stale insertion stamp must not make it the first victim.
            CallOn(net, "ClearPairCaches");
            PublishLevel(net, "first", ++seq);
            foreach (var id in ids.TakeLast(64)) PublishLevel(net, id, ++seq);
            Check(seeds.Count == 64 && graphs.Count == 64 && !seeds.ContainsKey("first") && !graphs.ContainsKey("first"),
                  "NET-01 PAIR cut resets both insertion orders");
        }

        var host = NewPeer("restart", true, true, 0);
        Use(host);
        PublishLevel(host.Net, "room0", 1);
        long generation = host.Net.BeginHostRestart(RunSeed);
        host.Net.SendLevelSeed("PrisonStart", 2);
        host.Net.SendLevelGraph("PrisonStart", "{\"LevelId\":\"PrisonStart\",\"Seq\":3}", 3, 5);
        Check(generation > 0 && host.Net.FinishHostRestart(generation, null, new RunLevelReady(Guid.NewGuid(), 1, 1, "PrisonStart")),
              "NET-01 restart publishes its complete pair");
        for (int i = 0; i < 64; i++) PublishLevel(host.Net, "room" + i, 4 + i);
        foreach (bool seed in new[] { true, false })
        {
            var cache = Payloads(host.Net, seed);
            Check(cache.Count == 64 && cache.ContainsKey("room0") && !cache.ContainsKey("PrisonStart"),
                  $"NET-01 restart stamps reset seed={seed}");
        }
    }

    static RunLaunchDescriptor Commit(Peer host, bool resume)
    {
        Use(host);
        var descriptor = RunLaunchCoordinator.CreateOrReuseHostDescriptor(RunSeed, 1,
            resume ? RunLaunchDescriptor.ContinueKind : RunLaunchDescriptor.NewGameKind, "PrisonStart", null, 0, 0, 0, 0, 2, 0);
        host.Net.SendRunLaunchCommit(descriptor);
        host.Net.SendSeed(descriptor.Sequence, RunSeed, descriptor.LaunchKind);
        host.Net.SendRunLaunchExecute(RunLaunchCoordinator.MarkHostExecute(descriptor));
        return descriptor;
    }

    static (Peer Host, Peer Guest, RunLaunchDescriptor Descriptor) StartCachedRun(bool steam)
    {
        var host = NewPeer("host", true, steam, 0);
        var guest = NewPeer("guest", false, steam, 0);
        Connect(host, guest); // Already connected when the host commits, so the guest will issue ACT, not GET.
        var descriptor = Commit(host, resume: steam);
        RunLaunchCoordinator.MarkLocalLoading(1, "host_load");
        RunLaunchCoordinator.MarkLocalPlaying("PrisonStart");
        Receive(guest, ["RUNCOMMIT|" + GetField(host.Net, "_cachedHostRunCommitPayload"),
                        "RUNEXEC|" + GetField(host.Net, "_cachedHostRunExecutePayload")], null, 1);
        RunLaunchCoordinator.MarkLocalLoading(1, "guest_load");
        RunLaunchCoordinator.MarkLocalPlaying("PrisonStart");
        LobbySession._inActualRun = true;
        return (host, guest, descriptor);
    }

    static string RequestActivation(Peer host, Peer guest, string id, int seq)
    {
        foreach (var seat in new[] { host, guest })
        {
            Use(seat);
            var map = Blank<LevelMap>();
            map.id = Text(id);
            map.seed = seq;
            seat.Game.curLevel = seat.Hero._level = NewLevel(seat.Game, map, false);
            Rebuild(seat, seat.Game.curLevel);
        }
        Frame(host);
        var epoch = Await(() => Drain(host, "202"), "CSFEPOCH|");
        Receive(guest, epoch.Where(l => l.StartsWith("CSFEPOCH|")).ToArray(), null, 1);
        Frame(guest);
        return Await(() => Drain(guest, "101"), "CSFJACT|").Single(l => l.StartsWith("CSFJACT|"));
    }

    static void LateActivation(bool steam)
    {
        var (host, guest, descriptor) = StartCachedRun(steam);
        int seq = 0;
        foreach (string id in RunLevels)
        {
            Use(host);
            PublishLevel(host.Net, id, ++seq);
            if (seq != 14 && id != "Throne") continue;
            var act = RequestActivation(host, guest, id, seq);
            Receive(host, [act], host.Connection, 2);
            var world = new List<string>();
            SpinWait.SpinUntil(() => {
                world.AddRange(Drain(host, "202"));
                return world.Any(l => l.StartsWith("CSFJMOBPART|"));
            }, 3000);
            var header = world.SingleOrDefault(l => l.StartsWith("CSFJLEVEL|"));
            Check(header != null && header.Contains($"\"Level\":\"{id}\"") && world.Any(l => l.StartsWith("CSFJMOBPART|")),
                  $"NET-01 {descriptor.LaunchKind} {id} CSFJACT header={header != null}");
            if (header != null) Receive(guest, world.ToArray(), null, 1);
        }
        if (!steam) return;
        // Reconnect on a fresh physical link in the same slot, then request the final pair again.
        Use(host);
        CallOn(host.Net, "RemoveRestartPeer", host.Connection);
        ((IDictionary)GetField(host.Net, "_steamClients")!).Clear();
        var replay = Snapshot(host);
        Check(replay.Count(l => l.StartsWith("LSEED|")) == 20 && replay.Count(l => l.StartsWith("LGRAPH|")) == 20,
              "NET-01 reconnect replay carries all 20 pairs");
        Receive(host, ["LSEEDREQ|Throne", "LGRAPHREQ|Throne"], host.Connection, 2);
        ((NetNode.SteamClientConnection)host.Connection!).WorldWrites.Tail.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        var resend = Drain(host, "202");
        Check(resend.Any(l => l.StartsWith("LSEED|Throne|")) && resend.Any(l => l.StartsWith("LGRAPH|") && l.Contains("Throne")),
              "NET-01 Throne seed and graph replayed on request");
    }

    const string CustomRules = "{\n  \"test\": \"правила\"\n}";
    static string? appliedRules;
    public static bool RecordRules(string __0, ref bool __result)
    {
        appliedRules = __0;
        __result = true;
        return false;
    }

    static string[] Snapshot(Peer host)
    {
        Use(host);
        var peer = new NetNode.SteamClientConnection(new CSteamID(202), 2);
        peer.TryCompleteHandshake();
        ((IDictionary)GetField(host.Net, "_steamClients")!).Add(2, peer);
        host.Connection = peer;
        var replay = (Task)CallOn(host.Net, "SendInitialStateToSteamClient", peer, true)!;
        var first = Await(() => Drain(host, "202"), "RESTART|baseline|");
        CallOn(host.Net, "ReceiveJoinReceipt", peer, "RESTART|ack|0");
        replay.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return first.Concat(Drain(host, "202")).ToArray();
    }

    static string[] Beacon(Peer host)
    {
        Use(host);
        var peer = (NetNode.SteamClientConnection)host.Connection!;
        if (!host.Net.TryResendCachedHostRunLaunch(1, out bool confirmed) || confirmed)
            throw new InvalidOperationException("expected an unconfirmed launch");
        peer.WorldWrites.Tail.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return Drain(host, "202");
    }

    static void CheckGuest(string[] lines, string source, string assigned)
    {
        var guest = NewPeer(source, false, true, 0);
        Use(guest);
        LobbySession._role = NetRole.Client;
        LobbySession._remoteSeedSequence = 0;
        LobbySession._genArrived = LobbySession._seedArrived = false;
        LobbySession._clientLevelGraphWaitExpired = true; // grace elapsed, isolate the rules prerequisite
        LobbySession.ClearRemoteCustomGameDataState();
        appliedRules = null;
        RunLaunchCoordinator.OnRemoteConnected(NetRole.Client);
        Receive(guest, ["RESTART|baseline|0|0|0", assigned], null, 1);
        Console.WriteLine("Replay tags=" + string.Join(",", lines.Select(l => l.Split('|')[0])));
        Receive(guest, lines.Where(l => l.StartsWith("GEN|") || l.StartsWith("BOSSRUNE|") ||
            l.StartsWith("SEED|") || l.StartsWith("CGDATA|")).ToArray(), null, 1);
        Console.WriteLine($"Prereqs {source} custom={RunLaunchCoordinator.GetPendingLaunchIntent().Custom} gen={LobbySession._genArrived} seed={LobbySession._seedArrived} boss={GameDataSync.HasRemoteBossRune()} ready={LobbySession.IsPendingLaunchReadyForAutoStartLocked()}");
        Check(RunLaunchCoordinator.GetPendingLaunchIntent().Custom && LobbySession._genArrived &&
              LobbySession._seedArrived && GameDataSync.HasRemoteBossRune() && !LobbySession.IsPendingLaunchReadyForAutoStartLocked(),
              $"LOBBY-L14 {source} waiting for rules application only");
        var actions = (IDictionary)StaticField(Pump, "_criticalCoalescedActions")!;
        const string key = "game:apply-custom-game-data";
        if (actions[key] is Action apply) { actions.Remove(key); apply(); }
        bool ready = LobbySession.IsPendingLaunchReadyForAutoStartLocked();
        int copies = lines.Count(l => l == "CGDATA|" + Convert.ToBase64String(Encoding.UTF8.GetBytes(CustomRules)));
        Check(copies == 1 && ready && appliedRules == CustomRules, $"LOBBY-L14 {source} CGDATA={copies} ready={ready}");
    }

    static void CustomReplay()
    {
        Stub(Lobby.GetMethod("TryWriteLocalCustomGameDataJson", Static), nameof(RecordRules));
        var host = NewPeer("host", true, true, 0);
        Use(host);
        var net = host.Net;
        void Announce(bool custom)
        {
            net.SendLaunchMode((int)PendingLaunchAction.NewGame, custom, false, false, null, false, null, 0);
            net.SendGeneratePayload("{\"launchAction\":\"NewGame\",\"launchCustom\":" + (custom ? "true" : "false") + "}");
        }
        Announce(true);
        net.SendCustomGameData(CustomRules);
        net.SendBossRune(0);
        Commit(host, false);
        var snapshot = Snapshot(host);
        var beacon = Beacon(host);
        var assigned = snapshot.Single(l => l.StartsWith("ID|"));
        CheckGuest(snapshot, "late snapshot CGDATA before GEN", assigned);
        CheckGuest(beacon, "beacon GEN before CGDATA", assigned);
        Use(host);
        Announce(true);
        net.SendCustomGameData(CustomRules); // also exercise the already-connected live path
        var live = Await(() => Drain(host, "202"), "CGDATA|");
        Check(live.Count(l => l.StartsWith("CGDATA|")) == 1, "LOBBY-L14 connected Custom sends exactly once");
        Announce(false);
        Check(!Beacon(host).Any(l => l.StartsWith("CGDATA|")), "LOBBY-L14 Normal supersedes connected Custom");
        net.SendCustomGameData(CustomRules);
        _ = Await(() => Drain(host, "202"), "CGDATA|");
        CallOn(net, "RemoveRestartPeer", host.Connection);
        ((IDictionary)GetField(net, "_steamClients")!).Clear();
        Announce(false);
        var normal = Snapshot(host);
        Check(normal.Any(l => l.StartsWith("GEN|")) && !normal.Any(l => l.StartsWith("CGDATA|")) &&
              !Beacon(host).Any(l => l.StartsWith("CGDATA|")), "LOBBY-L14 Normal while alone, reused seat gets no stale rules");
    }

    static string pairFolder = "";
    public static bool TestSaveRoot(ref string __result)
    {
        __result = Path.Combine(pairFolder, current!.Name, "save");
        return false;
    }
    public static bool TestPins(ref string __result)
    {
        __result = Path.Combine(pairFolder, current!.Name, "test-identity", "peers");
        return false;
    }
    public static bool ReturnToManual()
    {
        PairMode.Leave(); // skip the actual menu redraw and local slot reads
        return false;
    }
    static int proofs, missingPlayers;
    public static void ObserveAccept(object __instance)
    {
        Interlocked.Increment(ref proofs);
        if (((PairProof)__instance).Players == null) Interlocked.Increment(ref missingPlayers);
    }

    static void RetryMatrix(string folder)
    {
        Stub(Lobby.GetMethod("GetSaveRootPath", Static), nameof(TestSaveRoot));
        Stub(Lobby.GetMethod("get_PairPins", Static), nameof(TestPins));
        Stub(Lobby.GetMethod("PairDeclinedByPartner", Static), nameof(ReturnToManual));
        Stub(typeof(PairProof).GetMethod("Accept", Inst), nameof(ObserveAccept));
        foreach (bool hostDeclines in new[] { true, false })
        foreach (bool declinerFirst in new[] { false, true })
        foreach (bool delayedDuplicate in new[] { false, true })
        {
            pairFolder = Path.Combine(folder, $"retry-{hostDeclines}-{declinerFirst}-{delayedDuplicate}");
            Retry(hostDeclines, declinerFirst, delayedDuplicate);
        }
    }

    static void Retry(bool hostDeclines, bool declinerFirst, bool delayedDuplicate)
    {
        var host = NewPeer("host", true, false, 0);
        var guest = NewPeer("guest", false, false, 0);
        foreach (var seat in new[] { host, guest })
        {
            SetField(seat.Net, "_pairProblem", new PairProblem());
            if (!seat.Host)
                foreach (string field in new[] { "_hostCacheSync", "_cachedHostLevelSeedsByLevelId",
                             "_cachedHostLevelGraphsByLevelId", "_remoteDifficulty" })
                    SetField(seat.Net, field, Activator.CreateInstance(FieldOf(typeof(NetNode), field).FieldType, true));
        }
        Receive(guest, [((string)Call(typeof(NetNode), "BuildWelcomeLine")!).Trim()], null, 1);
        Connect(host, guest);
        var a = hostDeclines ? guest : host;
        var b = hostDeclines ? host : guest;
        string label = $"NET-04 {b.Name} declines, {(declinerFirst ? b : a).Name} retries first, delayed={delayedDuplicate}";
        proofs = missingPlayers = 0;

        // PairMode is process-wide. Swap only after the previous worker's mailbox has drained.
        var modes = new Dictionary<Peer,(bool Requested, PairSession? Session)>();
        Peer? active = null;
        void SelectSeat(Peer seat)
        {
            if (active == seat) return;
            if (active != null) modes[active] = (PairMode.Enabled, PairMode.Bound);
            var prior = modes.GetValueOrDefault(seat);
            FieldOf(typeof(PairMode), "requested").SetValue(null, prior.Requested);
            FieldOf(typeof(PairMode), "current").SetValue(null, prior.Session);
            LobbySession._playerId = new string(seat.Host ? 'a' : 'b', 32);
            Use(active = seat);
        }
        void Flush(Peer seat)
        {
            if (seat.Net.CurrentPairLink?.Worker is not { } worker) return;
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (worker.Post(_ => drained.TrySetResult()))
                Task.WhenAny(drained.Task, worker.Finished).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        void Open(Peer seat)
        {
            SelectSeat(seat);
            PairMode.Request();
            seat.Net.StartPair();
            Flush(seat);
        }
        void Feed(Peer seat, params string[] lines)
        {
            SelectSeat(seat);
            Receive(seat, lines, seat.Connection, seat.Host ? 2 : 1);
            Flush(seat);
        }
        static string[] Outgoing(Peer seat) => Drain(seat, "").Where(l => l.StartsWith("PAIR_")).ToArray();
        static void Callback(string key)
        {
            var callbacks = (IDictionary)StaticField(Pump, "_coalescedMainThreadActions")!;
            if (callbacks[key] is Action callback) { callbacks.Remove(key); callback(); }
        }

        try
        {
            Open(a);
            var old = Outgoing(a).Single(l => l.StartsWith("PAIR_ID|"));
            Feed(b, old);
            Callback("pair:offer");
            Check(b.Net.HasPairOffer && !b.Net.PairLinked && !PairMode.Enabled, label + " manual offer");
            b.Net.DeclinePair();
            var refusal = Await(() => Outgoing(b), "PAIR_NO|");
            Feed(a, refusal);
            Callback("pair:declined");
            PairMode.Retiring.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Check(!PairMode.Enabled && !a.Net.HasPairOffer && !b.Net.HasPairOffer, label + " back to manual");
            Feed(b, old);
            Check(!b.Net.HasPairOffer && b.Net.PairWorldOpen, label + " declined ID cannot reopen");

            var first = declinerFirst ? b : a;
            var second = declinerFirst ? a : b;
            Open(first);
            var fresh = Outgoing(first).Single(l => l.StartsWith("PAIR_ID|"));
            Feed(second, fresh); // drain completely before the second player opens the panel
            Callback("pair:offer");
            Check(second.Net.CurrentPairLink?.Offer == fresh && !PairMode.Enabled && !second.Net.PairLinked,
                  label + " fresh offer staged without consent");
            if (delayedDuplicate && declinerFirst)
                Feed(b, old); // stale frame arrives after local opt-in, before the peer sends its new ID
            Open(second);
            if (delayedDuplicate && !declinerFirst)
                Feed(b, old); // stale frame behind the staged offer must not reach Identify again
            for (int step = 0; step < 8; step++)
            {
                var from = step % 2 == 0 ? second : first;
                var batch = Outgoing(from);
                if (batch.Length == 0) break;
                Feed(from == a ? b : a, batch);
            }
            var left = a.Net.CurrentPairLink?.Worker?.Current?.View.Status;
            var right = b.Net.CurrentPairLink?.Worker?.Current?.View.Status;
            Check(proofs == 2 && missingPlayers == 0 && left == PairCopy.Ready && right == PairCopy.Ready &&
                  !a.Net.PairWorldOpen && !b.Net.PairWorldOpen,
                  $"{label} status={left}/{right} proofs={proofs} missingPlayers={missingPlayers}");
        }
        finally
        {
            foreach (var seat in new[] { a, b })
            {
                SelectSeat(seat);
                seat.Net.RetirePair(seat.Connection, true);
                PairMode.Retiring.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                PairMode.Leave();
            }
            Reset();
        }
    }

    static void Negotiation()
    {
        // Bind just the wire hooks, leaving native UI, config and combat hooks out of the replay.
        var color = typeof(LobbyColor);
        var combo = typeof(ComboFixWire);
        var net = typeof(NetNode);
        foreach (var type in new[] { color, combo })
        {
            Hooks.Patch(net.GetMethod("RejectIncompatiblePeer", Inst), postfix: new HarmonyLib.HarmonyMethod(type, "AfterReject"));
            Hooks.Patch(net.GetMethod("HandleLine", Inst), prefix: new HarmonyLib.HarmonyMethod(type, "BeforeHandleLine"));
        }
        foreach (var name in new[] { "_clientsLock", "_clients", "_steamClients" })
            FieldOf(color, name).SetValue(null, FieldOf(net, name));
        FieldOf(color, "_tcpComplete").SetValue(null, net.GetNestedType("ClientConnection", Inst)!.GetProperty("HandshakeComplete"));
        FieldOf(color, "_steamComplete").SetValue(null, typeof(NetNode.SteamClientConnection).GetProperty("HandshakeComplete"));
        FieldOf(color, "_sendLineSafe").SetValue(null, net.GetMethod("SendLineSafe", Inst));
        FieldOf(color, "_sendTcp").SetValue(null, net.GetMethod("SendLineToClientSafe", Inst));
        FieldOf(color, "_sendSteam").SetValue(null, net.GetMethod("SendLineToSteamClientSafe", Inst));
        FieldOf(color, "_installed").SetValue(null, true);
        FieldOf(color, "_live").SetValue(null, true);
        FieldOf(typeof(ComboFixPatch), "_installed").SetValue(null, true);
        FieldOf(typeof(ComboFixPatch), "<PartBOn>k__BackingField").SetValue(null, true);
        ComboFixPatch.SendLineMethod = net.GetMethod("SendLineSafe", Inst);

        foreach (bool steam in new[] { true, false })
        foreach (bool preselected in new[] { true, false })
        {
            string label = $"{(steam ? "Steam" : "TCP")} preselected={preselected}";
            var host = NewPeer("host", true, steam, 0);
            var guest = NewPeer("guest", false, steam, 0);
            SetField(guest.Net, "_remoteDifficulty", Activator.CreateInstance(FieldOf(net, "_remoteDifficulty").FieldType, true));
            if (preselected) PairMode.Request();
            Receive(guest, [((string)Call(net, "BuildWelcomeLine")!).Trim()], null, 1);
            Connect(host, guest);
            if (!preselected) PairMode.Request();
            LobbySession.ApplyReceivedPendingLaunch("LoadSave", false, false);
            var links = (System.Runtime.CompilerServices.ConditionalWeakTable<NetNode, LobbyColorRules.ClientLink>)StaticField(color, "ClientLinks")!;
            if (!links.TryGetValue(guest.Net, out var link)) throw new InvalidOperationException("missing WELCOME");
            var hostTable = LobbyColorRules.NewTable();
            hostTable[1] = 0;
            var guestTable = LobbyColorRules.NewTable();
            int hi = 0, sets = 0, answers = 0;
            void Tick(Peer seat, long now)
            {
                Use(seat);
                FieldOf(color, "_session").SetValue(null, seat.Net);
                FieldOf(color, "_table").SetValue(null, seat.Host ? hostTable : guestTable);
                Call(color, seat.Host ? "HostTick" : "ClientTick", now);
                if (seat.Host) Call(combo, "HostTick", seat.Net, now);
                else
                {
                    guestTable = (int[])StaticField(color, "_table")!;
                    Call(combo, "ClientTick", seat.Net, now);
                }
                if (!steam) FlushTcp(seat);
            }

            // Same physical link past both retry limits. Exercise the real transport gates in both directions.
            for (long now = 1000; now <= 71000; now += 500)
            {
                Tick(guest, now);
                var requests = Drain(guest, "101").Where(l => l.StartsWith("CPCOL1|") || l.StartsWith("CCMB1|")).ToArray();
                hi += requests.Length;
                if (requests.Length == 0) continue;
                Receive(host, requests, host.Connection, 2);
                Tick(host, now);
                var replies = Drain(host, "202");
                sets += replies.Count(l => l.StartsWith("CPCOL1|SET|"));
                answers += replies.Count(l => l.StartsWith("CCMB1|OK|"));
                Receive(guest, replies, null, 1);
                Tick(guest, now);
            }
            Check(link.Answered && !link.GaveUp && guestTable[2] >= 0 && guestTable.SequenceEqual(hostTable),
                  $"NET-05 {label} HI total={hi} SET={sets} colour={link.Answered}");
            Check(answers > 1 && ComboFixWire.ClientSupported(guest.Net, 71000),
                  $"NET-05/LOOT-L12 {label} OK={answers} supported={ComboFixWire.ClientSupported(guest.Net, 71000)}");
            foreach (var seat in new[] { host, guest })
            {
                Use(seat);
                seat.Net.SendLineSafe("HP|1|10|20|0|0|0\n").GetAwaiter().GetResult();
                Check(!seat.Net.PairWorldOpen && !Drain(seat, seat.Host ? "202" : "101").Any(l => l.StartsWith("HP|")),
                      $"NET-05 {label} {seat.Name} world still closed");
            }
            PairMode.Leave();
        }
    }

    static void FlushTcp(Peer seat)
    {
        var queue = (NetNode.TcpWriteQueue)(seat.Host
            ? GetField(seat.Connection!, "TcpWrites")! : GetField(seat.Net, "_tcpClientWrites")!);
        queue.Tail.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    }

    // Model a lost last heal only on the unreliable lane. The fixture never calls Steam.
    public class HealthBridge : RestartRecordingBridge
    {
        int unreliable;
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "TrySend" && args != null && (EP2PSend)args[1]! == EP2PSend.k_EP2PSendUnreliable &&
                Encoding.UTF8.GetString((byte[])args[3]!).StartsWith("HP|") && unreliable++ == 1)
            {
                args[4] = "";
                return true;
            }
            return base.Invoke(method, args);
        }
    }

    static void Health()
    {
        foreach (bool steam in new[] { false, true })
        foreach (bool guestFirst in new[] { false, true })
        {
            var host = NewPeer("host", true, steam, 0);
            var guest = NewPeer("guest", false, steam, 0);
            if (steam)
                foreach (var seat in new[] { host, guest })
                {
                    seat.Bridge = (HealthBridge)System.Reflection.DispatchProxy.Create(FieldOf(typeof(NetNode), "_steamBridge").FieldType, typeof(HealthBridge));
                    SetField(seat.Net, "_steamBridge", seat.Bridge);
                }
            Connect(host, guest);
            foreach (var seat in guestFirst ? new[] {guest, host} : new[] {host, guest})
            {
                Use(seat);
                var other = seat.Host ? guest : host;
                seat.Net.SendHP(20, 100, 0, 0, 0);
                seat.Net.SendHP(90, 100, 0, 0, 0);
                if (!steam) FlushTcp(seat);
                var health = Drain(seat, seat.Host ? "202" : "101").Where(l => l.StartsWith("HP|")).ToArray();
                Receive(other, health, other.Connection, other.Host ? 2 : 1);
                bool present = other.Net.TryGetRemoteHP(out int life, out int maxLife, out _, out _, out _);
                Check(present && life == 90 && maxLife == 100 && health.Length == 2,
                      $"NET-06 {(steam ? "Steam" : "TCP")} guestFirst={guestFirst} {seat.Name} writes={health.Length} remote={life}/{maxLife}");
            }
        }
    }


    static int controlWaits;
    static void CountWait() => controlWaits++;
    static bool FixedSeed(ref int __result) { __result = 123456; return false; }
    static bool DoorCommit(int __0, int __1, string __2, ref RunLaunchDescriptor __result)
    {
        __result = RunLaunchCoordinator.CreateOrReuseHostDescriptor(__0, __1, __2, "BossRushZone",
            null, 0, 0, 0, 1, 2, 0);
        current!.Net.SendRunLaunchCommit(__result);
        current.Net.SendRunLaunchExecute(RunLaunchCoordinator.MarkHostExecute(__result));
        return false;
    }

    static void LaunchTraffic()
    {
        Stub(typeof(NetNode).GetMethod("WaitControlWrite", Inst), nameof(CountWait));
        // Stand in for the native door and profile. Keep the actual precommit and both writers.
        Stub(Lobby.GetMethod("ForceGenerateServerSeed", Static), nameof(FixedSeed));
        Stub(Lobby.GetMethod("CommitHostRunLaunchFromHook", Static), nameof(DoorCommit));
        foreach (bool steam in new[] { false, true })
        {
            var host = NewPeer("host", true, steam, 0);
            var guest = NewPeer("guest", false, steam, 0);
            Connect(host, guest);
            ((HashSet<object>)GetField(host.Net, "_worldReplayed")!).Add(host.Connection!);
            var writes = (NetNode.PeerWorldWrites)GetField(host.Connection!, "WorldWrites")!;
            string[] Published()
            {
                writes.Tail.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                return Drain(host, "202");
            }
            if (!steam) FlushTcp(guest);
            Drain(guest, "101");
            var run = Commit(host, false);
            var launch = Published();
            Use(guest);
            LobbySession._inActualRun = false;
            controlWaits = 0;
            if (!steam) guest.Wire!.Park = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                LobbySession.ReceiveRunLaunchCommitPayload(GetField(host.Net, "_cachedHostRunCommitPayload")!.ToString()!);
                var ackMs = clock.Elapsed.TotalMilliseconds;
                LobbySession.ReceiveRunLaunchExecutePayload(GetField(host.Net, "_cachedHostRunExecutePayload")!.ToString()!);
                clock.Restart();
                LobbySession.NotifyClientLaunchQueued(run.Sequence);
                var queuedMs = clock.Elapsed.TotalMilliseconds;
                LobbySession.NotifyClientLaunchQueued(run.Sequence);
                Console.WriteLine($"launch steam={steam} ACK_ms={ackMs:F4} QUEUED_ms={queuedMs:F4} waits={controlWaits}");
                Check(controlWaits == 0, "NET-13 no synchronous control wait");
            }
            finally { guest.Wire?.Park?.TrySetResult(); }
            if (!steam) FlushTcp(guest);
            var replies = Drain(guest, "101").Where(l => l.StartsWith("RUN")).ToArray();
            Check(replies.Length == 2 && replies[0].StartsWith("RUNACK|") && replies[1].StartsWith("RUNQUEUED|"),
                $"NET-13 steam={steam} FIFO {string.Join(",", replies.Select(l => l.Split('|')[0]))}");
            Use(host);
            Check(host.Net.TryResendCachedHostRunLaunch(run.Sequence, out bool done) && !done &&
                Published().SequenceEqual(launch), "NET-13 missing receipt keeps beacon active");
            Receive(host, replies, host.Connection, 2);
            Check(host.Net.TryResendCachedHostRunLaunch(run.Sequence, out done) && done &&
                Published().Length == 0, "NET-13 delivered receipt stops beacon");

            LobbySession.ResetRunLaunchCompatStateLocked();
            LobbySession.RegisterHostRunSeed(RunSeed, run.LaunchKind, "fixture");
            controlWaits = 0;
            Check(LobbySession.PrecommitHostBossRushRunSeed("normal", 18, 7, out int seed, out int seq),
                "LOBBY-O3 door precommit");
            var first = Published();
            host.Net.SendSeed(seq, seed, "dc.LaunchMode+BossRush"); // native User.newGame reusing the reservation
            var repeat = Published();
            int count = first.Concat(repeat).Count(l => l.StartsWith("SEED|"));
            Check(count == 1 && first.Last().StartsWith("SEED|") && controlWaits == 0,
                $"LOBBY-O3 steam={steam} precommit+reuse SEED={count} waits={controlWaits}");
            Check(host.Net.TryResendCachedHostRunLaunch(seq, out done) && !done &&
                Published().Count(l => l == $"SEED|{seq}|{seed}|dc.LaunchMode+BossRush") == 1,
                "LOBBY-O3 loss recovery retains exactly one cached seed per beat");
            host.Net.SendSeed(seq + 1, seed, "dc.LaunchMode+BossRush");
            Check(Published().Length == 1, "LOBBY-O3 same seed in next sequence sent");
            ExitRefresh(host, guest);
            ExitRefresh(guest, host);
        }
    }

    static void ExitRefresh(Peer seat, Peer other)
    {
        Use(seat);
        var exits = Blank<DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit.LevelExitSync>();
        var players = FieldOf(exits.GetType(), "_playerStates");
        players.SetValue(exits, Activator.CreateInstance(players.FieldType));
        SetField(exits, "_localDoorKey", "18:7");
        SetField(exits, "_localDoorCx", 18);
        SetField(exits, "_localDoorCy", 7);
        long clock = System.Diagnostics.Stopwatch.Frequency;
        seat.Net.MotionClock = () => clock;
        string[] sent = [];
        void Deliver(bool pressed)
        {
            Receive(other, sent, other.Connection, seat.Net.id);
            Check(other.Net.TryConsumeExitReadyStates(out var states) && states.Count == 1 &&
                states[0].UserId == seat.Net.id && states[0].Pressed == pressed && states[0].DoorCx == 18,
                $"LOBBY-O4 {other.Name} recovered pressed={pressed} from repeat");
            Use(seat);
        }
        int Tick(int elapsedMs, bool force = false)
        {
            clock += elapsedMs * System.Diagnostics.Stopwatch.Frequency / 1000;
            SetField(exits, "_lastLocalStateSendTick", System.Diagnostics.Stopwatch.GetTimestamp() -
                elapsedMs * System.Diagnostics.Stopwatch.Frequency / 1000);
            CallOn(exits, "UpdateLocalPlayerState", seat.Net, force);
            if (!seat.Steam) FlushTcp(seat);
            sent = Drain(seat, seat.Host ? "202" : "101").Where(l => l.StartsWith("EXITREADY|")).ToArray();
            return sent.Length;
        }
        Check(Tick(0) == 1, "LOBBY-O4 initial state");
        int idle = 0;
        for (int i = 0; i < 5; i++) idle += Tick(201);
        Check(idle == 1, $"LOBBY-O4 {seat.Name} steam={seat.Steam} idle/1005ms={idle}");
        SetField(exits, "_localPressed", true);
        SetField(exits, "_localInsideCircle", true);
        Check(Tick(0) == 1 && Tick(0, true) == 1 && Tick(210) == 1, "LOBBY-O4 press, force and rapid repeat");
        Deliver(true); // drop the original press
        SetField(exits, "_localPressed", false);
        Check(Tick(0) == 1 && Tick(210) == 1, "LOBBY-O4 immediate release and one rapid repeat");
        Deliver(false); // drop the original release
        Check(Tick(210) == 0 && Tick(1010) == 1, "LOBBY-O4 idle after release");
        SetField(exits, "_localDoorCx", 19);
        Check(Tick(0) == 1, "LOBBY-O4 adjacent door immediate");
        CallOn(seat.Net, "CutPositionWorld", true);
        Check(Tick(210) == 1, "LOBBY-O4 new world with identical door immediate");
        if (seat.Host)
        {
            SetField(seat.Connection!, "_handshakeComplete", 0);
            seat.Net.CompleteHostHandshake(2);
            Check(Tick(210) == 1, "LOBBY-O4 first snapshot after rejoin");
        }
        seat.Net.MotionClock = null;
    }

    public static int RunHostLobby(string group, string folder)
    {
        using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(Lines).CreateLogger();
        log = logger;
        Install(logger);
        Reset();
        RunLaunchCoordinator.Initialize(logger);
        switch (group)
        {
            case "Cache": CacheReplay(); break;
            case "TcpActivation": LateActivation(false); break;
            case "SteamActivation": LateActivation(true); break;
            case "Custom": CustomReplay(); break;
            case "Pair": RetryMatrix(folder); break;
            case "Health": Health(); break;
            case "Negotiation": Negotiation(); break;
            case "LaunchTraffic": LaunchTraffic(); break;
            default: throw new ArgumentException(group);
        }
        Console.WriteLine($"{group} pass={passed} fail={failed}");
        return failed;
    }
}
