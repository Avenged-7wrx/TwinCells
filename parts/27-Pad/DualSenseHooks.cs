// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using dc;
using dc.cine;
using dc.en;
using dc.libs.heaps;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.hero;
using dc.tool.skill;
using dc.tool.weap;
using dc.ui.hud;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Hook_LevelAudio = dc.level.Hook_LevelAudio;
using dc.hxd.res;
using dc.hxd.snd;

internal static partial class DualSenseHooks
{
    private static int s_shuttingDown, s_processExitRegistered;
    private static DualSenseFeedback? s_feedback;
    private static readonly List<DualSenseOutput> RetiringOutputs = new();
    private static DualSenseFeedback? Active => s_feedback is { Faulted: false } feedback ? feedback : null;

    internal static void Install()
    {
        ModuleHost.SetFrameEnabled(ModuleId.Pad, false);
        if (Environment.GetEnvironmentVariable(DualSenseFeedback.Disable) == "1" || !OperatingSystem.IsWindows())
            return;

        HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Boot), nameof(Hook_Boot.init)), (Hook_Boot.hook_init)AfterBootInit);
        HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Controller), nameof(Hook_Controller.onAnyPadEnabled)), (Hook_Controller.hook_onAnyPadEnabled)AfterPadEnabled);
        HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Controller), nameof(Hook_Controller.onAnyPadDisabled)), (Hook_Controller.hook_onAnyPadDisabled)AroundPadDisabled);
        HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Boot), nameof(Hook_Boot.onExit)), (Hook_Boot.hook_onExit)AroundExit);
        s_feedback = new DualSenseFeedback();
        // Keep this handler registered for the process lifetime.
        if (Interlocked.Exchange(ref s_processExitRegistered, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit += ProcessExit;
    }

    internal const int NativeFeedbackSteps = 157;
    // The feedback frame claims the stock route at this step, after the controller-result observer of step 0.
    internal const int StockHookStep = 1;

    // DCCM event changes are confined to the game thread. Warm their managed installer and patch the
    // two managed life methods here, away from the gameplay frame.
    internal static void PrepareFeedbackHooks(PadFeedback features)
    {
        NativeHookRoutes.Prepare();
        RuntimeHelpers.PrepareMethod(typeof(DualSenseHooks).GetMethod(nameof(InstallFeedbackHooks),
            BindingFlags.Static | BindingFlags.NonPublic)!.MethodHandle);
        if ((features & PadFeedback.Motors) != 0)
        {
            InstallFeedbackHooks(features, NativeFeedbackSteps);
            InstallFeedbackHooks(features, NativeFeedbackSteps + 1);
        }
    }

    internal static bool InstallFeedbackHooks(PadFeedback features, int step)
    {
        switch (step)
        {
            // The selected controller's return must be observable before the stock wrapper claims any call.
            case 0 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.sdl.Hook_GameController), nameof(dc.sdl.Hook_GameController.rumble)), (dc.sdl.Hook_GameController.hook_rumble)AfterNativeRumble);
                break;
            case StockHookStep when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_GamePad), nameof(Hook_GamePad.rumble)), (Hook_GamePad.hook_rumble)FilterStockRumble);
                break;
            case 2 when (features & PadFeedback.Triggers) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Options), nameof(Hook_Options.configController)), (Hook_Options.hook_configController)AfterControllerConfig);
                break;
            case 3 when (features & PadFeedback.Triggers) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_ControllerAccess), nameof(Hook_ControllerAccess.setUseCustomBindings)), (Hook_ControllerAccess.hook_setUseCustomBindings)AfterProfile);
                break;
            case 4 when (features & PadFeedback.Triggers) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_HeroActiveSkillsManager), nameof(Hook_HeroActiveSkillsManager.onActiveSkill)), (Hook_HeroActiveSkillsManager.hook_onActiveSkill)AfterSkillUse);
                break;
            case 5 when (features & PadFeedback.Triggers) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_HeroActiveSkillsManager), nameof(Hook_HeroActiveSkillsManager.onEquippedItemsUpdated)), (Hook_HeroActiveSkillsManager.hook_onEquippedItemsUpdated)AfterEquip);
                break;
            case 6 when (features & PadFeedback.Triggers) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_HeroActiveSkillsManager), nameof(Hook_HeroActiveSkillsManager.onItemTransformDone)), (Hook_HeroActiveSkillsManager.hook_onItemTransformDone)AfterTransform);
                break;
            case 7 when (features & PadFeedback.Triggers) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_HeroActiveSkillsManager), nameof(Hook_HeroActiveSkillsManager.restoreItemCooldowns)), (Hook_HeroActiveSkillsManager.hook_restoreItemCooldowns)AfterCooldownRestore);
                break;
            case 8 when (features & PadFeedback.Triggers) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.hud.Hook_Skill), nameof(dc.ui.hud.Hook_Skill.onCooldownReady)), (dc.ui.hud.Hook_Skill.hook_onCooldownReady)AfterHudCooldown);
                break;
            case 9:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_MiniMap), nameof(Hook_MiniMap.fullscreen)), (Hook_MiniMap.hook_fullscreen)BeforeMap);
                break;
            case 10:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_MiniMap), nameof(Hook_MiniMap.restore)), (Hook_MiniMap.hook_restore)AfterMap);
                break;
            case 11:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Game), nameof(Hook_Game.pause)), (Hook_Game.hook_pause)BeforePause);
                break;
            case 12:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Game), nameof(Hook_Game.loadMainLevel)), (Hook_Game.hook_loadMainLevel)BeforeLevel);
                break;
            case 13:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Game), nameof(Hook_Game.onDispose)), (Hook_Game.hook_onDispose)BeforeGameDispose);
                break;
            case 14 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Mob), nameof(Hook_Mob.beforeTryToPreventDeath)), (Hook_Mob.hook_beforeTryToPreventDeath)BeforeMobDeathCheck);
                break;
            case 15 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Hero), nameof(Hook_Hero.applyAttackResult)), (Hook_Hero.hook_applyAttackResult)AroundHeroHit);
                break;
            case 16 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Hero), nameof(Hook_Hero.damageFeedback)), (Hook_Hero.hook_damageFeedback)AroundHurtFeedback);
                break;
            case 17 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_BaseBow), nameof(Hook_BaseBow.onBowChargeStart)), (Hook_BaseBow.hook_onBowChargeStart)AfterBowStart);
                break;
            case 18 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_BaseBow), nameof(Hook_BaseBow.onExecute)), (Hook_BaseBow.hook_onExecute)AroundBowExecute);
                break;
            case 19 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Bullet), nameof(Hook_Bullet.shootFromWeapon)), (Hook_Bullet.hook_shootFromWeapon)AfterProjectile);
                break;
            case 20 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_BaseBow), nameof(Hook_BaseBow.interrupt)), (Hook_BaseBow.hook_interrupt)AfterBowInterrupt);
                break;
            case 21 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook_OptionsBase), nameof(dc.ui.Hook_OptionsBase.onValidate)), (dc.ui.Hook_OptionsBase.hook_onValidate)AroundOptionsValidate);
                break;
            case 22 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Hero), nameof(Hook_Hero.playStepSound)), (Hook_Hero.hook_playStepSound)AfterRunStep);
                break;
            case 23 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Hero), nameof(Hook_Hero.onLand)), (Hook_Hero.hook_onLand)AroundLanding);
                break;
            case 24 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Hero), nameof(Hook_Hero.onDie)), (Hook_Hero.hook_onDie)BeforeMovementDeath);
                break;
            case 25 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSound == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Manager), nameof(Hook_Manager.fillSoundBuffer)), (Hook_Manager.hook_fillSoundBuffer)AfterFill);
                break;
            case 26 when (features & PadFeedback.Triggers) != 0 && Active?.InstallMarkers == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_LevelAudio), nameof(Hook_LevelAudio.playEvent)), (Hook_LevelAudio.hook_playEvent)AfterSoundRequest);
                break;
            case 27 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSound == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Grenade), nameof(Hook_Grenade.fixedUpdate)), (Hook_Grenade.hook_fixedUpdate)AroundGrenade);
                break;
            case 28 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSoundMarkers == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_LevelAudio), nameof(Hook_LevelAudio.playEventAt)), (Hook_LevelAudio.hook_playEventAt)AfterWorldSound);
                break;
            case 29 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSound == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_LevelAudio), nameof(Hook_LevelAudio.postUpdate)), (Hook_LevelAudio.hook_postUpdate)AroundSoundBatch);
                break;
            case 30 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSound == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_LevelAudio), nameof(Hook_LevelAudio.getSfxChannelGroup)), (Hook_LevelAudio.hook_getSfxChannelGroup)AfterGroup);
                break;
            case 31 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSound == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_LevelAudio), nameof(Hook_LevelAudio.canPlaySfxOn)), (Hook_LevelAudio.hook_canPlaySfxOn)AfterAdmission);
                break;
            case 32 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSound == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_Sound), nameof(Hook_Sound.play)), (Hook_Sound.hook_play)AfterSoundPlay);
                break;
            case 33 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_JumpBeheaded), nameof(dc.tool.mainSkills.Hook_JumpBeheaded.normalJump)), (dc.tool.mainSkills.Hook_JumpBeheaded.hook_normalJump)AroundJump);
                break;
            case 34 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_JumpCastlevania), nameof(dc.tool.mainSkills.Hook_JumpCastlevania.normalJump)), (dc.tool.mainSkills.Hook_JumpCastlevania.hook_normalJump)AroundRichterJump);
                break;
            case 35 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_AirJumpBeheaded), nameof(dc.tool.mainSkills.Hook_AirJumpBeheaded.onStart)), (dc.tool.mainSkills.Hook_AirJumpBeheaded.hook_onStart)AroundAirJump);
                break;
            case 36 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_AirJumpUppercut), nameof(dc.tool.mainSkills.Hook_AirJumpUppercut.onStart)), (dc.tool.mainSkills.Hook_AirJumpUppercut.hook_onStart)AroundUppercut);
                break;
            case 37 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_AirJumpBackflip), nameof(dc.tool.mainSkills.Hook_AirJumpBackflip.onStart)), (dc.tool.mainSkills.Hook_AirJumpBackflip.hook_onStart)AroundBackflip);
                break;
            case 38 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_DodgeRoll), nameof(dc.tool.mainSkills.Hook_DodgeRoll.onStart)), (dc.tool.mainSkills.Hook_DodgeRoll.hook_onStart)AroundRoll);
                break;
            case 39 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.commonCliffGrabEffect)), (dc.en.Hook_Hero.hook_commonCliffGrabEffect)AfterGrabContact);
                break;
            case 40 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_Door), nameof(dc.en.inter.Hook_Door.onActivate)), (dc.en.inter.Hook_Door.hook_onActivate)AroundDoorOpen);
                break;
            case 41 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_Door), nameof(dc.en.inter.Hook_Door.openWithAKick)), (dc.en.inter.Hook_Door.hook_openWithAKick)AroundDoorKick);
                break;
            case 42 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.applyAttackResult)), (dc.Hook_Entity.hook_applyAttackResult)AroundDoorAttack);
                break;
            case 43 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.Hook_Entity), nameof(dc.Hook_Entity.kill)), (dc.Hook_Entity.hook_kill)AroundDoorKill);
                break;
            case 44 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_Door), nameof(dc.en.inter.Hook_Door.onDamage)), (dc.en.inter.Hook_Door.hook_onDamage)AroundDoorDamage);
                break;
            case 45 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_Door), nameof(dc.en.inter.Hook_Door.onDie)), (dc.en.inter.Hook_Door.hook_onDie)AroundDoorDeath);
                break;
            case 46 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSound == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.hxd.res.Hook_Loader), nameof(dc.hxd.res.Hook_Loader.loadCache)), (dc.hxd.res.Hook_Loader.hook_loadCache)AfterDoorResource);
                break;
            case 47 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.elevator.Hook_SimpleElevator), nameof(dc.en.inter.elevator.Hook_SimpleElevator.onActivate)), (dc.en.inter.elevator.Hook_SimpleElevator.hook_onActivate)AroundSimpleLift);
                break;
            case 48 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.elevator.Hook_MultiFloorElevator), nameof(dc.en.inter.elevator.Hook_MultiFloorElevator.onActivate)), (dc.en.inter.elevator.Hook_MultiFloorElevator.hook_onActivate)AroundMultiLift);
                break;
            case 49 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.elevator.Hook_PurpleElevator), nameof(dc.en.inter.elevator.Hook_PurpleElevator.onActivate)), (dc.en.inter.elevator.Hook_PurpleElevator.hook_onActivate)AroundPurpleLift);
                break;
            case 50 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_Elevator), nameof(dc.en.inter.Hook_Elevator.fixedUpdate)), (dc.en.inter.Hook_Elevator.hook_fixedUpdate)AroundLiftTick);
                DeadCellsMultiplayerMod.Interaction.InteractionSync.LocalLiftRequested = ClientLiftRequest;
                DeadCellsMultiplayerMod.Interaction.InteractionSync.LocalLiftCancelled = ClientLiftCancel;
                break;
            case 51 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_Elevator), nameof(dc.en.inter.Hook_Elevator.onArrival)), (dc.en.inter.Hook_Elevator.hook_onArrival)AroundLiftArrival);
                break;
            case 52 when (features & PadFeedback.Triggers) != 0 && Active?.InstallSound == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.level.Hook_LevelAudio), nameof(dc.level.Hook_LevelAudio.playEventOn)), (dc.level.Hook_LevelAudio.hook_playEventOn)AfterLiftSound);
                break;
            case 53 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_Teleport), nameof(dc.en.inter.Hook_Teleport.startTeleport)), (dc.en.inter.Hook_Teleport.hook_startTeleport)AroundTeleport);
                break;
            case 54 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_TreasureChest), nameof(dc.en.inter.Hook_TreasureChest.open)), (dc.en.inter.Hook_TreasureChest.hook_open)AroundChest);
                break;
            case 55 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.loot.Hook_Gem), nameof(dc.en.loot.Hook_Gem.pickUp)), (dc.en.loot.Hook_Gem.hook_pickUp)AroundGem);
                TwinCells.Modes.SharedLoot.LootGateway.Observer = Active;
                if (Active is { ObservePartners: true } feedback) ObserveParty(feedback);
                break;
            case 56 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.applyItemPickEffect)), (dc.en.Hook_Hero.hook_applyItemPickEffect)AroundItemEffect);
                break;
            case 57 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.onAfterPickItem)), (dc.en.Hook_Hero.hook_onAfterPickItem)AfterItemPickup);
                break;
            case 58 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_UpgradeShrine), nameof(dc.en.inter.Hook_UpgradeShrine.onActivate)), (dc.en.inter.Hook_UpgradeShrine.hook_onActivate)AroundScroll);
                break;
            case 59 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.atk.Hook_AttackData), nameof(dc.tool.atk.Hook_AttackData.init)), (dc.tool.atk.Hook_AttackData.hook_init)AfterAttackInit);
                break;
            case 60 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.onPerfectParry)), (dc.en.Hook_Hero.hook_onPerfectParry)AfterParry);
                break;
            case 61 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.Hook_BaseShield), nameof(dc.tool.weap.Hook_BaseShield.onShieldCounterSuccessful)), (dc.tool.weap.Hook_BaseShield.hook_onShieldCounterSuccessful)AfterShieldCounter);
                break;
            case 62 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.mob.boss.Hook_KingsHand), nameof(dc.en.mob.boss.Hook_KingsHand.stompHit)), (dc.en.mob.boss.Hook_KingsHand.hook_stompHit)AroundStomp);
                break;
            case 63 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.loot.Hook_GoldOre), nameof(dc.en.loot.Hook_GoldOre.pickUp)), (dc.en.loot.Hook_GoldOre.hook_pickUp)AroundGold);
                break;
            case 64 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.loot.Hook_GenericCell), nameof(dc.en.loot.Hook_GenericCell.pickUp)), (dc.en.loot.Hook_GenericCell.hook_pickUp)AroundCell);
                break;
            case 65 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_HealFlask), nameof(dc.tool.mainSkills.Hook_HealFlask.onStart)), (dc.tool.mainSkills.Hook_HealFlask.hook_onStart)AfterFlaskStart);
                break;
            case 66 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_HealFlask), nameof(dc.tool.mainSkills.Hook_HealFlask.onCancel)), (dc.tool.mainSkills.Hook_HealFlask.hook_onCancel)BeforeFlaskCancel);
                break;
            case 67 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_HealFlask), nameof(dc.tool.mainSkills.Hook_HealFlask.onEnd)), (dc.tool.mainSkills.Hook_HealFlask.hook_onEnd)AroundFlaskEnd);
                break;
            case 68 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_CollectorFlask), nameof(dc.tool.mainSkills.Hook_CollectorFlask.onStart)), (dc.tool.mainSkills.Hook_CollectorFlask.hook_onStart)AfterCollectorStart);
                break;
            case 69 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_CollectorFlask), nameof(dc.tool.mainSkills.Hook_CollectorFlask.onCancel)), (dc.tool.mainSkills.Hook_CollectorFlask.hook_onCancel)BeforeCollectorCancel);
                break;
            case 70 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_CollectorFlask), nameof(dc.tool.mainSkills.Hook_CollectorFlask.onEnd)), (dc.tool.mainSkills.Hook_CollectorFlask.hook_onEnd)AroundCollectorEnd);
                break;
            case 71 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.pow.Hook__Heal), nameof(dc.pow.Hook__Heal.__constructor__)), (dc.pow.Hook__Heal.hook___constructor__)AfterHealCreated);
                break;
            case 72 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.pow.Hook_Heal), nameof(dc.pow.Hook_Heal.onEnd)), (dc.pow.Hook_Heal.hook_onEnd)BeforeHealEnd);
                break;
            case 73 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.postUpdate)), (dc.en.Hook_Hero.hook_postUpdate)AfterLocalSample);
                break;
            case 74 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.onFatalFallStart)), (dc.en.Hook_Hero.hook_onFatalFallStart)BeforeFatalFall);
                break;
            case 75 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.onTeleportation)), (dc.en.Hook_Hero.hook_onTeleportation)BeforeRelocation);
                break;
            case 76 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_DiveAttack), nameof(dc.tool.mainSkills.Hook_DiveAttack.onStart)), (dc.tool.mainSkills.Hook_DiveAttack.hook_onStart)AfterDiveStart);
                break;
            case 77 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_DiveAttack), nameof(dc.tool.mainSkills.Hook_DiveAttack.onOwnerLand)), (dc.tool.mainSkills.Hook_DiveAttack.hook_onOwnerLand)AroundDiveImpact);
                break;
            case 78 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_DiveAttack), nameof(dc.tool.mainSkills.Hook_DiveAttack.onEnd)), (dc.tool.mainSkills.Hook_DiveAttack.hook_onEnd)BeforeDiveEnd);
                break;
            case 79 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.mainSkills.Hook_DiveAttack), nameof(dc.tool.mainSkills.Hook_DiveAttack.onCancel)), (dc.tool.mainSkills.Hook_DiveAttack.hook_onCancel)BeforeDiveCancel);
                break;
            case 80 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.playClimbSfx)), (dc.en.Hook_Hero.hook_playClimbSfx)AroundHandContact);
                break;
            case 81 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.stopClimbing)), (dc.en.Hook_Hero.hook_stopClimbing)AfterHandStop);
                break;
            case 82 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.breakBreakableGround)), (dc.en.Hook_Hero.hook_breakBreakableGround)AroundFloor);
                break;
            case 83 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_BreakableGround), nameof(dc.en.inter.Hook_BreakableGround.onDie)), (dc.en.inter.Hook_BreakableGround.hook_onDie)AfterFloorDeath);
                break;
            case 84 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_VineLadder), nameof(dc.en.inter.Hook_VineLadder.onActivate)), (dc.en.inter.Hook_VineLadder.hook_onActivate)AroundVineUse);
                break;
            case 85 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_VineLadder), nameof(dc.en.inter.Hook_VineLadder.activate)), (dc.en.inter.Hook_VineLadder.hook_activate)AroundVineGrowth);
                break;
            case 86 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.onAffectChange)), (dc.en.Hook_Hero.hook_onAffectChange)AfterAffect);
                break;
            case 87 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.curse)), (dc.en.Hook_Hero.hook_curse)AroundCurse);
                break;
            case 88 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.reduceCurse)), (dc.en.Hook_Hero.hook_reduceCurse)AroundReduction);
                break;
            case 89 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.endCurse)), (dc.en.Hook_Hero.hook_endCurse)AfterCurseEnd);
                break;
            case 90 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Mob), nameof(dc.en.Hook_Mob.onDie)), (dc.en.Hook_Mob.hook_onDie)AroundMobDeath);
                break;
            case 91 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.atk.Hook__AttackUtils), nameof(dc.tool.atk.Hook__AttackUtils.createFromDot)), (dc.tool.atk.Hook__AttackUtils.hook_createFromDot)AfterDot);
                break;
            case 92 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.mob.Hook_BackShield), nameof(dc.en.mob.Hook_BackShield.applyAttackResult)), (dc.en.mob.Hook_BackShield.hook_applyAttackResult)AroundBackGuard);
                break;
            case 93 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.mob.Hook_Earthquaker), nameof(dc.en.mob.Hook_Earthquaker.applyAttackResult)), (dc.en.mob.Hook_Earthquaker.hook_applyAttackResult)AroundEarthGuard);
                break;
            case 94 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.Hook_BaseShield), nameof(dc.tool.weap.Hook_BaseShield.onOwnerAttackResultReceived)), (dc.tool.weap.Hook_BaseShield.hook_onOwnerAttackResultReceived)AroundShieldResult);
                break;
            case 95 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.Hook_BaseShield), nameof(dc.tool.weap.Hook_BaseShield.onShieldBlock)), (dc.tool.weap.Hook_BaseShield.hook_onShieldBlock)AfterShieldBlock);
                break;
            case 96 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Mob), nameof(dc.en.Hook_Mob.applyAttackResult)), (dc.en.Hook_Mob.hook_applyAttackResult)AroundTerminal);
                break;
            case 97 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.onMobDeath)), (dc.en.Hook_Hero.hook_onMobDeath)AfterDeathNotice);
                break;
            case 98 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.Hook_FlameThrower), nameof(dc.tool.weap.Hook_FlameThrower.tick)), (dc.tool.weap.Hook_FlameThrower.hook_tick)AfterFlameTick);
                break;
            case 99 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.Hook_Lightning), nameof(dc.tool.weap.Hook_Lightning.tick)), (dc.tool.weap.Hook_Lightning.hook_tick)AfterLightningTick);
                break;
            case 100 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.Hook_WiggleWhip), nameof(dc.tool.weap.Hook_WiggleWhip.tick)), (dc.tool.weap.Hook_WiggleWhip.hook_tick)AfterChainTick);
                break;
            case 101 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.Hook_Weapon), nameof(dc.tool.Hook_Weapon.playReleaseSfx)), (dc.tool.Hook_Weapon.hook_playReleaseSfx)AfterReleaseSfx);
                break;
            case 102 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.skill.Hook_OldSkill), nameof(dc.tool.skill.Hook_OldSkill.playReleaseSfx)), (dc.tool.skill.Hook_OldSkill.hook_playReleaseSfx)AfterSkillReleaseSfx);
                break;
            case 103 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.sh.Hook_ThunderShield), nameof(dc.tool.weap.sh.Hook_ThunderShield.onShieldHolding)), (dc.tool.weap.sh.Hook_ThunderShield.hook_onShieldHolding)AroundElectricalHold);
                break;
            case 104 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.sh.Hook_ThunderShield), nameof(dc.tool.weap.sh.Hook_ThunderShield.onShieldReleased)), (dc.tool.weap.sh.Hook_ThunderShield.hook_onShieldReleased)AfterElectricalHold);
                break;
            case 105 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.weap.Hook_LightningWhip), nameof(dc.tool.weap.Hook_LightningWhip.onExecute)), (dc.tool.weap.Hook_LightningWhip.hook_onExecute)AroundWhipSwing);
                break;
            case 106 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.skill.Hook_OldSkill), nameof(dc.tool.skill.Hook_OldSkill.prepare)), (dc.tool.skill.Hook_OldSkill.hook_prepare)AfterChargePrepare);
                break;
            case 107 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.skill.Hook_OldSkill), nameof(dc.tool.skill.Hook_OldSkill.execute)), (dc.tool.skill.Hook_OldSkill.hook_execute)BeforeChargeExecute);
                break;
            case 108 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.skill.Hook_OldSkill), nameof(dc.tool.skill.Hook_OldSkill.resetCharge)), (dc.tool.skill.Hook_OldSkill.hook_resetCharge)AfterChargeReset);
                break;
            case 109 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.skill.Hook_OldSkill), nameof(dc.tool.skill.Hook_OldSkill.onDispose)), (dc.tool.skill.Hook_OldSkill.hook_onDispose)BeforeChargeDispose);
                break;
            case 110 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.Hook_Weapon), nameof(dc.tool.Hook_Weapon.interrupt)), (dc.tool.Hook_Weapon.hook_interrupt)AfterWeaponInterrupt);
                break;
            case 111 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.mob.Hook_Boss), nameof(dc.en.mob.Hook_Boss.setReady)), (dc.en.mob.Hook_Boss.hook_setReady)AroundBossReady);
                break;
            case 112 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.mob.Hook_Boss), nameof(dc.en.mob.Hook_Boss.bossLevelUp)), (dc.en.mob.Hook_Boss.hook_bossLevelUp)AroundBossLevel);
                break;
            case 113 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.mob.Hook_Boss), nameof(dc.en.mob.Hook_Boss.onDie)), (dc.en.mob.Hook_Boss.hook_onDie)AfterBossDeath);
                break;
            case 114 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_AmazonManager), nameof(dc.en.Hook_AmazonManager.onBossFightCinematicStarted)), (dc.en.Hook_AmazonManager.hook_onBossFightCinematicStarted)AfterLighthouseStart);
                break;
            case 115 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_AmazonManager), nameof(dc.en.Hook_AmazonManager.activateDeactivateAmazonsBossRoom)), (dc.en.Hook_AmazonManager.hook_activateDeactivateAmazonsBossRoom)AfterLighthouseActivation);
                break;
            case 116 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_AmazonManager), nameof(dc.en.Hook_AmazonManager.onAmazonDeath)), (dc.en.Hook_AmazonManager.hook_onAmazonDeath)AroundLighthouseDeath);
                break;
            case 117 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_AmazonManager), nameof(dc.en.Hook_AmazonManager.resetBossFightData)), (dc.en.Hook_AmazonManager.hook_resetBossFightData)AfterLighthouseReset);
                break;
            case 118 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.ltrap.Hook_Spikes), nameof(dc.en.ltrap.Hook_Spikes.goOut)), (dc.en.ltrap.Hook_Spikes.hook_goOut)AroundSpikes);
                break;
            case 119 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.ltrap.Hook_Shooter), nameof(dc.en.ltrap.Hook_Shooter.trigger)), (dc.en.ltrap.Hook_Shooter.hook_trigger)AroundTrapShot);
                break;
            case 120 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.ltrap.Hook_RotatingAxes), nameof(dc.en.ltrap.Hook_RotatingAxes.fixedUpdate)), (dc.en.ltrap.Hook_RotatingAxes.hook_fixedUpdate)AfterAxes);
                break;
            case 121 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.ltrap.Hook_RotatingBall), nameof(dc.en.ltrap.Hook_RotatingBall.fixedUpdate)), (dc.en.ltrap.Hook_RotatingBall.hook_fixedUpdate)AfterBall);
                break;
            case 122 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.ltrap.Hook_Spikes), nameof(dc.en.ltrap.Hook_Spikes.fixedUpdate)), (dc.en.ltrap.Hook_Spikes.hook_fixedUpdate)AfterFixedSpikes);
                break;
            case 123 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.level.disp.Hook_Cliff), nameof(dc.level.disp.Hook_Cliff.thunder)), (dc.level.disp.Hook_Cliff.hook_thunder)AroundWeather);
                break;
            case 124 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.level.disp.Hook_DookuArena), nameof(dc.level.disp.Hook_DookuArena.thunderSoundDelay)), (dc.level.disp.Hook_DookuArena.hook_thunderSoundDelay)AroundArena);
                break;
            case 125 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.gr.Hook_HolyRain), nameof(dc.en.gr.Hook_HolyRain.init)), (dc.en.gr.Hook_HolyRain.hook_init)AroundRain);
                break;
            case 126 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_BigBell), nameof(dc.en.inter.Hook_BigBell.ring)), (dc.en.inter.Hook_BigBell.hook_ring)AroundBigBell);
                break;
            case 127 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.cine.Hook_GotoClockTower), nameof(dc.cine.Hook_GotoClockTower.update)), (dc.cine.Hook_GotoClockTower.hook_update)AroundClock);
                break;
            case 128 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.elevator.Hook_MultiFloorElevator), nameof(dc.en.inter.elevator.Hook_MultiFloorElevator.onArrival)), (dc.en.inter.elevator.Hook_MultiFloorElevator.hook_onArrival)AroundBank);
                break;
            case 129 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.npc.Hook_CollectorPanelNpc), nameof(dc.en.inter.npc.Hook_CollectorPanelNpc.onActivate)), (dc.en.inter.npc.Hook_CollectorPanelNpc.hook_onActivate)BeforeCollector);
                break;
            case 130 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.npc.Hook_Blacksmith), nameof(dc.en.inter.npc.Hook_Blacksmith.onActivate)), (dc.en.inter.npc.Hook_Blacksmith.hook_onActivate)BeforeSmith);
                break;
            case 131 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.npc.Hook_SmallBlacksmith), nameof(dc.en.inter.npc.Hook_SmallBlacksmith.onActivate)), (dc.en.inter.npc.Hook_SmallBlacksmith.hook_onActivate)BeforeSmallSmith);
                break;
            case 132 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.npc.Hook_Blacksmith), nameof(dc.en.inter.npc.Hook_Blacksmith.openUI)), (dc.en.inter.npc.Hook_Blacksmith.hook_openUI)OpenForge);
                break;
            case 133 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.npc.Hook_SmallBlacksmith), nameof(dc.en.inter.npc.Hook_SmallBlacksmith.openUI)), (dc.en.inter.npc.Hook_SmallBlacksmith.hook_openUI)OpenSmith);
                break;
            case 134 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook__CollectorPanel), nameof(dc.ui.Hook__CollectorPanel.__constructor__)), (dc.ui.Hook__CollectorPanel.hook___constructor__)BindCollector);
                break;
            case 135 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook__ForgeLegendary), nameof(dc.ui.Hook__ForgeLegendary.__constructor__)), (dc.ui.Hook__ForgeLegendary.hook___constructor__)BindLegendary);
                break;
            case 136 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook__ForgeUnderground), nameof(dc.ui.Hook__ForgeUnderground.__constructor__)), (dc.ui.Hook__ForgeUnderground.hook___constructor__)BindSmith);
                break;
            case 137 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook_CollectorPanel), nameof(dc.ui.Hook_CollectorPanel.onDispose)), (dc.ui.Hook_CollectorPanel.hook_onDispose)CloseCollector);
                break;
            case 138 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook_ForgeLegendary), nameof(dc.ui.Hook_ForgeLegendary.onDispose)), (dc.ui.Hook_ForgeLegendary.hook_onDispose)CloseLegendary);
                break;
            case 139 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook_ForgeUnderground), nameof(dc.ui.Hook_ForgeUnderground.onDispose)), (dc.ui.Hook_ForgeUnderground.hook_onDispose)CloseSmith);
                break;
            case 140 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook_CollectorPanel), nameof(dc.ui.Hook_CollectorPanel.tryInvest)), (dc.ui.Hook_CollectorPanel.hook_tryInvest)Invest);
                break;
            case 141 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook_ForgeLegendary), nameof(dc.ui.Hook_ForgeLegendary.onTryToInvest)), (dc.ui.Hook_ForgeLegendary.hook_onTryToInvest)Forge);
                break;
            case 142 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.Hook_ItemMetaManager), nameof(dc.tool.Hook_ItemMetaManager.f_getIngameLootRatio)), (dc.tool.Hook_ItemMetaManager.hook_f_getIngameLootRatio)AfterRatio);
                break;
            case 143 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.ui.Hook_ForgeUnderground), nameof(dc.ui.Hook_ForgeUnderground.reforge)), (dc.ui.Hook_ForgeUnderground.hook_reforge)Reforge);
                break;
            case 144 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.Hook_InventItem), nameof(dc.tool.Hook_InventItem.addAffix)), (dc.tool.Hook_InventItem.hook_addAffix)AfterQuality);
                break;
            case 145 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Hero), nameof(dc.en.Hook_Hero.onEquipedItemsChange)), (dc.en.Hook_Hero.hook_onEquipedItemsChange)AfterEquipment);
                break;
            case 146 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.inter.Hook_ShopBooth), nameof(dc.en.inter.Hook_ShopBooth.buy)), (dc.en.inter.Hook_ShopBooth.hook_buy)Purchase);
                break;
            case 147 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.pr.Hook_Level), nameof(dc.pr.Hook_Level.attachSpecialEquipments)), (dc.pr.Hook_Level.hook_attachSpecialEquipments)AroundStartLevel);
                break;
            case 148 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_UsableBody), nameof(dc.en.Hook_UsableBody.onActivateHomunculus)), (dc.en.Hook_UsableBody.hook_onActivateHomunculus)AroundBody);
                break;
            case 149 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.cine.Hook__HomunculusAnal), nameof(dc.cine.Hook__HomunculusAnal.__constructor__)), (dc.cine.Hook__HomunculusAnal.hook___constructor__)AfterIntro);
                break;
            case 150 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.cine.Hook_HomunculusAnal), nameof(dc.cine.Hook_HomunculusAnal.update)), (dc.cine.Hook_HomunculusAnal.hook_update)AroundIntro);
                break;
            case 151 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.cine.Hook_HomunculusAnal), nameof(dc.cine.Hook_HomunculusAnal.spawnHero)), (dc.cine.Hook_HomunculusAnal.hook_spawnHero)AfterSpawn);
                break;
            case 152 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors):
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.cine.Hook_HomunculusAnal), nameof(dc.cine.Hook_HomunculusAnal.onDispose)), (dc.cine.Hook_HomunculusAnal.hook_onDispose)BeforeIntroDispose);
                break;
            case 153 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors) && Active?.Warnings == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.en.Hook_Mob), nameof(dc.en.Hook_Mob.queueAttack)), (dc.en.Hook_Mob.hook_queueAttack)ObserveQueuedAttack);
                break;
            case 154 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors) && Active?.Warnings == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.skill.Hook_OldMobSkill), nameof(dc.tool.skill.Hook_OldMobSkill.prepareOnOwnerTarget)), (dc.tool.skill.Hook_OldMobSkill.hook_prepareOnOwnerTarget)AroundAimedAttack);
                break;
            case 155 when (features & (PadFeedback.Triggers | PadFeedback.Motors)) == (PadFeedback.Triggers | PadFeedback.Motors) && Active?.Warnings == true:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(dc.tool.skill.Hook_OldMobSkill), nameof(dc.tool.skill.Hook_OldMobSkill.prepare)), (dc.tool.skill.Hook_OldMobSkill.hook_prepare)AfterWindup);
                break;
            case 156 when (features & PadFeedback.Motors) != 0:
                HookHub.AddEvent(ModuleId.Pad, HookHub.Event(typeof(Hook_OldSkill), nameof(Hook_OldSkill.interrupt)), (Hook_OldSkill.hook_interrupt)AfterSkillInterrupt);
                break;
            case NativeFeedbackSteps:
            {
                var harmony = new Harmony("TwinCells.DualSense");
                var downed = HookHub.Method(typeof(ModEntry), "EnterLocalFakeDeath", typeof(Hero), typeof(NetNode));
                HookHub.Patch(ModuleId.Pad, harmony, downed, postfix: HookHub.Postfix(typeof(DualSenseHooks), nameof(AfterDowned)));
                break;
            }
            case NativeFeedbackSteps + 1:
            {
                var harmony = new Harmony("TwinCells.DualSense");
                var revived = HookHub.Method(typeof(ModEntry), "ReviveLocalPlayer", typeof(NetNode));
                HookHub.Patch(ModuleId.Pad, harmony, revived, postfix: HookHub.Postfix(typeof(DualSenseHooks), nameof(AfterRevived)));
                break;
            }
            default:
                return false;
        }
        return true;
    }

    internal static void Frame(double dt)
    {
        var feedback = s_feedback;
        if (feedback == null)
            return;
        try { feedback.Frame(); }
        catch (Exception e) { feedback.Fault(e); }
    }

    internal static void Uninstall() => StopFeedback(waitForWorker: true);

    // A triggers-only process can reach CLR shutdown without ever loading
    // the co-op transport. Resolve ModEntry and the typed callbacks only
    // for a subscription which actually observed the partner.
    private static int s_partyObserved;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ObserveParty(DualSenseFeedback feedback)
    {
        Volatile.Write(ref s_partyObserved, 1);
        ModEntry.LocalView = feedback.PartnerView;
        ModEntry.LocalDownEdge = feedback.PartnerEdge;
        ModEntry.LocalCorpse = feedback.PartnerRoom;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForgetParty()
    {
        ModEntry.LocalView = null;
        ModEntry.LocalDownEdge = null;
        ModEntry.LocalCorpse = null;
    }

    internal static void ClearObservers()
    {
        DeadCellsMultiplayerMod.Interaction.InteractionSync.LocalLiftRequested = null;
        DeadCellsMultiplayerMod.Interaction.InteractionSync.LocalLiftCancelled = null;
        TwinCells.Modes.SharedLoot.LootGateway.Observer = null;
        if (Interlocked.Exchange(ref s_partyObserved, 0) != 0) ForgetParty();
    }

    private static void StopFeedback(bool waitForWorker)
    {
        DualSenseExitPump.Stop();
        ClearObservers();
        DualSenseOutput[] pending;
        lock (RetiringOutputs)
        {
            if (Interlocked.Exchange(ref s_feedback, null)?.BeginClose() is { } output)
                RetiringOutputs.Add(output);
            // The native window hook must return while a device call is in flight.
            // Keep the worker reachable for CLR exit or module rollback.
            if (!waitForWorker || RetiringOutputs.Count == 0) return;
            pending = RetiringOutputs.ToArray();
        }
        foreach (var output in pending)
            if (output.WaitForClose())
                lock (RetiringOutputs) RetiringOutputs.Remove(output);
    }

    private static void ProcessExit(object? sender, EventArgs args)
    {
        Volatile.Write(ref s_shuttingDown, 1);
        Uninstall();
    }

    private static void AfterBootInit(Hook_Boot.orig_init orig, Boot self)
    {
        orig(self);
        var feedback = Active;
        if (feedback == null)
            return;
        try { feedback.WatchController(self.controller); }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void AfterPadEnabled(Hook_Controller.orig_onAnyPadEnabled orig, Controller self, GamePad pad)
    {
        orig(self, pad);
        WatchBootController(self);
    }

    private static void AroundPadDisabled(Hook_Controller.orig_onAnyPadDisabled orig, Controller self, GamePad pad)
    {
        var feedback = Active;
        if (feedback != null)
        {
            try
            {
                if (IsBootController(self) && feedback.RemovingSelectedPad(self, pad))
                    feedback.ForgetSelection();
            }
            catch (Exception e) { feedback.Fault(e); }
        }
        orig(self, pad);
        WatchBootController(self);
    }

    private static bool IsBootController(Controller self) => DualSenseFeedback.Same(Boot.Class.ME?.controller, self);

    private static void WatchBootController(Controller controller)
    {
        var feedback = Active;
        if (feedback == null)
            return;
        try
        {
            if (IsBootController(controller))
                feedback.WatchController(controller);
        }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void AfterControllerConfig(Hook_Options.orig_configController orig, Options self, bool? reset)
    {
        orig(self, reset);
        Active?.BindingsChanged();
    }

    private static void AfterProfile(Hook_ControllerAccess.orig_setUseCustomBindings orig, ControllerAccess self, bool custom)
    {
        var feedback = Active;
        bool changed = false;
        if (feedback != null)
        {
            try { changed = self.parent?.useCustomBindings != custom; }
            catch (Exception e) { feedback.Fault(e); }
        }
        orig(self, custom);
        if (changed)
            feedback!.BindingsChanged();
    }

    private static void AfterSkillUse(Hook_HeroActiveSkillsManager.orig_onActiveSkill orig,
        HeroActiveSkillsManager self, int slot, double speed)
    {
        orig(self, slot, speed);
        Active?.MarkSkills(self, false);
    }

    private static void AfterEquip(Hook_HeroActiveSkillsManager.orig_onEquippedItemsUpdated orig,
        HeroActiveSkillsManager self, bool first, bool second)
    {
        orig(self, first, second);
        Active?.MarkSkills(self, true);
    }

    private static void AfterTransform(Hook_HeroActiveSkillsManager.orig_onItemTransformDone orig,
        HeroActiveSkillsManager self, InventItem previous, InventItem item)
    {
        orig(self, previous, item);
        Active?.MarkSkills(self, true);
    }

    private static void AfterCooldownRestore(Hook_HeroActiveSkillsManager.orig_restoreItemCooldowns orig, HeroActiveSkillsManager self)
    {
        orig(self);
        Active?.MarkSkills(self, true);
    }

    private static void AfterHudCooldown(dc.ui.hud.Hook_Skill.orig_onCooldownReady orig, dc.ui.hud.Skill self)
    {
        orig(self);
        var feedback = Active;
        if (feedback == null)
            return;
        try { feedback.MarkHudSkill(self); }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void BeforeMap(Hook_MiniMap.orig_fullscreen orig, MiniMap self)
    {
        Active?.Suspend();
        orig(self);
    }

    private static void AfterMap(Hook_MiniMap.orig_restore orig, MiniMap self)
    {
        orig(self);
        Active?.PollSoon();
    }

    private static void BeforePause(Hook_Game.orig_pause orig, Game self)
    {
        Active?.Suspend();
        orig(self);
    }

    private static void BeforeLevel(Hook_Game.orig_loadMainLevel orig, Game self, LevelTransition transition,
        dc.String level, Ref<bool> unknown, int? seed)
    {
        Active?.SuspendWorld();
        orig(self, transition, level, unknown, seed);
    }

    private static void BeforeGameDispose(Hook_Game.orig_onDispose orig, Game self)
    {
        Active?.EndCoverage();
        Active?.SuspendWorld();
        orig(self);
    }

    internal static bool AroundExit(Hook_Boot.orig_onExit orig, Boot self)
    {
        // A feedback fault can still leave a reset outstanding on the SDL worker.
        var feedback = s_feedback;
        if (feedback != null && !feedback.AllowExit())
            return false;
        DualSenseExitPump.Stop();
        bool accepted = false;
        try
        {
            accepted = orig(self);
            return accepted;
        }
        finally
        {
            if (accepted)
                StopFeedback(waitForWorker: false);
            else
                feedback?.ExitDeclined();
        }
    }

    private static bool CanRetryExit(DualSenseFeedback feedback) =>
        Volatile.Read(ref s_shuttingDown) == 0 && ReferenceEquals(Volatile.Read(ref s_feedback), feedback);

    internal static void RetryExit()
    {
        var feedback = Volatile.Read(ref s_feedback);
        if (feedback == null || !CanRetryExit(feedback))
            return;
        try
        {
            if (!feedback.PollExit())
                return;
            if (!DualSenseExitPump.PostClose(feedback.ExitWindow, () => CanRetryExit(feedback)) && CanRetryExit(feedback))
            {
                feedback.ExitDeclined();
                PadFixLog.Warn("[DualSense] could not post the exit retry. Close again after the triggers release.");
            }
        }
        catch (Exception e)
        {
            DualSenseExitPump.Stop();
            if (CanRetryExit(feedback))
                feedback.ExitDeclined();
            PadFixLog.Warn("[DualSense] exit retry failed: " + e.GetBaseException().GetType().Name);
        }
    }

    private static void BeforeMobDeathCheck(Hook_Mob.orig_beforeTryToPreventDeath orig, Mob self, AttackData attack, double share)
    {
        var feedback = Active;
        if (feedback != null)
        {
            try { feedback.Dealt(attack, self); }
            catch (Exception e) { feedback.Fault(e); }
        }
        orig(self, attack, share);
    }

    private static ContactScope BeginBody(ref ContactScope contact, SoundFamily family)
    {
        var previous = contact;
        var owner = Active?.BodyCandidate;
        contact = new() { Family = family, Owner = owner, Epoch = owner?.Epoch ?? -1 };
        return previous;
    }

    private static ContactScope BeginAir(ref ContactScope contact, dc.tool.mainSkills.AirJump skill)
    {
        var previous = BeginBody(ref contact, SoundFamily.Jump);
        if (contact.Owner != null)
            try { contact.Before = skill.get_airJumps(); }
            catch (Exception e) { Active?.Fault(e); }
        return previous;
    }

    private static void FinishBody(ref ContactScope c, CatalogueCue cue, dc.tool.HeroMainSkill? skill, Hero? hero = null)
    {
        if (c.Owner is not { } owner || Active is not { } feedback ||
            DeadCellsMultiplayerMod.Interaction.InteractionSync.InRemoteHapticAction) return;
        try
        {
            hero ??= skill?.hero;
            if (hero == null) return;
            bool pending = c.Event != null && owner.Route == MotionRoute.Hd && owner.Sound.Enabled && feedback.CurrentSoundLevel(c.Level);
            // The C2 playback callback checks life, option, connection, route, foreground and generation before publishing.
            // Synthesis without a game sound must prove all those conditions here, at the producer.
            if (pending)
            {
                if (!feedback.MovementActor(hero) || owner.Epoch != c.Epoch) return;
            }
            else if (feedback.LocalMovement(hero) != owner) return; // Action checks the epoch at publication.
            float pan = 0;
            switch (cue)
            {
                case CatalogueCue.Jump:
                    if (!(hero.dy < 0)) return;
                    break;
                case CatalogueCue.AirJump:
                    if (((dc.tool.mainSkills.AirJump)skill!).get_airJumps() <= c.Before || !(hero.dy < 0)) return;
                    break;
                case CatalogueCue.Roll:
                    if (!skill!.isActive()) return;
                    pan = .35f * System.Math.Sign(hero.dir);
                    break;
            }
            if (pending) feedback.QueueSound(c.Event!, c.Sound!, owner, null, 0, pan, 1, c.Family, cue, c.Epoch);
            else owner.Action(cue, pan, 1, expectedEpoch: c.Epoch);
        }
        catch (Exception error) { feedback.Fault(error); }
    }

    private static void AroundJump(dc.tool.mainSkills.Hook_JumpBeheaded.orig_normalJump orig, dc.tool.mainSkills.JumpBeheaded skill)
    {
        ref var contact = ref s_contact;
        var previous = BeginBody(ref contact, SoundFamily.Jump);
        try { orig(skill); FinishBody(ref contact, CatalogueCue.Jump, skill); }
        finally { contact = previous; }
    }

    private static void AroundRichterJump(dc.tool.mainSkills.Hook_JumpCastlevania.orig_normalJump orig, dc.tool.mainSkills.JumpCastlevania skill)
    {
        ref var contact = ref s_contact;
        var previous = BeginBody(ref contact, SoundFamily.Jump);
        try { orig(skill); FinishBody(ref contact, CatalogueCue.Jump, skill); }
        finally { contact = previous; }
    }

    private static void AroundAirJump(dc.tool.mainSkills.Hook_AirJumpBeheaded.orig_onStart orig, dc.tool.mainSkills.AirJumpBeheaded skill)
    {
        ref var contact = ref s_contact;
        var previous = BeginAir(ref contact, skill);
        try { orig(skill); FinishBody(ref contact, CatalogueCue.AirJump, skill); }
        finally { contact = previous; }
    }

    private static void AroundUppercut(dc.tool.mainSkills.Hook_AirJumpUppercut.orig_onStart orig, dc.tool.mainSkills.AirJumpUppercut skill)
    {
        ref var contact = ref s_contact;
        var previous = BeginAir(ref contact, skill);
        try { orig(skill); FinishBody(ref contact, CatalogueCue.AirJump, skill); }
        finally { contact = previous; }
    }

    private static void AroundBackflip(dc.tool.mainSkills.Hook_AirJumpBackflip.orig_onStart orig, dc.tool.mainSkills.AirJumpBackflip skill)
    {
        ref var contact = ref s_contact;
        var previous = BeginAir(ref contact, skill);
        try { orig(skill); FinishBody(ref contact, CatalogueCue.AirJump, skill); }
        finally { contact = previous; }
    }

    private static void AroundRoll(dc.tool.mainSkills.Hook_DodgeRoll.orig_onStart orig, dc.tool.mainSkills.DodgeRoll skill)
    {
        ref var contact = ref s_contact;
        var previous = BeginBody(ref contact, SoundFamily.Roll);
        try { orig(skill); FinishBody(ref contact, CatalogueCue.Roll, skill); }
        finally { contact = previous; }
    }

    // The two successful branches of Hero.cliffGrab are mutually exclusive. Holding the ledge makes no
    // call here. A later call can be a new catch at exactly the same coordinates, even after a silent fall.
    private static void AfterGrabContact(Hook_Hero.orig_commonCliffGrabEffect orig, Hero hero)
    {
        ref var contact = ref s_contact;
        var previous = BeginBody(ref contact, SoundFamily.Ledge);
        try { orig(hero); FinishBody(ref contact, CatalogueCue.Ledge, null, hero); }
        finally { contact = previous; }
    }

    private static void AfterRunStep(Hook_Hero.orig_playStepSound orig, Hero self)
    {
        var feedback = Active;
        if (feedback == null) { orig(self); return; }
        var previous = s_contact;
        s_contact = new() { Family = feedback.SoundOwner?.Sound.Enabled == true && !feedback.InLanding ? SoundFamily.Step : SoundFamily.None };
        ContactScope contact;
        try { orig(self); contact = s_contact; } finally { s_contact = previous; }
        try
        {
            var motion = feedback.LocalMovement(self);
            if (motion != null && self.isPlayingRunAnim())
                FinishContact(feedback, motion, contact, 0, false);
        }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void AroundLanding(Hook_Hero.orig_onLand orig, Hero self, double height)
    {
        var feedback = Active;
        if (feedback == null || feedback.InLanding) { orig(self, height); return; }
        var previous = s_contact;
        s_contact = new() { Family = feedback.SoundOwner?.Sound.Enabled == true ? SoundFamily.Land : SoundFamily.None };
        feedback.ClearImpact();
        feedback.InLanding = true;
        ContactScope contact;
        try { orig(self, height); contact = s_contact; }
        finally { feedback.InLanding = false; s_contact = previous; }
        try
        {
            if (!feedback.ReplaceLanding(self) && height > 0 && double.IsFinite(height) &&
                feedback.LocalMovement(self) is { } motion && !feedback.OnLift(self, motion))
                FinishContact(feedback, motion, contact, height, true);
        }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void FinishContact(DualSenseFeedback feedback, MotionSession owner, ContactScope contact, double height, bool landing)
    {
        var family = landing ? SoundFamily.Land : SoundFamily.Step;
        if (owner.Route == MotionRoute.Hd && owner.Sound.Enabled && !owner.Sound.Allows(family)) return;
        if (owner.Route == MotionRoute.Hd && owner.Bank != null && contact.Event != null &&
            feedback.Whitelisted(owner.Bank, contact.Sound, family, out var clip))
            feedback.QueueSound(contact.Event, contact.Sound!, owner, clip, height, 0, 1, family);
        else if (landing) owner.Land(height);
        else owner.Step();
    }

    private static void BeforeMovementDeath(Hook_Hero.orig_onDie orig, Hero self)
    {
        var feedback = Active;
        if (feedback != null)
        {
            try { feedback.MovementDeath(self); }
            catch (Exception e) { feedback.Fault(e); }
        }
        orig(self);
    }

    private static void AroundHeroHit(Hook_Hero.orig_applyAttackResult orig, Hero self, AttackData attack)
    {
        var feedback = Active;
        int before = 0, maximum = 0;
        bool dot = false;
        dc.DamageType.Indexes kind = default;
        if (feedback != null)
        {
            try
            {
                dot = feedback.TakeDot(self, attack, out kind);
                if (dot || feedback.LocalHero(self))
                {
                    before = self.life;
                    if (!dot) maximum = self.maxLife;
                }
                else feedback.OtherHeroDamage();
            }
            catch (Exception e) { dot = false; feedback.Fault(e); }
        }
        if (!dot && maximum <= 0)
        {
            orig(self, attack);
            return;
        }
        var previous = feedback!.DamageEvent;
        var previousHero = feedback.DamageHero;
        bool previousShock = feedback.ShockContact;
        feedback.ShockContact = false;
        feedback.DamageHero = self;
        feedback.DamageEvent = (true, false, false, 0, 0, null);
        try
        {
            orig(self, attack);
            try
            {
                if (dot) feedback.EndDot(self, kind, before);
                else feedback.Hurt(before, maximum, self, attack);
            }
            catch (Exception e) { feedback.Fault(e); }
        }
        finally { feedback.DamageEvent = previous; feedback.DamageHero = previousHero; feedback.ShockContact = previousShock; }
    }

    private static void AroundHurtFeedback(Hook_Hero.orig_damageFeedback orig, Hero self, AttackData attack, double share)
    {
        var feedback = Active;
        if (feedback == null || !feedback.DamageEvent.Active || !DualSenseFeedback.Same(feedback.DamageHero, self))
        {
            orig(self, attack, share);
            return;
        }
        bool previous = feedback.ReplacingHurtRumble;
        feedback.ReplacingHurtRumble = true;
        try { orig(self, attack, share); }
        finally { feedback.ReplacingHurtRumble = previous; }
    }

    private static void FilterStockRumble(Hook_GamePad.orig_rumble orig, GamePad self, double strength, double duration)
    {
        var feedback = Active;
        if (feedback == null)
            orig(self, strength, duration);
        else
            feedback.RouteStockRumble(orig, self, strength, duration);
    }

    // Both pad validation and the toggle widget's mouse click pass through this method.
    // Its callback flips gamepadRumble before calling GamePad.rumble synchronously.
    private static void AroundOptionsValidate(dc.ui.Hook_OptionsBase.orig_onValidate orig, dc.ui.OptionsBase self)
    {
        var feedback = Active;
        if (feedback == null) { orig(self); return; }
        bool previous = feedback.PreviewOnEnable, enabled = false;
        try
        {
            enabled = feedback.ObserveMotorOption();
            feedback.PreviewOnEnable = !enabled && DualSenseFeedback.Same(dc.ui.Options.Class.ME, self);
        }
        catch (Exception e) { feedback.PreviewOnEnable = false; feedback.Fault(e); }
        try { orig(self); }
        finally
        {
            feedback.PreviewOnEnable = previous;
            // Disabling sends no stock call. Retire a preview that the worker has not started yet.
            if (enabled)
            {
                try { feedback.ObserveMotorOption(); }
                catch (Exception e) { feedback.Fault(e); }
            }
        }
    }

    private static bool AfterNativeRumble(dc.sdl.Hook_GameController.orig_rumble orig, dc.sdl.GameController self, double strength, int duration)
    {
        var feedback = Active;
        if (feedback?.TakeHdNative(self, strength, duration) == true) return true;
        bool accepted = orig(self, strength, duration);
        if (feedback != null)
        {
            try { feedback.NativeRumbleResult(self, accepted); }
            catch (Exception e) { feedback.Fault(e); }
        }
        return accepted;
    }

    private static void AfterDowned(Hero hero)
    {
        var feedback = Active;
        if (feedback == null)
            return;
        try { feedback.LifeChanged(hero, true); }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void AfterRevived(NetNode __0)
    {
        var feedback = Active;
        if (feedback == null)
            return;
        try { feedback.LifeChanged(Game.Class.ME?.hero, false, __0); }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void AfterBowStart(Hook_BaseBow.orig_onBowChargeStart orig, BaseBow self)
    {
        orig(self);
        var feedback = Active;
        if (feedback?.WantsVibration != true)
            return;
        try { feedback.StartDraw(self); }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static bool AroundBowExecute(Hook_BaseBow.orig_onExecute orig, BaseBow self)
    {
        var feedback = Active;
        bool local = false;
        if (feedback?.WantsVibration == true)
        {
            try { local = feedback.IsLocalBow(self); }
            catch (Exception e) { feedback.Fault(e); }
        }
        if (!local)
            return orig(self);

        var previous = feedback!.ExecutingBow;
        bool previousFired = feedback.Fired;
        feedback.ExecutingBow = self;
        feedback.Fired = false;
        bool result, fired;
        try
        {
            result = orig(self);
            fired = feedback.Fired;
        }
        finally
        {
            feedback.ExecutingBow = previous;
            feedback.Fired = previousFired;
        }
        feedback.EndExecute(self, fired);
        return result;
    }

    private static void AfterProjectile(Hook_Bullet.orig_shootFromWeapon orig, Bullet self, Weapon weapon,
        Ref<bool> team, Ref<double> x, Ref<double> y)
    {
        orig(self, weapon, team, x, y);
        var feedback = Active;
        if (feedback?.ExecutingBow == null)
            return;
        try { feedback.Shot(weapon); }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void AfterBowInterrupt(Hook_BaseBow.orig_interrupt orig, BaseBow self)
    {
        orig(self);
        var feedback = Active;
        if (feedback == null)
            return;
        try { feedback.BowInterrupted(self); }
        catch (Exception e) { feedback.Fault(e); }
    }

    private static void AfterSkillInterrupt(Hook_OldSkill.orig_interrupt orig, OldSkill self)
    {
        orig(self);
        var feedback = Active;
        if (feedback == null)
            return;
        try { feedback.SkillInterrupted(self); }
        catch (Exception e) { feedback.Fault(e); }
    }
}
