// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Entity = dc.Entity;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using TwinCells.Diagnostics;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using State = NetNode.MobStateSnapshot;

// Actual scheduler, rotating B24 window, builder, MOBSTATE2 codec and B05 counters.
// No native runtime, network constructor or transport. IDs are one-based.
public static class KeyframeDietChecks
{
    const int Count = 96;
    const string Anim = "run~0~1", Kind = "Zombie|Zombie";
    static readonly Type Sync = typeof(MS);
    static readonly Harmony Hooks = new("TwinCells.Offline.KeyframeDiet");
    static readonly List<Mob> Actors = (List<Mob>)Field(Sync, "trackedMobs");
    static readonly Dictionary<Mob,int> Ids = new(ReferenceEqualityComparer.Instance);
    static readonly List<State> Rows = new();
    static readonly NetNode Host = Blank<NetNode>();
    static readonly Entity Remote = Blank<Mob>(), Local = Blank<Mob>();
    static readonly IDictionary Sent = (IDictionary)Field(Sync, "hostLastSentMobStatesBySyncId");
    static int frame, generation = 321, checks, failed, lines, bytes;
    static double x = 120, localX = 384;
    static bool connected = true, reject, lostTargets;
    static int refuseId;
    static string kind = Kind, payload = "2.7";
    static long now = Stopwatch.GetTimestamp();

    static T Blank<T>() where T : class
    {
        var item = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(item);
        return item;
    }
    static void Check(bool ok, string why)
    {
        checks++;
        if (!ok) failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + why);
    }
    static object Field(object obj, string name) =>
        AccessTools.Field(obj as Type ?? obj.GetType(), name).GetValue(obj is Type ? null : obj)!;
    static void Set(object obj, string name, object value) =>
        AccessTools.Field(obj as Type ?? obj.GetType(), name).SetValue(obj is Type ? null : obj, value);
    static void Call(string method, params object[] args) => AccessTools.Method(Sync, method).Invoke(null, args);
    static void Stub(Type type, string name, string prefix) =>
        Hooks.Patch(AccessTools.Method(type, name), prefix: new HarmonyMethod(typeof(KeyframeDietChecks),prefix));
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Skip() => false;
    static bool Clock(ref double __result) { __result = frame; return false; }
    static bool Connected(ref bool __result) { __result = connected; return false; }
    static bool Identify(Mob mob, ref int syncId, ref bool __result)
    {
        __result = Ids.TryGetValue(mob, out syncId);
        return false;
    }
    static bool Resolve(int __0, ref Mob __result) { __result = Actors[__0 - 1]; return false; }
    static bool Boss(Mob mob, ref bool __result) { __result = Ids[mob] == 1; return false; }
    static bool Elite(Mob __instance, ref bool __result) { __result = Ids[__instance] == 3; return false; }
    static bool Visible(ref bool isOnScreen, ref bool __result) { isOnScreen = __result = true; return false; }
    // The target accessors already filter dead/downed or invalid opponents.
    static bool Attack(Mob mob, ref Entity target, ref bool __result)
    {
        int id = Ids[mob];
        target = id == 14 ? Remote : Local;
        __result = !lostTargets && id is 14 or 15 or 16;
        return false;
    }
    static bool Nemesis(Mob mob, ref Entity target, ref bool __result)
    {
        target = Remote;
        __result = !lostTargets && Ids[mob] == 15;
        return false;
    }
    static bool Shell(Entity entity, ref bool __result) { __result = ReferenceEquals(entity,Remote); return false; }
    static bool World(Entity __0, ref double __result)
    {
        __result = Ids[(Mob)__0] switch { 2 => x, 16 => localX, int id => id * 24 };
        return false;
    }
    static bool Life(ref int __result) { __result = 100; return false; }
    static bool Signature(Mob mob, ref string __result) { __result = Ids[mob] == 2 ? kind : Kind; return false; }
    static bool Payload(Mob mob, ref string __result) { __result = Ids[mob] == 2 ? payload : "2.7"; return false; }
    static bool Animation(ref string __result) { __result = Anim; return false; }
    static bool Send(string line, ref Task __result)
    {
        if (reject) throw new InvalidOperationException("fixture rejection");
        var chunk = new List<State>();
        if (!line.StartsWith("MOBSTATE2|") || !line.EndsWith('\n') ||
            !MobWireBinary.TryParseMobStatesBase64(line[10..^1],chunk))
            throw new Exception("bad state line");
        if (refuseId != 0 && chunk.Any(s => s.Index == refuseId)) throw new InvalidOperationException("reject one batch");
        bytes += line.Length;
        lines++;
        Rows.AddRange(chunk);
        __result = Task.CompletedTask;
        return false;
    }
    static void Setup()
    {
        Set(Host, "_role", NetRole.Host);
        Set(Host, "_sync", new object());
        Set(Host, "_useSteamTransport", true);
        Set(Host, "_cts", new CancellationTokenSource());
        Set(Host, "_connectedClientCount", 1);
        Set(Host, "ID", 1);
        AccessTools.Property(typeof(LobbySession),"NetRef").SetValue(null, Host);
        ModEntry._net = Host;
        Set(Sync, "s_levelIdentityToken", generation);
        Set(Sync, "s_levelIdentityReady", true);
        var level = Blank<dc.pr.Level>();
        var backing = Blank<Hashlink.Proxy.Objects.HashlinkObject>();
        Set(backing, "<HashlinkPointer>k__BackingField", new IntPtr(123));
        Set(level, "<HashlinkObj>k__BackingField", backing);
        Set(Sync, "currentLevel", level);
        Stub(typeof(NetNode),"HasAnyConnection",nameof(Connected));
        Stub(typeof(NetNode),"SendLineSafe",nameof(Send));
        Stub(typeof(BossSyncHelpers),"IsBossMob",nameof(Boss));
        Stub(typeof(Mob),"get_elite",nameof(Elite));
        foreach (string field in new[] { "dir", "dx", "dy", "bdx", "bdy", "destroyed" })
            Stub(typeof(Entity),"get_" + field,nameof(Skip));
        foreach (string field in new[] { "life", "maxLife" }) Stub(typeof(Entity),"get_" + field,nameof(Life));
        Stub(Sync,"GetCurrentFrame",nameof(Clock));
        Stub(Sync,"TryGetMobSyncId",nameof(Identify));
        Stub(Sync,"ResolveMobBySyncIdLocked",nameof(Resolve));
        Stub(Sync,"IsSyncMob",nameof(Yes));
        Stub(Sync,"TryGetMobVisibilityState",nameof(Visible));
        Stub(Sync,"TryGetCurrentHostAttackTarget",nameof(Attack));
        Stub(Sync,"TryGetCurrentHostNemesisTarget",nameof(Nemesis));
        Stub(Sync,"IsRemotePlayerCombatShell",nameof(Shell));
        Stub(Sync,"GetWorldX",nameof(World));
        Stub(Sync,"GetWorldY",nameof(Skip));
        Stub(Sync,"BuildMobStateTypeSignature",nameof(Signature));
        Stub(Sync,"BuildHostMobStatePayload",nameof(Payload));
        Stub(Sync,"BuildAnimPayload",nameof(Animation));
        Hooks.Patch(AccessTools.Method(Sync,"FlushHostPriorityResyncPass"),
            prefix:new HarmonyMethod(typeof(CoopSyncFixes),"SelectCatchupWindow"),
            finalizer:new HarmonyMethod(typeof(CoopSyncFixes),"RestoreCatchupWindow"));
        for (int id = 1; id <= Count; id++)
        {
            Mob mob = id == 4 ? Blank<dc.en.mob.boss.giant.Eye>() : Blank<Mob>();
            Actors.Add(mob);
            Ids.Add(mob,id);
            if (id >= 2 && id <= 13) Call("SetHostClientInterestLocked",id,2,true);
        }
    }

    static bool Full(State row) => row.Type.Length > 0 && row.StatePayload.Length > 0;
    static bool Lean(State row) => row.Type == "" && row.StatePayload == "";
    static void Tick(int time, bool dirty = false)
    {
        frame = time;
        Rows.Clear();
        if (dirty) MS.FlushHostDirtyMobQueue(Host);
        MS.FlushHostPriorityResync(Host);
    }
    static State Row(int id) => Rows.Single(r => r.Index == id);
    static void DenseRoom()
    {
        int boss = 0, interested = 0, target = 0, hostOnly = 0, lastFull = 0, longest = 0, lean = 0;
        bool metadata = true, recovery = true, unique = true, cadence = true, motion = true;
        var seen = new HashSet<int>();
        var windows = new List<int>();
        for (int t = 0; t < 300; t++)
        {
            Tick(t);
            unique &= Rows.Select(r => r.Index).Distinct().Count() == Rows.Count;
            bool catchUp = t <= 25 ? t % 5 == 0 : (t - 25) % 45 == 0;
            foreach (var row in Rows)
            {
                if (row.Index == 1)
                {
                    if (t % 3 == 0) boss++;
                    cadence &= (t % 3 == 0 || catchUp) && Full(row);
                }
                if (t % 8 == 0 && row.Index is >= 2 and <= 13) interested++;
                if (t % 8 == 0 && row.Index is 14 or 15) target++;
                if (row.Index >= 16 && !catchUp) hostOnly++;
                if (row.Index == Count && t > 25) windows.Add(t);
                if (t <= 25) seen.Add(row.Index);
                if (row.Index is 3 or 4) metadata &= Full(row);
                if (catchUp || t <= 25) recovery &= Full(row);
                if (row.Index == 2 && t % 8 == 0)
                {
                    if (Full(row)) { longest = Math.Max(longest,t-lastFull); lastFull = t; }
                    if (Lean(row)) lean++;
                    motion &= row.AnimPayload == Anim && row.Life == 100 && row.Time == t;
                }
            }
        }
        Check(cadence && boss == 100, $"3F full boss rows={boss}");
        Check(interested == 38*12 && target == 38*2, $"8F draw={interested} remote attack + nemesis={target}");
        Check(hostOnly == 0, $"host-screen or local-only outside recovery={hostOnly}");
        Check(metadata && recovery && seen.Count == Count && unique, "full elite/story, bootstrap, rotating catch-up and overlap once");
        Check(windows.SequenceEqual(new[]{115,205,295}), "host-only ID 96 rotates through every other 45F window");
        Check(lean >= 20 && longest <= 64 && 296-lastFull <= 64 && motion,
              $"Active keeps time, HP and animation, lean={lean}, max full interval={longest}F");
        var output = new List<string>();
        PerfCounters.TryFlush(output.Add, "Host", now += 5 * Stopwatch.Frequency);
        string perf = output.Single(s => s.Contains(" g=MOB "));
        Console.WriteLine(perf);
        var stats = perf.Split(' ').Skip(3).Select(s => s.Split('='))
            .ToDictionary(p => p[0],p => double.Parse(p[1],CultureInfo.InvariantCulture));
        double sum = stats["bossBytes"] + stats["activeBytes"] + stats["bootstrapBytes"] + stats["catchUpBytes"];
        Check(stats["bossLines"] == 100 && stats["state2Lines"] == lines && stats["state2Bytes"] == bytes && sum == bytes && stats["untaggedLines"] == 0,
            $"B05 source sum = captured lines={lines} bytes={bytes}");
        const int BaseBytes = 501093; // 973e607a, same 300F including all six bootstrap passes.
        Check(bytes <= BaseBytes * .60, $"keyframes {BaseBytes/5.0:F1} -> {bytes/5.0:F1} B/s, reduction={100.0*(1.0-bytes/(double)BaseBytes):F2}%");
    }

    static void Draw(bool show, int user = 2) =>
        Call("TryApplyHostDrawRequestLocked",Actors[1],new NetNode.MobDraw(user,2,!show,false,generation));
    static void Edges()
    {
        // 295F was the last catch-up. ID 16 has only the local player as a target.
        object before = Sent[16]!;
        localX++;
        Tick(304);
        Check(!Rows.Any(s => s.Index == 16) && Sent[16]!.Equals(before), "skipped active has no baseline write");
        Draw(false);
        Check(!Sent.Contains(2), "last interest expires baseline");
        Draw(true);
        Tick(305,true);
        Check(Full(Row(2)) && Sent.Contains(2), "MOBDRAW re-interest immediately sends full");
        Draw(true,3);
        Tick(306,true);
        Check(Full(Row(2)), "second viewer gets full while first still interested");
        Call("QueueInitialMobSync",Actors[15]);
        Tick(307,true);
        Check(Full(Row(16)), "host-only birth gets immediate full ForceState");
        x += 1200;
        Tick(312);
        Check(Full(Row(2)) && (double)Field(Sent[2]!,"X") == x, "warp full and successful send advances X");
        Tick(320);
        Check(Lean(Row(2)), "unchanged active row omits both strings");
        // A live type mutation must supersede the observed type cached for the same object.
        var cache = (IDictionary)Field(Sync,"hostObservedMobStatesBySyncId");
        cache[2] = Activator.CreateInstance(AccessTools.Inner(Sync,"HostMobObservedState"),
            x,0d,1,100,100,Anim,null,kind,payload,true,(double)frame,Actors[1]);
        kind = "Runner|Runner";
        Tick(328);
        Check(Full(Row(2)) && Row(2).Type == kind && Row(2).StatePayload == payload, "changed type with live observation sends both");
        payload = "";
        ((HashSet<int>)Field(Sync,"hostStatePayloadDirtySyncIds")).Add(2);
        Tick(336);
        Check(Row(2).Type == kind && Row(2).StatePayload == "~", "explicit empty affect clears stale guest state");
        Tick(340);
        Check(Rows.All(Full), "catch-up always carries metadata");
        payload = "9";
        Tick(344);
        Check(Row(2).Type == kind && Row(2).StatePayload == payload, "changed state sends both");
        Tick(352);
        MS.RemoveHostClientInterestForUser(2);
        Tick(360);
        Check(Full(Row(14)) && Full(Row(2)), "disconnect/reconnect repairs target-only and shared interest");
        Set(Sync,"s_levelIdentityToken",++generation);
        Tick(361);
        Check(Rows.All(r => r.Generation == generation && Full(r)) && Full(Row(2)), "level cut with old baseline repairs immediately");
        for (int i = 362; i <= 393; i++) Tick(i);
        before = Sent[2]!;
        x++;
        connected = false;
        Tick(401);
        Check(Rows.Count == 0 && Sent[2]!.Equals(before), "no connection cannot advance keyframe baseline");
        connected = true;
        reject = true;
        Tick(409);
        Check(Rows.Count == 0 && Sent[2]!.Equals(before), "synchronous submission failure cannot advance keyframe baseline");
        reject = false;
        Tick(417);
        Check(Full(Row(2)) && (double)Field(Sent[2]!,"X") == x, "recovery full after refusal");
        // Force a split and verify both sides of the production byte budget.
        for (int id = 2; id <= Count; id++) Call("SetHostClientInterestLocked",id,3,true);
        int start = lines;
        Tick(425);
        Check(lines - start >= 2 && Rows.Count(r => r.Index != 1) == Count-1 && Rows.All(r =>
            (double)Field(Sent[r.Index]!,"X") == r.X && (string)Field(Sent[r.Index]!,"Type") ==
            (r.Index == 2 ? kind : Kind)), "split batches commit matching baselines, including lean rows");
        before = Sent[2]!;
        x++;
        Draw(true,3);
        reject = true;
        Tick(426,true);
        Check(Sent[2]!.Equals(before), "rejected dirty ForceState keeps the successful baseline");
        reject = false;
        Tick(433,true);
        Check(Full(Row(2)) && (double)Field(Sent[2]!,"X") == x, "failed re-interest is repaired with full strings");
        ((HashSet<int>)Field(Sync,"hostStatePayloadDirtySyncIds")).Remove(2);
        cache[2] = Activator.CreateInstance(AccessTools.Inner(Sync,"HostMobObservedState"),
            x,0d,1,100,100,Anim,null,kind,payload,true,(double)frame,Actors[1]);
        payload = "12";
        Tick(441);
        Check(Full(Row(2)) && Row(2).StatePayload == payload, "repair detects state change without dirty hook");
        var stateFlag = Enum.Parse(AccessTools.Inner(Sync,"HostMobDirtyFlags"),"State");
        Call("EnqueueHostMobDirtyLocked",2,stateFlag);
        Tick(442,true);
        Check(!Rows.Any(r => r.Index == 2 && r.StatePayload == "9") &&
            (string)Field(Sent[2]!,"StatePayload") == payload, "next dirty flush cannot roll back a repair");
        kind = "Bat|Bat";
        x += 1200;
        Call("EnqueueHostMobDirtyLocked",2,stateFlag);
        Tick(443,true);
        Check(Row(2).Type == kind && Row(2).StatePayload == payload, "dirty teleport refreshes both fields");
        Set(Host,"_drawResync",1);
        Tick(449);
        Check(Rows.All(Full), "Steam recovery repairs after the same ticket reopens");
        // A failed chunk cannot consume the next chunk's baseline, even on a split.
        x++; localX++;
        refuseId = 2;
        Tick(457);
        Check(!Rows.Any(s => s.Index == 2) && Rows.Any(s => s.Index == Count) &&
            (double)Field(Sent[2]!,"X") == x - 1 &&
            ((IDictionary)Field(Sync,"hostLastSendFrameBySyncId"))[Count]!.Equals(457d),
            "rejected first chunk and submitted tail keep independent baselines");
        refuseId = 0;
        Call("SetHostClientInterestLocked",14,3,false);
        Call("SetHostClientInterestLocked",15,3,false);
        lostTargets = true;
        Tick(465);
        Check(!Rows.Any(r => r.Index is 14 or 15) && Full(Row(2)), "lost combat targets leave Active, missed chunk repairs");
        Check(!NetNode.IsDroppableTcpRealtimeLine("MOBSTATE2|...") &&
              NetNode.ResolveSteamSendType("MOBSTATE2|...") == Steamworks.EP2PSend.k_EP2PSendReliable &&
              !NetNode.IsDroppableTcpRealtimeLine("MOBDRAW|...") &&
              NetNode.ResolveSteamSendType("MOBDRAW|...") == Steamworks.EP2PSend.k_EP2PSendReliable,
              "reliable STATE2 and DRAW on TCP and Steam");
    }
    public static void Run()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Setup();
        DenseRoom();
        Edges();
        Console.WriteLine($"KEYFRAME-DIET passed={checks-failed}/{checks}");
        if (failed != 0) throw new Exception($"Keyframe diet failures={failed}");
    }
}
