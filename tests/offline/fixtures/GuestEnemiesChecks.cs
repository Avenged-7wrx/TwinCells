// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using dc.en;
using dc.en.gr;
using dc.en.mob;
using dc.hl.types;
using dc.tool.atk;
using dc.tool.skill;
using Entity = dc.Entity;
using Hook_Level = dc.pr.Hook_Level;
using HSprite = dc.libs.heaps.slib.HSprite;
using Level = dc.pr.Level;
using LevelMap = dc.level.LevelMap;
using Type = System.Type;

// NET13-GAMEFIXB. What the first in-game check found about the enemies on the guest's screen. The two seats, the native order of a
// strike, the link and the clocks come from HitVerdictChecks, HitImpulseChecks and CcIntentChecks. This file adds what those
// findings are about: births, the cells of the floor, the cooldown of a skill and the hero that a blow can hurt. The rows compile
// against an older build too: a member that is missing there is a failed row.
public static partial class PetDamageChecks
{
    // ================= births =================
    static List<object> ItemsOf(ArrayObj array) => Fields<List<object>>.Get(array, "items");
    static bool SetDyn(ArrayObj __instance, int __0, object __1)
    {
        var items = ItemsOf(__instance);
        while (items.Count <= __0) items.Add(null!);
        items[__0] = __1;
        return false;
    }
    static bool PushDyn(ArrayObj __instance, object __0, ref int __result)
    {
        var items = ItemsOf(__instance);
        items.RemoveAll(i => i == null);
        items.Add(__0);
        Fields<int>.Set(__instance, items.Count, "length");
        __result = items.Count;
        return false;
    }
    // Entity.destroy (#861) puts it on the list of the level, which takes it out of all indexes.
    static readonly List<Mob> destroyedMobs = new();
    static bool DestroyMob(Mob __instance)
    {
        if (__instance.destroyed) return false;
        __instance.destroyed = true;
        destroyedMobs.Add(__instance);
        var peer = current!;
        Invoke(ms.GetMethod("Hook_Level_unregisterEntity", Any)!, null, (Hook_Level.orig_unregisterEntity)((_, e) => { peer.Entities.Remove(e); Recount(peer); }), peer.Level, __instance);
        return false;
    }
    static void Recount(Peer peer) { peer.Entities.RemoveAll(e => e == null); Fields<int>.Set(peer.Level.entities, peer.Entities.Count, "length"); }
    static void Dress(Mob m, Peer peer)
    {
        m._team = peer.TeamMob; m.life = m.maxLife = 100; m.visible = m.isOnScreen = m.hasGravity = m._targetable = true; m.dir = -1;
        if (!peer.Host) { m.spr = Blank<HSprite>(); Fields<bool>.Set(m.spr, true, "visible"); }
        Fields<int>.Set(m, ++nextUid, "__uid");
        if (m is Spawner spawner) spawner.range = 14;
    }
    // Entity's constructor registers the enemy before it knows its level (Entity.set_level), and Mob.init follows. Level.attachMob (#2366)
    // makes it an elite afterwards, and then the mod learns from which entry of the level plan it comes.
    static Mob Bear(Peer peer, Type type, int cx, int cy = EnemyCy, bool ally = false, bool elite = false, bool planned = false)
    {
        Use(peer);
        var m = (Mob)Blank(type);
        Dress(m, peer);
        if (ally) { m._team = peer.TeamHero; m.parent = peer.Hero; }
        if (type == typeof(S_Worm)) m.type = NewName(WormKind);
        m.cx = cx; m.cy = cy; m.xr = .5; m.yr = 1; m.initDone = false;
        Invoke(ms.GetMethod("Hook_Level_registerEntity", Any)!, null, (Hook_Level.orig_registerEntity)((_, e) => AddEntity(peer, e)), peer.Level, m);
        m._level = peer.Level; m.initDone = true;
        m.elite = elite;
        if (planned)
        {
            var plan = Blank<dc.level.Mob>();
            plan.kind = names.FirstOrDefault(n => n.Value == type.Name).Key as dc.String ?? NewName(type.Name);
            plan.cx = cx; plan.cy = cy; plan.elite = elite; Fields<int>.Set(plan, ++nextUid, "__uid");
            Ms("AttachPublishedNative", peer.Level, plan, m);
        }
        if (peer.Host) Ms("EnsureMobTracked", m); // its first preUpdate
        return m;
    }
    static readonly Dictionary<object, string> names = new(ReferenceEqualityComparer.Instance);
    static dc.String NewName(string text) { var name = (dc.String)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.String)); names[name] = text; return name; }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LevelMap, dc.level.Room> rooms = new();
    static void OneRoom(LevelMap __instance, ref dc.level.Room __result) => __result = rooms.GetValue(__instance, _ => { var room = Blank<dc.level.Room>(); room.id = 1; return room; });
    // S_Worm.__constructor__ #20897 hands the kind on to Mob, which looks its skills and its sprite up under it.
    // MOBFIX. The kind is not the class. A worm whose kind reads like its class would not tell which of the two the mod has taken out of the row.
    const string WormKind = "WormOfTheZombie";
    static readonly List<string> wormKinds = new();
    static bool BearsWorm(Mob __instance, dc.String? __3, int __4, int __5) { __instance.type = __3!; wormKinds.Add(__3 == null ? "null" : names.GetValueOrDefault(__3, "?")); return Tiers(__4, __5); }
    // The two tiers of every replica that the mod builds. Mob's constructor (#5078) puts the first one on the enemy, and its blow on the guest's hero counts
    // with it (AttackData.init #1802, Const.scaleMobValueToTier #5962). The game gives its summons the tiers of the level or of their parent.
    static readonly List<string> tiers = new();
    static bool Tiers(int __3, int __4) { tiers.Add($"{__3}/{__4}"); return false; }
    static bool HaxeText(string __0, ref dc.String __result) { __result = NewName(__0); return false; }
    static readonly HashSet<object> opened = new(ReferenceEqualityComparer.Instance);
    static bool OpensFast(object __instance) { opened.Add(__instance); return false; }
    static dc.en.inter.door.TriggeredDoor EliteDoor(Peer peer)
    {
        var door = Blank<dc.en.inter.door.TriggeredDoor>();
        door._level = peer.Level; door.cx = 30; door.cy = EnemyCy; door.xr = .5; door.yr = 1; door.markerCustomId = NewName("elite");
        AddEntity(peer, door);
        return door;
    }
    // Part 19 puts NativeIdentity in front of the rule by place: two enemies in one cell are two enemies.
    static bool SameNative(Mob? __0, Mob? __1, ref bool __result) { __result = ReferenceEquals(__0, __1); return false; }
    static bool Owned(Mob m) { Use(world.Client); return (bool)Ms("GuestOwns", m)!; }
    // The constructor, init and set_level of a replica that the mod builds.
    static bool InitMob(Mob __instance) { Dress(__instance, current!); __instance.initDone = true; return false; }
    static bool SetLevel(Entity __instance, Level __0)
    {
        var peer = current!;
        __instance._level = __0;
        Invoke(ms.GetMethod("Hook_Level_registerEntity", Any)!, null, (Hook_Level.orig_registerEntity)((_, e) => AddEntity(peer, e)), __0, __instance);
        return false;
    }

    static IEnumerable<Mob> Seen(Peer peer, Type type) => peer.Entities.OfType<Mob>().Where(m => m.GetType() == type && !m.destroyed && m.life > 0 && m.visible);
    static int Id(Peer peer, Mob m) { Use(peer); return NetIdOf(m); }
    // Living enemies of the guest without a number of the host. Nobody would ever move or hurt them.
    static Mob[] Phantoms(Type type) { Use(world.Client); return Seen(world.Client, type).Where(m => NetIdOf(m) <= 0).ToArray(); }
    static bool Twins(Type type)
    {
        var host = Seen(world.Host, type).Select(m => Id(world.Host, m)).OrderBy(i => i).ToArray();
        var client = Seen(world.Client, type).Select(m => Id(world.Client, m)).OrderBy(i => i).ToArray();
        return host.SequenceEqual(client);
    }
    static string Roster(Type type) => $"host [{string.Join(",", Seen(world.Host, type).Select(m => Id(world.Host, m)))}] guest [{string.Join(",", Seen(world.Client, type).Select(m => Id(world.Client, m)))}]";
    static readonly Random dice = new(13);
    // Spawner.fixedUpdate (#21040): after its base method it looks for a place within its range, about every 1.2 s, while fewer than
    // three of its own live. The place is another one on each PC. It takes no new one without a list of places.
    static readonly Dictionary<Mob, double> spawns = new(ReferenceEqualityComparer.Instance);
    static void SpawnerStep(Peer peer, Mob m)
    {
        if (m is not Spawner spawner || spawner.range <= 0 || peer.Level.ftime < spawns.GetValueOrDefault(m, 0)) return;
        spawns[m] = peer.Level.ftime + 60 + dice.Next(30);
        if (Seen(peer, typeof(Spawnling)).Count() >= 3 && peer.Host) return;
        Bear(peer, typeof(Spawnling), EnemyCx - 6 + dice.Next(12));
    }
    static void Registry(Peer peer, double time)
    {
        Age(peer, time);
        if (peer.Host) Ms("FlushHostMobRegistry", server);
        foreach (var m in peer.Entities.OfType<Mob>().ToArray())
            if (m.onDieDone) m.destroy(); // the end of Mob.onDie (#1061)
            else if (!m.destroyed) SpawnerStep(peer, m);
        Use(peer);
    }
    // The clock of the wait is a real one.
    static void LoneWaitIsOver()
    {
        Use(world.Client);
        if (ms.GetField("s_loneBirths", Static)?.GetValue(null) is not IList list) return;
        for (int i = 0; i < list.Count; i++)
        {
            object row = list[i]!;
            var until = FieldOf(row.GetType(), "Until");
            if ((long)until.GetValue(row)! != 0) until.SetValue(row, 1L);
            list[i] = row;
        }
    }

    static void Births()
    {
        Case("Ossuary", () =>
        {
            Link(30, type: typeof(Spawner));
            enemy.life = enemy.maxLife = replica.life = replica.maxLife = 100_000;
            ((Spawner)enemy).range = ((Spawner)replica).range = 14;
            spawns.Clear();
            int worst = 0;
            var borne = new HashSet<int>(); var shown = new HashSet<int>();
            for (int second = 0; second < 60; second++)
            {
                Run(60);
                worst = Math.Max(worst, Phantoms(typeof(Spawnling)).Length);
                foreach (var m in Seen(world.Host, typeof(Spawnling)).ToArray()) borne.Add(Id(world.Host, m));
                foreach (var m in Seen(world.Client, typeof(Spawnling)).ToArray()) shown.Add(Id(world.Client, m));
                // Both players kill what they can hit, as soon as both see it.
                if (second < 57 && Seen(world.Host, typeof(Spawnling)).FirstOrDefault(m => shown.Contains(Id(world.Host, m))) is { } prey) { Use(world.Host); prey.life = 0; prey.onDie(); }
            }
            ((Spawner)enemy).range = 0;
            Run(30);
            borne.Remove(-1); // borne in this very frame
            int alive = Seen(world.Client, typeof(Spawnling)).Count();
            Expect("Ossuary", worst == 0 && alive > 0 && Twins(typeof(Spawnling)) && borne.Count > 10 && borne.Except(shown).Count() <= 1 && !shown.Except(borne).Any(),
                $"a minute beside a Spawner: at most {worst} enemies that only the guest has, the host's game has borne {borne.Count} and the guest has seen {shown.Count} of them, at the end {Roster(typeof(Spawnling))}");
        });
        Case("SpawnerAlone", () =>
        {
            Link(30, type: typeof(Spawner));
            ((Spawner)enemy).range = ((Spawner)replica).range = 14;
            Run(10);
            Use(world.Client);
            int with = ((Spawner)replica).range, host = ((Spawner)enemy).range;
            HostLeaves();
            Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)(_ => { }), replica);
            Expect("SpawnerAlone", with == 0 && host == 14 && ((Spawner)replica).range == 14, $"the replica bears nobody, and the Spawner of a guest who plays alone does: {with}, {host}, {((Spawner)replica).range}");
        });
        Case("SpawnerWithoutSync", () =>
        {
            Link(30, type: typeof(Spawner));
            ((Spawner)enemy).range = ((Spawner)replica).range = 14;
            Run(10);
            Use(world.Client);
            int with = ((Spawner)replica).range;
            // The join manifest tells that the host plays without enemy sync. Each player has his own enemies from now on.
            FieldOf(typeof(NetNode), "HostMobSyncDisabled").SetValue(guest, true);
            Ms("ClearTrackingForLevelChange");
            Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)(_ => { }), replica);
            Expect("SpawnerWithoutSync", with == 0 && ((Spawner)replica).range == 14, $"without enemy sync the Spawner bears as offline: range {with}, then {((Spawner)replica).range}");
        });
        foreach (int early in new[] { 60, 400 })
            Case("PlannedEnemy", () =>
            {
                // The guest is ahead of the host. He comes to an elite shrine, a statue of the castle or an egg in a wall, and it builds its enemy of the level
                // plan on his PC. The host's one does so when he gets there. The room's script counts living enemies in every step (#6892).
                Link(30);
                var own = Bear(world.Client, typeof(Zombie), 20, elite: true, planned: true);
                int missing = 0;
                void Wait(int frames) { for (int i = 0; i < frames; i++) { Run(1); if (own.destroyed || own.life <= 0 || !own.visible || own._team != world.Client.TeamMob) missing++; } }
                Wait(early); LoneWaitIsOver(); Wait(4);
                var his = Bear(world.Host, typeof(Zombie), 20, elite: true, planned: true);
                Wait(30);
                bool same = Id(world.Client, own) == Id(world.Host, his) && Id(world.Host, his) > 0 && Seen(world.Client, typeof(Zombie)).Count() == 2;
                Use(world.Host); his.life = 0; his.onDie();
                Run(30);
                Expect("PlannedEnemy", missing == 0 && same && own.elite && nativeDies.Count(m => ReferenceEquals(m, own)) == 1,
                    $"{early} frames before the host's: gone for {missing} frames, one enemy with one number={same}, it dies here with its loot={nativeDies.Contains(own)}");
            });
        foreach (var type in new[] { typeof(FlyingCrow), typeof(ShopMimic), typeof(Imp), typeof(Zombie) })
            Case("NoRowCanShowIt", () =>
            {
                // CrowManager (#18591) sends its crows at the hero of its own PC, and the mimic (#18867) comes from the purchase of this player. The mod
                // cannot build either from a row. The altar of the Imps (#24215) and the training room (#24908) work on the PC of the player who uses them.
                Link(30);
                var loot = Blank<ArrayObj>(); Fields<List<object>>.Set(loot, new() { new object() }, "items"); Fields<int>.Set(loot, 1, "length");
                Mob own = null!;
                void Comes() => own = Bear(world.Client, type, 14);
                Use(world.Client);
                if (type == typeof(Imp)) Ms("Hook_ImpAltar_onActivate", (dc.en.inter.Hook_ImpAltar.orig_onActivate)((_, _, _) => Comes()), Blank<dc.en.inter.ImpAltar>(), world.Client.Hero, false);
                else if (type == typeof(Zombie)) Ms("Hook_TrainingMobSwitch_onActivate", (dc.en.inter.Hook_TrainingMobSwitch.orig_onActivate)((_, _, _) => Comes()), Blank<dc.en.inter.TrainingMobSwitch>(), world.Client.Hero, false);
                else Comes();
                own.loots = loot;
                Bear(world.Host, type, 40);
                int missing = 0;
                for (int i = 0; i < 60; i++) { Run(1); if (own.destroyed || own.life <= 0 || !own.visible) missing++; }
                LoneWaitIsOver(); Run(4);
                bool his = Owned(own);
                int rows = GuestRows.Length;
                Hit(Swing(500), own);
                Run(4);
                Expect("NoRowCanShowIt", missing == 0 && his && own.onDieDone && nativeDies.Count(m => ReferenceEquals(m, own)) == 1 && GuestRows.Length == rows && Phantoms(type).Length == 0,
                    $"{type.Name}: gone for {missing} frames, it is his={his}, and he kills it={own.onDieDone}");
            });
        foreach (var type in new[] { typeof(ThrowableMushroom), typeof(S_Worm) })
            Case("HeldWhenTheHostLeaves", () =>
            {
                // The host walks out before his row has come. Part 19 closes the consumer of the frame then, so nobody settles the births any more.
                Link(120);
                var own = Bear(world.Client, type, 14);
                Run(2);
                bool hidden = !own.visible && !world.Client.Entities.Contains(own);
                HostLeaves();
                Expect("HeldWhenTheHostLeaves", hidden && own.visible && own.life == 100 && !own.destroyed && world.Client.Entities.Contains(own) && Owned(own), $"{type.Name}: hidden before={hidden}, and it is his when the room is: shown={own.visible} life={own.life}");
                Link(30);
                Bear(world.Host, type, 14);
                var copy = Bear(world.Client, type, 16);
                Run(20);
                var built = Seen(world.Client, type).SingleOrDefault();
                HostLeaves();
                Expect("HeldWhenTheHostLeaves", built != null && built != copy && copy.destroyed && Seen(world.Client, type).SingleOrDefault() == built && Owned(built), $"{type.Name}: a second copy of the host's one goes ({copy.destroyed}), and the first is his");
            });
        foreach (var (other, built) in new[] { (true, false), (true, true), (false, false) })
            Case("EliteDoorsStayShut", () =>
            {
                // Malaise turns an enemy into an elite on one PC only (#34291). The doors of the room wait for the death of its last elite.
                Link(30, elite: other && !built);
                opened.Clear();
                var door = EliteDoor(world.Client);
                // Here the host's elite is a replica out of its row, and nothing makes an elite of it.
                if (built) { Bear(world.Host, typeof(ThrowableMushroom), 40, elite: true); Run(20); }
                bool plain = !built || Seen(world.Client, typeof(ThrowableMushroom)).Count(m => !m.elite && m.cx == 40) == 1;
                var stray = Bear(world.Client, typeof(ThrowableMushroom), 14, elite: true);
                Run(6); LoneWaitIsOver(); Run(4);
                Expect("EliteDoorsStayShut", plain && stray.destroyed && opened.Contains(door) == !other, $"another elite lives={other}, built from its row={built} ({Roster(typeof(ThrowableMushroom))}), the doors open={opened.Contains(door)}");
            });
        foreach (var type in new[] { typeof(ThrowableMushroom), typeof(S_Worm) })
        {
            Case("LoneBirthGoes", () =>
            {
                Link(30);
                int hurt = guestRowCount();
                var stray = Bear(world.Client, type, 14);
                Run(2);
                bool hidden = !Seen(world.Client, type).Any() && !world.Client.Entities.Contains(stray);
                bool there = !stray.destroyed;
                Run(20); LoneWaitIsOver(); Run(4);
                Expect("LoneBirthGoes", hidden && there && stray.destroyed && !stray.onDieDone && nativeDies.All(m => !ReferenceEquals(m, stray)) && guestRowCount() == hurt,
                    $"a {type.Name} that only the guest's game has made: out of sight at once={hidden}, gone={stray.destroyed}, without a death");
            });
            Case("LoneBirthClaimed", () =>
            {
                Link(120);
                // The replayed throw is faster than the row.
                var native = Bear(world.Client, type, 14);
                Run(2);
                bool early = Seen(world.Client, type).Any();
                Bear(world.Host, type, 14);
                Run(40);
                Expect("LoneBirthClaimed", !early && Seen(world.Client, type).SingleOrDefault() == native && native.life == 100 && !native.onDieDone && Twins(type),
                    $"{type.Name}, the same birth on both PCs: seen before the row={early}, then the native one, {Roster(type)}");
                LoneWaitIsOver(); Run(4);
                Expect("LoneBirthClaimed", !native.destroyed && Twins(type), $"{type.Name}: and it stays");
            });
        }
        Case("Worms", () =>
        {
            // StiltVillage, both players fight a WormZombie. Its throw (#29003) bears worms on each PC, and four of the nine lie in the same cells. Its
            // constructor (#20897) wants the kind, and without one the game reads the table of enemies at nothing.
            Link(60);
            wormKinds.Clear(); tiers.Clear();
            world.Client.Level.map.mobDmgTier = 7; world.Client.Level.map.mobLifeTier = 5;
            int[] his = { 12, 13, 14, 15, 16, 17, 18, 19, 20 }, own = { 12, 14, 16, 18, 22, 24, 26, 28, 30 };
            foreach (int cx in own) Bear(world.Client, typeof(S_Worm), cx);
            foreach (int cx in his) Bear(world.Host, typeof(S_Worm), cx);
            int phantoms = 0;
            for (int i = 0; i < 60; i++) { Run(1); phantoms = Math.Max(phantoms, i < 1 ? 0 : Phantoms(typeof(S_Worm)).Length); }
            LoneWaitIsOver(); Run(4);
            // Mob's constructor (#5078) looks the enemy up under this very argument.
            Expect("WormKind", wormKinds.Count == 5 && wormKinds.All(k => k == WormKind), $"built {wormKinds.Count} worms with the kind [{string.Join(",", wormKinds.Distinct())}]");
            bool same = Twins(typeof(S_Worm));
            string first = Roster(typeof(S_Worm));
            foreach (var m in Seen(world.Host, typeof(S_Worm)).Take(3).ToArray()) { Use(world.Host); m.life = 0; m.onDie(); }
            Run(20);
            bool fewer = Twins(typeof(S_Worm)) && Seen(world.Client, typeof(S_Worm)).Count() == 6;
            // The guest kills one that his own game never had.
            if (Seen(world.Client, typeof(S_Worm)).SingleOrDefault(m => m.cx == 19) is { } prey) OnGuest(() => Hit(Swing(500), prey));
            Run(30);
            Expect("Worms", phantoms == 0 && same && fewer && Twins(typeof(S_Worm)) && Seen(world.Host, typeof(S_Worm)).Count() == 5 && wormKinds.Count == 5 && tiers.Count == 5 && tiers.All(t => t == "7/5"),
                $"only on the guest's PC: {phantoms}, {first}; three killed by the host: {fewer}; one by the guest: {Roster(typeof(S_Worm))}; built {wormKinds.Count} with the tiers [{string.Join(",", tiers.Distinct())}]");
        });
        Case("RowFirst", () =>
        {
            Link(30);
            tiers.Clear();
            world.Client.Level.map.mobDmgTier = 7; world.Client.Level.map.mobLifeTier = 5;
            Bear(world.Host, typeof(ThrowableMushroom), 14);
            Run(20);
            Expect("RowFirst", string.Join(",", tiers) == "7/5", $"its blows count as those of the level's enemies: tiers [{string.Join(",", tiers)}]");
            var built = Seen(world.Client, typeof(ThrowableMushroom)).SingleOrDefault();
            var native = Bear(world.Client, typeof(ThrowableMushroom), 14);
            Run(4);
            Expect("RowFirst", built != null && built.destroyed && Seen(world.Client, typeof(ThrowableMushroom)).SingleOrDefault() == native && Twins(typeof(ThrowableMushroom)),
                "the guest's own one takes the place of the replica, " + Roster(typeof(ThrowableMushroom)));
            // One cell further it is not the same one.
            var next = Bear(world.Client, typeof(ThrowableMushroom), 15);
            Run(4);
            Expect("RowFirst", !Seen(world.Client, typeof(ThrowableMushroom)).Contains(next) && Twins(typeof(ThrowableMushroom)), "a second one a cell further has no row, " + Roster(typeof(ThrowableMushroom)));
        });
        Case("SamePlaceAgain", () =>
        {
            Link(30);
            var first = Bear(world.Client, typeof(Spawnling), 14);
            Bear(world.Host, typeof(Spawnling), 14);
            Run(20);
            bool bound = Id(world.Client, first) > 0;
            var second = Bear(world.Client, typeof(Spawnling), 14);
            Run(6);
            Expect("SamePlaceAgain", bound && Id(world.Client, first) > 0 && Seen(world.Client, typeof(Spawnling)).SingleOrDefault() == first,
                $"a later one of the guest's own in the same place takes nothing from the host's enemy, {Roster(typeof(Spawnling))}");
        });
        Case("LostBindingGoes", () =>
        {
            Link(30);
            var first = Bear(world.Client, typeof(Spawnling), 14);
            var walker = Bear(world.Host, typeof(Spawnling), 14);
            Run(20);
            bool bound = Id(world.Client, first) > 0;
            Use(world.Host); Place(walker, X(walker) + 72, Ground);
            Bear(world.Host, typeof(Spawnling), 14); // two of a kind with one place: no row can name it any more
            Run(40);
            Expect("LostBindingGoes", bound && Phantoms(typeof(Spawnling)).Length == 0 && Twins(typeof(Spawnling)) && Seen(world.Client, typeof(Spawnling)).Count() == 2,
                "the enemy that has lost its number goes when the replica comes, " + Roster(typeof(Spawnling)));
        });
        // MOBFIX. The host's enemy leaves the world without a death: it falls out of the map (Entity.fixedUpdate #950, onLeaveMap #941), an Imp goes after its time
        // (#20354), a Skull bursts (#21010). The game calls destroy and no onDie. Test-RoomOwners has the same with the manifests and fences in front.
        foreach (int rtt in new[] { 30, 120, 250 })
            foreach (var what in new[] { "an enemy", "an elite", "a summon", "struck", "killed on his screen", "asleep", "gone here already" })
                Case("GoneWithoutDeath", () =>
                {
                    Link(rtt, elite: what == "an elite", twin: true, hp: 100);
                    onFrame = (peer, time) => { Registry(peer, time); if (peer.Host) Ms("FlushHostDeathTombstoneResends", server); };
                    var (his, own) = (enemy, replica);
                    // Another one of its kind stands in the same cell.
                    Bear(world.Host, typeof(ThrowableMushroom), 14); Bear(world.Host, typeof(ThrowableMushroom), 14); Run(rtt * 60 / 1000 + 20);
                    if (what == "a summon") { his = Seen(world.Host, typeof(ThrowableMushroom)).Last(); int id = Id(world.Host, his); own = Seen(world.Client, typeof(ThrowableMushroom)).Single(m => Id(world.Client, m) == id); }
                    if (what == "asleep") { own.isOnScreen = false; own.isOutOfGame = true; }
                    if (what == "gone here already") { Use(world.Client); own.destroy(); Run(4); }
                    if (what is "struck" or "killed on his screen") OnGuest(() => Hit(Swing(what == "struck" ? 20 : 500), own));
                    int deaths = nativeDies.Count, mushrooms = Seen(world.Host, typeof(ThrowableMushroom)).Count() - (what == "a summon" ? 1 : 0);
                    OnHost(() => his.destroy());
                    int gone = -1;
                    for (int i = 0; i < rtt * 60 / 1000 + 200; i++) { Run(1); if (gone < 0 && own.destroyed) gone = i; }
                    Use(world.Client);
                    bool alone = Seen(world.Client, own.GetType()).Count() == (what == "a summon" ? mushrooms : 0), twin = !twins.Host.destroyed && !twins.Guest.destroyed && twins.Guest.life > 0;
                    int others = Seen(world.Client, typeof(ThrowableMushroom)).Count(m => NetIdOf(m) > 0);
                    Expect("GoneWithoutDeath", gone >= 0 && gone <= rtt * 60 / 2000 + 14 && !own.onDieDone && nativeDies.Count == deaths && alone && twin && others == mushrooms && !world.Host.Sent.Any(l => l.StartsWith("MOBDIE|", StringComparison.Ordinal)),
                        $"rtt={rtt} {what}: it goes on the guest's screen {gone} frames later, without a death={!own.onDieDone && nativeDies.Count == deaths}, nobody takes its place={alone}, the others stay={twin && others == mushrooms} ({others})");
                    onFrame = Registry;
                });
        Case("OwnPets", () =>
        {
            Link(30);
            var pets = new[] { typeof(S_HeroChicken), typeof(S_Cat), typeof(S_Fly) }.Select(t => Bear(world.Client, t, 12, ally: true)).ToArray();
            Run(20); LoneWaitIsOver(); Run(4);
            Expect("OwnPets", pets.All(p => !p.destroyed && p.visible && p.life == 100 && world.Client.Entities.Contains(p)), "nobody touches the pets of the guest");
        });
        Case("OwnFight", () =>
        {
            // Test-RoomOwners has the same with the real gate in front of the consumer.
            Link(30);
            HostLeaves();
            var own = Bear(world.Client, typeof(Spawnling), 14);
            Use(world.Client);
            Ms("RunClientIncomingFrameConsume", guest);
            LoneWaitIsOver();
            Ms("RunClientIncomingFrameConsume", guest);
            Expect("OwnFight", !own.destroyed && own.visible && world.Client.Entities.Contains(own), "an enemy from his own fight without the host is his");
        });
        Case("InAScene", () =>
        {
            Link(30);
            var scene = Blank<dc.GameCinematic>(); scene.destroyed = false;
            var game = Blank<dc.pr.Game>(); game.curCine = scene;
            world.Client.Level.game = game;
            var actor = Bear(world.Client, typeof(Zombie), 14);
            Run(20); LoneWaitIsOver(); Run(4);
            bool plays = !actor.destroyed && actor.visible;
            scene.destroyed = true;
            Run(4);
            Expect("InAScene", plays && !Seen(world.Client, typeof(Zombie)).Contains(actor), $"a scene of the guest keeps the enemy that it has built ({plays}) until it is over");
        });
        Case("TheRoomEnds", () =>
        {
            Link(30);
            var stray = Bear(world.Client, typeof(Spawnling), 14);
            Run(4);
            Use(world.Client);
            Ms("ResetMobTrackingLocked", "offline");
            Expect("TheRoomEnds", stray.destroyed || !stray.visible, "nobody comes back into view when the registry of the room goes");
        });
    }
    static int guestRowCount() => GuestRows.Length;

    // ================= a blow that is blocked =================
    static void Blocked()
    {
        // BumpBoots.hitFromWeapon (#35281) asks isSuccess for its affects, but not for the last kick (74) and the bump.
        void Kick(Mob m, bool last)
        {
            var a = Swing(20, x => x.source = ReferenceEquals(m, replica) ? world.Client.Hero : world.Host.Hero);
            Hit(a, m);
            if (last) Loosen(m);
            Bump(m, .88, -.26);
        }
        foreach (int rtt in Trips)
            foreach (bool last in new[] { false, true })
                Case("BlockedKick", () =>
                {
                    // Offline: the same kick of the host's own hero.
                    Link(rtt, elite: last);
                    foreach (var m in new[] { enemy, replica }) { AffectsOf(m).Add(101); AffectsOf(m).Add(28); Fields<double>.Set(m, last ? .6 : 0, "resist"); }
                    double from = X(enemy);
                    OnHost(() => Kick(enemy, last));
                    Run(60);
                    double offline = X(enemy) - from;
                    Link(rtt, elite: last);
                    foreach (var m in new[] { enemy, replica }) { AffectsOf(m).Add(28); Fields<double>.Set(m, last ? .6 : 0, "resist"); }
                    from = X(enemy);
                    int rows = GuestRows.Length;
                    OnGuest(() => Kick(replica, last));
                    Run(90);
                    double host = X(enemy) - from, seen = X(replica) - from, back = Worst(Moves(trackX, from).Select(d => -d));
                    Expect("BlockedKick", offline > 5 && Math.Abs(host - offline) < .5 && Math.Abs(seen - offline) < 1 && back < 1 && enemy.life == 100_000 && Rows(world.Host.Sent, "hitres").Last().Split('|')[3] == "hit",
                        $"rtt={rtt}{(last ? " last kick on an elite" : "")}: offline {offline:0.#} px, the host's enemy {host:0.#}, the guest's {seen:0.#}, back={back:0.##} rows={string.Join(" ", GuestRows.Skip(rows).Select(Push))}");
                });
        Case("BlockedDive", () =>
        {
            Link(30);
            foreach (var m in new[] { enemy, replica }) AffectsOf(m).Add(28);
            double from = X(enemy);
            OnGuest(() => { Bump(replica, .6, 0); GuestHits(20); Affect(replica, Stun, 1); });
            Run(60);
            Expect("BlockedDive", X(enemy) - from > 5 && Math.Abs(Off) < 1 && AffectsOf(enemy).Contains(Stun), $"a push in front of the strike and a stun behind it: {X(enemy) - from:0.#} px, off={Off:0.##} {Seat}");
        });
        Case("BlockedTick", () =>
        {
            Link(30);
            foreach (var m in new[] { enemy, replica }) AffectsOf(m).Add(101);
            int rows = GuestRows.Length;
            OnGuest(() => { GuestHits(0, a => Dot(a, 2)); Bump(replica, .6, 0); });
            Run(20);
            Expect("BlockedTick", GuestRows.Length == rows, "a tick of poison without damage moves nobody, rows=" + string.Join(" ", GuestRows.Skip(rows).Select(Push)));
        });
        Case("BlockedOther", () =>
        {
            Link(30, twin: true);
            AffectsOf(replica).Add(28); AffectsOf(enemy).Add(28);
            double from = X(twins.Host);
            OnGuest(() => { GuestHits(20); Bump(twins.Guest, .6, 0); });
            Run(30);
            Expect("BlockedOther", Math.Abs(X(twins.Host) - from) < .5, $"the strike on one enemy proves nothing for another: {X(twins.Host) - from:0.##} px");
        });
    }

    // ================= a boss =================
    static readonly Type Behemoth = typeof(dc.en.mob.boss.Behemoth);
    static void BothResist(double share, params int[] ids) { foreach (var m in new[] { enemy, replica }) foreach (int id in ids) Fields<double>.Set(m, share, "resist" + id); }
    static void Bosses()
    {
        foreach (int rtt in Trips)
            Case("BossStunned", () =>
            {
                // Behemoth takes three quarters (#11654). The guest sees it when the host's keyframe says so, and never longer.
                Link(rtt, type: Behemoth);
                BothResist(.25, controls);
                given.Clear();
                OnGuest(() => { GuestHits(20); Affect(replica, Stun, 2); });
                Run(1);
                bool early = Worn(replica) != "";
                int first = -1, last = -1, host = -1;
                for (int i = 0; i < 260; i++)
                {
                    Run(1);
                    if (AffectsOf(replica).Contains(Stun)) { if (first < 0) first = i; last = i; }
                    if (AffectsOf(enemy).Contains(Stun)) host = i;
                }
                Expect("BossStunned", !early && given.SequenceEqual(new (int, double, bool?)[] { (Stun, 2, null) }) && first >= 0 && first * 1000 / 60 <= rtt + 130 && host is > 80 and < 125 && last - host is >= 0 and var tail && tail * 1000 / 60 <= rtt / 2 + 130 && Worn(replica) == "",
                    $"rtt={rtt}: given {string.Join(" ", given)}, the guest sees it from frame {first} to {last}, the host's boss is free at {host}");
            });
        Case("BossTakesAllFour", () =>
        {
            Link(60, type: Behemoth);
            BothResist(.25, controls);
            given.Clear();
            OnGuest(() => { GuestHits(20); foreach (int id in controls) Affect(replica, id, 2); });
            Run(20);
            bool both = controls.All(id => AffectsOf(enemy).Contains(id) && AffectsOf(replica).Contains(id));
            Run(200);
            Expect("BossTakesAllFour", both && given.Count == 4 && Worn(enemy) == "" && Worn(replica) == "", $"both={both} given={given.Count} {Seat}");
        });
        Case("BossWithstands", () =>
        {
            Link(60, type: Behemoth);
            BothResist(1, controls);
            OnGuest(() => { GuestHits(20); foreach (int id in controls) Affect(replica, id, 2); });
            bool seen = false;
            for (int i = 0; i < 60; i++) { Run(1); seen |= Worn(replica) != "" || Worn(enemy) != ""; }
            Expect("BossWithstands", !seen && enemy.life == 99_980 && replica.life == 99_980, $"nobody sees anything on a boss that resists: {seen}, and the damage counts");
        });
        Case("BossByOwnAction", () =>
        {
            // A stun grenade does no damage.
            Link(30, type: Behemoth);
            BothResist(.25, controls);
            OnGuest(() => Trigger(Own<Stunning>(world.Client), () => { Bump(replica, .3, 0); Affect(replica, Stun, 2); }));
            Run(20);
            Expect("BossByOwnAction", Full(GuestRows.Last()).EndsWith(":2000,0,0,0", StringComparison.Ordinal) && AffectsOf(enemy).Contains(Stun) && AffectsOf(replica).Contains(Stun), $"rows={string.Join(" ", GuestRows.Select(Full))} {Seat}");
        });
        Case("BossDoesItToItself", () =>
        {
            // Behemoth's own code stuns it on both seats, for example when it runs into a wall. No keyframe takes the replica's one away.
            Link(30, type: Behemoth);
            int rows = GuestRows.Length;
            OnGuest(() => Affect(replica, Stun, 1));
            Run(20);
            Expect("BossDoesItToItself", GuestRows.Length == rows && Worn(enemy) == "" && AffectsOf(replica).Contains(Stun), $"rows={GuestRows.Length - rows} {Seat}");
        });
        Case("BossInAScene", () =>
        {
            Link(30, type: Behemoth);
            var scene = Blank<dc.GameCinematic>(); scene.destroyed = false;
            var game = Blank<dc.pr.Game>(); game.curCine = scene;
            world.Host.Level.game = game;
            OnGuest(() => Trigger(Own<Stunning>(world.Client), () => Affect(replica, Stun, 2)));
            Run(30);
            Expect("BossInAScene", Worn(enemy) == "" && Worn(replica) == "" && Rows(world.Host.Sent, "hitres").Last().Split('|')[3] == "none", $"a scene of the host refuses it, {Seat}");
        });
        Case("BossKeepsAttacking", () =>
        {
            // His attack from before the stun reaches the guest, who has seen no stun yet.
            Link(120, type: Behemoth);
            played.Clear();
            OnGuest(() => { GuestHits(20); Affect(replica, Freeze, 2); });
            Run(1);
            HostAttacks("@oldprep:slash");
            Run(5);
            Use(world.Client);
            Expect("BossKeepsAttacking", played.Count == 1, "attacks of the boss in front of the host's answer: " + played.Count);
        });
        foreach (var type in new[] { typeof(dc.en.mob.boss.death.Death), typeof(dc.en.mob.boss.Dooku), typeof(AmazonBrutal) })
            Case("BossOwnClass", () =>
            {
                // What their classes do in front of Mob.setAffectS happens to the host's boss only (#10741, #10960, #7204).
                Link(30, type: type);
                given.Clear(); ofClass.Clear();
                OnGuest(() => { GuestHits(20); OfItsClass(replica, Stun, 2); });
                Run(10);
                bool host = given.SequenceEqual(new (int, double, bool?)[] { (Stun, 2, null) }) && ofClass.Count == 0;
                Use(world.Host);
                FieldOf(typeof(DeadCellsMultiplayerMod.Ghost.KingWeaponHooks), "t_avatarBullet").SetValue(null, true);
                try { OfItsClass(enemy, Stun, 2); }
                finally { FieldOf(typeof(DeadCellsMultiplayerMod.Ghost.KingWeaponHooks), "t_avatarBullet").SetValue(null, false); }
                bool mirrored = ofClass.Count == 0;
                OfItsClass(enemy, Stun, 2);
                Expect("BossOwnClass", host && mirrored && ofClass.Count == 1, $"{type.Name}: given {string.Join(" ", given)}, its own code ran {ofClass.Count} times, not for the partner's mirrored weapon={mirrored}");
            });
        Case("BossKicked", () =>
        {
            // The last kick makes the enemy loose for its own bump and for no other one.
            Link(30, type: Behemoth);
            foreach (var m in new[] { enemy, replica }) Fields<double>.Set(m, .9, "resist");
            OnGuest(() => { GuestHits(20); Loosen(replica); Bump(replica, 1, 0); });
            Run(20);
            string first = Push(GuestRows.Last());
            OnGuest(() => { GuestHits(20); Bump(replica, 1, 0); });
            Run(60);
            Expect("BossKicked", first == "20:794,0" && Push(GuestRows.Last()) == "20:1024,0" && Math.Abs(Off) < 1.5, $"sent {first} and {Push(GuestRows.Last())}, end off={Off:0.##}");
        });
        foreach (int rtt in Trips)
            Case("BossStunnedFirst", () =>
            {
                // The God Axe on its way back (#21966) and the death wave of the Scythe Claw (#35328) push and stun in front of their hit.
                Link(rtt, type: Behemoth);
                BothResist(.25, controls);
                foreach (var m in new[] { enemy, replica }) Fields<double>.Set(m, .9, "resist");
                given.Clear();
                int rows = GuestRows.Length;
                OnGuest(() => { Bump(replica, .4, 0); Affect(replica, Stun, 2); GuestHits(20); });
                Run(1);
                bool early = Worn(replica) != "" || replica.bdx != 0;
                Run(rtt * 60 / 1000 + 20);
                Expect("BossStunnedFirst", !early && SentFrom(rows).SequenceEqual(new[] { "20:410,0:2000,0,0,0" }) && given.SequenceEqual(new (int, double, bool?)[] { (Stun, 2, null) }) && PushedOnHost == 1 &&
                    AffectsOf(enemy).Contains(Stun) && AffectsOf(replica).Contains(Stun), $"rtt={rtt}: on his own screen first={early}, sent {string.Join(" ", SentFrom(rows))}, {Seat}");
            });
        Case("BossStunnedFirst", () =>
        {
            // Without a strike it was the boss itself. It happens on this screen, once and in the same frame.
            Link(30, type: Behemoth);
            int rows = GuestRows.Length;
            bumps.Clear();
            OnGuest(() => { Bump(replica, .4, 0); Affect(replica, Stun, 1); });
            Run(1);
            bool now = AffectsOf(replica).Contains(Stun) && bumps.Count(b => ReferenceEquals(b.Mob, replica)) == 1;
            Run(20);
            Expect("BossStunnedFirst", now && GuestRows.Length == rows && bumps.Count == 1 && Worn(enemy) == "", $"no strike: here at once={now}, rows={GuestRows.Length - rows}, bumps={bumps.Count} {Seat}");
            // A strike that waits for the wire takes nothing along.
            Link(30, type: Behemoth);
            OnGuest(() => { Bump(replica, .4, 0); Affect(replica, Stun, 1); Close(); GuestHits(20); });
            Run(4);
            Expect("BossStunnedFirst", AffectsOf(replica).Contains(Stun) && Worn(enemy) == "", $"a held strike: it stays on his screen, {Seat}");
        });
        foreach (var type in new[] { typeof(dc.en.mob.boss.Collector), typeof(dc.en.mob.boss.KingsHand) })
            foreach (bool first in new[] { true, false })
                Case("BossMovesItself", () =>
                {
                    // The spin of the Collector (#7689) and the jump of the Hand of the King (#10511) come behind the method of their base class. The host's
                    // boss does the same by itself.
                    Link(30, type: type);
                    foreach (var m in new[] { enemy, replica }) Fields<double>.Set(m, .9, "resist");
                    int rows = GuestRows.Length;
                    bumps.Clear();
                    void Step() => StepOfItsClass(replica, () => { Bump(replica, 1, 0); Bump(replica, .5, -.85, true); });
                    OnGuest(() => { if (!first) Step(); GuestHits(20); if (first) Step(); });
                    Run(10);
                    Expect("BossMovesItself", SentFrom(rows).SequenceEqual(new[] { "20:0,0:0,0,0,0" }) && PushedOnHost == 0 && bumps.Count(b => ReferenceEquals(b.Mob, replica)) == 2,
                        $"{type.Name}, strike first={first}: sent {string.Join(" ", SentFrom(rows))}, {bumps.Count(b => ReferenceEquals(b.Mob, replica))} bumps of its own here");
                });

        Case("BossWithstandsTheKick", () =>
        {
            // The last kick of the Bump Boots asks for no success (#35281), whoever stands behind the shield.
            Link(30, type: Behemoth);
            foreach (var m in new[] { enemy, replica }) { AffectsOf(m).Add(28); Fields<double>.Set(m, .9, "resist"); }
            int rows = GuestRows.Length;
            OnGuest(() => { GuestHits(20); Bump(replica, 1.2, 0); });
            Run(1);
            bool still = replica.bdx == 0;
            Run(60);
            Expect("BossWithstandsTheKick", still && SentFrom(rows).SequenceEqual(new[] { "0:1229,0:0,0,0,0" }) && PushedOnHost == 1 && enemy.life == 100_000 && Math.Abs(Off) < 1.5, $"sent {string.Join(" ", SentFrom(rows))}, off={Off:0.##}");
        });
        Case("BossOfTheGuest", () =>
        {
            Link(30, type: Behemoth);
            HostLeaves();
            int rows = GuestRows.Length;
            GuestHits(20); Affect(replica, Stun, 1); Bump(replica, .5, 0);
            Use(world.Client);
            // The host keeps the bosses of a room that he has left, and no strike can reach him there. So the item works here as before.
            Expect("BossOfTheGuest", Worn(replica) != "" && replica.bdx > 0 && GuestRows.Length == rows, $"rows={GuestRows.Length - rows} pushed by {replica.bdx} {Seat}");
        });
        foreach (int rtt in Trips)
            Case("BossMoves", () =>
            {
                Link(rtt, type: Behemoth);
                foreach (var m in new[] { enemy, replica }) Fields<double>.Set(m, .9, "resist");
                double from = X(enemy);
                OnHost(() => Bump(enemy, 1.2, 0));
                Run(60);
                double offline = X(enemy) - from;
                Link(rtt, type: Behemoth);
                foreach (var m in new[] { enemy, replica }) Fields<double>.Set(m, .9, "resist");
                from = X(enemy);
                OnGuest(() => { GuestHits(20); Bump(replica, 1.2, 0); });
                Run(90);
                double back = Worst(Moves(trackX, from).Select(d => -d));
                Expect("BossMoves", offline > 5 && Math.Abs(X(enemy) - from - offline) < .1 && Math.Abs(Off) < 1.5 && back < .5, $"rtt={rtt}: offline {offline:0.#} px, the host's boss {X(enemy) - from:0.#}, the guest's {X(replica) - from:0.#}, back={back:0.##}");
            });
    }
    // The VM dispatches to the class of the boss first. Its own code shortens the time here.
    static readonly List<Mob> ofClass = new();
    static void OfItsClass(Mob m, int id, double seconds)
    {
        void Own(Mob self, int i, double s, bool? g) { ofClass.Add(self); Affect(self, i, s * .3, g); }
        var none = Ref<double>.Null;
        if (m is dc.en.mob.boss.death.Death death)
        {
            dc.en.mob.boss.death.Hook_Death.orig_setAffectS body = (self, i, s, _, g) => Own(self, i, s, g);
            if (Route<dc.en.mob.boss.death.Hook_Death.hook_setAffectS>("Hook_Death.setAffectS") is { } route) route(body, death, id, seconds, none, null); else body(death, id, seconds, none, null);
        }
        else if (m is dc.en.mob.boss.Dooku dooku)
        {
            dc.en.mob.boss.Hook_Dooku.orig_setAffectS body = (self, i, s, _, g) => Own(self, i, s, g);
            if (Route<dc.en.mob.boss.Hook_Dooku.hook_setAffectS>("Hook_Dooku.setAffectS") is { } route) route(body, dooku, id, seconds, none, null); else body(dooku, id, seconds, none, null);
        }
        else
        {
            Hook_AmazonBrutal.orig_setAffectS body = (self, i, s, _, g) => Own(self, i, s, g);
            if (Route<Hook_AmazonBrutal.hook_setAffectS>("Hook_AmazonBrutal.setAffectS") is { } route) route(body, (AmazonBrutal)m, id, seconds, none, null); else body((AmazonBrutal)m, id, seconds, none, null);
        }
    }
    static int PushedOnHost => bumps.Count(b => ReferenceEquals(b.Mob, enemy));
    // Its class goes on when the method of the base class has returned.
    static void StepOfItsClass(Mob m, Action own)
    {
        if (m is dc.en.mob.boss.Collector collector && Route<dc.en.mob.boss.Hook_Collector.hook_fixedUpdate>("Hook_Collector.fixedUpdate") is { } spin) spin(_ => own(), collector);
        else if (m is dc.en.mob.boss.KingsHand hand && Route<dc.en.mob.boss.Hook_KingsHand.hook_fixedUpdate>("Hook_KingsHand.fixedUpdate") is { } jump) jump(_ => own(), hand);
        else own();
    }

    // ================= the partner's numbers =================
    static int NumbersShown => effects.Count(e => e.StartsWith("number ", StringComparison.Ordinal));
    static void PartnerNumbers()
    {
        Case("EveryStrikeANumber", () =>
        {
            // A sword combo with 95 ms between two strikes, and two daggers that strike in one frame.
            Begin(hp: 100_000);
            effects.Clear();
            for (int i = 0; i < 7; i++)
            {
                HostStrike(10 + i);
                if (i == 3) HostStrike(50);
                ToGuest(); GuestFrame();
                System.Threading.Thread.Sleep(i % 2 == 0 ? 95 : 15);
            }
            Expect("EveryStrikeANumber", NumbersShown == 8 && effects.Count(e => e == "flash") == 8, $"8 strikes of the host on one enemy, {NumbersShown} numbers");
        });
        Case("Crowd", () =>
        {
            Begin(hp: 100_000);
            effects.Clear();
            for (int i = 0; i < 120; i++) HostStrike(1 + i % 7);
            ToGuest(); GuestFrame();
            int burst = NumbersShown;
            Expect("Crowd", burst is >= 25 and <= 40 && replica.life == enemy.life, $"120 hits in one frame show {burst} numbers, and the HP is right");
            Begin(hp: 100_000);
            effects.Clear();
            var time = Stopwatch.StartNew();
            int sent = 0;
            while (time.ElapsedMilliseconds < 1500)
            {
                if (sent * 30 <= time.ElapsedMilliseconds) { HostStrike(5); sent++; ToGuest(); GuestFrame(); }
                System.Threading.Thread.Sleep(2);
            }
            Expect("Crowd", NumbersShown == sent, $"33 strikes a second for a while: {sent} strikes, {NumbersShown} numbers");
        });
        Case("BleedLeavesRoom", () =>
        {
            Begin(hp: 100_000);
            effects.Clear();
            for (int i = 0; i < 60; i++) HostStrike(2, a => Dot(a, 1));
            for (int i = 0; i < 10; i++) HostStrike(40);
            ToGuest(); GuestFrame();
            int ticks = effects.Count(e => e.StartsWith("number 2 ", StringComparison.Ordinal)), strikes = effects.Count(e => e.StartsWith("number 40 ", StringComparison.Ordinal));
            Expect("BleedLeavesRoom", strikes == 10 && ticks is > 5 and < 25, $"60 ticks and 10 strikes in one frame: {ticks} and {strikes} numbers");
        });
    }

    // ================= the cells of the floor =================
    // Solid from this row on. A standing enemy has cy = FloorRow - 1 and yr = 1 (#949).
    const int FloorRow = 7;
    static bool SolidRow(int cy) => cy >= FloorRow;
    static void CellStep(Mob m)
    {
        m.xr += m.dx + m.bdx;
        while (m.xr > 1) { m.cx++; m.xr--; }
        while (m.xr < 0) { m.cx--; m.xr++; }
        m.dx = Fade(m.dx, .3); m.bdx = Fade(m.bdx, .82);
        double speed = m.dy + m.bdy;
        // The game sets an enemy down that stands just above the ground (ops 1781 to 1929).
        if (speed == 0 && m.yr < 1 && 1 - m.yr <= .3 && SolidRow(m.cy + 1)) { m.yr = 1; return; }
        if (speed == 0 && m.yr == 1 && SolidRow(m.cy + 1)) return;
        m.dy += .065; speed = m.dy + m.bdy;
        m.yr += speed;
        // From inside the ground it falls on: only the upper edge of a cell holds it (op 2810).
        if (m.yr >= 1 && SolidRow(m.cy + 1) && !SolidRow(m.cy) && speed >= 0) { m.yr = 1; m.dy = m.bdy = 0; return; }
        while (m.yr > 1) { m.cy++; m.yr--; }
        while (m.yr < 0) { m.cy--; m.yr++; }
        m.dy *= .94; m.bdy = Fade(m.bdy, .94);
    }
    static (double Down, double Up) Settle(Mob m, int steps)
    {
        double down = 0, up = 0, last = Y(m);
        for (int i = 0; i < steps; i++)
        {
            world.Client.Level.ftime += 2;
            Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)CellStep, m);
            down = Math.Max(down, Y(m) - Ground); up = Math.Max(up, last - Y(m)); last = Y(m);
        }
        return (down, up);
    }
    static IntPtr tiles;
    static LevelMap Map(Level level)
    {
        var map = level.map;
        const int Wide = 64, High = 16;
        if (tiles == IntPtr.Zero)
        {
            tiles = Marshal.AllocHGlobal(Wide * High * 4);
            for (int i = 0; i < Wide * High; i++) Marshal.WriteInt32(tiles, i * 4, SolidRow(i / Wide) ? 1 : 0);
        }
        var cells = Blank<ArrayBytes_Int>();
        cells.bytes = tiles; Fields<int>.Set(cells, Wide * High, "length");
        map.collisions = cells; map.wid = Wide; map.hei = High;
        return map;
    }
    static void Feet()
    {
        void Sleep(bool asleep) { replica.isOnScreen = !asleep; replica.isOutOfGame = asleep; }
        Case("WakesOnTheFloor", () =>
        {
            Link(30);
            hostWalk = .1; Run(30); hostWalk = 0;
            Use(world.Client);
            Sleep(true);
            Run(20);
            var place = typeof(CoopSyncFixes).GetMethod("PlaceSleepingReplica", Any)!;
            Invoke(place, null, replica, X(enemy), Y(enemy));
            double asleep = Y(replica);
            Sleep(false);
            var (down, up) = Settle(replica, 40);
            Expect("WakesOnTheFloor", Math.Abs(asleep - Ground) < .1 && down < .1 && up < .1, $"an enemy that slept at the host's place {Y(enemy):0.##} wakes: falls {down:0.#} px into the ground, is lifted by {up:0.#}");
        });
        Case("SleepsWithoutWork", () =>
        {
            Link(30);
            Use(world.Client);
            Sleep(true);
            var place = typeof(CoopSyncFixes).GetMethod("PlaceSleepingReplica", Any)!;
            placings = 0;
            for (int i = 0; i < 10; i++) { Invoke(place, null, replica, X(enemy) + 2, Y(enemy)); if (i == 4) CellStep(replica); }
            int still = placings;
            Fields<bool>.Set(replica, false, "hasGravity");
            Invoke(place, null, replica, X(enemy) + 2, 96.0);
            Expect("SleepsWithoutWork", still == 1 && Math.Abs(Y(replica) - 96) < 1e-9, $"placed {still} times for ten equal rows, and one that flies exactly where the row says: {Y(replica)}");
        });
        Case("BuiltOnTheFloor", () =>
        {
            Link(30);
            onFrame = Registry;
            var born = Bear(world.Host, typeof(Spawnling), 14);
            Run(20);
            onFrame = Age;
            var built = Seen(world.Client, typeof(Spawnling)).SingleOrDefault() ?? throw new InvalidOperationException("no replica");
            Use(world.Client);
            // As the mod has built it, before the first native step.
            var made = (Mob)Ms("CreateClientMobReplica", "Spawnling|Spawnling", X(born), Y(born), false)!;
            var (down, up) = Settle(made, 40);
            Expect("BuiltOnTheFloor", down < .1 && up < .1, $"a new enemy falls {down:0.#} px into the ground, is lifted by {up:0.#}");
        });
        Case("LeapLands", () =>
        {
            foreach (var (what, hostY, speed) in new[] { ("at the end of its leap", Ground, 0.0), ("just above the ground, still falling", Ground - 3, .4) })
            {
                Link(30);
                Use(world.Client);
                Map(world.Client.Level);
                Place(replica, X(enemy), Ground - 8);
                replica.dy = .2;
                double down = 0, up = 0, last = Y(replica);
                for (int i = 0; i < 12; i++)
                {
                    world.Client.Level.ftime += 2;
                    var target = Activator.CreateInstance(ms.GetNestedType("ClientMobState", Any)!, Inst, null,
                        new object[] { X(enemy), i < 4 ? hostY : Ground, 1, 100_000, 100_000, "jumpAtk~1~0", "", 6000.0 + i, 0.0, i < 4 ? speed : 0.0, world.Client.Level.ftime - 4, false, false }, null)!;
                    ((IDictionary)FieldOf(ms, "clientMobTargets").GetValue(null)!)[replica] = target;
                    Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)CellStep, replica);
                    down = Math.Max(down, Y(replica) - Ground); up = Math.Max(up, last - Y(replica)); last = Y(replica);
                }
                Expect("LeapLands", down < .1 && up < 8, $"{what}: {down:0.#} px into the ground, lifted by {up:0.#}");
            }
        });
    }
    static int placings;
    static void CountPlacing() => placings++;

    // ================= the wind-up of an attack =================
    sealed class Blade
    {
        internal OldMobSkill Skill = null!;
        internal readonly List<double> WindUps = new(), Blows = new();
        internal int Hurt, Unannounced;
        internal double Since = double.NaN;
    }
    static readonly Dictionary<Mob, Blade> blades = new(ReferenceEqualityComparer.Instance);
    static readonly dc.String slash = (dc.String)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.String));
    static bool NameOf(object __instance, ref string __result)
    {
        if (ReferenceEquals(__instance, slash)) { __result = "slash"; return false; }
        return !names.TryGetValue(__instance, out __result!);
    }
    static bool HasSkill(Mob __instance, ref bool __result) { __result = blades.ContainsKey(__instance); return false; }
    static bool GetSkill(Mob __instance, ref OldSkill __result) { __result = blades[__instance].Skill; return false; }
    static bool Charging(Mob __instance, ref OldSkill? __result) { __result = blades.TryGetValue(__instance, out var b) && b.Skill.chargeF > 0 ? b.Skill : null; return false; }
    static bool SetTargets(Mob __0, Entity? __1) { __0.aTarget = __1!; return false; }
    static bool nobody; // the partner's body is nowhere on this screen
    static bool FindTarget(ref bool __result) { __result = !nobody; return false; }
    static Blade Arm(Mob m)
    {
        var skill = SkillOf<OldMobSkill>(m);
        skill.id = slash; skill.chargeMaxF = 30; skill.chargeMul = 1; skill.coolDownMaxF = 45; skill.coolDownF = 0; skill.active = true;
        return blades[m] = new() { Skill = skill };
    }
    // OldSkill.prepare (#1504) behind isReady (#1515). A blow of its own starts the cooldown.
    static bool Takes(OldMobSkill skill)
    {
        var m = (Mob)skill.owner;
        if (m.aTarget == null || skill.coolDownF > 0 || skill.chargeF > 0) return false;
        skill.chargeF = skill.chargeMaxF;
        blades[m].WindUps.Add(simNow); blades[m].Since = simNow;
        return true;
    }
    static bool Prepares(OldMobSkill __instance, bool? __0, int? __1, ref bool __result)
    {
        __result = (bool)Ms("Hook_OldMobSkill_prepareOnOwnerTarget", (Hook_OldMobSkill.orig_prepareOnOwnerTarget)((s, _, _) => Takes(s)), __instance, __0, __1)!;
        return false;
    }
    static bool PreparesPlain(OldSkill __instance, int? __0, ref bool __result)
    {
        __result = (bool)Ms("Hook_OldSkill_prepare", (Hook_OldSkill.orig_prepare)((s, _) => Takes((OldMobSkill)s)), __instance, __0)!;
        return false;
    }
    // Mob.queueAttack (#1020). Mob.fixedUpdate takes the attack out of the queue as soon as the enemy may act.
    static readonly Dictionary<Mob, OldMobSkill> queue = new(ReferenceEqualityComparer.Instance);
    static bool Queues(Mob __instance, OldMobSkill __0) { queue[__instance] = __0; return false; }
    static bool Executes(OldMobSkill __instance)
    {
        Ms("Hook_OldMobSkill_execute", (Hook_OldMobSkill.orig_execute)((s, _) =>
        {
            var m = (Mob)s.owner;
            s.chargeF = -1; s.coolDownF = s.coolDownMaxF;
            var blade = blades[m];
            blade.Blows.Add(simNow);
            if (!ReferenceEquals(current, world.Client)) return;
            bool announced = !double.IsNaN(blade.Since) && simNow - blade.Since > s.chargeMaxF * 1000 / 60 - 60, hurt = false;
            blade.Since = double.NaN;
            var attack = CreateFromHero(m, 5);
            AttackHero(attack, () =>
            {
                Hook_Hero.orig_canBeHitBy native = (_, _) => true;
                hurt = Route<Hook_Hero.hook_canBeHitBy>("Hook_Hero.canBeHitBy") is { } can ? can(native, world.Client.Hero, m) : true;
            });
            if (hurt) blade.Hurt++;
            if (hurt && !announced) blade.Unannounced++;
        }), __instance, null);
        return false;
    }
    static bool Cools(OldSkill __instance) { __instance.coolDownF = 0; return false; }
    static bool Uncharges(OldSkill __instance) { __instance.chargeF = -1; return false; }
    // OldSkill.update (#1527).
    static void SkillTime(Peer peer, double time)
    {
        foreach (var m in Seats(peer).Where(blades.ContainsKey).ToArray())
        {
            var skill = blades[m].Skill;
            if (skill.chargeF <= 0 && skill.coolDownF <= 0 && queue.Remove(m)) skill.prepareOnOwnerTarget(true, null);
            if (skill.chargeF > 0)
            {
                skill.chargeF -= time;
                if (skill.chargeF <= 0) Executes(skill);
            }
            else if (skill.coolDownF > 0) skill.coolDownF = Math.Max(0, skill.coolDownF - time);
        }
    }
    // The host's enemy strikes the guest again as soon as it can.
    static bool strikes;
    static void Fight(Peer peer, double time)
    {
        SkillTime(peer, time);
        if (!peer.Host || !strikes || blades[enemy].Skill.chargeF > 0 || blades[enemy].Skill.coolDownF > 0) return;
        enemy.aTarget = world.Host.Partner;
        blades[enemy].Skill.prepareOnOwnerTarget(null, null);
    }
    static bool Marked => (bool)Ms("IsClientNetworkAttackActive", replica)!;
    static void WindUps()
    {
        onFrame = Fight;
        void Armed(int rtt) { Link(rtt); blades.Clear(); queue.Clear(); Arm(enemy); Arm(replica); strikes = nobody = false; replica.aTarget = null!; }
        foreach (int rtt in new[] { 0, 60, 120 })
            Case("EveryWindUp", () =>
            {
                Armed(rtt);
                // No two cues are equally late, and no two frames equally long.
                double[] late = { 0, 9, 14, 12, 2, 14, 5 };
                int cue = 0; double last = 0;
                delay = line => { double due = simNow + (line.Contains("attack|", StringComparison.Ordinal) ? late[cue++ % late.Length] : 0); last = Math.Max(last, due); return last - simNow; };
                strikes = true;
                Run(75 * 24);
                strikes = false;
                delay = _ => 0;
                Run(90);
                var host = blades[enemy].WindUps; var guestOnes = blades[replica].WindUps;
                int seen = host.Count(h => guestOnes.Any(g => g - h >= -1 && g - h <= rtt / 2 + 45));
                Expect("EveryWindUp", host.Count >= 20 && seen == host.Count && blades[replica].Unannounced == 0 && blades[replica].Blows.Count == host.Count,
                    $"rtt={rtt}: {seen} of {host.Count} wind-ups in time, {blades[replica].Blows.Count} blows, {blades[replica].Unannounced} of them hurt without a wind-up");
            });
        Case("AsleepAtTheWindUp", () =>
        {
            Armed(30);
            Use(world.Client);
            replica.isOnScreen = false; replica.isOutOfGame = true;
            strikes = true; Run(1); strikes = false;
            Run(12);
            bool none = blades[replica].WindUps.Count == 0;
            Use(world.Client);
            replica.isOnScreen = true; replica.isOutOfGame = false;
            Run(60);
            Expect("AsleepAtTheWindUp", none && blades[enemy].Blows.Count == 1 && blades[replica].Blows.Count == 1 && blades[replica].Hurt == 0,
                $"it wakes in the middle of the attack: {blades[replica].Blows.Count} blow, which hurts {blades[replica].Hurt} times");
            Run(60);
            strikes = true; Run(1); strikes = false; Run(60);
            Expect("AsleepAtTheWindUp", blades[replica].Blows.Count == 2 && blades[replica].Hurt == 1, $"and the next one hurts as before ({blades[replica].Hurt})");
        });
        Case("RefusedWindUpIsSeen", () =>
        {
            Armed(30);
            nobody = true; // the game takes no wind-up without somebody to strike
            strikes = true; Run(1); strikes = false;
            Run(8);
            Use(world.Client);
            Expect("RefusedWindUpIsSeen", blades[replica].WindUps.Count == 0 && !Marked, $"the host's animation is not held back: running={Marked}");
            nobody = false;
            Run(60);
            Expect("RefusedWindUpIsSeen", blades[replica].Blows.Count == 1 && blades[replica].Hurt == 1, $"and it was a wind-up, so the blow counts ({blades[replica].Hurt})");
        });
        foreach (int rtt in new[] { 30, 250 })
            Case("StartedByItself", () =>
            {
                // ShopMimic.behaviourAi (#18885) and Mimic.behaviourAi (#20641) call OldSkill.prepare and not prepareOnOwnerTarget. The host sends no cue for
                // that wind-up, and his animation shows it. The blow counts.
                Armed(rtt);
                for (int i = 1; i <= 3; i++)
                {
                    OnHost(() => { enemy.aTarget = world.Host.Partner; blades[enemy].Skill.prepare(null); });
                    Run(100);
                }
                Expect("StartedByItself", blades[enemy].Blows.Count == 3 && blades[replica].Blows.Count == 3 && blades[replica].Hurt == 3, $"rtt={rtt}: {blades[enemy].Blows.Count} blows of the host's, {blades[replica].Blows.Count} here, {blades[replica].Hurt} of them hurt");
            });
        Case("BlowAtNobody", () =>
        {
            // The host's enemy strikes his turret. The guest has nobody there, and must see the host's animation all the same.
            Armed(30);
            nobody = true;
            strikes = true; Run(1); strikes = false;
            int marked = 0;
            for (int i = 0; i < 70; i++) { Run(1); Use(world.Client); if (Marked) marked++; }
            Expect("BlowAtNobody", blades[enemy].Blows.Count == 1 && blades[replica].Blows.Count == 0 && marked == 0, $"the host's animation is held back for {marked} frames");
        });
        foreach (int rtt in new[] { 30, 120 })
            Case("QueuedAttack", () =>
            {
                // The third strike of the Earthquaker queues the fourth (#27929) and locks the enemy for 0.3 s. The replica can take it out of its queue
                // at once. The wind-up starts once, and its blow comes with the host's.
                Armed(rtt);
                HostAttacks("slash");
                Run(18);
                strikes = true; Run(1); strikes = false;
                Run(90);
                double behind = blades[replica].Blows.Count > 0 ? blades[replica].Blows[0] - blades[enemy].Blows[0] : double.NaN;
                Expect("QueuedAttack", blades[replica].WindUps.Count == 1 && blades[replica].Blows.Count == 1 && blades[replica].Hurt == 1 && behind >= rtt / 2 - 20 && behind <= rtt / 2 + 60,
                    $"rtt={rtt}: {blades[replica].WindUps.Count} wind-ups, {blades[replica].Blows.Count} blows, {behind:0} ms behind the host's");
            });
        Case("OldWindUpEnds", () =>
        {
            Armed(30);
            strikes = true; Run(1); strikes = false;
            Run(20);
            // The host's enemy is thrown out of its attack and starts again. The guest's one still winds up for the first time.
            Use(world.Host); blades[enemy].Skill.chargeF = -1; blades[enemy].Skill.coolDownF = 0;
            strikes = true; Run(1); strikes = false;
            Run(70);
            Expect("OldWindUpEnds", blades[enemy].Blows.Count == 1 && blades[replica].WindUps.Count == 2 && blades[replica].Blows.Count == 1 && blades[replica].Unannounced == 0 &&
                blades[replica].Blows[0] - blades[enemy].Blows[0] is > 0 and < 60, $"wind-ups={blades[replica].WindUps.Count} blows={blades[replica].Blows.Count}, {(blades[replica].Blows.Count > 0 ? blades[replica].Blows[^1] - blades[enemy].Blows[^1] : double.NaN):0} ms behind the host's");
        });
        Case("AnimationCountsAgain", () =>
        {
            Armed(30);
            Use(world.Client);
            var applied = (IDictionary)FieldOf(ms, "clientLastAppliedAnimPayloadByMob").GetValue(null)!;
            applied[replica] = "walk~1~0";
            strikes = true; Run(1); strikes = false;
            Run(8);
            Use(world.Client);
            Expect("AnimationCountsAgain", !applied.Contains(replica), "after an attack the host's animation is applied again, even the one from before");
        });
        onFrame = Age;
    }

    static bool ShowsAScene(dc.pr.Game __instance, ref bool __result) { __result = __instance.curCine is { destroyed: false }; return false; }
    static void InstallGuestEnemies(string destroy = nameof(DestroyMob))
    {
        FieldsOn(typeof(Entity), "initDone");
        FieldsOn(typeof(dc.en.mob.boss.Collector), "phase stepPhase2 isSafe");
        FieldsOn(typeof(Level), "game savedEntities");
        FieldsOn(typeof(dc.pr.Game), "curCine");
        Replace(typeof(dc.pr.Game).GetMethod("hasCinematic", Type.EmptyTypes), nameof(ShowsAScene));
        FieldsOn(typeof(Spawner), "range dh");
        FieldsOn(typeof(dc.level.Mob), "kind cx cy elite inShrine disableEliteSkill loots __uid");
        FieldsOn(typeof(dc.level.Room), "mobs");
        FieldsOn(typeof(dc.en.inter.door.TriggeredDoor), "markerCustomId");
        Replace(typeof(dc.en.inter.Door).GetMethod("openFast"), nameof(OpensFast));
        patches.Patch(typeof(LevelMap).GetMethod("getRoomAt", Any), postfix: new HarmonyMethod(typeof(PetDamageChecks), nameof(OneRoom)));
        FieldsOn(typeof(LevelMap), "collisions wid hei mobDmgTier mobLifeTier");
        FieldsOn(typeof(ArrayBytes_Int), "bytes");
        FieldsOn(typeof(OldSkill), "chargeMaxF chargeMul coolDownF coolDownMaxF active dynOnChargeComplete");
        Replace(ms.GetMethod("AreLikelySameNativeMobProxy", Any), nameof(SameNative));
        Replace(typeof(ArrayObj).GetMethod("setDyn"), nameof(SetDyn));
        Replace(typeof(ArrayObj).GetMethod("push", new[] { typeof(object) }), nameof(PushDyn));
        Replace(typeof(Mob).GetMethod("destroy", Type.EmptyTypes), destroy);
        Replace(typeof(Mob).GetMethod("init", Type.EmptyTypes), nameof(InitMob));
        if (typeof(Spawnling).GetMethod("init", Type.EmptyTypes) is { } init && init.DeclaringType == typeof(Spawnling)) Replace(init, nameof(InitMob));
        Replace(typeof(Entity).GetMethod("set_level", new[] { typeof(Level) }), nameof(SetLevel));
        foreach (var type in new[] { typeof(Spawnling), typeof(ThrowableMushroom) })
            foreach (var ctor in type.GetConstructors()) Replace(ctor, nameof(Tiers));
        foreach (var ctor in typeof(S_Worm).GetConstructors()) Replace(ctor, nameof(BearsWorm));
        Replace(typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString", Any), nameof(HaxeText));
        Replace(typeof(Mob).GetMethod("lockAiS"), nameof(Skip));
        Replace(typeof(Mob).GetMethod("unlockAi"), nameof(Skip));
        patches.Patch(typeof(Entity).GetMethods().Single(m => m.Name == "setPosCase"), postfix: new HarmonyMethod(typeof(PetDamageChecks), nameof(CountPlacing)));
    }
    static void InstallSkills()
    {
        void First(MethodBase target, string name) => patches.Patch(target, new HarmonyMethod(typeof(PetDamageChecks), name) { priority = Priority.First });
        First(typeof(HaxeProxyBase).GetMethod("ToString", Type.EmptyTypes)!, nameof(NameOf));
        First(typeof(Mob).GetMethod("hasOldSkill")!, nameof(HasSkill));
        First(typeof(Mob).GetMethod("getOldSkill")!, nameof(GetSkill));
        First(typeof(Mob).GetMethod("getChargingOldSkill")!, nameof(Charging));
        First(ms.GetMethod("TrySetClientMobAttackTarget", Any)!, nameof(AimAtHero));
        First(ms.GetMethod("TryResolveClientExecuteTargetEntity", Any)!, nameof(FindTarget));
        First(typeof(OldMobSkill).GetMethod("prepareOnOwnerTarget")!, nameof(Prepares));
        First(typeof(OldSkill).GetMethod("prepare")!, nameof(PreparesPlain));
        First(typeof(OldMobSkill).GetMethod("prepare")!, nameof(PreparesPlain));
        First(typeof(Mob).GetMethod("queueAttack")!, nameof(Queues));
        First(typeof(OldMobSkill).GetMethod("execute")!, nameof(Executes));
        First(typeof(OldSkill).GetMethod("resetCoolDown")!, nameof(Cools));
        First(typeof(OldSkill).GetMethod("resetCharge")!, nameof(Uncharges));
        if (typeof(OldMobSkill).GetMethod("resetCharge") is { } own && own.DeclaringType == typeof(OldMobSkill)) First(own, nameof(Uncharges));
        First(ms.GetMethod("ResolveMobAttackTargetEntity", Any)!, nameof(HostAims));
    }
    static bool AimAtHero(Mob __0) { __0.aTarget = nobody ? null! : world.Client.Hero; return false; }
    static bool HostAims(ref Entity? __result) { __result = world.Host.Partner; return false; }

    public static int GuestEnemyTests()
    {
        Install();
        InstallOwnership();
        InstallVerdicts();
        InstallImpulse();
        InstallGuestEnemies();
        // The rows of the attack run the real replay, which the control rows replace.
        InstallSkills();
        popNumber = PopNumber;
        WindUps();
        InstallControl();
        onFrame = Registry;
        Births();
        onFrame = Age;
        Blocked();
        Bosses();
        PartnerNumbers();
        Feet();
        Console.WriteLine($"GuestEnemies cases={passed + failed} failures={failed}");
        return failed;
    }
}
