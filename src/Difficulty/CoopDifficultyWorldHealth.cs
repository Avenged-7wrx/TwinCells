// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using dc.en;
using dc.en.mob;
using dc.haxe.ds;
using dc.hxbit;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using ModCore.Utilities;
using DeadCellsMultiplayerMod;

namespace TwinCells.Difficulty;

internal static partial class CoopDifficultyHooks
{
    private const string HealthPrefix = "TwinCells.hp1/";

    // V35 Game.serialize (691) writes GameData first. Its gameFlags are ordinary
    // string -> int entries (417/420). Project only into this world, never the
    // separate User/GameData backup, another slot, or a later pair revision.
    private static void WriteWorldHealth(Hook_Game.orig_serialize orig, Game game, Serializer writer)
    {
        if (!OwnsHealth() || !CheckHook())
        {
            orig(game, writer);
            return;
        }

        var added = new List<dc.String>();
        StringMap? flags = null;
        try
        {
            try
            {
                flags = game.data?.gameFlags;
                if (flags != null)
                    VisitWorldHealth(game, HealthPass.Save, flags, added);
            }
            catch (Exception ex) { Gate.Fail(ex); }
            orig(game, writer);
        }
        finally
        {
            try
            {
                foreach (var key in added)
                    flags!.remove(key);
            }
            catch (Exception ex) { Gate.Fail(ex); }
        }
    }

    private static void ReadWorldHealth(Hook_Game.orig_unserialize orig, Game game, Serializer reader)
    {
        orig(game, reader);
        if (!OwnsHealth() || !CheckHook()) return;
        try
        {
            // Mob.type and the level's teams now exist, before Level.onReload / initGfx.
            if (game.data?.gameFlags is not { } flags) return;
            // Do not carry rejected or orphaned records into the next snapshot.
            var keys = flags.keys();
            var markers = new List<dc.String>();
            while (keys.hasNext.Invoke())
            {
                var key = keys.next.Invoke();
                if (key.ToString().StartsWith(HealthPrefix, StringComparison.Ordinal))
                    markers.Add(key);
            }
            try { VisitWorldHealth(game, HealthPass.Load, flags); }
            finally
            {
                foreach (var key in markers)
                    flags.remove(key);
            }
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private enum HealthPass { Save, Load, Switch }

    private static void VisitWorldHealth(Game game, HealthPass pass, StringMap? flags = null, List<dc.String>? added = null)
    {
        // The current level may also appear in subLevels. The host can change
        // settings while another, already populated floor is suspended.
        int unknown = 0;
        var current = game.curLevel;
        Visit(current);
        var levels = game.subLevels;
        for (int i = 0; i < (levels?.length ?? 0); i++)
            if (levels!.getDyn(i) is Level level && level.HashlinkPointer != current?.HashlinkPointer)
                Visit(level);
        if (unknown != 0)
            ModEntry.Instance?.Logger.Information("[Difficulty] Kept saved HP of {Count} enemies without a matching baseline", unknown);

        void Visit(Level? level)
        {
            if (level == null || level.destroyed) return;
            var list = pass == HealthPass.Switch ? level.entities : level.savedEntities;
            if (list == null) return;
            for (int i = 0; i < list.length; i++)
            {
                if (list.getDyn(i) is not Mob mob || mob is S_HeroWorm || mob.destroyed ||
                    mob._level?.HashlinkPointer != level.HashlinkPointer ||
                    !MobsSynchronization.IsMobHostileToPlayers(mob) || mob.maxLife <= 1)
                    continue;

                int max = mob.maxLife;
                bool known = TryGetLife(mob, out var saved) && saved.Scale.AppliedMax == max;
                int baseline = known ? saved.Scale.BaseMax : max;
                if (pass == HealthPass.Switch)
                {
                    if ((mob.initDone || (known && saved.Restored)) && baseline > 1)
                        RebaseHealth(mob, baseline, known && saved.Restored);
                    continue;
                }

                // Bind to the actual instance and effective max, including mixed
                // populations. An unmarked restored entity must stay unmarked.
                var key = FormattableString.Invariant(
                    $"{HealthPrefix}{level.__uid}/{mob.__uid}/{mob.type}/{max}").AsHaxeString();
                if (pass == HealthPass.Save)
                {
                    if (baseline <= 1 || (!known && s_hostMobSync) || flags!.exists(key)) continue;
                    added!.Add(key);
                    flags.set(key, baseline);
                }
                else if (flags!.get(key) is int original && original > 1 && (original == max ||
                    CoopDifficultyRules.ScaleLife(original, 0, MobFactor(mob)).MaxLife == max))
                {
                    RebaseHealth(mob, original, restored: true);
                }
                else unknown++;
            }
        }
    }

    private static void RebaseHealth(Mob mob, int baseline, bool restored)
    {
        double factor = s_hostMobSync ? MobFactor(mob) : 1.0;
        int target = CoopDifficultyRules.ScaleLife(baseline, 0, factor).MaxLife;
        var before = Health.Read(mob);
        if (target != before.Max)
            before.AtMaximum(target).Write(mob, refreshBar: true);
        HealthStates[mob.HashlinkPointer] = new(mob.__uid, new(baseline, target, factor), restored);
    }
}
