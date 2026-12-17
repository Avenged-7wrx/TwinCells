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

    public static int RunB16Join(bool steam, bool loss, bool change, bool late)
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
            var records = Await(() => Drain(host, "202"), tag).Where(l => l.StartsWith("CSFJ")).ToArray();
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
        var finish = Reply(done, "CSFJFINISH|");
        Switch(host);
        Check((int)StaticField(Mobs,"s_hostMobRegistryResendsRemaining")! > 0,"O07 DONE re-arms registry");
        FieldOf(Mobs,"s_hostMobRegistryResendsRemaining").SetValue(null,0);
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
        Switch(host);
        Receive(host, new[] { ack }, host.Connection, 2);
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
