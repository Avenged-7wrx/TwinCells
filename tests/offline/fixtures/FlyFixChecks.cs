// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.hl.types;
using dc.pr;
using dc.tool;
using dc.tool.mainSkills;
using Entity = dc.Entity;
using HSprite = dc.libs.heaps.slib.HSprite;

public static partial class PetDamageChecks
{
    // The VM is absent. Model the two different lists and the interval in which the game
    // has destroyed the enemy but still needs its targetable bit for team removal.
    static ArrayObj FlyList()
    {
        var a = Blank<ArrayObj>();
        Fields<List<object>>.Set(a, new(), "items");
        return a;
    }

    static void JoinSwarm(Peer peer, Mob fly, Entity? target)
    {
        fly.aTarget = target!;
        fly.hasGravity = false;
        fly.initDone = fly._targetable = true;
        fly.cd = Blank<Cooldown>();
        fly.cd.fastCheck = Blank<dc.haxe.ds.IntMap>();
        // Mob.new #5078 -> set_team #757 -> Team.addMember #4474.
        peer.TeamMob.members.push(fly);
        peer.TeamMob.asMobs.push(fly);
    }

    static Mob? retireOwner, retireAlias;
    static void AliasPointer(object __instance, ref nint __result)
    {
        if (ReferenceEquals(__instance, retireAlias)) __result = retireOwner!.HashlinkPointer;
    }

    // Two managed handles, one native address, uid and set of flags. The destroy
    // detour can receive the second handle when the registry has dropped the first.
    static void Rewrap(Mob owner)
    {
        retireOwner = owner;
        retireAlias = (Mob)Blank(owner.GetType());
        var storage = (ConditionalWeakTable<object, Dictionary<string, bool>>)FieldOf(typeof(Fields<bool>), "values").GetValue(null)!;
        storage.Add(retireAlias, storage.GetOrCreateValue(owner));
        Fields<int>.Set(retireAlias, owner.__uid, "__uid");
        retireAlias._level = owner._level;
        retireAlias._team = owner._team;
        retireAlias.cd = owner.cd;
        if (retireAlias.HashlinkPointer != owner.HashlinkPointer || retireAlias._targetable)
            throw new InvalidOperationException("expected a second handle on the marked body");
    }

    static bool QueueFly(Mob __instance)
    {
        // A guest mark installs this detour. In particular it still runs between a
        // disconnect in the current update and the next Boot.update sweep.
        if (current == world.Client && Route<Hook_Mob.hook_destroy>("Hook_Mob.destroy") is { } hook)
            hook(_ => Queue(__instance), ReferenceEquals(__instance, retireOwner) ? retireAlias! : __instance);
        else Queue(__instance);
        return false;

        static void Queue(Mob mob)
        {
            // Mob.destroy #1139 -> Entity.destroy #861. No team or level removal yet.
            if (mob.destroyed) return;
            mob._level.entitiesGC.push(mob);
            mob.destroyed = true;
        }
    }

    static void CollectFlies(Peer peer)
    {
        // Level.postUpdate #2387 -> runEntitiesGC #2356. Entity.dispose #866 clears cd
        // before set_targetable(false) #758. Team.removeMember #4475 removes from asMobs
        // only if removal from members succeeded. Level.unregisterEntity #2358 is separate.
        void Remove(ArrayObj list, object item)
        {
            ItemsOf(list).Remove(item);
            Fields<int>.Set(list, ItemsOf(list).Count, "length");
        }
        foreach (Mob fly in ItemsOf(peer.Level.entitiesGC).ToArray())
        {
            fly.cd = null!;
            if (fly._targetable && fly._team != null && ItemsOf(fly._team.members).Contains(fly))
            {
                Remove(fly._team.members, fly);
                Remove(fly._team.asMobs, fly);
            }
            fly._targetable = false;
            Remove(peer.Level.entitiesGC, fly);
            Invoke(ms.GetMethod("Hook_Level_unregisterEntity", Any)!, null,
                (Hook_Level.orig_unregisterEntity)((level, e) => Remove(level.entities, e)), peer.Level, fly);
        }
    }

    static void PrepareSwarm(Peer peer)
    {
        Use(peer);
        peer.TeamMob.members = FlyList();
        peer.TeamMob.asMobs = FlyList();
        peer.Level.entitiesGC = FlyList();
        peer.Hero.spr = Blank<HSprite>();
        peer.Hero.spr.groupName = NewName("atkBroadSwordA");
        peer.Hero._targetable = peer.Partner._targetable = true;
        peer.Partner.life = 100;
        Place(peer.Hero, peer.Host ? 2172 : 252, Ground);
        Place(peer.Partner, peer.Host ? 252 : 2172, Ground);
    }

    // Hero.onLand #2052 dispatches landSignal even without a dive. DiveAttack.init #10794
    // subscribed onOwnerLand #10800. An inactive skill returns immediately inside orig.
    static void Land(Peer peer, Action? impact = null)
    {
        bool ran = false;
        Hook_DiveAttack.orig_onOwnerLand native = (_, _) => { ran = true; impact?.Invoke(); };
        Invoke(entryType.GetMethod("ExecuteDiveAttackLand", Any)!, null, native, Blank<DiveAttack>(), 1.0, peer.Hero);
        if (!ran) throw new InvalidOperationException("landing did not reach the native callback");
    }

    static void NextDeath(Peer peer, Mob gone, string name, bool land)
    {
        Use(peer);
        if (!gone.destroyed || !gone._targetable || gone.cd == null || gone.aTarget == null ||
            !peer.Entities.Contains(gone) || !ItemsOf(peer.Level.entitiesGC).Contains(gone))
            throw new InvalidOperationException("expected a targeted fly queued for disposal");
        Mob Fly(int dx, Entity? target)
        {
            var m = NewMob(typeof(S_Fly), peer, peer.TeamMob, peer.Hero.cx + dx);
            AddEntity(peer, m);
            JoinSwarm(peer, m, target);
            return m;
        }
        var dying = Fly(1, peer.Hero);
        var live = Fly(2, peer.Hero);
        Fly(3, null);
        if (land) Land(peer);
        CollectFlies(peer);

        dying.life = 0;
        dying.destroy();
        // S_Fly.onDie #20848 ops 4-26. Nothing checks screen, life or destroyed.
        // On a successful flee roll #20847 calls Mob.unlockAi #1101 (cd.fastCheck).
        var peers = ItemsOf(dying._team.asMobs).OfType<Mob>().Where(m =>
            m != dying && m.GetType() == dying.GetType() && m.aTarget != null).ToArray();
        int disposed = peers.Count(m => m.destroyed && m.cd == null);
        bool member = ItemsOf(peer.TeamMob.members).Contains(gone);
        bool indexed = ItemsOf(peer.TeamMob.asMobs).Contains(gone);
        Check(gone.cd == null && !peer.Entities.Contains(gone) && !member && !indexed &&
            peers.Length == 1 && peers[0] == live && live.cd.fastCheck != null, name,
            $"apart={Math.Abs(X(peer.Hero) - X(peer.Partner))}px land={land} members.stale={member} asMobs.stale={indexed} disposedWithTarget={disposed} liveEligible={peers.Contains(live)}");
    }

    static void SplitFight(bool land)
    {
        Link(160, flyer: true, hp: 100, type: typeof(S_Fly));
        PrepareSwarm(world.Client);
        JoinSwarm(world.Client, replica, world.Client.Hero);
        PrepareSwarm(world.Host);
        JoinSwarm(world.Host, enemy, world.Host.Partner);
        enemy.isOnScreen = false;
        enemy.isOutOfGame = enemy.lastOutOfGame = true;
        var players = (List<Entity>)FieldOf(ms, "s_hostRemoteActivationPlayers").GetValue(null)!;
        players.Add(world.Host.Partner);
        bool woke = (bool)Ms("TryActivateHostMobForRemotePlayer", enemy)!;
        players.Clear();
        Check(woke && !enemy.isOutOfGame && enemy.aTarget == world.Host.Partner, "RemoteSwarm", "fly beside the guest wakes on the host");
        // Deliver a lethal guest strike and its verdict through both real frame drains.
        OnGuest(() => GuestHits(150));
        foreach (var (peer, fly) in new[] { (world.Host, enemy), (world.Client, replica) })
        {
            for (int i = 0; i < 22 && !fly.onDieDone; i++) Run(1);
            if (!fly.onDieDone || nativeDies.Count(m => m == fly) != 1)
                throw new InvalidOperationException("expected one confirmed death on " + peer.Name + ": " + Now);
            Use(peer);
            fly.destroy(); // the end of the fixture's native Mob.onDie
            NextDeath(peer, fly, (land ? "SplitFlies-" : "NoLanding-") + peer.Name, land);
        }
    }

    static void LoneFly()
    {
        Link(160);
        var peer = world.Client;
        PrepareSwarm(peer);
        var fly = Bear(peer, typeof(S_Fly), 12);
        JoinSwarm(peer, fly, peer.Hero);
        Ms("SettleLoneBirths", guest);
        if (peer.Entities.Contains(fly) || fly.destroyed) throw new InvalidOperationException("guest birth did not park");
        LoneWaitIsOver();
        Ms("SettleLoneBirths", guest);
        NextDeath(peer, fly, "RetiredFly-guest", true);
    }

    static void DuringImpact()
    {
        Link(160, flyer: true, type: typeof(S_Fly));
        var peer = world.Host;
        PrepareSwarm(peer);
        JoinSwarm(peer, enemy, peer.Partner);
        // A live body without its sprite must still be masked. A secondary effect can
        // destroy it while the callback runs. Also exercise the exceptional return.
        enemy.spr = null!;
        var hidden = NewMob(typeof(S_Fly), peer, peer.TeamMob);
        AddEntity(peer, hidden);
        hidden._targetable = false;
        bool masked = false;
        try
        {
            Land(peer, () =>
            {
                masked = !enemy._targetable;
                enemy.destroy();
                throw new OperationCanceledException();
            });
        }
        catch (OperationCanceledException) { }
        CollectFlies(peer);
        Check(masked && enemy.destroyed && enemy.cd == null && !hidden._targetable &&
            !ItemsOf(peer.TeamMob.members).Contains(enemy) && !ItemsOf(peer.TeamMob.asMobs).Contains(enemy),
            "DestroyedDuringImpact", $"unsafe masked={masked} existing mask kept={!hidden._targetable} asMobs.stale={ItemsOf(peer.TeamMob.asMobs).Contains(enemy)}");
    }

    static void MarkedDeath(string path)
    {
        Link(160, flyer: true, hp: 100, type: typeof(S_Fly));
        var client = world.Client;
        PrepareSwarm(world.Host);
        JoinSwarm(world.Host, enemy, world.Host.Partner);
        PrepareSwarm(client);
        JoinSwarm(client, replica, client.Hero);
        Strike(150);
        if (replica.life != 1 || replica._targetable || replica.destroyed || replica.onDieDone ||
            Route<Hook_Mob.hook_destroy>("Hook_Mob.destroy") == null)
            throw new InvalidOperationException("expected a full guest kill mark");

        void LocalDeath()
        {
            replica.life = 0;
            Ms("Hook_Mob_onDie", (Hook_Mob.orig_onDie)(m =>
            {
                // Mob.onDie #1061 op 2614 -> Entity.onDie #858 sets this BEFORE virtual destroy.
                m.onDieDone = true;
                m.destroy();
            }), replica);
        }

        switch (path)
        {
            case "Verdict":
                Round();
                if (!enemy.onDieDone || !replica.onDieDone) throw new Exception("missing confirmed death");
                replica.destroy();
                break;
            case "TakeAway":
                Ms("TakeAway", replica, false);
                break;
            case "GcTombstone":
                replica.destroy(); // The normal unregister runs after dispose in CollectFlies.
                break;
            case "Tombstone":
            case "TombstoneAlias":
                // A failed lookup during a temporary detach can drop the binding before
                // destroy. Let the resolver decide whether to create a tombstone.
                replica._level = null!;
                try { Ms("ResolveTrackedMobBySyncIdLocked", world.NetId); }
                finally { replica._level = client.Level; }
                if (!(bool)Ms("HasClientMobTombstoneLocked", world.NetId)!) throw new Exception("missing tombstone");
                if (path == "TombstoneAlias")
                {
                    Rewrap(replica);
                    // Neither a reused address nor the same uid on another body owns this mark.
                    var destroy = Route<Hook_Mob.hook_destroy>("Hook_Mob.destroy")!;
                    Fields<int>.Set(retireAlias!, replica.__uid ^ 1, "__uid");
                    destroy(_ => { }, retireAlias!);
                    Fields<int>.Set(retireAlias!, replica.__uid, "__uid");
                    var other = Blank<S_Fly>();
                    Fields<int>.Set(other, replica.__uid, "__uid");
                    destroy(_ => { }, other);
                    if (replica._targetable) throw new Exception("unrelated destruction released the mark");
                }
                replica.destroy();
                break;
            case "HandOver":
                HostLeaves();
                if (!replica.onDieDone) throw new Exception("missing owned death");
                replica.destroy();
                break;
            case "LevelDispose":
                Route<Hook_Level.hook_onDispose>("Hook_Level.onDispose")!(_ => replica.destroy(), client.Level);
                break;
            case "LinkBeforeDeath":
            case "LinkBeforeSweep":
                session.GetProperty("NetRef", Any)!.SetValue(null, null);
                if (path == "LinkBeforeSweep") Ms("SweepClientStrikes", 0L);
                LocalDeath();
                break;
            default: throw new ArgumentOutOfRangeException(nameof(path));
        }
        bool before = replica._targetable;
        if (!replica.destroyed || replica.cd == null) throw new Exception("missing GC interval");
        CollectFlies(client);
        if (path == "GcTombstone" && !(bool)Ms("HasClientMobTombstoneLocked", world.NetId)!)
            throw new Exception("missing tombstone at GC");
        Ms("SweepClientStrikes", 0L);
        bool member = ItemsOf(client.TeamMob.members).Contains(replica);
        bool indexed = ItemsOf(client.TeamMob.asMobs).Contains(replica);
        Check(before && !replica._targetable && replica.cd == null && !member && !indexed &&
            !client.Entities.Contains(replica) && enemy._targetable && enemy.cd != null &&
            ItemsOf(world.Host.TeamMob.members).Count(m => m == enemy) == 1, "FlyFix2-" + path,
            $"guest preGC={before} members.stale={member} asMobs.stale={indexed} afterSweep={replica._targetable} host={enemy._targetable}");
    }

    static void MarkedReplacement(bool alias)
    {
        // GuestEnemies/RowFirst with a lethal strike while the guest has only the replica.
        onFrame = Registry;
        Link(30);
        var client = world.Client;
        PrepareSwarm(client);
        var type = typeof(ThrowableMushroom);
        var source = Bear(world.Host, type, 14);
        Run(20);
        Use(client);
        var old = Seen(client, type).Single();
        int id = NetIdOf(old);
        JoinSwarm(client, old, client.Hero);
        Hit(Swing(150), old);
        if (id <= 0 || old.life != 1 || old._targetable) throw new Exception("missing marked replica");
        if (alias) Rewrap(old);
        var native = Bear(client, type, 14);
        JoinSwarm(client, native, client.Hero);
        Ms("RunClientIncomingFrameConsume", guest);
        if (!old.destroyed || NetIdOf(native) != id) throw new Exception("replica was not replaced");
        CollectFlies(client);
        Ms("SweepClientStrikes", 0L);
        bool member = ItemsOf(client.TeamMob.members).Contains(old), indexed = ItemsOf(client.TeamMob.asMobs).Contains(old);
        Check(!member && !indexed && old.cd == null && !old._targetable && native._targetable && !native.destroyed &&
            ItemsOf(client.TeamMob.members).Count(m => m == native) == 1 && ItemsOf(client.TeamMob.asMobs).Count(m => m == native) == 1 &&
            !source.destroyed && source._targetable, alias ? "FlyFix2-TransferAlias" : "FlyFix2-Transfer",
            $"guest members.stale={member} asMobs.stale={indexed} old={old._targetable} replacement={native._targetable} host={source._targetable}");
    }

    public static int FlyFixTests()
    {
        Install(); InstallOwnership(); InstallVerdicts(); InstallImpulse(); InstallGuestEnemies(nameof(QueueFly)); InstallControl();
        FieldsOn(typeof(Team), "members asMobs");
        FieldsOn(typeof(Level), "entitiesGC listCurrentQuadElements");
        FieldsOn(typeof(HSprite), "groupName");
        patches.Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase).GetMethod("get_HashlinkPointer", Any),
            postfix: new HarmonyLib.HarmonyMethod(typeof(PetDamageChecks), nameof(AliasPointer)));
        Replace(typeof(S_Fly).GetMethod("onDie", Type.EmptyTypes), nameof(Die));
        Replace(typeof(Mob).GetMethod("onOutOfGameChange"), nameof(Skip));
        Replace(ms.GetMethod("TryAssignHostAttackTarget", Any), nameof(Skip)); // already targeting the guest
        Case("NoLanding", () => SplitFight(false));
        Case("SplitFlies", () => SplitFight(true));
        Case("RetiredFly", LoneFly);
        Case("DestroyedDuringImpact", DuringImpact);
        foreach (var path in new[] { "Verdict", "TakeAway", "GcTombstone", "Tombstone", "TombstoneAlias", "HandOver", "LevelDispose", "LinkBeforeSweep", "LinkBeforeDeath" })
            Case("FlyFix2-" + path, () => MarkedDeath(path));
        Case("FlyFix2-Transfer", () => MarkedReplacement(false));
        Case("FlyFix2-TransferAlias", () => MarkedReplacement(true));
        Console.WriteLine($"FlyFix cases={passed + failed} failures={failed}");
        return failed;
    }
}
