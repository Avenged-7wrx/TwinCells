using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync
{
    private bool Hook_SwitchBossRune_canBeActivated(Hook_SwitchBossRune.orig_canBeActivated orig, SwitchBossRune self, Hero by)
    {
        var net = LobbySession.NetRef;
        if(net != null && !net.IsHost)
            return false;
        return orig(self, by);
    }

    private void Hook_SwitchBossRune_close(Hook_SwitchBossRune.orig_close orig, SwitchBossRune self)
    {
        orig(self);

        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net) || !net!.IsHost)
            return;

        try
        {
            // updateCells already sends the visual +/- edge. close publishes only the final
            // authoritative value so the peer cannot process duplicate boss-cell changes or
            // schedule overlapping reloads.
            var user = self?._level?.game?.user ?? dc.Main.Class.ME?.user;
            if (user != null)
                GameDataSync.SendBossRune(user, net);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Failed to send boss rune after SwitchBossRune.close");
        }
    }

    private void Hook_SwitchBossRune_updateCells(Hook_SwitchBossRune.orig_updateCells orig, SwitchBossRune self, bool add)
    {
        var net = LobbySession.NetRef;

        // updateCells performs a native main-level rebuild. Dispose the old remote render shells
        // before that rebuild starts; otherwise Boot.tryRender can visit a GhostKing whose sprite
        // group has already been destroyed and crash Game.loadMainLevel with Null access .groupName.
        if (IsNetReadyForSend(net) && net!.IsHost)
        {
            ModEntry.PrepareAndDisposeRemoteKingsForBossCellReload(
                add ? "boss-rune-update:add" : "boss-rune-update:remove");
        }

        orig(self, add);

        if (!IsNetReadyForSend(net) || !net!.IsHost)
            return;

        try
        {
            var (x, y) = GetEntityPixelPos(self);
            net.SendInterBossRuneUpdateCells(x, y, add, LobbySession.NetRef!.AddressInteraction(self._level));
            var user = self?._level?.game?.user ?? dc.Main.Class.ME?.user;
            if (user != null)
                GameDataSync.SendBossRune(user, net);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Failed to send boss rune updateCells");
        }
    }

    private void Hook_TreasureChest_open(Hook_TreasureChest.orig_open orig, TreasureChest self, Hero by)
    {
        using (TwinCells.Modes.SharedLoot.SharedLootRun.Chest(self)) orig(self, by);
        if (!_applyingRemoteChestEvents)
            TrySendTreasureChestEvent(self);
    }

    private void TrySendTreasureChestEvent(TreasureChest self)
    {
        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net)) return;
        try
        {
            var (x, y) = GetEntityPixelPos(self);
            net!.SendInterTreasureChest(x, y, net.AddressChest(self._level));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] TreasureChest send failed");
        }
    }

    private void Hook_VineLadder_activate(Hook_VineLadder.orig_activate orig, VineLadder self)
    {
        orig(self);
        // Latched: remember it for a peer that missed the event.
        RememberHostLatchedVineLadder(self);
        TrySendVineLadderEvent(self);
    }

    private void TrySendVineLadderEvent(VineLadder self)
    {
        if (_applyingRemoteVineLadderEvents)
            return;
        TrySendInteractEvent(self, (x, y) => LobbySession.NetRef!.SendInterVineLadder(x, y, LobbySession.NetRef!.AddressInteraction(self._level)), "VineLadder");
    }

    private void Hook_Teleport_open(Hook_Teleport.orig_open orig, Teleport self)
    {
        orig(self);
        RememberHostLatchedTeleport(self);
        TrySendTeleportEvent(self);
    }

    private void Hook_Hero_breakBreakableGround(Hook_Hero.orig_breakBreakableGround orig, Hero self, int x, int y)
    {
        var net = LobbySession.NetRef;
        var level = self?._level;
        var ground = net is { IsAlive: true } ? FindBreakableGround(level, x, y) : null;
        orig(self!, x, y);
        try
        {
            // Every swing of a heavy weapon ends here. Only a floor that really broke is news.
            if (level == null || ground == null || ground.life > 0)
                return;
            Latches(level, net!).BrokenFloors.Add((x, y));
            if (_applyingRemoteBreakableGroundEvents || !IsNetReadyForSend(net) || ModEntry.me == null || !ReferenceEquals(self, ModEntry.me))
                return;
            net!.SendInterBreakableGround(x, y, net.AddressInteraction(level));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] BreakableGround send failed");
        }
    }

    // The test of the native breakBreakableGround: one cell below the hero, both ends included.
    private static BreakableGround? FindBreakableGround(Level? level, int x, int y)
    {
        if (level == null)
            return null;
        try
        {
            foreach (var ground in GetInteractionCache(level).BreakableGrounds)
                if (ground.life > 0 && ground.cy == y + 1 && ground.cx <= x && x <= ground.cx + ground.cwid)
                    return ground;
        }
        catch
        {
            // The level is going away.
        }

        return null;
    }

    // A broken floor leaves the level, so it cannot be read back like a door. Tell a player who enters the room.
    private void RepeatBrokenFloors(NetNode net, Level level, InteractionRoom room)
    {
        if (!_latches.TryGetValue(level, out var state))
            return;
        foreach (var (x, y) in state.BrokenFloors)
            net.SendInterBreakableGround(x, y, room);
    }

    private void TrySendTeleportEvent(Teleport self)
    {
        if (_applyingRemoteTeleportEvents)
            return;
        TrySendInteractEvent(self, (x, y) => LobbySession.NetRef!.SendInterTeleport(x, y, LobbySession.NetRef!.AddressInteraction(self._level)), "Teleport");
    }

    private void Hook_Portal_show(Hook_Portal.orig_show orig, Portal self)
    {
        orig(self);
        TrySendPortalEvent(self, "show");
    }

    // Not for the partner. The game closes a portal when one player has done his challenge, and the other may still want to go in.
    private void Hook_Portal_close(Hook_Portal.orig_close orig, Portal self) => orig(self);

    // A portal has no sprite of its own (Portal.initGfx), so its cell tells where it stands.
    private static (double X, double Y) PortalPos(Portal portal) =>
        ((portal.cx + portal.xr) * TileSizePx, (portal.cy + portal.yr) * TileSizePx);

    private void TrySendPortalEvent(Portal self, string action)
    {
        if (_applyingRemotePortalEvents)
            return;
        if (!IsNetReadyForSend(LobbySession.NetRef))
            return;
        try
        {
            var (x, y) = PortalPos(self);
            LobbySession.NetRef!.SendInterPortal(x, y, action, LobbySession.NetRef!.AddressInteraction(self._level));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Portal send failed action={Action}", action);
        }
    }

    private void ApplyRemoteBossRuneUpdateCells(List<InterBossRuneUpdateCellsEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        foreach (var ev in events)
        {
            if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                continue;

            var altar = FindSwitchBossRuneByPos(level, ev.X, ev.Y);
            if (altar == null)
            {
                _log.Warning("[InteractionSync] No SwitchBossRune found at x={X} y={Y}", ev.X, ev.Y);
                continue;
            }
            try
            {
                altar.updateCells(ev.Add);
                GameDataSync.RequestBossRuneHudRefreshFromRemoteState();
                GameDataSync.PumpBossRuneHudRefresh();
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] updateCells(add={Add}) failed", ev.Add);
            }
        }
    }

    private static SwitchBossRune? FindSwitchBossRuneByPos(Level level, double x, double y)
    {
        var found = FindInteractByPos<SwitchBossRune>(level, x, y, SwitchBossRunePosTolerance);
        if (found != null)
            return found;

        RebuildInteractionCache(level);
        found = FindInteractByPos<SwitchBossRune>(level, x, y, SwitchBossRunePosTolerance * 2.0);
        if (found != null)
            return found;

        return FindNearestByPos<SwitchBossRune>(level, x, y, 96.0 * 96.0);
    }

    private void ApplyRemoteVineLadderEvents(List<InterVineLadderEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        _applyingRemoteVineLadderEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                    continue;

                var vineLadder = FindVineLadderByPos(level, ev.X, ev.Y);
                if (vineLadder == null)
                    continue;

                // The host re-asserts latched vine ladders on a heartbeat; activate() is not
                // idempotent natively, so apply each one exactly once per level.
                if (!TryClaimPersistentInteractionApply(vineLadder))
                    continue;

                try
                {
                    // Both seats repeat a ladder when they meet, and activate() would grow it again.
                    if (vineLadder.used)
                        continue;
                    vineLadder.activate();
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply vine ladder event failed x={X} y={Y}", ev.X, ev.Y);
                }
            }
        }
        finally
        {
            _applyingRemoteVineLadderEvents = false;
        }
    }

    private void ApplyRemotePortalEvents(List<InterPortalEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level == null || events == null || events.Count == 0)
            return;

        _applyingRemotePortalEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                    continue;

                var portal = FindPortalByPos(level, ev.X, ev.Y);
                if (portal == null)
                    continue;

                try
                {
                    // The host repeats what he shows. Only the first word does something.
                    if (ev.Action == "show" && !portal.visible)
                        RevealPortal(level, portal);
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply portal event failed x={X} y={Y} action={Action}", ev.X, ev.Y, ev.Action);
                }
            }
        }
        finally
        {
            _applyingRemotePortalEvents = false;
        }
    }

    // The end of cine.SecretExitOpening without its scene: the portal is there, and the lever has done its work.
    private static void RevealPortal(Level level, Portal portal)
    {
        portal.show();
        var (x, y) = PortalPos(portal);
        level.fx?.portalEnd(x, y - portal.hei * 0.5, RiftPortalColor);
        // This player has pulled it himself in the same moment. His scene still needs the lever and removes it.
        if (level.game?.curCine is dc.cine.SecretExitOpening || level.entities is not { } entities)
            return;
        for (var i = entities.length - 1; i >= 0; i--)
        {
            if (entities.getDyn(i) is not SecretLever { destroyed: false } lever || lever.portal?.HashlinkPointer != portal.HashlinkPointer)
                continue;
            lever.isUsed = true;
            lever.destroy();
        }
    }

    private const int RiftPortalColor = 8450041;

    // The state behind the one-shot event above, for a player who comes later or who was in another room.
    private void BroadcastShownPortals(NetNode net, Level level, List<Portal> portals, InteractionRoom room)
    {
        foreach (var portal in portals)
        {
            try
            {
                if (!portal.visible || portal.isExit || portal.destroyed || !ReferenceEquals(portal._level, level))
                    continue;
                var (x, y) = PortalPos(portal);
                net.SendInterPortal(x, y, "show", room);
            }
            catch
            {
                // This portal is going away. Go on with the others.
            }
        }
    }

    private void ApplyRemoteTeleportEvents(List<InterTeleportEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        _applyingRemoteTeleportEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                    continue;

                var teleport = FindTeleportByPos(level, ev.X, ev.Y);
                if (teleport == null)
                {
                    continue;
                }

                // See the vine ladder path: open() is re-asserted by the host heartbeat.
                if (!TryClaimPersistentInteractionApply(teleport))
                    continue;

                try
                {
                    teleport.open();
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply teleport event failed x={X} y={Y}", ev.X, ev.Y);
                }
            }
        }
        finally
        {
            _applyingRemoteTeleportEvents = false;
        }
    }

    private void ApplyRemoteBreakableGroundEvents(List<InterBreakableGroundEvent> events)
    {
        var hero = ModEntry.me;
        if (hero?._level is not { } level || LobbySession.NetRef is not { } net || events == null || events.Count == 0)
            return;

        _applyingRemoteBreakableGroundEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                    continue;

                var cx = (int)System.Math.Round(ev.X);
                var cy = (int)System.Math.Round(ev.Y);

                try
                {
                    var ground = FindBreakableGround(level, cx, cy);
                    if (ground == null)
                        continue;
                    hero.breakBreakableGround(cx, cy);
                    if (ground.life <= 0)
                        continue;
                    // Native only shakes the floor when this save lacks the ram rune. The partner had it.
                    ground.kill();
                    Latches(level, net).BrokenFloors.Add((cx, cy));
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply breakable ground failed x={X} y={Y}", cx, cy);
                }
            }
        }
        finally
        {
            _applyingRemoteBreakableGroundEvents = false;
        }
    }

    private Teleport? FindTeleportByPos(Level level, double x, double y)
    {
        var byPos = FindInteractByPos<Teleport>(level, x, y, TeleportPosTolerance);
        if (byPos != null)
            return byPos;
        var nearest = FindNearestByPos<Teleport>(level, x, y, TeleportPosTolerance * TeleportPosTolerance * 4);
        if (nearest != null)
            return nearest;
        return FindTeleportInTriggers(level, x, y);
    }

    private static Portal? FindPortalByPos(Level level, double x, double y)
    {
        Portal? nearest = null;
        double best = PortalPosTolerance * PortalPosTolerance;
        foreach (var portal in GetInteractionCache(level).Portals)
        {
            if (portal.destroyed)
                continue;
            var (px, py) = PortalPos(portal);
            double distance = (px - x) * (px - x) + (py - y) * (py - y);
            if (distance >= best)
                continue;
            best = distance;
            nearest = portal;
        }
        return nearest;
    }

    private static Teleport? FindTeleportInTriggers(Level level, double x, double y) =>
        FindNearestTriggerByPos<Teleport>(level, x, y, TeleportPosTolerance * TeleportPosTolerance * 4);

    private static PressurePlate? FindPressurePlateByPos(Level level, double x, double y)
    {
        return FindInteractByPos<PressurePlate>(level, x, y, PlatePosTolerance);
    }

    /// <summary>
    /// Resolves a button/switch activator. Matches ATSwitch too, which derives from Button.
    /// Same tolerance as plates: both are grid-aligned level fixtures.
    /// </summary>
    private static dc.en.inter.button.Button? FindButtonByPos(Level level, double x, double y)
    {
        var entityButton = FindInteractByPos<dc.en.inter.button.Button>(level, x, y, PlatePosTolerance);
        if (entityButton != null)
            return entityButton;

        return FindNearestTriggerByPos<dc.en.inter.button.Button>(
            level,
            x,
            y,
            PlatePosTolerance * PlatePosTolerance * 4);
    }

    private void ApplyRemoteTreasureChestEvents(List<InterTreasureChestEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        var localHero = ModEntry.me;
        if (localHero == null)
            return;

        _applyingRemoteChestEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (!IsInteractionEventForCurrentLevel(ev.LevelId, ev.Branch))
                    continue;

                var chest = FindTreasureChestByPos(level, ev.X, ev.Y);
                if (chest == null)
                    continue;

                try
                {
                    chest.open(localHero);
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply treasure chest event failed x={X} y={Y}", ev.X, ev.Y);
                }
            }
        }
        finally
        {
            _applyingRemoteChestEvents = false;
        }
    }

    private static TreasureChest? FindTreasureChestByPos(Level level, double x, double y)
    {
        var byPos = FindInteractByPos<TreasureChest>(level, x, y, ChestPosTolerance);
        if (byPos != null)
            return byPos;
        return FindNearestTreasureChest(level, x, y);
    }

    private static TreasureChest? FindNearestTreasureChest(Level level, double x, double y) =>
        FindNearestByPos<TreasureChest>(level, x, y, ChestPosTolerance * ChestPosTolerance * 4);

    private static T? FindInteractByPos<T>(Level level, double x, double y, double tolerance = PosTolerance) where T : Entity
    {
        var candidates = GetInteractionCandidates<T>(level);
        if (candidates == null || candidates.Count == 0)
            return null;

        for (var i = 0; i < candidates.Count; i++)
        {
            var e = candidates[i];
            if (e == null)
                continue;
            try
            {
                if (e.spr != null &&
                    System.Math.Abs(e.spr.x - x) < tolerance &&
                    System.Math.Abs(e.spr.y - y) < tolerance)
                {
                    return e;
                }
            }
            catch
            {
                // ignore
            }
        }

        return null;
    }

}
