using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using DeadCellsMultiplayerMod;
using Entity = dc.Entity;
using dc.en;
using dc.libs.heaps.slib;
using Sprite = dc.h2d.Object;

public static partial class MobDrawChecks
{
    private static readonly Type ms = MobDrawNative.Sync, node = typeof(NetNode);
    private static readonly Type binary = node.Assembly.GetType("DeadCellsMultiplayerMod.MobWireBinary", true)!;
    private static readonly Type codec = node.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec", true)!;
    private static readonly Type session = node.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession", true)!;
    private const BindingFlags Any = MobDrawNative.Any;
    private static Mob mob = null!;
    private static Entity target = null!;
    private static NetNode net = null!;
    private static dc.pr.Level level = null!;
    private static long now;
    private static int passed;
    private static bool baseline;
    private static int moveSnapshots;
    private static readonly Action before = typeof(PlayerTint).GetMethod("BeforeRender", Any)!.CreateDelegate<Action>();
    private static readonly Action after = typeof(PlayerTint).GetMethod("AfterRender", Any)!.CreateDelegate<Action>();
    private static readonly object receiver = RuntimeHelpers.GetUninitializedObject(ms);
    private static readonly Action<Hook_Mob.orig_fixedUpdate, Mob> fixedHook =
        ms.GetMethod("Hook_Mob_fixedupdate", Any)!.CreateDelegate<Action<Hook_Mob.orig_fixedUpdate, Mob>>(receiver);
    private static double nativeX, nativeY;
    private static bool updateLast;
    private static readonly Hook_Mob.orig_fixedUpdate nativeStep = m => MobDrawNative.NativeStep(m, nativeX, nativeY, updateLast);

    private static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static object? Call(Type t, string name, object? receiver, params object?[] args) =>
        t.GetMethod(name, Any)!.Invoke(receiver, args);
    private static object? M(string name, params object?[] args) => Call(ms, name, null, args);
    private static object DrawBinding() => Call(ms.GetNestedType("ClientMobDraw", Any)!, "Find", null, mob)!;
    private static FieldInfo Field(string name) => ms.GetField(name, Any)!;
    private static IDictionary Map(string name) => (IDictionary)Field(name).GetValue(null)!;
    private static double X(Entity e) => (e.cx + e.xr) * 24;
    private static double Y(Entity e) => (e.cy + e.yr) * 24;
    private static long Ms(double time) => Stopwatch.Frequency + (long)Math.Round(time * Stopwatch.Frequency / 1000);
    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
    private static void Near(double actual, double expected, string what) =>
        Assert(Math.Abs(actual - expected) < .00001, $"{what}: actual {actual:R}, expected {expected:R}");
    private static double Step((double x, double y) a, (double x, double y) b) =>
        Math.Sqrt(Math.Pow(b.x - a.x, 2) + Math.Pow(b.y - a.y, 2));
    private static void Pass(string name) { ++passed; Console.WriteLine("PASS " + name); }

    private static void Setup(bool gravity, Mob? enemy = null, bool keepSession = false)
    {
        foreach (string name in new[] {"clientMobTargets","clientLastAcceptedHostPositionFrameBySyncId","IdToMob","MobToId",
            "trackedMobIndices","hostLastSentMobStatesBySyncId","hostMobTypeBySyncId"}) Map(name).Clear();
        (ms.GetField("clientAnimEdges", Any)?.GetValue(null) as IDictionary)?.Clear(); // since B55
        ((IList)Field("trackedMobs").GetValue(null)!).Clear();
        if (ms.GetNestedType("ClientMobDraw", Any) is {} bindingType) Call(bindingType, "Reset", null);
        ((HashSet<Mob>)Field("clientActiveNetworkAttackMobs").GetValue(null)!).Clear();
        ModEntry.me = null!;
        Array.Clear(ModEntry.clients);
        MobDrawNative.Boss = false;
        MobDrawNative.InterpolationAlpha = .5;
        MobDrawNative.VerticalSync = false;
        now = Ms(0);
        moveSnapshots = 0;
        level = Blank<dc.pr.Level>(); level.ftime = 10;
        Field("currentLevel").SetValue(null, level);
        Field("s_levelIdentityToken").SetValue(null, 7);
        Field("s_levelIdentityReady").SetValue(null, true);
        if (!keepSession)
        {
            net = Blank<NetNode>();
            node.GetField("ID", Any)!.SetValue(net, 2);
            node.GetField("_role", Any)!.SetValue(net, Enum.Parse(node.Assembly.GetType("NetRole")!, "Client"));
            node.GetField("_useSteamTransport", Any)!.SetValue(net, true); // IsAlive without a socket or SDK
            node.GetField("_cts", Any)!.SetValue(net, new CancellationTokenSource());
            node.GetField("_sync", Any)!.SetValue(net, new object());
            foreach (string name in new[] {"_pendingMobMoves","_pendingMobStates"})
            {
                var f = node.GetField(name, Any)!;
                f.SetValue(net, Activator.CreateInstance(f.FieldType, Any, null, new object[]{128}, null));
            }
            session.GetProperty("NetRef", Any)!.SetValue(null, net);
        }
        mob = enemy ?? Blank<Mob>();
        mob.life = mob.maxLife = 100;
        mob.visible = mob.isOnScreen = true;
        mob.hasGravity = gravity; mob._level = level;
        mob.easeSpritePos = true;
        mob.spr = Blank<HSprite>(); mob.spr.visible = true;
        var parent = Blank<Sprite>(); parent.matA = parent.matD = 1;
        mob.spr.parent = parent;
        mob.setPosPixel(47, 100);
        target = Blank<Entity>(); target.setPosPixel(48, 100);
        Map("IdToMob")[3] = mob; Map("MobToId")[mob] = 3;
        Map("trackedMobIndices")[mob] = 0;
        ((IList)Field("trackedMobs").GetValue(null)!).Add(mob);
        Frame(false);
    }

    private static void Wire(string line)
    {
        Assert((bool)Call(node, "TryHandleMobTrafficLineCore", net, line.TrimEnd(), null, false, null)!, "unhandled wire");
    }
    private static string BinaryLine(NetNode.MobStateSnapshot state)
    {
        object?[] a = {new[]{state}, null};
        Assert((bool)Call(binary, "TryBuildMobStatesBinary", null, a)!, "state encoding");
        return "MOBSTATE2|" + Convert.ToBase64String((byte[])a[1]!);
    }
    private static void State(double frame, double x, double y, int generation = 7, string anim = "walk", int life = 100)
    {
        Wire(BinaryLine(new NetNode.MobStateSnapshot(3,x,y,1,life,100,anim,"","",generation,frame,0,0)));
        Assert(net.TryConsumeMobStates(out var list), "state dequeue");
        M("ApplyIncomingHostMobStates",list);
    }
    // The text row of protocols up to 113 B54. A node without the epoch gate still replays it.
    private static string MoveText(NetNode.MobMoveSnapshot m) => FormattableString.Invariant(
        $"MOBMOVE|{m.Index},{m.X},{m.Y},{m.Dir},{m.Generation},{m.AnimPayload},{m.Time},{m.Dx},{m.Dy}\n");
    private static void Move(double frame, double x, double y, int generation = 7, string anim = "walk", bool drain = true)
    {
        var moves = new[] {new NetNode.MobMoveSnapshot(3,x,y,1,anim,generation,frame,0,0)};
        Wire(MoveText(moves[0]));
        if (!drain) return;
        Assert(net.TryConsumeMobMoves(out var list), "move dequeue");
        M("ApplyIncomingHostMobMoves",list);
    }
    private static void Fixed(double dx = .25, double? dy = null, bool refresh = true)
    {
        level.accu = 0;
        RunFixed(mob, dx, dy ?? (mob.hasGravity ? 0 : .125), refresh);
    }

    private static void RunFixed(Mob enemy, double dx, double dy, bool refresh = true)
    {
        nativeX = dx;
        nativeY = dy;
        updateLast = refresh;
        fixedHook(nativeStep, enemy);
    }

    private static (double x, double y) Raw()
    {
        MobDrawNative.SpriteUpdate(mob);
        mob.spr.syncPos();
        return (mob.spr.absX, mob.spr.absY);
    }
    private static (double x, double y) Frame(bool draw)
    {
        var (x, y) = Raw();
        if (!draw) return (0,0);
        before();
        try
        {
            var vertex = MobDrawNative.Submit(mob.spr);
            return (vertex.x - x, vertex.y - y);
        }
        finally { after(); Near(mob.spr.absX,x,"restored X"); Near(mob.spr.absY,y,"restored Y"); }
    }

    private static (double x, double y) Presented()
    {
        var (dx, dy) = Frame(true);
        return (mob.spr.absX + dx, mob.spr.absY + dy);
    }
    private static void Prime()
    {
        before(); after();
        State(10,47,100);
        Fixed();
        Move(11,48,100); Fixed();
        if (!baseline) { before(); after(); }
        now += Stopwatch.Frequency / 1000;
        Move(12,58,105); Fixed();
    }

    private static string Gameplay()
    {
        // Probe on both sides of an actual collider cell boundary, and resolve/apply a host hit.
        var hit = new NetNode.MobHit(1,3,93,X(mob),Y(mob),"",7);
        var miss = new NetNode.MobHit(1,3,93,(mob.cx+1)*24+.01,Y(mob),"",7);
        Assert((bool)M("MobHitQuantizedPositionCloseEnoughLocked",mob,hit)!, "hit at collider");
        Assert(!(bool)M("MobHitQuantizedPositionCloseEnoughLocked",mob,miss)!, "neighbour cell");
        Assert(ReferenceEquals(M("ResolveMobFromHitLocked",hit),mob), "selected victim");
        var apply = ms.GetMethod("ApplyIncomingMobHits", Any, null,
            new[]{typeof(IReadOnlyList<NetNode.MobHit>),typeof(bool)},null)!;
        apply.Invoke(null, new object[]{new[]{hit},false});
        Assert(mob.life == 93, "applied hit HP");
        M("TrySetMobAttackTargetsExact",mob,target,0,false);
        Assert(ReferenceEquals(mob.aTarget,target) && ReferenceEquals(mob.nemesisTarget,target), "attack/nemesis target");
        var priority = Enum.Parse(ms.GetNestedType("HostMobSyncPriority", Any)!, "Active");
        object?[] delta = {mob, 3, false, null, null, null, priority, "walk"};
        string deltaWire = "suppressed";
        if ((bool)M("TryBuildHostMobDeltaSnapshot", delta)!)
        {
            if ((bool)delta[3]!) deltaWire = BinaryLine((NetNode.MobStateSnapshot)delta[4]!);
            else
            {
                var moves = new[]{(NetNode.MobMoveSnapshot)delta[5]!};
                deltaWire = MoveText(moves[0]);
                moveSnapshots++;
            }
        }
        object?[] snapshot = {mob,3,true,null,null,null,priority,"walk"};
        Assert((bool)M("TryBuildHostMobDeltaSnapshot",snapshot)! && (bool)snapshot[3]!, "outbound keyframe");
        var state = (NetNode.MobStateSnapshot)snapshot[4]!;
        var flags = ms.GetNestedType("ClientMobDirtyFlags", Any)!;
        object?[] affect = {mob, 3, Enum.Parse(flags, "ForceAffect"), null};
        object?[] visibility = {net, mob, 3, Enum.Parse(flags, "ForceDraw"), null};
        Assert((bool)M("TryBuildClientAffectStateUpdate", affect)!, "client affect snapshot");
        Assert((bool)M("TryBuildClientDrawUpdate", visibility)!, "client draw snapshot");
        var encodeDraw = codec.GetMethod("BuildMobDrawLine", Any, null, new[]{typeof(IReadOnlyList<NetNode.MobDraw>)}, null)!;
        var clientDraw = encodeDraw.Invoke(null, new object[]{new[]{(NetNode.MobDraw)visibility[4]!}});
        Near((double)M("GetSyncX",mob)!, mob.spr.x, "sync reads sprite X");
        Near((double)M("GetSyncY",mob)!, mob.spr.y, "sync reads sprite Y");
        var native = FormattableString.Invariant($"{mob.cx},{mob.xr:R},{mob.cy},{mob.yr:R},{mob.dx:R},{mob.dy:R},{mob.dir},{mob.life}");
        return string.Join("|", native, deltaWire, BinaryLine(state), BinaryLine((NetNode.MobStateSnapshot)affect[3]!), clientDraw);
    }

    private static (string gameplay, string sync) Track(int fps, bool ground, bool draw, out int shifted)
    {
        Setup(ground);
        Prime();
        Offset();
        double trackCenter = X(mob);
        var trace = new StringBuilder();
        var sync = new StringBuilder();
        shifted = 0;
        (double x, double y) previous = default;
        for (int i=0; i<48; i++)
        {
            now=Ms(2 + 1000.0*i/fps); level.ftime++;
            Move(20+i, trackCenter + (i%16<=8 ? i%16 : 16-i%16)*2, ground ? 100 : 102+i%5);
            Fixed();
            var raw = Raw();
            if (draw) before();
            try
            {
                var vertex=MobDrawNative.Submit(mob.spr);
                var px=vertex.x-raw.Item1; var py=vertex.y-raw.Item2;
                if (draw && i > 0) Assert(Step(previous, vertex) < 6 + 165.0 / fps, "submitted track step");
                previous = vertex;
                if (px!=0 || py!=0) shifted++;
                if (ground) Near(py,0,"grounded Y");
                trace.AppendLine(Gameplay());
                sync.AppendLine(FormattableString.Invariant($"{mob.spr.x:R},{mob.spr.y:R}"));
            }
            finally { if (draw) after(); }
            Near(mob.spr.absX,raw.Item1,"after draw X"); Near(mob.spr.absY,raw.Item2,"after draw Y");
        }
        Assert(moveSnapshots > 0, "track did not exercise the outbound move codec");
        return (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trace.ToString()))),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sync.ToString()))));
    }

    private static void Initialize()
    {
        MobDrawNative.Install();
        var hub=node.Assembly.GetType("TwinCells.Platform.HookHub",true)!;
        var network=Enum.Parse(node.Assembly.GetType("TwinCells.Platform.ModuleId",true)!,"Network");
        Call(hub,"Begin",null,network);
        MobMoveQueuePatch.Install();
        Call(hub,"Commit",null,network);
        ms.GetNestedType("ClientMobDraw",Any)?.GetField("Clock",Any)!.SetValue(null,(Func<long>)(()=>now));
    }

    public static void Run(bool control, bool regressions)
    {
        baseline=control;
        Initialize();
        if (regressions) { Regressions(); return; }
        foreach (int fps in new[] {30,60,144,240})
            foreach (bool ground in new[]{true,false})
            {
                var plain=Track(fps,ground,false,out _);
                var visual=Track(fps,ground,true,out int count);
                Assert(plain==visual && (baseline ? count==0 : count>0),"divergent gameplay or inactive draw");
                Console.WriteLine($"TRACE fps={fps} ground={ground} frames=48 sha256={plain.gameplay}");
                Pass($"collider, hit HP, victim, target, facing and wire during draw; shifted={count}");
            }
        if (!baseline) { Edges(); Regressions(); }
        Console.WriteLine($"MOB-DRAW PASS cases={passed} baseline={baseline}");
    }

    private static void Regressions()
    {
        var failures = new List<string>();
        void Check(string name, Action test)
        {
            Setup(false); Prime(); Raw();
            try { test(); Pass(name); }
            catch (Exception ex) { failures.Add(name); Console.WriteLine("FAIL " + name + " | " + ex.GetBaseException().Message); }
        }
        Check("B11 WORLD W08 newest position keeps the last explicit animation and reset", () =>
        {
            NetNode.MobStateSnapshot Packet(int gen, int tick, string anim, string state) =>
                new(3, tick + 40, 100, 1, 120 - tick, 100, anim, "", state, gen, tick, 0, 0);
            void Apply(params NetNode.MobStateSnapshot[] batch) => M("ApplyIncomingHostMobStates", (object)batch);
            object Read(string field)
            {
                var target = Map("clientMobTargets")[mob]!;
                return target.GetType().GetField(field, Any)!.GetValue(target)!;
            }
            Apply(Packet(7, 20, "idle", "old"));
            Assert((string)Read("StatePayload") == "old", "missing starting state");
            Apply(Packet(7, 21, "run", ""), Packet(7, 22, "", "~"),
                Packet(6, 23, "obsolete", "wrong"), Packet(7, 24, "", ""));
            Assert((int)Read("Life") == 96 && (double)Read("X") == 64, "stale health or position");
            Assert((string)Read("StatePayload") == "" && (string)Read("AnimPayload") == "run",
                $"lost delta state={Read("StatePayload")} anim={Read("AnimPayload")}");
        });
        Check("B11 WORLD W10 unsent last move stays eligible at the next interval", () =>
        {
            var priority = Enum.Parse(ms.GetNestedType("HostMobSyncPriority", Any)!, "Active");
            object?[] snapshot = {mob, 3, true, null, null, null, priority, "walk"};
            Assert((bool)M("TryBuildHostMobDeltaSnapshot", snapshot)! && (bool)snapshot[3]!, "initial state");
            Map("hostLastSendFrameBySyncId")[3] = level.ftime;
            mob.setPosPixel(64, 105);
            level.ftime += .25;
            object?[] delta = {mob, 3, false, null, null, null, priority, "walk"};
            Assert(!(bool)M("IsHostMobMoveDue", mob, 3)!, "move should be delayed");
            bool early = (bool)M("TryBuildHostMobDeltaSnapshot", delta)!;
            Assert(!(bool)delta[3]!, "move only");
            level.ftime += 12;
            Assert((bool)M("IsHostMobMoveDue", mob, 3)!, "move should be due");
            Assert((bool)M("TryBuildHostMobDeltaSnapshot", delta)! && !(bool)delta[3]!, "final MOVE suppressed");
            Assert(!early && ((NetNode.MobMoveSnapshot)delta[5]!).X == 64, "incorrect throttled position");
            M("RecordHostMobSendFrame", 3);
            Assert(!(bool)M("TryBuildHostMobDeltaSnapshot", delta)!, "committed stop resent");
            Map("hostLastSendFrameBySyncId").Remove(3);
        });
        Check("B1 scene sync uses the eased pivot and contact spends the shader offset", () =>
        {
            Offset();
            var body = mob.spr;
            var raw = Raw();
            double spends = Counter("ContactSpends");
            before();
            try
            {
                body.syncPos();
                Assert((body.absX, body.absY) == raw, "scene sync observed the visual residual");
                _ = Gameplay();
                var vertex = MobDrawNative.Submit(body);
                Assert(vertex != raw, "vertex handoff missed the residual");
                bool called = false;
                Call(ms,"Hook_Mob_onTouch",RuntimeHelpers.GetUninitializedObject(ms),
                    (dc.en.Hook_Mob.orig_onTouch)((m,e) =>
                    {
                        called = true;
                        Assert((m.spr.absX, m.spr.absY) == raw, "native contact observed the residual");
                         Assert(MobDrawNative.Submit(m.spr) == raw && OffsetState() == (0,0,0), "contact did not spend the offset");
                    }),mob,target);
                Assert(called, "native callback skipped");
                Near(Counter("ContactSpends") - spends, 1, "contact spends");
            }
            finally { after(); }
        });
        Check("B2 first-axis and unlink faults isolate gameplay, clear Y, restore another mob and retry", () =>
        {
            ForceOffset(mob, -20, -8);
            var body = mob.spr;
            var raw = Raw();
            var other = Blank<Mob>();
            other.life = 100; other.visible = other.isOnScreen = true;
            other.easeSpritePos = true;
            other.spr = Blank<HSprite>(); other.spr.visible = true;
            other.setPosPixel(10,10); other.spr.syncPos();
            Map("IdToMob")[4] = other; Map("MobToId")[other] = 4;
            Map("clientMobTargets")[other] = Map("clientMobTargets")[mob];
            var bindingType = ms.GetNestedType("ClientMobDraw", Any)!;
            Accept(other, 4, 12);
            ForceOffset(other, -20, 0);
            now += Stopwatch.Frequency / 1000;
            other.setPosPixel(18,18); other.spr.syncPos();
            before();
            Assert(MobDrawNative.Submit(body) != raw && MobDrawNative.Submit(other.spr) != (18,18), "inactive submission");
            var pending = body.shaders;
            MobDrawNative.FaultUniform(body);
            var originalOffset = MobDrawNative.Uniform!;
            MobDrawNative.UnlinkFaultOwner = body;
            MobDrawNative.FailRestoreX = MobDrawNative.FailUnlink = true;
            try { after(); }
            finally
            {
                MobDrawNative.FailRestoreX = MobDrawNative.FailUnlink = false;
                MobDrawNative.UnlinkFaultOwner = null;
            }
            Assert((body.absX, body.absY) == raw, "axis restore failure leaked the mob matrix");
            Assert(other.spr.shaders == null && MobDrawNative.Submit(other.spr) == (18,18),"other mob missed cleanup");
            Assert(pending != null && ReferenceEquals(pending, body.shaders), "unlink failure was not exercised");
            Near(originalOffset.y, 0, "second axis after failed first write");
            before();
            try { Assert(body.shaders == null && MobDrawNative.Submit(body) == raw, "cleanup record lost"); }
            finally { after(); }
        });
        Check("B2 PlayerTint restores RGB when EndMobDraw throws", () =>
        {
            before();
            var color = Blank<dc.h3d.Vector>(); color.x = color.y = color.z = .125;
            var slots = (Array)typeof(PlayerTint).GetField("Slots",Any)!.GetValue(null)!;
            var slot = Activator.CreateInstance(slots.GetType().GetElementType()!)!;
            slot.GetType().GetField("Color")!.SetValue(slot,color);
            foreach (var field in new[]{"R","G","B"}) slot.GetType().GetField(field)!.SetValue(slot,.75);
            slots.SetValue(slot,0);
            typeof(PlayerTint).GetField("Used",Any)!.SetValue(null,1);
            MobDrawNative.FailEnd = true;
            try { after(); }
            finally { MobDrawNative.FailEnd = false; }
            bool restored = (color.x,color.y,color.z) == (.75,.75,.75);
            before(); after();
            Assert(restored, "mob cleanup suppressed colour restoration");
        });
        Check("B3 registry 3 -> 4 -> 3 between draws", () =>
        {
            Offset();
            Assert(Frame(true) != (0,0), "inactive before rebind");
            M("TryRebindTrackedMobSyncIdLocked",mob,4);
            Assert((int)Map("MobToId")[mob]! == 4,"first rebind did not happen");
            M("TryRebindTrackedMobSyncIdLocked",mob,3);
            Assert(ReferenceEquals(Map("IdToMob")[3],mob),"second rebind did not happen");
            Assert(Frame(true) == (0,0) && DrawBinding() == null,"round-trip retained the old residual");
        });
        Check("B3 temporary sleep/teleport detach retains NetId and cuts smoothing", () =>
        {
            Offset();
            Assert(Frame(true) != (0,0), "inactive before detach");
            var old = DrawBinding();
            M("DetachTrackedMobForTemporaryUnregisterLocked",mob);
            Assert((int)Map("MobToId")[mob]! == 3 && ReferenceEquals(Map("IdToMob")[3],mob),"lost NetId");
            Assert(Frame(true) == (0,0) && DrawBinding() == null,"temporary detach retained the old residual");
            Move(21,X(mob),Y(mob)); Fixed(0,0);
            Assert(!ReferenceEquals(old, DrawBinding()) && Frame(true) == (0,0),"first packet reused detached history");
        });
        Check("B3 displaced owner loses the draw record immediately", () =>
        {
            var replacement = Blank<Mob>(); replacement._level=level;
            M("TryRebindTrackedMobSyncIdLocked",replacement,3);
            Assert(ReferenceEquals(Map("IdToMob")[3],replacement) && !Map("MobToId").Contains(mob),"old owner still mapped");
            Assert(DrawBinding() == null, "displaced owner kept the old record");
        });
        Check("cached Outline redraw after contact", () => CachedRedraw(redraw =>
            Call(ms, "Hook_Mob_onTouch", RuntimeHelpers.GetUninitializedObject(ms),
                 (dc.en.Hook_Mob.orig_onTouch)((m, e) => redraw()), mob, target)));
        Check("cached Outline redraw after registry reset", () => CachedRedraw(redraw =>
        {
            M("ResetMobTrackingStateLocked");
            redraw();
        }));
        Check("failed Y clear neutralizes the cached Outline redraw", () =>
        {
            var binding = DrawBinding();
            dc.h3d.Vector? originalOffset = null;
            CachedRedraw(redraw =>
            {
                MobDrawNative.FaultUniform(mob.spr);
                originalOffset = MobDrawNative.Uniform;
                MobDrawNative.FailSecondAxis = true;
                try
                {
                    Call(binding.GetType(), "Cut", binding);
                    Assert(!MobDrawNative.FailSecondAxis, "Y write did not fault before redraw");
                    redraw();
                }
                finally { MobDrawNative.FailSecondAxis = false; }
            });
            Near(originalOffset!.y, 0, "outer exit did not retry the failed Y clear");
            ForceOffset(mob,-20,0);
            Assert(ReferenceEquals(binding, DrawBinding()) && Frame(true) == (0,0), "faulted binding applied a new offset");
        });
        Check("mob frame retries a failed unlink even when rendering stops", RetryOnMobFrame);
        if (failures.Count != 0) throw new InvalidOperationException("mob draw regression failures=" + failures.Count);
    }

    private static void RetryOnMobFrame()
    {
        Offset();
        var netRef = session.GetProperty("NetRef", Any)!;
        var receiver = (ModCore.Events.Interfaces.Game.IOnFrameUpdate)RuntimeHelpers.GetUninitializedObject(ms);
        var body = mob.spr;
        var binding = DrawBinding();
        try
        {
            before();
            try
            {
                Assert(body.shaders != null, "first draw has no material");
                MobDrawNative.UnlinkFaultOwner = body;
                MobDrawNative.FailUnlink = true;
            }
            finally { after(); }
            Assert(body.shaders != null, "failed unlink was not exercised");

            netRef.SetValue(null, null); // The mob frame returns before packet work.
            int faults = MobDrawNative.UnlinkFaults;
            receiver.OnFrameUpdate(1.0 / 60);
            int retries = MobDrawNative.UnlinkFaults - faults;
            MobDrawNative.FailUnlink = false;
            receiver.OnFrameUpdate(1.0 / 60);
            Assert(ReferenceEquals(binding, DrawBinding()), "registry reset hid the pending unlink");
            Assert(body.shaders == null, $"material still linked, retries on first mob frame={retries}");
            Assert(retries == 1, $"expected one attempt on the faulting mob frame, got {retries}");
        }
        finally
        {
            MobDrawNative.FailUnlink = false;
            MobDrawNative.UnlinkFaultOwner = null;
            netRef.SetValue(null, net);
        }
    }

    private static void CachedRedraw(Action<Action> changeAndRedraw)
    {
        ForceOffset(mob, -20, -8);
        var body = mob.spr;
        var raw = Raw();
        var outline = MobDrawNative.BootOnly ? (dc.shader.Outline)MobDrawNative.List(typeof(dc.shader.Outline))!.s : Blank<dc.shader.Outline>();
        outline.priority = -1;
        if (!MobDrawNative.BootOnly) outline.instance = Blank<dc.hxsl.ShaderInstance>();
        var head = new dc.hxsl.ShaderList(outline, null);
        body.shaders = head;
        var context = new MobDrawNative.CachedRenderContext();
        before();
        try
        {
            var first = context.Submit(body, isRelative: false);
            var material = head.next;
            Assert(material != null && first.x != raw.x && first.y != raw.y, "first draw missed the two-axis offset");
            bool submitted = false;
            void Redraw()
            {
                var vertex = context.Submit(body, isRelative: false);
                Assert(vertex == raw, $"unexpected cached vertex {vertex}");
                Assert(context.ProgramBuilds == 1, "same-flags redraw rebuilt the program");
                Assert(ReferenceEquals(head.next, material), "material unlinked before render exit");
                submitted = true;
            }
            before();
            try { changeAndRedraw(Redraw); }
            finally { after(); }
            Assert(submitted, "callback skipped the immediate redraw");
            Redraw(); // The outer render is still using this context.
        }
        finally { after(); }
        Assert(ReferenceEquals(body.shaders, head) && head.next == null, "outer exit did not restore the Outline chain");
    }

    private static void Edges()
    {
        foreach (int fps in new[] {30, 60, 144, 240})
        {
            Setup(false); Prime();
            CheckDrain(fps);
            Pass($"overlapping corrections and render-only catch-up at {fps} FPS");
        }

        foreach(string cut in new[]{"teleport","sleep","wake","hidden","offscreen",
            "death","rebind","generation","session","sprite","hidden sprite","reparent","fallback"})
        {
            Setup(false); Prime();
            Offset();
            Assert(Frame(true)!=(0,0),"control was inactive before "+cut);
            switch(cut)
            {
                case "teleport": Move(13,1200,300,anim:"blink"); Fixed(); Fixed(); break;
                case "sleep": mob.isOutOfGame=true; Fixed(); break;
                case "wake": mob.lastOutOfGame=true; Fixed(); break;
                case "hidden": mob.hidden=true; break;
                case "offscreen": mob.isOnScreen=false; break;
                case "death": mob.life=0; break;
                case "rebind": Map("IdToMob")[3]=Blank<Mob>(); break;
                case "generation": Field("s_levelIdentityToken").SetValue(null,8); break;
                case "session": session.GetProperty("NetRef",Any)!.SetValue(null,null); break;
                case "sprite": var replacement=Blank<HSprite>();replacement.visible=true;mob.spr=replacement; break;
                case "hidden sprite": mob.spr.visible=false; break;
                case "reparent": mob.spr.parent=Blank<Sprite>(); break;
                case "fallback": MobDrawNative.FailPlacement=true;
                    try { M("ApplyInterpolatedState",mob); } finally { MobDrawNative.FailPlacement=false; } break;
            }
            Assert(Frame(true)==(0,0),"smoothing crossed "+cut);
            Pass("bypass "+cut);
        }

        foreach (string route in new[]{"unlabelled force", "flyer hard snap", "floor", "boss",
            "charging", "local skill", "contact", "touch", "native burst", "stale blink", "blink drift"})
        {
            Setup(route == "floor"); Prime();
            if (route is "contact" or "touch") Offset();
            Presented();
            now += route == "native burst" ? Stopwatch.Frequency : Stopwatch.Frequency / 60;
            double warps = Counter("Warps"), floorOverflow = Counter("FloorOverflowCount"), armed = Counter("ArmedOverflowCount");
            switch (route)
            {
                case "unlabelled force": Move(13, 1200, 100); Fixed(); break;
                case "flyer hard snap": MobDrawNative.NativeStep(mob,-400,600); Fixed(0,0); break;
                case "floor": MobDrawNative.NativeStep(mob,58-X(mob),165-Y(mob)); Fixed(0,0); Assert(Y(mob)<105,"native floor recovery"); break;
                case "boss": MobDrawNative.Boss = true; Move(13, 170, 140); Fixed(); break;
                case "charging":
                    ((HashSet<Mob>)Field("clientActiveNetworkAttackMobs").GetValue(null)!).Add(mob);
                    Move(13, X(mob)+78, Y(mob)+16); Fixed(0,0); break;
                case "local skill":
                    var skill = typeof(Mob).GetProperty("queuedSkill")!;
                    skill.SetValue(mob, RuntimeHelpers.GetUninitializedObject(skill.PropertyType));
                    Move(13, X(mob)+78, Y(mob)+16); Fixed(0,0); break;
                case "contact":
                    Call(ms, "Hook_Mob_contactAttack", RuntimeHelpers.GetUninitializedObject(ms),
                        (dc.en.Hook_Mob.orig_contactAttack)((m,e) => m.setPosPixel(90,140)), mob, target);
                    break;
                case "touch":
                    Call(ms, "Hook_Mob_onTouch", RuntimeHelpers.GetUninitializedObject(ms),
                        (dc.en.Hook_Mob.orig_onTouch)((m,e) => m.setPosPixel(90,140)), mob, target);
                    break;
                case "native burst": mob.setPosPixel(90,140); break; // no new packet or fixed update
                case "stale blink": Move(20, 1200, 100, anim:"blink"); Fixed(); break;
                case "blink drift": mob.setPosPixel(-400,600); Move(13, 1200, 100, anim:"blink"); Fixed();
                    // This explicit warp has now been consumed. A repeat at the same host
                    // endpoint can force the gameplay setter due to replica drift alone.
                     Presented();
                    now += Stopwatch.Frequency / 60;
                    mob.setPosPixel(-400,600); Move(14, 1200, 100, anim:"blink"); Fixed();
                    mob.setPosPixel(1220, 120);
                    break;
            }
            var vertex = Presented();
            var offset = OffsetState();
            if (route == "floor")
            {
                Near(offset.y, 42, "large floor cap");
                Near(Counter("FloorOverflowMaxPx"), 30, "large floor instant part");
                Near(Counter("FloorOverflowCount")-floorOverflow, 1, "floor overflow count");
                Near(Counter("Warps")-warps, 0, "floor warp count");
            }
            else if (route is "charging" or "local skill")
            {
                Assert(offset.x == 0 && offset.y == 0 && Step(vertex,(X(mob),Y(mob))) <= 6.71, "armed easing budget");
                Near(Counter("ArmedOverflowCount")-armed, 1, "armed overflow count");
            }
            else
            {
                Assert(offset.x == 0 && offset.y == 0 && Step(vertex,(X(mob),Y(mob))) <= .71, "instant placement");
                int count = route is "contact" or "touch" or "native burst" ? 0 : route == "blink drift" ? 2 : 1;
                Near(Counter("Warps")-warps,count,"warp count");
            }
            Pass("correction route "+route);
        }
        Setup(false); Prime();
        Move(55,51,101,drain:false); Move(53,49,101);
        State(52,300,400); Move(200,900,800,generation:8);
        var t=Map("clientMobTargets")[mob]!;
        var draw=DrawBinding();
        Near((double)draw.GetType().GetProperty("HostFrame",Any)!.GetValue(draw)!,55,"accepted host frame");
        Near((double)t.GetType().GetField("X")!.GetValue(t)!,51,"accepted X");
        Assert(MobMoveQueuePatch.ReorderedUpdatesRejected>0,"queue prefix");
        Pass("real binary state, text move, queue reordering, stale frame and wrong generation");

        Move(0,500,400); State(55,53,109);
        t=Map("clientMobTargets")[mob]!;
        Near((double)t.GetType().GetField("X")!.GetValue(t)!,53,"equal-frame state accepted");
        Assert(ReferenceEquals(draw,DrawBinding()),"equal-frame identity changed");
        var hpWriter=(Delegate)typeof(CoopSyncFixes).GetNestedType("CsfMobs",Any)!.GetField("SetTargetLife",Any)!.GetValue(null)!;
        ForceOffset(mob,-20,0);
        Assert((bool)hpWriter.DynamicInvoke(mob,71,101)!,"part 19 health write");
        t=Map("clientMobTargets")[mob]!;
        Near((int)t.GetType().GetField("Life")!.GetValue(t)!,71,"authoritative health");
        Assert(ReferenceEquals(draw,DrawBinding()) && Frame(true)!=(0,0),"health writer lost visual binding");
        Pass("equal frame, rejected untimed move and real part-19 health-only writer preserve the accepted binding");

        foreach (var (frame, x, y) in new[] { (double.NaN,700,600), (double.PositiveInfinity,800,700) })
        {
            var invalid = new NetNode.MobStateSnapshot(3,x,y,1,100,100,"walk","","",7,frame,0,0);
            object?[] source = { new[] { invalid }, null };
            Assert(!(bool)Call(binary, "TryBuildMobStatesBinary", null, source)!, "nonfinite frame encoded");
            var corrupt = Convert.FromBase64String(BinaryLine(new NetNode.MobStateSnapshot(
                3,x,y,1,100,100,"walk","","",7,56,0,0))[10..]);
            BitConverter.GetBytes(ulong.MaxValue).CopyTo(corrupt,3+25);
            Wire("MOBSTATE2|" + Convert.ToBase64String(corrupt));
            Assert(!net.TryConsumeMobStates(out _), "out-of-range host frame entered the wire queue");
            // HOST-04 filters the wire. Keep exercising the independent application guard too.
            M("ApplyIncomingHostMobStates", (object)new[] { invalid });
        }
        t=Map("clientMobTargets")[mob]!;
        Near((double)t.GetType().GetField("Time")!.GetValue(t)!,55,"nonfinite source time accepted");
        Near((double)t.GetType().GetField("X")!.GetValue(t)!,53,"nonfinite state moved target");
        Assert(ReferenceEquals(draw,DrawBinding()),"nonfinite input replaced binding");
        Pass("nonfinite host frames preserve the last accepted target and draw binding");

        net=(NetNode)typeof(object).GetMethod("MemberwiseClone",Any)!.Invoke(net,null)!;
        session.GetProperty("NetRef",Any)!.SetValue(null,net);
        State(56,X(mob),Y(mob)); Fixed(0,0);
        Assert(!ReferenceEquals(draw,DrawBinding()) && Frame(true)==(0,0),"reused identity retained prior residual");
        M("CleanupTrackedMobCachesLocked",mob);
        Assert(DrawBinding()==null && !Map("clientMobTargets").Contains(mob),"registry cleanup retained binding");
        Pass("same-generation reconnect reusing sync ID cuts the old residual and registry cleanup releases the binding");

        Setup(false); Prime();
        now=Ms(40);
        var settled = Presented();
        now=Ms(80);
        Move(70,X(mob)+4,Y(mob)-2); Fixed(0,0);
        Assert(Frame(true)==(0,0),"ordinary small movement was delayed");
        now=Ms(81);
        var small = Presented();
        Assert(Step(small, settled) < 6, "small step");
        now=Ms(90);
        Move(71,X(mob)+20,Y(mob)+16); Fixed(0,0);
        Near(Step((X(mob),Y(mob)),(mob.lastSprX,mob.lastSprY)), 6, "diagonal ease length");
        var actual=Frame(true);
        Near(Step(actual, (0,0)), Math.Sqrt(164)-6, "diagonal shader residual");
        Assert(Step(Presented(), (X(mob),Y(mob))) <= 30, "diagonal total budget");
        Pass("small corrections ease natively and diagonal overflow uses both axes");

        mob.isOutOfGame=true; Fixed();
        Assert(Frame(true)==(0,0),"sleep render retained previous correction");
        mob.isOutOfGame=false; mob.lastOutOfGame=true; Fixed();
        mob.lastOutOfGame=false; Move(72,X(mob)+4,Y(mob)); Fixed(0,0);
        Assert(Frame(true)==(0,0),"wake crossed previous correction");
        Move(73,X(mob)+35,Y(mob)); Fixed(); Assert(Frame(true)!=(0,0),"wake failed to resume");
        Pass("sleep and wake re-anchor before resuming ordinary smoothing");

        Setup(false); Prime();
        ForceOffset(mob,-20,-8);
        var full=Frame(true);
        var p=mob.spr.parent!; p.matA=0; p.matB=2; p.matC=-2; p.matD=0;
        mob.spr.posChanged=true; var rotated=Frame(true);
        Near(rotated.x,-2*full.y,"parent C"); Near(rotated.y,2*full.x,"parent B");
        before(); var x0=mob.spr.absX; before(); Near(mob.spr.absX,x0,"nested entry");
        after(); Near(mob.spr.absX,x0,"nested leave"); after();
        Pass("parent transform and nested render restoration");

        Setup(false); Prime();
        var firstShader = MobDrawNative.List(MobDrawNative.BootOnly ? typeof(dc.shader.Outline) : typeof(dc.shader.NormalMap))!.s;
        var lastShader = MobDrawNative.List(typeof(dc.shader.DirLighted))!.s;
        if (!MobDrawNative.BootOnly) { firstShader.priority = -2; lastShader.priority = 1; }
        var tail = new dc.hxsl.ShaderList(lastShader,null);
        var first = new dc.hxsl.ShaderList(firstShader,tail);
        mob.spr.shaders = first;
        ForceOffset(mob,-20,0);
        before();
        var inserted = first.next;
        Assert(!ReferenceEquals(inserted,tail) && ReferenceEquals(inserted.next,tail),"material sort order");
        var external = new dc.hxsl.ShaderList(Blank<dc.hxsl.Shader>(),first);
        mob.spr.shaders = external;
        after();
        Assert(ReferenceEquals(mob.spr.shaders,external) && ReferenceEquals(external.next,first) &&
            ReferenceEquals(first.next,tail) && tail.next == null,"lost native shader edits across render");
        Pass("preserves foreign material order and native effects added inside the render");

        Setup(false);
        Prime();
        ForceOffset(mob,-20,-8);
        MobDrawNative.FailSecondAxis=true;
        Assert(Frame(true)==(0,0) && Frame(true)==(0,0),"partial translation escaped");
        Pass("second-axis write failure publishes no partial geometry");

        Setup(false);
        Prime();
        ForceOffset(mob,-20,0);
        Presented();
        for (int i = 0; i < 8; ++i)
        {
            now += Stopwatch.Frequency / 60;
            Presented();
        }
        Assert(Frame(true) == (0,0), "stationary mob did not settle");
        double visits = Counter("BeginVisits");
        Move(80, X(mob), Y(mob));
        M("ApplyInterpolatedState", mob);
        Assert(Frame(true) == (0,0) && Counter("BeginVisits")==visits, "stationary target acquired an offset");
        Pass("zero correction, fresh arrival and stationary collider stay visually still");
    }
}
