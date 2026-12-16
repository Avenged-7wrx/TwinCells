// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.tool.atk;
using dc.tool.atk.atkSources;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.PortableCore;
using Hashlink;
using TwinCells.Platform;
using TwinCells.UI;

namespace TwinCells.Difficulty;

internal static partial class CoopDifficultyHooks
{
    internal static readonly CoopDifficultySession Session = new();
    internal static readonly FaultGate Gate = CreateGate();
    private static int s_installedHooks;
    private static bool s_healthHooksInstalled;
    private static bool s_mushroomHookInstalled;
    private static bool s_hostMobSync;
    private static EventInfo? s_damageEvent;
    private static Hook_MobAttackSource.hook_computeReduceMul? s_damageHandler;
    private static CoopDifficultyDispatch<DamageCall>? s_damageDispatch;

    private delegate double DamageCall(object self, object data, object target);

    internal static bool UseLegacyHp => ModuleHost.ActiveSwitches?.DifficultyOff == true;
    internal static void BeginHostRun(NetNode? net, CoopDifficulty level, int mode, string source)
    {
        if (net is not { IsAlive: true, IsHost: true } || Session.Run != CoopDifficulty.Unset)
            return;

        try
        {
            if (mode == 1) TwinCells.Modes.SharedLoot.SharedLootRun.Begin(net);
            bool mobSync = MultiplayerSettingsStorage.EnableMobsSync;
            BeginRun(level, mode, source, host: true, mobSync);
            net.SendDifficultyMobSync(mobSync && !UseLegacyHp && !Gate.Tripped);
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    internal static void BeginClientRun(NetNode? net, RunLaunchDescriptor descriptor)
    {
        if (net is not { IsAlive: true, IsHost: false, PairWorldOpen: true } || Session.Run != CoopDifficulty.Unset)
            return;

        try
        {
            if (descriptor.CoopMode == 1) TwinCells.Modes.SharedLoot.SharedLootRun.Begin(net);
            BeginRun((CoopDifficulty)descriptor.CoopDifficulty, descriptor.CoopMode, "join", host: false, net.RemoteDifficultyMobSync);
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private static void BeginRun(CoopDifficulty level, int mode, string source, bool host, bool mobSync)
    {
        if (!Session.BeginRun(level, mode, source))
            return;

        s_hostMobSync = host && mobSync;
        if (!UseLegacyHp)
        {
            bool health = NeedsHealthHooks(level, host);
            bool mushroom = mobSync && CoopDifficultyRules.Hp(level) != 1.0;
            if (health || mushroom)
                ReserveHealthStates();
            EnsureHooks(health, mushroom, damage: NeedsDamageHook(level));
            if (health && mobSync && !Gate.Tripped)
                MobsSynchronization.ApplyHpMultiplierToTrackedMobs();
            if (!host && mushroom)
                RefreshMushrooms(MushroomFactor());
        }

        LogRun(level, source, host ? "host" : "client", mobSync);
        bool ru = GameLanguage.IsRussian();
        MultiplayerUI.PushSystemMessage(CoopDifficultyRules.Text("diffRun", ru, CoopDifficultyRules.Name(level, ru),
            EffectiveHp(level, mobSync), EffectiveDamage(level)));
    }

    internal static void EndRun(string reason)
    {
        TwinCells.Modes.SharedLoot.SharedLootRun.End(reason);
        Session.EndRun(reason);
        s_hostMobSync = false;
        ClearHealthStates();
        if (s_damageEvent == null)
            return;

        try
        {
            HookHub.Remove(ModuleId.Difficulty, s_damageEvent, s_damageHandler!);
            s_damageDispatch?.Restore();
            s_damageEvent = null;
            s_installedHooks--;
        }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    internal static bool NeedsHealthHooks(CoopDifficulty level, bool host) => host &&
        (CoopDifficultyRules.Hp(level) != 1.0 || CoopDifficultyRules.Hp(level, boss: true) != 1.0);

    internal static bool NeedsDamageHook(CoopDifficulty level) => CoopDifficultyRules.Damage(level) != 1.0;

    private static void EnsureHooks(bool health, bool mushroom, bool damage)
    {
        health &= !s_healthHooksInstalled;
        mushroom &= !s_mushroomHookInstalled;
        damage &= s_damageEvent == null;
        if (Gate.Tripped || !(health || mushroom || damage))
            return;

        try
        {
            s_installedHooks = CoopDifficultyInstall.Install(() =>
            {
                if (health) InstallHealthHooks();
                if (mushroom) InstallMushroomHook();
                if (damage) InstallDamageHook();
            });
        }
        catch
        {
            // Install rolled back the event handlers. Restore their DCCM routes as well.
            RestoreHealthDispatch();
            s_damageDispatch?.Restore();
            s_damageEvent = null;
            throw;
        }
        s_healthHooksInstalled |= health;
        s_mushroomHookInstalled |= mushroom;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InstallDamageHook()
    {
        var ev = HookHub.Event(typeof(Hook_MobAttackSource), nameof(Hook_MobAttackSource.computeReduceMul));
        s_damageHandler ??= AfterComputeReduceMul;
        HookHub.AddEvent(ModuleId.Difficulty, ev, s_damageHandler,
            HookHub.Method(typeof(CoopDifficultyHooks), nameof(ScaleDamage), typeof(double), typeof(object)));
        s_damageEvent = ev;
        // f@21272. The dispatcher marshals both objects and f64 without boxing the return.
        s_damageDispatch = CoopDifficultyDispatch<DamageCall>.Bind(21272, s_damageHandler, DispatchDamage);
        s_damageDispatch?.Activate();
    }

    private static double AfterComputeReduceMul(Hook_MobAttackSource.orig_computeReduceMul orig,
        MobAttackSource self, AttackData data, Entity target) => ScaleDamage(orig(self, data, target), target);

    private static double DispatchDamage(object self, object data, object target)
    {
        var dispatch = s_damageDispatch!;
        return dispatch.IsSoleHandler
            ? ScaleDamage(dispatch.Original(self, data, target), target)
            : dispatch.Fallback(self, data, target);
    }

    private static double ScaleDamage(double result, object target)
    {
        double factor = CoopDifficultyRules.Damage(Session.Run);
        if (factor == 1.0 || Gate.Tripped || target is not IHashlinkPointer pointer || !CheckHook())
            return result;

        try
        {
            var liveHero = dc.pr.Game.Class.ME?.hero;
            var localHero = liveHero ?? ModEntry.me;
            return localHero != null && pointer.HashlinkPointer == localHero.HashlinkPointer ? result * factor : result;
        }
        catch (Exception ex)
        {
            Gate.Fail(ex);
            return result;
        }
    }

    internal static void RefreshClientLifeBar(Mob mob, int maxLife)
    {
        if (UseLegacyHp || Gate.Tripped)
            return;
        try { mob.lifeBar?.init(maxLife, null); }
        catch (Exception ex) { Gate.Fail(ex); }
    }

    private static bool CheckHook()
    {
        if (FaultGate.QaModule != (int)ModuleId.Difficulty)
            return true;
        try
        {
            Gate.Ok();
            return true;
        }
        catch (Exception ex)
        {
            Gate.Fail(ex);
            return false;
        }
    }

    private static FaultGate CreateGate()
    {
        int previous = FaultGate.EnterModule((int)ModuleId.Difficulty);
        try
        {
            return new FaultGate("Difficulty", new FaultPolicy("Difficulty", 1, 1))
            {
                Sink = line => ModEntry.Instance?.Logger.Warning("[Difficulty] {Fault} (factor=1)", line),
            };
        }
        finally { FaultGate.ExitModule(previous); }
    }

    private static double EffectiveHp(CoopDifficulty level, bool mobSync) =>
        mobSync && !UseLegacyHp && !Gate.Tripped ? CoopDifficultyRules.Hp(level) : 1.0;

    private static double EffectiveDamage(CoopDifficulty level) =>
        !UseLegacyHp && !Gate.Tripped ? CoopDifficultyRules.Damage(level) : 1.0;

    private static void LogRun(CoopDifficulty level, string source, string role, bool mobSync)
    {
        if (ModuleHost.ActiveSwitches?.Probe != true)
            return;
        double hp = EffectiveHp(level, mobSync);
        double damage = EffectiveDamage(level);
        ModEntry.Instance?.Logger.Information("{DifficultyRun:l}", string.Create(CultureInfo.InvariantCulture,
            $"[Difficulty] run={level} mode={Session.RunMode} hp={hp} dmg={damage} source={source} role={role} hooks={s_installedHooks}"));
    }
}
