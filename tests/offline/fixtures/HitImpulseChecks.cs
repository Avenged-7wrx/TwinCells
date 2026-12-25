// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using HarmonyLib;
using HaxeProxy.Runtime;
using dc.en;
using dc.tool.atk;
using dc.tool.skill;
using Entity = dc.Entity;
using Hook_Entity = dc.Hook_Entity;
using HSprite = dc.libs.heaps.slib.HSprite;
using Level = dc.pr.Level;
using Type = System.Type;

// The guest's push from his weapon to the host's enemy and back. The two seats, the native order of a strike and the wire come
// from HitVerdictChecks. This file adds what the game does with a velocity (#949, #833, #1093, #1078) and a link with a delay.
// Each seat has its own 60 Hz clock and runs a fixed step per two units of it, as Level.update does (#2386). Every row goes through
// the hooks that the built DLL subscribes, real lines and both frame loops. The rows compile against an older build too.
public static partial class PetDamageChecks
{
    // ================= native motion =================
    // The right wall of a seat, in pixels.
    static readonly Dictionary<Mob, double> walls = new(ReferenceEqualityComparer.Instance);
    static double X(Entity e) => (e.cx + e.xr) * 24;
    static double Y(Entity e) => (e.cy + e.yr) * 24;
    static void Place(Entity e, double x, double y)
    {
        e.cx = (int)Math.Floor(x / 24); e.xr = x / 24 - e.cx;
        e.cy = (int)Math.Floor(y / 24); e.yr = y / 24 - e.cy;
    }
    static bool SetPosCase(Entity __instance, int __0, int __1, double? __2, double? __3)
    {
        __instance.cx = __0; __instance.cy = __1; __instance.xr = __2 ?? .5; __instance.yr = __3 ?? 1;
        return false;
    }
    static bool SetPosPixel(Entity __instance, double __0, double __1) { Place(__instance, __0, __1); return false; }

    static double Resist(Mob m) => Fields<double>.Get(m, "resist") * (AffectsOf(m).Contains(74) ? .25 : 1) *
        (AffectsOf(m).Contains(104) && !m.elite ? .33 : 1);
    static void BumpBody(Entity e, double dx, double dy, bool? ignore)
    {
        var m = (Mob)e;
        bumps.Add((m, dx, dy, ignore));
        if (m.life <= 0 || m.destroyed) return;
        // A rooted enemy moves by a tenth (#833 ops 23 to 42).
        double left = (1 - (ignore == true ? 0 : Resist(m))) * (AffectsOf(m).Contains(15) ? .1 : 1);
        AffectsOf(m).Remove(74);
        m.bdx += dx * left;
        m.bdy += dy * left;
    }
    static readonly List<(Mob Mob, double Dx, double Dy, bool? Ignore)> bumps = new();
    // Entity.bump, through the mod's hook as the VM dispatches it.
    static void Bump(Mob m, double dx, double dy, bool? ignore = null)
    {
        if (Route<Hook_Entity.hook_bump>("Hook_Entity.bump") is { } route) route(BumpBody, m, dx, dy, ignore);
        else BumpBody(m, dx, dy, ignore);
    }
    static bool ProxyBump(Entity __instance, double __0, double __1, bool? __2) { Bump((Mob)__instance, __0, __1, __2); return false; }

    // Affects 104 and 105 with their values. The game keeps one entry per value and asks for the highest.
    static List<(int Id, double Value, double Until)> Thrown(Mob m)
    {
        var list = Fields<List<(int, double, double)>>.Get(m, "thrown");
        if (list == null) Fields<List<(int, double, double)>>.Set(m, list = new(), "thrown");
        return list;
    }
    static void ThrowBody(Mob m, int id, double seconds, Ref<double> value)
    {
        if (id is 104 or 105) Thrown(m).Add((id, value.IsNull ? 0 : value.value, m._level.ftime + seconds * 60));
        AffectsOf(m).Add(id);
    }
    static void Throws(Mob m, int id, double seconds, double value)
    {
        Hook_Mob.orig_setAffectS body = (mob, affect, sec, val, _) => ThrowBody(mob, affect, sec, val);
        if (Route<Hook_Mob.hook_setAffectS>("Hook_Mob.setAffectS") is { } route) route(body, m, id, seconds, Ref<double>.From(ref value), null);
        else body(m, id, seconds, Ref<double>.From(ref value), null);
    }
    // Affect 74 (#834) leaves a quarter of the resistance, until the next bump. BumpBoots and HandHook set it for 0.1 s.
    static void Loosen(Mob m) => SetAffect(m, 74, () => AffectsOf(m).Add(74));
    static void HostGives(Mob m, int id, double seconds, Ref<double> value, bool? ignore)
    {
        gifts.Add((id, value.value, seconds));
        Route<Hook_Mob.hook_setAffectS>("Hook_Mob.setAffectS")!((mob, affect, sec, val, _) => ThrowBody(mob, affect, sec, val), m, id, seconds, value, ignore);
    }
    static readonly List<(int Id, double Value, double Seconds)> gifts = new();
    static IEnumerable<CodeInstruction> RouteGifts(IEnumerable<CodeInstruction> code)
    {
        foreach (var i in code)
        {
            if (i.operand is MethodInfo { Name: "setAffectS" }) { i.opcode = System.Reflection.Emit.OpCodes.Call; i.operand = typeof(PetDamageChecks).GetMethod(nameof(HostGives), Static); }
            yield return i;
        }
    }
    static double Highest(Mob m, int id) => Thrown(m).Where(t => t.Id == id).Select(t => t.Value).DefaultIfEmpty(0).Max();
    static void Wear(Mob m)
    {
        Thrown(m).RemoveAll(t => t.Until <= m._level.ftime);
        foreach (int id in new[] { 104, 105 })
            if (AffectsOf(m).Contains(id) && !Thrown(m).Any(t => t.Id == id)) AffectsOf(m).Remove(id);
    }
    static void Spend(Mob m, int id) { Thrown(m).RemoveAll(t => t.Id == id); AffectsOf(m).Remove(id); }

    // Mob.onTouchWall (#1093).
    static readonly List<(Mob Mob, int Damage)> slams = new();
    static void WallBody(Mob m, int dir)
    {
        if (!AffectsOf(m).Contains(104)) return;
        var a = CreateFromHero(null!, Highest(m, 104));
        Tags(a, 2); a.critMul = 1;
        int before = m.life;
        Hit(a, m);
        if (m.life < before) slams.Add((m, before - m.life));
        m.dx = m.dy = m.bdx = m.bdy = 0;
        Bump(m, -dir * .2, 0);
        Spend(m, 104);
    }
    // Mob.onTouch (#1078) of an enemy with affect 105.
    static void TouchBody(Mob m, Entity other)
    {
        if (!AffectsOf(m).Contains(105) || !(Math.Abs(m.bdx) > .1) || other is not Mob hit || m.bdx * (X(hit) < X(m) ? -1 : 1) <= 0) return;
        int dir = X(hit) < X(m) ? -1 : 1;
        foreach (var target in new[] { hit, m })
        {
            var a = CreateFromHero(null!, Highest(m, 105));
            Tags(a, 2); a.critMul = 1;
            int before = target.life;
            Hit(a, target);
            if (target.life < before) slams.Add((target, before - target.life));
            if (ReferenceEquals(target, hit)) Bump(hit, dir * .4, 0);
        }
        m.dx = m.dy = m.bdx = m.bdy = 0;
        Bump(m, dir * .2, 0);
        Spend(m, 105);
    }
    static void Touch(Mob m, Entity other)
    {
        if (strikeTouch != null) strikeTouch(TouchBody, m, other); else TouchBody(m, other);
    }
    // The kill mask subscribes to the same event later, and Routes keeps one handler per event.
    static Hook_Mob.hook_onTouch? strikeTouch;

    // What the class of an enemy does to itself when it is hit, on both seats. Skull (#21006), Bomber (#8147), Demon (#20023) and
    // Enforcer (#20087) bump themselves after the method of Mob has returned.
    static Action<Mob>? nature;

    // One of an enemy's own skills. The game runs it through the mod's hook.
    static T SkillOf<T>(Mob owner) where T : class
    {
        var skill = Blank<T>();
        typeof(T).GetProperty("owner")!.SetValue(skill, owner);
        if (skill is OldSkill old) { old.chargeF = -1; old.fxAnimStartF = 99; }
        return skill;
    }
    static void Skills(Mob m, params object[] skills)
    {
        var list = Blank<dc.hl.types.ArrayObj>();
        Fields<int>.Set(list, skills.Length, "length");
        Fields<List<object>>.Set(list, skills.ToList(), "items");
        m.oldSkills = list;
    }
    static void Execute(Mob m, Action native) => Ms("Hook_OldMobSkill_execute", (Hook_OldMobSkill.orig_execute)((_, _) => native()), SkillOf<OldMobSkill>(m), null);

    static double Fade(double v, double friction) => Math.Abs(v *= friction) <= .01 ? 0 : v;
    // Entity.updatePositionXY (#949). The ground is where the enemy stands, and a flyer has none.
    static void StepBody(Mob m)
    {
        Wear(m);
        double x = X(m) + (m.dx + m.bdx) * 24, y = Y(m);
        bool wall = walls.TryGetValue(m, out double right) && x > right;
        if (wall) x = right;
        bool gravity = m.hasGravity;
        if (gravity)
        {
            double floor = storey?.Invoke(x, y) ?? terrain?.Invoke(x) ?? Ground;
            if (y < floor || m.dy + m.bdy < 0) m.dy = m.dy + .065;
            y = Math.Min(floor, y + (m.dy + m.bdy) * 24);
            if (y >= floor) m.dy = m.bdy = 0;
        }
        else y += (m.dy + m.bdy) * 24;
        Place(m, x, y);
        if (wall)
        {
            Hook_Mob.orig_onTouchWall body = WallBody;
            if (Route<Hook_Mob.hook_onTouchWall>("Hook_Mob.onTouchWall") is { } route) route(body, m, 1); else body(m, 1);
        }
        m.dx = Fade(m.dx, .3); m.bdx = Fade(m.bdx, .82);
        m.dy = Fade(m.dy, gravity ? .9 : .3); m.bdy = Fade(m.bdy, .94);
        behind?.Invoke(m);
    }
    // What the game does with a velocity at the end of the step, and what the class of the enemy does behind the step of its base class. The mod
    // works between the two.
    static Action<Mob>? behind = null, ofItsClass = null;
    const double Ground = 168;
    static Func<double, double>? terrain; // the ground at a place, if it is not flat
    static Func<double, double, double>? storey; // the next ground below a place, if there are floors above each other

    // ================= two clocks and a link =================
    static double simNow; // ms
    static long SimTicks() => Stopwatch.Frequency + (long)(simNow * Stopwatch.Frequency / 1000);
    static readonly List<(double Due, string Line)> toServer = new(), toClient = new();
    static int serverTaken, clientTaken;
    static double latency;                         // one way, ms
    static Func<string, double> delay = _ => 0;    // more for some lines of the host, ms
    static bool lose;                              // nothing of the guest arrives
    static double guestDelay;                      // the guest's lines take this much longer, ms
    static double tickPhase = 8;                   // the guest's frame starts this much later
    static double hostWalk;                        // the AI's velocity, cells per fixed step
    static bool hostAway;                          // the host plays in another room, so this one stands still
    // Without its AI: stunned, rooted, frozen or petrified.
    static bool Stands(Mob m) => new[] { 8, 15, 23, 46 }.Any(AffectsOf(m).Contains);
    static Action? onHostStep, onGuestStep;        // what the heroes do in front of a fixed step
    static Action<Peer, double>? onFrame = null;   // Entity.preUpdate (#907): what counts in frames instead of steps
    static readonly List<double> trackX = new(), trackY = new(), hostTrack = new();
    static readonly MethodInfo? early = Mod.GetType(ms.Namespace + ".EarlyMoveConsume")!.GetMethods(Any).FirstOrDefault(m => m.Name == "ConsumeEarlyHostMobMoves");

    static bool IsMove(string line) => line.StartsWith("MOBMOVE", StringComparison.Ordinal);
    static void Hand(Peer to, string line)
    {
        if (line.StartsWith("MOBEVENT|", StringComparison.Ordinal)) Combat(to, line);
        else if (to.Host || !Move2Wire.Deliver(to.Net, line, 1, Generation, ticket))
            if (!(bool)Invoke(typeof(NetNode).GetMethod("TryHandleFastPathLine", Inst)!, to.Net, line, to.Host ? 2 : null)!)
                Invoke(typeof(NetNode).GetMethod("HandleLine", Inst)!, to.Net, line, to.Host ? 2 : null, null);
    }
    static List<string> Due(List<(double Due, string Line)> link)
    {
        var due = link.Where(l => l.Due <= simNow).Select(l => l.Line).ToList();
        link.RemoveAll(l => l.Due <= simNow);
        return due;
    }
    static void Tick(Level level, double time, Action step)
    {
        level.ftime += time; level.accu += time;
        while (level.accu >= 2) { step(); level.accu -= 2; }
    }
    static void HostTick(double time)
    {
        Use(world.Host);
        var due = Due(toServer);
        if (!hostAway)
        {
            onFrame?.Invoke(world.Host, time);
            Tick(world.Host.Level, time, () =>
            {
                onHostStep?.Invoke();
                foreach (var m in Seats(world.Host))
                {
                    if (hostWalk != 0 && ReferenceEquals(m, enemy) && !Stands(m)) m.dx = hostWalk;
                    StepBody(m);
                    ofItsClass?.Invoke(m);
                }
                hostTrack.Add(X(enemy));
            });
            foreach (var m in Seats(world.Host)) Ms("ObserveHostMobForDirtyQueue", m);
        }
        foreach (var line in due) Hand(world.Host, line);
        HostFrame();
        Ms("FlushHostPriorityResync", server);
        foreach (var line in world.Host.Sent.Skip(serverTaken).Select(l => l.Trim())) toClient.Add((simNow + latency + delay(line), line));
        serverTaken = world.Host.Sent.Count;
    }
    static void GuestTick(double time)
    {
        Use(world.Client);
        var due = Due(toClient);
        // The reader publishes moves at once. An ordered line in front keeps them for the late pass, as TryConsumeEarlyMobMoves does.
        if (due.All(IsMove))
        {
            foreach (var line in due) Hand(world.Client, line);
            due.Clear();
            early?.Invoke(null, new object[] { guest });
        }
        onFrame?.Invoke(world.Client, time);
        Tick(world.Client.Level, time, () =>
        {
            onGuestStep?.Invoke();
            foreach (var m in Seats(world.Client))
            {
                Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)StepBody, m);
                ofItsClass?.Invoke(m);
            }
            trackX.Add(X(replica)); trackY.Add(Y(replica));
        });
        foreach (var line in due) Hand(world.Client, line);
        Ms("RunClientIncomingFrameConsume", guest);
        Ms("FlushClientDirtyMobQueue", guest);
        foreach (var line in world.Client.Sent.Skip(clientTaken).Select(l => l.Trim()))
            if (!lose) toServer.Add((simNow + latency + guestDelay, line));
        clientTaken = world.Client.Sent.Count;
    }
    static IEnumerable<Mob> Seats(Peer peer) => peer.Entities.OfType<Mob>().Where(m => !m.onDieDone && !m.destroyed);

    static void Link(int rtt, bool elite = false, bool twin = false, bool flyer = false, int hp = 100_000, int hostPhase = 0, Type? type = null)
    {
        Begin(type, elite, hp, twin);
        if (type != null) foreach (var (peer, m) in new[] { (world.Host, enemy), (world.Client, replica) }) peer.Entities[0] = m;
        walls.Clear(); bumps.Clear(); gifts.Clear(); slams.Clear(); recoils.Clear();
        toServer.Clear(); toClient.Clear(); trackX.Clear(); trackY.Clear(); hostTrack.Clear();
        serverTaken = world.Host.Sent.Count; clientTaken = world.Client.Sent.Count;
        latency = rtt / 2.0; delay = _ => 0; hostWalk = guestDelay = 0; hostAway = false; onHostStep = onGuestStep = null; nature = null; behind = ofItsClass = null; terrain = null; storey = null;
        hostTime = guestTime = _ => 1; hostFrames = guestFrames = 0; runEnd = hostAt = simNow; guestAt = simNow + tickPhase;
        Rtt(1000); // real time, far above what a run takes
        guest.MotionClock = server.MotionClock = SimTicks;
        FieldOf(ms.GetNestedType("ClientMobDraw", Any)!, "Clock").SetValue(null, (Func<long>)SimTicks);
        foreach (var peer in new[] { world.Host, world.Client })
        {
            peer.Level.ftime = peer.Host ? 5000 + hostPhase : 731; peer.Level.accu = 0;
            foreach (var m in Seats(peer))
            {
                m.hasGravity = !flyer;
                double x = X(m);
                Place(m, x, Ground);
                m.dx = m.dy = m.bdx = m.bdy = 0;
            }
        }
        Run(12 + rtt / 16); // the first poses are on their way too
        trackX.Clear(); trackY.Clear(); hostTrack.Clear();
        Use(world.Client); Counters();
    }
    // How long the frame with this number takes on a seat, in units of the level clock. 1 is 60 frames per second.
    static Func<int, double> hostTime = _ => 1, guestTime = _ => 1;
    static int hostFrames, guestFrames;
    static double hostAt, guestAt, runEnd;
    static void Run(int ticks, Action? after = null)
    {
        const double Unit = 1000.0 / 60;
        runEnd += ticks * Unit;
        while (true)
        {
            double host = hostAt + hostTime(hostFrames) * Unit, client = guestAt + guestTime(guestFrames) * Unit;
            if (Math.Min(host, client - tickPhase) > runEnd + 1e-6) return;
            if (host <= client)
            {
                simNow = hostAt = host;
                HostTick(hostTime(hostFrames++));
                continue;
            }
            simNow = guestAt = client;
            GuestTick(guestTime(guestFrames++));
            after?.Invoke();
        }
    }
    // One action of the guest's hero in front of the next fixed step.
    static void OnGuest(Action act) => onGuestStep = () => { onGuestStep = null; act(); };
    static void OnHost(Action act) => onHostStep = () => { onHostStep = null; act(); };
    static void GuestHits(double damage, Action<AttackData>? shape = null) => Hit(Swing(damage, shape), replica);

    static string[] Rows(IEnumerable<string> lines, string kind) => Records(lines).Where(r => r.StartsWith(kind + "|", StringComparison.Ordinal)).ToArray();
    static string[] GuestRows => Rows(world.Client.Sent, "hit2");
    static string Push(string row) { var f = row.Split('|'); return f[2] + ":" + f[7] + "," + f[8]; }
    static int PushCount(Mob m)
    {
        Use(world.Client);
        var find = ms.GetNestedType("ClientMobDraw", Any)!.GetMethod("Find", Static)!;
        var draw = find.Invoke(null, new object[] { m });
        return draw == null ? -1 : (int?)draw.GetType().GetField("pushCount", Inst)?.GetValue(draw) ?? -1;
    }
    static double Off => X(replica) - X(enemy);

    // ================= unit =================
    static readonly bool predicts = Environment.GetEnvironmentVariable("TC_MOB_PREDICTION_DISABLE") != "1";
    static double Pixels(double v) => (double)Ms("ToPredictionPixelsPerFrame", v)!;
    static void Unit()
    {
        if (!predicts)
        {
            Case("PredictionDisabledOldPath", () =>
            {
                Begin();
                bool unit = Pixels(.05) == .05 * 24 && Pixels(1.5) == 36 && Pixels(-1.51) == -1.51;
                double cap = Cap(0, 8);
                Expect("PredictionDisabledOldPath", unit && cap == 2.25 + 4 && Landed(1.5 / 24) && !Landed(1.51 / 24), $"unit={unit} cap={cap}");
            });
            Case("PredictionDisabledOldPath", () =>
            {
                // The control path aims at the pose itself for 200 ms after a hit. The numbers are those of the build before B57.
                Link(30);
                hostWalk = .3;
                Run(60);
                double calm = Off;
                HostHit(5);
                Run(6);
                Expect("PredictionDisabledOldPath", Math.Abs(calm + 11.110) < .005 && Math.Abs(Off + 13.437) < .005, $"behind the host by {calm:0.###} px before the hit and {Off:0.###} px after it");
            });
            foreach (int rtt in Trips) NoPullBack(rtt);
            return;
        }
        Case("UnitMatchesFixedStep", () =>
        {
            // A velocity stands for one step of dx + bdx cells per two units of the level clock.
            Begin();
            var off = new List<string>();
            foreach (double v in new[] { .05, .25, 1.0, -1.51 })
                foreach (double age in new[] { 1.5, 4.0 })
                {
                    double native = v * 24 / 2 * age;
                    if (Math.Abs(Pixels(v) * age - native) > 1e-9) off.Add($"{v}@{age}={Pixels(v) * age}, native {native}");
                }
            Expect("UnitMatchesFixedStep", off.Count == 0, string.Join(" ", off));
        });
        Case("ThresholdsUnchanged", () =>
        {
            Begin();
            // The same host velocities as before pass and fail, and the step grows as before.
            Expect("ThresholdsUnchanged", Landed(1.5 / 24) && !Landed(1.51 / 24) && Warps(3.0 / 24) && !Warps(3.01 / 24), $"landed={Landed(1.5 / 24)},{Landed(1.51 / 24)} warp={Warps(3.0 / 24)},{Warps(3.01 / 24)}");
        });
        Case("StepLimitUnchanged", () =>
        {
            Begin();
            var caps = new[] { .05, .125, .25 }.Select(v => Cap(0, Pixels(v))).ToArray();
            Expect("StepLimitUnchanged", caps.Zip(new[] { 2.25 + .6, 2.25 + 1.5, 2.25 + 3 }).All(p => Math.Abs(p.First - p.Second) < 1e-9), string.Join(" ", caps));
        });
        Case("WindowExtrapolates", () =>
        {
            // A pose is as old inside the 200 ms after a hit as outside. Only its step limit and its snap differ.
            Link(30);
            hostWalk = .3;
            Run(60);
            double calm = Off;
            HostHit(5);
            Run(6);
            Expect("WindowExtrapolates", Math.Abs(Off - calm) < 1, $"behind the host by {calm:0.##} px before the hit and {Off:0.##} px after it");
        });
    }
    static double Cap(double error, double speed) => (double)ms.GetNestedType("ClientMobDraw", Any)!.GetMethod("GroundStepLimit", Static)!.Invoke(null, new object[] { error, speed, false, false })!;
    // Below the host's floor by 40 px, and the host's enemy moves vertically with this speed.
    static bool Landed(double dy)
    {
        var target = Activator.CreateInstance(ms.GetNestedType("ClientMobState", Any)!, Inst, null,
            new object[] { 252.0, 128.0, 1, 100, 100, "", "", 1.0, 0.0, dy, 0.0, false, false }, null)!;
        return (bool)Ms("ShouldRecoverGroundedMobFromBelowHost", target, 252.0, 168.0, 252.0, 128.0, Pixels(dy))!;
    }
    static bool Warps(double dy)
    {
        Use(world.Client);
        var target = Activator.CreateInstance(ms.GetNestedType("ClientMobState", Any)!, Inst, null,
            new object[] { 252.0, 168.0, 1, 100, 100, "", "", 1.0, 0.0, 0.0, 0.0, false, false }, null)!;
        var method = ms.GetMethod("ShouldForceClientMobVerticalPositionSnap", Any)!;
        var args = new List<object?> { replica, true, target, 252.0, 100.0 };
        if (method.GetParameters().Length == 8) args.Add(1.0);
        args.Add("blink~0~1"); args.Add(dy);
        return (bool)Invoke(method, null, args.ToArray())!;
    }
    static void HostHit(double damage, Action<AttackData>? shape = null) => OnHost(() => Hit(Swing(damage, shape, world.Host.Hero), enemy));

    // ================= capture =================
    static void Capture()
    {
        // One action, both seats at rest, then the row that the guest sent.
        void Row(string name, string what, Action act, params string[] sent) => Case(name, () =>
        {
            Link(30);
            int from = world.Client.Sent.Count;
            OnGuest(act);
            Run(4);
            var rows = Rows(world.Client.Sent.Skip(from), "hit2").Select(Push).ToArray();
            Expect(name, rows.SequenceEqual(sent), what + " sent=" + string.Join(" ", rows));
        });
        Row("BumpAfterHitCaptured", "axe", () => { GuestHits(20); Bump(replica, .5, -.25); }, "20:512,-256");
        // The game's code of the struck enemy bumps it on both seats, so its bump must not leave with the strike as well. The design
        // took it for the item's because of Mob.onDirectHitFromHero, but that method (#1076) bumps nobody.
        foreach (int rtt in Trips)
        {
            void Reaction(string what, bool flies, Action reacts, Action? item, string sent, int bumped) => Case("EnemyReactsOnce", () =>
            {
                Link(rtt, flyer: flies);
                double from = X(replica);
                reacts();
                OnGuest(() => { GuestHits(20); item?.Invoke(); });
                int before = world.Client.Sent.Count;
                Run(flies ? 240 : 90);
                insideDamage = null;
                var rows = Rows(world.Client.Sent.Skip(before), "hit2").Select(Push).ToArray();
                int host = bumps.Count(b => ReferenceEquals(b.Mob, enemy)), here = bumps.Count(b => ReferenceEquals(b.Mob, replica));
                double back = Worst(Moves(trackX, from).Select(d => -d)), drop = flies ? Worst(Moves(trackY, Ground)) : 0;
                Expect("EnemyReactsOnce", rows.SequenceEqual(new[] { sent }) && host == bumped && here == bumped && back <= 2 && drop <= 2 && Math.Abs(Off) < 1 && Math.Abs(Y(replica) - Y(enemy)) < 1,
                    $"rtt={rtt} {what}: sent={string.Join(" ", rows)} host bumped {host} times, guest {here}, back={back:0.##} down={drop:0.##} end off=({Off:0.##},{Y(replica) - Y(enemy):0.##})");
            });
            Reaction("breach (#1077)", false, () => insideDamage = m => Bump(m, 0, -.2), null, "20:0,0", 1);
            Reaction("a Skull in the air (#21006)", true, () => nature = m => Bump(m, .15, -.06), null, "20:0,0", 1);
            Reaction("a Bomber in the air and an axe", true, () => nature = m => Bump(m, .2, 0), () => Bump(replica, .5, 0), "20:512,0", 2);
        }
        foreach (int rtt in Trips)
            Case("EnemyReactsOnce", () =>
            {
                // Bomber and Demon also stop their flight. The replica falls at once, and a pose from before that must not lift it.
                Link(rtt, flyer: true);
                foreach (var (seat, m) in new[] { (world.Host, enemy), (world.Client, replica) }) { Use(seat); Place(m, X(m), Ground - 110); }
                Run(60);
                double top = Y(replica);
                trackX.Clear(); trackY.Clear();
                nature = m => { Bump(m, .2, 0); m.hasGravity = true; };
                OnGuest(() => GuestHits(20));
                Run(120);
                double lift = Worst(Moves(trackY, top).Select(d => -d));
                Expect("EnemyReactsOnce", Math.Abs(top - Ground + 110) < 1 && lift < .5 && Y(replica) == Ground && Y(enemy) == Ground && Math.Abs(Off) < 1 && PushCount(replica) == 0, $"rtt={rtt} a Bomber that falls: lifted by {lift:0.##} px in a step, end off={Off:0.##} entries={PushCount(replica)}");
            });
        Row("EnemyReactsOnce", "behind a flush", () => { insideDamage = m => { FlushStrikes(world.Client); Bump(m, 0, -.2); }; GuestHits(20); insideDamage = null; }, "20:0,0");
        // DiveAttack.onOwnerLand (#10800): affect 16, bump, hit, stun.
        Row("BumpBeforeHit", "dive attack", () => { SetAffect(replica, 16, () => { }); Bump(replica, .5, -.5); GuestHits(30); SetAffect(replica, 8, () => { }); }, "30:512,-512");
        Row("SlotUnclaimedDropped", "a bump without a strike stays here", () => Bump(replica, .5, 0));
        Case("SlotUnclaimedDropped", () =>
        {
            Link(30);
            int from = world.Client.Sent.Count;
            OnGuest(() => Bump(replica, .5, 0));
            Run(2);
            OnGuest(() => GuestHits(20)); // a strike of a later frame has nothing to do with it
            Run(4);
            var rows = Rows(world.Client.Sent.Skip(from), "hit2").Select(Push).ToArray();
            Expect("SlotUnclaimedDropped", rows.SequenceEqual(new[] { "20:0,0" }), "the next frame's strike, sent=" + string.Join(" ", rows));
        });
        Row("DotTickNeverClaims", "poison between bump and hit", () => { Bump(replica, .5, 0); GuestHits(4, a => Dot(a, 3)); GuestHits(20); }, "4:0,0", "20:512,0");
        Row("DotTickNeverClaims", "poison between hit and bump", () => { GuestHits(20); GuestHits(4, a => Dot(a, 3)); Bump(replica, .5, 0); }, "20:512,0", "4:0,0");
        Row("ForcedFlushBeforeBump", "another line has taken the strike away", () => { GuestHits(20); FlushStrikes(world.Client); Bump(replica, .5, -.25); Bump(replica, .25, 0); }, "20:0,0", "0:768,-256");
        Row("ForcedFlushBeforeBump", "a flush in front of the hit", () => { Bump(replica, .5, 0); FlushStrikes(world.Client); GuestHits(20); }, "20:512,0");
        Row("TwoBumpsSum", "before and after the hit", () => { Bump(replica, .5, 0); GuestHits(20); Bump(replica, .25, -.125); }, "20:768,-128");
        Row("TwoBumpsSum", "against each other", () => { GuestHits(20); FlushStrikes(world.Client); Bump(replica, .5, 0); Bump(replica, -.5, 0); }, "20:0,0");
        Row("ClampAndRound", "far beyond the range", () => { GuestHits(20); Bump(replica, 9, -9); }, "20:4096,-4096");
        Row("ClampAndRound", "nearest even", () => { GuestHits(20); Bump(replica, 100.5 / 1024, 101.5 / 1024); }, "20:100,102");
        Row("ClampAndRound", "slower than the game keeps", () => { GuestHits(20); Bump(replica, .0099, -.0099); }, "20:0,0");
        Case("IgnoreResistBit", () =>
        {
            foreach (var (ignore, tags) in new (bool?, long)[] { (true, 1L << 31), (false, 0), (null, 0) })
            {
                Link(30);
                OnGuest(() => { GuestHits(20); Bump(replica, .5, 0, ignore); Bump(replica, .5, 0); });
                Run(4);
                Expect("IgnoreResistBit", long.Parse(GuestRows.Last().Split('|')[3]) == tags, $"ignoreResist={ignore} row={GuestRows.Last()}");
            }
        });
        Case("KingContextNoPush", () =>
        {
            Link(30);
            int before = GuestRows.Length;
            var weapon = Avatar(world.Client);
            OnGuest(() => { GuestHits(20); KingWeaponSupport.WithKingContext(weapon, () => { Bump(replica, .5, 0); Throws(replica, 104, .66, 50); }); });
            Run(4);
            Expect("KingContextNoPush", GuestRows.Skip(before).Select(Push).SequenceEqual(new[] { "20:0,0" }) && replica.bdx == 0, "a mirrored weapon pushes nobody, row=" + GuestRows.Last());
        });
        Case("OwnedRoomPushes", () =>
        {
            // NET13 XFIXB: the guest is alone with this enemy, so his game decides how it flies and nobody has to hear of it.
            Link(30);
            int before = GuestRows.Length, life = replica.life;
            Use(world.Client);
            Invoke(ms.GetMethod("BeginOwnedRoom", Any)!, null, world.Client.Level);
            try
            {
                double bump = 0; bool thrown = false; int followed = 0;
                OnGuest(() =>
                {
                    GuestHits(20); Bump(replica, .5, 0); Throws(replica, 104, .66, 50);
                    bump = replica.bdx; thrown = AffectsOf(replica).Contains(104); followed = PushCount(replica);
                });
                Run(1);
                Expect("OwnedRoomPushes", bump == .5 && thrown && followed <= 0 && replica.life == life - 20, $"native bump={bump:0.##}, thrown={thrown}, life={life}>{replica.life}, pushes={followed}");
                FlushStrikes(world.Client);
                Expect("OwnedRoomPushes", GuestRows.Length == before, $"rows sent={GuestRows.Length - before}");
            }
            finally { Use(world.Client); Invoke(ms.GetMethod("EndOwnedRoom", Any)!, null); }
        });
        Case("ForeignBumpStays", () =>
        {
            // An enemy's own lunge in its fixed step, and the hop of another one that acts now. The host's enemies do the same.
            Link(30);
            OnGuest(() =>
            {
                Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)(m => Bump(m, .5, 0)), replica);
                GuestHits(20);
            });
            Run(4);
            Expect("ForeignBumpStays", Push(GuestRows.Last()) == "20:0,0", "row=" + GuestRows.Last());
            // A parry answers the enemy's blow from inside that step. It is the guest's own.
            Link(30);
            OnGuest(() =>
            {
                Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)(m => HitHero(world.Client.Hero, () => { Bump(m, .5, 0); Hit(CreateFromHero(null!, 7), m); })), replica);
            });
            Run(4);
            Expect("ForeignBumpStays", Push(GuestRows.Last()) == "7:512,0", "a parry inside the enemy's step, row=" + GuestRows.Last());
        });
        // Skills are processes of their own and never run inside Mob.fixedUpdate. The host's enemy lunges too.
        void Lunge(string what, Action<Action> run) => Case("OwnLungeStays", () =>
        {
            foreach (bool first in new[] { true, false })
            {
                Link(30);
                int from = GuestRows.Length;
                OnGuest(() =>
                {
                    if (first) run(() => Bump(replica, .5, 0, true));
                    GuestHits(20);
                    if (!first) run(() => Bump(replica, .5, 0, true));
                });
                Run(4);
                var rows = GuestRows.Skip(from).Select(Push).ToArray();
                Expect("OwnLungeStays", rows.SequenceEqual(new[] { "20:0,0" }) && GuestRows.Last().Split('|')[3] == "0", $"{what}, {(first ? "before" : "after")} the strike, sent={string.Join(" ", rows)}");
            }
        });
        Lunge("OldMobSkill.execute", lunge => Execute(replica, lunge));
        Lunge("OldSkill.execute", lunge => Ms("Hook_OldSkill_execute", (Hook_OldSkill.orig_execute)((_, _) => lunge()), SkillOf<OldSkill>(replica), null));
        Lunge("MobSkill.execute", lunge => Ms("Hook_MobSkill_execute", (Hook_MobSkill.orig_execute)((_, _) => lunge()), SkillOf<MobSkill>(replica), null));
        Lunge("a replayed attack", lunge => Ms("WithClientNetworkAttackReplayContext", replica, lunge));
        Lunge("Mob.postUpdate", lunge => Ms("Hook_Mob_postUpdate", (Hook_Mob.orig_postUpdate)(_ => lunge()), replica));
        // OldSkill.update (#1527) calls dynOnChargeComplete in front of execute and dynOnAttackAnim at the hit frame.
        Lunge("dynOnChargeComplete", lunge =>
        {
            var skill = SkillOf<OldMobSkill>(replica);
            Skills(replica, SkillOf<OldMobSkill>(replica), skill);
            skill.attackAnimDone = true; skill.chargeF = -.4;
            lunge();
            skill.chargeF = -1;
        });
        Lunge("dynOnAttackAnim", lunge =>
        {
            var skill = SkillOf<OldMobSkill>(replica);
            Skills(replica, skill);
            skill.chargeF = 6; skill.attackAnimDone = true; skill.fxAnimStartF = 999;
            lunge();
            skill.fxAnimStartF = 20;
        });
        Case("PetPushes", () =>
        {
            // The guest's own pets are mobs as well, and the skill of one can push an enemy. The host does not have them.
            Link(30);
            var pet = NewMob(typeof(dc.en.mob.S_ProtectorMushroom), world.Client, world.Client.TeamHero, EnemyCx - 2);
            pet.parent = world.Client.Hero;
            OnGuest(() => Execute(pet, () => { Hit(Swing(20, null, pet), replica); Bump(replica, .5, 0); }));
            Run(4);
            Expect("PetPushes", Push(GuestRows.Last()) == "20:512,0", "row=" + GuestRows.Last());
        });
        Case("ChargingEnemyIsPushed", () =>
        {
            // An enemy that winds up, before and after its hit frame, one that has executed at once, and the one skill whose
            // execute can return without a reset (Pitcher, #15079).
            foreach (var (what, charge, done, start, stops) in new[] { ("winding up", 12.0, false, 999.0, false), ("behind the hit frame", 3.0, true, 20.0, false), ("executed at once", -1.0, true, 999.0, false), ("given up", -.4, true, 20.0, true) })
            {
                Link(30);
                var skill = SkillOf<OldMobSkill>(replica);
                (skill.chargeF, skill.attackAnimDone, skill.fxAnimStartF, skill.interruptIfCannotUseAnymore) = (charge, done, start, stops);
                Skills(replica, skill);
                OnGuest(() => { GuestHits(20); Bump(replica, .5, 0); });
                Run(4);
                Expect("ChargingEnemyIsPushed", Push(GuestRows.Last()) == "20:512,0", $"{what}, row={GuestRows.Last()}");
            }
        });
        Case("LethalTakesNothing", () =>
        {
            Link(30, elite: true, hp: 100);
            OnGuest(() => { Bump(replica, .5, 0); GuestHits(150); Bump(replica, .5, 0); });
            Run(4);
            Expect("LethalTakesNothing", Push(GuestRows.Last()) == "150:0,0", "row=" + GuestRows.Last());
        });
        Case("HeldTakesNothing", () =>
        {
            Link(30);
            Close();
            OnGuest(() => { Bump(replica, .5, 0); GuestHits(20); Bump(replica, .5, 0); Throws(replica, 104, .66, 50); });
            Run(2);
            Use(world.Client); Admit(world.Client, 1);
            Run(4);
            Expect("HeldTakesNothing", GuestRows.Select(Push).SequenceEqual(new[] { "20:0,0" }), "rows=" + string.Join(" ", GuestRows.Select(Push)));
        });
        if (mask)
            Case("MaskedMobStays", () =>
            {
                Link(120, hp: 100);
                double at = X(replica);
                OnGuest(() => { GuestHits(150); Bump(replica, .5, -.25); });
                Run(3);
                Expect("MaskedMobStays", replica.bdx == 0 && X(replica) == at && Push(GuestRows.Last()) == "150:0,0" && !bumps.Any(b => ReferenceEquals(b.Mob, replica)), "row=" + GuestRows.Last());
            });
    }

    // ================= the host =================
    static void OnHostSeat()
    {
        (Mob Mob, double Dx, double Dy, bool? Ignore)[] HostBumps() => bumps.Where(b => ReferenceEquals(b.Mob, enemy)).ToArray();
        void Applied(string name, string what, bool elite, double resist, double moved, Action act, Action? setup = null) => Case(name, () =>
        {
            Link(30, elite);
            Fields<double>.Set(enemy, resist, "resist"); Fields<double>.Set(replica, resist, "resist");
            setup?.Invoke();
            double from = X(enemy);
            OnGuest(act);
            Run(60);
            Expect(name, Math.Abs(X(enemy) - from - moved) < .5 && HostBumps().Length == 1 && Count(Counters(), "push pushApplied") == "push=1 pushApplied=1",
                $"{what}, moved {X(enemy) - from:0.##} px instead of {moved:0.##}, bumps={HostBumps().Length}");
        });
        // The sum of the steps of the native friction, without what is slower than 0.01.
        static double Way(double v) { double way = 0; while (v != 0) { way += v * 24; v = Fade(v, .82); } return way; }
        Applied("HostAppliesNative", "after the damage", false, 0, Way(.5), () => { GuestHits(20); Bump(replica, .5, 0); });
        Applied("HostAppliesNative", "the host's own resistance", false, .5, Way(.25), () => { GuestHits(20); Bump(replica, .5, 0); });
        Applied("HostAppliesNative", "ignored resistance", false, .5, Way(.5), () => { GuestHits(20); Bump(replica, .5, 0, true); });
        Applied("EliteApplied", "elites move too", true, .4, Way(.3), () => { GuestHits(20); Bump(replica, .5, 0); });
        Case("PushWithoutDamage", () =>
        {
            Link(30);
            OnGuest(() => { GuestHits(20); FlushStrikes(world.Client); Bump(replica, .5, -.25); });
            Run(30);
            var answers = Rows(world.Host.Sent, "hitres").TakeLast(2).ToArray();
            Expect("PushWithoutDamage", answers.Length == 2 && answers[1].StartsWith("hitres|2|2|hit|0|0|99980|", StringComparison.Ordinal) && HostBumps().Length == 1 && replays.Count == 1 && Left() == "0/0",
                "answers=" + string.Join(" ", answers));
        });
        Case("PushWithoutDamage", () =>
        {
            Link(30, hp: 100);
            OnGuest(() => { GuestHits(20); FlushStrikes(world.Client); Bump(replica, .5, 0); });
            Run(1); // the guest has struck, and the host's enemy dies before the lines arrive
            Use(world.Host); Hit(Swing(200, null, world.Host.Hero), enemy);
            Run(20);
            var answers = Rows(world.Host.Sent, "hitres").Where(r => r.StartsWith("hitres|2|", StringComparison.Ordinal)).Select(r => r.Split('|')[3]).ToArray();
            Expect("PushWithoutDamage", answers.SequenceEqual(new[] { "gone", "gone" }) && HostBumps().Length == 0, "a dead enemy, answers=" + string.Join(" ", answers));
        });
        Case("BossPushed", () =>
        {
            // The mob table gives most bosses a resistance of 0.9 to a bump and the others 1. The host's game applies it, and the guest sees
            // it in the poses.
            Begin(typeof(dc.en.mob.boss.Behemoth), hp: 1000);
            foreach (var m in new[] { enemy, replica }) Fields<double>.Set(m, .9, "resist");
            bumps.Clear();
            Use(world.Client);
            Hit(Swing(20), replica); Bump(replica, .5, 0);
            bool still = replica.bdx == 0;
            Round();
            string row = Push(GuestRows.Last());
            Send("hit2|2|15|0|0|0|-|512|0|0|0|0|0"); Send("hit2|3|0|0|0|0|-|512|0|0|0|0|0");
            HostFrame(); ToGuest();
            Expect("BossPushed", still && row == "20:512,0" && Answered("2:15>965", "2:0>965") && bumps.Count(b => ReferenceEquals(b.Mob, enemy)) == 3 && !bumps.Any(b => ReferenceEquals(b.Mob, replica)),
                $"sent {row}, the host's boss gets {bumps.Count(b => ReferenceEquals(b.Mob, enemy))} native bumps, the guest's none={still}, answers=" + string.Join(" ", toGuest));
        });
        Case("RefusedNoBump", () =>
        {
            Link(30);
            AffectsOf(enemy).Add(28);
            OnGuest(() => { GuestHits(20); Bump(replica, .5, 0); Throws(replica, 104, .66, 50); });
            Run(60);
            Expect("RefusedNoBump", HostBumps().Length == 0 && gifts.Count == 0 && Math.Abs(Off) < 1 && Count(Counters(), "pushRefused pushApplied") == "pushRefused=1 pushApplied=0", $"off={Off:0.##}");
        });
        Case("RefusedWithItsStrike", () =>
        {
            // A forced flush has taken the strike away in front of the item's bump, so that one follows as a strike without damage.
            Link(30);
            void Kick() { GuestHits(20); FlushStrikes(world.Client); Throws(replica, 104, .66, 50); Bump(replica, .8, 0); FlushStrikes(world.Client); Bump(replica, .3, 0); }
            string Answers(int from) => string.Join(" ", Rows(world.Host.Sent, "hitres").Where(r => r.StartsWith("hitres|2|", StringComparison.Ordinal)).Skip(from).Select(r => r.Split('|')[3]));
            AffectsOf(enemy).Add(28);
            OnGuest(Kick);
            Run(60);
            string refused = Answers(0);
            bool stood = HostBumps().Length == 0 && gifts.Count == 0 && Math.Abs(Off) < 1;
            AffectsOf(enemy).Remove(28);
            Run(30); // a keyframe has shown it to the guest too
            OnGuest(Kick);
            Run(60);
            Expect("RefusedWithItsStrike", refused == "none none none" && stood && Answers(3) == "hit hit hit" && HostBumps().Length == 2 && gifts.Count == 1 && Math.Abs(Off) < 1,
                $"immune: {refused} stood={stood}, then: {Answers(3)} bumps={HostBumps().Length}");
        });
        Case("RefusedWithItsStrike", () =>
        {
            // The hook has caught nobody on the host, so it pulls nobody. The bash of a shield is no part of an earlier strike.
            Link(30);
            AffectsOf(enemy).Add(28);
            OnGuest(() => GuestHits(20));
            Run(10);
            OnGuest(() => { Loosen(replica); Throws(replica, 104, .66, 50); Bump(replica, 1.2, -.4); });
            Run(60);
            int pulled = HostBumps().Length;
            OnGuest(() => { Throws(replica, 104, .66, 50); Bump(replica, .5, 0); });
            Run(60);
            Expect("RefusedWithItsStrike", pulled == 0 && HostBumps().Length == 1 && Math.Abs(Off) < 1, $"hook bumps={pulled}, then with the bash={HostBumps().Length} end off={Off:0.##}");
        });
        Case("RefusedWithItsStrike", () =>
        {
            // A tick of the guest's burning lands between the hit of the hook and its pull. It says nothing about the hook.
            foreach (bool caught in new[] { false, true })
            {
                Link(30);
                if (!caught) AffectsOf(enemy).Add(28);
                OnGuest(() => GuestHits(20));
                Run(10);
                AffectsOf(enemy).Remove(28);
                int from = Rows(world.Host.Sent, "hitres").Count();
                OnGuest(() => GuestHits(2, a => Tags(a, 5, 7, 8, 9, 12, 29)));
                Run(10);
                string tick = Rows(world.Host.Sent, "hitres").Skip(from).First().Split('|')[3];
                OnGuest(() => { Loosen(replica); Throws(replica, 104, .66, 50); Bump(replica, 1.2, -.4); });
                Run(60);
                Expect("RefusedWithItsStrike", tick == "hit" && HostBumps().Length == (caught ? 1 : 0), $"hook caught={caught}, tick={tick}, bumps={HostBumps().Length}");
            }
        });
        Case("LethalNoBump", () =>
        {
            Link(30);
            enemy.life = 15; // the guest does not know it yet
            OnGuest(() => { GuestHits(20); Bump(replica, .5, 0); });
            Run(20);
            Expect("LethalNoBump", HostBumps().Length == 0 && enemy.onDieDone && replica.onDieDone && PushCount(replica) <= 0, "row=" + GuestRows.Last());
        });
        Case("TwoSeatsClock", () =>
        {
            // The answer names the last fixed step in front of the strike, wherever the frame falls between two steps.
            foreach (int phase in new[] { 0, 1 })
            {
                Link(30, hostPhase: phase);
                if (phase == 1) { Use(world.Host); world.Host.Level.accu = 1; }
                OnGuest(() => { GuestHits(20); Bump(replica, .5, 0); });
                double accu = -1, frame = -1;
                Run(20, () => { if (accu < 0 && HostBumps().Length == 1) (accu, frame) = (world.Host.Level.accu, world.Host.Level.ftime); });
                double t = double.Parse(Rows(world.Host.Sent, "hitres").Last().Split('|')[7]) / 1024;
                Expect("TwoSeatsClock", t == frame - accu, $"t={t} frame={frame} passed since the step={accu}");
            }
        });
    }
    static void Send(string row) => Combat(world.Host, $"MOBEVENT|{world.NetId},{X(replica)},{Y(replica)},1,{Generation},{enemy.GetType().Name}|{enemy.GetType().Name}\u00A7{row}");

    // ================= motion =================
    static readonly int[] Trips = { 30, 120, 250 };
    // What the enemy would do offline: every push plays at once, and the walk goes on.
    sealed class Offline
    {
        internal readonly List<double> X = new(), Y = new(), Native = new();
        readonly List<double> vx = new(), vy = new();
        double x, y;
        internal Offline(double x, double y) { this.x = x; this.y = y; }
        internal void Push(double dx, double dy) { vx.Add(dx); vy.Add(dy); }
        internal void Step(double walk, double right = double.PositiveInfinity)
        {
            double was = x;
            double bx = 0, by = 0;
            foreach (double v in vx) bx += v;
            foreach (double v in vy) by += v;
            x = Math.Min(right, x + (walk + bx) * 24);
            y += by * 24;
            for (int i = 0; i < vx.Count; i++) { vx[i] = Fade(vx[i], .82); vy[i] = Fade(vy[i], .94); }
            X.Add(x); Y.Add(y); Native.Add(x - was);
        }
    }
    static double Worst(IEnumerable<double> values) => values.DefaultIfEmpty(0).Max();
    static IEnumerable<double> Moves(IReadOnlyList<double> track, double from) => track.Select((x, i) => x - (i == 0 ? from : track[i - 1]));

    static void NoPullBack(int rtt) => Case("OwnPushNoPullBack", () =>
    {
        foreach (double v in new[] { .3, 1.0, -1.5 })
        {
            Link(rtt);
            var ideal = new Offline(X(replica), Ground);
            double from = X(replica);
            OnGuest(() => { GuestHits(20); Bump(replica, v, 0); ideal.Push(v, 0); });
            Run(90);
            int sign = Math.Sign(v);
            double back = Worst(Moves(trackX, from).Select(d => -d * sign));
            for (int i = 0; i < trackX.Count; i++) ideal.Step(0);
            double fast = Worst(Moves(trackX, from).Zip(Shift(ideal, trackX, from), (d, n) => d * sign - n * sign));
            double off = Worst(trackX.Zip(Lagged(ideal, trackX, from), (a, b) => Math.Abs(a - b)));
            Expect("OwnPushNoPullBack", back <= 2 && Math.Abs(Off) < 1, $"rtt={rtt} v={v} back={back:0.##} px per step, end off={Off:0.##}");
            Expect("OwnPushSpeedNative", fast <= 2 && off < 6, $"rtt={rtt} v={v} faster than native by {fast:0.##} px per step, off the offline way by {off:0.##} px");
        }
    });

    static void Motion()
    {
        foreach (int rtt in Trips)
        {
            NoPullBack(rtt);
            Case("FlurryOnWalkingMob", () => Flurry("FlurryOnWalkingMob", rtt, partner: 0));
            Case("FlurryWithPartnerPush", () => Flurry("FlurryWithPartnerPush", rtt, partner: -.4));
            Case("FlurryWithPartnerPush", () => Flurry("FlurryWithPartnerPush", rtt, partner: .4));
            Case("TwoPushesNotDoubled", () =>
            {
                Link(rtt);
                double from = X(replica);
                var ideal = new Offline(from, Ground);
                int step = 0;
                onGuestStep = () =>
                {
                    if (step is 0 or 3) { GuestHits(20); Bump(replica, .6, 0); ideal.Push(.6, 0); }
                    step++;
                };
                Run(6);
                Run(84);
                double end = 2 * Whole(.6), over = Worst(trackX.Select(x => x - from - end));
                Expect("TwoPushesNotDoubled", over < 2 && Math.Abs(X(replica) - from - end) < 2 && Math.Abs(Off) < 1,
                    $"rtt={rtt} end={X(replica) - from:0.##} px instead of {end:0.##}, beyond it by {over:0.##}");
            });
            Case("MoveOvertakesVerdict", () =>
            {
                // The reliable line needs a second try, which takes another round trip. The first poses with the push come before it.
                foreach (double v in new[] { 1.0, -.5 })
                {
                    Link(rtt);
                    hostWalk = .05;
                    OnGuest(() => { GuestHits(20); Bump(replica, .1, 0); }); // an answer that comes in time
                    Run(60);
                    trackX.Clear();
                    double from = X(replica);
                    delay = line => line.StartsWith("MOBEVENT|", StringComparison.Ordinal) ? rtt + 80 : 0;
                    OnGuest(() => { hostWalk = 0; GuestHits(20); Bump(replica, v, 0); });
                    Run(120);
                    int sign = Math.Sign(v);
                    double whole = Math.Abs(X(enemy) - from), back = Worst(Moves(trackX, from).Select(d => -d * sign)), over = Worst(trackX.Select(x => (x - from) * sign - whole));
                    Expect("MoveOvertakesVerdict", Math.Abs(Off) < 1 && back < 2 && over < 2 && Math.Abs(whole - Whole(Math.Abs(v))) < 12, $"rtt={rtt} v={v} way={whole:0.#} back={back:0.##} px per step, beyond the end by {over:0.##}, end off={Off:0.##}");
                }
            });
            Case("Wall", () =>
            {
                Link(rtt);
                double from = X(replica);
                walls[enemy] = walls[replica] = from + 40;
                OnGuest(() => { GuestHits(20); Bump(replica, 1, 0); });
                Run(90);
                double into = Worst(trackX.Select(x => x - from - 40)), back = Worst(Moves(trackX, from).Select(d => -d));
                Expect("Wall", into < .5 && back < 2 && Math.Abs(Off) < 1 && X(enemy) == from + 40, $"rtt={rtt} into the wall by {into:0.##} px, back={back:0.##}, end off={Off:0.##}");
            });
            Case("WallOnOneSeat", () =>
            {
                // The host's enemy stands closer to the wall. The share fades and the rest converges.
                Link(rtt);
                double from = X(replica);
                walls[enemy] = from + 20;
                OnGuest(() => { GuestHits(20); Bump(replica, .5, 0); });
                Run(90);
                double back = Worst(Moves(trackX, from).Select(d => -d)), flew = Worst(trackX.Select(x => x - from));
                Expect("WallOnOneSeat", Math.Abs(Off) < 1 && back <= 12 && X(enemy) == from + 20 && flew > 40, $"rtt={rtt} back={back:0.##} px per step, flew {flew:0.#} px, end off={Off:0.##}");
            });
            // One flight, as offline. At its top the host's enemy hardly moves, which is no reason to lift a replica that has landed.
            foreach (bool setting in new[] { false, true })
                Case("VerticalPushGravityMob", () =>
                {
                    foreach (var (vx, vy) in new[] { (.8, -.6), (.5, -.37), (1.2, -.4), (0.0, -.5) })
                    {
                        Link(rtt);
                        double from = X(replica);
                        MultiplayerSettingsStorage.SyncVerticalPosition = setting;
                        try
                        {
                            OnGuest(() => { GuestHits(20); Bump(replica, vx, vy); });
                            Run(120);
                        }
                        finally { MultiplayerSettingsStorage.SyncVerticalPosition = false; }
                        var (off, rises) = Flown(from, 0, (0, vx, vy));
                        double back = Worst(Moves(trackX, from).Select(d => -d));
                        Expect("VerticalPushGravityMob", back <= 2 && off < .5 && rises == 1 && Math.Abs(Y(replica) - Ground) < .02 && Math.Abs(Off) < 1 && PushCount(replica) == 0,
                            $"rtt={rtt} v=({vx},{vy}) vertical sync={setting} back={back:0.##} off the offline flight by {off:0.##} px, flights={rises}, end off={Off:0.##} entries={PushCount(replica)}");
                    }
                });
            Case("Juggle", () =>
            {
                // The Nunchuck Pan (#35647) hits an enemy that is still in the air.
                Link(rtt);
                double from = X(replica);
                int step = 0;
                onGuestStep = () => { if (step % 9 == 0 && step < 63) { GuestHits(20); Bump(replica, .15, -.37); } step++; };
                Run(260);
                var (off, rises) = Flown(from, 0, Enumerable.Range(0, 7).Select(i => (i * 9, .15, -.37)).ToArray());
                Expect("Juggle", off < .5 && Y(replica) == Ground && Math.Abs(Off) < 1 && PushCount(replica) == 0, $"rtt={rtt} off the offline flight by {off:0.##} px, end off={Off:0.##} entries={PushCount(replica)}");
            });
            Case("Flyer", () =>
            {
                Link(rtt, flyer: true);
                double fromX = X(replica), fromY = Y(replica);
                OnGuest(() => { GuestHits(20); Bump(replica, .5, -.3); });
                Run(240);
                double backX = Worst(Moves(trackX, fromX).Select(d => -d)), backY = Worst(Moves(trackY, fromY));
                Expect("Flyer", backX <= 2 && backY <= 2 && Math.Abs(Off) < 1 && Math.Abs(Y(replica) - Y(enemy)) < 1 && fromY - Y(replica) > 60,
                    $"rtt={rtt} back=({backX:0.##},{backY:0.##}) end off=({Off:0.##},{Y(replica) - Y(enemy):0.##}) up={fromY - Y(replica):0.#}");
            });
            Case("Refusal", () =>
            {
                Link(rtt);
                double from = X(replica);
                AffectsOf(enemy).Add(28);
                OnGuest(() => { GuestHits(20); Bump(replica, .8, 0); });
                Run(120);
                double back = Worst(Moves(trackX, from).Select(d => -d));
                Expect("Refusal", X(enemy) == from && Math.Abs(Off) < 1 && back <= 13 && PushCount(replica) <= 0, $"rtt={rtt} back={back:0.##} px per step, end off={Off:0.##}");
            });
        }
        foreach (var (what, host, client, bound) in new (string, Func<int, double>, Func<int, double>, double)[] {
            ("host 144 Hz, guest 60 Hz", _ => 60.0 / 144, _ => 1, 2), ("host 60 Hz, guest 144 Hz", _ => 1, _ => 60.0 / 144, 2), ("host 30 Hz, guest 60 Hz", _ => 2, _ => 1, 2),
            ("both uneven", i => 1 + .15 * Math.Sin(i * 2.3), i => 1 + .15 * Math.Sin(i * 3.1), 2), ("the host hangs for 100 ms", i => i % 40 == 17 ? 6 : 1, _ => 1, 8) })
            Case("OwnPushOtherClocks", () =>
            {
                Link(100);
                (hostTime, guestTime) = (host, client);
                Run(30);
                trackX.Clear();
                double from = X(replica);
                var ideal = new Offline(from, Ground);
                OnGuest(() => { GuestHits(20); Bump(replica, 1, 0); ideal.Push(1, 0); });
                Run(90);
                for (int i = 0; i < trackX.Count; i++) ideal.Step(0);
                double back = Worst(Moves(trackX, from).Select(d => -d)), fast = Worst(Moves(trackX, from).Zip(Shift(ideal, trackX, from), (d, n) => d - n));
                Expect("OwnPushOtherClocks", back <= bound && fast <= bound && Math.Abs(Off) < 1, $"{what}: back={back:0.##} faster than native by {fast:0.##} px per step, end off={Off:0.##}");
            });
        Case("OwnPushDuringAttack", () =>
        {
            // The enemy winds up a blow. The host's upward velocity is the guest's push, not a leap.
            Link(120);
            double from = X(replica);
            Use(world.Client); Ms("RegisterClientNetworkAttackExecuted", replica);
            OnGuest(() => { GuestHits(20); Bump(replica, .8, -.37); });
            Run(60);
            double back = Worst(Moves(trackX, from).Select(d => -d));
            Expect("OwnPushDuringAttack", back <= 2 && Math.Abs(Off) < 1.5, $"back={back:0.##} px per step, end off={Off:0.##}");
        });
        foreach (int rtt in Trips)
        {
            Case("Warp", () =>
            {
                Link(rtt);
                OnGuest(() => { GuestHits(20); Bump(replica, .8, 0); });
                Run(5);
                int open = PushCount(replica);
                HostPose(X(enemy) + 300, "teleport~0~1");
                Run(rtt / 2 / 16 + 5);
                int left = PushCount(replica);
                string cut = Count(Counters(), "pushCut");
                Run(90);
                Expect("Warp", open == 1 && left == 0 && cut == "pushCut=1" && X(enemy) > 500 && Math.Abs(Off) < 1, $"rtt={rtt} open={open} left={left} {cut} enemy at {X(enemy):0.#} end off={Off:0.##}");
            });
            Case("JumpPose", () =>
            {
                Link(rtt);
                OnGuest(() => { GuestHits(20); Bump(replica, .8, 0); });
                Run(5);
                int open = PushCount(replica);
                Anim(world.Client, "leap~0~1");
                Run(2);
                Expect("JumpPose", open == 1 && PushCount(replica) == 0, $"rtt={rtt} open={open}");
            });
            Case("Far96", () =>
            {
                Link(rtt);
                OnGuest(() => { GuestHits(20); Bump(replica, .3, 0); });
                Run(4);
                int open = PushCount(replica);
                Use(world.Client);
                Place(replica, X(replica) - 130, Ground);
                Run(2);
                var ended = Counters();
                Expect("Far96", open == 1 && PushCount(replica) == 0 && Count(ended, "pushFar") == "pushFar=1", $"rtt={rtt} open={open} left={PushCount(replica)} {Count(ended, "pushFar pushCut pushContained pushRefused")}");
            });
            Case("Timeout", () =>
            {
                Link(rtt);
                double from = X(replica);
                OnGuest(() => { GuestHits(20); Bump(replica, .8, 0); });
                lose = true;
                Run(2);
                lose = false;
                Run(20);
                double held = X(replica) - from;
                SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency);
                int left = PushCount(replica);
                Run(60);
                Expect("Timeout", held > 80 && left == 0 && Math.Abs(Off) < 1, $"rtt={rtt} held at {held:0.#} px until the end of the wait, then off={Off:0.##}");
            });
            Case("LateStrikeCounts", () =>
            {
                // The line arrives after the guest has given up waiting. The enemy takes the blow then, and it does so once.
                Link(rtt);
                double from = X(replica);
                guestDelay = 1500;
                OnGuest(() => { GuestHits(20); Throws(replica, 104, .66, 75); Bump(replica, .8, 0); });
                Run(60);
                SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency);
                Run(28);
                double returned = X(replica) - from;
                int left = PushCount(replica);
                trackX.Clear();
                Run(120);
                double back = Worst(Moves(trackX, from + returned).Select(d => -d));
                Expect("LateStrikeCounts", Math.Abs(returned) < 1 && left == 0 && enemy.life == replica.life && enemy.life == 100_000 - 20 && Math.Abs(X(enemy) - from - Whole(.8)) < .5 && Math.Abs(Off) < 1 && back <= 2 && gifts.Count == 1,
                    $"rtt={rtt} back at {returned:0.##} after the wait, then moved {X(enemy) - from:0.#} px, back={back:0.##} end off={Off:0.##}");
            });
            Case("RebindClears", () =>
            {
                Link(rtt);
                OnGuest(() => { GuestHits(20); Bump(replica, .8, 0); });
                Run(4);
                int open = PushCount(replica);
                Use(world.Client);
                Ms("TryRebindTrackedMobSyncIdLocked", replica, world.NetId);
                Run(1);
                int left = PushCount(replica);
                Run(60);
                Expect("RebindClears", open == 1 && left <= 0 && Math.Abs(Off) < 1, $"rtt={rtt} open={open} left={left} end off={Off:0.##}");
            });
            Case("NewTicketClears", () =>
            {
                Link(rtt);
                OnGuest(() => { GuestHits(20); Bump(replica, .8, 0); });
                Run(rtt <= 30 ? 2 : 4); // no answer yet
                int open = PushCount(replica);
                Use(world.Client); Admit(world.Client, 2);
                Run(1);
                Expect("NewTicketClears", open == 1 && PushCount(replica) == 0, $"rtt={rtt} open={open} left={PushCount(replica)} {Count(Counters(), "hits pushCut pushContained")}");
            });
        }
        Case("OffScreenPushSent", () =>
        {
            Link(30);
            OnGuest(() => { replica.isOnScreen = false; replica.isOutOfGame = true; GuestHits(20); Bump(replica, .5, 0); });
            Run(2);
            int open = PushCount(replica);
            Run(30);
            Expect("OffScreenPushSent", open <= 0 && Push(GuestRows.Last()) == "20:512,0" && X(enemy) > 252 + 50, $"entries={open} the host's enemy is at {X(enemy):0.#}");
        });
    }
    // How far the replica was from the offline flight of these pushes, and how often it left the ground.
    static (double Off, int Rises) Flown(double from, double walk, params (int Step, double Dx, double Dy)[] pushes)
    {
        double y = Ground, dy = 0, bdy = 0, worst = 0;
        int first = trackX.Zip(trackY).ToList().FindIndex(p => Math.Abs(p.First - from) > .05 || Math.Abs(p.Second - Ground) > .05), rises = 0;
        for (int i = Math.Max(0, first); i < trackY.Count; i++)
        {
            foreach (var push in pushes) if (push.Step == i - first) bdy += push.Dy;
            if (y < Ground || dy + bdy < 0) dy += .065;
            y = Math.Min(Ground, y + (dy + bdy) * 24);
            if (y >= Ground) dy = bdy = 0;
            (dy, bdy) = (Fade(dy, .9), Fade(bdy, .94));
            worst = Math.Max(worst, Math.Abs(trackY[i] - y));
            if (trackY[i] < Ground - .5 && (i == 0 || trackY[i - 1] >= Ground - .5)) rises++;
        }
        return (worst, rises);
    }
    // How far a push of this speed goes.
    static double Whole(double v) { double way = 0; while (v != 0) { way += v * 24; v = Fade(v, .82); } return way; }
    // The guest acts in front of a step, so the first moving step is the same on both sides.
    static int FirstMove(IReadOnlyList<double> track, double from) => Math.Max(0, track.ToList().FindIndex(x => Math.Abs(x - from) > .05));
    static IEnumerable<double> Shift(Offline ideal, IReadOnlyList<double> track, double from) => Enumerable.Repeat(0.0, FirstMove(track, from)).Concat(ideal.Native);
    static IEnumerable<double> Lagged(Offline ideal, IReadOnlyList<double> track, double from) => Enumerable.Repeat(from, FirstMove(track, from)).Concat(ideal.X);

    static void Flurry(string name, int rtt, double partner)
    {
        Link(rtt);
        hostWalk = -.08; // towards the guest's hero, against the pushes
        Run(60);
        // Offline there is one enemy, and it stands where the host's one will be half a trip later.
        double start = X(replica);
        var ideal = new Offline(start, Ground);
        int step = 0;
        var offs = new List<double>();
        onGuestStep = () =>
        {
            if (step % 10 == 0) { GuestHits(20); Bump(replica, .5, 0); ideal.Push(.5, 0); }
            if (partner != 0 && step % 25 == 12)
            {
                // The partner's push reaches this screen half a trip after he made it.
                int late = (int)Math.Ceiling((rtt / 2.0 + 1000.0 / 60 + tickPhase) / (1000.0 / 30));
                partnerDue.Enqueue(step + late);
                pendingPartner = true;
            }
            while (partnerDue.Count > 0 && partnerDue.Peek() <= step) { partnerDue.Dequeue(); ideal.Push(partner, 0); }
            step++;
        };
        partnerDue.Clear();
        onHostStep = () => { if (!pendingPartner) return; pendingPartner = false; Hit(Swing(7, null, world.Host.Hero), enemy); Bump(enemy, partner, 0); };
        trackX.Clear();
        for (int i = 0; i < 300; i++)
        {
            int before = trackX.Count;
            Run(1);
            for (int s = before; s < trackX.Count; s++) { ideal.Step(hostWalk); offs.Add(trackX[s] - ideal.X[s]); }
        }
        onGuestStep = onHostStep = null; hostWalk = 0;
        double worst = Worst(offs.Select(Math.Abs));
        double back = Worst(Moves(trackX, start).Zip(ideal.Native, (d, n) => Math.Abs(d - n)));
        Run(80);
        Expect(name, worst < 24 && Math.Abs(Off) < 1 && PushCount(replica) <= 0, $"rtt={rtt} partner={partner} off the offline way by {worst:0.##} px in 5 s, a step differs by {back:0.##} px, end off={Off:0.##}");
    }
    static readonly Queue<int> partnerDue = new();
    static bool pendingPartner;
    // The last affects that a keyframe told the guest.
    static string clientPayload => string.Join(" ", ((IDictionary)FieldOf(ms, "clientLastAppliedHostAffectPayloadBySyncId").GetValue(null)!).Values.Cast<string>());

    static void Anim(Peer peer, string payload)
    {
        Use(peer);
        var targets = (IDictionary)FieldOf(ms, "clientMobTargets").GetValue(null)!;
        var target = targets[replica]!;
        targets[replica] = target.GetType().GetMethod("WithAnim")!.Invoke(target, new object[] { payload });
    }
    // The host's enemy blinks. The reliable state carries the animation.
    static void HostPose(double x, string anim)
    {
        Use(world.Host);
        Place(enemy, x, Ground);
        enemy.bdx = enemy.dx = 0;
        world.Host.Net.SendMobStates(new[] { new NetNode.MobStateSnapshot(world.NetId, x, Ground, 1, enemy.life, enemy.maxLife, anim, "", "", Generation, world.Host.Level.ftime, 0, 0) });
    }

    // ================= slam =================
    static void Slam()
    {
        // The Kick (#35281) gives the affect, then bumps.
        void Kick(double damage = 20, double value = 75, double speed = 1) { GuestHits(damage); Throws(replica, 104, .66, value); Bump(replica, speed, 0); }
        string Hosted() => string.Join(" ", slams.Where(s => ReferenceEquals(s.Mob, enemy)).Select(s => s.Damage));
        void Walled(int rtt, double room = 40) { Link(rtt); walls[enemy] = walls[replica] = X(replica) + room; }
        foreach (int rtt in Trips)
            Case("SlamPaidOnce", () =>
            {
                Walled(rtt);
                double from = X(replica);
                OnGuest(() => Kick());
                Run(90);
                Use(world.Client);
                Expect("SlamPaidOnce", Hosted() == "75" && slams.Count == 1 && enemy.life == 100_000 - 95 && replica.life == enemy.life && gifts.SequenceEqual(new[] { (104, 75.0, .66) }) && Math.Abs(Off) < 1,
                    $"rtt={rtt} host paid [{Hosted()}], slams on both seats={slams.Count}, end off={Off:0.##}");
                // Off the wall and to rest, once. The bounce is 26 px.
                var moves = Moves(trackX, from).ToList();
                double again = Worst(moves.Skip(moves.FindIndex(d => d < -1) + 1).Select(d => d));
                Expect("SlamBouncesOnce", Worst(trackX.Select(x => x - from - 40)) < .01 && again <= 2 && Math.Abs(X(enemy) - from - 40 + Whole(.2) * .82) < 1.5, $"rtt={rtt} towards the wall again by {again:0.##} px per step, rest at {X(replica) - from:0.##}");
            });
        Case("SlamTwoAttackers", () =>
        {
            foreach (bool guestFirst in new[] { true, false })
            {
                Walled(120);
                void Both() { Hit(Swing(30, null, world.Host.Hero), enemy); Throws(enemy, 104, .66, 60); Bump(enemy, 1, 0); }
                OnGuest(() => Kick());
                if (guestFirst) { Run(6); OnHost(Both); } else { Use(world.Host); OnHost(Both); }
                Run(90);
                // The wall asks for the highest value of the affect. Two kicks that meet in the air are one slam, and a kick
                // after it is another throw.
                var paid = Hosted().Split(' ');
                Expect("SlamTwoAttackers", !slams.Any(s => ReferenceEquals(s.Mob, replica)) && enemy.life == replica.life && (guestFirst ? Hosted() == "75" : paid.Length == 2) &&
                    enemy.life == 100_000 - 50 - paid.Sum(int.Parse), $"guest first={guestFirst} host paid [{Hosted()}]");
            }
        });
        Case("SlamRefused", () =>
        {
            Walled(120);
            AffectsOf(enemy).Add(28);
            OnGuest(() => Kick());
            Run(90);
            Expect("SlamRefused", slams.Count == 0 && gifts.Count == 0 && enemy.life == 100_000 && replica.life == 100_000 && Math.Abs(Off) < 1, $"slams={slams.Count} end off={Off:0.##}");
        });
        Case("SlamKills", () =>
        {
            Walled(60);
            enemy.life = 90; replica.life = 90;
            OnGuest(() => Kick());
            Run(60);
            Expect("SlamKills", enemy.onDieDone && replica.onDieDone && nativeDies.Count == 2, "the wall gives the last blow, host paid [" + Hosted() + "]");
        });
        Case("SlamOrder", () =>
        {
            // Affect 104 lowers the resistance to a bump. The kick sets it first, the Heavy Bow (#36395) after its bump.
            foreach (bool first in new[] { true, false })
            {
                Link(30);
                Fields<double>.Set(enemy, .6, "resist"); Fields<double>.Set(replica, .6, "resist");
                double from = X(enemy);
                OnGuest(() => { GuestHits(20); if (first) Throws(replica, 104, .5, 40); Bump(replica, 1, 0); if (!first) Throws(replica, 104, .5, 40); });
                Run(60);
                double way = Whole(first ? 1 - .6 * .33 : 1 - .6);
                Expect("SlamOrder", Math.Abs(X(enemy) - from - way) < 1 && Math.Abs(Off) < 1 && gifts.SequenceEqual(new[] { (104, 40.0, .5) }), $"affect first={first} moved {X(enemy) - from:0.##} px instead of {way:0.##}, end off={Off:0.##}");
            }
        });
        Case("HookPullsAndSlams", () =>
        {
            // HandHook.fixedUpdate (#35459) strikes in one frame and pulls in a later one.
            Walled(120);
            OnGuest(() => GuestHits(20));
            Run(10);
            int from = GuestRows.Length;
            OnGuest(() => { SetAffect(replica, 74, () => AffectsOf(replica).Add(74)); Throws(replica, 104, .66, 1500); SetAffect(replica, 8, () => { }); Bump(replica, 1.2, -.4); });
            Run(90);
            Expect("HookPullsAndSlams", GuestRows.Length == from + 1 && Push(GuestRows.Last()) == "0:1229,-410" && Hosted() == "1500" && Math.Abs(Off) < 1, $"row={GuestRows.Last()} host paid [{Hosted()}] end off={Off:0.##}");
        });
        Case("LooseEnemy", () =>
        {
            // BumpBoots (#35281) and HandHook (#35459) take three quarters of the resistance away for their bump. Mob.setElite (#1001)
            // gives every elite a resistance of at least 0.75.
            foreach (int rtt in Trips)
                foreach (var (what, strikes, elite, resist, item, speed) in new (string, bool, bool, double, Action, double)[] {
                    ("last kick on an elite", true, true, .75, () => { Throws(replica, 104, .66, 75); Loosen(replica); Bump(replica, 1, 0); }, 1 - .75 * .25),
                    ("hook on an elite", false, true, .75, () => { Loosen(replica); Throws(replica, 104, .66, 75); Bump(replica, 1.2, 0); }, 1.2 * (1 - .75 * .25)),
                    ("last kick", true, false, .6, () => { Throws(replica, 104, .66, 75); Loosen(replica); Bump(replica, 1, 0); }, 1 - .6 * .25 * .33),
                    ("a plain bump and a loose one", true, true, .75, () => { Bump(replica, .8, 0); Loosen(replica); Bump(replica, .8, 0); }, .8 * .25 + .8 * (1 - .75 * .25)) })
                {
                    Link(rtt, elite);
                    Fields<double>.Set(enemy, resist, "resist"); Fields<double>.Set(replica, resist, "resist");
                    double from = X(enemy);
                    OnGuest(() => { if (strikes) GuestHits(20); item(); });
                    Run(90);
                    double way = Whole(speed), back = Worst(Moves(trackX, from).Select(d => -d));
                    Expect("LooseEnemy", Math.Abs(X(enemy) - from - way) < 1 && Math.Abs(Off) < 1 && back <= 2, $"rtt={rtt} {what}: the host's enemy moved {X(enemy) - from:0.#} px instead of {way:0.#}, back={back:0.##} end off={Off:0.##}");
                }
        });
        Case("SlamValue", () =>
        {
            var read = Mod.GetType(ms.Namespace + ".CombatRecord")!.GetNestedType("Throw", Any)!;
            var valid = Mod.GetType(ms.Namespace + ".CombatRecord")!.GetMethods(Any).OrderBy(m => m.GetParameters().Length).Last(m => m.Name == "ValidTags");
            double worst = 0;
            foreach (double value in Enumerable.Range(1, 1023).Select(v => (double)v).Concat(new[] { .3, 1023.4, 1024.5, 2047, 99_999, 12_345_678, 33_521_664, 9e9 }))
                foreach (var (seconds, step) in new[] { (.5, .5), (.66, .66), (.8, 1.0), (1.7, 2.0), (9.0, 2.0) })
                {
                    uint tags = (uint)read.GetMethod("Pack", Any)!.Invoke(Activator.CreateInstance(read, 104, value, seconds, true), null)!;
                    var back = read.GetMethod("Read", Any)!.Invoke(null, new object[] { tags })!;
                    double got = (double)read.GetProperty("Value", Any)!.GetValue(back)!;
                    if (!(bool)valid.Invoke(null, valid.GetParameters().Length == 1 ? new object[] { tags } : new object[] { tags, 20L })! || (double)read.GetProperty("Seconds", Any)!.GetValue(back)! != step ||
                        value is >= 1 and <= 1023 && value % 1 == 0 && got != value) worst = double.NaN;
                    if (value is > 1023 and < 9e9) worst = Math.Max(worst, Math.Abs(got / value - 1));
                }
            Expect("SlamValue", worst < .001, $"exact up to 1023, then off by at most {worst:P3}");
        });
        foreach (int rtt in Trips)
            Case("PanHitsTheNext", () =>
            {
                // The Nunchuck Pan (#35647) throws an enemy into another one. Both take the slam, and the other one flies on.
                Link(rtt, twin: true);
                double near = X(twins.Guest);
                OnGuest(() => { GuestHits(20); Throws(replica, 105, .66, 50); Bump(replica, 1, 0); });
                double from = near;
                var second = new List<double>();
                for (int i = 0; i < 90; i++)
                {
                    foreach (var (seat, a, b) in new[] { (world.Host, enemy, twins.Host), (world.Client, replica, twins.Guest) })
                    {
                        Use(seat);
                        if (Math.Abs(X(a) - X(b)) < 20) { Touch(a, b); Touch(b, a); }
                    }
                    Run(1);
                    second.Add(X(twins.Guest));
                }
                double back = Worst(Moves(second, from).Select(d => -d));

                Expect("PanHitsTheNext", slams.Count == 2 && slams.All(s => s.Damage == 50) && slams.All(s => ReferenceEquals(s.Mob, enemy) || ReferenceEquals(s.Mob, twins.Host)) && back <= 2 && Worst(Moves(second, from)) < .4 * 24 + 2 &&
                    Math.Abs(Off) < 1 && Math.Abs(X(twins.Guest) - X(twins.Host)) < 1 && X(twins.Host) - near > 40,
                    $"rtt={rtt} slams={slams.Count} the other enemy flew {X(twins.Host) - near:0.#} px, back={back:0.##}, end off={Off:0.##} and {X(twins.Guest) - X(twins.Host):0.##}");
            });
        Case("HostThrowNoLocalBounce", () =>
        {
            // The host kicks. A keyframe tells of the affect, and the bounce comes with the pose.
            Walled(60);
            bool told = false, worn = false;
            OnHost(() => { Hit(Swing(20, null, world.Host.Hero), enemy); Throws(enemy, 104, .66, 75); Bump(enemy, 1, 0); });
            Run(90, () => { told |= clientPayload.Contains("104"); worn |= AffectsOf(replica).Contains(104); });
            Expect("HostThrowNoLocalBounce", told && !worn && !bumps.Any(b => ReferenceEquals(b.Mob, replica)) && Hosted() == "75" && Math.Abs(Off) < 1, $"told={told} worn={worn} end off={Off:0.##}");
        });
        Case("OwnThrowKeepsItsAffect", () =>
        {
            // Keyframes from before the kick name other affects. They must not take the guest's own one.
            Link(120);
            AffectsOf(enemy).Add(12);
            OnGuest(() => { GuestHits(20); Throws(replica, 104, .66, 75); Bump(replica, 1, 0); });
            Run(6);
            bool kept = AffectsOf(replica).Contains(104) && AffectsOf(replica).Contains(12);
            Run(80);
            Expect("OwnThrowKeepsItsAffect", kept && !AffectsOf(replica).Contains(104), $"kept={kept} at the end {string.Join(",", AffectsOf(replica))}");
        });
    }

    // ================= the partner's feedback and costs =================
    static readonly List<(Mob Mob, double Dx)> recoils = new();
    static bool Recoiled(Entity __instance, double __0) { recoils.Add(((Mob)__instance, __0)); return false; }
    static void Partner()
    {
        Case("PartnerRecoilOnly", () =>
        {
            foreach (var (left, dir, expected) in new (bool?, int, double)[] { (true, 1, 7), (false, 1, -7), (null, 1, -7), (null, -1, 7) })
            {
                Begin();
                Use(world.Client);
                recoils.Clear();
                Fields<double>.Set(replica, 0, "hitDistort");
                if (left is { } side) world.Client.Partner.cx = side ? 2 : 20;
                replica.dx = .5; replica.dy = -.25; replica.bdx = .125; replica.bdy = -.125;
                double x = X(replica), y = Y(replica);
                HostStrike(20); FlushStrikes(world.Host);
                ToGuest();
                Use(world.Client); replica.dir = dir;
                if (left == null) { ModEntry.clients[0] = null!; }
                Ms("RunClientIncomingFrameConsume", guest);
                Expect("PartnerRecoilOnly", recoils.SequenceEqual(new[] { (replica, expected) }) && Fields<double>.Get(replica, "hitDistort") == 1 &&
                    replica.dx == .5 && replica.dy == -.25 && replica.bdx == .125 && replica.bdy == -.125 && X(replica) == x && Y(replica) == y && AffectsOf(replica).Count == 0 &&
                    !nativeHits.Any(h => ReferenceEquals(h.Target, replica)), $"avatar on the left={left} dir={dir} recoil={string.Join(",", recoils.Select(r => r.Dx))} squash={Fields<double>.Get(replica, "hitDistort")}");
            }
        });
        Case("PartnerRecoilOnly", () =>
        {
            Begin();
            Use(world.Client); recoils.Clear();
            HostStrike(3); HostStrike(4); HostFrame(); ToGuest(); GuestFrame();
            Strike(20); Round();
            Expect("PartnerRecoilOnly", recoils.Count == 2, "one for every strike of the partner, and an own hit has its native one, recoils=" + recoils.Count);
        });
        Case("PartnerDotNoRecoil", () =>
        {
            Begin();
            Use(world.Client); recoils.Clear();
            Fields<double>.Set(replica, 0, "hitDistort");
            HostStrike(4, a => Dot(a, 3)); HostFrame(); ToGuest(); GuestFrame();
            Expect("PartnerDotNoRecoil", recoils.Count == 0 && Fields<double>.Get(replica, "hitDistort") == 0 && effects.Contains("flash"));
        });
    }

    static void PushAllocations() => Case("PushNoAllocations", () =>
    {
        Link(120);
        hostWalk = -.05;
        OnGuest(() => { GuestHits(20); Bump(replica, .5, 0); });
        Run(6);
        Use(world.Client);
        var draw = ms.GetNestedType("ClientMobDraw", Any)!.GetMethod("Find", Static)!.Invoke(null, new object[] { replica })!;
        var type = draw.GetType();
        var open = type.GetMethod("Open", Inst, null, new[] { typeof(long), typeof(double), typeof(double), typeof(double), typeof(double) }, null)!.CreateDelegate<Action<long, double, double, double, double>>(draw);
        var settle = type.GetMethod("SettlePushes", Static)!.CreateDelegate<Action<long, bool, ulong>>();
        var follow = type.GetMethod("FollowPushes", Inst)!.CreateDelegate<Func<double, double, double, double, double, ValueTuple<double, double>>>(draw);
        var step = typeof(PetDamageChecks).GetMethod(nameof(Stepping), Static)!.MakeGenericMethod(type.GetNestedType("StepStart", Any)!).Invoke(null, new[] { draw });
        var run = (Action)step!;
        long number = 1000;
        double frame = 6000, sum = 0;
        void Frame()
        {
            open(++number, .5, -.2, 0, 1);
            for (int i = 0; i < 4; i++) { run(); frame += 2; sum += follow(frame, 1.5, 0, 0, .4).Item1; }
            settle(number - 1, true, (ulong)((frame - 6) * 1024));
            settle(number - 6, false, 0);
        }
        for (int i = 0; i < 256; i++) Frame();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; i++) Frame();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Expect("PushNoAllocations", bytes == 0 && sum != 0 && PushCount(replica) > 0, $"bytes={bytes} in 4096 pushes with 4 steps each, entries={PushCount(replica)}");
    });
    delegate T Begins<T>();
    delegate void Ends<T>(in T start);
    static Action Stepping<T>(object draw)
    {
        var begin = draw.GetType().GetMethod("BeginStep", Inst)!.CreateDelegate<Begins<T>>(draw);
        var end = draw.GetType().GetMethod("EndStep", Inst)!.CreateDelegate<Ends<T>>(draw);
        return () => { var start = begin(); end(start); };
    }

    static void InstallImpulse()
    {
        FieldsOn(typeof(Entity), "easeSpritePos lastSprX lastSprY hitDistort");
        FieldsOn(typeof(Mob), "_infos");
        FieldsOn(typeof(Level), "accu");
        Replace(typeof(Entity).GetMethods().Single(m => m.Name == "setPosCase"), nameof(SetPosCase));
        Replace(typeof(Entity).GetMethods().Single(m => m.Name == "setPosPixel"), nameof(SetPosPixel));
        Replace(typeof(Entity).GetMethod("bump"), nameof(ProxyBump));
        Replace(typeof(Entity).GetMethod("recoil"), nameof(Recoiled));
        resistOf = Resist;
        FieldsOn(typeof(OldSkill), "owner id chargeF attackAnimDone fxAnimStartF");
        FieldsOn(typeof(OldMobSkill), "interruptIfCannotUseAnymore");
        FieldsOn(typeof(Skill), "owner id");
        applyHook = (a, m, native) =>
        {
            void Body() { native(); if (m.life > 0) nature?.Invoke(m); }
            var target = Blank<AttackTargetImpl>();
            target.parent = m;
            if (Route<Hook_AttackTargetImpl.hook_applyHit>("Hook_AttackTargetImpl.applyHit") is { } route) route((_, _) => Body(), target, a); else Body();
        };
        if (Mod.GetType(ms.Namespace + ".HostStrikes")?.GetMethod("Give", Any) is { } give)
            patches.Patch(give, transpiler: new HarmonyMethod(typeof(PetDamageChecks), nameof(RouteGifts)));
        strikeTouch = Route<Hook_Mob.hook_onTouch>("Hook_Mob.onTouch");
        NetNode.WireMobFloor = static (_, _) => 1;
    }

    public static int HitImpulseTests()
    {
        Install();
        InstallOwnership();
        InstallVerdicts();
        InstallImpulse();
        popNumber = PopNumber;
        Unit();
        if (!predicts) { Console.WriteLine($"HitImpulse prediction=off cases={passed + failed} failures={failed}"); return failed; }
        Capture();
        OnHostSeat();
        Motion();
        Slam();
        Partner();
        PushAllocations();
        Console.WriteLine($"HitImpulse mask={(mask ? "on" : "off")} cases={passed + failed} failures={failed}");
        return failed;
    }
}
