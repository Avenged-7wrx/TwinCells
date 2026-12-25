// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Entity = dc.Entity;
using State = NetNode.MobStateSnapshot;

// NET13-XFIX2A (audit Y7). Enemies stand around the guest, outside the host's screen. The activation pass, the observation, the dirty
// queue, the keyframe scheduler and both codecs are the product's own. The native frame of an enemy is a stand-in that follows the
// pinned bytecode: Entity.updateCulling (#908), Entity._isOutOfGame (#936), Level.update (#2386) with its fixed steps of two ftime
// units, Entity.canUpdate (#769). The host's view is the only thing that differs between a row and its control.
public static class RemoteActivationChecks
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    const int Generation = 321, FirstId = 41;
    const string Walk = "walk~0~1", Kind = "Zombie|Zombie";
    const double HostX = 1000, GuestX = 9000, StepPx = 1.8; // a walking Zombie
    static readonly Type Sync = typeof(MS);
    static readonly Harmony Hooks = new("TwinCells.Offline.RemoteActivation");
    static readonly List<Mob> Actors = (List<Mob>)Field(Sync, "trackedMobs");
    static readonly Dictionary<Mob, int> Ids = new(ReferenceEqualityComparer.Instance);
    static readonly GhostKing Guest = Blank<GhostKing>();
    static NetNode host = null!;
    static double ftime, accu, clock;
    static int checks, failed, wakes, fixedSteps;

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
    static object Field(object obj, string name) => AccessTools.Field(obj as Type ?? obj.GetType(), name).GetValue(obj is Type ? null : obj)!;
    static void Set(object obj, string name, object? value) => AccessTools.Field(obj as Type ?? obj.GetType(), name).SetValue(obj is Type ? null : obj, value);
    static object? Call(string method, params object[] args) => AccessTools.Method(Sync, method).Invoke(null, args);

    // ---- proxy fields as managed tables ----
    static class Values<T>
    {
        static readonly ConditionalWeakTable<object, Dictionary<string, T>> rows = new();
        public static T Get(object owner, string name) => rows.TryGetValue(owner, out var row) && row.TryGetValue(name, out var value) ? value : default!;
        public static void Put(object owner, T value, string name) => rows.GetOrCreateValue(owner)[name] = value;
    }
    public static IEnumerable<CodeInstruction> FieldBody(MethodBase __originalMethod)
    {
        var method = (MethodInfo)__originalMethod;
        bool get = method.Name.StartsWith("get_", StringComparison.Ordinal);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        if (!get) yield return new CodeInstruction(OpCodes.Ldarg_1);
        yield return new CodeInstruction(OpCodes.Ldstr, method.Name[4..]);
        yield return new CodeInstruction(OpCodes.Call, typeof(Values<>).MakeGenericType(get ? method.ReturnType : method.GetParameters()[0].ParameterType).GetMethod(get ? "Get" : "Put")!);
        yield return new CodeInstruction(OpCodes.Ret);
    }
    static void Fields(Type type, string names)
    {
        foreach (var name in names.Split(' '))
            foreach (var method in type.GetProperty(name, Any | BindingFlags.DeclaredOnly)!.GetAccessors(true))
                Hooks.Patch(method, transpiler: new HarmonyMethod(typeof(RemoteActivationChecks), nameof(FieldBody)));
    }
    static void Stub(MethodBase? target, string prefix) =>
        Hooks.Patch(target ?? throw new MissingMethodException(prefix), prefix: new HarmonyMethod(typeof(RemoteActivationChecks), prefix));
    static void Stub(string method, string prefix) => Stub(AccessTools.Method(Sync, method), prefix);
    public static bool Yes(ref bool __result) { __result = true; return false; }
    public static bool No(ref bool __result) { __result = false; return false; }
    public static bool Skip() => false;
    public static bool Clock(ref double __result) { __result = ftime; return false; }
    public static bool Identify(Mob mob, ref int syncId, ref bool __result) { __result = Ids.TryGetValue(mob, out syncId); return false; }
    public static bool Resolve(int __0, ref Mob __result) { __result = Actors[__0 - FirstId]; return false; }
    public static bool Signature(ref string __result) { __result = Kind; return false; }
    public static bool Payload(ref string __result) { __result = "2.7"; return false; }
    public static bool Animation(ref string __result) { __result = Walk; return false; }
    public static bool GuestShell(Entity entity, ref bool __result) { __result = ReferenceEquals(entity, Guest); return false; }
    // Mob.onOutOfGameChange (#1129): an enemy that wakes starts without its velocity.
    public static bool Woken(Mob __instance) { if (!__instance.isOutOfGame) { wakes++; __instance.dx = 0; } return false; }

    // ---- the line, and what the guest makes of it ----
    static readonly Dictionary<int, (double X, double Time)> seen = new();
    static int bytes, stateRows, dirtyRows, moveRows;
    static bool flushingDirty;
    public static bool Send(string line, ref Task __result)
    {
        bytes += line.Length + 26; // with its MOBEPOCH address, as admitted by the transport
        if (line.StartsWith("MOBSTATE2|", StringComparison.Ordinal))
        {
            var rows = new List<State>();
            if (!MobWireBinary.TryParseMobStatesBase64(line[10..^1], rows)) throw new Exception("bad state line");
            stateRows += rows.Count;
            if (flushingDirty) dirtyRows += rows.Count;
            foreach (var row in rows) See(row.Index, row.X, row.Time);
        }
        else if (line.StartsWith("MOBMOVE2|", StringComparison.Ordinal))
        {
            var rows = Move2Wire.Read(line, FirstId - 1, Generation);
            moveRows += rows.Count;
            foreach (var row in rows) See(row.Index, row.X, row.Time);
        }
        else if (!line.StartsWith("MOBANIM2|", StringComparison.Ordinal)) throw new Exception("unexpected " + line);
        __result = Task.CompletedTask;
        return false;
    }
    static void See(int id, double x, double time) { if (!seen.TryGetValue(id, out var last) || time >= last.Time) seen[id] = (x, time); }

    static void Install()
    {
        host = Blank<NetNode>();
        Set(host, "_role", NetRole.Host); Set(host, "_sync", new object()); Set(host, "_useSteamTransport", true);
        Set(host, "_cts", new CancellationTokenSource()); Set(host, "_connectedClientCount", 1); Set(host, "ID", 1);
        AccessTools.Property(typeof(LobbySession), "NetRef").SetValue(null, host);
        ModEntry._net = host;
        ModEntry.clients[0] = Guest; ModEntry.clientIds[0] = 2;
        NetNode.WireMobFloor = static (_, _) => FirstId - 1;
        Set(Sync, "s_levelIdentityToken", Generation); Set(Sync, "s_levelIdentityReady", true);
        var level = Blank<dc.pr.Level>();
        var backing = Blank<Hashlink.Proxy.Objects.HashlinkObject>();
        Set(backing, "<HashlinkPointer>k__BackingField", new IntPtr(123));
        Set(level, "<HashlinkObj>k__BackingField", backing);
        Set(Sync, "currentLevel", level);

        Fields(typeof(Entity), "cx cy xr yr dir life maxLife destroyed isOnScreen isOutOfGame lastOutOfGame onScreenRecent dx dy bdx bdy _level");
        Stub(typeof(Mob).GetProperty("elite", Any)!.GetMethod, nameof(No));
        Stub(typeof(Mob).GetMethod("onOutOfGameChange", Any), nameof(Woken));
        Stub(typeof(NetNode).GetMethod("HasAnyConnection", Any), nameof(Yes));
        Stub(typeof(NetNode).GetMethod("SendLineSafe", Any), nameof(Send));
        Stub(AccessTools.Method(typeof(BossSyncHelpers), "IsBossMob"), nameof(No));
        Stub("GetCurrentFrame", nameof(Clock));
        Stub("TryGetMobSyncId", nameof(Identify));
        Stub("ResolveMobBySyncIdLocked", nameof(Resolve));
        foreach (var yes in new[] { "IsSyncMob", "IsMobHostileToPlayers", "HasValidLivingPlayerCombatTarget" }) Stub(yes, nameof(Yes));
        foreach (var no in new[] { "IsHardInvalidPlayerTargetEntity", "TryGetCurrentHostNemesisTarget", "TryGetCurrentHostAttackTarget" }) Stub(no, nameof(No));
        Stub("IsRemotePlayerCombatShell", nameof(GuestShell));
        Stub("TryAssignHostAttackTarget", nameof(Skip));
        Stub("BuildMobStateTypeSignature", nameof(Signature));
        Stub("BuildHostMobStatePayload", nameof(Payload));
        Stub("BuildAnimPayload", nameof(Animation));
        Stub(AccessTools.Method(AccessTools.Inner(Sync, "AnimPayloadKey"), "Read"), nameof(Animation));
        Hooks.Patch(AccessTools.Method(Sync, "FlushHostPriorityResyncPass"),
            prefix: new HarmonyMethod(typeof(CoopSyncFixes), "SelectCatchupWindow"), finalizer: new HarmonyMethod(typeof(CoopSyncFixes), "RestoreCatchupWindow"));
    }

    // ---- the native frame ----
    static double PxOf(Entity e) => (e.cx + e.xr) * 24;
    static void Place(Entity e, double px, double py) { double x = px / 24, y = py / 24; e.cx = (int)x; e.xr = x - e.cx; e.cy = (int)y; e.yr = y - e.cy; }
    static void NativeFrame(double tmod)
    {
        ftime += tmod; accu += tmod;
        foreach (var mob in Actors)
        {
            Call("TryApplyHostClientVisibilityInterest", mob); // Hook_Mob_preUpdate, before the native body
            bool was = mob.isOnScreen, near = Math.Abs(PxOf(mob) - HostX) < 700;
            mob.isOnScreen = near;
            if (!near) mob.onScreenRecent -= tmod;
            else mob.onScreenRecent = 600; // Mob.preUpdate (#1112 ops 3-8)
            mob.isOutOfGame = !near && mob.onScreenRecent <= 0;
            if (mob.isOutOfGame != mob.lastOutOfGame) { mob.lastOutOfGame = mob.isOutOfGame; mob.onOutOfGameChange(); }
        }
        for (; accu >= 2; accu -= 2)
        {
            fixedSteps++;
            foreach (var mob in Actors)
                if (!mob.isOutOfGame && walking(mob)) { mob.dx = StepPx / 24 * mob.dir; Place(mob, PxOf(mob) + StepPx * mob.dir, 600); steps[mob] = steps.GetValueOrDefault(mob) + 1; }
        }
        foreach (var mob in Actors) if (!mob.isOutOfGame) Call("ObserveHostMobForDirtyQueue", mob); // Hook_Mob_postUpdate, Level.postUpdate (#2387)
    }
    static readonly Dictionary<Mob, int> steps = new(ReferenceEqualityComparer.Instance);
    static Func<Mob, bool> walking = _ => true;
    // MobsSynchronization.OnFrameUpdateCore of the host, without its consumer and the registry.
    static void SyncFrame()
    {
        MS.RunHostRemotePlayerActivationPass(host);
        flushingDirty = true;
        MS.FlushHostDirtyMobQueue(host);
        flushingDirty = false;
        MS.FlushHostPriorityResync(host);
    }

    sealed record Run(double Kbps, int DirtyRows, double MeanPx, double MaxPx, double MaxAge, int Moves, double Awake, double WakesPerEnemy)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{Kbps:0.0} KB/s, {DirtyRows} full rows of the dirty queue, {Moves} poses, off by {MeanPx:0.00} px (at most {MaxPx:0.0}, {MaxAge:0.0} units old), {Awake:P0} of the native steps");
    }
    // near: enemies around the guest. far: the rest of the floor. drawn: they are on the guest's screen.
    static Run Measure(int near, int far, double fps, bool drawn, bool hostSees = false, double jitter = 0, Action<int>? each = null)
    {
        Set(Sync, "s_levelIdentityToken", Generation);
        foreach (var name in new[] { "hostObservedMobStatesBySyncId", "hostLastSentMobStatesBySyncId", "hostLastSendFrameBySyncId", "hostDirtyFlagsBySyncId", "hostAnimRepeatsBySyncId", "hostClientInterestUsersBySyncId" })
            ((IDictionary)Field(Sync, name)).Clear();
        ((Queue<int>)Field(Sync, "hostDirtyMobQueue")).Clear(); ((HashSet<int>)Field(Sync, "hostDirtyQueuedSyncIds")).Clear();
        Set(Sync, "s_hostRemoteActivationCursor", 0);
        Actors.Clear(); Ids.Clear(); seen.Clear(); steps.Clear();
        ftime = 100; accu = 0; wakes = fixedSteps = 0;
        foreach (var name in new[] { "s_lastHostBossReliableKeyframeToken", "s_lastHostActiveReliableKeyframeToken", "s_lastHostAuthoritativeFullResyncToken" }) Set(Sync, name, 0);
        Place(Guest, hostSees ? HostX : GuestX, 600);
        for (int i = 0; i < near + far; i++)
        {
            var mob = Blank<Mob>();
            Actors.Add(mob); Ids.Add(mob, FirstId + i);
            mob.life = mob.maxLife = 100; mob.dir = i % 2 == 0 ? 1 : -1;
            mob.isOutOfGame = mob.lastOutOfGame = true;
            Place(mob, i < near ? (hostSees ? HostX : GuestX) - 250 + 500.0 * i / near : 20000 + 40 * i, 600);
            if (drawn && i < near) Call("SetHostClientInterestLocked", FirstId + i, 2, true);
        }
        void Turn(Mob mob, double centre) { if (Math.Abs(PxOf(mob) - centre) > 300) mob.dir = PxOf(mob) > centre ? -1 : 1; }
        // Two seconds for the first publication, then ten that count.
        double second = 0, sum = 0, most = 0, age = 0; int counted = 0, stepsAtStart = 0, fixedAtStart = 0; bool measuring = false;
        var random = new Random(7);
        for (int frame = 0; second < 12; frame++)
        {
            double dt = (1 + jitter * (random.NextDouble() * 2 - 1)) / fps; second += dt; clock += dt;
            if (!measuring && second >= 2) { measuring = true; bytes = stateRows = dirtyRows = moveRows = wakes = 0; stepsAtStart = steps.Values.Sum(); fixedAtStart = fixedSteps; }
            each?.Invoke(frame);
            SyncFrame();
            NativeFrame(dt * 60);
            for (int i = 0; i < near; i++) Turn(Actors[i], hostSees ? HostX : GuestX);
            if (!measuring) continue;
            for (int i = 0; i < near; i++)
            {
                var (x, time) = seen.GetValueOrDefault(FirstId + i);
                double off = Math.Abs(x - PxOf(Actors[i]));
                sum += off; most = Math.Max(most, off); counted++;
                if (off > .1) age = Math.Max(age, ftime - time);
            }
        }
        int ran = steps.Values.Sum() - stepsAtStart, due = (fixedSteps - fixedAtStart) * near;
        return new(bytes / 10.0 / 1000, dirtyRows, sum / counted, most, age, moveRows, due == 0 ? 0 : (double)ran / due, wakes / (double)Math.Max(1, near));
    }

    static void Fight()
    {
        foreach (int near in new[] { 9, 60 })
        {
            var rates = new Dictionary<int, Run>();
            foreach (int fps in new[] { 60, 144 })
            {
                // The control: the same enemies stand on the host's screen. That is the ordinary budget.
                var ordinary = Measure(near, 30, fps, drawn: true, hostSees: true);
                var apart = rates[fps] = Measure(near, 30, fps, drawn: true);
                Console.WriteLine($"{near} enemies {fps} fps, on the host's screen: {ordinary}");
                Console.WriteLine($"{near} enemies {fps} fps, near the guest only: {apart}");
                Check(apart.Awake > .99, $"{near} at {fps} fps: the enemies near the guest act in {apart.Awake:P0} of the native steps");
                Check(apart.DirtyRows == 0 && apart.WakesPerEnemy == 0, $"{near} at {fps} fps: none is sent whole again while it is awake ({apart.DirtyRows} rows, {apart.WakesPerEnemy:0.0} wakes each)");
                Check(apart.Kbps <= ordinary.Kbps * 1.05, $"{near} at {fps} fps: {apart.Kbps:0.0} KB/s, the ordinary budget is {ordinary.Kbps:0.0}");
                Check(apart.MaxPx <= ordinary.MaxPx + .01 && apart.MeanPx <= ordinary.MeanPx + .01, $"{near} at {fps} fps: the guest sees them as well as on the host's screen ({apart.MeanPx:0.00}/{apart.MaxPx:0.0} px, there {ordinary.MeanPx:0.00}/{ordinary.MaxPx:0.0})");
            }
            Check(rates[144].Kbps <= rates[60].Kbps * 1.1, $"{near}: the bytes do not grow with the frame rate ({rates[60].Kbps:0.0} and {rates[144].Kbps:0.0} KB/s)");
        }
    }
    static void Frames()
    {
        // 59 to 61 fps as vsync gives them, a slow PC, and one whose frames are as long as the game allows (Timer.maxDeltaTime, 0.1 s).
        foreach (var (fps, jitter) in new[] { (60.0, .02), (30, .05), (12, .1) })
        {
            var apart = Measure(9, 30, fps, drawn: true, jitter: jitter);
            Check(apart.Awake > .99 && apart.DirtyRows == 0, $"9 enemies at {fps} fps: {apart}");
        }
    }
    // Near the guest, but his game has never shown them: they stand behind a wall or just outside his view.
    static void Unseen()
    {
        foreach (int fps in new[] { 60, 144 })
            foreach (int far in new[] { 31, 141 }) // the pass visits 96 enemies in a frame
            {
                var apart = Measure(9, far, fps, drawn: false);
                Check(apart.Awake > .99 && apart.DirtyRows == 0 && apart.Kbps < 10, $"9 unseen of {9 + far} at {fps} fps: {apart}");
                Check(apart.MaxAge <= 10 && apart.MaxPx <= StepPx * 5 + .1, $"9 unseen of {9 + far} at {fps} fps: the guest will find them where they are ({apart.MaxPx:0.0} px, {apart.MaxAge:0.0} units)");
            }
        walking = _ => false;
        var still = Measure(9, 31, 60, drawn: false);
        walking = _ => true;
        Check(still.Moves == 0 && still.DirtyRows == 0, $"unseen ones that stand still cost nothing but the rotation of the whole floor: {still}");
    }
    // The guest walks to a group and away from it. Each time he comes, it wakes, and the guest gets the whole state once.
    static void WakesUp()
    {
        double at = 0; int visits = 0;
        Run run = Measure(9, 31, 60, drawn: false, each: frame =>
        {
            bool there = frame / 120 % 2 == 0; // two seconds near them, two away
            double x = there ? GuestX : GuestX - 3000;
            if (x != at) { at = x; Place(Guest, x, 600); if (there && frame >= 120) visits++; }
        });
        Check(visits == 2 && run.WakesPerEnemy == 2 && run.DirtyRows == 18, $"{visits} visits wake each enemy {run.WakesPerEnemy:0.0} times and send it whole as often ({run.DirtyRows} rows)");
        // A change of health or effects is still reliable and at once.
        run = Measure(9, 31, 60, drawn: true, each: frame => { if (frame == 300) Actors[3].life = 40; });
        Check(run.DirtyRows == 1, $"one wound is one reliable row ({run.DirtyRows})");
    }
    static void Tags()
    {
        var output = new List<string>();
        var perf = Sync.Assembly.GetType("TwinCells.Diagnostics.PerfCounters", true)!;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        void Flush() { output.Clear(); perf.GetMethod("TryFlush", Any)!.Invoke(null, new object?[] { (Action<string>)output.Add, "Host", (long?)(now += 60 * System.Diagnostics.Stopwatch.Frequency) }); }
        Flush();
        Measure(9, 31, 60, drawn: true);
        Flush();
        var row = output.Single(l => l.Contains(" g=MOB ")).Split(' ').Skip(3).Select(p => p.Split('=')).ToDictionary(p => p[0], p => double.Parse(p[1], CultureInfo.InvariantCulture));
        Check(row.TryGetValue("activationLines", out var lines) && lines == 1 && row["activationBytes"] > 0 && row["untaggedLines"] == 0, $"the wake-up of a group has its own source tag (activationLines={lines}, dirtyLines={row["dirtyLines"]})");
    }
    // The host's log names the enemies that he has woken up, not the ones that are awake outside his view in every frame.
    sealed class LogSink(List<string> lines) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent entry) { var text = entry.RenderMessage(CultureInfo.InvariantCulture); if (text.StartsWith("[MobAI]", StringComparison.Ordinal)) lines.Add(text); }
    }
    static void Reported()
    {
        var lines = new List<string>();
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new LogSink(lines)).CreateLogger();
        // Without its pause of 5 s.
        try { Measure(9, 31, 60, drawn: true, each: _ => Set(Sync, "s_hostRemoteActivationLastLogMs", 0L)); }
        finally { Serilog.Log.Logger = Serilog.Core.Logger.None; }
        Check(lines.Count == 1 && lines[0].Contains("count=9 ", StringComparison.Ordinal), $"nine enemies wake once in 12 s, and the log says so {lines.Count} times: {lines.FirstOrDefault()} ... {lines.LastOrDefault()}");
    }
    // The pass in the frame of a separated guest: the native update has just cleared isOnScreen again (NativeFrame).
    static void Cost()
    {
        foreach (bool drawn in new[] { true, false })
        {
            Measure(60, 80, 144, drawn: drawn);
            long allocated = 0; int kept = 0;
            moveRows = 0;
            for (int i = 0; i < 2200; i++)
            {
                ftime += 60.0 / 144;
                for (int n = 0; n < 60; n++) { Actors[n].isOnScreen = false; Place(Actors[n], PxOf(Actors[n]) + (i % 200 < 100 ? 1 : -1), 600); }
                long before = GC.GetAllocatedBytesForCurrentThread();
                MS.RunHostRemotePlayerActivationPass(host);
                if (i >= 200) allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                for (int n = 0; n < 60; n++) if (Actors[n].isOnScreen) kept++;
                MS.FlushHostDirtyMobQueue(host);
            }
            // The pass visits 96 of 140 enemies in a frame. An unseen one gets its pose from here, every 8 units.
            Check(allocated == 0 && kept > 2200 * 35 && (drawn ? moveRows == 0 : moveRows > 60 * 80),
                $"60 of 140 enemies near him, {(drawn ? "on his screen" : "unseen")}: the pass allocates {allocated} B in 2000 frames, promotes {kept / 2200.0:0.0} in each and queues {moveRows} poses");
        }
    }

    public static int All()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Install();
        foreach (Action row in new Action[] { Fight, Frames, Unseen, WakesUp, Tags, Reported, Cost })
        {
            Console.WriteLine("-- " + row.Method.Name);
            try { row(); }
            catch (Exception error) { Check(false, row.Method.Name + ": " + error.GetBaseException()); }
        }
        Console.WriteLine($"REMOTE-ACTIVATION passed={checks - failed}/{checks}");
        return failed;
    }
}
