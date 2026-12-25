// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using HarmonyLib;
using Entity = dc.Entity;
using Level = dc.pr.Level;
using HSprite = dc.libs.heaps.slib.HSprite;

// NET13-WORMS. Same two peers and wire reader as GuestEnemies. One 10 ms render frame per pulse.
// The host's registry belongs BETWEEN the dirty and priority flushes (OnFrameUpdateCore).
public static partial class PetDamageChecks
{
    static void Pulse(int frames = 1)
    {
        for (int i = 0; i < frames; i++)
        {
            simNow += 10;
            Use(world.Host);
            world.Host.Level.ftime += .6;
            foreach (var line in Due(toServer)) Hand(world.Host, line);
            HostFrame();
            Ms("ScanHostBossPartDespawns", server);
            Ms("FlushHostMobRegistry", server);
            Ms("FlushHostPriorityResync", server);
            Ms("FlushHostDeathTombstoneResends", server);
            foreach (var line in world.Host.Sent.Skip(serverTaken)) toClient.Add((simNow + latency, line.Trim()));
            serverTaken = world.Host.Sent.Count;

            Use(world.Client);
            world.Client.Level.ftime += .6;
            // A replica created by the late receive pass cannot get the earlier
            // preUpdate of that frame. Give it its first camera pass next frame.
            foreach (var m in world.Client.Entities.OfType<Mob>().Where(m =>
                m is S_Worm or Spawnling or ThrowableMushroom && m.initDone && !m.destroyed &&
                m.isOutOfGame && m.visible && m.life > 0).ToArray())
                Ms("Hook_Mob_preUpdate", (Hook_Mob.orig_preUpdate)CameraPass, m);
            foreach (var line in Due(toClient)) Hand(world.Client, line);
            Ms("RunClientIncomingFrameConsume", guest);
            Ms("FlushClientDirtyMobQueue", guest);
            foreach (var line in world.Client.Sent.Skip(clientTaken)) toServer.Add((simNow + latency, line.Trim()));
            clientTaken = world.Client.Sent.Count;
        }
    }

    static int Warm(Type? type = null)
    {
        Link(80, type: type);
        Pulse(65); // exhaust all six bootstrap passes
        return world.Host.Sent.Count;
    }

    // #5078:34,39 -> #963:9,52,53 -> #790:13,14. In particular NO level, team or init at register.
    static void Construct(Mob m, Level level, int x, int y, dc.String kind)
    {
        m.type = kind;
        Fields<int>.Set(m, ++nextUid, "__uid");
        m.cx = x; m.cy = y; m.xr = .5; m.yr = 1;
        Ms("Hook_Level_registerEntity", (dc.pr.Hook_Level.orig_registerEntity)((_, e) => AddEntity(current!, e)), level, m);
        m._level = level;
        m.life = m.maxLife = 100;
        m.dir = -1; m.hasGravity = m.visible = m._targetable = true;
        m._team = current!.TeamMob;
    }

    static bool ReplicaCtor(Mob __instance, Level __0, int __1, int __2, object[] __args)
    {
        if (__instance is S_Worm && (__args[3] is not dc.String kind || names.GetValueOrDefault(kind) != "S_Worm"))
            throw new Exception("missing worm kind");
        Construct(__instance, __0, __1, __2, __args[3] as dc.String ?? NewName(__instance.GetType().Name));
        return false;
    }
    static bool NativeInit(Mob __instance)
    {
        if (__instance._level == null) throw new Exception("init without constructor");
        __instance.spr = Blank<HSprite>();
        Fields<bool>.Set(__instance.spr, true, "visible");
        __instance.visible = !__instance.hidden; // #983:17-19
        __instance.initDone = true; // #978 -> #783:26-30
        __instance.isOnScreen = false;
        __instance.isOutOfGame = true;
        return false;
    }
    // #1112 -> #907:128 -> #908:1-21. #935 and #936, 640 x 360, no extra padding.
    static void CameraPass(Mob m)
    {
        m.isOnScreen = Math.Abs(X(m) - 16 * 24) <= 320 && Math.Abs(Y(m) - m.hei * .5 - Ground) <= 180;
        m.isOutOfGame = !m.isOnScreen && m.onScreenRecent <= 0;
        if (m.lastOutOfGame == m.isOutOfGame) return;
        m.lastOutOfGame = m.isOutOfGame;
        m.spr.set_visible(!m.isOutOfGame && m.visible); // #1129 -> #937
    }
    static bool OnCamera(Mob m) => m.initDone && m.isOnScreen && !m.isOutOfGame && m.spr.visible;
    static bool SameLevel(Entity __instance, Level __0)
    {
        if (!ReferenceEquals(__instance._level, __0)) throw new Exception("unexpected second registration");
        return false; // #790:0-3
    }
    static void ClearStack(Mob m, int id) => Ms("Hook_Entity_removeAllAffects_MobSync",
        (dc.Hook_Entity.orig_removeAllAffects)((actor, k) => RemoveAll(actor, k)), m, id);

    static Mob Born(Peer seat, Type type, int cell, bool kick, bool pre = true)
    {
        Use(seat);
        var m = (Mob)Blank(type);
        Construct(m, seat.Level, cell, EnemyCy, NewName(type.Name));
        NativeInit(m);
        if (m is S_Worm)
        {
            // WormZombie #29003:42,44,52. The bump at 231 is conditional.
            m.parent = seat.Host ? enemy : replica;
            m.nemesisTarget = m.aTarget = seat.Hero; // #1037:8,12 -> #1042:1, enables #1124 even before the camera pass
        }
        if (kick)
        {
            ClearStack(m, 74); // #833:57-58, even if no stack existed.
            m.bdx -= .2; m.bdy -= .1;
        }
        if (pre) Ms("Hook_Mob_preUpdate", (Hook_Mob.orig_preUpdate)CameraPass, m);
        return m;
    }
    static string[] BirthLines(int start) => world.Host.Sent.Skip(start).Where(x => x.StartsWith("MOBREG|")).ToArray();
    static int[] BirthIds(int start) => BirthLines(start).SelectMany(x => x.Trim().Split('|')[2].Split(';')).Select(e => int.Parse(e.Split(',')[0])).ToArray();
    static void Batch(string name, Type type, int count, bool kick, bool pre, bool locals = false)
    {
        int start = Warm();
        if (locals)
        {
            Born(world.Client, type, 12, kick);
            Born(world.Client, type, 33, kick); // an unclaimed native
        }
        var batch = Enumerable.Range(0, count).Select(i => Born(world.Host, type, 12 + i, kick, pre)).ToArray();
        int minted = batch.Count(m => Id(world.Host, m) > 0);
        double began = simNow;
        int boundMs = -1, delayMs = -1;
        bool extra = false;
        for (int f = 0; f < 20; f++)
        {
            Pulse();
            extra |= Phantoms(type).Any() || Seen(world.Client, type).Count() > count;
            if (boundMs < 0 && Twins(type)) boundMs = (int)(simNow - began);
            if (delayMs < 0 && Twins(type) && Seen(world.Client, type).All(OnCamera))
                delayMs = (int)(simNow - began);
        }
        var ids = batch.Select(m => Id(world.Host, m)).ToArray();
        var rows = BirthIds(start);
        bool match = ids.All(id => id > 0) && ids.Distinct().Count() == count && Twins(type);
        Check(match && boundMs >= 40 && delayMs >= boundMs && delayMs <= 100 && BirthLines(start).Length == 1 && rows.SequenceEqual(ids)
            && (!kick || minted == count) && !extra, name,
            $"early ids={minted} bound={boundMs}ms onCamera={delayMs}ms extra={extra} registry=[{string.Join(",", rows)}] {Roster(type)}");
    }
    static void PostBeforePre()
    {
        int start = Warm();
        // Level.update #2386:246 has passed. A spawn during the fixed pass can
        // join its tail (:279-294) and Level.postUpdate #2387:71-90. No bump.
        // S_Worm.postUpdate #20888:0 calls Mob.postUpdate #1088 first.
        var m = Born(world.Host, typeof(S_Worm), 14, kick: false, pre: false);
        Ms("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)(_ => { }), m);
        int before = NetIdOf(m);
        Ms("Hook_Mob_postUpdate", (Hook_Mob.orig_postUpdate)(_ => { }), m);
        int after = NetIdOf(m);
        Pulse();
        var first = BirthIds(start);
        Use(world.Host);
        Ms("Hook_Mob_preUpdate", (Hook_Mob.orig_preUpdate)CameraPass, m);
        int delay = -1;
        for (int frame = 2; frame <= 20; frame++)
        {
            Pulse();
            if (delay < 0 && Seen(world.Client, typeof(S_Worm)).SingleOrDefault() is { } copy &&
                OnCamera(copy) && NetIdOf(copy) == after) delay = frame * 10;
        }
        Check(before <= 0 && after > 0 && Id(world.Host, m) == after && first.SequenceEqual(new[]{after}) &&
            BirthIds(start).SequenceEqual(first) && delay is >= 40 and <= 100 && Twins(typeof(S_Worm)),
            "PostBeforePre", $"id before/after post={before}/{after} registry before pre=[{string.Join(",", first)}] first visible={delay}ms {Roster(typeof(S_Worm))}");
    }
    static void NextFrame()
    {
        int start = Warm();
        var type = typeof(S_Worm);
        var first = Born(world.Host, type, 14, true);
        Pulse();
        var second = Born(world.Host, type, 14, true);
        Pulse(7);
        int[] ids = { Id(world.Host, first), Id(world.Host, second) };
        var lines = BirthLines(start);
        bool both = Twins(type) && Seen(world.Client, type).All(OnCamera);
        Use(world.Client);
        foreach (var line in lines) Hand(world.Client, line.Trim()); // reliable repeat
        Pulse(8);
        Check(both && lines.Length == 2 && BirthIds(start).SequenceEqual(ids) && Twins(type) && !Phantoms(type).Any(),
            "SameCellNextFrame", $"registries={lines.Length} both at 80ms={both} after repeat {Roster(type)}");
    }
    static void LateInit()
    {
        int start = Warm();
        Use(world.Host);
        var m = Blank<Spawnling>();
        Construct(m, world.Host.Level, 12, EnemyCy, NewName("Spawnling"));
        Pulse(2);
        bool quiet = BirthLines(start).Length == 0;
        Use(world.Host);
        NativeInit(m);
        Pulse(7);
        Check(quiet && Twins(typeof(Spawnling)) && Seen(world.Client, typeof(Spawnling)).All(OnCamera) &&
            BirthIds(start).SequenceEqual(new[]{ Id(world.Host, m) }),
            "LateInit", $"silent before init={quiet} at 70ms {Roster(typeof(Spawnling))}");
    }
    static void Fleeting()
    {
        int start = Warm();
        var dying = Born(world.Host, typeof(S_Worm), 14, true);
        int a = NetIdOf(dying);
        played.Clear();
        const string attack = "@oldcc:cc"; // S_Worm.initSkills #20883:1-3 and Hook_OldMobSkill_execute
        Ms("TrySendHostMobAttack", dying, attack, false, null, world.Host.Partner);
        dying.life = 0; dying.onDie();
        var survivor = Born(world.Host, typeof(S_Worm), 14, true);
        int b = NetIdOf(survivor);
        bool showedDead = false;
        for (int frame = 0; frame < 12; frame++)
        {
            Pulse();
            showedDead |= Seen(world.Client, typeof(S_Worm)).Any(m => NetIdOf(m) != b);
        }
        var rows = BirthIds(start);
        var seen = Seen(world.Client, typeof(S_Worm)).Select(m => Id(world.Client, m)).ToArray();
        int early = played.Count;
        bool sent = world.Host.Sent.Skip(start).Any(x => x.StartsWith("MOBEVENT|")) &&
            world.Host.Sent.Skip(start).Any(x => x.StartsWith($"MOBDIE|1|{a}|"));
        // The very same cue must reach the attack processor for the living replacement.
        Use(world.Host);
        Ms("TrySendHostMobAttack", survivor, attack, false, null, world.Host.Partner);
        Pulse(6);
        Check(a > 0 && b > a && rows.SequenceEqual(new[]{b}) && seen.SequenceEqual(rows) && !showedDead &&
            sent && early == 0 && played.SequenceEqual(new[]{attack}), "DiesBeforeFlush",
            $"dead={a} living={b} registry=[{string.Join(",", rows)}] guest=[{string.Join(",", seen)}] showedDead={showedDead} attacks={early} liveControl={played.Count-early}");
    }

    public static int WormTests()
    {
        Install(); InstallOwnership(); InstallVerdicts(); InstallImpulse(); InstallGuestEnemies(); InstallSkills(); InstallControl();
        FieldsOn(typeof(HSprite), "groupName");
        FieldsOn(typeof(Entity), "hei radius sprScaleY");
        void Instead(MethodBase method, string old, string next)
        {
            patches.Unpatch(method, typeof(PetDamageChecks).GetMethod(old, Static)!);
            Replace(method, next);
        }
        Instead(typeof(Entity).GetMethod("set_level")!, nameof(SetLevel), nameof(SameLevel));
        Instead(typeof(Mob).GetMethod("init", Type.EmptyTypes)!, nameof(InitMob), nameof(NativeInit));
        foreach (var type in new[]{typeof(S_Worm), typeof(Spawnling), typeof(ThrowableMushroom)})
        {
            foreach (var ctor in type.GetConstructors())
                Instead(ctor, type == typeof(S_Worm) ? nameof(BearsWorm) : nameof(Tiers), nameof(ReplicaCtor));
            if (type.GetMethod("init", Type.EmptyTypes) is { } init && init.DeclaringType == type)
                Instead(init, nameof(InitMob), nameof(NativeInit));
        }
        Case("BirthKick", () => Batch("BirthKick", typeof(S_Worm), 1, true, true));
        Case("PostBeforePre", PostBeforePre);
        Case("Wave", () => Batch("Wave", typeof(S_Worm), 12, true, true, true));
        Case("Spawner", () => Batch("Spawner", typeof(Spawnling), 3, false, true));
        Case("BeforeFirstUpdate", () => Batch("BeforeFirstUpdate", typeof(ThrowableMushroom), 1, false, false));
        Case("LateInit", LateInit);
        Case("SameCellNextFrame", NextFrame);
        Case("Fleeting", Fleeting);
        Console.WriteLine($"Worms cases={passed+failed} failures={failed}");
        return failed;
    }
}
