// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The Create methods of the built module table rows (migration design 1.3 "Module table"; infra.md 3.1.1; handover G3-P-2 of
// engineering review, batch M1 B4b). They name part types, so they live apart from src/Platform/ModuleTable.cs: the platform
// suites (tests/offline/Run-OfflineTests.ps1 and G9 kind platform compile src/Platform/*.cs without parts/) never compile
// this folder, and there every row keeps Create = null. One static method per row (JIT isolation, infra 3.1.1): the
// method body is the only code that names the part's entry type, so a type-load or JIT failure of the part surfaces when
// ModuleHost invokes Create, inside its try/catch, and fails that module only. The typed delegates of ModuleInstance
// (ModuleContext.cs) carry the entry's own Initialize and, for a frame row, OnFrameUpdate.
//   row 1 CorpseRotation (B5a): parts/01-CorpseRotation/CoopCorpseRotationFix.cs; no events: Initialize installs the
//   postfix on DeadBase.PinAnchoredGroundedCorpse (HookHub adds part 1's breadcrumb prefix, migration design 1.4 rule 4).
//   row 2 DeadCamera (B5a): parts/02-DeadCamera/CoopDeadCameraFix.cs; no events: Initialize installs the transpiler on
//   DeadBase.EnsureViewportTracksHero (HookHub adds part 2's breadcrumb prefix and finalizer).
//   row 3 Diag (B5b): parts/03-Diag/CoopDiag.cs; no events (its heartbeat is its own Harmony postfix on
//   ModEntry.OnFrameUpdate, as in Alpha2): Initialize installs the CoopDiag patches through HookHub (CoopDiagHooks.Install).
//   row 4 DialogPresence (B6a): parts/04-DialogPresence/CoopDialogPresenceFix.cs; no events (its per-frame work is its own
//   Harmony postfix on ModEntry.OnFrameUpdate, as in Alpha2): Initialize installs that postfix (DialogPresencePatch.Install).
//   row 5 DownedAnchor (B5b): parts/05-DownedAnchor/CoopDownedAnchorFix.cs; no events: Initialize installs the prefix and
//   postfix on ModEntry.ResolveLocalDownedAnchor.
//   row 6 Flint (B6a): parts/06-Flint/CoopFlintFix.cs; no events: Initialize installs the prefix on
//   KingWeaponSupport.RequiresVisualOnlyRemoteReplay (3 parameters).
//   row 7 Frame (B8a): parts/07-Frame/CoopFrameFix.cs; no events (its optional COOP_FRAME_STATS timer is its own, as in
//   Alpha2): Initialize installs its four sub-features independently (callback finalization: the prefix on HlCallback's
//   NativePointer getter and the postfix on the DCCM-internal HookOrigClosure constructor; player colours: the native
//   Hook_Boot.render handler and the later takeover of CoopSyncFixes' Hook_HSprite.draw handler; hot paths: the prefixes on
//   MobsSynchronization.IsBossOwnedTransientPart and BuildMobAffectPresencePayload, with COOP_FRAME_STATS=1 a reverse
//   patch of the latter; position gate: the postfix on ModEntry.ResetLocalHeroPositionSendCache and the prefix on
//   NetNode.TickSend; M2 B11 GC root tail: a DCCM IOnNativeEvent receiver right after SearchRoots, no patch); a
//   sub-feature failure is logged and swallowed by the entry, as in Alpha2.
//   row 8 Inventory (B6a): parts/08-Inventory/CoopInventoryFix.cs; no events: Initialize installs the three reported
//   transpilers on NetNode.HandleLine, TryConsumeRemoteWeaponSnapshots and ClearRemoteRoomMarkers.
//   row 9 Load (B6a): parts/09-Load/CoopLoadFix.cs; no events (its optional COOP_LOAD_STATS timer is its own, as in Alpha2):
//   Initialize installs the prefix on the DCCM-internal HashlinkHookManager.HookEntry (ChainCache.Install; a failure is
//   logged and swallowed by the entry, as in Alpha2, so the module line then shows harmony=0).
//   row 10 Lobby (B8a): parts/10-Lobby/CoopLobby.cs; no events (its frame ticks are its own Harmony postfixes on
//   ModEntry.OnFrameUpdate, as in Alpha2): Initialize installs its sub-parts in the Alpha2 order, each in its own try/catch
//   (LobbyUi: the lobby screens, the five Multiplayer pages and the Hook_Boot.render adapter; then, unless CAP is off,
//   LobbyRefresh.Boot (the REFRESH step, formerly LobbyCap's static constructor) and LobbyCap; then LobbyColor with its
//   Hook_Boot.render tint); VERSION is not compiled (D-M1-13).
//   row 11 MobRegistration (B6b): parts/11-MobRegistration/CoopMobRegistrationFix.cs; no events: Initialize installs the
//   reported transpiler on MobsSynchronization.AddTrackedMobLocked.
//   row 12 Network (B6b): parts/12-Network/CoopNetworkFixes.cs; no events: Initialize installs the prefix on the closed
//   NetNode.LatestValueQueue<(int,int),MobMoveSnapshot>.Upsert (the network receive thread calls it).
//   row 13 Perf (B6b): parts/13-Perf/CoopPerfFix.cs; no events: Initialize installs the one prefix on BossSyncHelpers.IsBossMob
//   and IsBossEncounterCombatant (a multi-target patch method, one counter sub-slot per target).
//   row 15 RuneDrop (B6b): parts/15-RuneDrop/CoopRuneDropFix.cs; no events: Initialize installs the reported transpiler on
//   CoopAdvancedHardening.ApplyPendingPermanentProgress.
//   row 14 Revive (B5a): parts/14-Revive/CoopReviveFix.cs; no events: Initialize subscribes the native
//   Hook_Entity.applyAttackResult handler through HookHub.AddEvent.
//   row 16 ShrineDeath (B9a): parts/16-ShrineDeath/CoopShrineDeathFix.cs; the game-init row (ModuleEvents.GameInit): Initialize
//   only logs that it is deferred (ModuleHost marks the row Deferred), and OnGameInit (its IOnGameInit method, called by
//   ModuleHost.GameInit) installs the prefixes (Priority.First+100) on MobsSynchronization.FlushPendingClientAuthoritativeDeaths
//   and RunAuthoritativeClientDeathNow, the postfixes on part 17's ShrineReplicaPatch.RememberReplica and on
//   MobsSynchronization.ResetMobTrackingStateLocked, the reported transpiler on Hook_Mob_onDie after CoopSyncFixes' one, and the
//   native Hook_EliteShrine.onCooldownEnd handler; until CoopSyncFixes is built (B10) it fails closed at game init.
//   row 17 Shrine (B9a): parts/17-Shrine/CoopShrineFix.cs; no events: Initialize installs the reported transpiler on
//   MobsSynchronization.ConsumeIncomingMobRegistry, the prefixes on ResolveTrackedMobForIncomingStateLocked,
//   TryCaptureClientTombstoneForMappedMobLocked and ResetMobTrackingStateLocked and the native Hook_Level.attachMob handler;
//   until CoopSyncFixes is built (B10) it fails closed (no CoopSyncFixes).
//   row 18 SteamInvite (B4b): parts/18-SteamInvite/CoopSteamInviteFix.cs; a frame row (ModuleEvents.Frame): Initialize
//   installs the worker's parent patches (src.SteamWorker/SteamInviteRuntime.cs, adopted by HookHub's Commit), and
//   OnFrameUpdate runs SteamInviteRuntime.Tick on the game thread.
//   row 19 SyncFixes (B10a): parts/19-SyncFixes/CoopSyncFixes.cs (38 files, one partial class); a frame row (ModuleEvents.Frame):
//   Initialize installs the 29 sub-features in the Alpha2 order (136 Harmony patches with the two Harmony ids
//   local.deadcells.syncfixes.1 and CoopSyncFixes.RouteGeneratedGraphs, the three reported transpilers of build/transpilers.tsv
//   slots 9-11, and the native Hook_* handlers through HookHub.AddEvent), and OnFrameUpdate runs CSF's frame step on the game
//   thread. The entry implements IRollbackAware: after a rollback ModuleHost calls AfterRollback, which resets
//   RepairInitializationComplete (the pack's CsfRollback step of that name).
//   row 20 Opt (B11-pre on m1/b09, integrated after CoopSyncFixes in B11a): parts/20-Opt/CoopOpt.cs; no events: Initialize installs its three sub-parts
//   independently (OptHost binds and registers its own DCCM IOnGameEndInit receiver, Priority int.MaxValue, whose PatchNow makes
//   the late installs: the A1/A3/T1 prefixes and postfixes on MobsSynchronization, the reported transpiler on
//   IsAcquirablePlayerCombatTargetForMob and the two reverse patches; OptClient the prefix and finalizer on Hook_Mob_preUpdate;
//   OptMinimap the prefixes on ModEntry.Hook_MiniMap_track and Minimapreveal.Hook_MiniMap_postUpdate); a sub-part failure is logged
//   and swallowed by the entry, as in Alpha2. OptHost's T1 installs only while CoopSyncFixes is Present (R11, typed in B11a); otherwise it fails closed.
//   row 21 BossOutro (B7a): parts/21-BossOutro/CoopBossOutroFix.cs; a frame row (ModuleEvents.Frame): Initialize installs the
//   prefixes on MobsSynchronization.ShouldProcessClientVisualState and TryQueueClientMobAttack, the finalizer on
//   RunWithAuthoritativeClientMobDie and the native Hook_Behemoth.tryToPreventDeath handler (HookHub.AddEvent), and
//   OnFrameUpdate runs BossOutroPatch.Tick on the game thread.
//   row 22 BossTarget (B7a): parts/22-BossTarget/CoopBossTargetFix.cs; a frame row (ModuleEvents.Frame): Initialize installs the
//   postfix on MobsSynchronization.TryClearHostMobInvalidPlayerTargets and the prefixes on GhostHero.DisposeKingRuntime,
//   ModEntry.DisposeClientSlot and DisposeClientSlotForSubLevelTransition (one multi-target prefix), and OnFrameUpdate runs
//   CoopBossTargetPatch.Tick on the game thread.
//   row 23 BranchVisibility (B7a): parts/23-BranchVisibility/CoopBranchVisibilityFix.cs; no events (its per-frame work is its own
//   Harmony postfix on ModEntry.OnFrameUpdate, as in Alpha2): Initialize installs the four postfixes and the one transpiler on
//   ApplyRemoteDownedGhostPositions and FindNearestReviveTarget (build/transpilers.tsv slots 13, 14).
//   row 24 Combo (B7a): parts/24-Combo/CoopComboFix.cs; no events (its frame tick is its own Harmony postfix on
//   ModEntry.OnFrameUpdate, as in Alpha2): Initialize (unless COOP_COMBO_DISABLE=1) installs Part A (the replay and boss-finish
//   prefixes and finalizers, the frame postfix, the native Hook_Mob.onDirectHitFromHero handler) and, unless
//   COOP_COMBO_PARTB_DISABLE=1, Part B (the intent postfix, the HandleLine prefix and RejectIncompatiblePeer postfix of the
//   wire, the native ComboCount.setValue and HeroAttackSource.computePerksBonusMul handlers).
//   row 25 DeathSound (B9b): parts/25-DeathSound/CoopDeathSoundFix.cs; no events: Initialize (unless COOP_DEATH_SOUND_DISABLE=1)
//   installs the prefix and finalizer on MobsSynchronization.RunWithAuthoritativeClientMobDie, the prefix (Priority.Last) on
//   Hook_Mob_onDie and the native Hook_Mob.playDamageSounds and Hook_AxeStatue.playDamageSounds handlers through HookHub.AddEvent.
//   row 26 Nameplate (B7b): parts/26-Nameplate/CoopNameplateFix.cs; no events: Initialize (unless COOP_NAMEPLATE_DISABLE=1)
//   installs the postfixes on GhostHero.GetNicknameScale and GhostHero.UpdateLabels (Priority.Last).
//   row 27 Pad (B7b, M2 DualSense): parts/27-Pad/CoopPadFix.cs; Frame handles local feedback. Create hands the entry its ModuleContext (CoopPadFix.Context,
//   the data root of D-M1-16, read by Initialize for the D-pad marker), Initialize subscribes the native
//   Hook__Options.load, hxd.Hook_Pad.get_name and tool.Hook_Controller.onPadEnabled handlers through HookHub.AddEvent.
//   row 29 ReviveCost (B7b): parts/29-ReviveCost/CoopReviveCostFix.cs; no events: Initialize (unless
//   COOP_REVIVE_COST_DISABLE=1) installs the prefix on ModEntry.ShowReviveHintFor, the prefix and postfix on
//   TryConsumeOneFlask and the postfix on ConsumeRemoteDownedStates.
//   row 28 PartyHud (B8b): parts/28-PartyHud/CoopPartyHud.cs; no events (its frame tick is its own Harmony postfix on
//   ModEntry.OnFrameUpdate, as in Alpha2): Initialize (unless COOP_PARTY_HUD_DISABLE=1) installs the postfixes on
//   MultiplayerUI.initkingLife and UpdateLifeBar, the prefix on UpdateSlotLabel, the HandleLine prefix (First) of its wire and the
//   frame postfix.
//   row 30 TransitionGate (B8b): parts/30-TransitionGate/CoopTransitionGate.cs; no events (its frame tick is its own Harmony
//   postfix on ModEntry.OnFrameUpdate, as in Alpha2): Initialize installs the HandleLine prefix (First) of its wire and the frame
//   postfix, then subscribes the native Hook_PerkMaster.setDoor and Hook_CollectorPanelNpc.setDoor handlers through
//   HookHub.AddEvent (COOP_TRANSITION_GATE_DISABLE=1 is a call-time switch: everything installs, every door passes).
using System;

namespace TwinCells.Platform
{
    public static partial class ModuleTable
    {
        static partial void Creates(ModuleRow[] rows)
        {
            Set(rows, ModuleId.CorpseRotation, CreateRow01);
            Set(rows, ModuleId.DeadCamera, CreateRow02);
            Set(rows, ModuleId.Diag, CreateRow03);
            Set(rows, ModuleId.DialogPresence, CreateRow04);
            Set(rows, ModuleId.DownedAnchor, CreateRow05);
            Set(rows, ModuleId.Flint, CreateRow06);
            Set(rows, ModuleId.Frame, CreateRow07);
            Set(rows, ModuleId.Inventory, CreateRow08);
            Set(rows, ModuleId.Load, CreateRow09);
            Set(rows, ModuleId.Lobby, CreateRow10);
            Set(rows, ModuleId.MobRegistration, CreateRow11);
            Set(rows, ModuleId.Network, CreateRow12);
            Set(rows, ModuleId.Perf, CreateRow13);
            Set(rows, ModuleId.RuneDrop, CreateRow15);
            Set(rows, ModuleId.Revive, CreateRow14);
            Set(rows, ModuleId.ShrineDeath, CreateRow16);
            Set(rows, ModuleId.Shrine, CreateRow17);
            Set(rows, ModuleId.SteamInvite, CreateRow18);
            Set(rows, ModuleId.SyncFixes, CreateRow19);
            Set(rows, ModuleId.Opt, CreateRow20);
            Set(rows, ModuleId.BossOutro, CreateRow21);
            Set(rows, ModuleId.BossTarget, CreateRow22);
            Set(rows, ModuleId.BranchVisibility, CreateRow23);
            Set(rows, ModuleId.Combo, CreateRow24);
            Set(rows, ModuleId.DeathSound, CreateRow25);
            Set(rows, ModuleId.Nameplate, CreateRow26);
            Set(rows, ModuleId.Pad, CreateRow27);
            Set(rows, ModuleId.ReviveCost, CreateRow29);
            Set(rows, ModuleId.PartyHud, CreateRow28);
            Set(rows, ModuleId.TransitionGate, CreateRow30);
            Set(rows, ModuleId.CoopGuide, CreateRow31);
        }

        private static void Set(ModuleRow[] rows, ModuleId id, Func<ModuleContext, ModuleInstance> create)
        {
            var row = rows[(int)id - 1];
            if (row.Id != id || row.Built)
                throw new InvalidOperationException("module table row " + ((int)id).ToString(System.Globalization.CultureInfo.InvariantCulture) + " is not " + id + " or already built");
            rows[(int)id - 1] = row.WithCreate(create);
        }

        private static ModuleInstance CreateRow01(ModuleContext ctx)
        {
            var m = new global::CoopCorpseRotationFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow02(ModuleContext ctx)
        {
            var m = new global::CoopDeadCameraFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow03(ModuleContext ctx)
        {
            var m = new global::CoopDiag();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow04(ModuleContext ctx)
        {
            var m = new global::CoopDialogPresenceFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow05(ModuleContext ctx)
        {
            var m = new global::CoopDownedAnchorFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow06(ModuleContext ctx)
        {
            var m = new global::CoopFlintFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow07(ModuleContext ctx)
        {
            var m = new global::CoopFrameFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow08(ModuleContext ctx)
        {
            var m = new global::CoopInventoryFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow09(ModuleContext ctx)
        {
            var m = new global::CoopLoadFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow10(ModuleContext ctx)
        {
            var m = new global::CoopLobby();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow11(ModuleContext ctx)
        {
            var m = new global::CoopMobRegistrationFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow12(ModuleContext ctx)
        {
            var m = new global::CoopNetworkFixes();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow13(ModuleContext ctx)
        {
            var m = new global::CoopPerfFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow15(ModuleContext ctx)
        {
            var m = new global::CoopRuneDropFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow14(ModuleContext ctx)
        {
            var m = new global::CoopReviveFix();
            return new ModuleInstance(m, m.Initialize);
        }

        // M1 B9a: the game-init row; its entry keeps DCCM's IOnGameInit interface (SRC's explicit OnGameInit), and ModuleHost's
        // GameInitReceiver calls it through this delegate (the entry is no ModBase, so DCCM never sees it).
        private static ModuleInstance CreateRow16(ModuleContext ctx)
        {
            var m = new global::CoopShrineDeathFix();
            return new ModuleInstance(m, m.Initialize, gameInit: ((global::ModCore.Events.Interfaces.Game.IOnGameInit)m).OnGameInit);
        }

        private static ModuleInstance CreateRow17(ModuleContext ctx)
        {
            var m = new global::CoopShrineFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow18(ModuleContext ctx)
        {
            var m = new global::CoopSteamInviteFix();
            return new ModuleInstance(m, m.Initialize, frame: m.OnFrameUpdate);
        }

        // M1 B10a: the frame row of CoopSyncFixes; its entry is IRollbackAware (ModuleHost tests Entry for it after a rollback).
        private static ModuleInstance CreateRow19(ModuleContext ctx)
        {
            var m = new global::CoopSyncFixes();
            return new ModuleInstance(m, m.Initialize, frame: m.OnFrameUpdate);
        }

        // M1 B11a: part 20 has no frame or game-init event row; OptHost registers its own IOnGameEndInit receiver.
        private static ModuleInstance CreateRow20(ModuleContext ctx)
        {
            var m = new global::CoopOpt();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow21(ModuleContext ctx)
        {
            var m = new global::CoopBossOutroFix();
            return new ModuleInstance(m, m.Initialize, frame: m.OnFrameUpdate);
        }

        private static ModuleInstance CreateRow22(ModuleContext ctx)
        {
            var m = new global::CoopBossTargetFix();
            return new ModuleInstance(m, m.Initialize, frame: m.OnFrameUpdate);
        }

        private static ModuleInstance CreateRow23(ModuleContext ctx)
        {
            var m = new global::CoopBranchVisibilityFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow24(ModuleContext ctx)
        {
            var m = new global::CoopComboFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow25(ModuleContext ctx)
        {
            var m = new global::CoopDeathSoundFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow26(ModuleContext ctx)
        {
            var m = new global::CoopNameplateFix();
            return new ModuleInstance(m, m.Initialize);
        }

        // M1 B7b (migration design 1.3 ModuleContext, D-M1-16): only part 27 reads a data root; SRC's entry read its ModInfo's
        // ModDataRoot (CoopPadFix.cs:37, 61-69), the M1 entry reads the context ModuleHost hands to this Create.
        private static ModuleInstance CreateRow27(ModuleContext ctx)
        {
            var m = new global::CoopPadFix();
            global::CoopPadFix.Context = ctx;
            return new ModuleInstance(m, m.Initialize, frame: m.OnFrameUpdate);
        }

        private static ModuleInstance CreateRow29(ModuleContext ctx)
        {
            var m = new global::CoopReviveCostFix();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow28(ModuleContext ctx)
        {
            var m = new global::CoopPartyHud();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow30(ModuleContext ctx)
        {
            var m = new global::CoopTransitionGate();
            return new ModuleInstance(m, m.Initialize);
        }

        private static ModuleInstance CreateRow31(ModuleContext ctx)
        {
            var m = new global::TwinCells.CoopGuide.CoopGuidePart(ctx);
            return new ModuleInstance(m, m.Initialize, frame: m.OnFrameUpdate);
        }
    }
}
