// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using HarmonyLib;
using HaxeProxy.Runtime;
using TwinCells.Diagnostics;
using dc.en;
using dc.tool.atk;
using Entity = dc.Entity;
using Hook_Bullet = dc.en.Hook_Bullet;
using Hook_Entity = dc.Hook_Entity;
using Hook_Level = dc.pr.Hook_Level;
using InventItem = dc.tool.InventItem;
using Level = dc.pr.Level;
using Type = System.Type;
using Weapon = dc.tool.Weapon;

// Whose strike is it, on both seats. The two peers, the native order of a strike and the MOBREG binding come from
// PetDamageChecks. The mod's own Install methods run against intercepted DCCM events, so a row reaches the handler
// that the product really subscribed. A build without a handler runs the native body, as the game would.
public static partial class PetDamageChecks
{
    static readonly Dictionary<string, Delegate> Routes = new();
    static bool Subscribe(MethodBase __originalMethod, Delegate __0)
    {
        Routes[__originalMethod.DeclaringType!.Name + "." + __originalMethod.Name.Substring(4)] = __0;
        return false;
    }
    static T? Route<T>(string name) where T : Delegate => (T?)Routes.GetValueOrDefault(name);
    static void SubscribeAll(string type)
    {
        var install = Mod.GetType(type)?.GetMethod("Install", Any);
        if (install == null) return;
        foreach (var add in PatchProcessor.GetOriginalInstructions(install).Select(i => i.operand).OfType<MethodInfo>()
            .Where(m => m.Name.StartsWith("add_", StringComparison.Ordinal)))
            Replace(add, nameof(Subscribe));
    }

    static bool BossType(Mob __0, ref bool __result) { __result = __0 is dc.en.mob.Boss; return false; }

    // ---- the native callers of the hooked methods ----
    static void Bump(Mob mob, Action native) =>
        Invoke(Mod.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks", true)!.GetMethod("Hook_Entity_bump", Any)!, null,
            (Hook_Entity.orig_bump)((_, _, _, _) => native()), mob, .5, -.25, null);
    static void BumpAway(Mob mob, Action native) =>
        Invoke(Mod.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks", true)!.GetMethod("Hook_Entity_bumpAwayFrom", Any)!, null,
            (Hook_Entity.orig_bumpAwayFrom)((_, _, _, _) => native()), mob, null, null, null);
    static void SetAffect(Mob mob, int id, Action native)
    {
        Hook_Mob.orig_setAffectS body = (_, _, _, _, _) => native();
        if (Route<Hook_Mob.hook_setAffectS>("Hook_Mob.setAffectS") is { } route) route(body, mob, id, 3, Ref<double>.Null, null); else native();
    }
    static void Area(Level level, Action native)
    {
        if (Route<Hook_Level.hook_addAreaAffectS>("Hook_Level.addAreaAffectS") is { } route)
            route((_, _, _, _, _, _, _, _) => native(), level, 1, 1, 2, 88, 2, 5, null!); else native();
    }
    static void TickArea(Level level, Action native)
    {
        if (Route<Hook_Level.hook_addTickAreaAffectS>("Hook_Level.addTickAreaAffectS") is { } route)
            route((_, _, _, _, _, _) => native(), level, 1, 1, 93, 2, 5); else native();
    }
    static void TickLine(Level level, Action native)
    {
        if (Route<Hook_Level.hook_addTickLineAreaAffectS>("Hook_Level.addTickLineAreaAffectS") is { } route)
            route((_, _, _, _, _, _, _, _) => native(), level, 0, 0, 9, 9, 93, 2, 5); else native();
    }
    static void TouchWall(Mob mob, Action native)
    {
        if (Route<Hook_Mob.hook_onTouchWall>("Hook_Mob.onTouchWall") is { } route) route((_, _) => native(), mob, 1); else native();
    }
    static void Land(Mob mob, Action native)
    {
        if (Route<Hook_Mob.hook_onLand>("Hook_Mob.onLand") is { } route) route((_, _) => native(), mob, 3); else native();
    }

    static void BulletStep(Bullet bullet, Action native)
    {
        if (Route<Hook_Bullet.hook_fixedUpdate>("Hook_Bullet.fixedUpdate") is { } route) route(_ => native(), bullet); else native();
    }
    // Bullet.shootFromWeapon (#1741). The attack can name neither the weapon nor its item, as for Ice Shards (#35899).
    static AttackData? Shoot(Bullet bullet, Weapon weapon, AttackData? attack)
    {
        Fields<int>.Set(bullet, ++nextUid, "__uid");
        if (Route<Hook_Bullet.hook_shootFromWeapon>("Hook_Bullet.shootFromWeapon") is { } route)
            route((_, _, _, _, _) => { }, bullet, weapon, Ref<bool>.Null, Ref<double>.Null, Ref<double>.Null);
        return attack;
    }
    static void BulletTouch(Bullet bullet, Action native)
    {
        if (Route<Hook_Bullet.hook_onTouch>("Hook_Bullet.onTouch") is { } route) route((_, _) => native(), bullet, mob); else native();
    }
    // AttackUtils.hit on a hero. Its native body reaches Hero.onDamage and the affixes that answer a hit.
    static void HitHero(Entity hero, Action native)
    {
        dc.tool.atk.Hook__AttackUtils.orig_hit body = (_, _) => native();
        if (HitHook == null) native(); else Invoke(HitHook, null, body, CreateFromHero(mob, 5), hero);
    }
    // LightningAoe is affect 114 on the hero.
    static bool aura { set { if (value) AffectsOf(side.Hero).Add(114); else AffectsOf(side.Hero).Remove(114); } }

    // ---- worlds and strikes ----
    static World world = null!;
    static Peer side = null!;
    static Mob mob = null!;
    static int sentBefore;
    static void Start(bool host, Type? type = null, bool elite = false)
    {
        world = NewWorld();
        side = host ? world.Host : world.Client;
        mob = host ? world.HostEnemy : world.Replica;
        Use(side);
        if (type != null)
        {
            // Bind a native replacement to the published id, without building its arena.
            mob = NewMob(type, side, side.TeamMob);
            Ms("TryRebindTrackedMobSyncIdLocked", mob, world.NetId);
        }
        mob.elite = elite;
        sentBefore = side.Sent.Count;
        Flush();
        perf = "";
    }
    static string[] Reports()
    {
        FlushStrikes(side);
        return Plain(side.Sent.Skip(sentBefore));
    }
    static bool Reported(params string[] events) => Reports().SequenceEqual(events);
    static string Row(string more = "") => $"life={mob.life} reports={Show(Reports())} {perf} {more}";
    static double ReplayOnHost()
    {
        FlushStrikes(world.Client);
        Deliver(world.Client, world.Host);
        Frame(world.Host);
        return world.HostEnemy.life;
    }

    static long flush = Stopwatch.GetTimestamp();
    static string perf = "";
    // The counts since the last call, as the COMBAT line prints them. No line and no field mean zero.
    static string Flush()
    {
        var lines = new List<string>();
        PerfCounters.TryFlush(lines.Add, "Client", flush += 10 * Stopwatch.Frequency);
        var line = lines.FirstOrDefault(l => l.Contains(" g=COMBAT ")) ?? "";
        return string.Join(" ", new[] { "avatarSkip", "foreignSkip", "avatarLeak" }.Select(name =>
            name + "=" + (Regex.Match(line, name + "=(\\d+)") is { Success: true } m ? m.Groups[1].Value : "0")));
    }
    static bool Counted(int avatarSkip = 0, int foreignSkip = 0, int avatarLeak = 0)
    {
        perf = Flush();
        return perf == $"avatarSkip={avatarSkip} foreignSkip={foreignSkip} avatarLeak={avatarLeak}";
    }

    static Weapon Avatar(Peer peer, bool retired = false)
    {
        // The engine requires the local hero as the owner of a mirrored weapon.
        var weapon = Blank<Weapon>();
        weapon.owner = peer.Hero;
        weapon.item = Blank<InventItem>();
        KingWeaponSupport.Bind(weapon, peer.Partner);
        if (retired) KingWeaponSupport.RetireRemoteWeapon(weapon);
        return weapon;
    }
    static Weapon OwnWeapon()
    {
        var weapon = Blank<Weapon>();
        weapon.owner = side.Hero;
        weapon.item = Blank<InventItem>();
        return weapon;
    }
    static AttackData FromWeapon(Weapon weapon, double damage)
    {
        var attack = CreateFromHeroItem(weapon.owner, weapon.item, damage);
        attack.sourceWeapon = weapon;
        return attack;
    }
    static T Device<T>(Entity? parent, Action<T>? set = null) where T : Entity
    {
        var device = Blank<T>();
        device.parent = parent!;
        set?.Invoke(device);
        return device;
    }

    static void AvatarSwing(bool host)
    {
        string seat = host ? "AvatarSwingHost" : "AvatarSwingGuest";
        Start(host);
        var weapon = Avatar(side);
        var swing = FromWeapon(weapon, 20);
        bool onHit = false;
        KingWeaponSupport.WithKingContext(weapon, () => { afterApply = _ => onHit = true; Hit(swing, mob); });
        afterApply = null;
        Check(mob.life == 100 && Reported() && !onHit && swing.hitResult is dc.HitResult.Miss && Counted(avatarSkip: 1),
            seat, "a swing in King context " + Row($"onHit={onHit}"));
        Start(host);
        Hit(FromWeapon(Avatar(side), 20), mob);
        Hit(FromWeapon(Avatar(side, retired: true), 20), mob);
        Check(mob.life == 100 && Reported() && Counted(avatarSkip: 2), seat, "an arrow that lands later, also of a retired weapon " + Row());
        Start(host);
        Hit(FromWeapon(Avatar(side), 200), mob);
        Check(mob.life == 100 && Reported() && nativeDies.Count == 0, seat, "a killing blow " + Row());
    }

    static void AvatarGround(bool host, string row, params Action<Level, Action>[] areas)
    {
        foreach (var area in areas)
        {
            Start(host);
            var weapon = Avatar(side);
            var hero = side.Hero;
            bool burning = false, own = false;
            KingWeaponSupport.WithKingContext(weapon, () => area(side.Level, () => burning = true));
            // The area acts in a later frame, outside King context. createFromDot names the local hero.
            if (burning) Hit(CreateFromHero(hero, 5), mob);
            area(side.Level, () => own = true);
            Check(!burning && own && mob.life == 100 && Reported(), row, area.Method.Name + " only for the local hero " + Row($"avatar={burning} own={own}"));
        }
    }

    // A projectile acts from its own callbacks, long after its weapon has left King context: the trail of the Alchemic
    // Carbine (f36373) in fixedUpdate, its cloud (f36371), Fire Blast's fire (f36251) and the ice of a Frost Bow (f36388)
    // when it touches something. None of them asks whether the strike succeeded.
    static void AvatarProjectile(bool host)
    {
        string row = host ? "AvatarProjectileHost" : "AvatarProjectileGuest";
        foreach (var (callback, run) in new (string, Action<Bullet, Action>)[] { ("fixedUpdate", BulletStep), ("onTouch", BulletTouch) })
        foreach (var (shooter, avatar, shoot) in new (string, bool, Func<Bullet, AttackData?>)[] {
            ("avatar", true, _ => FromWeapon(Avatar(side), 20)),
            ("retired avatar", true, _ => FromWeapon(Avatar(side, retired: true), 20)),
            ("avatar by its item", true, _ => CreateFromHeroItem(side.Hero, Avatar(side).item, 20)),
            ("avatar, unnamed", true, b => Shoot(b, Avatar(side), CreateFromHero(side.Hero, 20))),
            ("retired avatar, unnamed", true, b => Shoot(b, Avatar(side, retired: true), CreateFromHero(side.Hero, 20))),
            ("avatar as the source", true, _ => CreateFromHero(side.Partner, 20)),
            ("local hero", false, _ => CreateFromHeroItem(side.Hero, Blank<InventItem>(), 20)),
            ("local hero, unnamed", false, b => Shoot(b, OwnWeapon(), CreateFromHero(side.Hero, 20))),
            ("enemy", false, _ => CreateFromHero(mob, 20)),
            ("no attack", false, _ => null) })
        {
            Start(host);
            var bullet = Blank<Bullet>();
            bullet.atk = shoot(bullet)!;
            int native = 0;
            void All()
            {
                Area(side.Level, () => native++);
                TickArea(side.Level, () => native++);
                TickLine(side.Level, () => native++);
                Bump(mob, () => native++);
                BumpAway(mob, () => native++);
                SetAffect(mob, 90, () => native++);
            }
            run(bullet, () => { All(); if (avatar) Hit(CreateFromHero(side.Hero, 20), mob); });
            int inside = native;
            All();
            Check(inside == (avatar ? 0 : 6) && native == inside + 6 && mob.life == 100 && Reported() && Counted(avatarSkip: avatar ? 1 : 0),
                row, $"{callback} of a projectile of {shooter}: effects={inside} afterwards={native - inside} " + Row());
        }
        Start(host);
        var broken = Blank<Bullet>();
        broken.atk = FromWeapon(Avatar(side), 20);
        bool thrown = false, own = false;
        try { BulletStep(broken, () => throw new InvalidOperationException("native")); } catch (InvalidOperationException) { thrown = true; }
        Area(side.Level, () => own = true);
        Check(thrown && own, row, $"an exception in the callback ends the scope, thrown={thrown} own={own}");
    }

    static void AvatarTouch(bool host)
    {
        Start(host);
        var weapon = Avatar(side);
        int native = 0;
        void All()
        {
            Bump(mob, () => native++);
            BumpAway(mob, () => native++);
            SetAffect(mob, 8, () => native++);
        }
        KingWeaponSupport.WithKingContext(weapon, All);
        int avatar = native;
        All();
        Check(avatar == 0 && native == 3, host ? "AvatarTouchHost" : "AvatarTouchGuest", $"bump, bumpAwayFrom and setAffectS avatar={avatar} own={native - avatar}");
    }

    static void ItemOnly()
    {
        foreach (bool host in new[] { true, false })
        foreach (bool retired in new[] { false, true })
        {
            Start(host);
            var item = Avatar(side, retired).item;
            Hit(CreateFromHeroItem(side.Hero, item, 20), mob);
            Check(mob.life == 100 && Reported() && Counted(avatarSkip: 1), "AvatarItemOnly", $"host={host} retired={retired} " + Row());

            Start(host);
            item = Avatar(side, retired).item;
            side.Hero.inventory = Blank<dc.tool.Inventory>();
            var items = side.Hero.inventory.items = Blank<dc.hl.types.ArrayObj>();
            Fields<List<object>>.Set(items, new List<object> { Blank<InventItem>(), item }, "items");
            Fields<int>.Set(items, 2, "length");
            Hit(CreateFromHeroItem(side.Hero, item, 20), mob);
            Check(mob.life == 80 && Reported(host ? "20>80" : "20") && Counted(), "LocalItemStaleBinding", $"host={host} retired={retired} " + Row());
        }
    }

    // Every source that attacks under its own name. The host never simulates the guest's.
    static IEnumerable<(string Name, Func<Hero, InventItem, Entity> Make)> OwnSources()
    {
        yield return ("GroundSaw", (h, i) => Device<dc.en.active.GroundSaw>(h, a => a.item = i));
        yield return ("Crusher", (h, i) => Device<dc.en.active.Crusher>(h, a => a.item = i));
        yield return ("RootTrap", (h, i) => Device<dc.en.active.RootTrap>(h, a => a.item = i));
        yield return ("TeslaCoil", (h, i) => Device<dc.en.active.TeslaCoil>(h, a => a.item = i));
        yield return ("StandardTurret", (h, i) => Device<dc.en.active.StandardTurret>(h, a => a.item = i));
        yield return ("Explosive", (h, i) => Device<dc.en.gr.Explosive>(h, a => a.item = i));
        yield return ("Ice", (h, i) => Device<dc.en.gr.Ice>(h, a => a.item = i));
        yield return ("RepeledGrenade", (h, i) => Device<dc.en.gr.RepeledGrenade>(h, a => a.item = i));
        yield return ("FlyingSword", (h, i) => Device<dc.en.pet.FlyingSword>(h, a => a.item = i));
        yield return ("Owl", (h, i) => Device<dc.en.pet.Owl>(h, a => a.item = i));
    }
    static void Traps()
    {
        foreach (var (name, make) in OwnSources())
        {
            Start(false);
            Hit(CreateFromHero(make(side.Hero, Blank<InventItem>()), 20), mob);
            bool shown = mob.life == 80, sent = Reported("20"), counted = Counted();
            string row = Row();
            double host = ReplayOnHost();
            Check(shown && sent && counted && host == 80 && replays.Count == 1, "OwnTrap", $"{name} {row} host={host}");

            Start(false);
            Hit(CreateFromHero(make(side.Hero, Avatar(side).item), 20), mob);
            Hit(CreateFromHero(make(null!, Avatar(side, retired: true).item), 20), mob);
            var parented = make(side.Hero, Blank<InventItem>());
            parented.parent = side.Partner;
            Hit(CreateFromHero(parented, 20), mob);
            Check(mob.life == 100 && Reported() && Counted(foreignSkip: 3), "PartnerTrap", $"{name} by item, retired item and parent {Row()}");
        }

        // Classes without an owner in Entity.parent.
        foreach (var (name, make) in new (string, Func<Entity>)[] {
            ("Homunculus", () => Blank<Homunculus>()),
            ("Caltrop", () => Device<Caltrop>(null, c => c.hero = side.Hero)) })
        {
            Start(false);
            Hit(CreateFromHero(make(), 20), mob);
            Check(mob.life == 80 && Reported("20") && Counted(), "OwnWithoutParent", name + " " + Row());
        }
        Start(false);
        Hit(CreateFromHeroItem(Blank<dc.en.inter.Magnet>(), Blank<InventItem>(), 20), mob);
        Check(mob.life == 80 && Reported("20") && Counted(), "OwnWithoutParent", "Magnet by its item " + Row());
        Start(false);
        Hit(CreateFromHero(Blank<dc.en.inter.ExplosiveBarrel>(), 20), mob);
        Hit(CreateFromHero(Device<Caltrop>(null, c => c.hero = null!), 20), mob);
        Check(mob.life == 100 && Reported() && Counted(foreignSkip: 2), "EnvironmentSkipped", "a world barrel and an unowned caltrop " + Row());
    }

    // Affixes and perks of the guest that strike under another name. The avatar on the host has none of them, so nobody
    // else simulates these strikes.
    static void OwnEffects()
    {
        void Own(string name, Action<int> strike)
        {
            foreach (int damage in new[] { 20, 150 })
            {
                Start(false);
                strike(damage);
                bool shown = mob.life == (damage < 100 ? 80 : 1), sent = Reported($"{damage}"), counted = Counted();
                string row = Row();
                double host = ReplayOnHost();
                Check(shown && sent && counted && host == 100 - damage && replays.Count == 1, "OwnEffect", $"{name} damage={damage} {row} host={host}");
            }
        }
        // BodyPart.onCooldownEnd (#1149): the corpse of an enemy that the DeathExplosion affix has marked.
        Own("DeathExplosion", damage => Hit(CreateFromHero(Blank<BodyPart>(), damage), mob));
        // Mob.onDie (#1061): the kill bomb of the perk P_DeathBomb is a plain grenade, thrown by the dead enemy.
        Own("P_DeathBomb", damage => Hit(CreateFromHero(Device<Grenade>(NewMob(typeof(dc.en.mob.Zombie), side, side.TeamMob)), damage), mob));
        // Hero.onDamage (#2017): AttackUtils.createRetaliation has no source.
        Own("Retaliation", damage => HitHero(side.Hero, () => Hit(CreateFromHero(null!, damage), mob)));
        // Hero.fixedUpdate (#2155): the aura names the enemy that it burns.
        Own("LightningAoe", damage => { aura = true; try { Hit(CreateFromHero(mob, damage), mob); } finally { aura = false; } });

        Start(false);
        HitHero(side.Partner, () => Hit(CreateFromHero(null!, 20), mob));
        HitHero(side.Hero, () => { });
        Hit(CreateFromHero(null!, 20), mob);
        Check(mob.life == 100 && Reported() && Counted(foreignSkip: 2), "ForeignEffect", "no source, a hit on the avatar or no hit on a hero " + Row());
        Start(false);
        Hit(CreateFromHero(mob, 20), mob);
        aura = true;
        try { Hit(CreateFromHero(NewMob(typeof(dc.en.mob.Archer), side, side.TeamMob), 20), mob); } finally { aura = false; }
        Hit(CreateFromHero(Device<Grenade>(side.Partner), 20), mob);
        Hit(CreateFromHero(Device<Grenade>(null), 20), mob);
        Check(mob.life == 100 && Reported() && Counted(foreignSkip: 4), "ForeignEffect", "an enemy without the aura, another enemy, grenades of the partner and of nobody " + Row());
        // The hit on the hero answers through a strike on one enemy. What that strike starts elsewhere is not the affix.
        Start(false);
        var other = NewMob(typeof(dc.en.mob.Archer), side, side.TeamMob);
        Ms("AddTrackedMobLocked", other);
        Ms("TryRebindTrackedMobSyncIdLocked", other, world.NetId + 40);
        HitHero(side.Hero, () =>
        {
            insideDamage = _ => { insideDamage = null; Hit(CreateFromHero(null!, 7), other); };
            Hit(CreateFromHero(null!, 20), mob);
        });
        insideDamage = null;
        Check(mob.life == 80 && other.life == 100 && Reported("20") && Counted(foreignSkip: 1), "ForeignEffect", "nested on another enemy, other=" + other.life + " " + Row());
    }

    static void NullSource()
    {
        // Mob.onDirectHitFromHero runs inside onDamage, HeroAttackSource.extraDamageEffects after it.
        Start(false);
        insideDamage = m => { insideDamage = null; Hit(CreateFromHero(null!, 7), m); };
        Hit(CreateFromHero(side.Hero, 20), mob);
        Check(mob.life == 73 && Reported("20", "7") && Counted(), "NestedNullSourceIsOwn", "torn arrow " + Row());
        double host = ReplayOnHost();
        Check(host == 73 && replays.Count == 2, "NestedNullSourceIsOwn", $"both reach the host once, host={host}");
        Start(false);
        afterApply = m => { afterApply = null; Hit(CreateFromHero(null!, 7), m); };
        Hit(CreateFromHero(side.Hero, 20), mob);
        Check(mob.life == 73 && Reported("20", "7") && Counted(), "NestedNullSourceIsOwn", "perk damage after the hit " + Row());

        Start(false);
        var other = NewMob(typeof(dc.en.mob.Archer), side, side.TeamMob);
        Ms("AddTrackedMobLocked", other);
        Ms("TryRebindTrackedMobSyncIdLocked", other, world.NetId + 40);
        insideDamage = _ => { insideDamage = null; Hit(CreateFromHero(null!, 7), other); };
        Hit(CreateFromHero(side.Hero, 20), mob);
        Check(mob.life == 80 && other.life == 100 && Reported("20") && Counted(foreignSkip: 1),
            "NestedNullSourceIsOwn", "not on another mob, other=" + other.life + " " + Row());
        Hit(CreateFromHero(null!, 7), mob);
        Check(mob.life == 80, "NestedNullSourceIsOwn", "not after the strike, life=" + mob.life);

        foreach (int damage in new[] { 10, 150 })
        {
            Start(false);
            Hit(CreateFromHero(null!, damage), mob);
            Check(mob.life == 100 && Reported() && Counted(foreignSkip: 1) && nativeDies.Count == 0,
                "EnvironmentNullSourceSkipped", $"damage={damage} " + Row());
        }
        Start(true);
        Hit(CreateFromHero(null!, 10), mob);
        Check(mob.life == 90 && Reported("10>90") && Counted(), "EnvironmentNullSourceSkipped", "the host takes and reports it " + Row());
    }

    static void Terrain(string row, Action<Mob, Action> terrain)
    {
        Start(false);
        terrain(mob, () => Hit(CreateFromHero(null!, 30), mob));
        Check(mob.life == 100 && Reported() && Counted(foreignSkip: 1), row, "a replica that the guest threw " + Row());
        // Nothing in the game nests it, but an own strike must not adopt it either.
        Start(false);
        insideDamage = m => { insideDamage = null; terrain(m, () => Hit(CreateFromHero(null!, 30), m)); };
        Hit(CreateFromHero(side.Hero, 20), mob);
        Check(mob.life == 80 && Reported("20") && Counted(foreignSkip: 1), row, "inside an own strike " + Row());
        Start(true);
        terrain(mob, () => Hit(CreateFromHero(null!, 30), mob));
        Check(mob.life == 70 && Reported("30>70") && Counted(), row, "native on the host " + Row());
    }

    static void Bleed()
    {
        Start(false);
        SetAffect(mob, 89, () => Hit(CreateFromHero(null!, 25), mob));
        Check(mob.life == 75 && Reported("25") && Counted(), "OwnBleedExplosion", "the guest's own fifth stack " + Row());
        Start(false);
        var depth = FieldOf(ms, "suppressClientAffectDirtyDepth");
        depth.SetValue(null, 1);
        try { SetAffect(mob, 89, () => Hit(CreateFromHero(null!, 25), mob)); }
        finally { depth.SetValue(null, 0); }
        SetAffect(mob, 88, () => Hit(CreateFromHero(null!, 25), mob));
        Check(mob.life == 100 && Reported() && Counted(foreignSkip: 2), "OwnBleedExplosion", "not a keyframe's bleed or another affect " + Row());
    }

    static void Excluded()
    {
        Start(false, typeof(dc.en.mob.boss.Behemoth));
        Hit(CreateFromHero(null!, 30), mob);
        Check(mob.life == 100 && nativeHits.Count == 1 && nativeHits[0].LifeAfter == 70 && Reported() && Counted(),
            "BossForeignHitNative", "native feedback, then the host HP again " + Row($"native={nativeHits.Count}"));
        Start(false, typeof(dc.en.mob.boss.Behemoth));
        Hit(FromWeapon(Avatar(side), 30), mob);
        Check(mob.life == 100 && nativeHits.Count == 0 && Reported() && Counted(avatarSkip: 1), "BossForeignHitNative", "an avatar never hits a boss " + Row());

        // Without an id the strike runs, but only an own one may wait for the id. It would reach the host as a guest hit.
        foreach (bool elite in new[] { false, true })
        foreach (int damage in new[] { 30, 150 })
        {
            Start(false);
            var unbound = NewMob(typeof(dc.en.mob.Archer), side, side.TeamMob);
            unbound.elite = elite;
            int Held() => (int)FieldOf(ms, "s_heldClientHitCount").GetValue(null)!;
            Hit(CreateFromHero(null!, damage), unbound);
            int life = unbound.life, foreign = Held();
            unbound.life = 100;
            Hit(CreateFromHero(side.Hero, damage), unbound);
            // A kill that nobody confirmed shows the last known host HP again. The elite was held at one HP before.
            Check(life == (damage < 100 ? 70 : elite ? 1 : 100) && foreign == 0 && Held() == 1 && nativeDies.Count == 0 && Counted(), "UnboundForeignHitNative",
                $"elite={elite} damage={damage} life={life} held={foreign}, own held={Held()}");
        }

        // With enemy sync off each player fights his own enemies. Only the avatar stays harmless.
        Start(false);
        FieldOf(typeof(NetNode), "HostMobSyncDisabled").SetValue(side.Net, true);
        Hit(CreateFromHero(null!, 30), mob);
        Hit(FromWeapon(Avatar(side), 30), mob);
        Check(mob.life == 70 && Reported() && Counted(avatarSkip: 1), "MobSyncOff", Row());

        Start(false);
        session.GetProperty("NetRef", Any)!.SetValue(null, null);
        Hit(CreateFromHero(null!, 30), mob);
        Check(mob.life == 70 && Counted(), "NoSession", "life=" + mob.life);

        var rules = Mod.GetType(ms.Namespace + ".CombatRules");
        foreach (var (type, elite, shared) in new[] {
            (typeof(dc.en.mob.Zombie), false, true), (typeof(dc.en.mob.Zombie), true, true), (typeof(dc.en.mob.SewerTtcl), false, true),
            (typeof(dc.en.mob.boss.Behemoth), false, false), (typeof(dc.en.mob.boss.giant.Eye), false, false),
            (typeof(dc.en.mob.boss.giant.Hand), false, false), (typeof(dc.en.mob.boss.BeholderTtcl), false, false),
            (typeof(dc.en.mob.Medusa), false, false), (typeof(dc.en.mob.AmazonBrutal), false, false), (typeof(dc.en.mob.boss.Dooku), false, false) })
        {
            var actor = NewMob(type, world.Client, world.Client.TeamMob);
            actor.elite = elite;
            bool? Rule(string name) => (bool?)rules?.GetMethod(name, Any)!.Invoke(null, new object[] { actor });
            Check(Rule("Shared") == shared && Rule("Ordinary") == (shared && !elite), "Predicates",
                $"{type.Name} elite={elite} shared={Rule("Shared")} ordinary={Rule("Ordinary")}");
        }
    }

    static void Elites()
    {
        Start(false, elite: true);
        Hit(CreateFromHero(side.Hero, 120), mob);
        Check(mob.life == 1 && Reported("120") && nativeDies.Count == 0, "EliteKillHoldsOne", "reported as a kill " + Row());
        Start(false, elite: true);
        Hit(CreateFromHero(null!, 120), mob);
        Check(mob.life == 100 && Reported() && Counted(foreignSkip: 1), "EliteKillHoldsOne", "a foreign kill is skipped " + Row());
        Start(false, typeof(dc.en.mob.boss.Behemoth));
        Hit(CreateFromHero(side.Hero, 120), mob);
        Check(mob.life == 100 && Reported("120"), "EliteKillHoldsOne", "a boss keeps its host HP " + Row());
    }

    // The HP that the guest's unanswered strikes took from the enemy, and how many strikes they are.
    static string Open()
    {
        var open = (System.Collections.IDictionary)FieldOf(ms, "clientOpenDamage").GetValue(null)!;
        return open.Contains(mob) && open[mob] is System.Runtime.CompilerServices.ITuple row ? $"{row[0]}/{row[1]}" : "0/0";
    }

    static void Order()
    {
        Start(false);
        int seen = -1;
        insideDamage = m => { insideDamage = null; seen = m.life; };
        Hit(CreateFromHero(side.Hero, 20), mob);
        Check(seen == 80 && mob.life == 80 && Open() == "20/1" && Reported("20"), "NativeOrder", $"onDamage sees {seen}, open={Open()} " + Row());
        foreach (int first in new[] { 0, 10 })
        {
            Start(false);
            if (first > 0) Hit(CreateFromHero(side.Hero, first), mob);
            insideDamage = m => { insideDamage = null; Hit(CreateFromHero(side.Hero, 30), m); };
            Hit(CreateFromHero(side.Hero, 20), mob);
            // The outer strike goes first. The game counts it before the strike that it caused.
            int left = 50 - first;
            string open = Open();
            bool sent = first > 0 ? Reported("10", "20", "30") : Reported("20", "30");
            string row = Row();
            double host = ReplayOnHost();
            Deliver(world.Host, world.Client);
            Frame(world.Client);
            Check(mob.life == left && open == (first > 0 ? "60/3" : "50/2") && sent && host == left && Open() == "0/0", "NativeOrder",
                $"nested strike inside onDamage, {first} HP already under way, open={open} afterwards={Open()} host={host} {row}");
        }
        // Between the two callbacks only the saved capture keeps the outer strike's HP and its elite mark.
        Start(false, elite: true);
        insideBefore = m => { insideBefore = null; Hit(CreateFromHero(side.Hero, 10), m); };
        Hit(CreateFromHero(side.Hero, 120), mob);
        insideBefore = null;
        Check(mob.life == 1 && Reported("120") && nativeDies.Count == 0, "NativeOrder", "nested strike inside beforeTryToPreventDeath, elite kill " + Row());
        Start(false);
        Hit(CreateFromHero(side.Hero, 10), mob);
        preventDeath = m => { preventDeath = null; m.life = 60; Hit(CreateFromHero(side.Hero, 30), m); };
        Hit(CreateFromHero(side.Hero, 120), mob);
        preventDeath = null;
        Check(mob.life == 30 && Open() == "160/3" && Reported("10", "30", "120"), "NativeOrder",
            $"nested strike inside tryToPreventDeath, open={Open()} " + Row());
        Start(false);
        Hit(CreateFromHero(side.Hero, 150), mob);
        Check(mob.life == 1 && Reported("150") && nativeDies.Count == 0, "NativeOrder", "overkill below zero " + Row());
        // One callback without the other. The pre-hit life then comes from inflictedDmg.
        Start(false);
        var attack = CreateFromHero(side.Hero, 20);
        attack.inflictedDmg = 20;
        mob.life = 80;
        Invoke(ms.GetMethod("Hook_Mob_onDamage", Any)!, receiver, NativeOnDamage, mob, attack);
        Check(mob.life == 80 && Open() == "20/1" && Reported("20"), "NativeOrder", $"no beforeTryToPreventDeath, open={Open()} " + Row());
        Start(false);
        FieldOf(ms, "ClientHitWireAdmission").SetValue(null, (Func<NetNode, bool>)(_ => false));
        try { Hit(CreateFromHero(side.Hero, 20), mob); }
        finally { FieldOf(ms, "ClientHitWireAdmission").SetValue(null, null); }
        Check(mob.life == 100 && Open() == "0/0" && Reported(), "NativeOrder", "a held strike gives the HP back " + Row());
    }

    static void Leak()
    {
        foreach (bool host in new[] { true, false })
        {
            // The strike reaches the native body without AttackUtils.hit.
            Start(host);
            ApplyAttackResult(FromWeapon(Avatar(side), 20), mob);
            Check(Reported() && Counted(avatarLeak: 1), "AvatarLeak", $"host={host} counted once and never reported " + Row());
        }
        Start(false);
        ApplyAttackResult(CreateFromHero(side.Hero, 20), mob);
        Check(Reported("20") && Counted(), "AvatarLeak", "an own strike on the same path still counts " + Row());
    }

    static void HostSeat()
    {
        Start(true);
        Hit(CreateFromHero(side.Hero, 20), mob);
        Check(mob.life == 80 && Reported("20>80") && Counted(), "HostSeat", "the host's own hit " + Row());
        // The guest's strike is replayed with his avatar as the source. That is the one KingSkin strike that counts.
        Start(false);
        Hit(CreateFromHero(side.Hero, 20), mob);
        double life = ReplayOnHost();
        Check(life == 80 && replays.Count == 1 && ReferenceEquals(replays[0].Hero, world.Host.Partner), "HostSeat", $"the replay of a guest hit, host={life}");
        Start(true);
        Hit(CreateFromHero(side.Partner, 20), mob);
        Check(mob.life == 100 && Reported() && Counted(avatarSkip: 1), "HostSeat", "the same avatar outside a replay " + Row());
    }

    // Mob.getBumpResistanceFactor (#1107), once a fixture gives its enemies a resistance.
    static Func<Mob, double>? resistOf = null;
    static bool BumpResistance(Mob __instance, ref double __result) { __result = resistOf?.Invoke(__instance) ?? 0; return false; }

    static void InstallOwnership()
    {
        FieldsOn(typeof(Entity), "dx dy bdx bdy");
        FieldsOn(typeof(Mob), "oldSkills");
        Replace(typeof(Mob).GetMethod("getBumpResistanceFactor"), nameof(BumpResistance));
        FieldsOn(typeof(Weapon), "owner item");
        FieldsOn(typeof(Hero), "inventory");
        FieldsOn(typeof(dc.tool.Inventory), "items");
        FieldsOn(typeof(Active), "item");
        FieldsOn(typeof(Pet), "item");
        FieldsOn(typeof(CaltropBase), "hero");
        FieldsOn(typeof(dc.en.gr.GrenadeSkill), "item");
        FieldsOn(typeof(dc.en.gr.RepeledGrenade), "item");
        FieldsOn(typeof(Level), "boss");
        FieldsOn(typeof(Bullet), "atk");

        var boss = Mod.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", true)!.GetMethod("IsBossMob", Any)!;
        patches.Unpatch(boss, HarmonyPatchType.Prefix, patches.Id);
        Replace(boss, nameof(BossType));
        Replace(typeof(dc.en.mob.AmazonBase).GetMethod("inBossRoom", Any), nameof(Arena));
        SubscribeAll("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks");
        SubscribeAll(ms.Namespace + ".GuestStrikes");
        SubscribeAll(ms.Namespace + ".HostStrikes");
        Invoke(Mod.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks", true)!.GetMethod("Install", Any)!, null);
    }

    public static int StrikeOwnershipTests()
    {
        Install();
        InstallOwnership();
        foreach (var name in new[] { "Hook__AttackUtils.hit", "Hook_Mob.setAffectS", "Hook_Mob.onTouchWall", "Hook_Mob.onLand",
            "Hook_Level.addAreaAffectS", "Hook_Level.addTickAreaAffectS", "Hook_Level.addTickLineAreaAffectS",
            "Hook_Bullet.fixedUpdate", "Hook_Bullet.onTouch", "Hook_Bullet.shootFromWeapon",
            "Hook_AttackTargetImpl.computeReduceMul", "Hook_AttackTargetImpl.isFacingAttack", "Hook_AttackTargetImpl.applyHit", "Hook__PopDamage.create" })
            Check(Routes.ContainsKey(name), "Installed", name);

        AvatarSwing(host: true);
        AvatarSwing(host: false);
        AvatarGround(true, "AvatarFlameHost", Area);
        AvatarGround(false, "AvatarFlameGuest", Area);
        AvatarGround(true, "AvatarLightning", TickArea, TickLine);
        AvatarGround(false, "AvatarLightning", TickArea, TickLine);
        AvatarProjectile(host: true);
        AvatarProjectile(host: false);
        AvatarTouch(host: true);
        AvatarTouch(host: false);
        ItemOnly();
        Traps();
        OwnEffects();
        NullSource();
        Terrain("WallSlamNotOwn", TouchWall);
        Terrain("LandingNotOwn", Land);
        Bleed();
        Excluded();
        Elites();
        Order();
        Leak();
        HostSeat();
        Console.WriteLine($"StrikeOwnership cases={passed + failed} failures={failed}");
        return failed;
    }
    static bool Arena(ref bool __result) { __result = false; return false; }
}
