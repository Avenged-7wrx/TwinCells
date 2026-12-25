// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.en;
using dc.en.mob;
using dc.hl.types;
using dc.libs.heaps.slib;
using dc.tool.skill;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using Hashlink.Proxy.Objects;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using TwinCells.Diagnostics;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Trace = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncTrace;

// No VM or socket. Keep replay, cue dispatch, execute hooks, timing, position reads/writes,
// deferred logging and the presentation decision real. Replace only the surrounding endpoints.
public static class AttackTellChecks
{
    static readonly Harmony Hooks = new("TwinCells.Offline.AttackTells");
    static readonly object Gate = AccessTools.Field(typeof(MS), "Sync").GetValue(null)!;
    static readonly MS Receiver = Blank<MS>();
    static readonly Mob Archer = Blank<Archer>();
    static readonly OldMobSkill Old = Blank<OldMobSkill>();
    static readonly OldSkill Plain = Blank<OldSkill>(); // not an attack of a mob: a jump, a flight
    static readonly MobSkill Modern = Blank<MobSkill>();
    static readonly dc.pr.Level Level = Blank<dc.pr.Level>();
    static readonly dc.Fx Fx = Blank<dc.Fx>();
    static readonly dc.String Name = Blank<dc.String>(), Group = Blank<dc.String>();
    static readonly HSprite Sprite = Blank<HSprite>();
    static readonly ArrayObj Entities = Blank<ArrayObj>();
    static readonly Bullet Bullet = Blank<Bullet>();
    static readonly List<string> Lines = new();
    static readonly Action<Mob,NetNode.MobAttack> Replay =
        AccessTools.Method(typeof(MS),"ReplayReceivedAttack").CreateDelegate<Action<Mob,NetNode.MobAttack>>();
    static readonly Action<Hook_OldMobSkill.orig_execute,OldMobSkill,double?> FireOld =
        AccessTools.Method(typeof(MS),"Hook_OldMobSkill_execute").CreateDelegate<Action<Hook_OldMobSkill.orig_execute,OldMobSkill,double?>>(Receiver);
    static readonly Action<Hook_MobSkill.orig_execute,MobSkill,double?> FireNew =
        AccessTools.Method(typeof(MS),"Hook_MobSkill_execute").CreateDelegate<Action<Hook_MobSkill.orig_execute,MobSkill,double?>>(Receiver);
    static readonly Action<Hook_OldSkill.orig_execute,OldSkill,double?> FirePlain =
        AccessTools.Method(typeof(MS),"Hook_OldSkill_execute").CreateDelegate<Action<Hook_OldSkill.orig_execute,OldSkill,double?>>(Receiver);
    static readonly Func<Hook_OldMobSkill.orig_prepareOnOwnerTarget,OldMobSkill,bool?,int?,bool> FirePrepare =
        AccessTools.Method(typeof(MS),"Hook_OldMobSkill_prepareOnOwnerTarget")
            .CreateDelegate<Func<Hook_OldMobSkill.orig_prepareOnOwnerTarget,OldMobSkill,bool?,int?,bool>>(Receiver);
    static readonly Action<Hook_Mob.orig_queueAttack,Mob,OldMobSkill,bool,int?> FireQueue =
        AccessTools.Method(typeof(MS),"Hook_Mob_queueAttack")
            .CreateDelegate<Action<Hook_Mob.orig_queueAttack,Mob,OldMobSkill,bool,int?>>(Receiver);
    static readonly List<string> Wire = new();

    static int checks, failed, tells, targets, wakes, executes, prepares, locked, scans, count, cx, cy;
    static double xr, yr, frame, bulletX, bulletY, tellX, tellY;
    static string skill = "shoot", animation = "idle";
    static bool culled, charging, visible = true, throws, foreign, reject, native, instant, plain;
    static string? winding, queued;
    static Action? callback; // dynOnExecute of the skill that runs next
    static Mob actor = Archer;
    static NetNode.MobEventUpdate wire;
    const int Gen = 773, Id = 37;
    const double HostX = 247.25, HostY = 192.5, OffsetX = 12, OffsetY = -17;

    static T Blank<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
    }
    static void Stub(Type t, string member, string replacement) =>
        Hooks.Patch(AccessTools.Method(t, member) ?? throw new MissingMethodException(t.Name, member),
            prefix: new HarmonyMethod(typeof(AttackTellChecks), replacement));
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Positive(ref int __result) { __result = 1; return false; }
    static bool GetLevel(ref dc.pr.Level __result) { __result = Level; return false; }
    static bool GetFx(ref dc.Fx __result) { __result = Fx; return false; }
    static bool Time(ref double __result) { __result = frame; return false; }
    static bool Identity(ref int __0, ref bool __result) { __0 = Gen; __result = true; return false; }
    static bool SyncId(ref int __1, ref bool __result) { __1 = Id; __result = true; return false; }
    static bool MobType(Mob __0, ref string __result) { __result = __0.GetType().Name; return false; }
    static bool Boss(Mob __0, ref bool __result) { __result = __0 is dc.en.mob.boss.Behemoth; return false; }
    static bool Culled(ref bool __result) { __result = culled; return false; }
    static bool Visible(ref bool __result) { __result = visible; return false; }
    static bool Busy(ref bool __result) { __result = charging; return false; }
    static bool GetSprite(ref HSprite __result) { __result = Sprite; return false; }
    static bool GetGroup(ref dc.String __result) { __result = Group; return false; }
    static bool GetId(ref dc.String __result) { __result = Name; return false; }
    static bool Text(object __instance, ref string __result)
    {
        __result = ReferenceEquals(__instance, Group) ? animation : skill;
        return false;
    }
    static bool Pointer(object __instance, ref nint __result) { __result = RuntimeHelpers.GetHashCode(__instance); return false; }
    static bool Owner(ref dc.Entity __result) { __result = actor; return false; }
    static bool Bound(ref Mob __result) { __result = actor; return false; }
    static bool Parent(ref dc.Entity __result) { __result = foreign ? Blank<Mob>() : actor; return false; }
    static bool GetArray(ref ArrayObj __result) { scans++; __result = Entities; return false; }
    static bool Length(ref int __result) { __result = count; return false; }
    static bool At(ref object __result) { __result = Bullet; return false; }
    static bool GetOld(ref OldSkill __result) { __result = plain ? Plain : Old; return false; }
    static bool GetModern(ref Skill __result) { __result = Modern; return false; }
    static bool Target() { targets++; return false; }
    static bool Wake() { wakes++; return false; }
    static bool Prepare(ref bool __result) { __result = Prepared(); return false; }
    static bool Prepared()
    {
        prepares++;
        if (!native || reject) return !reject;
        // OldSkill.isReady refuses a skill that is still charging. A zero charge executes inside prepare.
        if (winding == skill) return false;
        winding = skill;
        if (instant) ExecuteOld();
        return true;
    }
    static bool Aim(OldMobSkill __instance, bool? __0, int? __1, ref bool __result)
    {
        __result = FirePrepare((_,_,_) => Prepared(), __instance, __0, __1);
        return false;
    }
    static bool Queue() { queued = skill; return false; }
    static bool Winding(ref string __1, ref bool __result) { __1 = winding ?? ""; __result = winding != null; return false; }
    static bool Queued(ref string __1, ref bool __result) { __1 = queued ?? ""; __result = queued != null; return false; }
    static bool ExecuteOld() { FireOld((_,_) => Spawn(), Old, null); return false; }
    static bool ExecuteNew() { FireNew((_,_) => Spawn(), Modern, null); return false; }
    static bool CaptureWire(IReadOnlyList<NetNode.MobEventUpdate> __0)
    {
        wire = __0.Single();
        Wire.Add(Uri.UnescapeDataString(wire.Events.Single().Split('|')[1]));
        return false;
    }
    static bool Arrival(double __0, double __1, double __2, int __3)
    {
        if (__2 > 0 && __2 < 1 && __3 == 0xE94116) tells++;
        tellX = __0; tellY = __1;
        return false;
    }

    static int Cell(double px) => (int)Math.Floor(px / 24);
    static double Fraction(double px) => px / 24 - Cell(px);
    static bool CX(dc.Entity __instance, ref int __result) { __result = __instance is Bullet ? Cell(bulletX) : cx; return false; }
    static bool CY(dc.Entity __instance, ref int __result) { __result = __instance is Bullet ? Cell(bulletY) : cy; return false; }
    static bool XR(dc.Entity __instance, ref double __result) { __result = __instance is Bullet ? Fraction(bulletX) : xr; return false; }
    static bool YR(dc.Entity __instance, ref double __result) { __result = __instance is Bullet ? Fraction(bulletY) : yr; return false; }
    static bool SetCX(int __0) { cx = __0; return false; }
    static bool SetCY(int __0) { cy = __0; return false; }
    static bool SetXR(double __0) { xr = __0; return false; }
    static bool SetYR(double __0) { yr = __0; return false; }
    static void Place(double x, double y) => (cx,cy,xr,yr) = (Cell(x),Cell(y),Fraction(x),Fraction(y));
    static void Spawn()
    {
        executes++;
        winding = null; // native execute resets the charge before the skill callback
        if (callback is { } run)
        {
            var (own, zero) = (skill, instant);
            callback = null;
            run();
            (skill, instant) = (own, zero);
        }
        bulletX = (cx + xr) * 24 + OffsetX;
        bulletY = (cy + yr) * 24 + OffsetY;
        if (throws) throw new InvalidOperationException("fixture native failure");
        count++;
    }

    sealed class Capture : ILogEventSink
    {
        public void Emit(LogEvent e)
        {
            if (Monitor.IsEntered(Gate)) locked++;
            Lines.Add(e.RenderMessage(CultureInfo.InvariantCulture));
        }
    }

    static void Install()
    {
        var ms = typeof(MS);
        var entity = typeof(dc.Entity);
        Stub(entity, "get__level", nameof(GetLevel));
        Stub(typeof(dc.pr.Level), "get_fx", nameof(GetFx));
        Stub(typeof(dc.pr.Level), "get_entities", nameof(GetArray));
        Stub(typeof(dc.libs.Process), "get_ftime", nameof(Time));
        Stub(typeof(ArrayBase), "get_length", nameof(Length));
        Stub(typeof(ArrayObj), "getDyn", nameof(At));
        Stub(entity, "get_parent", nameof(Parent));
        Stub(entity, "get_cx", nameof(CX)); Stub(entity, "get_cy", nameof(CY));
        Stub(entity, "get_xr", nameof(XR)); Stub(entity, "get_yr", nameof(YR));
        Stub(entity, "set_cx", nameof(SetCX)); Stub(entity, "set_cy", nameof(SetCY));
        Stub(entity, "set_xr", nameof(SetXR)); Stub(entity, "set_yr", nameof(SetYR));
        Stub(entity, "get_life", nameof(Positive)); Stub(entity, "get_dir", nameof(Positive));
        Stub(entity, "get_destroyed", nameof(Skip)); Stub(entity, "get_onDieDone", nameof(Skip));
        Stub(entity, "get_visible", nameof(Visible)); Stub(entity, "get_isOnScreen", nameof(Visible));
        Stub(entity, "get_spr", nameof(GetSprite));
        Stub(typeof(HSprite), "get_groupName", nameof(GetGroup));
        Stub(typeof(dc.Fx), "teleportArrival", nameof(Arrival));
        Stub(typeof(HaxeProxy.Runtime.HaxeProxyBase), "get_HashlinkPointer", nameof(Pointer));
        Hooks.Patch(AccessTools.Method(typeof(HaxeProxy.Runtime.HaxeProxyBase), "ToString", Type.EmptyTypes),
            new HarmonyMethod(typeof(AttackTellChecks), nameof(Text)));
        Stub(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(GetId));
        Stub(typeof(Mob), "getOldSkill", nameof(GetOld));
        Stub(typeof(Mob), "hasOldSkill", nameof(Yes));
        Stub(typeof(Mob), "getSkill", nameof(GetModern));
        foreach (var t in new[] {typeof(OldSkill),typeof(Skill)})
        {
            Stub(t, "get_owner", nameof(Owner));
            Stub(t, "get_id", nameof(GetId));
        }
        Stub(typeof(Mob), "queueAttack", nameof(Queue));
        Stub(ms, "TryGetChargingOldSkillId", nameof(Winding));
        Stub(ms, "TryGetQueuedOldSkillId", nameof(Queued));
        Stub(typeof(OldMobSkill), "prepareOnOwnerTarget", nameof(Aim));
        Stub(typeof(OldSkill), "prepare", nameof(Prepare));
        Stub(typeof(OldMobSkill), "execute", nameof(ExecuteOld));
        Stub(typeof(MobSkill), "prepare", nameof(Prepare));
        Stub(typeof(MobSkill), "execute", nameof(ExecuteNew));
        Stub(typeof(BossSyncHelpers), "IsBossMob", nameof(Boss));
        Stub(ms, "HasLocalQueuedOrChargingSkill", nameof(Busy));
        Stub(ms, "IsMobCulledLocally", nameof(Culled));
        Stub(ms, "TryGetCurrentLevelIdentityToken", nameof(Identity));
        Stub(ms, "TryGetMobSyncId", nameof(SyncId));
        Stub(ms, "IsSyncMob", nameof(Yes));
        Stub(ms, "ResolveTrackedMobForIncomingAttackLocked", nameof(Bound));
        Stub(ms, "WaitingForPublishedOwner", nameof(Skip));
        Stub(ms, "BirthIsDead", nameof(Skip));
        Stub(ms, "BuildMobStateTypeSignature", nameof(MobType));
        Stub(ms, "TrySetClientMobAttackTarget", nameof(Target));
        Stub(ms, "TryWakeMobForForcedSimulation", nameof(Wake));
        Stub(ms, "TryResolveClientExecuteTargetEntity", nameof(Yes));
        foreach (var name in new[] {"TryGetChargingNewSkillId","TryInvokeOldSkillChargeComplete",
            "TryUnlockClientMobAiAuthority","GetMobAnimManager","ResolveMobAttackTargetEntity","ResolveHostTargetUserId","EnsureMobTracked",
            "EnqueueHostMobDirtyLocked","ClearDrawOffset","MarkClientBossSkillCallbackLease"})
            Stub(ms, name, nameof(Skip));
        Stub(typeof(NetNode), "SendMobEvents", nameof(CaptureWire));
        AccessTools.Field(ms, "currentLevel").SetValue(null, Level);
        AccessTools.Field(ms, "s_levelIdentityToken").SetValue(null, Gen);
        ((Dictionary<Mob,int>)AccessTools.Field(ms, "MobToId").GetValue(null)!)[Archer] = Id;
    }

    static void Seat(NetRole role)
    {
        var node = Blank<NetNode>();
        void Set(string field, object value) => AccessTools.Field(typeof(NetNode), field).SetValue(node, value);
        Set("_role", role); Set("_sync", new object()); Set("ID", role == NetRole.Host ? 1 : 2);
        Set("_useSteamTransport", true); Set("_cts", new CancellationTokenSource());
        AccessTools.Property(typeof(LobbySession), "NetRef").SetValue(null, node);
    }
    static void Cue(string name, double x = HostX, double y = HostY)
    {
        skill = name[(name.IndexOf(':') + 1)..];
        Replay(actor, new NetNode.MobAttack(Id, name, false, null, x, y, 1, 1, type:actor.GetType().Name, generation:Gen));
    }

    static double Gap(double x = HostX, double y = HostY) =>
        Math.Sqrt(Math.Pow(bulletX - OffsetX - x, 2) + Math.Pow(bulletY - OffsetY - y, 2));

    static void Origins()
    {
        actor = Archer;
        foreach (int j in new[]{20,40,80})
        {
            // Fixed catch-up target. A moving host has advanced 240/90 px/s since the last pose.
            frame = 100 + j * .06;
            Place(HostX - .24*j, HostY + .09*j);
            var prior = (cx,cy,xr,yr);
            int before = executes;
            Cue("@oldcc:shoot");
            double error = Gap();
            Check(executes == before + 1 && error <= 3,
                FormattableString.Invariant($"J={j}ms before={Math.Sqrt(.24*.24+.09*.09)*j:F2}px spawnGap={error:F3}px target<=3px"));
            Check(prior == (cx,cy,xr,yr), "actor cell and subpixel pose restored");
        }
        Cue("@newexec:shoot");
        Check(Gap() <= 3, "new skill uses event origin");
        Cue("@oldprep:shoot");
        frame += 12;
        ExecuteOld();
        Check(Gap() <= 3, "prepared skill fired by native update uses the last matching cue");
        ExecuteOld();
        Check(Gap() > 3, "no reuse of the consumed preparation");
        Cue("@oldprep:shoot");
        frame += 1000;
        ExecuteOld();
        Check(Gap() > 3, "stale preparation expires");
        Cue("@oldprep:shoot");
        Seat(NetRole.Client);
        ExecuteOld();
        Check(Gap() > 3, "session cut invalidates a prepared shot");
        reject = true;
        Cue("@oldprep:shoot");
        reject = false;
        ExecuteOld();
        Check(Gap() > 3, "rejected preparation cannot steer a later shot");
        var backing = Blank<HashlinkObject>();
        var field = AccessTools.Field(typeof(HaxeProxy.Runtime.HaxeProxyBase), "<HashlinkObj>k__BackingField");
        var alias = Blank<OldMobSkill>();
        field.SetValue(Old, backing);
        field.SetValue(alias, backing);
        Cue("@oldprep:shoot");
        FireOld((_,_) => Spawn(), alias, null);
        Check(Gap() <= 3, "automatic shot survives a new proxy on the same backing");
        field.SetValue(alias, Blank<HashlinkObject>());
        Cue("@oldprep:shoot");
        FireOld((_,_) => Spawn(), alias, null);
        Check(Gap() > 3, "other skill object does not inherit the cue");
        frame += 100; // the shots above are too old to answer the completions below
        Cue("@oldcc:slash");
        Check(Gap() > 3, "melee keeps native origin");
        Cue("@oldcc:shoot", double.NaN, HostY);
        Check(Gap() > 3 && double.IsFinite(bulletX), "invalid coordinates do not enter the actor");
        Cue("@oldcc:shoot", 100000, HostY);
        Check(Gap() > 3 && bulletX < 500, "implausible displacement ignored");
        Place(HostX + 1, HostY);
        Cue("@oldcc:shoot");
        Check(Math.Abs(Gap() - 1) < .001, "sub-threshold jitter left alone");
        Place(HostX - 20, HostY);
        var original = (cx,cy,xr,yr);
        throws = true;
        Cue("@newexec:shoot");
        throws = false;
        Check(original == (cx,cy,xr,yr) && Gap() <= 3, "native throw restores exact actor pose");
        actor = Blank<dc.en.mob.boss.Behemoth>();
        Cue("@newexec:shoot");
        Check(Gap() > 3, "boss timeline retains native origin");
        actor = Blank<dc.en.mob.boss.giant.Hand>();
        Cue("@oldcc:shoot");
        Check(Gap() > 3, "encounter part retains native origin");
        Check(scans == 0 && !Lines.Any(l => l.Contains("[MobSync] SHOT")), "trace off never visits entities");
        var probe = typeof(Trace).GetMethod("BeforeExecute", BindingFlags.Static | BindingFlags.NonPublic)
            ?.CreateDelegate<Func<Mob,int>>();
        int samples = 0;
        if (probe != null) probe(actor);
        long start = GC.GetAllocatedBytesForCurrentThread();
        if (probe != null)
            for (int i = 0; i < 10000; i++) samples += probe(actor);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(samples == -10000 && bytes == 0 && scans == 0, $"disabled probe bytes={bytes} scans={scans}");
    }

    static void Update() // Boot.update, before the network consume: the local charge ends first
    {
        frame += 12;
        if (winding == null) return;
        skill = winding;
        if (plain) FirePlain((_,_) => Spawn(), Plain, null);
        else ExecuteOld();
    }
    static void Dequeue() // Mob.fixedUpdate: the charge locks the AI, and the slot is emptied before the skill starts
    {
        frame++;
        if (queued == null || winding != null) return;
        skill = queued;
        queued = null;
        Old.prepareOnOwnerTarget(true, null);
    }
    static void Start(string name, bool zero = false) // OldMobSkill.prepare from the callback of another skill
    {
        (skill, instant) = (name, zero);
        Prepared();
    }
    static void Enqueue(string name)
    {
        skill = name;
        FireQueue((_,_,_,_) => queued = skill, actor, Old, false, null);
    }

    // The order in which the host puts the cues of one attack on the wire. Strokes replays the same orders.
    static void HostCues()
    {
        void Case(string expected, string detail, Action script)
        {
            actor = Blank<Archer>();
            winding = queued = null;
            callback = null;
            frame += 1000;
            Wire.Clear();
            script();
            instant = false;
            var sent = string.Join(" ", Wire);
            Check(sent == expected, $"host cues, {detail} ({sent})");
        }
        void Aimed(string name, bool zero = false) { (skill, instant) = (name, zero); Old.prepareOnOwnerTarget(null, null); }
        native = true;
        Seat(NetRole.Host);
        Case("@oldprep:shoot @oldcc:shoot", "wind-up", () => { Aimed("shoot"); Update(); });
        Case("chain @oldprep:chain chain @oldcc:chain @oldprep:chain @oldcc:chain", "a skill queues itself again", () =>
        {
            Enqueue("chain"); Dequeue();
            callback = () => Enqueue("chain");
            Update(); Dequeue(); Update();
        });
        Case("@oldprep:dodge", "no charge", () => Aimed("dodge", zero: true));
        Case("jumpBack @oldprep:jumpBack", "queued, no charge", () => { Enqueue("jumpBack"); instant = true; Dequeue(); });
        Case("@oldprep:dashBehind @oldcc:thrust1", "a skill without a charge starts another one directly", () =>
        {
            callback = () => Start("thrust1");
            Aimed("dashBehind", zero: true);
            instant = false;
            Update();
        });
        Case("@oldcc:burst", "started directly, no charge", () => Start("burst", zero: true));
        Seat(NetRole.Client);
        native = false;
    }

    // One host attack must run once here, whichever side finishes the wind-up first.
    static void Strokes()
    {
        var owners = (Dictionary<int,Mob>)AccessTools.Field(typeof(MS), "IdToMob").GetValue(null)!;
        var starts = (Dictionary<Mob,double>)AccessTools.Field(typeof(MS), "clientNetworkAttackStartFrame").GetValue(null)!;
        void Case(int expected, string detail, Action script, Mob? self = null)
        {
            actor = self ?? Blank<Archer>();
            owners.Clear();
            winding = queued = null;
            callback = null;
            instant = plain = false;
            frame += 1000;
            int before = executes;
            script();
            instant = false;
            Update();
            Dequeue(); // whatever is still in the native queue starts as soon as the AI is free
            Update();
            Check(executes - before == expected, $"{detail} (executes={executes - before} expected={expected})");
        }
        native = true;
        Place(HostX, HostY);
        Case(1, "local wind-up ends before @oldcc", () =>
        {
            Cue("@oldprep:shoot"); Update(); Cue("@oldcc:shoot");
            Check(starts.TryGetValue(actor, out var start) && start == frame, "duplicate completion keeps the attack window open");
        });
        Case(1, "@oldcc before the local wind-up ends", () => { Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot"); });
        Case(1, "completion without any wind-up", () => Cue("@oldcc:shoot"));
        Case(2, "two attacks, both finished locally first", () =>
        {
            for (int i = 0; i < 2; i++) { Cue("@oldprep:shoot"); Update(); Cue("@oldcc:shoot"); }
        });
        Case(2, "two attacks, the second completed by the host", () =>
        {
            Cue("@oldprep:shoot"); Update(); Cue("@oldcc:shoot");
            Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });
        Case(2, "second attack without a prepare cue", () =>
        {
            Cue("@oldprep:shoot"); Update(); Cue("@oldcc:shoot"); frame += 6; Cue("@oldcc:shoot");
        });
        Case(2, "host interrupted the first attack", () =>
        {
            Cue("@oldprep:shoot"); Update(); frame += 6; Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });
        Case(2, "host interrupted the first attack and queued the next", () =>
        {
            Cue("@oldprep:shoot"); Update(); Cue("shoot"); frame += 4; Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });
        Case(1, "guest interrupted the wind-up", () => { Cue("@oldprep:shoot"); winding = null; Cue("@oldcc:shoot"); });
        Case(1, "local run answers for 60F", () => { Cue("@oldprep:shoot"); Update(); frame += 60; Cue("@oldcc:shoot"); });
        Case(2, "local run expired at 61F", () => { Cue("@oldprep:shoot"); Update(); frame += 61; Cue("@oldcc:shoot"); });
        Case(2, "level clock restarted", () => { Cue("@oldprep:shoot"); Update(); frame -= 40; Cue("@oldcc:shoot"); });

        // The guest can dequeue by itself, or keep an entry that @oldprep has overtaken.
        Case(1, "queue and prepare in one frame", () =>
        {
            Cue("shoot"); Cue("@oldprep:shoot"); Update(); Cue("@oldcc:shoot");
        });
        Case(1, "queue and prepare in one frame, completed by the host", () =>
        {
            Cue("shoot"); Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });
        Case(1, "queue and prepare in one frame, queue expired", () =>
        {
            Cue("shoot"); Cue("@oldprep:shoot"); queued = null; Update(); Cue("@oldcc:shoot");
        });
        Case(1, "guest dequeued by itself before the prepare cue", () =>
        {
            Cue("shoot"); Dequeue(); Cue("@oldprep:shoot"); Update(); Cue("@oldcc:shoot");
        });
        Case(1, "guest finished the queued attack before the prepare cue", () =>
        {
            Cue("shoot"); Dequeue(); Update(); Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });
        Case(1, "late prepare cue of an attack that the guest finished early", () =>
        {
            Cue("shoot"); Dequeue(); Update(); frame += 55; Cue("@oldprep:shoot"); frame += 20; Cue("@oldcc:shoot");
        });
        Case(2, "the attack after one that the guest finished early", () =>
        {
            Cue("shoot"); Dequeue(); Update(); Cue("@oldprep:shoot"); Cue("@oldcc:shoot");
            Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });
        Case(1, "host repeats the queue cue of an attack that the guest finished early", () =>
        {
            Cue("shoot"); Dequeue(); Update(); Cue("shoot"); Dequeue(); Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });
        Case(2, "early finish expired", () =>
        {
            Cue("shoot"); Dequeue(); Update(); frame += 61; Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });

        // The host sends a chained cue from inside execute, so it precedes the completion of the skill that started it.
        Case(2, "chained cue before the first completion", () =>
        {
            Cue("@oldprep:shoot"); Update(); Cue("axe"); Cue("@oldcc:shoot");
            Dequeue(); Cue("@oldprep:axe"); Update(); Cue("@oldcc:axe");
        });
        Case(2, "a skill queues itself again", () =>
        {
            Cue("@oldprep:chain"); Update(); Cue("chain"); Cue("@oldcc:chain");
            Cue("@oldprep:chain"); Update(); Cue("@oldcc:chain");
        });
        Case(2, "a skill queues itself again, guest dequeues", () =>
        {
            Cue("@oldprep:chain"); Update(); Cue("chain"); Cue("@oldcc:chain");
            Dequeue(); Update(); Cue("@oldprep:chain"); Cue("@oldcc:chain");
        });
        Case(2, "a skill queues itself again, host first", () =>
        {
            Cue("@oldprep:chain"); frame += 4; Cue("chain"); Cue("@oldcc:chain");
            Dequeue(); Update(); Cue("@oldprep:chain"); Cue("@oldcc:chain");
        });
        Case(2, "a skill queues itself again, local run between the two cues", () =>
        {
            Cue("@oldprep:chain"); Cue("chain"); Update(); Cue("@oldcc:chain");
            Cue("@oldprep:chain"); Update(); Cue("@oldcc:chain");
        });
        Case(4, "four strokes of a self-queued skill with an old queue entry", () =>
        {
            Cue("chain"); Cue("@oldprep:chain");
            for (int i = 0; i < 3; i++) { Update(); Cue("chain"); Cue("@oldcc:chain"); Dequeue(); Cue("@oldprep:chain"); }
            Update(); Cue("@oldcc:chain");
        });

        // A callback can start a skill directly. The host sends nothing for that start, only @oldcc at its end.
        Case(2, "skill started by a replayed callback", () =>
        {
            callback = () => Start("thrust1");
            instant = true; Cue("@oldprep:dashBehind"); instant = false;
            Update(); Cue("@oldcc:thrust1");
        });
        Case(2, "skill started by a replayed callback, completed by the host", () =>
        {
            callback = () => Start("thrust1");
            instant = true; Cue("@oldprep:dashBehind"); instant = false;
            frame += 4; Cue("@oldcc:thrust1");
        });
        Case(4, "two such attacks in a row", () =>
        {
            for (int i = 0; i < 2; i++)
            {
                callback = () => Start("thrust1");
                instant = true; Cue("@oldprep:dashBehind"); instant = false;
                Update(); Cue("@oldcc:thrust1");
            }
        });
        Case(2, "local run without a cue does not hide the next wind-up", () =>
        {
            Start("shoot"); Update(); Cue("@oldprep:shoot"); frame += 4; Cue("@oldcc:shoot");
        });
        Case(2, "local run without a cue expires", () => { Start("shoot"); Update(); frame += 61; Cue("@oldcc:shoot"); });

        Case(2, "prepare cue of a culled replica", () =>
        {
            Cue("@oldprep:shoot"); Update();
            culled = true; Cue("@oldprep:shoot"); culled = false;
            Cue("@oldcc:shoot");
        });
        Case(2, "mob replaced under the same id", () =>
        {
            owners[Id] = actor;
            Cue("@oldprep:shoot"); Update();
            owners[Id] = actor = Blank<Archer>();
            Cue("@oldcc:shoot");
        });
        Case(1, "skill names the mob through another proxy", () =>
        {
            var tracked = owners[Id] = actor;
            Cue("@oldprep:shoot");
            actor = Blank<Archer>();
            Update();
            actor = tracked;
            Cue("@oldcc:shoot");
        });
        var token = AccessTools.Field(typeof(MS), "s_levelIdentityToken");
        Case(2, "another level generation", () =>
        {
            Cue("@oldprep:shoot"); Update();
            token.SetValue(null, Gen + 1);
            Cue("@oldcc:shoot");
            token.SetValue(null, Gen);
        });

        // The host sends @oldexec for a plain OldSkill only. The guest has nothing to run for it.
        Case(1, "@oldexec runs nothing", () =>
        {
            plain = true;
            Cue("@oldprep:jump"); double opened = frame; Update(); Cue("@oldexec:jump");
            Check(starts.TryGetValue(actor, out var start) && start == opened, "@oldexec does not extend the attack window");
        });
        Case(2, "@newexec has no wind-up cue and is not paired", () =>
        {
            Cue("@oldprep:shoot"); Update(); Cue("@newexec:shoot");
        });
        Case(2, "two new-skill attacks", () => { Cue("@newexec:shoot"); Cue("@newexec:shoot"); });

        void Instant(string name) { instant = true; Cue(name); instant = false; }
        Case(1, "no charge", () => Instant("@oldprep:dodge"));
        Case(2, "no charge, two attacks", () => { Instant("@oldprep:dodge"); frame += 6; Instant("@oldprep:dodge"); });
        Case(1, "no charge, queue and prepare in one frame", () => { Cue("jumpBack"); Instant("@oldprep:jumpBack"); instant = true; Dequeue(); });
        Case(1, "no charge, guest dequeued first", () => { Cue("jumpBack"); instant = true; Dequeue(); Cue("@oldprep:jumpBack"); });
        Case(1, "no charge, started directly on the host", () => Instant("@oldcc:burst"));
        Case(2, "no charge, an aimed start does not hide a direct one", () => { Instant("@oldprep:burst"); frame += 6; Instant("@oldcc:burst"); });

        // Only a leased boss may finish the wind-up by itself.
        var boss = Blank<dc.en.mob.boss.Behemoth>();
        Case(1, "boss without a callback lease", () => { Cue("@oldprep:slam"); Update(); Cue("@oldcc:slam"); }, boss);
        ((HashSet<Mob>)AccessTools.Field(typeof(MS), "clientBossSkillCallbackLeaseMobs").GetValue(null)!).Add(boss);
        Case(2, "two boss attacks under a callback lease", () =>
        {
            for (int i = 0; i < 2; i++) { Cue("@oldprep:slam"); Update(); Cue("@oldcc:slam"); }
        }, boss);
        // Dooku and Death also pass true from their own action. Only a leftover queue entry may be refused.
        Case(2, "boss action that passes the same argument as the queue", () =>
        {
            Cue("@oldprep:slam"); Update(); Cue("@oldcc:slam");
            Old.prepareOnOwnerTarget(true, null);
        }, boss);
        owners.Clear();
        native = plain = false;
    }

    static void Tells()
    {
        actor = Blank<Mage360>();
        Place(HostX, HostY);
        var before = (targets,wakes,prepares,executes,cx,cy,xr,yr);
        frame = 2000;
        Cue("aggrTeleport");
        Check(tells == 1 && Math.Abs(tellX-HostX) < .001 && Math.Abs(tellY-HostY) < .001,
            "one native warning at the caster");
        Cue("@oldprep:aggrTeleport");
        frame += 30;
        Cue("@oldcc:aggrTeleport");
        Cue("@oldexec:aggrTeleport");
        Check(tells == 1, "queue, prepare, delayed completion and duplicate cue share a warning");
        frame += 40;
        Cue("@oldprep:aggrTeleport");
        Check(tells == 2, "subsequent wind-up is eligible");
        actor = Blank<Mage360>();
        animation = "aggrTeleport";
        Cue("@oldprep:aggrTeleport");
        animation = "idle";
        frame += 25;
        Cue("@oldcc:aggrTeleport");
        Check(tells == 2, "already playing teleport suppresses the warning and later completion");
        actor = Blank<Mage360>();
        charging = true;
        Cue("@oldprep:aggrTeleport");
        charging = false;
        Check(tells == 2, "no extra warning while a native attack is queued or charging");
        actor = Blank<Mage360>();
        culled = true;
        Cue("@oldprep:aggrTeleport");
        culled = false;
        visible = false;
        Cue("@newexec:Teleport");
        visible = true;
        Check(tells == 2, "culled and invisible actors stay untouched");
        actor = Blank<dc.en.mob.boss.Behemoth>();
        Cue("@oldprep:aggrTeleport");
        actor = Blank<dc.en.mob.boss.giant.Hand>();
        Cue("@oldprep:aggrTeleport");
        Check(tells == 2, "boss and part presentation stay on the host timeline");
        actor = Blank<Mage360>();
        Cue("@newexec:Teleport");
        Cue("@newexec:Teleport");
        Check(tells == 3, "execute-only teleport deduplicated");
        Check(before == (targets,wakes,prepares,executes,cx,cy,xr,yr), "no target, wake, skill, damage path or position change");
        var active = (HashSet<Mob>)AccessTools.Field(typeof(MS),"clientActiveNetworkAttackMobs").GetValue(null)!;
        Check(!active.Contains(actor), "no network attack authority acquired");
        actor = Blank<Mage360>();
        active.Add(actor); // Prior unrelated contact can keep this flag set across a later teleport.
        Cue("@oldprep:aggrTeleport");
        frame += 150;
        Cue("@oldcc:aggrTeleport");
        Check(tells == 4 && active.Contains(actor), "prior attack does not hide a new warning or duplicate it on late completion");
        actor = Blank<Mage360>();
        charging = true; // The replica still finishes the previous shot when the host queues the teleport.
        Cue("aggrTeleport");
        charging = false;
        frame += 4;
        Cue("@oldprep:aggrTeleport");
        frame += 30;
        Cue("@oldcc:aggrTeleport");
        Check(tells == 5, "a cue blocked by another attack leaves the rest of the wind-up its one warning");
        PerfCounters.TryFlush(Lines.Add, "Client", Stopwatch.GetTimestamp() + 6*Stopwatch.Frequency);
        Check(Lines.Any(l => l.Contains("g=MOB_ATTACK ") && l.Contains("culled=1") && l.Contains("teleport=18") &&
            l.Contains("tells=5")), "five-second counters separate skips from warnings");
    }

    static void Retry()
    {
        Trace.LogLevelReset("offline", "", 0);
        actor = Blank<dc.en.mob.boss.Behemoth>();
        var queue = AccessTools.Method(typeof(MS), "QueuePendingClientBossAttack").CreateDelegate<Action<NetNode.MobAttack>>();
        var retry = AccessTools.Method(typeof(MS), "RetryPendingClientBossAttacks").CreateDelegate<Action>();
        ((Dictionary<Mob,int>)AccessTools.Field(typeof(MS), "s_clientEntityIdByBoss").GetValue(null)!)[actor] = 4;
        skill = "shoot";
        int before = executes;
        foreach (int seq in new[]{7,7,6,8})
            queue(new NetNode.MobAttack(Id, "@newexec:shoot", false, null, HostX, HostY, 1, 1,
                type:"Behemoth", generation:Gen, attackSeq:seq));
        frame += 12;
        retry();
        retry();
        var rows = Lines.Where(l => l.StartsWith("[MobSync] ATTACK_CUE ") && l.Contains("type=Behemoth ")).ToArray();
        Check(executes == before + 2 && Gap() > 3, "pending boss dispatch skips duplicates and preserves distinct callbacks");
        Check(rows.Length == 2 && rows[0].Contains("seq=7 ") && rows[0].Contains("ordinal=1 queueF=12 ") &&
            rows[1].Contains("seq=8 ") && rows[1].Contains("ordinal=2 queueF=12 "), "real retry age and same-frame order");
    }

    static void Probe()
    {
        MultiplayerSettingsStorage.DebugMobsSyncTrace = true;
        actor = Archer;
        skill = "shoot";
        frame = 2400;
        Place(HostX, HostY);
        Seat(NetRole.Host);
        ExecuteOld();
        Check(wire.Index == Id && wire.Generation == Gen && wire.Events.Single() == "attack|%40oldcc%3Ashoot|0|0|0|0|0|1|0",
            "host event remains protocol 112");
        var baseline = (bulletX,bulletY);
        Seat(NetRole.Client);
        frame += 3;
        Place(HostX - 24, HostY);
        lock (Gate) Cue("@oldcc:shoot", wire.X, wire.Y);
        Trace.FlushPerformance("client");
        Check(locked == 0, "shot diagnostics drained outside Sync");
        var shots = Lines.Where(l => l.StartsWith("[MobSync] SHOT ")).ToArray();
        Check(shots.Length == 2 && shots[0].Contains("role=host") && shots[1].Contains("role=client") &&
            shots.All(l => l.Contains("type=Archer") && l.Contains("skill=shoot") && l.Contains("utcMs=") &&
                l.Contains("x=259.25") && l.Contains("y=175.5")) && baseline == (bulletX,bulletY),
            "paired host and guest observe actual bullet positions with time and type");
        static double Value(string row, string key) => double.Parse(row.Split(' ').Single(w => w.StartsWith(key + "="))
            .Split('=')[1], CultureInfo.InvariantCulture);
        double Delta(string key) => shots.Length == 2 ? Value(shots[1],key) - Value(shots[0],key) : double.NaN;
        double distance = Math.Sqrt(Math.Pow(Delta("x"),2) + Math.Pow(Delta("y"),2));
        Check(distance <= 3 && double.IsFinite(Delta("utcMs")),
            $"paired trace Archer shoot gapPx={distance} fixtureClockGapMs={Delta("utcMs")}");
        Check(Lines.Any(l => l.StartsWith("[MobSync] ATTACK_CUE ") && l.Contains("role=client") && l.Contains("gapPx=24") &&
            l.Contains("queueF=0") && l.Contains("ordinal=1")), "cue gap, dispatch index and queue age");
        foreign = true;
        ExecuteOld();
        foreign = false;
        Check(Lines.Count(l => l.StartsWith("[MobSync] SHOT ")) == shots.Length, "ignore another actor's projectile");
        for (int i = 0; i < 10; i++) Cue("@oldcc:shoot");
        Trace.LogLevelReset("offline", "", 0);
        Check(Lines.Any(l => l.Contains("SUPPRESSED kind=SHOT ")), "fixed per-kind probe quota");
        Retry();
        foreach (string l in Lines.Where(l => l.Contains("MOB_ATTACK ") || l.StartsWith("[MobSync] SHOT ") ||
            l.StartsWith("[MobSync] ATTACK_CUE ") || l.Contains("SUPPRESSED kind=SHOT "))) Console.WriteLine(l);
    }

    public static void Run()
    {
        Install();
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new Capture()).CreateLogger();
        MultiplayerSettingsStorage.DebugMobsSyncTrace = false;
        Seat(NetRole.Client);
        Origins();
        Tells();
        HostCues();
        Strokes();
        Probe();
        Console.WriteLine($"ATTACK-TELLS checks={checks} passed={checks-failed} failed={failed}");
        if (failed != 0) throw new Exception("Attack presentation regression");
    }
}
