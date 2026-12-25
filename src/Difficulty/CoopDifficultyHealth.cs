// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.gardener;
using dc.hxbit;
using dc.pr.infection;
using dc.tool.bossRush;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Hashlink.Proxy.Objects;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using HaxeProxy.Runtime.Internals;
using ModCore.Utilities;
using TwinCells.Platform;
using Math = System.Math;
using Type = System.Type;

namespace TwinCells.Difficulty;

internal static partial class CoopDifficultyHooks
{
    // Both proxy aliases of an entity use its address and its native generation ID.
    // This state lives on the game thread and survives temporary unregister/re-entry.
    private readonly record struct TrackedLife(int Uid, CoopDifficultyRules.LifeScaleState Scale, bool Restored);
    private static readonly Dictionary<nint, TrackedLife> HealthStates = new();
    private readonly record struct BossVerdict(dc.String TypeId, bool Boss);
    private static readonly Dictionary<(Type, nint), BossVerdict> BossTypes = new();
    [ThreadStatic] private static nint s_nativeLifeWriter;
    [ThreadStatic] private static bool s_creatingSidekick;
    [ThreadStatic] private static List<Mob>? s_infectionSpawns;
    [ThreadStatic] private static bool s_spawningElite;

    private delegate void InitLifeCall(object self, double life, object? maxLife);
    private delegate void InitCall(object self);
    private static CoopDifficultyDispatch<InitLifeCall>? s_initLifeDispatch;
    private static CoopDifficultyDispatch<InitCall>? s_mobInitDispatch;
    private static CoopDifficultyDispatch<InitCall>? s_mobSkillsDispatch;
    private static CoopDifficultyDispatch<InitCall>? s_mushroomInitDispatch;
    private static dc.String? s_screamSkill;

    private static void ReserveHealthStates()
    {
        HealthStates.EnsureCapacity(16384);
        BossTypes.EnsureCapacity(512);
    }

    private static void ClearHealthStates()
    {
        HealthStates.Clear();
        BossTypes.Clear();
    }

    internal static void ForgetDestroyedHealth(Entity? entity)
    {
        if (HealthStates.Count == 0)
            return;
        try
        {
            if (entity?.destroyed == true)
                HealthStates.Remove(entity.HashlinkPointer);
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InstallHealthHooks()
    {
        Hook_Mob.hook_initLife initLife = AfterMobInitLife;
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_Mob), nameof(Hook_Mob.initLife)),
            initLife, HookHub.Method(typeof(CoopDifficultyHooks), nameof(OnMobLifeInitialized), typeof(object)));
        s_initLifeDispatch = CoopDifficultyDispatch<InitLifeCall>.Bind(977, initLife, DispatchInitLife);
        s_initLifeDispatch?.Activate();

        Hook_Mob.hook_init init = AfterMobInit;
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_Mob), nameof(Hook_Mob.init)),
            init, HookHub.Method(typeof(CoopDifficultyHooks), nameof(OnMobInitialized), typeof(object)));
        s_mobInitDispatch = CoopDifficultyDispatch<InitCall>.Bind(978, init, DispatchMobInit);
        s_mobInitDispatch?.Activate();

        Hook_Mob.hook_initSkills skills = AfterMobInitSkills;
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_Mob), nameof(Hook_Mob.initSkills)),
            skills, HookHub.Method(typeof(CoopDifficultyHooks), nameof(OnMobSkillsInitialized), typeof(object)));
        s_mobSkillsDispatch = CoopDifficultyDispatch<InitCall>.Bind(1019, skills, DispatchMobSkills);
        s_mobSkillsDispatch?.Activate();

        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(dc.pr.Hook_Game), nameof(dc.pr.Hook_Game.serialize)),
            (dc.pr.Hook_Game.hook_serialize)WriteWorldHealth);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(dc.pr.Hook_Game), nameof(dc.pr.Hook_Game.unserialize)),
            (dc.pr.Hook_Game.hook_unserialize)ReadWorldHealth);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_Entity), nameof(Hook_Entity.unserialize)),
            (Hook_Entity.hook_unserialize)AfterEntityUnserialize);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_GardenerBoss), nameof(Hook_GardenerBoss.initGfx)),
            (Hook_GardenerBoss.hook_initGfx)AroundGardenerInitGfx);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_BossRushMode), nameof(Hook_BossRushMode.registerBoss)),
            (Hook_BossRushMode.hook_registerBoss)AroundBossRushRegister);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_U28_VacuumCleaner), nameof(Hook_U28_VacuumCleaner.upgrade)),
            (Hook_U28_VacuumCleaner.hook_upgrade)AroundVacuumUpgrade);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_Screamer), nameof(Hook_Screamer.initSkills)),
            (Hook_Screamer.hook_initSkills)AfterScreamerInitSkills);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_Mob), nameof(Hook_Mob.onTemporaryDeathRevive)),
            (Hook_Mob.hook_onTemporaryDeathRevive)AroundMobRevive);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_MobBecomesElite), nameof(Hook_MobBecomesElite.onCompleteSpawnElite)),
            (Hook_MobBecomesElite.hook_onCompleteSpawnElite)AroundInfectionSpawn);
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook__Mob), nameof(Hook__Mob.createSideKick)),
            (Hook__Mob.hook_createSideKick)AroundCreateSidekick);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InstallMushroomHook()
    {
        Hook_Mushroom.hook_init init = AfterMushroomInit;
        HookHub.AddEvent(ModuleId.Difficulty, HookHub.Event(typeof(Hook_Mushroom), nameof(Hook_Mushroom.init)),
            init, HookHub.Method(typeof(CoopDifficultyHooks), nameof(OnMushroomInitialized), typeof(object)));
        s_mushroomInitDispatch = CoopDifficultyDispatch<InitCall>.Bind(9477, init, DispatchMushroomInit);
        s_mushroomInitDispatch?.Activate();
    }

    private static void RestoreHealthDispatch()
    {
        s_initLifeDispatch?.Restore();
        s_mobInitDispatch?.Restore();
        s_mobSkillsDispatch?.Restore();
        s_mushroomInitDispatch?.Restore();
    }

    private static void DispatchInitLife(object self, double life, object? maxLife)
    {
        var dispatch = s_initLifeDispatch!;
        if (!dispatch.IsSoleHandler)
        {
            dispatch.Fallback(self, life, maxLife);
            return;
        }
        dispatch.Original(self, life, maxLife);
        OnMobLifeInitialized(self);
    }

    internal static void AfterMobInitLife(Hook_Mob.orig_initLife orig, Mob self, double life, int? maxLife)
    {
        orig(self, life, maxLife);
        OnMobLifeInitialized(self);
    }

    private static void OnMobLifeInitialized(object self)
    {
        if (!Gate.Tripped && NeedsHealthHooks(Session.Run, host: true) && CheckHook())
        {
            try
            {
                if (s_hostMobSync) ScaleHealth(AsProxy<Mob>(self), nativeReset: true);
                else if (HealthStates.Count != 0 && OwnsHealth() && AsProxy<Mob>(self) is { } mob &&
                    s_nativeLifeWriter != mob.HashlinkPointer)
                    HealthStates.Remove(mob.HashlinkPointer);
            }
            catch (Exception ex) { Gate.Fail(ex); }
        }
    }

    private static void DispatchMobInit(object self)
    {
        var dispatch = s_mobInitDispatch!;
        if (!dispatch.IsSoleHandler)
        {
            dispatch.Fallback(self);
            return;
        }
        dispatch.Original(self);
        OnMobInitialized(self);
    }

    private static void AfterMobInit(Hook_Mob.orig_init orig, Mob self)
    {
        orig(self);
        OnMobInitialized(self);
    }

    private static void OnMobInitialized(object self)
    {
        if (HostHealthEnabled() && CheckHook())
        {
            try { ScaleHealth(AsProxy<Mob>(self)); }
            catch (Exception ex) { Gate.Fail(ex); }
        }
    }

    private static void AfterEntityUnserialize(Hook_Entity.orig_unserialize orig, Entity self, Serializer reader)
    {
        orig(self, reader);
        if (self is not Mob || !OwnsHealth() || !CheckHook())
            return;
        try
        {
            // Entity loads before Mob.type. Until the complete world proves the base,
            // keep effective HP (also for pre-P14 worlds) instead of guessing a factor.
            int maximum = self.maxLife;
            if (maximum > 1)
                HealthStates[self.HashlinkPointer] = new(self.__uid, new(0, maximum, 0), true);
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private static void AroundGardenerInitGfx(Hook_GardenerBoss.orig_initGfx orig, GardenerBoss self)
    {
        using var writer = BeginLifeWriter(self, preserveSaved: true);
        orig(self);
    }

    private static void AroundBossRushRegister(Hook_BossRushMode.orig_registerBoss orig, BossRushMode self,
        virtual_applyBossRushModifier_isAlive_type_ boss)
    {
        // The native virtual argument is a view of the actual boss or miniboss (f@5089).
        Mob? owner = null;
        try
        {
            if (HostHealthEnabled())
                owner = AsProxy<Mob>((boss?.HashlinkObj as HashlinkVirtual)?.GetValue());
        }
        catch (Exception ex) { Gate.Fail(ex); }
        using var writer = BeginLifeWriter(owner);
        orig(self, boss);
    }

    private static void AroundVacuumUpgrade(Hook_U28_VacuumCleaner.orig_upgrade orig, U28_VacuumCleaner self,
        int amount, Ref<int> level, Ref<double> multiplier, Ref<bool> endEvolve)
    {
        using var writer = BeginLifeWriter(self);
        orig(self, amount, level, multiplier, endEvolve);
    }

    private static void AroundMobRevive(Hook_Mob.orig_onTemporaryDeathRevive orig, Mob self, double ratio)
    {
        using var writer = BeginLifeWriter(self);
        orig(self, ratio);
    }

    private static void AroundInfectionSpawn(Hook_MobBecomesElite.orig_onCompleteSpawnElite orig, MobBecomesElite self)
    {
        if (s_spawningElite || !HostHealthEnabled() || !CheckHook())
        {
            orig(self);
            return;
        }

        var spawned = s_infectionSpawns ??= new List<Mob>(2);
        s_spawningElite = true;
        try { orig(self); }
        finally
        {
            s_spawningElite = false;
            foreach (var mob in spawned)
                ScaleHealth(mob, nativeReset: true);
            spawned.Clear();
        }
    }

    private static Mob AroundCreateSidekick(Hook__Mob.orig_createSideKick orig, Hero owner, dc.String type,
        int x, int y, int tier)
    {
        bool previous = s_creatingSidekick;
        s_creatingSidekick = true;
        try { return orig(owner, type, x, y, tier); }
        finally { s_creatingSidekick = previous; }
    }

    private static void AfterScreamerInitSkills(Hook_Screamer.orig_initSkills orig, Screamer self)
    {
        orig(self);
        if (!HostHealthEnabled() || !CheckHook())
            return;
        try
        {
            // The scream's anonymous native charge-complete callback (f@28710) reads maxLife.
            var skill = self.getOldSkill(s_screamSkill ??= "scream".AsHaxeString());
            if (skill?.dynOnChargeComplete is { } callback)
                skill.dynOnChargeComplete = new RelativeLifeCallback(self, callback).Invoke;
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private static void DispatchMobSkills(object self)
    {
        var dispatch = s_mobSkillsDispatch!;
        if (!dispatch.IsSoleHandler)
        {
            dispatch.Fallback(self);
            return;
        }
        dispatch.Original(self);
        OnMobSkillsInitialized(self);
    }

    private static void AfterMobInitSkills(Hook_Mob.orig_initSkills orig, Mob self)
    {
        orig(self);
        OnMobSkillsInitialized(self);
    }

    private static void OnMobSkillsInitialized(object self)
    {
        if (!HostHealthEnabled() || !CheckHook())
            return;
        try
        {
            if (AsProxy<Mob>(self) is { elite: true } mob && mob.eliteSkillId?.ToString() == "clone" &&
                mob.eSpecialAtkUpdate is { } callback && callback.Target is not RelativeLifeCallback)
                mob.eSpecialAtkUpdate = new RelativeLifeCallback(mob, callback).Split;
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private sealed class RelativeLifeCallback(Mob owner, HlAction original)
    {
        internal void Invoke()
        {
            using var writer = BeginLifeWriter(owner);
            original();
        }

        internal void Split()
        {
            // f@21342 returns before touching HP until it finds a living target. Once
            // active, it sets the native one-use cooldown and initializes both clones.
            if (owner.aTarget is not { life: > 0, destroyed: false })
            {
                original();
                return;
            }
            using (BeginLifeWriter(owner))
                original();
            owner.eSpecialAtkUpdate = original;
        }
    }

    private readonly record struct Health(int Max, int Life, int Previous)
    {
        internal static Health Read(Entity entity) => new(entity.maxLife, entity.life, entity.oldLife);

        internal Health AtMaximum(int maximum)
        {
            var life = CoopDifficultyRules.ScaleLife(maximum, Max, Life, 1.0).Life;
            var previous = CoopDifficultyRules.ScaleLife(maximum, Max, Previous, 1.0).Life;
            return new(maximum, Life > 0 ? Math.Max(1, life) : life, Previous > 0 ? Math.Max(1, previous) : previous);
        }

        internal void Write(Entity entity, bool refreshBar)
        {
            entity.maxLife = Max;
            entity.life = Life;
            entity.oldLife = Previous;
            if (refreshBar)
                entity.lifeBar?.init(Max, null);
        }
    }

    private static NativeLifeWriter BeginLifeWriter(Mob? mob, bool preserveSaved = false)
    {
        if (mob == null || !(preserveSaved ? OwnsHealth() : HostHealthEnabled()) ||
            !CheckHook() || s_nativeLifeWriter == mob.HashlinkPointer)
            return default;
        try
        {
            var before = Health.Read(mob);
            bool tracked = TryGetLife(mob, out var saved) && before.Max == saved.Scale.AppliedMax;
            bool keepSaved = tracked && preserveSaved && saved.Restored;
            if (!s_hostMobSync && !keepSaved) return default;
            var vanilla = tracked && !keepSaved && saved.Scale.BaseMax > 1 ? before.AtMaximum(saved.Scale.BaseMax) : before;
            if (vanilla != before)
                vanilla.Write(mob, refreshBar: false);
            var scope = new NativeLifeWriter(mob, s_nativeLifeWriter, before, vanilla, tracked, keepSaved);
            s_nativeLifeWriter = mob.HashlinkPointer;
            return scope;
        }
        catch (Exception ex)
        {
            Gate.Fail(ex);
            return default;
        }
    }

    private readonly ref struct NativeLifeWriter(Mob mob, nint previous, Health before,
        Health vanilla, bool tracked, bool keepSaved)
    {
        public void Dispose()
        {
            if (mob == null)
                return;
            s_nativeLifeWriter = previous;
            try
            {
                var written = Health.Read(mob);
                if (!keepSaved && tracked && TryGetLife(mob, out var saved) && saved.Scale.BaseMax == 0)
                {
                    // Relative writers on an unmarked save already operated in effective units.
                    HealthStates[mob.HashlinkPointer] = new(mob.__uid, new(0, written.Max, 0), true);
                    return;
                }
                if (keepSaved || (tracked && written == vanilla))
                {
                    if (written != before)
                        before.Write(mob, refreshBar: written.Max != before.Max);
                    return;
                }
                ScaleHealth(mob, nativeReset: true);
            }
            catch (Exception ex) { Gate.Fail(ex); }
        }
    }

    internal static void ScaleHealth(Mob? mob, bool nativeReset = false)
    {
        if (!HostHealthEnabled() || mob == null || s_creatingSidekick)
            return;
        try
        {
            // initDone is set by Entity.init, after the native constructor has completed.
            // S_HeroWorm's base constructor temporarily uses teamMob before setting teamHero.
            if (!mob.initDone || mob is S_HeroWorm || s_nativeLifeWriter == mob.HashlinkPointer ||
                !MobsSynchronization.IsMobHostileToPlayers(mob))
                return;
            if (s_spawningElite)
            {
                var spawned = s_infectionSpawns!;
                for (int i = 0; i < spawned.Count; i++)
                    if (spawned[i].HashlinkPointer == mob.HashlinkPointer)
                        return;
                spawned.Add(mob);
                return;
            }
            ApplyHealth(mob, MobFactor(mob), nativeReset);
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private static double MobFactor(Mob mob)
    {
        bool boss = IsBossForHealth(mob);
        return CoopDifficultyRules.Hp(Session.Run, boss);
    }

    private static bool IsBossForHealth(Mob mob)
    {
        // The Eye carries the Giant's health bar, and its end is his. Its name makes it a boss part for everything else.
        if (mob is dc.en.mob.boss.giant.Eye)
            return true;
        // A Servant takes one health pool from the tower chase into her fight. IsBossMob follows her room, and nothing
        // sets her health again when the fight starts.
        if (mob is AmazonBase)
            return true;
        if (mob._level?.boss is { } primary && primary.HashlinkPointer == mob.HashlinkPointer)
            return true;
        if (mob.type is not { } nativeType)
            return BossSyncHelpers.IsBossMob(mob);

        // Classify once per native type ID, retaining that native string for the run.
        // The existing classifier's string normalization belongs on this cache miss.
        var key = (mob.GetType(), nativeType.HashlinkPointer);
        if (!BossTypes.TryGetValue(key, out var verdict))
        {
            verdict = new(nativeType, BossSyncHelpers.IsBossMob(mob));
            BossTypes.Add(key, verdict);
        }
        return verdict.Boss;
    }

    private static bool HostHealthEnabled() => s_hostMobSync && OwnsHealth();

    private static bool OwnsHealth() => !Gate.Tripped && !UseLegacyHp && NeedsHealthHooks(Session.Run, host: true) &&
        LobbySession.NetRef is { IsHost: true, IsAlive: true };

    private static bool TryGetLife(Entity entity, out TrackedLife state) =>
        HealthStates.TryGetValue(entity.HashlinkPointer, out state) && state.Uid == entity.__uid;

    private static void ApplyHealth(Entity entity, double factor, bool nativeReset)
    {
        int maximum = entity.maxLife;
        int life = entity.life;
        TrackedLife saved = default;
        bool tracked = !nativeReset && TryGetLife(entity, out saved);
        if (tracked && saved.Restored && maximum == saved.Scale.AppliedMax)
            return;
        var state = tracked ? saved.Scale : default;
        if (!tracked && factor == 1.0)
            return;
        var originalState = state;
        bool changed = CoopDifficultyRules.TryScaleLife(maximum, life, factor, ref state, out var scaled);
        if (tracked && state == originalState && !changed)
            return;
        if (state.AppliedMax > 1)
            HealthStates[entity.HashlinkPointer] = new(entity.__uid, state, false);
        else if (nativeReset)
            HealthStates.Remove(entity.HashlinkPointer);
        if (changed)
            new Health(scaled.MaxLife, scaled.Life, scaled.Life).Write(entity, refreshBar: scaled.MaxLife != maximum);
    }

    private static T? AsProxy<T>(object? value) where T : class =>
        value as T ?? HaxeProxyHelper.GetProxy<T>(value) as T;

    private static void DispatchMushroomInit(object self)
    {
        var dispatch = s_mushroomInitDispatch!;
        if (!dispatch.IsSoleHandler)
        {
            dispatch.Fallback(self);
            return;
        }
        dispatch.Original(self);
        OnMushroomInitialized(self);
    }

    private static void AfterMushroomInit(Hook_Mushroom.orig_init orig, Mushroom self)
    {
        orig(self);
        OnMushroomInitialized(self);
    }

    private static void OnMushroomInitialized(object self)
    {
        double factor = MushroomFactor();
        if (factor != 1.0 && CheckHook())
        {
            try
            {
                if (AsProxy<Mushroom>(self) is { } mushroom &&
                    MobsSynchronization.IsMobHostileToPlayers(mushroom.gardenerBoss))
                    ApplyHealth(mushroom, factor, nativeReset: true);
            }
            catch (Exception ex) { Gate.Fail(ex); }
        }
    }

    // The guest plays a room alone, and this enemy has no copy on the host's PC that brings its health: the guest's own fight has built
    // it. The caller asks once for each enemy. Without the health hooks, because every other enemy takes the host's maximum.
    internal static void ScaleGuestBirth(Mob mob)
    {
        double factor = MushroomFactor();
        if (factor == 1.0 || !CheckHook())
            return;
        try
        {
            if (mob is not S_HeroWorm && MobsSynchronization.IsMobHostileToPlayers(mob))
                ApplyHealth(mob, factor, nativeReset: false);
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private static double MushroomFactor()
    {
        if (Gate.Tripped || UseLegacyHp || LobbySession.NetRef is not { IsAlive: true } net)
            return 1.0;
        bool enabled = net.IsHost ? s_hostMobSync : net.RemoteDifficultyMobSync;
        return enabled ? CoopDifficultyRules.Hp(Session.Run) : 1.0;
    }

    internal static void ClientMobSyncChanged(NetNode net) =>
        MainThreadPump.EnqueueMainThreadCoalesced("game:difficulty-mushrooms", () =>
        {
            if (ReferenceEquals(LobbySession.NetRef, net))
                RefreshMushroomSync();
        });

    internal static void HostMobSyncChanged(bool enabled)
    {
        if (UseLegacyHp || Session.Run == CoopDifficulty.Unset || LobbySession.NetRef is not { IsHost: true, IsAlive: true } net)
            return;
        s_hostMobSync = enabled;
        net.SendDifficultyMobSync(enabled && !Gate.Tripped);
        if (OwnsHealth() && CheckHook())
        {
            try
            {
                if (dc.pr.Game.Class.ME is { } game)
                    VisitWorldHealth(game, HealthPass.Switch);
            }
            catch (Exception ex) { Gate.Fail(ex); }
        }
        RefreshMushroomSync();
    }

    private static void RefreshMushroomSync()
    {
        if (UseLegacyHp || Gate.Tripped || Session.Run == CoopDifficulty.Unset)
            return;
        try
        {
            double factor = MushroomFactor();
            if (factor != 1.0 && !s_mushroomHookInstalled)
            {
                ReserveHealthStates();
                EnsureHooks(health: false, mushroom: true, damage: false);
            }
            RefreshMushrooms(factor);
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private static void RefreshMushrooms(double factor)
    {
        if (!s_mushroomHookInstalled || Gate.Tripped)
            return;
        var entities = dc.pr.Game.Class.ME?.curLevel?.entities;
        if (entities == null)
            return;
        for (int i = 0; i < entities.length; i++)
            if (entities.getDyn(i) is Mushroom mushroom &&
                MobsSynchronization.IsMobHostileToPlayers(mushroom.gardenerBoss))
                ApplyHealth(mushroom, factor, nativeReset: false);
    }
}
