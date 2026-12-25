// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.mob;
using dc.hl.types;
using dc.pr;
using HaxeProxy.Runtime;
using TwinCells.Modes.SharedLoot;
using dc.tool.atk;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Existing BOSSCINE scene notices are repeated for joins. Only a native
    // host result counts. The same three actors survive the two earlier KOs.
    private static readonly string[] ServantScenes =
        { "@servants-ready", "@servants-survival-ended", "@servants-tactic-ended", "@servants-brutal-ended" };
    private static NetNode? servantLine;
    private static NetNode.PairLink? servantPair;
    private static Level? servantLevel;
    private static string? servantWorld;
    private static long servantRepeat;
    private static int servantCleared = -1;
    private static int servantPending, servantPlayed;
    private static readonly int[] servantIds = new int[3];

    private static void ResetServants()
    {
        servantLine = null;
        servantPair = null;
        servantLevel = null;
        servantWorld = null;
        servantRepeat = servantPending = servantPlayed = 0;
        servantCleared = -1;
        Array.Clear(servantIds);
    }

    private static void BindServants(NetNode net, Level level)
    {
        if (servantLine == net && servantPair == net.CurrentPairLink && ReferenceEquals(servantLevel, level)) return;
        ResetServants();
        servantLine = net;
        servantPair = net.CurrentPairLink;
        servantLevel = level;
    }

    private static int ServantFight(string? name) => name switch
    {
        "startAmazonSurvivalBossFight" => 1,
        "startAmazonTacticBossFight" => 2,
        "startAmazonBrutalBossFight" => 3,
        _ => 0
    };

    private static int ServantRoom(Level level, dc.level.Room room)
    {
        if (level.entitiesByClass?.get(CutSceneIndex.HiddenTrigger) is ArrayObj triggers)
            for (int i = 0; i < triggers.length; i++)
                if (triggers.getDyn(i) is HiddenTrigger trigger &&
                    level.map.getRoomAt(trigger.cx, trigger.cy)?.HashlinkPointer == room.HashlinkPointer)
                {
                    int fight = ServantFight(trigger.genericEventId?.ToString());
                    if (fight != 0) return fight;
                }
        return 0;
    }

    private static bool LivingServant(Level level, int key)
    {
        if (level.entitiesByClass.get(key) is ArrayObj list)
            for (int i = 0; i < list.length; i++)
                if (list.getDyn(i) is AmazonBase { destroyed: false, life: > 0 }) return true;
        return false;
    }

    private static int HostServantResult(Level level)
    {
        if (level.entitiesByClass?.get(AmazonIndex) is not ArrayObj managers ||
            level.entitiesByClass.get(CutSceneIndex.HiddenTrigger) is not ArrayObj triggers) return -1;
        int started = 0;
        for (int i = 0; i < triggers.length; i++)
            if (triggers.getDyn(i) is HiddenTrigger { used: true } trigger)
                started = Math.Max(started, ServantFight(trigger.genericEventId?.ToString()));
        for (int i = 0; i < managers.length; i++)
        {
            if (managers.getDyn(i) is not AmazonManager { destroyed: false, initDone: true } manager) continue;
            // #7145 also returns true on an empty manager. Require the third
            // trigger, #7163's native exit and no surviving body in any slot.
            if (started == 3 && manager.openedDoors &&
                manager.amazonSurvival is not { destroyed: false, life: > 0 } &&
                manager.amazonTactic is not { destroyed: false, life: > 0 } &&
                manager.amazonBrutal is not { destroyed: false, life: > 0 } &&
                !LivingServant(level, CutSceneIndex.AmazonSurvival) && !LivingServant(level, CutSceneIndex.AmazonTactic) &&
                !LivingServant(level, CutSceneIndex.AmazonBrutal)) return 3;
            // #7019:106 persists through #7040/7043, unlike openedDoors.
            if (manager.amazonTactic is { didTriggerDoor: true } ||
                started == 3 && manager.amazonTactic is not { destroyed: false, life: > 0 }) return 2;
            if (manager.amazonSurvival is { didTriggerDoor: true } ||
                started >= 2 && manager.amazonSurvival is not { destroyed: false, life: > 0 }) return 1;
            return 0;
        }
        return -1;
    }

    internal static void ServantProgress(NetNode net, string? address = null, string? scene = null)
    {
        if (net.IsHost && net == servantLine && net.CurrentPairLink == servantPair &&
            Environment.TickCount64 < servantRepeat) return;
        if (!MobSyncActive || currentLevel is not { } level || !net.IsAlive ||
            !net.TryReadDrawEpoch(out var ticket) || ticket.Level != "Lighthouse" ||
            ticket.Epoch <= 0 || ticket.Generation != s_levelIdentityToken) return;
        BindServants(net, level);
        var key = new LootWorld(ticket.Level, 0, ticket).Key;
        if (servantWorld != null && servantWorld != key)
        {
            ResetServants();
            BindServants(net, level);
        }
        servantWorld = key;
        if (net.IsHost)
        {
            if (scene != null) return;
            int result = HostServantResult(level);
            if (result < 0) return;
            servantRepeat = Environment.TickCount64 + 500;
            net.SendBossCine(key + "|" + ServantScenes[result]);
        }
        else if (address == key && scene != null)
        {
            int result = Array.IndexOf(ServantScenes, scene);
            if (result < 0 || result < servantCleared) return;
            servantCleared = result;
            RepairServantRooms(level);
        }
    }

    private static void RepairServantRooms(Level level)
    {
        if (servantCleared <= 0 || level.map == null ||
            level.entitiesByClass?.get(CutSceneIndex.HiddenTrigger) is not ArrayObj triggers) return;
        // Consume every matching zone, just like #6891. Never call #7019
        // for a skipped scene, since it opens even the next arena's doors.
        for (int i = 0; i < triggers.length; i++)
        {
            if (triggers.getDyn(i) is not HiddenTrigger { used: false } trigger) continue;
            int fight = ServantFight(trigger.genericEventId?.ToString());
            if (fight > 0 && fight <= servantCleared) trigger.used = true;
        }
        if (level.entitiesByClass.get(30847) is not ArrayObj doors) return;
        for (int i = 0; i < doors.length; i++)
        {
            if (doors.getDyn(i) is not BossDoor { destroyed: false } door || !(door.locked || door._closed) ||
                level.map.getRoomAt(door.cx, door.cy) is not { } room) continue;
            int fight = ServantRoom(level, room);
            if (fight > 0 && fight <= servantCleared) door.openAndUnlock(Ref<int>.Null);
        }
    }

    internal static bool HoldServantIntro(NetNode net, HiddenTrigger trigger, string? id, out bool waiting)
    {
        waiting = false;
        int fight = ServantFight(id);
        if (fight == 0 || !IsClient(net) || !MobSyncActive) return false;
        // Preserve the zone's used bit while waiting. A Continue can resume
        // inside the room, past the zone, so it must also retain its retry.
        waiting = true;
        if (currentLevel is not { } level || !OnReplicaLevel(trigger, level)) return true;
        BindServants(net, level);
        if (servantCleared < 0) return true;
        waiting = false;
        if (fight > servantCleared) return false;
        trigger.used = true;
        return true;
    }

    private static bool ProtectServantDoor(BossDoor door)
    {
        if (servantLine == null || servantLine != LobbySession.NetRef || !IsClient(servantLine) ||
            !MobSyncActive || servantLevel is not { } level ||
            !OnReplicaLevel(door, level) || level.map?.getRoomAt(door.cx, door.cy) is not { } room) return false;
        BindServants(servantLine, level);
        int fight = ServantRoom(level, room);
        return fight > 0 && fight > servantCleared;
    }

    // #7081:41-60 / #7266:77-96. Capture before checking any guest-local
    // cinematic, position or activation predicate. HP can recover meanwhile.
    private static void ReplayServantRetreat(AmazonBase sister, string? payload)
    {
        if (string.IsNullOrEmpty(payload) || sister is not (AmazonSurvival or AmazonTactic) ||
            sister.destroyed || sister.onDieDone || sister.life != 1 || sister._level is not { } level ||
            LobbySession.NetRef is not { } net || !MobToId.TryGetValue(sister, out int id)) return;
        var affects = ParseAffectStatePayload(payload);
        if (!affects.Contains(5) || !affects.Contains(27) || !affects.Contains(76) || !affects.Contains(80)) return;
        BindServants(net, level);
        int fight = 0;
        if (clientMobTargets.TryGetValue(sister, out var pose) && level.map?.getRoomAt(
            (int)Math.Floor(pose.X / 24), (int)Math.Ceiling(pose.Y / 24) - 1) is { } room)
            fight = ServantRoom(level, room);
        if (fight == 0 && sister.inBossRoom() && sister.inFirstBossFight != sister.inSecondBossFight)
            fight = sister.inFirstBossFight ? 1 : 2;
        if (fight is not (1 or 2) || fight == 1 && sister is AmazonTactic || sister.inThirdBossFight) return;
        int slot = fight == 1 ? 0 : sister is AmazonSurvival ? 1 : 2;
        if ((servantPlayed & (1 << slot)) != 0) return;
        servantIds[slot] = id;
        servantPending |= 1 << slot;
        RetryServantRetreats(net);
    }

    private static void RetryServantRetreats(NetNode net)
    {
        if (servantPending == 0 || !IsClient(net) || currentLevel is not { } level) return;
        BindServants(net, level);
        if (servantPending == 0 || level.game?.curCine is { destroyed: false }) return;
        for (int slot = 0; slot < 3; slot++)
        {
            if ((servantPending & (1 << slot)) == 0) continue;
            if (servantCleared > (slot == 0 ? 1 : 2)) { servantPending &= ~(1 << slot); continue; }
            if (IdToMob.TryGetValue(servantIds[slot], out var actor) && actor is AmazonBase sister &&
                (slot == 2 ? sister is AmazonTactic : sister is AmazonSurvival) && OnReplicaLevel(sister, level))
                PlayServantRetreat(sister, slot);
        }
    }

    private static void PlayServantRetreat(AmazonBase sister, int slot)
    {
        if (sister.destroyed || sister.onDieDone || sister.life <= 0 || !sister.initDone || sister.inThirdBossFight ||
            slot == 0 && !sister.inFirstBossFight || sister.inSecondBossFight != (slot != 0) ||
            !sister.didIntroduce || IsMobCulledLocally(sister)) return;

        var level = sister._level;
        if (level?.game?.hero is not { } hero || hero.destroyed || hero._level?.HashlinkPointer != level.HashlinkPointer ||
            level.map is not { } map || !sister.inBossRoom() ||
            map.getRoomAt(hero.cx, hero.cy) is not { } room ||
            map.getRoomAt(sister.cx, sister.cy)?.HashlinkPointer != room.HashlinkPointer ||
            sister.manager is not { destroyed: false } manager || sister.cd == null)
            return;

        int localFight = ServantRoom(level, room);
        if (localFight != 0 && localFight != (slot == 0 ? 1 : 2)) return;

        // Both native methods set the guard synchronously, including while
        // the cinematic is queued. A waiting sister clears her fight flag.
        var calliope = sister as AmazonSurvival;
        if (calliope != null)
        {
            if (!SameActor(calliope, manager.amazonSurvival) || calliope.tryToPreventDeathBool) return;
        }
        else if (!sister.inSecondBossFight || !SameActor(sister, manager.amazonTactic) ||
                 ((AmazonTactic)sister).tryToPreventDeathBool) return;

        if (sister.inSecondBossFight)
        {
            AmazonBase partner = calliope != null ? manager.amazonTactic : manager.amazonSurvival;
            if (partner == null || partner.destroyed || partner.cd == null || partner.life <= 0 ||
                !partner.didIntroduce || !SameActor(manager, partner.manager)) return;
            // #7081:200-230 and #7266:164-194 dereference behindDoor
            // without a null check. Never start the KO in a missing room.
            bool pop = false;
            if (room.getMarker("CustomSpot".AsHaxeString(), "behindDoor".AsHaxeString(), ref pop) == null)
                return;
            // Only #27230/#27319 end fight one. A guest who was down or in a scene then has missed them.
            sister.inFirstBossFight = partner.inFirstBossFight = false;
        }

        // #1070 requires an AttackData. Build only the context. No hit,
        // reward or onDie. The native script owns the partner cooldown,
        // drink, camera, endBossFight and finally all five openAndUnlocks.
        var attack = AttackUtils.Class?.createFromHero?.Invoke(hero, 0d, 1);
        if (attack == null) return;
        servantPending &= ~(1 << slot);
        servantPlayed |= 1 << slot;
        sister.life = 1;
        MarkClientBossSkillCallbackLease(sister);
        WithClientNetworkAttackReplayContext(sister, () =>
        {
            if (calliope != null) calliope.tryToPreventDeath(attack, 0d);
            else ((AmazonTactic)sister).tryToPreventDeath(attack, 0d);
        });
    }
}
