// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using DeadCellsMultiplayerMod;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.en.mob;
using dc.hl.types;
using dc.tool;
using dc.tool.skill;
using HarmonyLib;
using Entity = dc.Entity;
using HSprite = dc.libs.heaps.slib.HSprite;
using Level = dc.pr.Level;

// Same two peers, registration before set_level and late flush as Worms. Model the
// native callbacks *outside* the mod detours, including the tail of #20140.
public static partial class PetDamageChecks
{
    static int localBirths, clientExecutes, fault, bumped;
    static readonly Dictionary<S_ZombieFly,double> arcFrames = new(ReferenceEqualityComparer.Instance);
    static FlyZombie HostCage => (FlyZombie)enemy;
    static FlyZombie GuestCage => (FlyZombie)replica;
    static S_ZombieFly[] Swarm(FlyZombie z) => ItemsOf(z.children).Cast<S_ZombieFly>().ToArray();

    // #20129. First and exactly two are separate paths. No life or cd check on
    // entry zero. The head links to itself on a single-element list.
    static bool Organize(FlyZombie __instance)
    {
        var list = Swarm(__instance);
        if (list.Length == 0) return false;
        void Cool(S_ZombieFly f, int op)
        {
            if (f.cd == null) { fault = op; throw new Exception($"#20129 op {op} Null access .baseFps"); }
            double frames = Math.Round(.8 * f.cd.baseFps, 3);
            if (frames > 0) arcFrames[f] = Math.Max(arcFrames.GetValueOrDefault(f), frames);
            else arcFrames.Remove(f);
        }
        var head = list[0];
        head.linked = list[^1];
        Cool(head, 36);
        if (list.Length == 2) { list[1].linked = null!; return false; }
        for (int i = 1; i < list.Length; i++)
        {
            var f = list[i];
            if (f.life <= 0) continue;
            f.angle = head.angle - i * (2 * Math.PI) / list.Length;
            Cool(f, 141);
            f.linked = list[i - 1];
        }
        return false;
    }

    static bool RemoveChild(ArrayObj __instance, object __0, ref bool __result)
    {
        var l = ItemsOf(__instance);
        __result = l.Remove(__0);
        __instance.length = l.Count;
        return false;
    }
    static bool InsertChild(ArrayObj __instance, int __0, object __1)
    {
        var l = ItemsOf(__instance);
        l.Insert(__0, __1); __instance.length = l.Count;
        return false;
    }

    static bool RemoveFly(FlyZombie __instance, S_ZombieFly __0)
    {
        __instance.children.remove(__0); // #20128
        if (__instance.life > 0 && !__instance.destroyed && __instance.oldSkills != null) CageCooldown(__instance);
        return false;
    }
    static bool CageCooldown(FlyZombie __instance)
    {
        var skill = blades[__instance].Skill;
        if (skill.coolDownF <= 0) skill.coolDownF = skill.coolDownMaxF;
        return false;
    }

    static bool DestroyCageMob(Mob __instance)
    {
        Ms("Hook_Mob_destroy", (Hook_Mob.orig_destroy)(m => QueueFly(m)), __instance);
        return false;
    }
    static bool FlyDeath(S_ZombieFly __instance)
    {
        var f = __instance;
        Ms("Hook_Mob_onDie", (Hook_Mob.orig_onDie)(m => { NativeOnDie(m); m.destroy(); }), f);
        // #20140:1..27. The flee roll can be false, but disposed targets are a fault.
        foreach (var other in ItemsOf(f._team.asMobs).OfType<S_ZombieFly>())
            if (other != f && other.aTarget != null && other.cd == null) throw new Exception("stale team member");
        if (f.parent is FlyZombie z && z.life > 0)
        {
            z.removeChildren(f);
            z.resetBirdCageCooldown();
            z.reorganizeFlies();
        }
        return false;
    }
    static bool CageDeath(Mob __instance)
    {
        Ms("Hook_Mob_onDie", (Hook_Mob.orig_onDie)(m => { NativeOnDie(m); m.destroy(); }), __instance);
        return false;
    }
    static bool CageInit(Mob __instance)
    {
        if (__instance is S_ZombieFly fly)
        {
            JoinSwarm(current!, fly, null);
            fly.cd.baseFps = 60;
        }
        return NativeInit(__instance);
    }

    // #27999:0..151 snapshots the missing count once, constructs the entire wave
    // at one cell and assigns parent only after init. The final bump is outside it.
    static void Hatch(FlyZombie z)
    {
        int missing = z.birdCageSkillInfo.props.count!.Value - z.children.length;
        for (int i = 0; i < missing; i++)
        {
            if (!current!.Host) localBirths++;
            var f = Blank<S_ZombieFly>();
            Construct(f, z._level, z.cx, z.cy, NewName(nameof(S_ZombieFly)));
            f.xr = .31 + .07 * i;
            CageInit(f);
            f.parent = z;
            f.angle = 0;
            f.distance = z.birdCageSkillInfo.radius * 24;
            f.angSpeedFctr = z.birdCageSkillInfo.props.speed!.Value;
            AffectsOf(f).Add(5);
            Fields<double>.Set(f, .4 * f.cd.baseFps, "377487360");
            z.children.push(f);
            if (z.aTarget != null) f.nemesisTarget = f.aTarget = z.aTarget;
        }
        z.reorganizeFlies(); // even a full cage
        foreach (var f in Swarm(z))
        {
            // #833:3-22 refuses a dead or destroyed target. A non-head
            // corpse costs one refill slot even without a cooldown fault.
            if (f.life <= 0 || f.destroyed || AffectsOf(f).Contains(80)) continue;
            ClearStack(f, 74);
            f.bdx += .4 * Math.Cos(f.angle); f.bdy += .4 * Math.Sin(f.angle);
            bumped++;
        }
    }

    static bool CageExecute(OldMobSkill __instance)
    {
        Ms("Hook_OldMobSkill_execute", (Hook_OldMobSkill.orig_execute)((skill, ratio) =>
        {
            if (skill.interruptIfCannotUseAnymore && ((FlyZombie)skill.owner).children.length >= 5) return;
            Ms("Hook_OldSkill_execute", (Hook_OldSkill.orig_execute)((s, r) =>
            {
                if (!current!.Host) clientExecutes++;
                s.attackAnimDone = s.fxDone = true;
                s.chargeF = -1;
                if (s.startCooldownAutomatically) s.coolDownF = s.coolDownMaxF;
                s.dynOnExecute(r ?? 1); // #1505:22..25 has no null guard
            }), skill, ratio);
        }), __instance, null);
        return false;
    }

    static void Cages()
    {
        localBirths = clientExecutes = fault = bumped = 0;
        arcFrames.Clear(); blades.Clear(); queue.Clear();
        Warm(typeof(FlyZombie));
        foreach (var (peer, z) in new[]{ (world.Host,HostCage), (world.Client,GuestCage) })
        {
            PrepareSwarm(peer);
            z.initDone = true;
            z.type = NewName(nameof(FlyZombie));
            z.cd = Blank<Cooldown>(); z.cd.baseFps = 60; z.cd.fastCheck = Blank<dc.haxe.ds.IntMap>();
            z.cx = EnemyCx; z.cy = EnemyCy; z.xr = .43; z.yr = 1;
            z.children = FlyList();
            z.hei = 42;
            z.aTarget = peer.Hero;
            z.spr ??= Blank<HSprite>();
            z.isOnScreen = true; z.isOutOfGame = false;
            var info = typeof(FlyZombie).GetProperty("birdCageSkillInfo")!;
            info.SetValue(z, Blank(info.PropertyType));
            var props = info.PropertyType.GetProperty("props")!;
            props.SetValue(z.birdCageSkillInfo, Blank(props.PropertyType));
            z.birdCageSkillInfo.radius = 4;
            z.birdCageSkillInfo.props.count = 5;
            z.birdCageSkillInfo.props.speed = .01;
            var skill = Arm(z).Skill;
            skill.id = NewName("birdCage");
            skill.startCooldownAutomatically = true;
            skill.dynOnExecute = _ => Hatch(z);
            z.oldSkills = FlyList();
            z.oldSkills.push(skill);
        }
    }

    static void Wave()
    {
        Use(world.Host);
        blades[HostCage].Skill.execute(null);
        Pulse(9);
    }

    // Cold join after #27999. The initial skill is absent from the ticket. Take
    // both positions from the host, including the original conflicts (flag 32).
    static bool AdmitSnapshot(ref bool __result) { __result = true; return false; }
    static void JoinCage(bool moving, int refill = 0)
    {
        Cages();
        Use(world.Host);
        Hatch(HostCage);
        HostFrame();
        if (moving)
        {
            HostCage.cx += 4;
            if (refill > 0)
            {
                foreach (var dead in Swarm(HostCage).Take(refill))
                {
                    dead.life = 0;
                    dead.onDie();
                }
                CollectFlies(world.Host);
                Hatch(HostCage);
                HostFrame();
            }
            int lag = 6;
            foreach (var f in Swarm(HostCage))
                Place(f, X(HostCage) - lag++ + f.distance * Math.Cos(f.angle),
                    Y(HostCage) - HostCage.hei * .5 + f.distance * Math.Sin(f.angle) + 2);
        }
        var rows = new List<NetNode.MobRegistryEntry>();
        Ms("BuildHostRegistry", Generation, rows, true);
        var manifest = Nested("MobManifest");
        Put(manifest, "Generation", Generation);
        Put(manifest, "Frame", world.Host.Level.ftime);
        var entries = (IList)FieldOf(manifest.GetType(),"Entries").GetValue(manifest)!;
        foreach (var r in rows)
        {
            var m = (Mob)((IDictionary)FieldOf(ms,"IdToMob").GetValue(null)!)[r.NetId]!;
            var e = Nested("MobBirth");
            Put(e,"Id", r.NetId); Put(e,"BirthId", r.NetId); Put(e,"Type", r.Type);
            Put(e,"MaxLife",m.maxLife); Put(e,"Life",m.life); Put(e,"Dir",m.dir);
            Put(e,"Spawn",r.Spawn); Put(e,"State",Ms("BuildHostMobStatePayload",m));
            Put(e,"CurrentX",r.X); Put(e,"CurrentY",r.Y);
            int born = m is S_ZombieFly f && Array.IndexOf(Swarm(HostCage), f) >= 5-refill ? EnemyCx + 4 : EnemyCx;
            Put(e,"X",m is S_ZombieFly ? (born + .5)*24 : (EnemyCx + .43)*24);
            Put(e,"Y",(EnemyCy + 1)*24d);
            entries.Add(e);
        }
        var join = Nested("WorldJoin"); Put(join,"Manifest",manifest);
        var header = Nested("WorldHeader"); Put(join,"Header",header);
        Put(header,"Generation",Generation); Put(header,"HostRunNonce",new string('a',32));
        Put(header,"Epoch",1L); Put(header,"TransferId",1L);
        Use(world.Client);
        Close();
        var fixes = typeof(CoopSyncFixes);
        Invoke(fixes.GetMethod("BindJoinManifest",Any)!,null,guest,join,Nested("SnapshotBindings"));
        var live = FieldOf(Row("WireStates",guest).GetType(),"ClientTicket").GetValue(Row("WireStates",guest))!;
        Put(live,"Transfer",1L); Put(live,"Index",1UL);
        bool open = (bool)Invoke(fixes.GetMethod("OpenClientWire",Any)!,null,guest,join)!;
        Ms("RunClientIncomingFrameConsume", guest);
        Ms("FlushClientDirtyMobQueue",guest);
        int origins = rows.Where(r => r.Type.EndsWith("S_ZombieFly")).Select(r => r.Spawn.X).Distinct().Count();
        // The cage, its five flies and the ordinary enemy of the shared level.
        int cages = rows.Count(r => r.Type.StartsWith("FlyZombie")), flies = rows.Count(r => r.Type.StartsWith("S_ZombieFly"));
        Check(open && cages == 1 && flies == 5 && rows.Count == 7 && (refill==0 || origins==2) && clientExecutes == 0 && Alike(),
            refill>0 ? $"JoinRefill{refill}" : moving ? "JoinMoving" : "Join",
            $"rows={rows.Count} [{string.Join(",",rows.Select(r => r.NetId + ":" + r.Type))}] origins={origins} open={open} {Detail()}");
    }
    static bool Alike()
    {
        var a = Swarm(HostCage); var b = Swarm(GuestCage);
        if (a.Length != b.Length || fault != 0 || !Twins(typeof(S_ZombieFly))) return false;
        for (int i = 0; i < a.Length; i++)
        {
            var f = b[i];
            if (f.parent != GuestCage || f.cd == null || f.destroyed || f.life <= 0 ||
                f.distance != a[i].distance || f.angSpeedFctr != a[i].angSpeedFctr ||
                Id(world.Host, a[i]) != Id(world.Client, f) ||
                Array.IndexOf(a,a[i].linked) != Array.IndexOf(b,f.linked) ||
                f.linked != null && !b.Contains(f.linked)) return false;
        }
        return true;
    }
    static string Detail() => $"host={HostCage.children.length} guest={GuestCage.children.length} local={localBirths} executes={clientExecutes} op={fault} {Roster(typeof(S_ZombieFly))}";

    static void Retired(bool floor)
    {
        Cages();
        // A pre-bind local execution has already occurred. No matching host row.
        Hatch(GuestCage);
        var old = Swarm(GuestCage);
        Ms("SettleLoneBirths", guest);
        bool hidden = old.All(m => !world.Client.Entities.Contains(m) && !m.destroyed && m.life == 0);
        bool detached = GuestCage.children.length == 0;
        if (floor) Ms("ResetClientBirthsLocked");
        else { LoneWaitIsOver(); Ms("SettleLoneBirths", guest); }
        bool queued = old.All(m => m.destroyed && m.cd != null);
        CollectFlies(world.Client);
        // Run the actual dangerous walk even if the earlier invariant failed.
        try { if (floor) GuestCage.reorganizeFlies(); else blades[GuestCage].Skill.execute(null); }
        catch (Exception) when (fault > 0) { }
        Check(hidden && detached && queued && fault == 0 && GuestCage.children.length == 0 &&
            old.All(m => m.cd == null && m.linked == null), floor ? "FloorDuringHold" : "RetiredBeforeCage",
            $"hidden={hidden} detached={detached} queued={queued} {Detail()}");
    }
    static void Killed(bool byGuest)
    {
        Cages(); Wave();
        for (int i = 4; i >= 0; i--)
        {
            var f = Swarm(HostCage)[0];
            var id = Id(world.Host, f);
            Use(world.Client);
            var copy = Seen(world.Client,typeof(S_ZombieFly)).Single(m => NetIdOf(m) == id);
            CameraPass(copy);
            if (byGuest) Hit(Swing(150), copy);
            else { Use(world.Host); Hit(Swing(150, null, world.Host.Hero), f); }
            Pulse(18);
            foreach (var peer in new[]{world.Host,world.Client}) { Use(peer); CollectFlies(peer); }
            if (!f.destroyed || !copy.destroyed || !Alike() || GuestCage.children.length != i)
            { Check(false, byGuest ? "GuestKills" : "HostKills", $"at {i} {Detail()}"); return; }
        }
        Check(true, byGuest ? "GuestKills" : "HostKills", "5 -> 4 -> 3 -> 2 -> 1 -> 0");
    }
    static void Away(bool head)
    {
        Cages(); Wave();
        var lost = Swarm(HostCage)[head ? 0 : 2];
        var copy = Swarm(GuestCage)[head ? 0 : 2];
        bool same = Id(world.Host,lost) == Id(world.Client,copy);
        HostLeaves();
        bool owned = Owned(copy);
        Hit(Swing(150),copy);
        // HearGuest, here=false. RoomOwners exercises the travel and death wire.
        Use(world.Host);
        Ms("TakeAway", lost, true);
        bool queued = lost.destroyed && lost.cd != null && !lost.onDieDone;
        HostReturns(2);
        CollectFlies(world.Host);
        try
        {
            if (head) { var next = Swarm(HostCage).First(f => f != lost); next.life = 0; next.onDie(); }
            else Hatch(HostCage);
        }
        catch (Exception) when (fault > 0) { }
        Check(owned && same && copy.onDieDone && queued && lost.cd == null && fault == 0 &&
            Swarm(HostCage).Length == (head ? 3 : 5) && Swarm(HostCage).All(f => f != lost && f.linked != lost),
            head ? "AwayHead" : "AwayRefill", $"owned={owned} same={same} died={copy.onDieDone} queued={queued} {Detail()}");
    }

    static void WakeSettle()
    {
        Cages(); Wave(); Use(world.Client);
        var last = Swarm(GuestCage)[4];
        int id = Id(world.Client,last);
        GuestCage.children.remove(last);
        last.parent=null!; last.linked=null!;
        Hatch(GuestCage);
        var local = Swarm(GuestCage)[4];
        var children=ms.GetNestedType("NativeChildren",Any)!;
        children.GetMethod("Bound",Any)!.Invoke(null,new object[]{last,id});
        void Settle()=>children.GetMethod("Settle",Any)!.Invoke(null,null);
        Settle();
        bool full = last.parent==null && GuestCage.children.length==5;
        local.destroy(); // retire the extra guest-only refill without a new row
        bool wake = (bool)children.GetField("changed",Any)!.GetValue(null)!;
        Settle();
        Check(full && wake && local.destroyed && !local.onDieDone && last.parent==GuestCage && Swarm(GuestCage).Contains(last) &&
            GuestCage.children.length==5,"WakeSettle",$"full={full} id={id} wake={wake} die={local.onDieDone} destroy={local.destroyed} {Detail()}");
    }

    static void NestedArc(bool block)
    {
        Cages(); Wave(); HostLeaves();
        var f = Swarm(GuestCage)[0];
        var edge = f.linked;
        int cy = GuestCage.cy, cx = edge.cx;
        bool owned = Owned(GuestCage);
        // #20144:518 -> shield/area damage -> #852 -> #858 -> Mob.destroy,
        // then the same stack reads parent.cy or the next linked.cx.
        int? AfterHit()
        {
            Hit(Swing(150000),GuestCage);
            return block ? f.parent.cy : f.linked.cx;
        }
        int? coordinate;
        try { coordinate = AfterHit(); } catch (NullReferenceException) { coordinate = null; }
        Check(owned && GuestCage.onDieDone && GuestCage.destroyed && f.parent == GuestCage &&
            f.linked == edge && coordinate == (block ? cy : cx),
            block ? "ArcBlock" : "ArcParry", $"owned={owned} died={GuestCage.onDieDone} read={coordinate}");
    }

    public static int GraveTests()
    {
        Install(); InstallOwnership(); InstallVerdicts(); InstallImpulse(); InstallGuestEnemies(nameof(DestroyCageMob)); InstallSkills(); InstallControl();
        FieldsOn(typeof(Team), "members asMobs");
        FieldsOn(typeof(Level), "entitiesGC listCurrentQuadElements");
        FieldsOn(typeof(HSprite), "groupName");
        FieldsOn(typeof(Entity), "hei radius sprScaleY");
        FieldsOn(typeof(FlyZombie), "children birdCageSkillInfo");
        FieldsOn(typeof(Fugitive), "friend");
        var info = typeof(FlyZombie).GetProperty("birdCageSkillInfo")!.PropertyType;
        FieldsOn(info, "props radius");
        FieldsOn(info.GetProperty("props")!.PropertyType, "count speed");
        FieldsOn(typeof(S_ZombieFly), "linked angle distance angSpeedFctr");
        FieldsOn(typeof(OldSkill), "dynOnExecute fxDone startCooldownAutomatically");
        Replace(typeof(ArrayObj).GetMethod("remove"), nameof(RemoveChild));
        Replace(typeof(ArrayObj).GetMethod("insert"), nameof(InsertChild));
        Replace(typeof(FlyZombie).GetMethod("removeChildren"), nameof(RemoveFly));
        Replace(typeof(FlyZombie).GetMethod("reorganizeFlies"), nameof(Organize));
        Replace(typeof(FlyZombie).GetMethod("resetBirdCageCooldown"), nameof(CageCooldown));
        Replace(typeof(S_ZombieFly).GetMethod("onDie"), nameof(FlyDeath));
        Replace(typeof(Mob).GetMethod("onOutOfGameChange"), nameof(Skip));
        patches.Unpatch(ms.GetMethod("ProcessClientMobAttackIntent", Any)!, HarmonyPatchType.Prefix, patches.Id);
        void Instead(MethodBase method, string old, string next)
        {
            patches.Unpatch(method, typeof(PetDamageChecks).GetMethod(old, Static)!);
            Replace(method, next);
        }
        Instead(typeof(OldMobSkill).GetMethod("execute")!, nameof(Executes), nameof(CageExecute));
        Instead(typeof(Mob).GetMethod("onDie", Any)!, nameof(Die), nameof(CageDeath));
        Instead(typeof(Entity).GetMethod("set_level")!, nameof(SetLevel), nameof(SameLevel));
        Instead(typeof(Mob).GetMethod("init", Type.EmptyTypes)!, nameof(InitMob), nameof(CageInit));
        foreach (var ctor in typeof(S_ZombieFly).GetConstructors()) Replace(ctor, nameof(ReplicaCtor));
        Retired(false);
        Case("Floor", () => Retired(true));
        Case("SilentTail", () =>
        {
            Cages();
            Hatch(GuestCage);
            var lost = Swarm(GuestCage)[2];
            // #20129:123 skips a dead non-head. Silent discard, unlike
            // TakeAway, does not zero the HP of this body before #866.
            lost.life = 0;
            GuestCage.reorganizeFlies();
            lost.life = lost.maxLife;
            Ms("DiscardFailedOwnedReplica",lost);
            CollectFlies(world.Client);
            try { GuestCage.reorganizeFlies(); } catch (Exception) when (fault == 141) { }
            Check(fault == 0 && lost.life > 0 && lost.cd == null && GuestCage.children.length == 4 &&
                Swarm(GuestCage).All(f => f.linked != lost), "SilentTail", Detail());
        });
        foreach (string row in new[]{"Swarm","Culled","ParentFirst","LocalFirst","Refill","Rebind","CulledDeath"})
            Case(row, () =>
            {
                Cages();
                if (row=="Culled") { GuestCage.isOnScreen=false; GuestCage.isOutOfGame=true; }
                if (row=="LocalFirst") blades[GuestCage].Skill.execute(null);
                Wave();
                bool linked = Alike();
                if (row=="Swarm")
                {
                    // #4976:40 -> #1527:191..197 after a locally charged attack.
                    Use(world.Client);
                    var sk = blades[GuestCage].Skill;
                    sk.chargeF = 0; sk.execute(null);
                    linked &= sk.coolDownF > 0 && sk.chargeF < 0 && clientExecutes >= 2 && bumped == 5;
                }
                if (row=="ParentFirst")
                {
                    Use(world.Host);
                    Hit(Swing(150000,null,world.Host.Hero),HostCage);
                    Pulse(18);
                    CollectFlies(world.Client);
                    linked &= HostCage.destroyed && GuestCage.destroyed && GuestCage.children.length == 5 &&
                        Swarm(GuestCage).All(f => f.parent == GuestCage && f.linked != null);
                }
                if (row=="CulledDeath")
                {
                    GuestCage.isOnScreen = false; GuestCage.isOutOfGame = true;
                    GuestCage.onScreenRecent = 0;
                    bool deferred = (bool)Ms("TryDeferCulledClientMobDeath",GuestCage)!;
                    linked &= deferred && GuestCage.children.length == 0 &&
                        Seen(world.Client,typeof(S_ZombieFly)).All(f => f.parent == null);
                }
                if (row=="Refill")
                {
                    foreach (var f in Swarm(GuestCage)) CameraPass(f);
                    Use(world.Host);
                    Hit(Swing(150,null,world.Host.Hero),Swarm(HostCage)[2]);
                    Pulse(14);
                    linked &= GuestCage.children.length == 4 && Alike();
                    HostCage.cx += 3;
                    Wave();
                    linked &= Swarm(GuestCage).Length == 5 && Alike();
                }
                if (row=="Rebind")
                {
                    var lost = Swarm(GuestCage)[2];
                    var id = NetIdOf(lost);
                    var next = Blank<S_ZombieFly>();
                    Construct(next,world.Client.Level,GuestCage.cx,GuestCage.cy,NewName(nameof(S_ZombieFly)));
                    CageInit(next);
                    Ms("TryRebindTrackedMobSyncIdLocked",next,id);
                    bool removed = !Swarm(GuestCage).Contains(lost);
                    lost.destroy();
                    CollectFlies(world.Client);
                    Pulse(2);
                    linked &= removed && Alike() && Swarm(GuestCage)[2] == next && lost.cd == null;
                }
                Check(linked && localBirths == 0, row, Detail());
            });
        Case("Fugitives", () =>
        {
            Cages();
            var x = (Fugitive)NewMob(typeof(Fugitive),world.Client,world.Client.TeamMob);
            var y = (Fugitive)NewMob(typeof(Fugitive),world.Client,world.Client.TeamMob);
            x.friend = y; y.friend = x;
            Ms("HoldCompletedRuntime",x);
            bool held = y.friend == null;
            Ms("RestoreDormantRuntime",x);
            bool restored = y.friend == x && x.friend == y;
            Ms("DiscardFailedOwnedReplica",x);
            Check(held && restored && x.destroyed && y.friend == null, "Fugitives", $"held={held} restored={restored} retired={y.friend == null}");
        });
        Case("HostFugitive", () =>
        {
            Cages(); Use(world.Host);
            var x=(Fugitive)NewMob(typeof(Fugitive),world.Host,world.Host.TeamMob);
            var y=(Fugitive)NewMob(typeof(Fugitive),world.Host,world.Host.TeamMob);
            x.friend=y; y.friend=x;
            Ms("TakeAway",x,false);
            Check(x.destroyed && y.friend==null && x.friend==null, "HostFugitive","silent host partner release");
        });
        Case("NativeFugitive", () =>
        {
            Cages(); Use(world.Client);
            var x=(Fugitive)NewMob(typeof(Fugitive),world.Client,world.Client.TeamMob);
            var y=(Fugitive)NewMob(typeof(Fugitive),world.Client,world.Client.TeamMob);
            x.friend=y; y.friend=x;
            x.onDieDone=true; x.life=0; x.destroy();
            Check(x.destroyed && y.friend==x && x.friend==y, "NativeFugitive","native walk keeps friend");
        });
        Case("AwayHead", () => Away(true));
        Case("AwayRefill", () => Away(false));
        Case("HostSilent", () =>
        {
            Cages(); Wave(); Use(world.Host);
            var f = Swarm(HostCage)[0];
            f.destroy(); CollectFlies(world.Host);
            try { HostCage.reorganizeFlies(); } catch (Exception) when (fault == 36) { }
            Check(fault == 0 && f.cd == null && HostCage.children.length == 4, "HostSilent", Detail());
        });
        Case("WakeSettle", WakeSettle);
        Case("ArcBlock", () => NestedArc(true));
        Case("ArcParry", () => NestedArc(false));
        Case("HostKills", () => Killed(false));
        Case("GuestKills", () => Killed(true));
        foreach (var method in new[]{"ValidWireHeader","LocalActivationCurrent"})
            Replace(typeof(CoopSyncFixes).GetMethod(method,Any)!,nameof(AdmitSnapshot));
        Case("Join", () => JoinCage(false));
        Case("JoinMoving", () => JoinCage(true));
        Case("JoinRefill2", () => JoinCage(true,2));
        Case("JoinRefill1", () => JoinCage(true,1));
        Console.WriteLine($"GraveFix cases={passed + failed} failures={failed}");
        return failed;
    }
}
