using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc.en;
using HarmonyLib;
using Serilog;

// Reuse the two-seat checkpoint harness through the host's ACT. The old and new processes
// share static readonly fields here, so swap the contents of the ID maps at each seat change.
public static partial class ChallengeSeedJoin
{
    static readonly Dictionary<int, Mob> owners = new();
    static IDictionary ById => (IDictionary)StaticField(Mobs, "IdToMob")!;
    static IDictionary ByMob => (IDictionary)StaticField(Mobs, "MobToId")!;
    static int created, birthMapReads;
    public static void CountBirthMap() => birthMapReads++;
    static readonly List<string> requests = new();
    public static void ObserveRequest(string __1) => requests.Add(__1);
    static Mob Actor()
    {
        var mob = Blank<dc.en.mob.Zombie>();
        mob._level = current!.Game.curLevel;
        Set(mob, 100, "life"); Set(mob, 100, "maxLife"); Set(mob, 1, "dir");
        return mob;
    }
    public static bool Replica(ref Mob __result) { created++; __result = Actor(); return false; }
    public static bool MobText(ref string __result) { __result = "Zombie"; return false; }
    public static bool Position(ref double __result) { __result = 32; return false; }
    static void HostBirth(Peer host)
    {
        Use(host);
        int id = (int)StaticField(Mobs, "nextRuntimeSyncId")!;
        var mob = owners[id] = Actor();
        ById[id] = mob; ByMob[mob] = id;
        FieldOf(Mobs, "nextRuntimeSyncId").SetValue(null, id + 1);
        Call(Csf, "ObserveRuntimeBirth", mob, id, true);
    }

    // Same run as NET-01, with the final level past the old 12-key limit and a revisited Challenge.
    static (Peer, Peer, string, string[]) BeginLateJoin(Action<Peer, Peer> beforeSnapshot)
    {
        var (host, guest, _) = StartCachedRun(false);
        Use(host);
        int seq = 0;
        foreach (var level in RunLevels) PublishLevel(host.Net, level, ++seq);
        const string id = "Throne";
        var act = RequestActivation(host, guest, id, seq);
        beforeSnapshot(host, guest);
        Receive(host, [act], host.Connection, 2);
        var world = Await(() => Drain(host, "202"), "CSFJMOBPART|").Where(l => l.StartsWith("CSFJ")).ToArray();
        var header = world.Single(l => l.StartsWith("CSFJLEVEL|"));
        Check(Payloads(host.Net, true).Count == 20 && Payloads(host.Net, true)["Challenge"] == "Challenge|19|19" &&
            header.Contains($"\"Level\":\"{id}\"") && header.Contains($"\"SeedPayload\":\"{id}|{seq}|{seq}\"") &&
            world.Single(l => l.StartsWith("CSFJGRAPH|")).EndsWith(Payloads(host.Net, false)[id], StringComparison.Ordinal),
            $"NET-01 ACT served cached seed and graph for {id} #{seq} after Challenge revisit");
        return (host, guest, id, world);
    }

    // A restart framed by the guest's reader overtakes the ticket and FINISH that still wait for its next frame.
    // Those lines belong to the departing world. They must not cost the guest its connection.
    static void RestartCut(Peer host, Peer guest, string cut, string done, string[] finish, Action<Peer> seat)
    {
        string ticket = finish[0]; // then the animation names of B55, FINISH last
        if (cut == "Live")
        {
            seat(guest);
            Receive(guest, new[] { finish[^1] }, null, 1);
            Check(CoopSyncFixes.RejectedConnections.TryGetValue(guest.Net, out _) && !guest.Net.IsLiveClientOwner() &&
                Lines.Matching("Rejecting world join").Length == 1, "A6 a live link still rejects FINISH without its ticket");
            return;
        }
        Use(host);
        var peer = host.Connection!;
        ((HashSet<object>)GetField(host.Net, "_worldReplayed")!).Add(peer);
        SetField(peer, "ReadyGeneration", 0L);
        SetField(peer, "ReadyRunSequence", (int)GetField(host.Net, "_cachedHostRunLaunchSequence")!);
        bool Leased() => (bool)Call(Csf, "HostJoinLeasePending", host.Net)!;
        Check(Leased(), "A6 the host waits for the FINISHACK");
        long generation = host.Net.BeginHostRestart(RunSeed);
        Check(generation == 1, "A6 host opens the restart boundary with the guest in it");
        var begin = Await(() => Drain(host, "202"), "RESTART|begin|").Single(l => l.StartsWith("RESTART|begin|"));
        // The guest drops this FINISH, so its ACK never comes. The lease would hold the first load of the new Game and
        // close the guest after 30 s. A second DONE that crosses the restart must not bring it back.
        Check(!Leased(), "A6 the restart ends the old join lease");
        Receive(host, new[] { done }, host.Connection, 2);
        Check(!Leased(), "A6 a late DONE does not renew the old join lease");

        seat(guest);
        var wire = CallOn(StaticField(Csf, "WireStates")!, "GetOrCreateValue", guest.Net)!;
        if (cut != "Queued")
        {
            Receive(guest, new[] { ticket }, null, 1);
            Check((ulong)GetField(GetField(wire, "ClientTicket")!, "Index")! != 0, "A6 ticket bound before the restart is framed");
        }
        // Repeat is the answer to a second DONE: the bound ticket once more, then FINISH.
        FrameLines(guest, (cut == "Bound" ? finish[1..] : finish).Append(begin).ToArray(), null, 1);
        Check(guest.Net.RestartPending && guest.Net.RestartBarrierPending, "A6 the reader raised the restart ahead of the queue");
        ApplyLines(guest);
        Check(!CoopSyncFixes.RejectedConnections.TryGetValue(guest.Net, out _) && guest.Net.IsLiveClientOwner() &&
            !Lines.Has("Rejecting world join"), "A6 " + cut + " lines of the departing world keep the connection");
        Check(!(bool)GetField(wire, "ClientOpen")! && !Lines.Has("World join completed") && !guest.Net.RestartBarrierPending,
            "A6 " + cut + " the departing world stays closed and the barrier is down");

        // The host generates and commits the replacement. The guest claims exactly that pair.
        seat(host);
        host.Net.SendLevelSeed("PrisonStart", 41);
        host.Net.SendLevelGraph("PrisonStart", "{\"LevelId\":\"PrisonStart\",\"Seq\":2,\"PostGraphRandSeed\":41,\"Nodes\":[{\"Uid\":\"root\",\"RType\":\"start\"}]}", 2, 41);
        var launch = DeadCellsMultiplayerMod.RunLaunchCoordinator.GetCurrentHostDescriptor()!;
        Check(host.Net.FinishHostRestart(generation, null,
            new DeadCellsMultiplayerMod.PortableCore.RunLevelReady(launch.SessionId, launch.RunId, launch.Sequence, "PrisonStart")), "A6 host commits the restarted world");
        var parts = Await(() => Drain(host, "202"), "LGRAPH|R|");
        Receive(guest, parts.Where(l => l.StartsWith("LSEED|") || l.StartsWith("LGRAPH|")).ToArray(), null, 1);
        var machine = guest.Net.Restart;
        long now = Environment.TickCount64;
        Check(DeadCellsMultiplayerMod.GameDataSync.TryClaimRestart(guest.Net, now, true) && machine.StartLoading(1, now) &&
            machine.RecordSeed(1, machine.SeedSequence, now) && machine.RecordGraph(1, machine.GraphSequence, now) &&
            machine.TryCommit(1, true, now), "A6 guest claims and commits the same restart");
        guest.Net.ClearRestartPending();

        // Both seats stand in the new native level. The ordinary activation must complete on the same connection.
        owners.Clear();
        foreach (var one in new[] { host, guest })
        {
            seat(one);
            Call(Mobs, "ResetMobTrackingLocked", "level_dispose_before_orig");
            ById.Clear(); ByMob.Clear();
        }
        var act = RequestActivation(host, guest, "PrisonStart", 41);
        requests.Clear();
        Receive(host, new[] { act }, host.Connection, 2);
        Receive(guest, Await(() => Drain(host, "202"), "CSFJMOBPART|").Where(l => l.StartsWith("CSFJ")).ToArray(), null, 1);
        foreach (var (request, response) in new[] { ("CSFJREADY|", "CSFJACCEPT|"), ("CSFJDONE|", "CSFJFINISH|") })
        {
            var end = Environment.TickCount64 + 5000;
            string[] reply;
            do { Frame(guest); reply = Drain(guest, "101"); if (reply.Any(l => l.StartsWith(request))) break; Thread.Sleep(10); }
            while (Environment.TickCount64 < end);
            Receive(host, reply.Where(l => l.StartsWith(request)).ToArray(), host.Connection, 2);
            Receive(guest, Await(() => Drain(host, "202"), response).Where(l => l.StartsWith("CSF")).ToArray(), null, 1);
        }
        Check((bool)Call(Csf, "WireConsumeReady", guest.Net)! && Lines.Matching("World join completed level=PrisonStart").Length == 1 &&
            !Lines.Has("Aborting") && guest.Net.IsLiveClientOwner(), "A6 " + cut + " the restarted level joins on the same connection");
    }

    public static int RunB16Join(bool steam, bool loss, bool change, bool late, string cut = "")
    {
        log = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(Lines).CreateLogger();
        Install(log);
        Reset();
        Call(Coordinator, "Initialize", log);
        Properties(typeof(dc.Entity), "maxLife dir __uid");
        Stub(Mobs.GetMethod("BuildMobStateTypeSignature", Static), nameof(MobText));
        Stub(Mobs.GetMethod("BuildHostMobStatePayload", Static), nameof(MobText));
        Stub(Mobs.GetMethod("GetWorldX", Static), nameof(Position));
        Stub(Mobs.GetMethod("GetWorldY", Static), nameof(Position));
        Stub(Mobs.GetMethod("CreateClientMobReplica", Static), nameof(Replica));
        Stub(Csf.GetMethod("PlaceSleepingReplica", Static), nameof(Skip));
        Stub(Mobs.GetMethod("ApplyIncomingHostMobStates", Static), nameof(Skip));
        var ledger = StaticField(Mobs, "s_clientMobLifecycle")!;
        int generation = 0;
        bool Dead(int id) => (bool)CallOn(ledger, "IsDead", generation, id)!;
        void Restart(Peer server, Peer client)
        {
            // Warm guest, old host gone. Both journals see the same map token as on the next Continue.
            Use(client);
            if (steam || late) Call(Csf, "CurrentIntents"); // Prime the descriptor before seeding stale deaths.
            generation = (int)StaticField(Mobs, "s_levelIdentityToken")!;
            CallOn(ledger, "MarkDead", generation, 1);
            CallOn(ledger, "MarkDead", generation, 2);
            Check((bool)Call(Csf, "ConfirmedDead", generation, 1)!, "W01 warm guest has old death 1");
            Use(server);
            Check((int)StaticField(Mobs, "nextRuntimeSyncId")! == 1, "W01 restarted host begins at ID 1");
            HostBirth(server); HostBirth(server);
        }
        var (host, guest, name, world) = late ? BeginLateJoin(Restart) : BeginCheckpoint(steam, true, Restart);
        var replicas = new Dictionary<int, Mob>();
        void Switch(Peer to)
        {
            if (current == to) return;
            if (current == guest)
            {
                replicas.Clear();
                foreach (DictionaryEntry pair in ById) replicas[(int)pair.Key] = (Mob)pair.Value!;
            }
            Use(to);
            ById.Clear(); ByMob.Clear();
            foreach (var pair in to.Host ? owners : replicas)
            {
                ById[pair.Key] = pair.Value;
                ByMob[pair.Value] = pair.Key;
            }
        }
        Switch(guest);
        Receive(guest, world, null, 1);
        if (late) Check(Dead(1) && Dead(2) && ById.Count == 0, "W01 stale deaths still present before bind pump");
        var joins = StaticField(Csf, "WorldJoins")!;
        var state = CallOn(joins, "GetOrCreateValue", guest.Net)!;
        long Due() => (long)GetField(state, "NextRequest")!;
        // SendRaw queues transport work. Count the synchronous SendRequest call, then wait for
        // the memory transport without running another game frame.
        Hooks.Patch(AccessTools.Method(Csf, "SendRequest"), prefix: new HarmonyMethod(typeof(ChallengeSeedJoin), nameof(ObserveRequest)));
        Hooks.Patch(AccessTools.Method(Csf,"CurrentClientBirthMap"),prefix:new HarmonyMethod(typeof(ChallengeSeedJoin),nameof(CountBirthMap)));
        var clock = Stopwatch.StartNew();
        string Send(string tag, bool retry = false)
        {
            int pumps = 0;
            long due = Due();
            while (clock.ElapsedMilliseconds < 12000)
            {
                Frame(guest); pumps++;
                if (requests.Count != 0)
                {
                    var lines = Await(() => Drain(guest, "101"), tag).Where(l => l.StartsWith("CSFJ")).ToArray();
                    Check(lines.Length == 1 && lines[0].StartsWith(tag) && requests.SequenceEqual(lines), "O02 ordered " + tag);
                    requests.Clear();
                    Check(retry ? Environment.TickCount64 >= due && pumps > 1 : pumps == 1,
                        $"O02 {tag} retry={retry} guestPumps={pumps}");
                    Check(Due() - Environment.TickCount64 is > 700 and <= 1000, "O02 same-stage retry deadline");
                    return lines[0];
                }
                Thread.Sleep(2);
            }
            throw new Exception("missing " + tag + " " + string.Join(" ", Lines.Matching("Aborting")));
        }
        string[] Reply(string line, string tag)
        {
            Switch(host);
            Receive(host, new[] { line }, host.Connection, 2);
            var records = Await(() => Drain(host, "202"), tag).Where(l => l.StartsWith("CSFJ") || l.StartsWith("CSFTICKET|") || l.Contains("|MOBANIM2|")).ToArray();
            Switch(guest);
            return records;
        }
        string ready = Send("CSFJREADY|");
        Check(birthMapReads==1,$"O03 guest birth map reads={birthMapReads} for two bindings");
        Check(ReferenceEquals(ledger, StaticField(Mobs, "s_clientMobLifecycle")) &&
            ById.Count == 2 && ByMob.Count == 2 && created == 2 && !Dead(1) && !Dead(2),
            $"W01 {name} {(late ? "late activation" : "same seed Continue")} bound={ById.Count}/2 created={created} dead1={Dead(1)}");
        Check(!(bool)Call(Csf, "WireConsumeReady", guest.Net)!, "O02 mob wire still closed after binding");
        Switch(host);
        host.Net.SendHostSpawnAnchor(3,5,name);
        var anchors = Await(() => Drain(host,"202"),"SPAWNANCHOR|");
        Check(anchors.Count(l=>l.StartsWith("SPAWNANCHOR|"))==1,"O06 anchor reaches pending connection");
        var accept = Reply(ready, "CSFJACCEPT|");
        if (loss)
        {
            Check(Send("CSFJREADY|", true) == ready, "O02 lost ACCEPT retries identical READY");
            Check(accept.SequenceEqual(Reply(ready, "CSFJACCEPT|")), "O02 duplicate READY is idempotent");
        }
        Receive(guest, accept, null, 1);
        string done = Send("CSFJDONE|");
        long oldDue = Due();
        Receive(guest, accept, null, 1);
        Frame(guest);
        Check(Due() == oldDue && requests.Count == 0 && !Drain(guest, "101").Any(l => l.StartsWith("CSFJ")),
            "O02 duplicate ACCEPT does not burst DONE");
        if (change)
        {
            CallOn(ledger, "MarkDead", generation, 1);
            Switch(host);
            HostBirth(host); // No epoch change. Old DONE must return a revised snapshot, never FINISH.
            var changed = Reply(done, "CSFJMOBPART|");
            Check(changed.Any(l => l.StartsWith("CSFJLEVEL|")) && !changed.Any(l => l.StartsWith("CSFJFINISH|")),
                "O02 birth between READY and DONE refreshes snapshot");
            Receive(guest, changed, null, 1);
            ready = Send("CSFJREADY|");
            Check(birthMapReads==2,"O03 replacement manifest reads its own map once");
            Check(Dead(1) && ById.Contains(3) && created == 3 && (bool)Call(Csf, "DeadOnClient", generation, 1)!,
                "W01 same-ticket death fenced across replacement transfer, birth 3 bound");
            Receive(guest, Reply(ready, "CSFJACCEPT|"), null, 1);
            done = Send("CSFJDONE|");
        }
        Switch(host);
        FieldOf(Mobs,"s_hostMobRegistryResendsRemaining").SetValue(null,0);
        // B55. The host has already used two animations when this guest joins. No ticket was open for their definitions.
        foreach (var clip in new[] { "walk~0~1", "hit~1~0.8" })
            Check((bool)CallOn(host.Net, "TryPrepareMobMove", new NetNode.MobMoveSnapshot(1, 32, 32, 1, clip, generation, 5), 1)!, "B55 named " + clip);
        var finish = Reply(done, "CSFJFINISH|");
        Check(finish.Length == 4 && finish[0].StartsWith("CSFTICKET|") && finish[3].StartsWith("CSFJFINISH|"),
            "B54 address binding precedes FINISH");
        var address = "MOBEPOCH|" + finish[0].Split('|')[1] + "|";
        Check(finish[1] == address + "MOBANIM2|1|0|1000|d2Fsaw==" && finish[2] == address + "MOBANIM2|2|1|800|aGl0",
            "B55 every active animation name goes between the ticket and FINISH");
        Switch(host);
        Check((int)StaticField(Mobs,"s_hostMobRegistryResendsRemaining")! > 0,"O07 DONE re-arms registry");
        FieldOf(Mobs,"s_hostMobRegistryResendsRemaining").SetValue(null,0);
        if (cut.Length != 0)
        {
            RestartCut(host, guest, cut, done, finish, Switch);
            Console.WriteLine($"B16 restart cut={cut} transport={(steam ? "simSteam" : "memoryTCP")} passed={passed} failed={failed}");
            return failed;
        }
        // The real FINISH retry is a FIFO fence for either memory transport.
        host.Net.SendHostSpawnAnchor(4,6,name);
        CallOn(host.Net,"SendRaw",finish.Single(l=>l.StartsWith("CSFJFINISH|")));
        var settled = Await(() => Drain(host,"202"),"CSFJFINISH|");
        Check(!settled.Any(l=>l.StartsWith("SPAWNANCHOR|")),"O06 no anchor after checked DONE");
        Switch(guest);
        if (loss)
        {
            Check(Send("CSFJDONE|", true) == done, "O02 lost FINISH retries identical DONE");
            Check(finish.SequenceEqual(Reply(done, "CSFJFINISH|")), "O02 duplicate DONE is idempotent");
            Switch(host);
            Check((int)StaticField(Mobs,"s_hostMobRegistryResendsRemaining")! == 0,"O07 duplicate DONE does not re-arm registry");
            Switch(guest);
        }
        Receive(guest, finish, null, 1);
        clock.Stop();
        Console.WriteLine(FormattableString.Invariant($"O02 transport={(steam ? "simSteam" : "memoryTCP")} loss={loss} changed={change} bindPumpToFinishMs={clock.Elapsed.TotalMilliseconds:F3}"));
        Receive(guest, finish, null, 1);
        string ack = Await(() => Drain(guest, "101"), "CSFJFINISHACK|").Single(l => l.StartsWith("CSFJFINISHACK|"));
        Check((bool)Call(Csf, "WireConsumeReady", guest.Net)! && Lines.Matching("World join completed").Length == 1,
            "O02 one guest completion, one ACK");
        var names = (Array?)GetField(guest.Net, "_mobAnims");
        Check(names != null && GetField(names.GetValue(1)!, "Payload") is "walk~0~1" && GetField(names.GetValue(2)!, "Payload") is "hit~1~0.8" &&
            names.GetValue(3) == null, "B55 the guest knows the names before the first move");
        // The shipped producer, addressing and epoch gate, with the floor and generation of this very world.
        Switch(host);
        var floor = CallOn(host.Net, "MobFloor", generation);
        Check(floor is > 0 && CallOn(host.Net, "MobFloor", generation + 1) is 0, "B55 floor of the published world only");
        var row = new object?[] { new NetNode.MobMoveSnapshot(1, 40, 64, -1, "hit~1~0.8", generation, 50, 0.5, 0), floor };
        Check((bool)typeof(NetNode).GetMethod("TryPrepareMobMove", Inst)!.Invoke(host.Net, row)!, "B55 known name");
        var budget = FieldOf(typeof(NetNode), "_realtimePacketBudget"); // The transportless node has none.
        budget.SetValue(host.Net, Activator.CreateInstance(budget.FieldType, Inst, null, new object[] { 98304, 16.0 }, null));
        host.Net.SendMobMoves(new[] { (NetNode.MobMoveSnapshot)row[0]! });
        var motion = Await(() => Drain(host, "202"), address).Where(l => l.StartsWith(address + "MOB")).ToArray();
        Switch(guest);
        Receive(guest, motion, null, 1);
        Check(motion.Length == 1 && motion[0].StartsWith(address + "MOBMOVE2|") && guest.Net.TryConsumeMobMoves(out var moved) && moved.Count == 1 &&
            moved[0].Index == 1 && moved[0].Generation == generation && moved[0].X == 40 && moved[0].Dx == 0.5 && moved[0].AnimPayload == "hit~1~0.8",
            "B55 one named move crosses the live link");
        // A clip that is new after FINISH, and one whose definition a recovered Steam path has swallowed.
        string[] Motion(string clip, double time)
        {
            Switch(host);
            var use = new object?[] { new NetNode.MobMoveSnapshot(1, 48, 64, 1, clip, generation, time), floor };
            Check((bool)typeof(NetNode).GetMethod("TryPrepareMobMove", Inst)!.Invoke(host.Net, use)!, "B55 named " + clip);
            host.Net.SendMobMoves(new[] { (NetNode.MobMoveSnapshot)use[0]! });
            var seen = new List<string>();
            return Await(() =>
            {
                seen.AddRange(Drain(host, "202").Where(l => l.StartsWith(address + "MOB")));
                return seen.Count == 2 ? seen.ToArray() : Array.Empty<string>();
            }, address);
        }
        bool Takes(string[] lines, string clip)
        {
            Switch(guest);
            Receive(guest, lines, null, 1);
            return guest.Net.TryConsumeMobMoves(out var shown) && shown.Count == 1 && shown[0].AnimPayload == clip;
        }
        const string Third = "MOBANIM2|3|0|1000|YXRr";
        var fresh = Motion("atk~0~1", 51);
        Check(fresh.Contains(address + Third) && fresh.Any(l => l.StartsWith(address + "MOBMOVE2|")) && Takes(fresh, "atk~0~1"),
            "B55 a name that is new after FINISH crosses with its first move");
        CallOn(host.Net, "RequestDrawResync");
        var again = Motion("atk~0~1", 52);
        Check(again.Contains(address + Third) && Takes(again, "atk~0~1"), "B55 a recovered path names it again");
        Switch(host);
        if (loss)
        {
            // A delayed retry crosses a birth after FINISH but before its original ACK.
            HostBirth(host);
            var revised = Reply(done, "CSFJMOBPART|");
            Check(revised.Any(line => line.StartsWith("CSFJLEVEL|")), "B54 retry recaptured a new revision");
            Switch(host);
        }
        Receive(host, new[] { ack }, host.Connection, 2);
        if (loss)
        {
            var wire = CallOn(StaticField(Csf, "WireStates")!, "GetOrCreateValue", host.Net)!;
            var peer = ((IDictionary)GetField(wire, "Peers")!)[2]!;
            Check((bool)Call(Csf, "LiveHostPeer", host.Net, wire, peer)!,
                "B54 issued FINISH remains addressed across same-owner recapture");
        }
        Check(!(bool)Call(Csf, "HostJoinLeasePending", host.Net)!, "O02 ACK settled host lease");
        Switch(guest);
        if (late)
        {
            Check(Lines.Has("Bound full mob snapshot level=" + name) && Lines.Has("World join completed level=" + name) &&
                !Lines.Has("Aborting") && Gotos.Count == 0, "NET-01/W01/O02 bound and completed on the cached level");
            Console.WriteLine($"B16 late join passed={passed} failed={failed}");
            return failed;
        }
        CheckRestoredLootCut(host, guest);
        if (change)
        {
            // Recover on the same connection and descriptor with a fresh authoritative ticket.
            // Retire the guest's ID maps, preserving the process-wide ledger and nonce.
            Switch(guest);
            CallOn(ledger, "MarkDead", generation, 2);
            Call(Mobs, "AcceptClientDeathLocked", 2);
            Call(Csf, "CloseClientWireForReset");
            ById.Clear(); ByMob.Clear();
            ((IList)StaticField(Mobs, "trackedMobs")!).Clear();
            ((IDictionary)StaticField(Mobs, "trackedMobIndices")!).Clear();
            Switch(host);
            Call(Csf, "PublishHostWireEpoch");
            Frame(host);
            var notice = Await(() => Drain(host, "202"), "CSFEPOCH|").Where(l => l.StartsWith("CSFEPOCH|")).ToArray();
            Switch(guest);
            Receive(guest, notice, null, 1);
            Frame(guest);
            var act = Await(() => Drain(guest, "101"), "CSFJACT|").Single(l => l.StartsWith("CSFJACT|"));
            requests.Clear();
            Receive(guest, Reply(act, "CSFJMOBPART|"), null, 1);
            Frame(guest);
            Check(!Dead(1) && !Dead(2) && !(bool)Call(Mobs, "BirthIsDead", 2)! && ById.Count == 3 && ByMob.Count == 3,
                $"W01 fresh wire ticket, same descriptor, bound={ById.Count}/3");
        }
        // The inverse boundary can occur before a manifest is available, on a reused connection.
        var descriptor = (DeadCellsMultiplayerMod.PortableCore.RunLaunchDescriptor)Call(Coordinator, "GetCurrentRemoteDescriptor")!;
        foreach (var part in new[] { "sequence", "run", "session" })
        {
            Call(Csf, "CurrentIntents");
            CallOn(ledger, "MarkDead", generation, 1);
            Call(Csf, "RememberDeathIntents", (object)new[] { new NetNode.MobDie(1, 7, 0, 0, generation, "Zombie") });
            Check((bool)Call(Csf, "DeadOnClient", generation, 7)! && (bool)Call(Mobs, "BirthIsDead", 7)! && Dead(1), "W01 same run fences both journals");
            descriptor = part switch
            {
                "sequence" => descriptor with { Sequence = descriptor.Sequence + 1 },
                "run" => descriptor with { RunId = descriptor.RunId + 1 },
                _ => descriptor with { SessionId = Guid.NewGuid() }
            };
            FieldOf(Coordinator, "_remoteDescriptor").SetValue(null, descriptor);
            Call(Csf, "CurrentIntents");
            Check(!Dead(1) && !(bool)Call(Csf, "DeadOnClient", generation, 7)! && !(bool)Call(Mobs, "BirthIsDead", 7)!, "W01 fresh " + part + " clears both journals");
        }
        Console.WriteLine($"B16 join passed={passed} failed={failed}");
        return failed;
    }
}
