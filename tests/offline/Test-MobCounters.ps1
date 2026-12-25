# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [ValidateSet('Binary','Text')][string]$WireMode)
$ErrorActionPreference = 'Stop'
if (!$WireMode) {
    foreach ($mode in 'Binary','Text') {
        $lines = @(& "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -WireMode $mode)
        $code = $LASTEXITCODE
        $lines
        if ($code -or $lines[-1] -cne 'MOB-COUNTERS PASS') { throw "Incomplete $mode run (exit $code)" }
    }
    return
}
$textMode = $WireMode -eq 'Text'
$env:DCCM_MOB_WIRE_TEXT = if ($textMode) { '1' } else { $null }
$env:DCCM_MOB_SYNC_TRACE = $null
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "MOB-COUNTERS SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-mob-counters-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll).GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobCounters',$true)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/MobCounterChecks.cs"
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using Serilog;
using Level = dc.pr.Level;
using TwinCells.Diagnostics;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using C = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobCounters;
using State = NetNode.MobStateSnapshot;

public static class MobCounterChecks
{
    const int Gen = 321;
    static readonly Harmony Hooks = new("TwinCells.Offline.MobCounters");
    static readonly List<string> Wire = new(), Expected = new();
    static readonly List<string> Failures = new();
    static readonly List<Mob> Actors = (List<Mob>)Field("trackedMobs");
    static bool wide, connected = true;
    static double frame, worldX, dx;
    static long now, wall;

    static void Expect(bool ok, string why)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + why);
        if (!ok) Failures.Add(why);
    }

    static void Check(bool ok, string why)
    {
        if (!ok) throw new Exception(why);
    }

    static object Field(string name) => AccessTools.Field(typeof(MS), name).GetValue(null)!;
    static void Set(object obj, string name, object value) =>
        AccessTools.Field(obj as Type ?? obj.GetType(), name).SetValue(obj is Type ? null : obj, value);
    static void Call(string method, params object[] args) => AccessTools.Method(typeof(MS), method).Invoke(null, args);
    static object Flags(string role, string name) => Enum.Parse(AccessTools.Inner(typeof(MS), role + "MobDirtyFlags"), name);
    static T Blank<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }

    // No transport constructor. Observe real SendPublic output at the inner line boundary.
    static NetNode Node(NetRole role)
    {
        var node = Blank<NetNode>();
        Set(node, "_role", role);
        Set(node, "_sync", new object());
        Set(node, "ID", role == NetRole.Host ? 1 : 2);
        Set(node, "_useSteamTransport", true);
        Set(node, "_cts", new CancellationTokenSource());
        AccessTools.Property(typeof(LobbySession), "NetRef").SetValue(null, node);
        return node;
    }
    static void Stub(Type type, string method, string prefix) =>
        Hooks.Patch(AccessTools.Method(type, method), prefix: new HarmonyMethod(typeof(MobCounterChecks), prefix));
    static bool Connected(ref bool __result) { __result = connected; return false; }
    static bool Send(string line, ref Task __result) { Wire.Add(line); __result = Task.CompletedTask; return false; }
    static bool Clock(ref double __result) { __result = frame; return false; }
    static bool World(ref double __result) { __result = worldX; return false; }
    static bool Velocity(ref double __result) { __result = dx; return false; }
    static bool Identity(ref int __result) { __result = Gen; return false; }
    static bool Empty(ref string __result) { __result = ""; return false; }
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Skip() => false;
    static bool Resolve(ref Mob __result) { __result = Actors[0]; return false; }
    static bool Identify(Mob mob, ref int syncId, ref bool __result)
    {
        syncId = 1 + Actors.FindIndex(x => ReferenceEquals(x, mob));
        __result = syncId > 0;
        return false;
    }
    static bool Boss(Mob mob, ref bool __result) { __result = ReferenceEquals(mob, Actors[0]); return false; }
    static bool Priority(Mob mob, ref MS.HostMobSyncPriority __result)
    {
        __result = ReferenceEquals(mob, Actors[1]) ? MS.HostMobSyncPriority.Active : MS.HostMobSyncPriority.Dormant;
        return false;
    }
    static State Sample(int id) => new(id, 4, 5, 1, 25, 50, new string('Ж', (wide ? 1000 : 0) + 10 * id), "Zombie", "~", Gen, 20);
    static bool Build(int mobSyncId, ref bool sendStateSnapshot, ref State stateSnapshot, ref bool __result)
    {
        sendStateSnapshot = __result = true;
        stateSnapshot = Sample(mobSyncId);
        return false;
    }
    // Canonical retired guest affect syntax, still wide enough to force two lines.
    static bool Affect(ref string __result) { __result = string.Join(".", Enumerable.Range(1, 577)); return false; }

    // Verify the live entry points that read native actors without invoking those native getters.
    static void CheckHooks()
    {
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(typeof(MS).Assembly.Location);
        var sync = module.GetType(typeof(MS).FullName);
        void CheckCall(string owner, string target)
        {
            var body = sync.Methods.Single(m => m.Name == owner).Body;
            Check(body.Instructions.Count(i => i.Operand is Mono.Cecil.MethodReference method &&
                  method.DeclaringType.FullName == typeof(C).FullName && method.Name == target) == 1,
                  owner + " must call " + target + " once");
        }
        CheckCall("OnFrameUpdateCore", "Frame");
        Expect(sync.Methods.Single(m => m.Name == "OnFrameUpdateCore").Body.Instructions.Count(i =>
            i.Operand is Mono.Cecil.MethodReference { Name: "MobSync", DeclaringType.Name: "FrameCounters" }) == 2, "both seats time their consumer and flush");
        CheckCall("ObserveHostMobForDirtyQueue", "SampleHost");
        CheckCall("ApplyIncomingHostMobStates", "SampleMotion");
        CheckCall("ApplyIncomingHostMobMoves", "SampleMotion");
    }

    static Dictionary<string,double> Flush(string role, bool checkSendTiming = false)
    {
        var lines = new List<string>();
        PerfCounters.TryFlush(lines.Add, role, now += 5 * Stopwatch.Frequency);
        Dictionary<string,double> ReadGroup(string group)
        {
            var line = lines.Single(x => x.StartsWith($"[TwinCells.Perf] g={group} role={role} "));
            Console.WriteLine(line);
            return line.Split(' ').Skip(3).Select(x => x.Split('='))
                .ToDictionary(p => p[0], p => double.Parse(p[1], CultureInfo.InvariantCulture));
        }
        if (checkSendTiming)
        {
            var timing = ReadGroup("FRAME");
            Expect(timing["sendStatesMsP50"] > 0 && timing["sendMovesMsP50"] > 0,
                   "SendMobStates and SendMobMoves populate FRAME");
            Expect(timing.TryGetValue("consumeMsMax", out _) && timing.TryGetValue("flushMsMax", out _) && timing.TryGetValue("hooks", out _),
                   "FRAME has the time of the mob consumer and flush, and the hook calls");
        }
        return ReadGroup("MOB");
    }

    static int Bytes(string line) => Encoding.UTF8.GetByteCount(line);
    static void VerifyStates(Dictionary<string,double> row)
    {
        Expect(row.TryGetValue("untaggedLines", out var missing) && missing == 0 &&
               row.TryGetValue("untaggedBytes", out var bytesMissing) && bytesMissing == 0,
               "all fixture MOBSTATE2 sends explicitly tagged");
        // Only binary sends are charged to state2 and its per-source counters.
        var text = Wire.Where(x => x.StartsWith("MOBSTATE|")).ToArray();
        var states = Wire.Where(x => x.StartsWith("MOBSTATE2|")).ToArray();
        Check(text.Length == 0, "no text downgrade");
        Check(states.Length == Expected.Count && states.All(x => x.EndsWith('\n')), "binary batch count or framing");
        long count = 0, bytes = 0;
        foreach (string source in new[] { "dirty", "active", "boss", "catchUp", "bootstrap", "tombstone", "reinterest", "activation" })
        {
            if (!row.ContainsKey(source + "Lines")) { Expect(false, "no source tag " + source); continue; }
            var batch = states.Where((_, i) => Expected[i] == source).ToArray();
            Check(row[source + "Lines"] == batch.Length && row[source + "Bytes"] == batch.Sum(Bytes), source);
            count += (long)row[source + "Lines"];
            bytes += (long)row[source + "Bytes"];
        }
        Check(row["state2Lines"] == count && count == states.Length && row["state2Bytes"] == bytes &&
              bytes == states.Sum(Bytes), "source totals vs SendLineSafe");
        Console.WriteLine($"PASS captured MOBSTATE2 lines={count} bytes={bytes} source sums exact");
        Wire.Clear();
        Expected.Clear();
    }

    static void Host(NetNode host)
    {
        CoopDiagTimers.Enabled = true;
        // The sixth bootstrap spends the last credit. The next includeAll is regular catch-up.
        for (int i = 0; i < 7; i++)
        {
            frame += 45;
            MS.FlushHostPriorityResync(host);
            Expected.AddRange(["boss", "active", i < 6 ? "bootstrap" : "catchUp"]);
        }
        void Edges()
        {
            Call("EnqueueHostMobDirtyLocked", 1, Flags("Host", "State"));
            Call("TryApplyHostDrawRequestLocked", Actors[1], new NetNode.MobDraw(2, 2, false, false, Gen));
            Call("QueueInitialMobSync", Actors[2]);
            MS.FlushHostDirtyMobQueue(host);
        }
        wide = true;
        Edges();
        Expected.AddRange(["dirty", "reinterest", "bootstrap"]);
        wide = false;
        Edges();
        Expected.Add("bootstrap"); // single mixed line, three-way tie

        // Fill the 32-row cap, then split two wide rows on the byte budget, then flush the tail.
        for (int id = 7; id < 41; id++)
        {
            var tomb = Activator.CreateInstance(AccessTools.Inner(typeof(MS), "HostDeathTombstone"), true)!;
            Set(tomb, "MaxLife", 100); Set(tomb, "Generation", Gen); Set(tomb, "SyncId", id); Set(tomb, "SendsRemaining", 18);
            if (id >= 39) Set(tomb, "Type", new string('Ж', 1000));
            ((IDictionary)Field("s_hostDeathTombstonesBySyncId"))[id] = tomb;
        }
        MS.FlushHostDeathTombstoneResends(host);
        Expected.AddRange(["tombstone", "tombstone", "tombstone"]);
        wide = true;
        ((List<State>)Field("s_ghostDespawnEchoScratch")).AddRange([Sample(8), Sample(9)]);
        Call("FlushGhostDespawnEchoes", host, true);
        Expected.AddRange(["tombstone", "tombstone"]);

        NetNode.WireMobFloor = static (_, _) => 1;
        var named = new NetNode.MobMoveSnapshot(1, 5, 4, -1, Uri.EscapeDataString("бег") + "~0~1", Gen);
        Check(host.TryPrepareMobMove(ref named, 1), "name the animation");
        host.SendMobMoves([named, new(2, 4, 5, 1, "", Gen)]);
        var row = Flush("Host", checkSendTiming: true);
        CoopDiagTimers.Enabled = false;
        string move = Wire.Single(x => x.StartsWith("MOBMOVE2|"));
        Check(row["moveLines"] == 1 && row["moveRows"] == 2 && row["moveBytes"] == Bytes(move), "MOBMOVE2 bytes");
        string name = Wire.Single(x => x.StartsWith("MOBANIM2|"));
        Check(row["animLines"] == 1 && row["animBytes"] == Bytes(name), "one definition beside the movement line");
        Check(row["dieLines"] == 34 && Wire.Count(x => x.StartsWith("MOBDIE|")) == 34 &&
              row["killMsMax"] == 0, "replays alone must not create latency samples");
        VerifyStates(row);
        ((IDictionary)Field("s_hostDeathTombstonesBySyncId")).Clear();

        // Both startup settings must account for untagged v4 data.
        host.SendMobStates([Sample(1)]);
        row = Flush("Host");
        Expect(row["dirtyLines"] == 0 && row["dirtyBytes"] == 0 && row["untaggedLines"] == 1 &&
               row["untaggedBytes"] == Bytes(Wire.Single()), "untagged send isolated from dirty");
        Wire.Clear();
    }

    static void Deaths(NetNode host)
    {
        var tombs = (IDictionary)Field("s_hostDeathTombstonesBySyncId");
        var outer = AccessTools.Method(typeof(MS), "RunStoryDeath").CreateDelegate<Action<Mob,Action>>();
        void Kill(int i) => MS.Hook_Mob_onDie(_ => {}, Actors[i]);
        outer(Actors[0], () => {
            Kill(0);
            Kill(1);
            Check(Wire.Count == 0, "story publications must wait for native return");
            Thread.Sleep(20);
        });
        var row = Flush("Host");
        Check(tombs.Count == 2 && Wire.Count == 2 && row["dieLines"] == 2, "story boss and attached death");
        Expect(row["killMsP50"] >= 16 && row["killMsMax"] >= 15, "slow native story death included");
        Wire.Clear();
        MS.FlushHostDeathTombstoneResends(host);
        Expected.Add("tombstone");
        row = Flush("Host");
        Check(row["killMsMax"] == 0 && row["dieLines"] == 2, "no second sample on replay");
        VerifyStates(row);
        tombs.Clear();

        connected = false;
        Kill(1);
        Kill(2);
        host.SendMobStates([Sample(1)]);
        Check(tombs.Count == 2 && Wire.Count == 0, "two first sends refused");
        connected = true;
        host.SendMobDie(2, 0, 0, Gen + 1);
        host.SendMobDie(1, 0, 0, Gen);
        row = Flush("Host");
        Check(Wire.Count == 2 && row["dieLines"] == 2 && row["killMsMax"] == 0 &&
              row["state2Lines"] == 0, "refusals and foreign identity");
        Wire.Clear();
        Thread.Sleep(20);
        // Check each sample separately. A single overwritten stamp can still yield a high p50.
        Set(tombs[3]!, "LastSentFrame", frame);
        foreach (int id in new[] { 2, 3 })
        {
            Set(tombs[id]!, "LastSentFrame", -99999.0);
            MS.FlushHostDeathTombstoneResends(host);
            Expected.Add("tombstone");
            row = Flush("Host");
            Expect(row["dieLines"] == 1 && row["killMsP50"] >= 16 && row["killMsMax"] >= 15,
                   $"first accepted tombstone resend retains kill time id={id}");
            VerifyStates(row);
        }
        tombs.Clear();

        connected = false;
        Kill(2);
        frame += 600;
        MS.FlushHostDeathTombstoneResends(host);
        Check(tombs.Count == 0, "expired tombstone removed");
        connected = true;
        host.SendMobDie(3, 0, 0, Gen);
        Check(Flush("Host")["killMsMax"] == 0, "expired kill discarded");
        Wire.Clear();

        MS.Hook_Mob_onDie(_ => Thread.Sleep(20), Actors[1]);
        Expect(Flush("Host")["killMsMax"] >= 15, "base native onDie included");
        Wire.Clear();
        tombs.Clear();
        try { outer(Actors[0], () => { Kill(0); throw new InvalidOperationException("abort"); }); }
        catch (InvalidOperationException ex) when (ex.Message == "abort") { }
        Check(tombs.Count == 0 && Wire.Count == 0, "aborted story death has no publication");
        host.SendMobDie(1, 0, 0, Gen);
        Check(Flush("Host")["killMsMax"] == 0, "aborted story death has no stamp");
        Wire.Clear();
    }

    static void Guest(NetNode guest)
    {
        Call("EnqueueClientMobDirtyLocked", 1, Flags("Client", "Affect"));
        Call("EnqueueClientMobDirtyLocked", 2, Flags("Client", "Affect"));
        using (new C.Tag(C.Source.Boss)) // force both guest send sites to override a non-default caller
            Call("FlushClientDirtyMobQueue", guest);
        Expected.AddRange(["dirty", "dirty"]);

        // Seed an existing pose. An older state still applies HP once, including across duplicate
        // rows in one drain. Older and untimed moves drop, a foreign generation never reaches the guard.
        var targets = (IDictionary)Field("clientMobTargets");
        targets[Actors[0]] = Activator.CreateInstance(AccessTools.Inner(typeof(MS), "ClientMobState"));
        ((IDictionary)Field("clientLastAcceptedHostPositionFrameBySyncId"))[1] = 30.0;
        MS.ApplyIncomingHostMobStates([Sample(1), Sample(1)]);
        foreach (int time in new[] { 19, 0 })
            MS.ApplyIncomingHostMobMoves([new(1, 4, 5, 1, "", Gen, time)]);
        MS.ApplyIncomingHostMobMoves([new(1, 4, 5, 1, "", Gen + 1, 19)]);
        foreach (int x in new[] { 10, 11 })
        {
            MS.ApplyIncomingHostMobMoves([new(1, x, 5, 1, "", Gen, 31)]);
            var target = targets[Actors[0]]!;
            Check((double)AccessTools.Field(target.GetType(), "X").GetValue(target)! == x, "fresh and equal frames");
        }

        // Run the frame gauge and Frame() with a changing registry.
        Set(typeof(MS), "currentLevel", Blank<Level>());
        var sync = Blank<MS>();
        sync.OnFrameUpdateCore(1.0 / 60);
        Actors.RemoveRange(1, 2);
        sync.OnFrameUpdateCore(1.0 / 60);
        var row = Flush("Client");
        Check(row["statesApplied"] == 1 && row["staleDrops"] == 3 && row["replicas"] == 1 &&
              row["replicasMax"] == 3 && row["dieLines"] == 0 && row["killMsMax"] == 0, "guest and window reset");
        VerifyStates(row);
    }

    // Replace only Frame's wall clock. Leave the production level lookup, sampler and log intact.
    public static long WallTicks() => wall;
    static IEnumerable<CodeInstruction> WallClock(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var i in instructions)
        {
            if (i.Calls(AccessTools.Method(typeof(Stopwatch), nameof(Stopwatch.GetTimestamp))))
                i.operand = AccessTools.Method(typeof(MobCounterChecks), nameof(WallTicks));
            yield return i;
        }
    }

    sealed class Capture : Serilog.Core.ILogEventSink
    {
        internal readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent entry)
        {
            var line = entry.RenderMessage(CultureInfo.InvariantCulture);
            if (!line.StartsWith("[MobSync] FTIME ")) return;
            Lines.Add(line);
            Console.WriteLine(line);
        }
    }

    static void At(Level level, double seconds, double time)
    {
        wall = (long)(seconds * Stopwatch.Frequency);
        frame = time;
        Check(level != null && level.ftime == time, "stub ftime");
        C.Frame(level);
    }

    static void Ftime(NetNode host)
    {
        var sink = new Capture();
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var a = Blank<Level>();
        Set(typeof(MS), "currentLevel", a);
        var b = Blank<Level>();
        At(a, 1, 10);
        void Observe(double x, double time, double speed)
        {
            worldX = x; frame = time; dx = speed;
            Call("ObserveHostMobForDirtyQueue", Actors[2]);
        }
        // As the game moves them: 24 px per cell and fixed step, two ftime units per step.
        Observe(10, 10, 1);
        Observe(13, 11, .25);
        Observe(5016, 12, 1);
        Observe(5010, 14, -.25);
        At(a, 7, 370);
        connected = false;
        MS.Hook_Mob_onDie(_ => {}, Actors[2]);
        connected = true;
        At(b, 8, 2);
        C.SampleMotion(3, 10, 2, 1);
        C.SampleMotion(3, 34, 4, 1);
        host.SendMobDie(3, 0, 0, Gen);
        Check(Flush("Host")["killMsMax"] == 0, "level switch invalidates unsubmitted death");
        Wire.Clear();
        At(b, 13, 152);
        At(a, 14, 370);
        Check(sink.Lines.Count == 0, "away time excluded");
        Check(MS.RebuildMobArray(a), "same instance rebuild");
        At(a, 17, 550);
        Check(sink.Lines.Count == 0, "early FTIME");
        At(a, 18, 610);
        Expect(sink.Lines.SequenceEqual(["[MobSync] FTIME rate=60 dxUnit=12"]),
               "open A window resumes after B and registry rebuild, including host motion");
        At(b, 19, 152);
        At(b, 24, 302);
        Expect(sink.Lines.LastOrDefault() == "[MobSync] FTIME rate=30 dxUnit=12", "B retains its own window");
        At(a, 25, 610);
        At(a, 35, 1210);
        At(b, 36, 302);
        At(b, 46, 602);
        Check(MS.RebuildMobArray(a), "rebuild reported instance");
        At(a, 47, 1210);
        At(a, 57, 1810);
        Expect(sink.Lines.Count == 2, "one FTIME per live level on repeated A-B-A trips");

        var third = Blank<Level>();
        At(third, 60, 0);
        C.SampleMotion(3, 10, 1, 0);
        C.SampleMotion(3, 20, 2, 0); // zero dx
        C.SampleMotion(3, 25, 3, 2);
        C.SampleMotion(3, 34, 4, 2);
        C.SampleMotion(3, 42, 4, 1); // same frame
        C.SampleMotion(1027, 100, 5, 1); // same slot, different mob
        At(third, 70.5, 609);
        Expect(sink.Lines.Last() == "[MobSync] FTIME rate=58 dxUnit=3.214",
              "elapsed wall time, slot collision and invariant decimals: " + sink.Lines.Last());

        // Nothing moves for twenty seconds. The ten seconds begin with the first enemy that does.
        var quiet = Blank<Level>();
        int before = sink.Lines.Count;
        At(quiet, 100, 0); At(quiet, 110, 600); At(quiet, 120, 1200);
        Expect(sink.Lines.Count == before, "no line before anything has moved");
        C.SampleMotion(3, 10, 1200, .5); C.SampleMotion(3, 22, 1202, .5);
        At(quiet, 125, 1500); At(quiet, 130.5, 1830);
        Expect(sink.Lines.Count == before + 1 && sink.Lines.Last() == "[MobSync] FTIME rate=60 dxUnit=12", "ten seconds later: " + sink.Lines.Last());

        // As the game moves an enemy: dx cells of 24 px in a fixed step of two units (Level.update #2386), seen by every frame. The host
        // samples each frame, the guest the rows that arrive.
        foreach (var (fps, guest) in new[] { (30.0, false), (60, false), (75, false), (144, false), (166, false), (240, false), (144, true) })
        {
            var level = Blank<Level>();
            double at = 200, time = 0, accu = 0, x = 100, speed = .075;
            before = sink.Lines.Count;
            for (int f = 0; at < 212; f++)
            {
                at += 1 / fps; time += 60 / fps; accu += 60 / fps;
                for (; accu >= 2; accu -= 2)
                {
                    if (time is > 200 and < 320) continue; // it stands still for two seconds
                    if (time > 400) speed = -.05;
                    x += 24 * speed;
                }
                At(level, at, time);
                if (!guest || f % 3 == 0) C.SampleMotion(5, x, time, speed);
            }
            double unit = sink.Lines.Count == before + 1 ? double.Parse(sink.Lines.Last().Split("dxUnit=")[1].Replace("na", "0"), CultureInfo.InvariantCulture) : 0;
            Expect(Math.Abs(unit - 12) < .25, $"{fps} fps{(guest ? ", every third frame" : "")}: a step of two units reads as {unit}");
        }
    }

    static void Allocation()
    {
        var level = Blank<Level>();
        At(level, 80, 1);
        void Write(int i)
        {
            var batch = new C.DirtySources();
            batch.Add(false, i % 2 == 0);
            using (batch.Take()) C.RecordState(122);
            C.RecordMove(1, "MOBMOVE|бег\n");
            // Allocation probe only. All latency assertions above start at Hook_Mob_onDie.
            C.RememberDeath(level, i, Gen, 1);
            C.RecordDeath(C.TakeDeath(i, Gen), 2);
            C.StatesApplied.Add(); C.StaleDrops.Add(); C.Replicas.Set(i);
            C.SampleMotion(4, i, i, 1);
            C.Frame(level);
        }
        for (int i = 1; i < 1000; i++) Write(i);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1000; i < 21000; i++) Write(i);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(bytes == 0, $"MOB writer allocations={bytes}");
        Console.WriteLine("PASS MOB writers updates=20000 bytes=0");
    }

    public static void Run(bool text)
    {
        Expect(MobWireBinary.UseBinaryWire, $"v4 mandatory, legacy text override={text} pid={Environment.ProcessId}");
        CheckHooks();
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        Stub(typeof(NetNode), "HasAnyConnection", nameof(Connected));
        Stub(typeof(NetNode), "SendLineSafe", nameof(Send));
        Stub(typeof(dc.libs.Process), "get_ftime", nameof(Clock));
        Hooks.Patch(AccessTools.Method(typeof(C), "Frame"),
            transpiler: new HarmonyMethod(typeof(MobCounterChecks), nameof(WallClock)));
        Stub(typeof(dc.Entity), "get_dx", nameof(Velocity));
        foreach (string field in new[] { "dir", "maxLife", "life", "destroyed", "onDieDone" })
            Stub(typeof(dc.Entity), "get_" + field, nameof(Skip));
        Stub(typeof(Level), "get_entities", nameof(Skip));
        Stub(typeof(MS), "ComputeLevelIdentityToken", nameof(Identity));
        Stub(typeof(MS), "ShouldAcceptRebuildCandidateLocked", nameof(Yes));
        Stub(typeof(MS), "IsMobClientVisibleForSync", nameof(Yes));
        foreach (string method in new[] { "GetSyncX", "GetSyncY", "TryGetHostBossPhaseSuccessor",
            "RemoveTrackedMobLocked", "IsMobOnScreenForSync" }) Stub(typeof(MS), method, nameof(Skip));
        foreach (string method in new[] { "BuildMobStateTypeSignature", "BuildHostMobStatePayload", "GetLevelTraceIdSafe" })
            Stub(typeof(MS), method, nameof(Empty));
        foreach (string method in new[] { "GetWorldX", "GetWorldY" })
            Hooks.Patch(AccessTools.Method(typeof(MS), method, [typeof(Mob)]),
                prefix: new HarmonyMethod(typeof(MobCounterChecks), nameof(World)));
        Stub(typeof(BossSyncHelpers), "IsBossMob", nameof(Boss));
        Stub(typeof(MS), "GetCurrentFrame", nameof(Clock));
        Stub(typeof(MS), "GetHostMobSyncPriority", nameof(Priority));
        Stub(typeof(MS), "TryGetMobSyncId", nameof(Identify));
        Stub(typeof(MS), "IsSyncMob", nameof(Yes));
        Stub(typeof(MS), "get_MobSyncActive", nameof(Yes));
        Stub(typeof(DeadCellsMultiplayerMod.Tools.RuntimeHitchWatch), "GetElapsedMilliseconds", nameof(Skip));
        Stub(AccessTools.Inner(typeof(MS), "ClientMobDraw"), "Accept", nameof(Skip));
        Stub(typeof(MS), "TryBuildHostMobDeltaSnapshot", nameof(Build));
        Stub(typeof(MS), "BuildMobAffectPresencePayload", nameof(Affect));
        foreach (string method in new[] { "ResolveMobBySyncIdLocked", "ResolveTrackedMobBySyncIdLocked", "ResolveTrackedMobForIncomingStateLocked" })
            Stub(typeof(MS), method, nameof(Resolve));
        foreach (string method in new[] { "PruneInvalidTrackedMobsLocked", "ApplyAuthoritativeLifeState", "ApplyAuthoritativeAffectState",
            "RunClientIncomingFrameConsume", "FlushPendingClientAuthoritativeDeaths", "ShouldForceClientMobPositionSnap" })
            Stub(typeof(MS), method, nameof(Skip));
        Set(typeof(MS), "s_levelIdentityToken", Gen);
        Set(typeof(MS), "s_levelIdentityReady", true);
        Set(typeof(MS), "currentLevel", Blank<dc.pr.Level>());
        Actors.AddRange([Blank<Mob>(), Blank<Mob>(), Blank<Mob>()]);
        var host = Node(NetRole.Host);
        Host(host);
        Deaths(host);
        Guest(Node(NetRole.Client));
        Actors.AddRange([Blank<Mob>(), Blank<Mob>()]);
        Ftime(Node(NetRole.Host));
        Allocation();
        Check(Failures.Count == 0, string.Join(" / ", Failures));
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $fixture.GetType('MobCounterChecks',$true)::Run($textMode)
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
}
Write-Output 'MOB-COUNTERS PASS'
